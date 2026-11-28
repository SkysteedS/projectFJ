// AnimBridge — 工程内工具骨架（Unity Editor 侧）
//
// 目的：验证「外部调用 → 后台监听 → 主线程执行 → 回传」这条链路可行。
// 本文件**不含任何动画逻辑**，只证明骨架成立。
//
// 放进 Assets/Editor/ 即生效，无需其他装配。
//
// 架构常量（不提供配置项，不随版本改变）：
//   PORT = 47823
//   选值理由：低于 Windows 动态端口段（49152–65535），避免与出站临时连接抢端口。
//
// 协议（一次连接一个请求）：
//   客户端 → 发送 UTF-8 JSON → 关闭发送方向（Shutdown(Send)）
//   服务端 → 读到 EOF 得到一个完整请求 → 处理 → 回写 UTF-8 JSON → 关闭
//
// 支持的操作：
//   ping                    在线探测，后台线程直接应答（不经主线程）
//   selftest  {steps, stepCostMs}   主线程分片执行，用于验证主线程访问与帧预算
//   stats                   桥自身开销实测
//   sample    {model, clip, mask, from, to, mode, calibrate, ...}
//                           采集：逐帧位姿 + 骨架 + 关键帧结构（+ 可选肌肉标定）
//
// 桥<b>只做采集</b>。肌肉模型怎么拟合、目标可不可达——全部是插件侧的事（DESIGN.md §1）。

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AnimBridgeInternal
{
    /// <summary>
    /// 桥的可调参数。<b>端口不在这里</b>——端口是架构常量。
    /// 菜单 Tools/AnimBridge/Settings 可在 Inspector 中查看与修改。
    /// </summary>
    [FilePath("ProjectSettings/AnimBridgeSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public class AnimBridgeSettings : ScriptableSingleton<AnimBridgeSettings>
    {
        [Tooltip("主线程每帧最多为桥工作多少毫秒。超出的部分留到下一帧，编辑器因此保持响应。")]
        [Range(1, 100)]
        public int frameBudgetMs = 8;

        [Tooltip("是否把每次请求打到 Console。")]
        public bool logRequests = true;

        [Tooltip("启动时是否在 Console 打印监听端口。")]
        public bool logStartup = true;

        /// <summary>
        /// 把当前值落盘。基类的 <c>Save(bool)</c> 是 protected，外部调不到，
        /// 所以这里开一个公开入口给 Inspector 用。
        /// </summary>
        public void SaveSettings() => Save(true);
    }
}

namespace AnimBridgeInternal
{
    #region 请求 DTO

    /// <summary>服务端读取并解析后的请求。字段与客户端 JSON 对齐。</summary>
    [Serializable]
    public class BridgeRequest
    {
        public string op;
        public int steps = 40;
        public int stepCostMs = 4;

        /// <summary>
        /// 可选的每请求帧预算覆盖（毫秒）。缺省或 &lt;=0 时用设置里的值。
        /// 既能在 Inspector 里统一调，也能让单个长作业申请更大的时间片。
        /// </summary>
        public int budgetMs;

        /// <summary>
        /// 自检作业是否用忙等而非 Thread.Sleep 来消耗 stepCostMs。
        ///
        /// 需要它是因为 Windows 的定时器粒度约 15.6 ms：`Thread.Sleep(5)` 实际睡
        /// ~15.6 ms，于是任何小于该值的预算都只能装下 1 步，预算对比就失去了分辨力。
        /// 忙等能得到真实步长，代价是这段时间真的烧 CPU——仅供自检使用。
        /// </summary>
        public bool preciseCost;

        // ── sample 请求字段 ─────────────────────────────────────────────
        // JsonUtility 不支持字典与 null，所以请求体是扁平结构：
        // 需要映射的地方用「并行的名字数组 + 值数组」表达。
        // 响应体仍然是完整的嵌套结构——架构在响应里。

        /// <summary>模型 prefab 的资产路径（必须带 humanoid Avatar）。</summary>
        public string model;

        /// <summary>AnimationClip 的资产路径。</summary>
        public string clip;

        /// <summary>AvatarMask 的资产路径；空串表示不使用 mask。</summary>
        public string mask;

        /// <summary>采样起点（秒）。</summary>
        public float from;

        /// <summary>采样终点（秒）；&lt;=0 表示到片尾。</summary>
        public float to = -1f;

        /// <summary>采样模式：frames（按帧率）| keyframes（键位并集）| uniform（均匀 N 点）。</summary>
        public string mode = "frames";

        /// <summary>frames 模式下的步长（帧）。</summary>
        public int step = 1;

        /// <summary>uniform 模式下的点数。</summary>
        public int count;

        /// <summary>试探用：要覆盖的肌肉名，与 overrideValues 按下标配对。</summary>
        public string[] overrideMuscles;

        /// <summary>试探用：覆盖的增量值（加到曲线原值之上）。</summary>
        public float[] overrideValues;

        /// <summary>
        /// **逐帧**覆盖：<c>overrideMuscles</c> 的增量，按**输出帧序号**给一整段。
        ///
        /// 动机是开销，不是功能。单帧请求有一笔固定的准备开销（冷 ~180 ms / 热 ~25 ms），
        /// 而每帧的边际成本只有 ~1 ms，所以"逐帧量一遍"在今天等于 `O(帧数) × 固定开销`。
        /// 整段一次发过去就把它压成常数。
        ///
        /// ⚠ **必须是扁平数组**：请求体走 `JsonUtility.FromJson`，而它**不支持交错数组**
        /// （`float[][]` 会静默变成 null —— 覆盖看起来"发了"其实没生效）。
        /// 布局是行主序：第 f 帧的第 i 个肌肉增量在 `f * overrideMuscles.Length + i`。
        /// 长度不足或越界的帧，回落成"不覆盖"。
        /// </summary>
        public float[] overrideValuesPerFrame;

        /// <summary>分页：跳过前多少帧。</summary>
        public int frameOffset;

        /// <summary>分页：本页最多多少帧；&lt;=0 表示不分页。</summary>
        public int frameCount;

        /// <summary>
        /// 是否顺便标定肌肉（轴 / 斜率 / 组合探针）。
        ///
        /// 标定在 bind 姿态（全部肌肉 = 0）下做，与帧无关，所以只需一次。
        /// 成本：每条在范围内的肌肉 2 次姿态评估 + 每根多肌肉骨骼 1 次组合探针。
        /// 全 rig 约 244 次 ≈ 十几毫秒；mask 收窄后更少。缺省关闭。
        /// </summary>
        public bool calibrate;

        /// <summary>
        /// 试探用：**忽略根曲线**，把 <c>bodyRotation</c> 强制成单位元、<c>bodyPosition</c> 归零。
        ///
        /// 用途是回答一个判决性问题：根骨骼被牵动，是因为 <c>RootQ</c> 的**数值**，
        /// 还是因为它作为"平均朝向"仍然是一条**约束**？
        /// 单位元是"忽略根旋转"的极端情形 —— 若连它都还牵动根，那么任何 bake 设置都救不了，
        /// 因为 bake 只改这条约束的**取值**（压成常量），不取消约束本身。
        /// </summary>
        public bool ignoreRoot;

        /// <summary>
        /// 试探用：给 <c>bodyRotation</c> **左乘**一个世界系增量四元数 <c>(x,y,z,w)</c>。
        ///
        /// 用来在**不写盘**的前提下验证"肌肉值 + RootQ 修正"这条路：
        /// 若把根曲线按骨盆的反向量平移，骨盆是否就停住、而目标骨骼仍按意图转动。
        /// 左乘 = 在世界系里施加，与 <c>bodyRotation</c> 的语义一致。
        /// </summary>
        public float[] overrideRootQ;

        /// <summary>
        /// 试探用：把 <c>bodyRotation</c> **冻结在采样窗第一帧的值**上，逐帧不变。
        ///
        /// 这是"Bake Into Pose 把根朝向压成常量"的直接模拟 —— 用来回答
        /// "根旋转烘焙掉之后，改肌肉还会不会牵动骨盆"。
        /// 与 <see cref="ignoreRoot"/> 的区别：那个给的是单位元，这个给的是真实值的一个常量。
        /// </summary>
        public bool constRootQ;

        /// <summary>试探用：把 <c>bodyPosition</c> 冻结在采样窗第一帧的值上（对应位置 Y / XZ 的 bake）。</summary>
        public bool constRootT;

        /// <summary>
        /// 试探用：给 <c>bodyPosition</c> **加上**一个世界系位移增量 <c>(x,y,z)</c>。
        ///
        /// 与 <see cref="overrideRootQ"/> 完全同构。用途是量"`RootT` 改一点，身体走多少"
        /// 这个传递关系 —— 有了它，标定就是一次只读采样，不必写探针 clip 再等导入。
        ///
        /// ⚠ **这里曾经写着"实测它随姿势变（站直 1.094 / 弯腰 0.573）"，那句话是错的**
        /// （多半当年量的是别的骨骼，被求解器锚住的那种）。2026-09-21 用 `Hips` 骨重新量：
        /// 轴对齐（非对角 **0.000000**）、**与姿势无关、与帧无关**，
        /// 在 `test4`（深蹲）与 `walking` 上都是同一个小数。
        /// 但它**逐资产不同** —— 同一段 clip 配三个模型量出 `1.09398 / 1.09018 / 2.16109`，
        /// 而同一模型跨 clip 完全不变。所以它是 **Avatar 的属性**，不是常数、也不属于 clip。
        /// 详见 `肌肉系统认知.md` §7.9.3。
        /// </summary>
        public float[] overrideRootT;

        /// <summary>逐帧版 <see cref="overrideRootQ"/>：行主序，每帧 4 个数。**必须扁平**（同上的 JsonUtility 限制）。</summary>
        public float[] overrideRootQPerFrame;

        /// <summary>逐帧版 <see cref="overrideRootT"/>：行主序，每帧 3 个数。**必须扁平**。</summary>
        public float[] overrideRootTPerFrame;

        /// <summary>`refresh` 用：要强制导入的资产路径（`Assets/...`）。留空则整库 Refresh。</summary>
        public string path;
    }

    #endregion

    #region 作业基类

    /// <summary>主线程分片作业：每帧只推进一小段，做完后回传。</summary>
    public abstract class BridgeJob
    {
        /// <summary>帧预算的合法下界，防止某次请求把编辑器卡死。</summary>
        public const int MinBudgetMs = 1;

        /// <summary>帧预算的合法上界。</summary>
        public const int MaxBudgetMs = 100;

        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public string Response;

        /// <summary>该作业被主线程处理过的帧数。用于验证预算确实让出过。</summary>
        public int Ticks;

        /// <summary>本作业经历过的单帧最长耗时（毫秒）。</summary>
        public double MaxTickMs;

        /// <summary>耗时超过预算的帧数。健康状态下应该恒为 0。</summary>
        public int OverBudgetTicks;

        /// <summary>
        /// 单步耗时的指数滑动平均（毫秒）。帧预算的准入判断用它预估「下一步负担得起吗」。
        /// 没有它，循环只能事后发现超支；有了它，循环可以**不开始**负担不起的一步。
        /// </summary>
        double stepCostEmaMs;

        /// <summary>当前的单步耗时估计；0 表示还没有样本。</summary>
        public double StepCostEmaMs => stepCostEmaMs;

        /// <summary>记录一次实测步长，更新估计。</summary>
        public void RecordStepCost(double ms)
        {
            stepCostEmaMs = stepCostEmaMs <= 0 ? ms : stepCostEmaMs * 0.8 + ms * 0.2;
        }

        /// <summary>记录一帧的实际耗时。</summary>
        public void RecordTick(double ms)
        {
            if (ms > MaxTickMs)
            {
                MaxTickMs = ms;
            }

            Ticks++;
        }

        /// <summary>
        /// 连续多少帧没有推进任何一步。停滞检测用；正常情况下恒为 0。
        /// </summary>
        public int StalledTicks { get; private set; }

        /// <summary>本帧是否推进过工作；未推进则累加停滞计数。</summary>
        public void NoteProgress(bool madeProgress)
        {
            StalledTicks = madeProgress ? 0 : StalledTicks + 1;
        }

        /// <summary>以错误结束作业并唤醒等待中的连接线程。</summary>
        public void Fail(string reason)
        {
            Response = AnimBridge.ErrorJson(reason);
            Done.Set();
        }

        /// <summary>
        /// 释放作业持有的资源（预览场景、实例、handler 等）。
        /// 由 AnimBridge 在作业结束后于主线程调用一次。默认无资源需要释放。
        /// </summary>
        public virtual void Dispose()
        {
        }

        /// <summary>是否还有未完成的工作。</summary>
        public abstract bool HasMore { get; }

        /// <summary>本作业申请的帧预算覆盖；null 表示用设置里的值。</summary>
        public virtual int? BudgetOverrideMs => null;

        /// <summary>
        /// 解析本作业实际使用的预算：优先用覆盖值，否则用设置值，并夹到合法区间。
        /// </summary>
        public int EffectiveBudgetMs(int settingValue)
        {
            var raw = BudgetOverrideMs ?? settingValue;
            return Math.Max(MinBudgetMs, Math.Min(MaxBudgetMs, raw));
        }

        /// <summary>
        /// 本作业当前这一步是否为「预算豁免」的巨步（资产加载、一次性序列化之类）。
        ///
        /// 由 <see cref="AnimBridge"/> 在调用 <see cref="Step"/> <b>之前</b>读取，用来决定
        /// 这一帧的超支要不要计入 <see cref="OverBudgetTicks"/>。
        ///
        /// 没有它的时候，采样作业的 prepare（实测 4~11 ms）必然让每轮请求都报一次超支——
        /// 明明标着 budgetExempt，却把健康指标染红了。
        /// </summary>
        public virtual bool CurrentStepIsExempt => false;

        /// <summary>推进一小段。由主线程调用，应在预算内快速返回。</summary>
        public abstract void Step();

        /// <summary>构造最终响应 JSON。由主线程在作业结束时调用一次。</summary>
        protected abstract string Build();

        /// <summary>结束作业并唤醒等待中的连接线程。</summary>
        public void Finish()
        {
            try
            {
                Response = Build();
            }
            catch (Exception e)
            {
                Response = AnimBridge.ErrorJson(e.ToString());
            }

            Done.Set();
        }
    }

    #endregion

    #region 自检作业（不碰动画，只验证桥骨架）

    /// <summary>
    /// 验证主线程执行与帧预算分片的作业：每步做一次真实的 Unity 主线程 API 调用
    /// （创建一个隐藏 GameObject 并旋转它），并按 stepCostMs 消耗时间，从而让
    /// 帧预算真正触发让出。
    /// </summary>
    public sealed class SelfTestJob : BridgeJob
    {
        readonly int totalSteps;
        readonly int stepCostMs;
        readonly int mainThreadId;
        readonly int? budgetOverrideMs;
        readonly bool preciseCost;

        GameObject probe;
        int done;
        readonly Stopwatch wall = Stopwatch.StartNew();

        public SelfTestJob(int steps, int stepCostMs, int mainThreadId, int? budgetOverrideMs = null, bool preciseCost = false)
        {
            totalSteps = Math.Max(1, steps);
            this.stepCostMs = Math.Max(0, stepCostMs);
            this.mainThreadId = mainThreadId;
            this.budgetOverrideMs = budgetOverrideMs;
            this.preciseCost = preciseCost;
        }

        public override int? BudgetOverrideMs => budgetOverrideMs;

        public override bool HasMore => done < totalSteps;

        public override void Step()
        {
            // 真实的主线程专属操作：创建/操作 GameObject。在非主线程调用会抛异常，
            // 所以这一步本身就是「我在主线程」的证据。
            if (probe == null)
            {
                probe = new GameObject("AnimBridge SelfTest Probe")
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
            }

            probe.transform.Rotate(0f, 1f, 0f, Space.Self);
            probe.transform.position = new Vector3(0f, (float)Math.Sin(done), 0f);

            if (stepCostMs > 0)
            {
                if (preciseCost)
                {
                    // 忙等：真实消耗 stepCostMs，不受系统定时器粒度影响。
                    var t0 = Stopwatch.GetTimestamp();
                    while ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency < stepCostMs)
                    {
                        // 故意空转
                    }
                }
                else
                {
                    Thread.Sleep(stepCostMs); // 故意占时间，好让预算守卫显形
                }
            }

            done++;
        }

        protected override string Build()
        {
            wall.Stop();

            var managedThreadId = Thread.CurrentThread.ManagedThreadId;
            var goName = probe != null ? probe.name : "<none>";
            // 必须在销毁探针之前判定，否则这个字段永远是 true（曾经的写法就是这个 bug）。
            var unityApiOk = probe != null;

            if (probe != null)
            {
                UnityEngine.Object.DestroyImmediate(probe);
                probe = null;
            }

            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"ok\":true,");
            sb.Append("\"op\":\"selftest\",");
            sb.Append("\"steps\":").Append(totalSteps).Append(',');
            sb.Append("\"stepCostMs\":").Append(stepCostMs).Append(',');
            sb.Append("\"preciseCost\":").Append(preciseCost ? "true" : "false").Append(',');
            sb.Append("\"ticks\":").Append(Ticks).Append(',');
            sb.Append("\"wallMs\":").Append(wall.ElapsedMilliseconds).Append(',');
            sb.Append("\"budgetMs\":").Append(EffectiveBudgetMs(AnimBridgeSettings.instance.frameBudgetMs)).Append(',');
            sb.Append("\"budgetSource\":\"").Append(budgetOverrideMs.HasValue ? "request" : "settings").Append("\",");
            sb.Append("\"maxTickMs\":").Append(MaxTickMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"overBudgetTicks\":").Append(OverBudgetTicks).Append(',');
            sb.Append("\"stepCostEmaMs\":").Append(StepCostEmaMs.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"mainThreadId\":").Append(mainThreadId).Append(',');
            sb.Append("\"jobThreadId\":").Append(managedThreadId).Append(',');
            sb.Append("\"sameThread\":").Append(managedThreadId == mainThreadId ? "true" : "false").Append(',');
            sb.Append("\"unityApiOk\":").Append(unityApiOk ? "true" : "false").Append(',');
            sb.Append("\"unityVersion\":\"").Append(Escape(Application.unityVersion)).Append("\",");
            sb.Append("\"probeObject\":\"").Append(Escape(goName)).Append("\",");
            sb.Append("\"editorFrameCount\":").Append(Time.frameCount);
            sb.Append('}');
            return sb.ToString();
        }

        static string Escape(string s) => s == null ? string.Empty : s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    /// <summary>
    /// 实测桥自身的运行开销。整体在主线程执行，所以测到的就是编辑器实际付出的代价。
    ///
    /// 空闲路径的判空只有几纳秒，直接计时会被 `Stopwatch` 自身与循环开销淹没，
    /// 因此用「同一循环跑两遍、相减」的办法把它们扣掉。
    /// </summary>
    public sealed class StatsJob : BridgeJob
    {
        const int ProbeIterations = 2_000_000;

        bool done;
        double baselineNsPerIter;
        double idleNsPerIter;
        long probeAllocatedBytes;
        int baselineSink;
        int idleSink;

        public override bool HasMore => !done;

        public override void Step()
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();

            // 第一遍：空循环，量出「循环本身」的每次迭代成本。
            var t0 = Stopwatch.GetTimestamp();
            for (var i = 0; i < ProbeIterations; i++)
            {
                baselineSink++;
            }

            var t1 = Stopwatch.GetTimestamp();

            // 第二遍：同样的循环，多一次队列判空。
            for (var i = 0; i < ProbeIterations; i++)
            {
                if (AnimBridge.IdleCheck())
                {
                    idleSink++;
                }
            }

            var t2 = Stopwatch.GetTimestamp();
            var allocAfter = GC.GetAllocatedBytesForCurrentThread();

            var toNs = 1e9 / Stopwatch.Frequency / ProbeIterations;
            baselineNsPerIter = (t1 - t0) * toNs;
            idleNsPerIter = (t2 - t1) * toNs;
            probeAllocatedBytes = allocAfter - allocBefore;

            done = true;
        }

        protected override string Build()
        {
            // 把 sink 读进输出，防止编译器把整个循环优化掉。
            var checksum = baselineSink + idleSink;

            var isolatedNs = Math.Max(0.0, idleNsPerIter - baselineNsPerIter);
            var tickHz = AnimBridge.DrainIntervalMsEma > 0 ? 1000.0 / AnimBridge.DrainIntervalMsEma : 0.0;

            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"ok\":true,");
            sb.Append("\"op\":\"stats\",");
            sb.Append("\"uptimeMs\":").Append(AnimBridge.UptimeMs).Append(',');
            sb.Append("\"drainCalls\":").Append(AnimBridge.DrainCalls).Append(',');
            sb.Append("\"drainIntervalMs\":").Append(AnimBridge.DrainIntervalMsEma.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"drainHz\":").Append(tickHz.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"jobsCompleted\":").Append(AnimBridge.JobsCompleted).Append(',');
            sb.Append("\"jobTicks\":").Append(AnimBridge.JobTicks).Append(',');
            sb.Append("\"jobBusyMs\":").Append((AnimBridge.JobBusyTicks * 1000.0 / Stopwatch.Frequency).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"idleProbe\":{");
            sb.Append("\"iterations\":").Append(ProbeIterations).Append(',');
            sb.Append("\"baselineNsPerIter\":").Append(baselineNsPerIter.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"idleNsPerIter\":").Append(idleNsPerIter.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"isolatedNsPerCall\":").Append(isolatedNs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"allocatedBytes\":").Append(probeAllocatedBytes);
            sb.Append("},");
            sb.Append("\"idleCostNsPerSecond\":").Append((isolatedNs * tickHz).ToString("F0", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append("\"settingsBudgetMs\":").Append(AnimBridgeSettings.instance.frameBudgetMs).Append(',');
            sb.Append("\"processThreads\":").Append(Process.GetCurrentProcess().Threads.Count).Append(',');
            sb.Append("\"checksum\":").Append(checksum);
            sb.Append('}');
            return sb.ToString();
        }
    }

    /// <summary>
    /// 强制刷新资产数据库 —— **把"等 Unity 自己发现文件变了"这件事变成确定性的**。
    ///
    /// 为什么必须有它：外部写盘之后，Unity 不一定会重新导入（实测它不获得焦点时就完全不扫）。
    /// 于是调用方只能"写盘 → 猜多久 → 量"，而量到的常常是**上一版**的读数 ——
    /// 迭代就会变成瞎猜。`AssetDatabase.ImportAsset` 是**同步**的：返回时导入已经完成。
    ///
    ///   `{op:"refresh"}`              → 全库 Refresh（扫出新文件）
    ///   `{op:"refresh", path:"..."}`  → 只强制导入那一个资产（快得多）
    /// </summary>
    public sealed class RefreshJob : BridgeJob
    {
        readonly string path;
        bool done;
        string error;
        string fullPath;
        bool imported;
        double ms;

        public RefreshJob(string path)
        {
            this.path = path;
        }

        public override bool HasMore => !done;

        public override void Step()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (string.IsNullOrEmpty(path))
                {
                    AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                }
                else
                {
                    // 传绝对路径也能工作，但 ImportAsset 要的是 "Assets/..." 形式的相对路径
                    fullPath = path.Replace('\\', '/');
                    var i = fullPath.IndexOf("/Assets/", StringComparison.OrdinalIgnoreCase);
                    if (i >= 0)
                    {
                        fullPath = fullPath.Substring(i + 1);
                    }
                    else if (fullPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        // 已经是相对路径
                    }
                    else
                    {
                        throw new ArgumentException($"路径必须在 Assets 下：{path}");
                    }

                    if (!File.Exists(Path.Combine(
                            Path.GetDirectoryName(Application.dataPath) ?? ".", fullPath)))
                    {
                        throw new FileNotFoundException($"磁盘上没有这个文件：{fullPath}");
                    }

                    AssetDatabase.ImportAsset(fullPath, ImportAssetOptions.ForceUpdate);
                    imported = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(fullPath) != null;
                }
            }
            catch (Exception e)
            {
                error = e.Message;
            }

            sw.Stop();
            ms = sw.Elapsed.TotalMilliseconds;
            done = true;
        }

        protected override string Build()
        {
            var sb = new StringBuilder();
            sb.Append('{');
            if (error == null)
            {
                sb.Append("\"ok\":true,\"op\":\"refresh\",");
                sb.Append("\"path\":\"").Append(AnimBridge.Escape(fullPath ?? "")).Append("\",");
                sb.Append("\"imported\":").Append(imported ? "true" : "false").Append(',');
                sb.Append("\"ms\":").Append(ms.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append("\"ok\":false,\"op\":\"refresh\",");
                sb.Append("\"path\":\"").Append(AnimBridge.Escape(path ?? "")).Append("\",");
                sb.Append("\"error\":\"").Append(AnimBridge.Escape(error)).Append('"');
            }

            sb.Append('}');
            return sb.ToString();
        }
    }

    #endregion
}

