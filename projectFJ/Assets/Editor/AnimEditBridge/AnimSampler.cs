// AnimSampler —— 工程内采集脚本
//
// 唯一职责：把姿态变成数字。输出严格遵循 DESIGN.md §2 / §3 的数据契约：
//   · 三段分离：hierarchy（纯结构）。bones（身份+标量）。byName（名字↔下标）
//   · 逐帧 = 帧轴 + 帧块，块内平铺数组按 bones 下标对齐
//   · muscles / muscleByName / muscleValues，requested-actual-clamped 三者并存
//   · curves 携带各自的键位（含帧号），帧号是键位与采样的唯一纽带
//
// 不做任何几何或分析——那是插件侧的事。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AnimBridgeInternal
{
    /// <summary>
    /// 采集作业。<see cref="Step"/> 每次只做一小段，由 AnimBridge 的帧预算控制每帧做多少。
    ///
    /// 四个阶段：<b>准备 → 标定（可选）→ 逐帧采样 → 序列化</b>。
    /// 其中「准备」与「序列化」是一次性巨步，通过 <see cref="CurrentStepIsExempt"/> 声明豁免预算。
    ///
    /// <b>本作业只测量、只报告，不做任何模型拟合。</b>三条肌肉怎么复合成一个旋转、目标可不可达，
    /// 全是插件侧的事（DESIGN.md §1）。组合探针只把「写了什么 → 骨骼变成了什么」原样导出。
    ///
    /// 实测成本（54 骨骼 / 95 肌肉）：一帧一步 ≈ <b>30 µs</b>，比 8 ms 帧预算小 264 倍；
    /// 其中读骨骼占 74%、`GetHumanPose` 18%、曲线求值 7.5%、`SetHumanPose` 仅 0.7%。
    /// </summary>
    public sealed class SampleJob : BridgeJob
    {
        #region 字段

        /**
         * 肌肉值与请求值的容差，超过即判定被夹取。
         *
         * 实测定标（Left Arm Down-Up，Peasant Girl rig）：
         *   请求 −1.200000000 → 实得 −1.199870000   差 1.3e-4
         *   请求  1.200000000 → 实得  1.200078000   差 7.8e-5
         *   全肌肉最大残差（poseResidual）约 1.0e-3（Twist 类肌肉不回环是 Unity 的已知行为）
         *
         * 原来的 1e-5 比噪声底还小 13 倍，导致**每条肌肉都被误判为夹取**，
         * 把「夹取永远可见」这个设计支柱变成了噪声。取 5e-3：
         * 高于噪声底（1e-3）5 倍，低于真实夹取（典型 ≥0.09）约 20 倍。
         *
         * 需要更细的判据时看 `poseResidual`——它给的是原始量级，不是布尔。
         */
        const float ClampEpsilon = 5e-3f;

        /** 单次请求允许的最大采样帧数，防止一条请求把队列占死。 */
        const int MaxFrames = 20000;

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        enum Phase { Prepare, Calibrate, Sample, Serialize, Done }

        readonly BridgeRequest req;

        Phase phase = Phase.Prepare;
        string fatal;

        // ── 资产与骨架 ────────────────────────────────────────────────
        Scene previewScene;
        GameObject instance;
        Animator animator;
        HumanPoseHandler handler;
        AnimationClip clip;
        AvatarMask mask;

        // 本 rig 实际存在的 humanoid 骨骼。下标 i ↔ BoneIndex[i]（HumanBodyBones 值）
        readonly List<int> BoneIndex = new List<int>();
        readonly List<Transform> BoneTransform = new List<Transform>();
        readonly Dictionary<Transform, int> IndexOfTransform = new Dictionary<Transform, int>();
        readonly List<int> BoneParent = new List<int>();      // 父骨骼在本表中的下标；-1 = 根
        readonly List<string> BoneName = new List<string>();
        readonly List<string> BonePart = new List<string>();
        readonly List<string> BoneSegTo = new List<string>();
        readonly List<float> BoneSegLen = new List<float>();  // NaN = 无段
        readonly List<Vector3> BindLocalPos = new List<Vector3>();
        readonly List<Quaternion> BindLocalRot = new List<Quaternion>();
        readonly List<List<int>> BoneChildren = new List<List<int>>();
        readonly List<int> Roots = new List<int>();

        // ── 肌肉 ──────────────────────────────────────────────────────
        int[] MuscleBone;                 // 肌肉 → 骨骼下标；-1 = 不在范围内
        AnimationCurve[] MuscleCurve;     // 肌肉 → 曲线（可能为 null）
        string[] MuscleAttr;              // 肌肉 → .anim 里实际的 attribute 名（可写句柄）
        float[] OverrideDelta;            // 覆盖增量，**按肌肉下标预先解析好**（见 CollectMuscles）
        int[] OverrideIdx;                // overrideMuscles 解析出的肌肉下标；逐帧覆盖按这个顺序取值
        Dictionary<string, int> MuscleIndexByName;  // 名称 → 肌肉下标；两种写法都登记
        AnimationCurve[] RootCurves;      // RootT.x/y/z, RootQ.x/y/z/w

        /** 输出的肌肉（内部下标），以及内部下标 → 输出下标；-1 = 不输出。 */
        readonly List<int> MuscleOut = new List<int>();
        readonly int[] MuscleOutOf = new int[128];

        // ── 骨骼 ↔ 肌肉归属 ───────────────────────────────────────────
        /** 骨骼 → 它的输出肌肉下标。骨骼 id 与 muscles[].bone 双向指向。 */
        List<int>[] BoneMuscleOut;

        /**
         * 骨骼 → 子树结束下标。子树 = [i, SubtreeEnd[i])。
         * 这是 DFS 前序编号的直接收益：「改这根骨骼要连带处理整条子链」变成一次区间取用。
         */
        int[] SubtreeEnd;

        // ── 标定：只做测量，不做拟合 ──────────────────────────────────
        //
        // 桥的职责到此为止：把「我写了这组值 → 骨骼变成这样」原样报出去。
        // 轴怎么组合、模型残差多大、目标是否可达——全部是插件侧的事（DESIGN.md §1：
        // 「凡是能离线算的，一律不放 Unity」）。
        Vector3[] MuscleAxis;         // 输出下标 → rest 系下的转轴（单位向量）
        float[] MuscleSlope;          // 输出下标 → 正侧斜率（度/单位）
        float[] MuscleSlopeNeg;       // 输出下标 → 负侧斜率（度/单位）
        float[] MuscleLimitMin;       // 输出下标 → 限位下界（度）
        float[] MuscleLimitMax;       // 输出下标 → 限位上界（度）
        bool[] MuscleLimitIsDefault;  // 限位是否来自 HumanTrait 默认值
        int[] MuscleCurveId;          // 输出下标 → 曲线 id；-1 = 该肌肉在 clip 里没有曲线

        // 组合探针的原始观测。每条 = 「把这几条肌肉设成这几个值 → 该骨骼的局部旋转」。
        // 插件拿它去拟合复合形式——Unity 用的是 swing-twist 分解，不是三轴相乘
        // （单肌肉、单扭转+单摆动都是乘积的特例，所以只有这一组观测能区分两者）。
        readonly List<int> ProbeBone = new List<int>();
        readonly List<int[]> ProbeMuscles = new List<int[]>();
        readonly List<float[]> ProbeValues = new List<float[]>();
        readonly List<Quaternion> ProbeRot = new List<Quaternion>();

        int CalibEvaluations;         // 姿态评估次数
        int calibMs;

        /** 标定探针的步长。太小会被数值噪声淹没，太大会撞上限位。 */
        const float CalibDelta = 0.1f;

        /** .anim 里没有对应曲线的肌肉数；应当为 0，否则 AI 按名字下的指令写不进去。 */
        int MuscleUnmatched;

        // ── 采样计划 ──────────────────────────────────────────────────
        readonly List<float> ShotTimes = new List<float>();
        readonly List<int> ShotFrames = new List<int>();
        readonly List<int> FrameKeyCount = new List<int>();
        readonly Dictionary<int, int> KeysPerFrame = new Dictionary<int, int>();
        int cursor;
        int frameOffset;
        int totalFrames;

        // ── 采集结果（按帧顺序） ──────────────────────────────────────
        readonly List<float[]> RequestedMuscles = new List<float[]>();
        readonly List<float[]> ActualMuscles = new List<float[]>();
        readonly List<int[]> ClampedMuscles = new List<int[]>();
        readonly List<float> PoseResidual = new List<float>();
        readonly List<float[]> LqOut = new List<float[]>();
        readonly List<float[]> WqOut = new List<float[]>();
        readonly List<float[]> WpOut = new List<float[]>();

        // ── 曲线键位 ──────────────────────────────────────────────────
        readonly List<string> CurveNames = new List<string>();
        readonly List<int> CurveBone = new List<int>();
        readonly List<int> CurveMuscle = new List<int>(); // 曲线 → 输出肌肉下标；-1 = 非肌肉曲线
        readonly List<Keyframe[]> CurveKeys = new List<Keyframe[]>();

        // ── 成本 ──────────────────────────────────────────────────────
        //
        // 用 Stopwatch 累加到**微秒**。原来用 `(int)DateTime.UtcNow…TotalMilliseconds`
        // 每帧累加，单帧不到 1 ms 时全部截成 0 —— 那个字段等于没用，也答不了
        // 「预算该怎么切」这个问题。
        int prepareMs;
        int serializeMs;
        readonly Stopwatch sw = new Stopwatch();
        double evalCurvesUs;
        double setPoseUs;
        double getPoseUs;
        double readBonesUs;
        double sampleUs;
        readonly List<string> BudgetExempt = new List<string>();

        /** 读 Stopwatch 的微秒数。用 ElapsedTicks 换算，避免依赖 TotalMicroseconds（.NET 版本参差）。 */
        static double Us(Stopwatch s) => s.ElapsedTicks * 1e6 / Stopwatch.Frequency;

        /** 全 0 肌肉读回的最大残差；必须 ≈0，否则绑定姿态没真正生效，段长不可信。 */
        float BindMaxMuscle;

        #endregion

        #region 生命周期

        public SampleJob(BridgeRequest request)
        {
            req = request;
        }

        public override bool HasMore => phase != Phase.Done;

        /// <summary>
        /// prepare（资产加载 + 实例化，实测 4~11 ms）与 serialize 是一次性巨步，
        /// 不受帧预算约束——它们超支是设计如此，不该计入 otal 超支帧数。
        /// </summary>
        public override bool CurrentStepIsExempt =>
            phase == Phase.Prepare || phase == Phase.Serialize;

        public override void Step()
        {
            switch (phase)
            {
                case Phase.Prepare:
                    Prepare();
                    if (fatal != null)
                    {
                        phase = Phase.Done;
                        break;
                    }

                    // 标定是可选的：它只依赖 bind 姿态，与帧无关
                    phase = req.calibrate && MuscleOut.Count > 0 ? Phase.Calibrate : Phase.Sample;
                    break;

                case Phase.Calibrate:
                    Calibrate();
                    phase = fatal == null ? Phase.Sample : Phase.Done;
                    break;

                case Phase.Sample:
                    // 每帧只采一个点：让帧预算能均匀地切分工作
                    if (cursor >= ShotTimes.Count)
                    {
                        phase = Phase.Serialize;
                        break;
                    }

                    SampleOne(cursor);
                    cursor++;
                    if (cursor >= ShotTimes.Count)
                    {
                        phase = Phase.Serialize;
                    }

                    break;

                case Phase.Serialize:
                    // 序列化是一次性的巨步，标记为豁免
                    BudgetExempt.Add("serialize");
                    phase = Phase.Done;
                    break;

                default:
                    break;
            }
        }

        #endregion

        #region ① 准备

        // ══════════════════════════════════════════════════════════════
        // 准备
        // ══════════════════════════════════════════════════════════════

        void Prepare()
        {
            var t0 = DateTime.UtcNow;

            try
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(req.model);
                if (prefab == null)
                {
                    fatal = $"加载不到模型 prefab：{req.model}";
                    return;
                }

                clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(req.clip);
                if (clip == null)
                {
                    fatal = $"加载不到动画 clip：{req.clip}";
                    return;
                }

                if (!string.IsNullOrEmpty(req.mask))
                {
                    mask = AssetDatabase.LoadAssetAtPath<AvatarMask>(req.mask);
                    if (mask == null)
                    {
                        fatal = $"加载不到 AvatarMask：{req.mask}";
                        return;
                    }
                }

                // 资产加载与实例化是巨步，不受帧预算约束
                BudgetExempt.Add("assetLoad");
                BudgetExempt.Add("instantiate");

                previewScene = EditorSceneManager.NewPreviewScene();
                instance = UnityEngine.Object.Instantiate(prefab);
                instance.hideFlags = HideFlags.HideAndDontSave;
                EditorSceneManager.MoveGameObjectToScene(instance, previewScene);

                animator = instance.GetComponent<Animator>();
                if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
                {
                    fatal = "模型没有 humanoid Avatar（Animator.avatar.isHuman 为 false）";
                    return;
                }

                // SKILL 中已验证可用的唯一可靠路径
                animator.enabled = true;
                animator.Rebind();
                handler = new HumanPoseHandler(animator.avatar, animator.transform);

                CollectBones();
                if (BoneIndex.Count == 0)
                {
                    fatal = "没有采集到任何 humanoid 骨骼";
                    return;
                }

                BuildHierarchy();
                ApplyMaskScope();
                if (fatal != null)
                {
                    return;
                }

                // id 必须在 mask 收窄之后再编：收窄会改变父子关系（越界的骨骼变成新根）
                RenumberDfs();
                if (fatal != null)
                {
                    return;
                }

                CaptureBind();
                ComputeSegments();
                CollectMuscles();
                CollectCurves();
                ComputePlan();
            }
            catch (Exception e)
            {
                fatal = $"准备阶段失败：{e.GetType().Name}: {e.Message}";
            }

            prepareMs = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
        }

        void CollectBones()
        {
            var count = HumanTrait.BoneCount;
            for (var i = 0; i < count; i++)
            {
                var bone = (HumanBodyBones)i;
                if (bone == HumanBodyBones.LastBone)
                {
                    break;
                }

                var tr = animator.GetBoneTransform(bone);
                if (tr == null)
                {
                    continue;
                }

                IndexOfTransform[tr] = BoneIndex.Count;
                BoneIndex.Add(i);
                BoneTransform.Add(tr);
                BoneName.Add(HumanTrait.BoneName[i]);
                BonePart.Add(PartOf(bone));
                BoneSegLen.Add(float.NaN);
                BoneSegTo.Add(string.Empty);
                BindLocalPos.Add(Vector3.zero);
                BindLocalRot.Add(Quaternion.identity);
                BoneChildren.Add(new List<int>());
                BoneParent.Add(-1);
            }

            // 本 rig 实际存在的肌肉总数（mask 收窄<b>之前</b>），供 scope 对照
            var rigBones = new HashSet<int>(BoneIndex);
            MuscleTotalInRig = 0;
            for (var m = 0; m < HumanTrait.MuscleCount; m++)
            {
                if (rigBones.Contains(HumanTrait.BoneFromMuscle(m)))
                {
                    MuscleTotalInRig++;
                }
            }
        }

        /// <summary>mask 收窄前，本 rig 实际存在的肌肉条数。</summary>
        int MuscleTotalInRig;

        void BuildHierarchy()
        {
            // 父 = 向上找到的第一个「也是 humanoid 骨骼」的 transform。
            // 用 transform 层级而非 humanoid 语义表——FK 的恒等式走的就是 transform 层级。
            for (var i = 0; i < BoneTransform.Count; i++)
            {
                var p = BoneTransform[i].parent;
                while (p != null && !IndexOfTransform.TryGetValue(p, out _))
                {
                    p = p.parent;
                }

                if (p == null)
                {
                    Roots.Add(i);
                    continue;
                }

                var pi = IndexOfTransform[p];
                BoneParent[i] = pi;
                BoneChildren[pi].Add(i);
            }
        }

        /// <summary>
        /// 采集绑定姿态：肌肉全部置 0、body 归零后回读。
        /// 同时用回读残差自校验——残差必须 ≈0，否则"全 0"没真正生效，段长不可信。
        /// </summary>
        void CaptureBind()
        {
            var zeros = new float[HumanTrait.MuscleCount];
            var pose = new HumanPose
            {
                muscles = zeros,
                bodyPosition = Vector3.zero,
                bodyRotation = Quaternion.identity,
            };

            handler.SetHumanPose(ref pose);

            var back = new HumanPose();
            handler.GetHumanPose(ref back);

            var max = 0f;
            if (back.muscles != null)
            {
                var n = Mathf.Min(back.muscles.Length, zeros.Length);
                for (var m = 0; m < n; m++)
                {
                    var a = Mathf.Abs(back.muscles[m]);
                    if (a > max)
                    {
                        max = a;
                    }
                }
            }

            BindMaxMuscle = max;

            for (var i = 0; i < BoneTransform.Count; i++)
            {
                BindLocalPos[i] = BoneTransform[i].localPosition;
                BindLocalRot[i] = BoneTransform[i].localRotation;
            }
        }

        /// <summary>mask 里启用的部件名集合（未指定 mask 时为空）。</summary>
        List<string> ActiveParts()
        {
            var active = new List<string>();
            if (mask == null)
            {
                return active;
            }

            foreach (AvatarMaskBodyPart p in Enum.GetValues(typeof(AvatarMaskBodyPart)))
            {
                if (p == AvatarMaskBodyPart.LastBodyPart)
                {
                    continue;
                }

                if (mask.GetHumanoidBodyPartActive(p))
                {
                    active.Add(p.ToString());
                }
            }

            return active;
        }

        /// <summary>
        /// 指定了 mask 时，把采集范围收窄到 mask 覆盖的骨骼——**范围外的骨骼完全不输出**。
        ///
        /// 这与 Unity 里 mask 的语义一致：只有被覆盖的部分参与。
        /// 注意：姿态仍然是**完整应用**的（世界坐标因此物理正确），
        /// 只是不报告、也不允许编辑范围外的骨骼。
        /// </summary>
        void ApplyMaskScope()
        {
            if (mask == null)
            {
                ScopeTotal = BoneName.Count;
                RootInScope = true;
                return;
            }

            var active = ActiveParts();
            RootInScope = active.Contains("Root");
            var n = BoneName.Count;
            var keep = new bool[n];
            var kept = 0;
            for (var i = 0; i < n; i++)
            {
                keep[i] = active.Contains(BonePart[i]);
                if (keep[i])
                {
                    kept++;
                }
            }

            if (kept == 0)
            {
                fatal = $"mask「{mask.name}」的部件 [{string.Join(",", active)}] 在本 rig 上不覆盖任何骨骼";
                return;
            }

            ScopeTotal = n;

            // 旧下标 → 新下标
            var remap = new int[n];
            for (var i = 0; i < n; i++)
            {
                remap[i] = -1;
            }

            var newIndex = new List<int>();
            var newTransform = new List<Transform>();
            var newName = new List<string>();
            var newPart = new List<string>();
            var newPos = new List<Vector3>();
            var newRot = new List<Quaternion>();
            var newChildren = new List<List<int>>();

            for (var i = 0; i < n; i++)
            {
                if (!keep[i])
                {
                    continue;
                }

                remap[i] = newIndex.Count;
                newIndex.Add(BoneIndex[i]);
                newTransform.Add(BoneTransform[i]);
                newName.Add(BoneName[i]);
                newPart.Add(BonePart[i]);
                newPos.Add(BindLocalPos[i]);
                newRot.Add(BindLocalRot[i]);
                newChildren.Add(new List<int>());
            }

            // 父子关系只在两端都在范围内时保留；越过边界的骨骼成为新的根
            var oldParent = new List<int>(BoneParent);
            Roots.Clear();
            for (var i = 0; i < n; i++)
            {
                if (!keep[i])
                {
                    continue;
                }

                var ni = remap[i];
                var pi = oldParent[i];
                if (pi >= 0 && keep[pi])
                {
                    newChildren[remap[pi]].Add(ni);
                }
                else
                {
                    Roots.Add(ni);
                }
            }

            var newParent = new List<int>();
            for (var i = 0; i < n; i++)
            {
                if (!keep[i])
                {
                    continue;
                }

                var pi = oldParent[i];
                newParent.Add(pi >= 0 && keep[pi] ? remap[pi] : -1);
            }

            BoneIndex.Clear();
            BoneIndex.AddRange(newIndex);
            BoneTransform.Clear();
            BoneTransform.AddRange(newTransform);
            BoneName.Clear();
            BoneName.AddRange(newName);
            BonePart.Clear();
            BonePart.AddRange(newPart);
            BindLocalPos.Clear();
            BindLocalPos.AddRange(newPos);
            BindLocalRot.Clear();
            BindLocalRot.AddRange(newRot);
            BoneChildren.Clear();
            BoneChildren.AddRange(newChildren);
            BoneParent.Clear();
            BoneParent.AddRange(newParent);

            IndexOfTransform.Clear();
            for (var i = 0; i < BoneTransform.Count; i++)
            {
                IndexOfTransform[BoneTransform[i]] = i;
            }
        }

        /// <summary>采集前的 humanoid 骨骼总数，用于回报"mask 收窄了多少"。</summary>
        int ScopeTotal;

        /// <summary>
        /// 把骨骼下标重排为 <b>DFS 前序</b>（从每个根出发先根后子；逆序压栈保证顺序稳定可复现）。
        ///
        /// 重排后得到两条硬性质：
        ///   · <b>父下标 &lt; 子下标</b>
        ///   · <b>每根骨骼的子树是连续区间</b> [i, SubtreeEnd[i])
        ///
        /// 第二条是关键：「改这根骨骼必须连带处理整条子链」从一个递归遍历变成一次切片。
        /// 必须在 mask 收窄<b>之后</b>做——收窄会改变父子关系（越界的骨骼会变成新根）。
        /// </summary>
        void RenumberDfs()
        {
            var n = BoneTransform.Count;

            var order = new List<int>(n);
            var stack = new Stack<int>();
            for (var i = Roots.Count - 1; i >= 0; i--)
            {
                stack.Push(Roots[i]);
            }

            while (stack.Count > 0)
            {
                var i = stack.Pop();
                order.Add(i);

                var kids = BoneChildren[i];
                for (var k = kids.Count - 1; k >= 0; k--)
                {
                    stack.Push(kids[k]);
                }
            }

            if (order.Count != n)
            {
                fatal = $"DFS 重排失败：{n} 根骨骼里只有 {order.Count} 根可达（层级里存在环或多根不一致）";
                return;
            }

            var remap = new int[n];
            for (var nk = 0; nk < n; nk++)
            {
                remap[order[nk]] = nk;
            }

            // 快照旧表，再按新顺序重建
            var oldIndex = new List<int>(BoneIndex);
            var oldTr = new List<Transform>(BoneTransform);
            var oldName = new List<string>(BoneName);
            var oldPart = new List<string>(BonePart);
            var oldPos = new List<Vector3>(BindLocalPos);
            var oldRot = new List<Quaternion>(BindLocalRot);
            var oldKids = new List<List<int>>(BoneChildren);
            var oldLen = new List<float>(BoneSegLen);
            var oldTo = new List<string>(BoneSegTo);
            var oldParent = new List<int>(BoneParent);

            BoneIndex.Clear();
            BoneTransform.Clear();
            BoneName.Clear();
            BonePart.Clear();
            BindLocalPos.Clear();
            BindLocalRot.Clear();
            BoneChildren.Clear();
            BoneSegLen.Clear();
            BoneSegTo.Clear();
            BoneParent.Clear();

            for (var nk = 0; nk < n; nk++)
            {
                var oi = order[nk];
                BoneIndex.Add(oldIndex[oi]);
                BoneTransform.Add(oldTr[oi]);
                BoneName.Add(oldName[oi]);
                BonePart.Add(oldPart[oi]);
                BindLocalPos.Add(oldPos[oi]);
                BindLocalRot.Add(oldRot[oi]);
                BoneSegLen.Add(oldLen[oi]);
                BoneSegTo.Add(oldTo[oi]);
                BoneParent.Add(oldParent[oi] < 0 ? -1 : remap[oldParent[oi]]);

                var kids = new List<int>(oldKids[oi].Count);
                foreach (var c in oldKids[oi])
                {
                    kids.Add(remap[c]);
                }

                kids.Sort();
                BoneChildren.Add(kids);
            }

            IndexOfTransform.Clear();
            for (var i = 0; i < BoneTransform.Count; i++)
            {
                IndexOfTransform[BoneTransform[i]] = i;
            }

            Roots.Clear();
            for (var i = 0; i < n; i++)
            {
                if (BoneParent[i] < 0)
                {
                    Roots.Add(i);
                }
            }

            // 子树结束下标。DFS 前序下子下标恒大于父下标，所以从后往前一遍就能算完。
            SubtreeEnd = new int[n];
            for (var i = n - 1; i >= 0; i--)
            {
                var end = i + 1;
                foreach (var c in BoneChildren[i])
                {
                    end = Mathf.Max(end, SubtreeEnd[c]);
                }

                SubtreeEnd[i] = end;
            }

            // 自检：两条硬性质必须成立，否则后面的区间切片会静默算错
            for (var i = 0; i < n; i++)
            {
                if (BoneParent[i] >= i)
                {
                    fatal = $"DFS 自检失败：骨骼 {i}「{BoneName[i]}」的父下标 {BoneParent[i]} 不小于自身";
                    return;
                }

                foreach (var c in BoneChildren[i])
                {
                    if (c < i || c >= SubtreeEnd[i])
                    {
                        fatal = $"DFS 自检失败：骨骼 {i} 的子 {c} 落在子树区间 [{i},{SubtreeEnd[i]}) 之外";
                        return;
                    }
                }
            }
        }

        /// <summary>段长取自绑定姿态的世界位置——静止骨架下每段都是常量。</summary>
        void ComputeSegments()
        {
            for (var i = 0; i < BoneTransform.Count; i++)
            {
                foreach (var c in BoneChildren[i])
                {
                    BoneSegTo[i] = BoneName[c];
                    BoneSegLen[i] = Vector3.Distance(BoneTransform[i].position, BoneTransform[c].position);
                    break;
                }
            }
        }

        void CollectMuscles()
        {
            var n = HumanTrait.MuscleCount;
            MuscleBone = new int[n];
            MuscleCurve = new AnimationCurve[n];
            MuscleAttr = new string[n];

            for (var i = 0; i < n; i++)
            {
                MuscleOutOf[i] = -1;
            }

            MuscleOut.Clear();

            for (var m = 0; m < n; m++)
            {
                // BoneFromMuscle 返回的是 HumanTrait.BoneName 的下标
                var boneIdxInTrait = HumanTrait.BoneFromMuscle(m);
                var mapped = -1;
                for (var i = 0; i < BoneIndex.Count; i++)
                {
                    if (BoneIndex[i] == boneIdxInTrait)
                    {
                        mapped = i;
                        break;
                    }
                }

                MuscleBone[m] = mapped;

                // 骨骼不在范围内（本 rig 没有，或被 mask 收窄掉）→ 该肌肉不输出
                if (mapped >= 0)
                {
                    MuscleOutOf[m] = MuscleOut.Count;
                    MuscleOut.Add(m);
                }
            }

            // ── 骨骼 ↔ 肌肉归属表 ─────────────────────────────────────
            // 肌肉的可见性完全由骨骼决定：骨骼被 mask 收窄掉，它的肌肉一并出局。
            // 所以「mask 限制骨骼」与「mask 限制肌肉」是同一个判定的两面，这里把它做成显式结构。
            BoneMuscleOut = new List<int>[BoneName.Count];
            for (var i = 0; i < BoneName.Count; i++)
            {
                BoneMuscleOut[i] = new List<int>();
            }

            var k = MuscleOut.Count;
            MuscleAxis = new Vector3[k];
            MuscleSlope = new float[k];
            MuscleSlopeNeg = new float[k];
            MuscleLimitMin = new float[k];
            MuscleLimitMax = new float[k];
            MuscleLimitIsDefault = new bool[k];
            MuscleCurveId = new int[k];

            for (var oi = 0; oi < k; oi++)
            {
                MuscleCurveId[oi] = -1;
                BoneMuscleOut[MuscleBone[MuscleOut[oi]]].Add(oi);
                CollectLimit(oi, MuscleOut[oi]);
            }
        }

        /// <summary>
        /// 该肌肉在其骨骼上对应的自由度下标（0=X, 1=Y, 2=Z）；找不到返回 3。
        ///
        /// 注意：这个下标是 <c>HumanLimit.min/max</c> 这个 Vector3 的分量号，
        /// <b>不是骨骼自身的轴名</b>——实测小腿 Stretch 是 dof Z 但转轴接近骨骼 X。
        /// </summary>
        static int DofRank(int m)
        {
            var b = HumanTrait.BoneFromMuscle(m);
            for (var d = 0; d < 3; d++)
            {
                if (HumanTrait.MuscleFromBone(b, d) == m)
                {
                    return d;
                }
            }

            return 3;
        }

        /// <summary>
        /// 取该肌肉的限位（度）。
        ///
        /// <c>useDefaultValues=true</c> 时 <c>HumanLimit</c> 全为 0，真值在
        /// <c>HumanTrait.GetMuscleDefaultMin/Max</c>；否则从 <c>avatar.humanDescription</c>
        /// 的 HumanLimit 里按 dofAxis 取分量——<b>它是逐轴的 Vector3，不是 float</b>。
        /// </summary>
        void CollectLimit(int oi, int m)
        {
            MuscleLimitIsDefault[oi] = true;
            MuscleLimitMin[oi] = HumanTrait.GetMuscleDefaultMin(m);
            MuscleLimitMax[oi] = HumanTrait.GetMuscleDefaultMax(m);

            var boneTrait = HumanTrait.BoneFromMuscle(m);
            if (boneTrait < 0 || boneTrait >= HumanTrait.BoneName.Length)
            {
                return;
            }

            var dof = DofRank(m);
            if (dof > 2 || !TryGetHumanLimit(HumanTrait.BoneName[boneTrait], out var lim) || lim.useDefaultValues)
            {
                return;
            }

            MuscleLimitMin[oi] = dof == 0 ? lim.min.x : dof == 1 ? lim.min.y : lim.min.z;
            MuscleLimitMax[oi] = dof == 0 ? lim.max.x : dof == 1 ? lim.max.y : lim.max.z;
            MuscleLimitIsDefault[oi] = false;
        }

        Dictionary<string, HumanLimit> humanLimits;

        bool TryGetHumanLimit(string humanName, out HumanLimit limit)
        {
            if (humanLimits == null)
            {
                humanLimits = new Dictionary<string, HumanLimit>();
                try
                {
                    var hd = animator.avatar.humanDescription;
                    if (hd.human != null)
                    {
                        foreach (var hb in hd.human)
                        {
                            if (!string.IsNullOrEmpty(hb.humanName))
                            {
                                humanLimits[hb.humanName] = hb.limit;
                            }
                        }
                    }
                }
                catch
                {
                    // 拿不到就退回 HumanTrait 默认值，不影响采集
                }
            }

            return humanLimits.TryGetValue(humanName, out limit);
        }

        void CollectCurves()
        {
            var byName = new Dictionary<string, AnimationCurve>();
            var bindings = AnimationUtility.GetCurveBindings(clip);
            foreach (var b in bindings)
            {
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                if (curve != null)
                {
                    byName[b.propertyName] = curve;
                }
            }

            var n = HumanTrait.MuscleCount;
            MuscleUnmatched = 0;
            for (var m = 0; m < n; m++)
            {
                var canonical = HumanTrait.MuscleName[m];

                // 先按 Unity 的规范名找
                if (byName.TryGetValue(canonical, out var found))
                {
                    MuscleCurve[m] = found;
                    MuscleAttr[m] = canonical;
                    continue;
                }

                // 手指肌肉在 .anim 里是另一套写法，必须翻译（实测：40 条全部如此）
                var alt = FingerStyleName(canonical);
                if (alt != null && byName.TryGetValue(alt, out found))
                {
                    MuscleCurve[m] = found;
                    MuscleAttr[m] = alt;
                    continue;
                }

                MuscleCurve[m] = null;
                MuscleAttr[m] = canonical;

                // 只统计"在范围内但找不到曲线"的——那才是真正会让 AI 写不进去的情况
                if (MuscleOutOf[m] >= 0)
                {
                    MuscleUnmatched++;
                }
            }

            // ── 名称 → 下标：**只在这里建一次** ────────────────────────────
            //
            // 曾经的写法是把 HumanTrait.MuscleName 直接放进逐帧的查名循环里：
            //
            //     for (m = 0; m < MuscleCount; m++)
            //         if (MuscleAttr[m] == name || HumanTrait.MuscleName[m] == name) return m;
            //
            // `MuscleName` 是**属性**不是字段，每次访问都会新建一个 95 元素的 string[]。
            // 于是单次查名 = 95 次分配，单帧 = 93 条覆盖 × 95 ≈ 8800 次分配，
            // 46 帧 ≈ 40 万个短命数组。实测代价：同一份采集从 168ms/2 ticks 变成 5246ms/48 ticks，
            // 批处理被完全打散。查表结果整个作业内不变，没有理由逐帧重算。
            MuscleIndexByName = new Dictionary<string, int>(n * 2, StringComparer.Ordinal);
            var canonicalNames = HumanTrait.MuscleName;   // ← 只取一次
            for (var m = 0; m < n; m++)
            {
                // 先到先得，与旧实现的"按下标升序取首个匹配"一致
                if (!MuscleIndexByName.ContainsKey(MuscleAttr[m]))
                {
                    MuscleIndexByName[MuscleAttr[m]] = m;          // .anim 的 attribute 写法
                }

                if (!MuscleIndexByName.ContainsKey(canonicalNames[m]))
                {
                    MuscleIndexByName[canonicalNames[m]] = m;      // Unity 的规范名
                }
            }

            // ── 覆盖：也是作业内常量，一并预先解析成增量数组 ──────────────
            OverrideDelta = null;
            OverrideIdx = null;
            if (req.overrideMuscles != null && req.overrideValues != null && req.overrideMuscles.Length > 0)
            {
                var k = Mathf.Min(req.overrideMuscles.Length, req.overrideValues.Length);
                var delta = new float[n];
                var idxs = new List<int>(k);
                var hit = 0;
                for (var i = 0; i < k; i++)
                {
                    if (MuscleIndexByName.TryGetValue(req.overrideMuscles[i], out var idx))
                    {
                        delta[idx] += req.overrideValues[i];   // 同名多次出现则累加
                        idxs.Add(idx);
                        hit++;
                    }
                }

                // 一个都没命中几乎总是名字写错了。静默忽略会让调用方以为覆盖生效，
                // 拿着"其实没覆盖"的数据一路追下去——比直接报错危险得多。
                if (hit == 0)
                {
                    throw new InvalidOperationException(
                        $"overrideMuscles 的 {k} 个名字一个都没匹配上（例如 \"{req.overrideMuscles[0]}\"）。" +
                        "名字必须来自采集输出的 muscles[].name，或 Unity 的 HumanTrait.MuscleName。");
                }

                OverrideDelta = delta;
                OverrideIdx = idxs.ToArray();
            }
            else if (req.overrideMuscles != null && req.overrideValuesPerFrame != null && req.overrideMuscles.Length > 0)
            {
                // 逐帧覆盖：只解析下标，值留给 SampleOne 按帧取。
                // 名字照样要校验 —— 逐帧路径静默不生效同样危险。
                var idxs = new List<int>(req.overrideMuscles.Length);
                for (var i = 0; i < req.overrideMuscles.Length; i++)
                {
                    if (MuscleIndexByName.TryGetValue(req.overrideMuscles[i], out var idx)) idxs.Add(idx);
                }

                if (idxs.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"overrideMuscles 的 {req.overrideMuscles.Length} 个名字一个都没匹配上" +
                        $"（例如 \"{req.overrideMuscles[0]}\"）。");
                }

                OverrideIdx = idxs.ToArray();
            }

            RootCurves = new AnimationCurve[7];
            string[] rootNames = { "RootT.x", "RootT.y", "RootT.z", "RootQ.x", "RootQ.y", "RootQ.z", "RootQ.w" };
            for (var i = 0; i < 7; i++)
            {
                byName.TryGetValue(rootNames[i], out RootCurves[i]);
            }

            // 曲线键位：只导出范围内的肌肉 + （Root 在范围内时的）根曲线
            CurveMuscle.Clear();
            for (var m = 0; m < n; m++)
            {
                var oi = MuscleOutOf[m];
                if (oi < 0)
                {
                    continue; // 骨骼不在 mask 范围内 → 驱动它的曲线也不输出
                }

                var c = MuscleCurve[m];
                if (c == null)
                {
                    continue;
                }

                CurveNames.Add(MuscleAttr[m]);
                CurveBone.Add(MuscleBone[m]);
                CurveKeys.Add(c.keys);
                CurveMuscle.Add(oi);
                MuscleCurveId[oi] = CurveNames.Count - 1; // 肌肉 → 曲线（双向 id 的一半）
            }

            if (RootInScope)
            {
                for (var i = 0; i < 7; i++)
                {
                    var c = RootCurves[i];
                    if (c == null)
                    {
                        continue;
                    }

                    CurveNames.Add(rootNames[i]);
                    CurveBone.Add(-1);
                    CurveKeys.Add(c.keys);
                    CurveMuscle.Add(-1); // 非肌肉曲线
                }
            }
        }

        /// <summary>根运动曲线（RootT/RootQ）是否在范围内。</summary>
        bool RootInScope;

        void ComputePlan()
        {
            var rate = clip.frameRate > 0f ? clip.frameRate : 30f;
            var from = Mathf.Max(0f, req.from);
            var to = req.to > 0f ? Mathf.Min(req.to, clip.length) : clip.length;
            if (to < from)
            {
                to = from;
            }

            var mode = string.IsNullOrEmpty(req.mode) ? "frames" : req.mode;
            var times = new List<float>();

            switch (mode)
            {
                case "uniform":
                {
                    var n = Mathf.Max(1, req.count);
                    for (var i = 0; i < n; i++)
                    {
                        times.Add(n == 1 ? from : Mathf.Lerp(from, to, (float)i / (n - 1)));
                    }

                    break;
                }

                case "keyframes":
                {
                    var set = new SortedSet<int>();
                    foreach (var keys in CurveKeys)
                    {
                        foreach (var k in keys)
                        {
                            if (k.time >= from - 1e-6f && k.time <= to + 1e-6f)
                            {
                                set.Add(Mathf.RoundToInt(k.time * rate));
                            }
                        }
                    }

                    foreach (var f in set)
                    {
                        times.Add(f / rate);
                    }

                    if (times.Count == 0)
                    {
                        times.Add(from);
                    }

                    break;
                }

                default: // frames
                {
                    var step = Mathf.Max(1, req.step);
                    var first = Mathf.RoundToInt(from * rate);
                    var last = Mathf.RoundToInt(to * rate);
                    for (var f = first; f <= last; f += step)
                    {
                        times.Add(f / rate);
                    }

                    break;
                }
            }

            if (times.Count > MaxFrames)
            {
                fatal = $"请求的采样帧数 {times.Count} 超过上限 {MaxFrames}；请用 from/to 或 frameRange 缩小范围";
                return;
            }

            totalFrames = times.Count;

            // 分页
            frameOffset = Mathf.Max(0, req.frameOffset);
            var take = req.frameCount > 0 ? req.frameCount : totalFrames;
            var end = Mathf.Min(totalFrames, frameOffset + take);

            // 每帧上有多少条曲线恰好有键 —— 可写性的依据
            foreach (var keys in CurveKeys)
            {
                foreach (var k in keys)
                {
                    var f = Mathf.RoundToInt(k.time * rate);
                    KeysPerFrame.TryGetValue(f, out var c);
                    KeysPerFrame[f] = c + 1;
                }
            }

            for (var i = frameOffset; i < end; i++)
            {
                var f = Mathf.RoundToInt(times[i] * rate);
                ShotTimes.Add(times[i]);
                ShotFrames.Add(f);
                KeysPerFrame.TryGetValue(f, out var kc);
                FrameKeyCount.Add(kc);
            }
        }

        #endregion

        #region ② 标定（只测量，不拟合）

        // ══════════════════════════════════════════════════════════════
        // 标定（在 bind 姿态下实测，与帧无关）
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// 量出每条肌肉的转轴与两侧斜率，并为每根多肌肉骨骼投一次组合探针。
        ///
        /// <b>为什么在 bind 姿态做</b>：全部肌肉为 0 时
        /// <code>lq = rest · R(axis, δ·slope)</code>
        /// 与其他肌肉的当前值无关，于是「轴」是 rest 系下的常量。
        /// 这正是它能<b>一次标定、与帧无关</b>的原因——早先在各帧观察到的"轴漂移"
        /// 其实是复合效应：外层肌肉的当前值把内层轴带着转了（实测 4 帧残差恒为 0.105°）。
        ///
        /// <b>组合探针为什么必须有</b>：单肌肉、以及「单扭转 + 单摆动」这两类观测，
        /// 在「三轴相乘」与「swing-twist 分解」两个模型下结果<b>相同</b>，区分不了。
        /// 只有 Y、Z 同时非零才暴露差异（实测 6.42° vs 0.71°）。
        ///
        /// 探针只记录「写了这组值 → 骨骼的局部旋转是什么」，**不在桥里做任何拟合**——
        /// 怎么复合、残差多大由插件的 `lib/muscle.js` 算（DESIGN.md §1）。
        /// </summary>
        void Calibrate()
        {
            var t0 = DateTime.UtcNow;
            var n = HumanTrait.MuscleCount;
            var work = new float[n];

            try
            {
                // ── 1. 逐肌肉：+δ 量轴与正侧斜率，−δ 量负侧斜率 ──────────
                for (var oi = 0; oi < MuscleOut.Count; oi++)
                {
                    var m = MuscleOut[oi];
                    var bone = MuscleBone[m];
                    if (bone < 0)
                    {
                        continue;
                    }

                    var rest = BindLocalRot[bone];
                    var invRest = Quaternion.Inverse(rest);

                    Array.Clear(work, 0, n);
                    work[m] = CalibDelta;
                    ApplyRaw(work);
                    AxisAngleOf(BoneTransform[bone].localRotation * invRest, out var axis, out var degPlus);

                    Array.Clear(work, 0, n);
                    work[m] = -CalibDelta;
                    ApplyRaw(work);
                    AxisAngleOf(BoneTransform[bone].localRotation * invRest, out _, out var degMinus);

                    // rel = lq·rest⁻¹ = rest·R(a,θ)·rest⁻¹，它的轴在父级系里是 rest·a
                    // ⇒ a = rest⁻¹ · 轴
                    MuscleAxis[oi] = invRest * axis;
                    MuscleSlope[oi] = degPlus / CalibDelta;
                    MuscleSlopeNeg[oi] = degMinus / CalibDelta;
                }

                // ── 2. 每根多肌肉骨骼：投一次组合探针，原样记录 ──────────
                // 这里不做任何拟合——那是插件侧的事。桥只回答一件事：
                // 「我写了这组值，这根骨骼的局部旋转变成了什么」。
                //
                // 为什么必须有这一组：单肌肉、以及「单扭转 + 单摆动」这两类观测，
                // 在「三轴相乘」和「swing-twist 分解」两个模型下结果相同，区分不了。
                // 只有 Y、Z 同时非零的观测能把它们分开。
                for (var b = 0; b < BoneName.Count; b++)
                {
                    var list = BoneMuscleOut[b];
                    if (list.Count < 2)
                    {
                        continue; // 单肌肉是两种模型的共同退化情形，斜率已经够了
                    }

                    var ids = new int[list.Count];
                    var vals = new float[list.Count];
                    Array.Clear(work, 0, n);
                    for (var i = 0; i < list.Count; i++)
                    {
                        // 非零、互不相同、幅度小（避开限位）且可复现
                        var mag = 0.2f + 0.05f * i;
                        vals[i] = i % 2 == 0 ? mag : -mag;
                        ids[i] = list[i];
                        work[MuscleOut[list[i]]] = vals[i];
                    }

                    ApplyRaw(work);

                    ProbeBone.Add(b);
                    ProbeMuscles.Add(ids);
                    ProbeValues.Add(vals);
                    ProbeRot.Add(BoneTransform[b].localRotation);
                }

                // ── 3. 复位到 bind 姿态，免得影响后面的逐帧采样 ──────────
                Array.Clear(work, 0, n);
                ApplyRaw(work);
            }
            catch (Exception e)
            {
                fatal = $"标定失败：{e.GetType().Name}: {e.Message}";
            }

            calibMs = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
        }

        /// <summary>只写肌肉、不碰根；标定专用。</summary>
        void ApplyRaw(float[] muscles)
        {
            var pose = new HumanPose
            {
                muscles = muscles,
                bodyPosition = Vector3.zero,
                bodyRotation = Quaternion.identity,
            };

            handler.SetHumanPose(ref pose);
            CalibEvaluations++;
        }

        /// <summary>把 rel 拆成轴与角；轴统一取 w ≥ 0 的那一半，保证符号唯一。</summary>
        static void AxisAngleOf(Quaternion rel, out Vector3 axis, out float deg)
        {
            if (rel.w < 0f)
            {
                rel = new Quaternion(-rel.x, -rel.y, -rel.z, -rel.w);
            }

            var w = Mathf.Clamp(rel.w, -1f, 1f);
            deg = 2f * Mathf.Acos(w) * Mathf.Rad2Deg;

            var s = Mathf.Sqrt(Mathf.Max(0f, 1f - w * w));
            axis = s > 1e-9f ? new Vector3(rel.x, rel.y, rel.z) / s : Vector3.zero;
        }

        /// <summary>两个朝向之间的夹角（度）= 4·atan2(|a−b|, |a+b|)。</summary>
        static float QuatAngleDeg(Quaternion a, Quaternion b)
        {
            var d = Mathf.Abs(Quaternion.Dot(a, b));
            return 2f * Mathf.Acos(Mathf.Clamp(d, -1f, 1f)) * Mathf.Rad2Deg;
        }

        #endregion

        #region ③ 逐帧采样

        // ══════════════════════════════════════════════════════════════
        // 逐帧采样
        // ══════════════════════════════════════════════════════════════

        void SampleOne(int index)
        {
            sw.Restart();
            var time = ShotTimes[index];

            var requested = new float[HumanTrait.MuscleCount];
            for (var m = 0; m < requested.Length; m++)
            {
                requested[m] = MuscleCurve[m] != null ? MuscleCurve[m].Evaluate(time) : 0f;
            }

            // 覆盖（试探用）：增量已在 CollectMuscles 里解析成下标数组，
            // 逐帧只剩一次加法 —— 这里**不能**再按名字查表
            if (OverrideDelta != null)
            {
                for (var m = 0; m < requested.Length; m++)
                {
                    requested[m] += OverrideDelta[m];
                }
            }
            else if (OverrideIdx != null && req.overrideValuesPerFrame != null)
            {
                // 逐帧覆盖：一次请求给整段，省掉 `O(帧数) × 固定开销`。
                // 布局是行主序（第 f 帧第 i 个肌肉在 f*stride + i）—— 必须是扁平的，
                // `JsonUtility` 不支持 `float[][]`，那种字段会静默变 null。
                var stride = req.overrideMuscles.Length;
                var baseIdx = index * stride;
                if (stride > 0 && baseIdx >= 0 && baseIdx + OverrideIdx.Length <= req.overrideValuesPerFrame.Length)
                {
                    for (var i = 0; i < OverrideIdx.Length; i++)
                    {
                        requested[OverrideIdx[i]] += req.overrideValuesPerFrame[baseIdx + i];
                    }
                }
            }

            var dEval = Us(sw);
            evalCurvesUs += dEval;
            sw.Restart();

            // 冻结根曲线时，逐帧都取采样窗**第一帧**的值 —— 这就是"Bake Into Pose 把根压成常量"
            // 的直接模拟（真值的一个常量，区别于 ignoreRoot 给的单位元）。
            var rootTime = req.constRootQ || req.constRootT ? ShotTimes[0] : time;

            var pose = new HumanPose
            {
                muscles = requested,
                bodyPosition = req.ignoreRoot
                    ? Vector3.zero
                    : new Vector3(
                        Eval(RootCurves[0], req.constRootT ? rootTime : time),
                        Eval(RootCurves[1], req.constRootT ? rootTime : time),
                        Eval(RootCurves[2], req.constRootT ? rootTime : time)),
                bodyRotation = req.ignoreRoot
                    ? Quaternion.identity
                    : new Quaternion(
                        Eval(RootCurves[3], req.constRootQ ? rootTime : time),
                        Eval(RootCurves[4], req.constRootQ ? rootTime : time),
                        Eval(RootCurves[5], req.constRootQ ? rootTime : time),
                        RootCurves[6] != null
                            ? RootCurves[6].Evaluate(req.constRootQ ? rootTime : time)
                            : 1f),
            };

            // 试探用：把根曲线平移一个世界系增量。用来在只读状态下验证
            // "肌肉值 + RootQ 修正"能否让骨盆停住。左乘 = 在世界系施加。
            var oqOfs = index * 4;
            if (req.overrideRootQPerFrame != null && oqOfs >= 0 && oqOfs + 4 <= req.overrideRootQPerFrame.Length)
            {
                var d = new Quaternion(
                    req.overrideRootQPerFrame[oqOfs], req.overrideRootQPerFrame[oqOfs + 1],
                    req.overrideRootQPerFrame[oqOfs + 2], req.overrideRootQPerFrame[oqOfs + 3]);
                pose.bodyRotation = d * pose.bodyRotation;
            }
            else if (req.overrideRootQ != null && req.overrideRootQ.Length >= 4)
            {
                var d = new Quaternion(
                    req.overrideRootQ[0], req.overrideRootQ[1], req.overrideRootQ[2], req.overrideRootQ[3]);
                pose.bodyRotation = d * pose.bodyRotation;
            }

            // 试探用：给 bodyPosition 加一个世界系位移。
            // 用来量 `RootT → 世界位移` 的传递关系。
            // ⚠ 这里曾写着"实测它随姿势变（站直 1.094 / 弯腰 0.573）"—— **那句是错的**。
            //   2026-09-21 用 Hips 骨重量：轴对齐（非对角 0.000000）、与姿势无关、与帧无关，
            //   但**逐资产不同**（同一 clip 配三个模型 = 1.09398 / 1.09018 / 2.16109，
            //   同一模型跨 clip 完全不变）⇒ 它是 **Avatar 的属性**。见 `肌肉系统认知.md` §7.9.3。
            var otOfs = index * 3;
            if (req.overrideRootTPerFrame != null && otOfs >= 0 && otOfs + 3 <= req.overrideRootTPerFrame.Length)
            {
                pose.bodyPosition += new Vector3(
                    req.overrideRootTPerFrame[otOfs], req.overrideRootTPerFrame[otOfs + 1],
                    req.overrideRootTPerFrame[otOfs + 2]);
            }
            else if (req.overrideRootT != null && req.overrideRootT.Length >= 3)
            {
                pose.bodyPosition += new Vector3(req.overrideRootT[0], req.overrideRootT[1], req.overrideRootT[2]);
            }

            var dSet = Us(sw);
            setPoseUs += dSet;
            sw.Restart();
            handler.SetHumanPose(ref pose);

            var dGet = Us(sw);
            getPoseUs += dGet;
            sw.Restart();
            var back = new HumanPose();
            handler.GetHumanPose(ref back);

            var actual = back.muscles;
            var clamped = new List<int>();
            var residual = 0f;
            if (actual != null)
            {
                var count = Mathf.Min(requested.Length, actual.Length);
                for (var m = 0; m < count; m++)
                {
                    var d = Mathf.Abs(actual[m] - requested[m]);
                    if (d > residual)
                    {
                        residual = d;
                    }

                    if (d > ClampEpsilon)
                    {
                        var outIdx = MuscleOutOf[m];
                        if (outIdx >= 0)
                        {
                            clamped.Add(outIdx); // 用输出下标，与 muscles[] 对齐
                        }
                    }
                }
            }
            else
            {
                actual = new float[requested.Length];
            }

            // 只保留本 rig 实际存在的骨骼，按 bones 顺序
            var b = BoneTransform.Count;
            var lq = new float[b * 4];
            var wq = new float[b * 4];
            var wp = new float[b * 3];
            for (var i = 0; i < b; i++)
            {
                var tr = BoneTransform[i];
                var l = tr.localRotation;
                var w = tr.rotation;
                var p = tr.position;
                lq[i * 4 + 0] = l.x; lq[i * 4 + 1] = l.y; lq[i * 4 + 2] = l.z; lq[i * 4 + 3] = l.w;
                wq[i * 4 + 0] = w.x; wq[i * 4 + 1] = w.y; wq[i * 4 + 2] = w.z; wq[i * 4 + 3] = w.w;
                wp[i * 3 + 0] = p.x; wp[i * 3 + 1] = p.y; wp[i * 3 + 2] = p.z;
            }

            RequestedMuscles.Add(requested);
            ActualMuscles.Add(actual);
            ClampedMuscles.Add(clamped.ToArray());
            PoseResidual.Add(residual);
            LqOut.Add(lq);
            WqOut.Add(wq);
            WpOut.Add(wp);

            // 每帧的增量，不是累计值——写成累计值会得到三角和
            var dRead = Us(sw);
            readBonesUs += dRead;
            sampleUs += dEval + dSet + dGet + dRead;
        }

        #endregion

        #region 辅助

        static float Eval(AnimationCurve c, float t) => c != null ? c.Evaluate(t) : 0f;

        /// <summary>
        /// 名称 → 肌肉下标。走 <see cref="MuscleIndexByName"/>，**不要**在这里遍历
        /// <c>HumanTrait.MuscleName</c> —— 那是属性，每次访问都会新建一个数组。
        /// 表在 <c>CollectMuscles</c> 里建一次，两种写法（.anim 的 attribute、Unity 规范名）都在里面。
        /// </summary>
        int MuscleIndexOf(string name)
        {
            return MuscleIndexByName != null && MuscleIndexByName.TryGetValue(name, out var idx) ? idx : -1;
        }

        /// <summary>
        /// 手指肌肉在 <c>.anim</c> 里的 attribute 与 Unity 的 <c>HumanTrait.MuscleName</c> 是两套写法：
        ///   HumanTrait: "Left Thumb 1 Stretched"
        ///   .anim:      "LeftHand.Thumb.1 Stretched"
        /// 实测 40 条手指肌肉**全部**如此。非手指肌肉返回 null（表示无需翻译）。
        /// </summary>
        internal static string FingerStyleName(string canonical)
        {
            string side;
            if (canonical.StartsWith("Left ", StringComparison.Ordinal))
            {
                side = "Left";
            }
            else if (canonical.StartsWith("Right ", StringComparison.Ordinal))
            {
                side = "Right";
            }
            else
            {
                return null;
            }

            var rest = canonical.Substring(side.Length + 1);
            var sp = rest.IndexOf(' ');
            if (sp <= 0)
            {
                return null;
            }

            var finger = rest.Substring(0, sp);
            if (finger != "Thumb" && finger != "Index" && finger != "Middle"
                && finger != "Ring" && finger != "Little")
            {
                return null;
            }

            return side + "Hand." + finger + "." + rest.Substring(sp + 1);
        }

        /// <summary>HumanBodyBones → AvatarMaskBodyPart 对应的部件名。</summary>
        internal static string PartOf(HumanBodyBones b)
        {
            switch (b)
            {
                case HumanBodyBones.Hips: return "Root";
                case HumanBodyBones.Spine:
                case HumanBodyBones.Chest:
                case HumanBodyBones.UpperChest:
                case HumanBodyBones.Neck: return "Body";
                case HumanBodyBones.Head:
                case HumanBodyBones.LeftEye:
                case HumanBodyBones.RightEye:
                case HumanBodyBones.Jaw: return "Head";
                case HumanBodyBones.LeftUpperLeg:
                case HumanBodyBones.LeftLowerLeg:
                case HumanBodyBones.LeftFoot:
                case HumanBodyBones.LeftToes: return "LeftLeg";
                case HumanBodyBones.RightUpperLeg:
                case HumanBodyBones.RightLowerLeg:
                case HumanBodyBones.RightFoot:
                case HumanBodyBones.RightToes: return "RightLeg";
                case HumanBodyBones.LeftShoulder:
                case HumanBodyBones.LeftUpperArm:
                case HumanBodyBones.LeftLowerArm:
                case HumanBodyBones.LeftHand: return "LeftArm";
                case HumanBodyBones.RightShoulder:
                case HumanBodyBones.RightUpperArm:
                case HumanBodyBones.RightLowerArm:
                case HumanBodyBones.RightHand: return "RightArm";
                case HumanBodyBones.LeftThumbProximal:
                case HumanBodyBones.LeftThumbIntermediate:
                case HumanBodyBones.LeftThumbDistal:
                case HumanBodyBones.LeftIndexProximal:
                case HumanBodyBones.LeftIndexIntermediate:
                case HumanBodyBones.LeftIndexDistal:
                case HumanBodyBones.LeftMiddleProximal:
                case HumanBodyBones.LeftMiddleIntermediate:
                case HumanBodyBones.LeftMiddleDistal:
                case HumanBodyBones.LeftRingProximal:
                case HumanBodyBones.LeftRingIntermediate:
                case HumanBodyBones.LeftRingDistal:
                case HumanBodyBones.LeftLittleProximal:
                case HumanBodyBones.LeftLittleIntermediate:
                case HumanBodyBones.LeftLittleDistal: return "LeftFingers";
                case HumanBodyBones.RightThumbProximal:
                case HumanBodyBones.RightThumbIntermediate:
                case HumanBodyBones.RightThumbDistal:
                case HumanBodyBones.RightIndexProximal:
                case HumanBodyBones.RightIndexIntermediate:
                case HumanBodyBones.RightIndexDistal:
                case HumanBodyBones.RightMiddleProximal:
                case HumanBodyBones.RightMiddleIntermediate:
                case HumanBodyBones.RightMiddleDistal:
                case HumanBodyBones.RightRingProximal:
                case HumanBodyBones.RightRingIntermediate:
                case HumanBodyBones.RightRingDistal:
                case HumanBodyBones.RightLittleProximal:
                case HumanBodyBones.RightLittleIntermediate:
                case HumanBodyBones.RightLittleDistal: return "RightFingers";
                default: return "?";
            }
        }

        #endregion

        #region ④ 序列化

        // ══════════════════════════════════════════════════════════════
        // 输出
        // ══════════════════════════════════════════════════════════════

        protected override string Build()
        {
            var t0 = DateTime.UtcNow;
            var sb = new StringBuilder(1 << 20);

            try
            {
                if (fatal != null)
                {
                    return AnimBridge.ErrorJson(fatal);
                }

                sb.Append("{\"ok\":true,\"op\":\"sample\",");
                sb.Append("\"format\":\"anim-sample/2\",");
                sb.Append("\"units\":{\"angle\":\"deg\",\"length\":\"m\",\"eulerOrder\":\"ZXY\",");
                sb.Append("\"quaternion\":\"xyzw\",\"space\":\"unity-world\"},");

                // `humanScale` 与四个 twist 分摊比例 α 都是 **Avatar 的属性**，不是 clip 的。
                //
                // · `humanScale`：解释 `∂(世界位移)/∂RootT` 那个增益从哪来。实测同一段 clip 配三个
                //   模型得到 1.09398 / 1.09018 / 2.16109，同一模型跨 clip 却完全不变 ——
                //   所以它是 Avatar 级的。导出它，插件就不必靠探针现量才知道量级。
                // · 四个 α：`upperArmTwist` / `lowerArmTwist` / `upperLegTwist` / `lowerLegTwist`。
                //   扭转下传是 `归属骨骼 α·Φ、直接子级 (1−α)·Φ`，而**标定测出的 slope 只是
                //   "归属骨骼那一份"的斜率**（45 → 90 → 0 随 α 变），所以光看 slope 反推不出 α。
                //   本项目 6 套 rig 恰好都是默认 0.5，插件退回 0.5 才是"碰巧对"而不是"对"。
                var hd = animator.avatar.humanDescription;
                sb.Append("\"avatar\":{\"name\":\"").Append(Esc(animator.avatar.name))
                  .Append("\",\"isHuman\":true,\"humanScale\":").Append(F(animator.humanScale))
                  .Append(",\"twist\":{\"upperArm\":").Append(F(hd.upperArmTwist))
                  .Append(",\"lowerArm\":").Append(F(hd.lowerArmTwist))
                  .Append(",\"upperLeg\":").Append(F(hd.upperLegTwist))
                  .Append(",\"lowerLeg\":").Append(F(hd.lowerLegTwist))
                  .Append("}},");

                sb.Append("\"clip\":{\"name\":\"").Append(Esc(clip.name))
                  .Append("\",\"length\":").Append(F(clip.length))
                  .Append(",\"sampleRate\":").Append(F(clip.frameRate))
                  .Append(",\"isHumanoid\":true},");

                AppendMask(sb);
                AppendHierarchy(sb);
                AppendBones(sb);
                AppendMuscles(sb);
                AppendCurves(sb);
                AppendFrames(sb);
                AppendSizeEstimate(sb);

                // cost 必须最后追加：serializeMs 要量到此刻才有意义
                serializeMs = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
                sb.Append(',');
                AppendCost(sb);

                sb.Append('}');
            }
            catch (Exception e)
            {
                return AnimBridge.ErrorJson($"序列化失败：{e.GetType().Name}: {e.Message}");
            }

            return sb.ToString();
        }

        void AppendMask(StringBuilder sb)
        {
            if (mask == null)
            {
                sb.Append("\"mask\":null,");
                return;
            }

            sb.Append("\"mask\":{\"name\":\"").Append(Esc(mask.name)).Append("\",\"parts\":[");
            var first = true;
            foreach (var n in ActiveParts())
            {
                if (!first)
                {
                    sb.Append(',');
                }

                sb.Append('"').Append(n).Append('"');
                first = false;
            }

            sb.Append("],\"scope\":{\"bones\":").Append(BoneName.Count)
              .Append(",\"bonesTotal\":").Append(ScopeTotal)
              .Append(",\"muscles\":").Append(MuscleOut.Count)
              .Append(",\"musclesTotal\":").Append(MuscleTotalInRig)
              .Append(",\"rootInScope\":").Append(RootInScope ? "true" : "false")
              .Append("}},");
        }

        void AppendCost(StringBuilder sb)
        {
            sb.Append("\"cost\":{\"prepareMs\":").Append(prepareMs)
              .Append(",\"calibMs\":").Append(calibMs)
              .Append(",\"sampleUs\":").Append(sampleUs.ToString("F1", Inv))
              .Append(",\"sampleBreakdownUs\":{\"evalCurves\":").Append(evalCurvesUs.ToString("F1", Inv))
              .Append(",\"setPose\":").Append(setPoseUs.ToString("F1", Inv))
              .Append(",\"getPose\":").Append(getPoseUs.ToString("F1", Inv))
              .Append(",\"readBones\":").Append(readBonesUs.ToString("F1", Inv))
              .Append('}')
              .Append(",\"serializeMs\":").Append(serializeMs)
              .Append(",\"ticks\":").Append(Ticks)
              .Append(",\"maxTickMs\":").Append(MaxTickMs.ToString("F3", Inv))
              .Append(",\"overBudgetTicks\":").Append(OverBudgetTicks)
              .Append(",\"budgetMs\":").Append(EffectiveBudgetMs(AnimBridgeSettings.instance.frameBudgetMs))
              .Append(",\"budgetExempt\":[");
            for (var i = 0; i < BudgetExempt.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append('"').Append(BudgetExempt[i]).Append('"');
            }

            sb.Append("]}");
        }

        void AppendHierarchy(StringBuilder sb)
        {
            sb.Append("\"hierarchy\":{");
            var roots = Roots.Count > 0 ? Roots : new List<int> { 0 };
            for (var i = 0; i < roots.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                AppendNode(sb, roots[i]);
            }

            sb.Append("},");
        }

        void AppendNode(StringBuilder sb, int i)
        {
            sb.Append('"').Append(Esc(BoneName[i])).Append("\":{");
            var kids = BoneChildren[i];
            for (var k = 0; k < kids.Count; k++)
            {
                if (k > 0)
                {
                    sb.Append(',');
                }

                AppendNode(sb, kids[k]);
            }

            sb.Append('}');
        }

        void AppendBones(StringBuilder sb)
        {
            sb.Append("\"bones\":[");
            for (var i = 0; i < BoneName.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"name\":\"").Append(Esc(BoneName[i]))
                  .Append("\",\"transform\":\"").Append(Esc(BoneTransform[i].name))
                  .Append("\",\"part\":\"").Append(BonePart[i])
                  // 子树 = [i, subtreeEnd)。DFS 前序编号让「改父必动子」变成一次区间取用。
                  .Append("\",\"subtreeEnd\":").Append(SubtreeEnd[i])
                  // 自由度 = 驱动它的肌肉条数。膝盖是 2，不是 3。
                  .Append(",\"dof\":").Append(BoneMuscleOut[i].Count)
                  .Append(",\"muscles\":[");
                for (var k = 0; k < BoneMuscleOut[i].Count; k++)
                {
                    if (k > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append(BoneMuscleOut[i][k]);
                }

                sb.Append("],\"segTo\":\"").Append(Esc(BoneSegTo[i]))
                  .Append("\",\"segLen\":").Append(float.IsNaN(BoneSegLen[i]) ? "null" : F(BoneSegLen[i]))
                  .Append(",\"bind\":{\"localPos\":[")
                  .Append(F(BindLocalPos[i].x)).Append(',').Append(F(BindLocalPos[i].y)).Append(',').Append(F(BindLocalPos[i].z))
                  .Append("],\"localRotQ\":[")
                  .Append(F(BindLocalRot[i].x)).Append(',').Append(F(BindLocalRot[i].y)).Append(',')
                  .Append(F(BindLocalRot[i].z)).Append(',').Append(F(BindLocalRot[i].w))
                  .Append("]}}");
            }

            sb.Append("],");

            sb.Append("\"bindMaxMuscle\":").Append(F(BindMaxMuscle)).Append(',');

            sb.Append("\"byName\":{");
            for (var i = 0; i < BoneName.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append('"').Append(Esc(BoneName[i])).Append("\":").Append(i);
            }

            sb.Append("},");
        }

        void AppendMuscles(StringBuilder sb)
        {
            var calibrating = req.calibrate && MuscleOut.Count > 0;

            // 只输出范围内的肌肉；数组顺序即 muscleValues 的下标空间
            sb.Append("\"muscles\":[");
            for (var k = 0; k < MuscleOut.Count; k++)
            {
                var m = MuscleOut[k];
                if (k > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"name\":\"").Append(Esc(MuscleAttr[m]))
                  .Append("\",\"humanoidName\":\"").Append(Esc(HumanTrait.MuscleName[m]))
                  .Append("\",\"bone\":").Append(MuscleBone[m])
                  .Append(",\"dofAxis\":\"").Append(DofAxisName(DofRank(m))).Append('"')
                  .Append(",\"hasCurve\":").Append(MuscleCurve[m] != null ? "true" : "false")
                  .Append(",\"curve\":").Append(MuscleCurveId[k])
                  .Append(",\"limit\":{\"min\":").Append(F(MuscleLimitMin[k]))
                  .Append(",\"max\":").Append(F(MuscleLimitMax[k]))
                  .Append(",\"source\":\"").Append(MuscleLimitIsDefault[k] ? "traitDefault" : "avatar")
                  .Append("\"}");

                if (calibrating)
                {
                    // 模型：lq = rest · swingTwist(θx, θy, θz)（摆动是 Y、Z 合成的一根轴）
                    // rest = bones[bone].bind.localRotQ
                    // 复合方式由插件从 calibration.probes 拟合，桥不预设
                    sb.Append(",\"axis\":[").Append(F(MuscleAxis[k].x)).Append(',')
                      .Append(F(MuscleAxis[k].y)).Append(',').Append(F(MuscleAxis[k].z))
                      .Append("],\"slope\":").Append(F(MuscleSlope[k]))
                      .Append(",\"slopeNeg\":").Append(F(MuscleSlopeNeg[k]));
                }

                sb.Append('}');
            }

            sb.Append("],");

            // 名字 → 下标。用 .anim 里的实际名字作键——那才是可写的句柄。
            sb.Append("\"muscleByName\":{");
            for (var k = 0; k < MuscleOut.Count; k++)
            {
                if (k > 0)
                {
                    sb.Append(',');
                }

                sb.Append('"').Append(Esc(MuscleAttr[MuscleOut[k]])).Append("\":").Append(k);
            }

            sb.Append("},");

            sb.Append("\"muscleMatch\":{\"inScope\":").Append(MuscleOut.Count)
              .Append(",\"totalHumanoid\":").Append(MuscleBone.Length)
              .Append(",\"unmatched\":").Append(MuscleUnmatched);

            if (calibrating)
            {
                sb.Append(",\"calibration\":{\"at\":\"bind\",\"probeDelta\":").Append(F(CalibDelta))
                  .Append(",\"evaluations\":").Append(CalibEvaluations)
                  .Append(",\"costMs\":").Append(calibMs);

                // 组合探针的原始观测 —— 桥只报「我写了这组值，骨骼变成了什么」。
                // 复合形式怎么拟合、模型残差多大、目标可不可达，全部由插件算。
                sb.Append(",\"probes\":[");
                for (var i = 0; i < ProbeBone.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    var ids = ProbeMuscles[i];
                    var vals = ProbeValues[i];
                    sb.Append("{\"bone\":").Append(ProbeBone[i])
                      .Append(",\"muscles\":[");
                    for (var j = 0; j < ids.Length; j++)
                    {
                        if (j > 0)
                        {
                            sb.Append(',');
                        }

                        sb.Append(ids[j]);
                    }

                    sb.Append("],\"values\":[");
                    for (var j = 0; j < vals.Length; j++)
                    {
                        if (j > 0)
                        {
                            sb.Append(',');
                        }

                        sb.Append(F(vals[j]));
                    }

                    var q = ProbeRot[i];
                    sb.Append("],\"localRotQ\":[").Append(F(q.x)).Append(',').Append(F(q.y))
                      .Append(',').Append(F(q.z)).Append(',').Append(F(q.w)).Append("]}");
                }

                sb.Append("]}");
            }

            sb.Append("},");
        }

        static string DofAxisName(int dof)
        {
            return dof == 0 ? "X" : dof == 1 ? "Y" : dof == 2 ? "Z" : "?";
        }

        void AppendCurves(StringBuilder sb)
        {
            var rate = clip.frameRate > 0f ? clip.frameRate : 30f;
            sb.Append("\"sampleRate\":").Append(F(rate)).Append(',');
            sb.Append("\"curves\":[");
            for (var c = 0; c < CurveNames.Count; c++)
            {
                if (c > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"name\":\"").Append(Esc(CurveNames[c]))
                  .Append("\",\"bone\":").Append(CurveBone[c])
                  .Append(",\"muscle\":").Append(CurveMuscle[c])
                  .Append(",\"keys\":[");
                var keys = CurveKeys[c];
                for (var k = 0; k < keys.Length; k++)
                {
                    if (k > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append("{\"f\":").Append(Mathf.RoundToInt(keys[k].time * rate))
                      .Append(",\"t\":").Append(F(keys[k].time))
                      .Append(",\"v\":").Append(F(keys[k].value))
                      .Append(",\"inSlope\":").Append(F(keys[k].inTangent))
                      .Append(",\"outSlope\":").Append(F(keys[k].outTangent))
                      .Append('}');
                }

                sb.Append("]}");
            }

            sb.Append("],");
        }

        void AppendFrames(StringBuilder sb)
        {
            var b = BoneName.Count;

            sb.Append("\"frames\":[");
            for (var i = 0; i < ShotTimes.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"i\":").Append(i + frameOffset)
                  .Append(",\"t\":").Append(F(ShotTimes[i]))
                  .Append(",\"keyCount\":").Append(FrameKeyCount[i])
                  .Append('}');
            }

            sb.Append("],");

            sb.Append("\"pose\":[");
            for (var i = 0; i < LqOut.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"lq\":");
                AppendNumbers(sb, LqOut[i]);
                sb.Append(",\"wq\":");
                AppendNumbers(sb, WqOut[i]);
                sb.Append(",\"wp\":");
                AppendNumbers(sb, WpOut[i]);
                sb.Append(",\"poseResidual\":").Append(F(PoseResidual[i]));
                sb.Append('}');
            }

            sb.Append("],");

            sb.Append("\"muscleValues\":[");
            for (var i = 0; i < RequestedMuscles.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"requested\":");
                AppendCompacted(sb, RequestedMuscles[i]);
                sb.Append(",\"actual\":");
                AppendCompacted(sb, ActualMuscles[i]);
                sb.Append(",\"clamped\":[");
                var cl = ClampedMuscles[i];
                for (var k = 0; k < cl.Length; k++)
                {
                    if (k > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append(cl[k]);
                }

                sb.Append("]}");
            }

            sb.Append("],");

            sb.Append("\"paging\":{\"offset\":").Append(frameOffset)
              .Append(",\"count\":").Append(ShotTimes.Count)
              .Append(",\"total\":").Append(totalFrames)
              .Append("},");

            sb.Append("\"boneCount\":").Append(b);
        }

        void AppendSizeEstimate(StringBuilder sb)
        {
            // 估算完整未分页的响应规模，供调用方决定是否分页
            var b = BoneName.Count;
            var bytesPerFrame = b * 11 * 10 + 200;
            sb.Append(",\"sizeEstimate\":{\"bytesPerFrame\":").Append(bytesPerFrame)
              .Append(",\"totalFrames\":").Append(totalFrames)
              .Append(",\"estimatedBytes\":").Append((long)bytesPerFrame * totalFrames)
              .Append('}');
        }

        /// <summary>把 95 长度的内部肌肉数组压缩到输出的肌肉空间（范围外的丢掉）。</summary>
        void AppendCompacted(StringBuilder sb, float[] full)
        {
            sb.Append('[');
            for (var k = 0; k < MuscleOut.Count; k++)
            {
                if (k > 0)
                {
                    sb.Append(',');
                }

                sb.Append(F(full[MuscleOut[k]]));
            }

            sb.Append(']');
        }

        static void AppendNumbers(StringBuilder sb, float[] v)
        {
            sb.Append('[');
            for (var i = 0; i < v.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(F(v[i]));
            }

            sb.Append(']');
        }

        static string F(float v) => v.ToString("G7", Inv);

        static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }

            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        #endregion

        #region 释放

        /// <summary>释放预览场景与实例，绝不触碰用户正在编辑的场景。</summary>
        public override void Dispose()
        {
            try
            {
                handler?.Dispose();
            }
            catch
            {
                // 释放失败不应影响请求结果
            }

            handler = null;

            if (instance != null)
            {
                UnityEngine.Object.DestroyImmediate(instance);
                instance = null;
            }

            if (previewScene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(previewScene);
            }
        }

        #endregion
    }
}