namespace AnimBridgeInternal
{
    /// <summary>
    /// 工程内桥。后台线程负责收发，主线程负责执行。
    /// 空闲时对编辑器的影响只有 EditorApplication.update 里的一次队列判空。
    /// </summary>
    [InitializeOnLoad]
    public static class AnimBridge
    {
        #region 架构常量与静态状态

        /// <summary>架构常量：固定监听端口，不做配置、不做回退。</summary>
        public const int Port = 47823;

        /// <summary>协议版本，客户端据此判断兼容。</summary>
        public const string ProtocolVersion = "1";

        const int ClientIoTimeoutMs = 120000;

        /// <summary>
        /// 作业连续多少帧没有推进就判定为卡死。按编辑器空闲 ~20 Hz 算，240 帧约 12 秒。
        /// 正常情况下永远不该触发——前进保证决定了每帧至少推进一步。
        /// </summary>
        const int MaxStalledTicks = 240;

        static readonly ConcurrentQueue<BridgeJob> Pending = new ConcurrentQueue<BridgeJob>();
        static TcpListener listener;
        static Thread acceptThread;
        static volatile bool running;
        static BridgeJob current; // 只由主线程访问
        static int mainThreadId;
        static AnimBridgeSettings settings; // 惰性绑定，避免每帧走 ScriptableSingleton 查找

        // 诊断计数。只由主线程写，读也从主线程（stats 作业）发生。
        static readonly Stopwatch uptime = Stopwatch.StartNew();
        static long drainCalls;
        static long jobTicks;
        static long jobBusyTicks;
        static long jobsCompleted;
        static long lastDrainTs;
        static double drainIntervalMsEma;

        internal static long UptimeMs => uptime.ElapsedMilliseconds;
        internal static long DrainCalls => drainCalls;
        internal static long JobTicks => jobTicks;
        internal static long JobBusyTicks => jobBusyTicks;
        internal static long JobsCompleted => jobsCompleted;
        internal static double DrainIntervalMsEma => drainIntervalMsEma;

        /// <summary>
        /// 空闲路径里的那次判空。单独暴露出来是为了让 stats 能把它放进紧循环里实测，
        /// 而不是靠猜。注意它必须与 <see cref="Drain"/> 里用的是同一个操作。
        /// </summary>
        internal static bool IdleCheck() => Pending.IsEmpty;

        // 不变量：后台半绝不调用 Unity API。
        // 下面这些值全部在主线程的静态构造里取好，后台线程只读缓存。
        static string cachedUnityVersion;
        static string cachedProjectPath;

        /// <summary>当前设置；每帧只读该引用上的一个字段，空闲开销可忽略。</summary>
        static AnimBridgeSettings Settings => settings != null ? settings : (settings = AnimBridgeSettings.instance);

        static AnimBridge()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;

            // 在主线程把 Unity API 的结果取好，之后后台线程只看这些字段。
            settings = AnimBridgeSettings.instance;
            cachedUnityVersion = Application.unityVersion;
            cachedProjectPath = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

            // 域重载后静态构造会再跑一次，先把上一轮可能残留的监听收掉。
            StopListener();
            EditorApplication.update -= Drain;

            EditorApplication.update += Drain;
            EditorApplication.quitting += StopListener;
            AssemblyReloadEvents.beforeAssemblyReload += StopListener;

            StartListener();
        }

        #endregion

        #region 后台半：监听与收发

        // ---------------------------------------------------------------- 后台半

        static void StartListener()
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
            }
            catch (Exception e)
            {
                Debug.LogError($"[AnimBridge] 无法绑定 127.0.0.1:{Port} —— {e.Message}\n" +
                               "端口是架构常量。请找出占用该端口的进程后重启 Unity。");
                listener = null;
                return;
            }

            running = true;
            acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "AnimBridge.Accept",
            };
            acceptThread.Start();

            if (Settings.logStartup)
            {
                Debug.Log($"[AnimBridge] 监听中 127.0.0.1:{Port}（协议 v{ProtocolVersion}）");
            }
        }

        static void StopListener()
        {
            running = false;
            try { listener?.Stop(); } catch { /* 关闭中，忽略 */ }
            listener = null;
        }

        static void AcceptLoop()
        {
            while (running)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    return; // 监听器被关闭，正常退出
                }

                ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
            }
        }

        /// <summary>在后台线程上处理一次连接：读请求 → 入队 → 等结果 → 回写。</summary>
        static void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = ClientIoTimeoutMs;
                    client.SendTimeout = ClientIoTimeoutMs;

                    var request = ReadAll(client);
                    var parsed = Parse(request);

                    if (Settings.logRequests)
                    {
                        Debug.Log($"[AnimBridge] → {parsed.op}（后台线程 {Thread.CurrentThread.ManagedThreadId}）");
                    }

                    string response;
                    if (parsed.op == "ping")
                    {
                        // 在线探测走快路径：不回主线程，连接成功即证明桥活着。
                        response = PingJson();
                    }
                    else if (parsed.op == "selftest")
                    {
                        response = RunOnMainThread(new SelfTestJob(
                            parsed.steps,
                            parsed.stepCostMs,
                            mainThreadId,
                            parsed.budgetMs > 0 ? parsed.budgetMs : (int?)null,
                            parsed.preciseCost));
                    }
                    else if (parsed.op == "stats")
                    {
                        response = RunOnMainThread(new StatsJob());
                    }
                    else if (parsed.op == "sample")
                    {
                        response = RunOnMainThread(new SampleJob(parsed));
                    }
                    else if (parsed.op == "refresh")
                    {
                        // 同步导入：返回时 Unity 已经读到了盘上的新内容。
                        // 没有它，外部写完只能"猜多久"，量到的常常是上一版。
                        response = RunOnMainThread(new RefreshJob(parsed.path));
                    }
                    else
                    {
                        response = ErrorJson($"未知 op: {parsed.op}");
                    }

                    var bytes = Encoding.UTF8.GetBytes(response);
                    client.GetStream().Write(bytes, 0, bytes.Length);
                    client.GetStream().Flush();
                    try { client.Client.Shutdown(SocketShutdown.Both); } catch { /* 忽略 */ }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[AnimBridge] 处理连接失败: {e.Message}");
                }
            }
        }

        /// <summary>把作业交给主线程，并在本（后台）线程等待结果。</summary>
        static string RunOnMainThread(BridgeJob job)
        {
            Pending.Enqueue(job);
            if (!job.Done.Wait(ClientIoTimeoutMs))
            {
                return ErrorJson("主线程在超时前没有执行该作业——update 钩子可能未触发");
            }

            return job.Response;
        }

        /// <summary>读到 EOF 得到一个完整请求（客户端发送后关闭发送方向）。</summary>
        static string ReadAll(TcpClient client)
        {
            var buffer = new byte[8192];
            using (var ms = new MemoryStream())
            {
                var stream = client.GetStream();
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ms.Write(buffer, 0, read);
                }

                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static BridgeRequest Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new BridgeRequest { op = string.Empty };
            }

            try
            {
                var request = JsonUtility.FromJson<BridgeRequest>(json);
                return request ?? new BridgeRequest { op = string.Empty };
            }
            catch
            {
                return new BridgeRequest { op = string.Empty };
            }
        }

        #endregion

        #region 主线程半：帧预算分片

        // ---------------------------------------------------------------- 主线程半

        /// <summary>
        /// 主线程唯一入口。空闲时只做一次队列判空，这是桥对编辑器的全部常态开销。
        /// </summary>
        static void Drain()
        {
            // 记录 update 的实际间隔，stats 用它换算「每秒空闲开销」。
            var now = Stopwatch.GetTimestamp();
            if (lastDrainTs != 0)
            {
                var gapMs = (now - lastDrainTs) * 1000.0 / Stopwatch.Frequency;
                drainIntervalMsEma = drainIntervalMsEma <= 0 ? gapMs : drainIntervalMsEma * 0.99 + gapMs * 0.01;
            }

            lastDrainTs = now;
            drainCalls++;

            if (current == null)
            {
                if (Pending.IsEmpty || !Pending.TryDequeue(out current))
                {
                    return; // 空闲出口：到这里为止就是桥的常态开销
                }
            }

            var job = current;
            jobTicks++;

            var budget = job.EffectiveBudgetMs(Settings.frameBudgetMs);
            var start = Stopwatch.GetTimestamp();
            var toMs = 1000.0 / Stopwatch.Frequency;
            var stepsThisTick = 0;
            var tickExempt = false;

            while (job.HasMore)
            {
                var elapsedMs = (Stopwatch.GetTimestamp() - start) * toMs;
                if (elapsedMs >= budget)
                {
                    break;
                }

                // 准入判断：用实测步长估计「下一步还负担得起吗」。
                //
                // **必须只在「本帧已经做过至少一步」之后才生效。**
                // 否则当步长估计超过预算时（例如 3ms 的步配 3ms 的预算——忙等实测总会
                // 略微超出），每一帧都会在任何一步开始之前就被拒绝，作业永远不推进。
                // 这个前进保证是硬性的：只要还有活，每帧至少推进一步。
                if (stepsThisTick > 0
                    && job.StepCostEmaMs > 0
                    && elapsedMs + job.StepCostEmaMs > budget)
                {
                    break;
                }

                var stepStart = Stopwatch.GetTimestamp();
                if (job.CurrentStepIsExempt)
                {
                    tickExempt = true; // 巨步（资产加载/序列化）不该把健康指标染红
                }

                job.Step();
                stepsThisTick++;
                job.RecordStepCost((Stopwatch.GetTimestamp() - stepStart) * toMs);
            }

            var tickMs = (Stopwatch.GetTimestamp() - start) * toMs;
            jobBusyTicks += Stopwatch.GetTimestamp() - start;
            job.RecordTick(tickMs);
            job.NoteProgress(stepsThisTick > 0);

            if (tickMs > budget && !tickExempt)
            {
                job.OverBudgetTicks++;
            }

            // 停滞兜底：正常情况下永远不该触发。留它是为了让「作业不推进」以明确错误
            // 结束，而不是把调用方挂到超时。
            if (job.StalledTicks > MaxStalledTicks)
            {
                current = null;
                job.Fail($"作业连续 {job.StalledTicks} 帧没有推进（预算 {budget} ms，"
                         + $"实测步长 EMA {job.StepCostEmaMs:F3} ms）——前进保证被破坏，请检查 Drain 的分片逻辑");
                job.Dispose();
                return;
            }

            if (job.HasMore)
            {
                return; // 让出这一帧，下一帧继续
            }

            current = null;
            jobsCompleted++;
            job.Finish();  // 唤醒后台线程回写
            job.Dispose(); // 主线程上释放预览场景等资源
        }

        #endregion

        #region 辅助

        // ---------------------------------------------------------------- 辅助

        internal static string ErrorJson(string message)
        {
            return "{\"ok\":false,\"error\":\"" + Escape(message) + "\"}";
        }

        /// <summary>在线探测。可在后台线程调用：只读主线程预先取好的缓存字段。</summary>
        static string PingJson()
        {
            return "{"
                   + "\"ok\":true,"
                   + "\"op\":\"ping\","
                   + "\"protocol\":\"" + ProtocolVersion + "\","
                   + "\"port\":" + Port + ","
                   + "\"unityVersion\":\"" + Escape(cachedUnityVersion) + "\","
                   + "\"projectPath\":\"" + Escape(cachedProjectPath) + "\","
                   + "\"mainThreadId\":" + mainThreadId + ","
                   + "\"queued\":" + Pending.Count
                   + "}";
        }

        internal static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }

            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
        }

        #endregion
    }
}

namespace AnimBridgeInternal
{
    /// <summary>
    /// ScriptableSingleton 不会因为 Inspector 里的修改自动落盘，这里补上。
    /// 没有它，Inspector 里改的 frameBudgetMs 会在域重载后悄悄回到默认值。
    /// </summary>
    [CustomEditor(typeof(AnimBridgeSettings))]
    public class AnimBridgeSettingsEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            var settings = (AnimBridgeSettings)target;
            if (GUI.changed)
            {
                settings.SaveSettings();
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                $"监听端口 {AnimBridge.Port} 是架构常量，不可配置。\n" +
                "frameBudgetMs 决定主线程每帧最多为桥工作多久；调小更跟手，调大长任务更快。",
                MessageType.Info);
        }
    }
}

namespace AnimBridgeInternal
{
    /// <summary>
    /// 把设置放进 <b>Edit → Project Settings → AnimBridge</b>。
    ///
    /// 之前只给了"菜单选中资产"的入口，而 ScriptableSingleton 的资产落在
    /// ProjectSettings/ 下、不进 Project 窗口——结果就是找不到。项目级工具参数
    /// 本来就该放在设置页里。
    /// </summary>
    static class AnimBridgeSettingsProvider
    {
        internal const string SettingsPath = "Project/AnimBridge";

        [SettingsProvider]
        public static SettingsProvider Create()
        {
            return new SettingsProvider(SettingsPath, SettingsScope.Project)
            {
                label = "AnimBridge",
                keywords = new[] { "AnimBridge", "budget", "frame", "port", "unity", "anim" },
                guiHandler = _ =>
                {
                    var settings = AnimBridgeSettings.instance;
                    var so = new SerializedObject(settings);
                    so.Update();

                    EditorGUILayout.LabelField("主线程预算", EditorStyles.boldLabel);
                    EditorGUILayout.PropertyField(so.FindProperty("frameBudgetMs"), new GUIContent("Frame Budget (ms)"));
                    EditorGUILayout.HelpBox(
                        "主线程每帧最多为桥工作多少毫秒。\n\n" +
                        "编辑器空闲时 update 只有约 20 Hz，所以把预算调得越小，长作业的总耗时反而成倍拉长——\n" +
                        "分片只限制「每帧占多少」，不改变「帧来得多快」。\n\n" +
                        "单步微秒级的真实采样作业，8 ms 通常一帧就跑完；\n" +
                        "批量采样（几千步）用请求里的 budgetMs 临时调大更合适。",
                        MessageType.Info);

                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("日志", EditorStyles.boldLabel);
                    EditorGUILayout.PropertyField(so.FindProperty("logRequests"), new GUIContent("记录每次请求"));
                    EditorGUILayout.PropertyField(so.FindProperty("logStartup"), new GUIContent("启动时打印端口"));

                    if (so.ApplyModifiedProperties())
                    {
                        settings.SaveSettings();
                    }

                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("只读", EditorStyles.boldLabel);
                    using (new EditorGUI.DisabledScope(true))
                    {
                        EditorGUILayout.IntField("Port", AnimBridge.Port);
                        EditorGUILayout.TextField("Protocol", AnimBridge.ProtocolVersion);
                        EditorGUILayout.LongField("Uptime (ms)", AnimBridge.UptimeMs);
                        EditorGUILayout.LongField("update calls", AnimBridge.DrainCalls);
                        EditorGUILayout.LongField("jobs completed", AnimBridge.JobsCompleted);
                    }

                    EditorGUILayout.HelpBox(
                        $"端口 {AnimBridge.Port} 是架构常量，不可配置、不回退。",
                        MessageType.None);
                },
            };
        }
    }
}

namespace AnimBridgeInternal
{
    /// <summary>菜单入口：设置页、Inspector、本地自检。</summary>
    public static class AnimBridgeMenu
    {
        [MenuItem("Tools/AnimBridge/Settings (Project Settings)")]
        public static void OpenProjectSettings()
        {
            SettingsService.OpenProjectSettings(AnimBridgeSettingsProvider.SettingsPath);
        }

        [MenuItem("Tools/AnimBridge/Select settings asset in Inspector")]
        public static void SelectSettingsAsset()
        {
            Selection.activeObject = AnimBridgeSettings.instance;
            EditorGUIUtility.PingObject(AnimBridgeSettings.instance);
        }

        [MenuItem("Tools/AnimBridge/Run local self-test (no network)")]
        public static void PingSelfTest()
        {
            var job = new SelfTestJob(20, 2, Thread.CurrentThread.ManagedThreadId);
            while (job.HasMore)
            {
                job.Step();
            }

            job.Finish();
            Debug.Log("[AnimBridge] 本地自检（不经网络）: " + job.Response);
        }
    }
}
