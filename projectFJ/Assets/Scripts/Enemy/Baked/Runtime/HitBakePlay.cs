using System.Collections.Generic;
using RagDoll.Runtime;
using UnityEngine;

/// <summary>
/// <b>Play 模式受击烘焙</b>。调用方只做两件事：
/// <para>① 给 Animator 输入动画信息（速度档 + 相位，手动求值一次）；</para>
/// <para>② 调 <see cref="RagdollBlend.Hit"/>。之后<b>只读</b>，直到窗口自己关闭。</para>
///
/// <para><b>时序硬约束（组件语义，不可违反）</b>：</para>
/// <list type="bullet">
/// <item>新一记 Hit 必须在<b>上一窗口已关闭</b>（<c>IsActive == false</c>）之后，且留冷却帧；</item>
/// <item>窗口内不再施力 —— 窗口内重复 Hit 会“复位到基准再重新给力”（组件每记独立处理）；</item>
/// <item>记录只发生在窗口存活期内：每物理步读一次 12 根物理骨的位姿，窗口关立即停；</item>
/// <item>不写任何姿态/速度/状态；不补造数据点、不做重采样、不预设记录长度。</item>
/// </list>
///
/// <para><b>数据</b>：每个物理步一个采样点，点 k ≈ 第 (k+1) 个物理步后（约 (k+1)×fixedDeltaTime 秒处），
/// 存<b>物理骨相对模型根的旋转</b>（12 根；纯物理侧的结果）。消费端在“速度×相位×方向”的物理姿态空间里
/// 混合出结果，再按 <c>w</c> 叠加到动画侧上（与 <c>RagdollBlend</c> 的混合对象一致）。</para>
///
/// <para><b>冒烟（smokeSubset）</b>：不烘网格，而是做一次“真实 vs 烘焙”对比 ——
/// 同帧、同格、同冲量，对两个实例各打一记（A=对照实例，B=烘焙实例），
/// 两侧用同一套只读记录（每物理步一次），窗口关后逐点/逐骨对比并出报告（不写资产）。</para>
///
/// <para><b>执行层（自动）</b>：worker 分帧创建 + 预热；并行数自动（按核数 × 2 起步、**上限 32**；
/// 钉住帧率后口径与并行数无关，所以不再往上顶），
/// 未钉帧率时若实测帧率低于安全线会自动降并行（保证主线程帧率 ≥ 物理步率，
/// 否则一帧多步会让采样缺失、并在日志里报警）。烘焙实例上 <c>offsetFilterTau = 0</c>
/// （输出滤波与烘焙数据无关，先关掉以避开它的开销/问题；不改 prefab）。</para>
/// </summary>
[DefaultExecutionOrder(-100)]
[DisallowMultipleComponent]
public class HitBakePlay : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 常量与接线（Inspector）

    const string StateName = "Locomotion";
    const string BlendParam = "velocity";

    // ── 执行层常量（自动并行 / 守卫）──
    // ★ 并行上限：钉住帧率之后，并行只花墙钟、不改口径（每步固定占 帧率/50 帧 ⇒ 不可能丢样），
    //   所以上限放宽到 32；实际数量按核数×2 起步（主线程没渲染压力时，物理是吃满多核的）。
    const int MaxWorkers = 32;
    const int MinWorkers = 2;
    const int WarmupFrames = 30;          // 所有 worker 创建完后，再等这么多帧才开烘
    const int IdleCooldownFrames = 2;     // 窗口关后至少隔 2 帧再发下一格
    const int OpenTimeoutFrames = 5;      // 发格后这么多帧窗口还没开 ⇒ 报错中止
    const float SafeFps = 60f;            // 【未钉帧率时】低于它就降并行（留出高于 50Hz 物理步率的余量）
    const float DangerFps = 52f;          // 【未钉帧率时】低于它：一帧可能多步、采样会缺，报警
    const float FpsWindow = 0.5f;

    [Header("★ 帧率口径（烘焙与冒烟都生效 —— 先看这个）")]
    [Tooltip(">0 时：**烘焙与冒烟都生效** —— 整个 Play 期间把 Time.captureFramerate 设成该值，\n" +
             "也就是把「每帧推进多少游戏时间」钉住 ⇒ 帧/步比 = 该值 / 物理步率 被固定（50 ⇒ 1.00；240 ⇒ 4.85）。\n" +
             "\n" +
             "为什么要钉：帧率是通过「锚点 FollowPinnedBone（kinematic，约束端）+ 驱动目标 FeedJointTargets\n" +
             "（弹簧）」的姿态参与物理的 —— 同一格、同一冲量下，帧/步比 1.00 ⇒ 整窗峰值 163.1°，4.85 ⇒ 7.5°\n" +
             "（结论见《物理侧烘焙-设计文档》§0.1-#2，做法见 §6.2）。不钉的话，烘出来的表只对「烘焙那一刻\n" +
             "编辑器跑多快」成立（实测跨运行 4.1–4.8 帧/步，另有 19–24 帧/步的记录）。\n" +
             "\n" +
             "★ 钉住之后：① 采样不可能丢（每步固定占 该值/50 帧，永远一帧一步以内）；\n" +
             "② 口径与真实帧率/并行数无关 —— 真实帧率只影响墙钟，所以并行可以往高了拉；\n" +
             "③ 口径会写进资产（HitBakeAsset.controlFps），口径不同的资产与冒烟不再做逐点比对。\n" +
             "建议 240（游戏高帧档）。0 = 不钉（旧行为）。退出 Play / 组件销毁时自动还原。")]
    [UnityEngine.Serialization.FormerlySerializedAs("smokeCaptureFramerate")]
    public int captureFramerate = 0;

    [Header("来源")]
    public GameObject sourcePrefab;
    [Tooltip("prefab 的 controller 是置空的，必须手动给 Monster.controller")]
    public RuntimeAnimatorController controller;
    public string outputFolder = "Assets/Scripts/Enemy/Baked/data";

    [Header("网格")]
    public HumanBodyBones[] hitBones =
        { HumanBodyBones.Head, HumanBodyBones.Chest, HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm };
    public int dirCount = 8;
    public float dirOffsetDeg = 0f;
    public float dirElevationDeg = 15f;
    public int velocitySteps = 32;
    public float velocityMin = 0f, velocityMax = 2f;
    public int phaseSteps = 16;

    [Header("冲量")]
    public float impulseSpeed = 30f;
    public float impulseMass = 0.02f;
    [Range(0f, 1f)] public float alongBone = 1f;

    [Header("执行工具（环境）")]
    public bool disableCameras = true, disableRenderers = true;
    [Tooltip("冒烟 = 做一次【真实 vs 烘焙】对比：同帧、同格、同冲量，对“对照实例”和“烘焙实例”各打一记，\n" +
             "  两侧用同一套只读记录（每物理步一次），窗口关后逐点对比出报告（不写资产）")]
    public bool smokeSubset = false;
    [Tooltip("冒烟的方位选择：0..dirCount-1。对比台打哪个方位这里就选哪个，保证两边同口径（默认 0）")]
    public int smokeDirIndex = 0;
    [Tooltip("冒烟打哪根骨（默认 Head）。⚠ 它是「格」的受击骨轴，与 hitBones 数组的顺序无关：\n" +
             "真正打的格子 = 速度档 0 · 相位 0 · 这根骨 · 方位#smokeDirIndex（与全量烘焙里的那一格一一对应）。")]
    public HumanBodyBones smokeHitBone = HumanBodyBones.Head;
    [Tooltip("冒烟对照资产（可选）：把已烘出的 Hit_*.asset 拖进来。填上之后，冒烟报告会把【资产里同一格】的 12 根骨 TRS " +
             "直接读出来，与本次实测的管线/对照三方并排 —— 用来回答“烘焙下来的 body TRS 到底等不等于实机物理”。\n" +
             "留空则只做 管线 vs 对照。")]
    public HitBakeAsset smokeAsset;
    [Header("★ 冒烟可视化（只在自己的显示实例上做；不碰 worker / 对照实例、不改它们的组件）")]
    [Tooltip("冒烟出完报告后，克隆一台**独立的显示实例**，把这次记到的受击播一遍。\n" +
             "写回规则与运行端**完全一致**：动画照常播、只写参与集合（MarkActive 那几根）、根→叶、只写旋转、不碰位置。")]
    public bool smokeVisualize = true;
    [Tooltip("按一下从 τ=0 重播一次（与对比台同一套语义）")]
    public KeyCode previewKey = KeyCode.H;
    public float progressLogSeconds = 3f;
    [Tooltip("完成时弹窗提示。注意：Unity 会把弹窗内容以“Full dialog message + 调用堆栈”的形式转录进 Console ——\n" +
             "  那段转录看起来像报错，其实只是弹窗记录；因此默认关闭，完成提示以 Console 的 [HitBake]/[HitSmoke] 报告为准。")]
    public bool showDialogOnFinish = false;

    public string Status { get; private set; } = "";

    #endregion

    #region 运行时状态（worker / 记录 / 诊断）

    class Worker
    {
        public Animator animator;
        public RagdollBlend ragdoll;
        public Transform[] muscles, targets;   // 12 根：muscle = 物理骨（记录对象）；target = 渲染骨（历史保留，当前记录不再使用）
        public Transform impulseFrame;         // ★ 施力方位/仰角的基准 = **模型根**（= animator.transform）
        public Rigidbody[] bodies;             // ★ 诊断：muscle 上的刚体 —— 用来读"物理姿态"，与 Transform 姿态对照
        public Quaternion[] buf;               // 本格记录（每物理步一个点，最多 stepsExpected）
        public Quaternion[] bufBody;           // ★ 诊断：同一时刻的 Rigidbody 姿态（相对模型根）
        public float[] bufGap;                 // ★ 诊断：Transform 姿态与 Rigidbody 姿态的夹角（逐骨）
        public float[] bufGapA;                // ★ 诊断：**物理骨 vs 同槽位动画骨**的夹角（逐骨）——判"腿有没有动到"
        public float[] bufOmega;               // ★ 诊断：Rigidbody 角速度大小（逐骨，°/s）
        public int[] bufDyn;                   // ★ 诊断：该物理步上有几根骨是动态（非 kinematic）——确认 release 生效
        public int[] bufKin;                   // ★ 诊断：同上，但**按位**记"哪几根"是动态（bit k = 骨 k 动态）
        public Quaternion[] bufRef;            // ★「窗口开始」参考姿态（= 施力那一刻的动画姿态，组件复位给物理骨的目标）
        public int refOpenWait;                // ★ 参考姿态是在窗口开启后第几帧取的（0 = 同一帧，最干净）
        public int pendingCell = -1;           // ★ 两段式发车：① 已摆姿态、等下一帧施力的格号（-1 = 空闲）
        public int pendingGridCell = -1;       // ★ 同上的**网格格号**（w.cell 用；冒烟时会与 pendingCell 不同）
        public Quaternion[] bufAnim;           // ★ 同一步的**动画骨**姿态（根相对）—— 用来算"物理骨相对动画的偏移"
        public int recorded;
        public bool recording, opened;
        public int openWait, idleFrames;
        public int cell, wi;
    }

    readonly List<Worker> workers = new List<Worker>();
    readonly List<Camera> camerasOff = new List<Camera>();

    // 网格
    int[] cellDir, cellBone, cellTrack, cellPhase;
    int cellCount, nextCell, doneCells;
    int[] cellRecorded;                    // 诊断：每格实际记录点数

    // 时间/采样
    float dt;
    float windowSeconds, riseFraction;
    int stepsExpected;
    int rigidCount;
    float[] velocities, trackLength;
    Quaternion[] data;

    // 状态机
    enum Phase { Creating, Warming, Running, SmokePreview }
    Phase phase = Phase.Creating;
    int created, warmLeft;
    int maxWorkers, activeLimit, parallelDrops;

    // 冒烟对比（真实 vs 烘焙）：烘焙侧 = 管线里烘第 0 格的 worker；对照 = 同帧陪跑实例
    Worker smokeRef, smokeBakeWorker;
    Vector3 smokeBakeImpulse;
    /// <summary>★ 诊断：两侧"这一记的力学几何"读数（力臂 / 施力点到质心 / 有效力臂）—— 在施力那一刻采集。</summary>
    string smokeLeverLog = "";
    /// <summary>★ 诊断：每种侧（管线 / 对照）只记第一记 —— 冒烟期间其它 worker 也会吃格，不设限会刷屏。</summary>
    bool smokeLeverGotBake, smokeLeverGotRef;
    /// <summary>★ 诊断：这一记**本该**解开几根骨（= 参与集合 − 锚点），用于核对实测"动态骨数"。</summary>
    int smokeExpectedDyn = -1;
    // ★ 诊断：窗口内"每帧跑了几个物理步"的分布 —— 采样能不能跟上物理，一眼可读。
    int smokeFrames0, smokeFrames1, smokeFrames2p, smokeStepsExtra;
    Quaternion[] smokeRefTrack;
    int smokeRefCount, smokeRefCap;
    bool smokeRefOpened, smokeRefClosed, smokeCompared;
    int smokeRefWait;

    // ★ 冒烟结果（**内存保留** —— 可视化之后再单独做时读它，或读落盘的小表 HitSmoke_*）
    public sealed class SmokeResult
    {
        public Quaternion[] track;      // [点][骨]（根相对姿态）——**已复制**，不会被后续烘焙覆盖
        public int rows, bones;
        public string[] boneNames;
        public float dt, windowSeconds, riseFraction, impulse, along;
        public HumanBodyBones hitBone;
        public int dirIndex, captureFramerate;
    }
    /// <summary>上一次冒烟的结果（内存保留；null = 还没跑过冒烟）。</summary>
    public SmokeResult LastSmoke { get; private set; }

    // ★ 冒烟可视化：**自己的一台显示实例**（克隆出来的独立对象；不碰 worker/对照实例）
    GameObject visGo;
    Animator visAnim;
    Transform visRoot;
    Transform[] visBones;
    int[] visOrder;                    // 根 → 叶
    bool[] visActive;                  // 参与集合（复刻 MarkActive：受击骨子树 ∪ 受击骨→锚点链）
    Quaternion[] visAnimLocal;         // 纯动画（写骨骼之前先读）
    float visTau;

    // 帧率守卫
    float fpsWinStart;
    int fpsWinFrames, frames;
    float fps;
    int multiStepLost;                     // 采样期间被丢的物理步数（一帧多步时）
    int multiStepLogged;

    float wallStart, nextLog;
    int lastFixedSeen, fixedSteps;
    bool aborted;
    int savedVSync;
    bool savedRunInBg;
    int savedCaptureFramerate;

    #endregion

    #region 初始化


    void Start()
    {
        if (!sourcePrefab || !controller)
        {
            if (enableLogs) Debug.LogError("[HitBake] 缺少 sourcePrefab / controller", this);
            enabled = false; return;
        }

        dt = Time.fixedDeltaTime;

        // 用一个临时实例读窗口参数 / 各档周期
        var probe = Instantiate(sourcePrefab, transform);
        var pa = probe.GetComponentInChildren<Animator>(true);
        pa.runtimeAnimatorController = controller;
        pa.applyRootMotion = false;
        pa.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        var pr = probe.GetComponentInChildren<RagdollBlend>(true);
        if (!pr) { if (enableLogs) Debug.LogError("[HitBake] 找不到 RagdollBlend", this); enabled = false; return; }
        windowSeconds = pr.windowSeconds;
        riseFraction = pr.riseFraction;
        DestroyImmediate(probe);

        stepsExpected = Mathf.Max(2, Mathf.CeilToInt(windowSeconds / dt));

        int steps = Mathf.Max(1, velocitySteps);
        velocities = new float[steps];
        trackLength = new float[steps];
        var probe2 = Instantiate(sourcePrefab, transform);
        var pa2 = probe2.GetComponentInChildren<Animator>(true);
        pa2.runtimeAnimatorController = controller;
        pa2.applyRootMotion = false;
        pa2.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        for (int i = 0; i < steps; i++)
        {
            velocities[i] = steps == 1 ? velocityMin : Mathf.Lerp(velocityMin, velocityMax, i / (float)(steps - 1));
            pa2.SetFloat(BlendParam, velocities[i]);
            pa2.Play(StateName, 0, 0f);
            pa2.Update(0f);
            trackLength[i] = pa2.GetCurrentAnimatorStateInfo(0).length;
        }
        DestroyImmediate(probe2);

        BuildGrid();

        // 自动并行：按核数起步。
        // ⚠ 钉了帧率时并行**不影响口径**（采样不可能丢），只影响墙钟 ⇒ 可以贪一点；
        //   没钉帧率时仍按"核数−2"保守起步，因为那时帧率就是物理口径的一部分、且怕丢样。
        maxWorkers = captureFramerate > 0
            ? Mathf.Clamp(SystemInfo.processorCount * 2, MinWorkers, MaxWorkers)
            : Mathf.Clamp(SystemInfo.processorCount - 2, MinWorkers, MaxWorkers);
        activeLimit = maxWorkers;

        // 环境
        savedVSync = QualitySettings.vSyncCount;
        QualitySettings.vSyncCount = 0;
        savedRunInBg = Application.runInBackground;
        Application.runInBackground = true;
        if (disableCameras)
            foreach (var c in Camera.allCameras)
                if (c.enabled) { c.enabled = false; camerasOff.Add(c); }

        wallStart = Time.realtimeSinceStartup;
        fpsWinStart = wallStart;
        nextLog = wallStart + progressLogSeconds;

        // ★ 诊断：两种模式都要清零（烘焙模式要看 cell0 的帧/步分布与力学几何）
        smokeLeverLog = "";
        smokeLeverGotBake = false; smokeLeverGotRef = false;
        smokeFrames0 = smokeFrames1 = smokeFrames2p = smokeStepsExtra = 0;

        // ★ 帧率口径：**烘焙与冒烟都要钉**（见《物理侧烘焙-设计文档》§0.1-#2、§6.2）
        //   帧率是通过「锚点 FollowPinnedBone（kinematic，约束端）+ 驱动目标 FeedJointTargets（弹簧）」
        //   的姿态参与物理的 ⇒ 不钉的话，表只对"烘焙那一刻编辑器的帧率"成立。
        if (captureFramerate > 0)
        {
            savedCaptureFramerate = Time.captureFramerate;
            Time.captureFramerate = captureFramerate;
        }
        string pinLine = captureFramerate > 0
            ? $"钉帧率 captureFramerate={captureFramerate}（帧/步 = {captureFramerate * dt:F2}；退出时还原 {savedCaptureFramerate}）"
        : "不钉帧率（帧/步比由编辑器当时帧率决定 —— 表只对那一刻成立，见设计文档 §0.1-#2、§6.2）";

        if (smokeSubset)
        {
            if (enableLogs) Debug.Log($"[HitBake] 冒烟：格 {smokeHitBone} · " +
                      $"方位#{smokeDirIndex}({dirOffsetDeg + 360f * smokeDirIndex / Mathf.Max(1, dirCount):F0}°) · 速度档#0 · 相位#0 · " +
                      $"J={impulseSpeed * impulseMass:F4}N·s · along {alongBone:F2}\n" +
                      $"  {pinLine}");
        }
        else
            // ⚠ 这里不能打 rigidCount：它要到 worker 建好后才有值，早先是 0（日志会写成"× 0 骨 = 0 元素"）。
            if (enableLogs) Debug.Log($"[HitBake] 准备：{cellCount} 格 × {stepsExpected} 点/格（骨数与总元素数在 worker 建好后确认）\n" +
                      $"  物理 {1f / dt:F0}Hz → 每格预计 {stepsExpected} 个采样点；窗口 {windowSeconds:F2}s；" +
                      $"冲量 {impulseSpeed * impulseMass:F4}N·s · 施力点 along {alongBone:F2}\n" +
                      $"  自动并行上限 {maxWorkers}（核数 {SystemInfo.processorCount}）——分帧创建、预热 {WarmupFrames} 帧后开烘\n" +
                      $"  {pinLine}\n" +
                      $"  worker 实例上 offsetFilterTau=0（烘焙专用，不改 prefab）");
    }

    void BuildGrid()
    {
        int d0 = Mathf.Max(1, dirCount);
        int b0 = hitBones != null && hitBones.Length > 0 ? hitBones.Length : 1;
        int t0 = Mathf.Max(1, velocitySteps);
        int p0 = Mathf.Max(1, phaseSteps);

        cellCount = d0 * b0 * t0 * p0;
        cellDir = new int[cellCount]; cellBone = new int[cellCount];
        cellTrack = new int[cellCount]; cellPhase = new int[cellCount];
        int n = 0;
        for (int t = 0; t < t0; t++)
        for (int p = 0; p < p0; p++)
        for (int b = 0; b < b0; b++)
        for (int d = 0; d < d0; d++)
        { cellTrack[n] = t; cellPhase[n] = p; cellBone[n] = b; cellDir[n] = d; n++; }
    }

    #endregion

    #region 主循环：创建 → 预热 → 运行（发格 + 只读记录）


    void FixedUpdate() { fixedSteps++; }

    void LateUpdate()
    {
        // ★ 冒烟可视化：报告出完后，本组件只再驱动"自己那台显示实例"
        if (phase == Phase.SmokePreview) { StepSmokePreview(); return; }
        if (aborted) return;

        switch (phase)
        {
            case Phase.Creating:
            {
                int target = maxWorkers + (smokeSubset ? 1 : 0);
                if (created < maxWorkers)
                {
                    var nw = CreateWorker(created);
                    if (nw == null) return;                 // 已 Abort
                    workers.Add(nw); created++;
                }
                else if (smokeSubset && created == maxWorkers)
                {
                    var nw = CreateWorker(created);
                    if (nw == null) return;
                    smokeRef = nw; created++;
                }
                if (aborted) return;
                if (created >= target)
                {
                    // 用第一个 worker 的实解结果定 12 根骨的全局轴（所有 worker 同 prefab）
                    rigidCount = Mathf.Max(1, workers[0].muscles.Length);
                    if (!smokeSubset)
                    {
                        long total = (long)Mathf.Max(1, dirCount) * Mathf.Max(1, hitBones.Length) *
                                     Mathf.Max(1, velocitySteps) * Mathf.Max(1, phaseSteps) * stepsExpected * rigidCount;
                        data = new Quaternion[total];
                        cellRecorded = new int[cellCount];
                    }
                    phase = Phase.Warming;
                    warmLeft = WarmupFrames;
                    long totalElems = (long)Mathf.Max(1, dirCount) * Mathf.Max(1, hitBones.Length) *
                                      Mathf.Max(1, velocitySteps) * Mathf.Max(1, phaseSteps) * stepsExpected * rigidCount;
                    if (enableLogs) Debug.Log($"[HitBake] {maxWorkers} 个 worker 已创建" +
                              (smokeSubset ? "，另加 1 个同帧对照实例" : "") +
                              $"，预热 {WarmupFrames} 帧……（{rigidCount} 骨/格 ⇒ {totalElems:N0} 元素" +
                              $"{(smokeSubset ? "" : $"，约 {totalElems * 16L / 1048576.0:F0} MB")}）");
                }
                return;
            }

            case Phase.Warming:
                if (--warmLeft <= 0)
                {
                    phase = Phase.Running;
                    lastFixedSeen = fixedSteps;      // 从进入 Running 这一刻起统计“本帧是否有物理步”
                    wallStart = Time.realtimeSinceStartup;
                    fpsWinStart = wallStart;
                    nextLog = wallStart + progressLogSeconds;
                    if (enableLogs) Debug.Log($"[HitBake] 开始烘（自动并行 {activeLimit}）：{cellCount} 格，每格预计 {stepsExpected} 个采样点");
                }
                return;
        }

        // ── Running ──
        frames++;

        // 本帧是否跑过物理步
        int dSteps = 0;
        {
            int total = fixedSteps;
            dSteps = total - lastFixedSeen;
            lastFixedSeen = total;
        }
        bool stepped = dSteps > 0;
        bool anyRecording = false;
        bool cell0Recording = false;      // ★ 诊断：烘焙模式下 cell0 是否正在录（帧/步分布只统计这一窗）

        // 1) worker 驱动
        for (int wi = 0; wi < workers.Count; wi++)
        {
            var w = workers[wi];

            if (!w.recording)
            {
                w.idleFrames++;
                // 落后于并行上限的 worker 永久退役（关掉 Animator 省主线程）
                if (wi >= activeLimit)
                {
                    if (w.animator.enabled) w.animator.enabled = false;
                    continue;
                }
                // ⚠ 两段式发车：等第二段（pendingCell ≥ 0）时**不能**再要求 nextCell < cellCount，
                //   否则最后一格会卡在第一段、永远不施力。
                if ((w.pendingCell >= 0 || nextCell < cellCount) &&
                    w.idleFrames >= IdleCooldownFrames && !w.ragdoll.IsActive)
                    StartCell(w);
                continue;
            }

            // ── 记录中 ──
            anyRecording = true;
            if (w.cell == 0) cell0Recording = true;      // ★ 诊断：烘焙模式下也把 cell0 当"被观测对象"（与冒烟同口径）
            if (!w.opened)
            {
                if (w.ragdoll.IsActive)
                {
                    w.opened = true;
                    w.refOpenWait = w.openWait;
                }
                else if (++w.openWait > OpenTimeoutFrames)
                {
                    if (enableLogs) Debug.LogError($"[HitBake] 格{w.cell}：Hit 后 {OpenTimeoutFrames} 帧窗口仍未打开 —— 中止（不受信任的数据）", this);
                    Abort(); return;
                }
                else continue;
            }

            if (!w.ragdoll.IsActive)
            {
                FinishCell(w);      // 窗口已关：收格（只读阶段结束）
                continue;
            }

            if (stepped)
            {
                if (w.recorded < stepsExpected)
                {
                    int off = w.recorded * rigidCount;
                    for (int k = 0; k < rigidCount; k++) w.buf[off + k] = RawAt(w, k);
                    // ★ 冒烟额外记：同一物理步上的 Rigidbody 姿态 / 角速度 / 动态骨数（分辨"物理弱"与"读出来弱"）
                    if (smokeSubset || w.cell == 0) CapturePhysReadout(w, w.recorded, off);
                    w.recorded++;
                }
            }
        }

        // 记录期间一帧多步 ⇒ 中间物理态读不到（采样缺失）
        if (stepped && dSteps > 1 && anyRecording) multiStepLost += dSteps - 1;

        // ★ 自驱动路径的每帧入口：RagdollBlend 不再注册 Unity 生命周期回调，
        //   由本工具在**动画求值之后**（本回调就是）显式推一步。
        //   必须排在 worker 驱动（含本帧的 HitCell 施力）之后：这样窗口开的就是"我们摆的那个相位"，
        //   与缓存 hitStartTime 的老时序完全一致。窗口内不再施力 ⇒ 保持段不会被触发。
        for (int wi = 0; wi < workers.Count; wi++) workers[wi].ragdoll.TickSelfDriven();
        if (smokeRef != null && smokeRef.ragdoll) smokeRef.ragdoll.TickSelfDriven();

        // ★ 诊断：窗口存活期内统计"每帧几个物理步"（0/1/≥2）—— 一帧多步 ⇒ 采样跟不上物理
        if (smokeSubset ? (anyRecording || (smokeRefOpened && !smokeRefClosed)) : cell0Recording)
        {
            if (dSteps <= 0) smokeFrames0++;
            else if (dSteps == 1) smokeFrames1++;
            else { smokeFrames2p++; smokeStepsExtra += dSteps - 1; }
        }

        // 冒烟：同帧对照实例的只读跟踪 + 两侧关窗后的对比
        if (smokeSubset)
        {
            SmokeTrackRef(stepped);
            if (!enabled) return;
        }

        // 2) 帧率守卫
        fpsWinFrames++;
        float now = Time.realtimeSinceStartup;
        if (now - fpsWinStart >= FpsWindow)
        {
            fps = fpsWinFrames / Mathf.Max(1e-4f, now - fpsWinStart);
            fpsWinFrames = 0; fpsWinStart = now;

            // ★ 钉了帧率 ⇒ "主线程帧率 < 物理步率" 这个危险根本不存在（每步固定占 帧率/50 帧，
            //   永远不可能一帧多步）⇒ **不降并行**。真实 fps 只反映墙钟快慢，降并行反而更慢。
            if (captureFramerate <= 0 && fps < SafeFps && activeLimit > MinWorkers)
            {
                int old = activeLimit;
                activeLimit = Mathf.Max(MinWorkers, activeLimit - 2);
                parallelDrops++;
                if (enableLogs) Debug.LogWarning($"[HitBake] 实测 {fps:F0} fps < 安全线 {SafeFps:F0} ⇒ 并行 {old} → {activeLimit}（防采样缺失）");
            }
            if (fps < DangerFps)
                if (enableLogs) Debug.LogWarning(captureFramerate > 0
                    ? $"[HitBake] 实测 {fps:F0} fps < {DangerFps:F0}：帧率已钉 {captureFramerate} ⇒ 只是墙钟变慢，口径与采样都不受影响"
                    : $"[HitBake] ⚠ 实测 {fps:F0} fps < {DangerFps:F0}：一帧可能多步，采样可能缺失");
            if (multiStepLost > multiStepLogged)
            {
                if (enableLogs) Debug.LogWarning($"[HitBake] ⚠ 已丢 {multiStepLost} 个物理步采样（一帧多步）——" +
                                 $"若持续出现请降低并行或提高机器帧率");
                multiStepLogged = multiStepLost;
            }
        }

        // 3) 进度
        float wall = now - wallStart;
        Status = $"{doneCells}/{cellCount} 格   并行 {activeLimit}   {fps:F0} fps   墙钟 {wall:F0}s";
        if (now >= nextLog)
        {
            nextLog = now + Mathf.Max(1f, progressLogSeconds);
            float perCell = doneCells > 0 ? wall / doneCells : 0f;   // 墙钟/格（已含并行分摊）
            float eta = (cellCount - doneCells) * perCell;
            if (enableLogs) Debug.Log($"[HitBake] {doneCells}/{cellCount} 格（{100f * doneCells / Mathf.Max(1, cellCount):F0}%）  " +
                      $"并行 {activeLimit}  {fps:F0} fps  用时 {wall:F0}s  预计剩余 {eta:F0}s");
        }

        // ⚠ 冒烟模式**不能**走 Finish：它没有网格数据（data 为空），Finish 会去写资产
        if (!smokeSubset && doneCells >= cellCount) Finish();
    }

    #endregion

    #region 单格：发格 / 收格


    /// <summary>
    /// 冒烟要打的那一格 = <b>速度档 0 · 相位 0 · 受击骨 <see cref="smokeHitBone"/> · 方位 #<see cref="smokeDirIndex"/></b>。
    /// 展开顺序与 <see cref="BuildGrid"/> 一致（<c>for t, p, b, d</c>）⇒ <c>cell = ((t·p0 + p)·b0 + b)·d0 + d</c>。
    /// <para>这样它就与全量烘焙里的那一格**一一对应**，④ 的资产比对才有意义。</para>
    /// </summary>
    int SmokeCell()
    {
        int b0 = (hitBones != null && hitBones.Length > 0) ? hitBones.Length : 1;
        int p0 = Mathf.Max(1, phaseSteps);
        int d0 = Mathf.Max(1, dirCount);

        int b = -1;
        if (hitBones != null)
            for (int i = 0; i < hitBones.Length; i++)
                if (hitBones[i] == smokeHitBone) { b = i; break; }
        if (b < 0)
        {
            string fb = (hitBones != null && hitBones.Length > 0) ? hitBones[0].ToString() : "?";
            if (enableLogs) Debug.LogWarning($"[HitBake] 冒烟受击骨 {smokeHitBone} 不在 hitBones 列表里 ⇒ 退回 {fb}");
            b = 0;
        }

        int d = Mathf.Clamp(smokeDirIndex, 0, d0 - 1);
        if (d != smokeDirIndex)
            if (enableLogs) Debug.LogWarning($"[HitBake] smokeDirIndex={smokeDirIndex} 超出 dirCount={d0} ⇒ " +
                             $"方位被压成 #{d}（力方向也就不会跟着 index 变）。" +
                             $"要让冒烟能试这个方位，把 dirCount 调到 ≥ {smokeDirIndex + 1}（正式烘焙本来就是 8），" +
                             $"或用 dirOffsetDeg 改基准角。⚠ 别指望「冒烟能打烘焙打不出的方位」——那两边就对不上了。");
        return ((0 * p0 + 0) * b0 + b) * d0 + d;
    }

    void StartCell(Worker w)
    {
        // ── ① 第一段：只摆姿态，**不施力**（下一帧才施力，见下面的说明）──
        if (w.pendingCell < 0)
        {
            int c0 = nextCell++;
            // 冒烟：第一格固定打「速度档 0 · 相位 0 · smokeHitBone · 方位#smokeDirIndex」
            // ⚠ 用**格子号**算出来（旧代码把 smokeDirIndex 当格子号用，只在"骨在 hitBones[0] 且 dirCount=8"时碰巧成立）
            int armCell0 = (smokeSubset && c0 == 0) ? SmokeCell() : c0;
            w.pendingCell = armCell0;              // ⚠ 存**要打的那一格**（冒烟时 ≠ 网格格号 c0）
            w.pendingGridCell = c0;                // 网格格号只用于 w.cell / 格数统计
            PoseCell(w, armCell0);
            if (smokeSubset && c0 == 0 && smokeRef != null && smokeRef != w)
                PoseCell(smokeRef, armCell0);       // 对照实例：同一帧摆同一个相位
            return;
        }

        // ── ② 第二段：这时渲染骨上才是我们摆的相位 ⇒ 抄快照 + 施力 + 开始只读记录 ──
        int c = w.pendingCell;                     // = 要打的那一格（姿态与施力必须用同一个，别再分叉）
        int gridCell = w.pendingGridCell;
        w.pendingCell = -1;
        w.pendingGridCell = -1;
        Vector3 imp = HitCell(w, c);
        if (aborted) return;

        // 冒烟：烘焙侧（管线）拿到**网格第 0 格**时，同一帧对参考实例打同一记（用网格格号判断，
        // 因为冒烟打的格子号是 SmokeCell() 映射后的，未必是 0）
        if (smokeSubset && gridCell == 0)
        {
            smokeBakeWorker = w;
            smokeBakeImpulse = imp;
            SmokeArmReference(c);
            if (aborted) return;
        }

        // 只读阶段开始
        w.cell = gridCell;
        w.recorded = 0;
        w.opened = false;
        w.openWait = 0;
        w.recording = true;
    }

    /// <summary>摆姿势 + 施力（唯一一次组件调用）。c = 网格格号。返回实际施加的冲量向量（冒烟对账用）。</summary>
    /// <remarks>
    /// ⚠ **不要**给这个方法加"方位角覆盖"之类的旁路：冒烟与全量烘焙必须共用同一条施力路径，
    /// 而且方位必须来自**格子**（冒烟 = 烘焙的那一格）。一开旁路，"烘焙结果与冒烟匹配"就没有保证了。
    /// </remarks>
    /// <summary>
    /// ① <b>摆姿态</b>（唯一一次 animator 入口）。
    /// <para>⚠⚠ <b>它不会当场写到渲染骨上</b>：`Play + Update(0f)` 只是把状态与时间设好，
    /// 真正把姿态落到骨骼要等**下一次动画求值**（下一帧的动画阶段）。所以这一步必须**提前一帧**做，
    /// 见 <see cref="StartCell"/> 的两段式发车。</para>
    /// </summary>
    void PoseCell(Worker w, int c)
    {
        int t = cellTrack[c], p = cellPhase[c];
        w.animator.SetFloat(BlendParam, velocities[t]);
        w.animator.Play(StateName, 0, p / (float)Mathf.Max(1, phaseSteps));
        w.animator.Update(0f);
    }

    /// <summary>
    /// ② <b>抄快照 + 施力</b>（唯一一次组件调用）。
    /// <para>调用时渲染骨上必须**已经**是我们摆的那个相位（即 ① 之后隔了一帧动画求值），
    /// 否则组件 `BeginWindow()` 的复位会抄到**旧姿态**（实测整具骨架偏 7–53°，非参与骨还会把这个
    /// 错基准一直带进烘焙数据）。</para>
    /// </summary>
    Vector3 HitCell(Worker w, int c)
    {
        int b = cellBone[c], d = cellDir[c];
        var bone = hitBones[b];

        int hitIdx = -1;
        for (int k = 0; k < w.muscles.Length; k++)
            if (w.muscles[k] && w.muscles[k].name == bone.ToString()) { hitIdx = k; break; }
        if (hitIdx < 0)
        {
            if (enableLogs) Debug.LogError($"[HitBake] 骨表里没有 {bone}（Muscles 未解析到）", this);
            Abort(); return Vector3.zero;
        }

        // ★ 「窗口开始」快照 = 此刻渲染骨上的姿态（= 我们摆的相位）= 组件 BeginWindow 复位会抄到的那个
        if (w.bufRef != null)
        {
            Quaternion invRootRef = Quaternion.Inverse(w.animator.transform.rotation);
            for (int k = 0; k < rigidCount; k++)
            {
                var tgt = (w.targets != null && k < w.targets.Length) ? w.targets[k] : null;
                w.bufRef[k] = tgt ? invRootRef * tgt.rotation : Quaternion.identity;
            }
        }
        // 施力（唯一一次组件调用）
        float az = (dirOffsetDeg + 360f * d / Mathf.Max(1, dirCount)) * Mathf.Deg2Rad;
        float el = dirElevationDeg * Mathf.Deg2Rad;
        var local = new Vector3(Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
        var frame = w.impulseFrame ? w.impulseFrame : w.animator.transform;      // ★ 模型根（方位/仰角在它里面解释）
        var imp = frame.rotation * local * (impulseSpeed * impulseMass);
        if (smokeSubset || c == 0) LogImpulseLever(w, hitIdx, bone, imp, alongBone);   // ★ 烘焙模式的 cell0 也打（与冒烟同口径）
        w.ragdoll.Hit(bone, imp, alongBone);
        return imp;
    }

    /// <summary>
    /// ★ 诊断：按 <c>RagdollBlend.MarkActive</c> 的规则算出"这一记**本该**解开几根骨"：
    /// 参与集合 = 受击骨子树 ∪ 受击骨→Hips 的祖先链（含 Hips），其中**锚点保持 kinematic**
    /// ⇒ 预期动态骨数 = 参与数 − 1（有 Hips 时）。
    /// <para>用来核对实测的动态骨数：两者相等才说明"只有参与链被放开、其余骨保持不动"这条语义成立。</para>
    /// </summary>
    int ExpectedDynCount(Worker w, int hitIdx)
    {
        if (w.targets == null || hitIdx < 0 || hitIdx >= w.targets.Length) return -1;
        var hitT = w.targets[hitIdx];
        if (!hitT) return -1;
        var hips = w.animator ? w.animator.GetBoneTransform(HumanBodyBones.Hips) : null;

        int act = 0;
        for (int k = 0; k < w.targets.Length; k++)
        {
            var t = w.targets[k];
            if (!t) continue;

            bool inSub = false;
            for (var p = t; p; p = p.parent) if (p == hitT) { inSub = true; break; }

            bool inChain = false;
            if (!inSub)
                for (var p = hitT.parent; p; p = p.parent)
                {
                    if (p == t) { inChain = true; break; }
                    if (p == hips) break;
                }

            if (inSub || inChain) act++;
        }
        return Mathf.Max(0, act - (hips ? 1 : 0));
    }

    /// <summary>★ 诊断：把一条 τ 序列（各点相对 τ=0 的偏角）打成一行紧凑文本。</summary>
    string SeriesLine(Quaternion[] series, int rows, int bone)
    {
        if (series == null || rigidCount <= 0) return "(无)";
        var sb = new System.Text.StringBuilder();
        int maxRows = Mathf.Min(rows, series.Length / Mathf.Max(1, rigidCount));
        for (int k = 0; k < maxRows; k++)
        {
            sb.Append(Quaternion.Angle(series[bone], series[k * rigidCount + bone]).ToString("F1")).Append(' ');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// ★ 诊断：把 <b>T（Transform 姿态，表现在存的那个）</b> 与 <b>R（Rigidbody 姿态，物理真值）</b>
    /// 的逐 τ 序列并排打出来（挑参与链上的 Spine / Chest / Head）。
    ///
    /// <para><b>它判什么</b>：如果 <c>R</c> 是"快瞬态"而 <c>T</c> 是"平滑缓升/更小"，那就是
    /// <b>记录口径</b>（`Rigidbody.interpolation = Interpolate` 写回的插值姿态 + 采样相位）导致的，
    /// 不是物理；如果 <c>R</c> 本身也长这样，那就是物理本身。</para>
    /// </summary>
    string SeriesBlock(Worker w, Quaternion[] tSeries, Quaternion[] rSeries, int rows)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("  ── ★ 逐 τ 序列（各点相对 τ=0 的偏角，度；T=Transform＝表现在存的 / R=Rigidbody＝物理真值）──");
        for (int i = 0; i < 3; i++)
        {
            string nm = i == 0 ? "Spine" : (i == 1 ? "Chest" : "Head");
            int b = -1;
            for (int k = 0; k < rigidCount; k++)
            {
                var tr = (w.muscles != null && k < w.muscles.Length) ? w.muscles[k] : null;
                if (tr && tr.name == nm) { b = k; break; }
            }
            if (b < 0) continue;
            sb.Append($"\n    {nm,-6} T: ").Append(SeriesLine(tSeries, rows, b));
            if (rSeries != null) sb.Append($"\n    {nm,-6} R: ").Append(SeriesLine(rSeries, rows, b));
            if (rSeries != null) sb.Append($"\n    {nm,-6} |T−R|: ").Append(GapLine(tSeries, rSeries, rows, b));
        }
        return sb.Append('\n').ToString();
    }

    /// <summary>
    /// ★ 诊断：逐点 <c>|T − R|</c>（同一物理步上 Transform 姿态与 Rigidbody 姿态的夹角，度）。
    /// <para>用来判"记录下来的姿态到底是不是那一步的物理姿态"：`Interpolate` 开着时 T 是渲染时刻的插值姿态，
    /// 与物理步姿态的差就是插值滞后（量级 ≈ ω·dt）。</para>
    /// </summary>
    string GapLine(Quaternion[] t, Quaternion[] r, int rows, int bone)
    {
        if (t == null || r == null || rigidCount <= 0) return "(无)";
        var sb = new System.Text.StringBuilder();
        int maxRows = Mathf.Min(rows, Mathf.Min(t.Length, r.Length) / Mathf.Max(1, rigidCount));
        for (int k = 0; k < maxRows; k++)
            sb.Append(Quaternion.Angle(t[k * rigidCount + bone], r[k * rigidCount + bone]).ToString("F1")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    #endregion

    #region 冒烟诊断（全部只读，不写任何姿态 / 速度；不影响全量烘焙路径）


    /// <summary>
    /// ★ 诊断①：把"这一记到底有多少力矩"在**施力那一瞬间的几何**上算出来（纯只读）。
    ///
    /// <para>三个量里任意一个 ≈ 0，都会让"打上去只平移、不转"：
    /// <c>|tip−muscle|</c>（骨段长度）、<c>|施力点−质心|</c>、以及**垂直于施力方向**的那个分量
    /// <c>|dir̂ × (施力点−质心)|</c>（真正产生力矩的有效力臂）。</para>
    ///
    /// <para><b>为什么此刻能算准</b>：这一刻渲染骨刚被摆到目标姿态，而
    /// <c>BeginWindow()</c> 紧接着会把物理骨复位到同一姿态 ⇒ 物理骨的位置/朝向就等于渲染骨；
    /// 质心偏移 <c>body.centerOfMass</c> 是本地量、不随复位改变，所以世界质心可精确推出。</para>
    /// </summary>
    void LogImpulseLever(Worker w, int hitIdx, HumanBodyBones bone, Vector3 imp, float along)
    {
        // 每种侧只记第一记（冒烟期间其它 worker 也在吃格）。
        // ⚠ 预期动态骨数也必须在这里赋值 —— 放到 ArmCell 里会被后续格子（换个受击骨就是另一个预期值）覆盖，
        //   报告里就会出现"预期 7 而实测 3"这种自相矛盾的读数（踩过）。
        if (w == smokeRef) { if (smokeLeverGotRef) return; smokeLeverGotRef = true; }
        else { if (smokeLeverGotBake) return; smokeLeverGotBake = true; smokeExpectedDyn = ExpectedDynCount(w, hitIdx); }

        var t = (w.targets != null && hitIdx < w.targets.Length) ? w.targets[hitIdx] : null;
        var rb = (w.bodies != null && hitIdx < w.bodies.Length) ? w.bodies[hitIdx] : null;
        if (!t) return;

        Vector3 tipPos = t.childCount > 0 ? t.GetChild(0).position : t.position;
        bool hasTip = t.childCount > 0;
        Vector3 seg = tipPos - t.position;                       // = ApplyImpulse 里的 b.tip.position − b.muscle.position
        Vector3 hitPos = t.position + seg * Mathf.Clamp01(along);
        Vector3 com = rb ? t.position + t.rotation * rb.centerOfMass : t.position;
        Vector3 d = hitPos - com;
        Vector3 dn = imp.sqrMagnitude > 0f ? imp.normalized : Vector3.up;
        float eff = Vector3.Cross(dn, d).magnitude;              // 有效力臂（垂直分量）

        string tag = (w == smokeRef) ? "对照" : "管线";
        smokeLeverLog += $"\n    [{tag}] 骨={bone} tip={(hasTip ? t.GetChild(0).name : "<无子骨 ⇒ hitPos 退化成关节锚点>")}" +
                         $"  力臂|tip−muscle|={seg.magnitude * 1000f:F1}mm" +
                         $"  施力点−质心={d.magnitude * 1000f:F1}mm" +
                         $"  有效力臂⊥施力={eff * 1000f:F1}mm" +
                         $"  角冲量≈{eff * imp.magnitude:F5}kg·m²/s" +
                         $"  along={along:F2}  |J|={imp.magnitude:F4}N·s" +
                         $"  com本地={(rb ? rb.centerOfMass.ToString("F4") : "<该骨上没有 Rigidbody ⇒ 冲量会被静默忽略>")}";
    }

    /// <summary>
    /// ★ 诊断②③：同一物理步上，把 <b>Rigidbody 姿态</b>（物理引擎真实结果）、
    /// <b>Transform 姿态</b>（烘焙现在读的那个）、两者夹角、角速度大小、以及该步的**动态骨数**一起记下来。
    ///
    /// <para><b>它分辨什么</b>：</para>
    /// <list type="bullet">
    /// <item><c>|Transform − Rigidbody|</c> 很大 ⇒ **读到的不是物理姿态**（<c>Rigidbody.interpolation</c> /
    /// 写回时机）—— 那么"表里的幅度偏低"就是读数问题，不是物理问题；</item>
    /// <item>两侧 <c>Rigidbody</c> 幅度都对、只有 <c>Transform</c> 偏低 ⇒ 同上；</item>
    /// <item>两侧 <c>Rigidbody</c> 幅度都低、角速度也低 ⇒ 物理本身没被打动（去查力臂 / release）；</item>
    /// <item>动态骨数与<b>预期值</b>（= 参与集合 − 锚点，见 <see cref="ExpectedDynCount"/>）不等
    /// ⇒ 参与集合判定有问题：<b>多于</b>预期说明有骨没被收回，<b>少/为 0</b> 说明有骨没 release（冲量会被静默忽略）。</item>
    /// </list>
    /// </summary>
    void CapturePhysReadout(Worker w, int row, int off)
    {
        if (w.bufBody == null || row >= w.bufDyn.Length) return;

        int dyn = 0, bits = 0;
        for (int k = 0; k < rigidCount; k++)
        {
            var t = k < w.muscles.Length ? w.muscles[k] : null;
            var b = (w.bodies != null && k < w.bodies.Length) ? w.bodies[k] : null;
            if (b == null)
            {
                w.bufBody[off + k] = Quaternion.identity;
                w.bufGap[off + k] = 0f;
                w.bufOmega[off + k] = 0f;
                continue;
            }
            Quaternion qb = b.rotation;
            w.bufBody[off + k] = Quaternion.Inverse(w.animator.transform.rotation) * qb;
            w.bufGap[off + k] = t ? Quaternion.Angle(t.rotation, qb) : 0f;
            // ★ 物理骨（muscle）vs 同槽位动画骨（render）—— 用来判"kinematic 的骨是不是真的还贴在动画上"
            var anim = (w.targets != null && k < w.targets.Length) ? w.targets[k] : null;
            if (w.bufGapA != null) w.bufGapA[off + k] = (t && anim) ? Quaternion.Angle(t.rotation, anim.rotation) : 0f;
            // ★ 同一步的「动画骨」姿态（根相对）——与 buf（物理骨）同口径，用来算偏移与它的轴
            if (w.bufAnim != null && off + k < w.bufAnim.Length)
                w.bufAnim[off + k] = anim ? (Quaternion.Inverse(w.animator.transform.rotation) * anim.rotation)
                                          : Quaternion.identity;
            w.bufOmega[off + k] = b.angularVelocity.magnitude * Mathf.Rad2Deg;
            if (!b.isKinematic) { dyn++; if (k < 31) bits |= 1 << k; }
        }
        w.bufDyn[row] = dyn;
        if (w.bufKin != null && row < w.bufKin.Length) w.bufKin[row] = bits;   // ★ 哪几根骨被放开（按位）
    }

    void FinishCell(Worker w)
    {
        w.recording = false;
        w.idleFrames = 0;

        if (w.recorded == 0)
        {
            if (enableLogs) Debug.LogError($"[HitBake] 格{w.cell}：窗口开着但一个采样点都没记到 —— 中止", this);
            Abort(); return;
        }
        doneCells++;

        if (smokeSubset) return;
        cellRecorded[w.cell] = w.recorded;

        // ★ 首格自检：写表之前把 cell0 的逐骨峰值当场打出来 —— 让"这一轮全量到底录到了什么"当场可见
        if (w.cell == 0)
        {
            string chk = "";
            for (int i = 0; i < rigidCount; i++)
            {
                float pk = 0f;
                for (int k = 1; k < w.recorded; k++)
                    pk = Mathf.Max(pk, Quaternion.Angle(w.buf[i], w.buf[k * rigidCount + i]));
                string nm = i < w.muscles.Length && w.muscles[i] ? w.muscles[i].name : i.ToString();
                chk += $" {nm}={pk:F1}°";
            }
            if (enableLogs) Debug.Log($"[HitBake] 首格自检（cell0 逐骨相对首帧峰值，{w.recorded} 点）：{chk}", this);

            // ★ 诊断：烘焙模式下也把 cell0 的关键读数打出来（与冒烟同一套口径）
            //   用途：把"烘焙模式"与"冒烟模式"逐项对齐，定位"同一格为什么响应差几倍"
            int dynMax = 0;
            if (w.bufDyn != null)
                for (int k = 0; k < Mathf.Min(w.recorded, w.bufDyn.Length); k++)
                    dynMax = Mathf.Max(dynMax, w.bufDyn[k]);
            if (enableLogs) Debug.Log($"[HitBake] cell0 诊断（★ 与冒烟同一套口径；只读，不写资产）\n" +
                      $"  窗口内帧/步分布：0 步×{smokeFrames0}  1 步×{smokeFrames1}  ≥2 步×{smokeFrames2p}（多步共丢样 {smokeStepsExtra}）\n" +
                      $"  动态骨数（本窗最大）：{dynMax}/12（预期 {smokeExpectedDyn}）\n" +
                      SeriesBlock(w, w.buf, w.bufBody, w.recorded) +
                      $"  ── 施力几何（施力那一刻）──{smokeLeverLog}", this);

        }

        // 规整到固定长度（不多不少）：多则截，少则用最后一个真实点延展（仅边界）
        int last = Mathf.Max(0, w.recorded - 1);
        int d = cellDir[w.cell], b = cellBone[w.cell], t = cellTrack[w.cell], p = cellPhase[w.cell];
        int hc = Mathf.Max(1, hitBones.Length);
        int tracks = Mathf.Max(1, velocitySteps);
        int phases = Mathf.Max(1, phaseSteps);
        for (int k = 0; k < stepsExpected; k++)
        {
            int src = Mathf.Min(k, last) * rigidCount;
            long dst = ((((long)d * hc + b) * tracks + t) * phases + p) * stepsExpected + k;
            dst *= rigidCount;
            for (int i = 0; i < rigidCount; i++)
                data[dst + i] = w.buf[src + i];
        }
    }

    #endregion

    #region 冒烟：真实 vs 烘焙（同帧双打 + 同套只读记录 + 逐点对比）


    /// <summary>单根骨的“物理骨相对模型根”的旋转 —— 物理侧的结果本身（供回放侧在物理姿态空间混合）。</summary>
    Quaternion RawAt(Worker w, int k)
    {
        if (k >= w.muscles.Length || !w.muscles[k]) return Quaternion.identity;
        // ★ 记录口径 = 物理骨（实例）的 Transform —— 和运行端 RagdollBlend（档 A）/ GPU 消费端（档 B）读的
        //   是同一份，两端各只插值一次。
        //   曾经试过记 Rigidbody：两者的差只是插值滞后（|T−R| ≈ ω·dt，实测 R 峰值 ≤ T 峰值），
        //   幅度不会更强，所以不留这个开关（见《物理侧烘焙-设计文档》§6.2）。
        return Quaternion.Inverse(w.animator.transform.rotation) * w.muscles[k].rotation;
    }

    /// <summary>某个记录点处“12 根骨里最大的偏移角”——用于确认记录到的是非平凡物理。</summary>
    float MagAt(Quaternion[] track, int k)
    {
        float m = 0f;
        for (int b = 0; b < rigidCount; b++)
        {
            float a = Quaternion.Angle(Quaternion.identity, track[k * rigidCount + b]);
            if (a > m) m = a;
        }
        return m;
    }

    /// <summary>烘焙侧（管线）拿到第 0 格的同一帧，对参考实例打同一记（cell = 与管线侧一致的格）。</summary>
    void SmokeArmReference(int cell)
    {
        smokeRefCap = stepsExpected + 4;
        smokeRefTrack = new Quaternion[smokeRefCap * rigidCount];
        smokeRefCount = 0;
        smokeRefOpened = false; smokeRefClosed = false; smokeCompared = false;
        smokeRefWait = 0;

        // 对照实例的姿态已经在上一段的 PoseCell(smokeRef, …) 里摆好了 ⇒ 这里只抄快照 + 施力
        var impRef = HitCell(smokeRef, cell);
        if (aborted) return;
    }

    /// <summary>每帧只读跟踪对照实例；两侧都关窗后出对比报告。</summary>
    void SmokeTrackRef(bool stepped)
    {
        if (smokeRef == null || smokeCompared || smokeBakeWorker == null) return;

        var w = smokeRef;

        if (!smokeRefClosed && !smokeRefOpened)
        {
            if (w.ragdoll.IsActive) smokeRefOpened = true;
            else if (++smokeRefWait > OpenTimeoutFrames)
            {
                if (enableLogs) Debug.LogError("[HitSmoke] 对照实例：Hit 后窗口未打开 —— 中止", this);
                Abort(); return;
            }
            else return;
        }

        if (!smokeRefClosed)
        {
            if (!w.ragdoll.IsActive) smokeRefClosed = true;
            else if (stepped && smokeRefCount < smokeRefCap)
            {
                int off = smokeRefCount * rigidCount;
                for (int k = 0; k < rigidCount; k++) smokeRefTrack[off + k] = RawAt(w, k);
                CapturePhysReadout(w, smokeRefCount, off);
                smokeRefCount++;
            }
        }

        TrySmokeCompare();
    }

    void TrySmokeCompare()
    {
        if (smokeCompared || smokeRef == null || smokeBakeWorker == null) return;
        if (smokeRefClosed && !smokeBakeWorker.recording)
        {
            smokeCompared = true;
            SmokeCompare();
        }
    }

    void SmokeCompare()
    {
        var bake = smokeBakeWorker;
        int nb = bake.recorded;
        int nr = smokeRefCount;
        int n = Mathf.Min(nb, nr);
        if (n <= 0)
        {
            if (enableLogs) Debug.LogError("[HitSmoke] 对比失败：没有采样点", this);
            Abort(); return;
        }

        float gmax = 0f; int gk = -1, gb = -1;
        var perBone = new float[rigidCount];
        for (int k = 0; k < n; k++)
            for (int b = 0; b < rigidCount; b++)
            {
                float dev = Quaternion.Angle(bake.buf[k * rigidCount + b], smokeRefTrack[k * rigidCount + b]);
                if (dev > perBone[b]) perBone[b] = dev;
                if (dev > gmax) { gmax = dev; gk = k; gb = b; }
            }

        string names = "";
        for (int b = 0; b < rigidCount; b++)
        {
            string nm = b < bake.muscles.Length && bake.muscles[b] ? bake.muscles[b].name : b.ToString();
            names += $" {nm}={perBone[b]:F3}°";
        }
        string gnm = gb >= 0 && gb < bake.muscles.Length && bake.muscles[gb] ? bake.muscles[gb].name : "?";
        string verdict = gmax <= 0.5f
            ? $"✓ 一致（最大 {gmax:F3}° ≤ 0.5°）"
            : $"✗ 不一致（最大 {gmax:F3}° > 0.5°）";

        string gline = gmax > 0f
            ? $"  全局最大 {gmax:F3}° @ 点#{gk + 1} · 骨[{gnm}]\n"
            : "  全局最大 0.000°（无偏差）\n";
        int k0 = 0, km = n / 2, ke = n - 1;
        string sample =
            $"  量级抽样（各骨最大角 A/B）：点#1 {MagAt(smokeRefTrack, k0):F1}°/{MagAt(bake.buf, k0):F1}°  " +
            $"点#{km + 1} {MagAt(smokeRefTrack, km):F1}°/{MagAt(bake.buf, km):F1}°  " +
            $"点#{ke + 1} {MagAt(smokeRefTrack, ke):F1}°/{MagAt(bake.buf, ke):F1}°\n";
        float sPeakRef = 0f, sPeakBake = 0f;
        for (int k = 1; k < n; k++)
            for (int b = 0; b < rigidCount; b++)
            {
                sPeakRef = Mathf.Max(sPeakRef, Quaternion.Angle(smokeRefTrack[b], smokeRefTrack[k * rigidCount + b]));
                sPeakBake = Mathf.Max(sPeakBake, Quaternion.Angle(bake.buf[b], bake.buf[k * rigidCount + b]));
            }
        string peakLine =
            $"  物理骨相对首帧峰值：管线={sPeakBake:F1}°  对照={sPeakRef:F1}°\n";

        // ── ★ 诊断：Transform（烘焙现在读的） vs Rigidbody（物理引擎真值） ──
        string physBlock;
        bool hasPhys = bake.bufBody != null && bake.bufGap != null && bake.bufOmega != null && bake.bufDyn != null &&
                       smokeRef.bufBody != null && smokeRef.bufGap != null && smokeRef.bufOmega != null && smokeRef.bufDyn != null;
        if (!hasPhys)
        {
            physBlock = "  ★ 物理读数诊断缓冲缺失（旧逻辑）——没有这一组读数。\n";
        }
        else
        {
            float tB = 0f, rB = 0f, gapB = 0f, omB = 0f;
            float tR = 0f, rR = 0f, gapR = 0f, omR = 0f;
            int dynB = 0, dynR = 0;
            string boneLines = "";
            for (int b = 0; b < rigidCount; b++)
            {
                float pb = 0f, pr = 0f, pg = 0f, po = 0f;      // 管线：Transform 峰值 / Rigidbody 峰值 / 最大夹角 / ω 峰值
                float qb = 0f, qr = 0f, qg = 0f, qo = 0f;      // 对照：同上
                // ★ 管线：物理骨 vs 同槽位动画骨（τ=0 时应当 ≈ 0，因为开窗那一刻刚被复位到动画姿态；
                //   之后只差"窗口内动画自己走掉的那点量"）
                float pa = 0f, pa0 = 0f;
                if (bake.bufGapA != null) pa0 = pa = bake.bufGapA[b];
                for (int k = 1; k < n; k++)
                {
                    pb = Mathf.Max(pb, Quaternion.Angle(bake.buf[b], bake.buf[k * rigidCount + b]));
                    pr = Mathf.Max(pr, Quaternion.Angle(bake.bufBody[b], bake.bufBody[k * rigidCount + b]));
                    pg = Mathf.Max(pg, bake.bufGap[k * rigidCount + b]);
                    po = Mathf.Max(po, bake.bufOmega[k * rigidCount + b]);
                    qb = Mathf.Max(qb, Quaternion.Angle(smokeRefTrack[b], smokeRefTrack[k * rigidCount + b]));
                    qr = Mathf.Max(qr, Quaternion.Angle(smokeRef.bufBody[b], smokeRef.bufBody[k * rigidCount + b]));
                    qg = Mathf.Max(qg, smokeRef.bufGap[k * rigidCount + b]);
                    qo = Mathf.Max(qo, smokeRef.bufOmega[k * rigidCount + b]);
                    if (bake.bufGapA != null) pa = Mathf.Max(pa, bake.bufGapA[k * rigidCount + b]);
                }
                tB = Mathf.Max(tB, pb); rB = Mathf.Max(rB, pr); gapB = Mathf.Max(gapB, pg); omB = Mathf.Max(omB, po);
                tR = Mathf.Max(tR, qb); rR = Mathf.Max(rR, qr); gapR = Mathf.Max(gapR, qg); omR = Mathf.Max(omR, qo);

                string bn = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
                boneLines += $"\n    {bn,-14} 管线 T={pb,5:F1}° R={pr,5:F1}° |T−R|={pg,5:F2}° ω={po,7:F1}°/s   " +
                             $"|物理−动画| τ0={pa0,5:F2}° max={pa,5:F2}°   " +
                             $"对照 T={qb,5:F1}° R={qr,5:F1}° |T−R|={qg,5:F2}° ω={qo,7:F1}°/s";
            }
            for (int k = 0; k < n; k++)
            {
                if (k < bake.bufDyn.Length) dynB = Mathf.Max(dynB, bake.bufDyn[k]);
                if (k < smokeRef.bufDyn.Length) dynR = Mathf.Max(dynR, smokeRef.bufDyn[k]);
            }

            // ★ 硬证据（只读）：组件锚点 + 每个物理步"**哪几根**骨是动态"的按位记录 ——
            //   直接回答「命中到底放开了哪几根 / 锚点是不是 Hips / 腿有没有被放开」，不用靠推断。
            string anchorLine;
            int pickBits = 0;                       // ★ 第一个"有动态骨"的步上，哪些骨被放开（按位）
            {
                int pick = -1;
                for (int k = 0; k < n && k < bake.bufDyn.Length; k++)
                    if (bake.bufDyn[k] > 0) { pick = k; break; }
                string pinned = (bake.ragdoll != null) ? bake.ragdoll.pinnedBone.ToString() : "?";
                pickBits = (pick >= 0 && bake.bufKin != null && pick < bake.bufKin.Length) ? bake.bufKin[pick] : 0;

                System.Func<int, string> maskAt = (row) =>
                {
                    if (bake.bufKin == null || row < 0 || row >= bake.bufKin.Length) return "(无)";
                    int bits = bake.bufKin[row];
                    string st = "";
                    for (int b = 0; b < rigidCount; b++)
                    {
                        string nm = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
                        st += $" {nm}={((bits & (1 << b)) != 0 ? "动态" : "kin")}";
                    }
                    return st;
                };

                anchorLine = $"  锚点 = 组件 pinnedBone「{pinned}」（1 = 动态骨步）\n" +
                             $"    第 #{pick + 1} 步：{maskAt(pick)}\n" +
                             $"    第 #{n} 步（末）：{maskAt(n - 1)}\n";
            }

            // ★ 姿态 vs 骨骼：物理骨 与 **同槽位动画骨** 的差（逐骨的 τ0/max 在下面逐骨行里）。
            //   这里给一个"参与链 / 非参与骨"的汇总 —— 非参与骨（腿、另一侧手臂）**应当只等于
            //   「窗口内动画自己走掉的那点量」**；如果它也涨到几十度，那就说明"冒烟本身就错了"。
            string chainLine;
            {
                float chainMax = 0f, restMax = 0f;
                string chainBone = "-", restBone = "-";
                string pinnedName = (bake.ragdoll != null) ? bake.ragdoll.pinnedBone.ToString() : "Hips";
                if (bake.bufGapA != null)
                {
                    for (int b = 0; b < rigidCount; b++)
                    {
                        float mx = 0f;
                        for (int k = 0; k < n; k++) mx = Mathf.Max(mx, bake.bufGapA[k * rigidCount + b]);
                        string nm = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
                        bool isChain = (pickBits & (1 << b)) != 0 || nm == pinnedName;
                        if (isChain) { if (mx > chainMax) { chainMax = mx; chainBone = nm; } }
                        else { if (mx > restMax) { restMax = mx; restBone = nm; } }
                    }
                }
                chainLine = $"  ★ |物理骨 − 同槽位动画骨| 峰值：参与链 {chainMax:F2}°（{chainBone}）   " +
                            $"非参与骨 {restMax:F2}°（{restBone}）   ← 非参与骨应当只等于「动画自己走的量」\n";
            }

            physBlock =
                "\n  ── ★ 物理读数对照（T=Transform 姿态＝烘焙现在读的那个；R=Rigidbody 姿态＝物理引擎真值）──\n" +
                $"  窗口内帧/步分布：0 步×{smokeFrames0}  1 步×{smokeFrames1}  ≥2 步×{smokeFrames2p}（多步共丢样 {smokeStepsExtra}）" +
                (smokeFrames2p > 0
                    ? "  ⚠ **一帧多步 ⇒ 采样跟不上物理：只活 ~20–40 ms 的冲量瞬态会被漏掉/削平（表会明显偏弱）**\n"
                    : "  ✓ 一帧一步，采样跟得上物理\n") +
                $"  动态骨数（本窗最大）：管线={dynB}/12  对照={dynR}/12   " +
                (smokeExpectedDyn >= 0
                    ? $"（预期 {smokeExpectedDyn} = 参与链 − 锚点；**相等才对**：多 ⇒ 有骨没被收回，少/为 0 ⇒ 有骨没 release，冲量会被静默忽略）\n"
                    : "（预期值算不出来，看参与链语义）\n") +
                anchorLine +
                $"  窗口内幅度峰值：管线 T={tB:F1}° R={rB:F1}°    对照 T={tR:F1}° R={rR:F1}°\n" +
                $"  ⇒ 判读：R 大而 T 小 ⇒ **读数问题**（不是物理弱）；两侧 R 都小 ⇒ 物理本身没被打动（看下面的施力几何）\n" +
                $"  |T − R| 峰值：管线 {gapB:F2}°   对照 {gapR:F2}°   ω 峰值：管线 {omB:F1}°/s   对照 {omR:F1}°/s\n" +
                $"  Physics.autoSyncTransforms = {Physics.autoSyncTransforms}\n" +
                chainLine +
                $"  逐骨（管线 / 对照）：{boneLines}\n" +
                SeriesBlock(bake, bake.buf, bake.bufBody, n) +
                $"  ── 施力几何（施力那一刻，两侧各一行）──{smokeLeverLog}";
        }

        // ── ★ 已烘资产 vs 本次实测：把资产里"同一格"的 12 根骨 TRS 直接读回来对照 ──
        //    覆盖冒烟原先没覆盖的一环：落格（FinishCell 的重排）与写盘/读回。
        //    判读：参数一致且逐点差 ≈ 0 ⇒ 表里的 body TRS 就是实机物理（问题在回放/绘制）；
        //          参数一致但差很大 ⇒ 烘焙（落格 / 写盘）有问题。
        string assetBlock;
        if (!smokeAsset)
        {
            assetBlock = "\n  ── ★ 已烘资产对照：未指定 smokeAsset（把 Baked/Hit_*.asset 拖上可做资产 ↔ 实测三方对照）──\n";
        }
        else
        {
            try
            {
                smokeAsset.EnsureLoaded();
                bool sameParams =
                    Mathf.Abs(smokeAsset.alongBone - alongBone) < 1e-4f &&
                    Mathf.Abs(smokeAsset.impulseSpeed - impulseSpeed) < 1e-4f &&
                    Mathf.Abs(smokeAsset.impulseMass - impulseMass) < 1e-4f &&
                    Mathf.Abs(smokeAsset.dirElevationDeg - dirElevationDeg) < 1e-4f &&
                    smokeAsset.controlFps == captureFramerate;      // ★ 帧率口径也必须一致（(8j)-3）

                string assetPin = smokeAsset.controlFps > 0
                    ? $"{smokeAsset.controlFps}（帧/步 {smokeAsset.FramesPerStep:F2}）"
                    : "0 = 未钉（帧/步比未知）";
                string smokePin = captureFramerate > 0
                    ? $"{captureFramerate}（帧/步 {captureFramerate * dt:F2}）"
                    : "0 = 未钉（帧/步比未知）";
                string meta =
                    $"  资产参数：along={smokeAsset.alongBone:F2}  J={smokeAsset.Impulse:F4}N·s  elev={smokeAsset.dirElevationDeg:F1}°  " +
                    $"fps={smokeAsset.fps:F0}  win={smokeAsset.windowSeconds:F2}  rise={smokeAsset.riseFraction:F3}  " +
                    $"控制帧率={assetPin}  " +
                    $"口径={((string.IsNullOrEmpty(smokeAsset.recordedPose)) ? "Transform(旧资产未标注)" : smokeAsset.recordedPose)}  " +
                    $"[{smokeAsset.dirCount}向×{smokeAsset.hitBoneCount}骨×{smokeAsset.trackCount}档×{smokeAsset.phaseCount}相位×{smokeAsset.tauCount}τ×{smokeAsset.rigidBoneCount}骨]\n" +
                    $"  本次冒烟：along={alongBone:F2}  J={impulseSpeed * impulseMass:F4}N·s  elev={dirElevationDeg:F1}°  " +
                    $"fps={1f / dt:F0}  win={windowSeconds:F2}  rise={riseFraction:F3}  " +
                    $"控制帧率={smokePin}\n" +
                    (sameParams
                        ? "  ⇒ 参数一致：可直接逐点比对\n"
                        : "  ⇒ ⚠ 参数不一致：**资产不是这一套参数烘的，逐点比对没有意义** —— 要判定“烘焙是否忠实”，\n" +
                          "     必须把本次冒烟的 alongBone 等参数调成与资产一致（或先按新参数重烘）再跑。\n");

                int hIdx = -1;
                if (smokeAsset.hitBoneSlots != null)
                    for (int i = 0; i < smokeAsset.hitBoneSlots.Length; i++)
                        if (smokeAsset.hitBoneSlots[i] == (int)smokeHitBone) { hIdx = i; break; }

                if (hIdx < 0)
                {
                    assetBlock = "\n  ── ★ 已烘资产 vs 本次实测 ──\n" + meta +
                                 $"  资产里找不到受击骨 {smokeHitBone}（hitBoneSlots 里没有这个槽位）⇒ 无法比对\n";
                }
                else
                {
                    int dIdx = Mathf.Clamp(smokeDirIndex, 0, Mathf.Max(1, smokeAsset.dirCount) - 1);
                    var assetSeries = new Quaternion[n * rigidCount];
                    for (int k = 0; k < n; k++)
                        for (int b = 0; b < rigidCount; b++)
                            assetSeries[k * rigidCount + b] = smokeAsset.Raw(dIdx, hIdx, 0, 0, k, b);

                    float gMax = 0f;
                    string assetPerBoneLines = "";      // ⚠ 不能叫 perBone：本方法外层已有一个 float[] perBone
                    for (int b = 0; b < rigidCount; b++)
                    {
                        float dev = 0f, pkAsset = 0f, pkRef = 0f, pkBake = 0f;
                        for (int k = 1; k < n; k++)
                        {
                            dev = Mathf.Max(dev, Quaternion.Angle(assetSeries[k * rigidCount + b],
                                                                 smokeRefTrack[k * rigidCount + b]));
                            pkAsset = Mathf.Max(pkAsset, Quaternion.Angle(assetSeries[b], assetSeries[k * rigidCount + b]));
                            pkRef = Mathf.Max(pkRef, Quaternion.Angle(smokeRefTrack[b], smokeRefTrack[k * rigidCount + b]));
                            pkBake = Mathf.Max(pkBake, Quaternion.Angle(bake.buf[b], bake.buf[k * rigidCount + b]));
                        }
                        gMax = Mathf.Max(gMax, dev);
                        string nm = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
                        assetPerBoneLines += $"\n    {nm,-14} 资产峰值={pkAsset,5:F1}°  实测峰值(对照)={pkRef,5:F1}°  " +
                                             $"本次记录(管线)={pkBake,5:F1}°  逐点最大差={dev,5:F2}°";
                    }

                    assetBlock = "\n  ── ★ 已烘资产 vs 本次实测（同一格：方位#" + dIdx + " · " + smokeHitBone + " · 档0 · 相位0）──\n" +
                                 meta +
                                 $"  三方逐点（{n} 个 τ 点 × {rigidCount} 骨）资产 vs 实测 最大差 = **{gMax:F2}°**\n" +
                                 $"  逐骨：{assetPerBoneLines}\n" +
                                 $"  ── 资产存的 τ 序列（口径 = " +
                                 $"{(string.IsNullOrEmpty(smokeAsset.recordedPose) ? "Transform（旧资产未标注）" : smokeAsset.recordedPose)}" +
                                 "；对比时看上面的「实测 T」（口径=Transform）或「实测 R」（口径=Rigidbody））──\n" +
                                 SeriesBlock(bake, assetSeries, null, n) +
                                 (sameParams
                                     ? (gMax <= 2f
                                         ? "  ⇒ 判读：参数一致且逐点一致 ⇒ **表里的 body TRS 就是实机物理** ⇒ 剩下的是回放/绘制问题\n"
                                         : "  ⇒ 判读：参数一致但逐点差很大 ⇒ **烘焙（落格 / 写盘）有问题**，先查 FinishCell 的重排与资产元数据\n")
                                     : "  ⇒ 判读：参数不一致 ⇒ 先把 alongBone（及其它参数）对齐再跑，否则这一行没有结论\n");
                }
            }
            catch (System.Exception e)
            {
                assetBlock = "\n  ── ★ 已烘资产 vs 本次实测 ──\n  读取失败：" + e.Message + "\n";
            }
        }

        // ── 输出：**只有两块**（其余诊断一律不打）────────────────────────────
        float azDeg = dirOffsetDeg + 360f * Mathf.Clamp(smokeDirIndex, 0, Mathf.Max(1, dirCount) - 1) / Mathf.Max(1, dirCount);
        var sb = new System.Text.StringBuilder();
        sb.Append("[HitSmoke] 冒烟记录\n");
        sb.Append($"  格 {smokeHitBone} · 方位#{smokeDirIndex}({azDeg:F0}°) · 速度档#0({velocities[0]:F2}) · 相位#0 · " +
                  $"仰角 {dirElevationDeg:F0}° · J={impulseSpeed * impulseMass:F4}N·s · along {alongBone:F2} · " +
                  $"控制帧率 {captureFramerate} · 点数 {nb}\n");
        // ★ 施力核对：实际施加的世界冲量向量（它的 y 分量就是"有没有上抬"。冷角 30° 时应为 J·sin30°）
        sb.Append($"  实际施力（世界系）= {smokeBakeImpulse:F4}   |J|={smokeBakeImpulse.magnitude:F4}N·s   " +
                  $"竖直分量={smokeBakeImpulse.y:F4}（= J·sin(仰角) ⇒ {(Mathf.Abs(smokeBakeImpulse.y) > 1e-4f ? "有上抬/下压" : "⚠ 没有竖直分量")}）\n");

        sb.Append("\n  一、12 根物理刚体：**记录值**（Transform，落表用的那份）与**实际值**（Rigidbody）的逐点夹角（度）\n");
        for (int b = 0; b < rigidCount; b++)
        {
            string nm = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
            float mx = 0f;
            sb.Append($"    {nm,-14}");
            for (int k = 0; k < n; k++)
            {
                float d = Quaternion.Angle(bake.buf[k * rigidCount + b], bake.bufBody[k * rigidCount + b]);
                if (d > mx) mx = d;
                sb.Append(' ').Append(d.ToString("F1"));
            }
            sb.Append($"   | max {mx:F2}\n");
        }

        sb.Append("\n  二、12 根骨骼：相对「**施力那一刻我们刚摆好的 animator 姿态**」的偏角（度）\n");
        sb.Append("     基准 = 施力那一刻我们摆好的 animator 姿态（组件 BeginWindow 复位抄的就是它）\n");
        for (int b = 0; b < rigidCount; b++)
        {
            string nm = (b < bake.muscles.Length && bake.muscles[b]) ? bake.muscles[b].name : b.ToString();
            float mx = 0f;
            sb.Append($"    {nm,-14}");
            for (int k = 0; k < n; k++)
            {
                float d = Quaternion.Angle(bake.bufRef[b], bake.buf[k * rigidCount + b]);
                if (d > mx) mx = d;
                sb.Append(' ').Append(d.ToString("F1"));
            }
            sb.Append($"   | max {mx:F2}\n");
        }

        string msg = sb.ToString();
        if (enableLogs) Debug.Log(msg, this);
        FinishSmoke(msg);
    }

    void FinishSmoke(string msg)
    {
        RestoreEnv();
        // ★ 冒烟结果**先保留**（可视化之后再单独做）——见 SaveSmokeResult()
        SaveSmokeResult();
        if (smokeVisualize) StartSmokePreview();     // ★ 自己的显示实例；不碰 worker/对照
        else enabled = false;
#if UNITY_EDITOR
        if (showDialogOnFinish)
            UnityEditor.EditorApplication.delayCall += () =>
                UnityEditor.EditorUtility.DisplayDialog("冒烟对比完成", msg, "好");
#endif
    }

    /// <summary>
    /// ★ 把这次冒烟的结果**保留下来**（可视化之后再单独做）：
    /// <list type="number">
    /// <item><b>内存</b>：<see cref="LastSmoke"/> —— 注意<b>必须复制</b>那份 <c>buf</c>：
    ///   那台 worker 接着要去吃下一格，会直接覆盖同一个缓冲（这就是"结果会丢"的原因）。</item>
    /// <item><b>落盘</b>：<c>Baked/HitSmoke_{prefab}.asset / .bytes</c> —— 只含这一格的小表，
    ///   <b>绝不碰 <c>Hit_*.asset</c></b>（那是全量烘焙的产物）。</item>
    /// </list>
    /// </summary>
    void SaveSmokeResult()
    {
        var w = smokeBakeWorker;
        if (w == null || w.buf == null || w.recorded <= 0 || rigidCount <= 0)
        {
            if (enableLogs) Debug.LogWarning("[HitSmoke] 结果保留跳过：没有可用的记录缓冲", this);
            return;
        }

        int rows = w.recorded;
        int bones = rigidCount;
        var copy = new Quaternion[rows * bones];
        System.Array.Copy(w.buf, copy, copy.Length);          // ★ 复制，避免被下一格覆盖

        var names = new string[bones];
        for (int i = 0; i < bones && i < w.muscles.Length; i++)
            names[i] = w.muscles[i] ? w.muscles[i].name : i.ToString();

        LastSmoke = new SmokeResult
        {
            track = copy, rows = rows, bones = bones, boneNames = names,
            dt = dt, windowSeconds = windowSeconds, riseFraction = riseFraction,
            impulse = impulseSpeed * impulseMass, along = alongBone,
            hitBone = smokeHitBone, dirIndex = smokeDirIndex, captureFramerate = captureFramerate,
        };

        if (enableLogs) Debug.Log($"[HitSmoke] 冒烟结果已保留在内存：{rows} 点 × {bones} 骨（已复制，不会被后续烘焙覆盖）", this);
#if UNITY_EDITOR
        UnityEditor.EditorApplication.delayCall += () =>
        {
            string r = WriteSmokeAsset(w);
            if (!string.IsNullOrEmpty(r)) if (enableLogs) Debug.Log("[HitSmoke] " + r);
        };
#endif
    }

#if UNITY_EDITOR
    /// <summary>
    /// 把这次冒烟的那一格写成一份**独立的小表**（1 方位 / 1 受击骨 / 1 速度档 / 1 相位 / tauCount = 记录点数），
    /// 供之后单独做可视化读取（`HitBakeAsset` + 现有读取端都能吃）。
    /// <para>⚠ 文件名固定 <c>HitSmoke_*</c>，**绝不覆盖** <c>Hit_*</c>。</para>
    /// </summary>
    string WriteSmokeAsset(Worker w)
    {
        if (LastSmoke == null || LastSmoke.track == null || LastSmoke.rows <= 0) return null;

        int points = LastSmoke.rows;
        int bones = LastSmoke.bones;
        long total = (long)points * bones;

        float vel = (velocities != null && velocities.Length > 0) ? velocities[0] : 0f;
        float trackLen = (trackLength != null && trackLength.Length > 0) ? trackLength[0] : 0f;
        var vels = new float[1] { vel };
        var lens = new float[1] { trackLen };
        var dirsDeg = new float[1]
        {
            dirOffsetDeg + 360f * Mathf.Clamp(smokeDirIndex, 0, Mathf.Max(1, dirCount) - 1) / Mathf.Max(1, dirCount)
        };
        var hitSlots = new int[1] { (int)smokeHitBone };
        var hitNames = new string[1] { smokeHitBone.ToString() };
        var rNames = LastSmoke.boneNames;
        var rSlots = new int[bones];
        for (int i = 0; i < bones; i++)
        {
            System.Enum.TryParse(rNames[i], out HumanBodyBones slot);
            rSlots[i] = (int)slot;
        }

        string bytesPath = $"{outputFolder}/HitSmoke_{sourcePrefab.name}.bytes";
        string assetPath = $"{outputFolder}/HitSmoke_{sourcePrefab.name}.asset";
        if (!UnityEditor.AssetDatabase.IsValidFolder(outputFolder))
        {
            System.IO.Directory.CreateDirectory(outputFolder);
            UnityEditor.AssetDatabase.Refresh();
        }

        HitBakeAsset.WriteBinary(bytesPath,
            1f / dt, windowSeconds, riseFraction, 1f,
            impulseSpeed, impulseMass, alongBone, dirElevationDeg, (int)HumanBodyBones.Hips,
            1, 1, 1, 1, points, bones, total,
            vels, lens, dirsDeg, hitSlots, rSlots, hitNames, rNames, LastSmoke.track);

        UnityEditor.AssetDatabase.ImportAsset(bytesPath, UnityEditor.ImportAssetOptions.ForceUpdate);
        var ta = UnityEditor.AssetDatabase.LoadAssetAtPath<TextAsset>(bytesPath);
        if (!ta) return $"✗ 冒烟小表 .bytes 未导入：{bytesPath}";

        var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<HitBakeAsset>(assetPath);
        if (!asset)
        {
            asset = ScriptableObject.CreateInstance<HitBakeAsset>();
            UnityEditor.AssetDatabase.CreateAsset(asset, assetPath);
        }
        asset.sourcePrefab = sourcePrefab.name;
        asset.sourceController = controller ? controller.name : "";
        asset.stateName = StateName; asset.blendParameter = BlendParam;
        asset.recordedPose = "Transform";
        asset.controlFps = captureFramerate;
        asset.fps = 1f / dt; asset.windowSeconds = windowSeconds;
        asset.riseFraction = riseFraction; asset.peakW = 1f;
        asset.impulseSpeed = impulseSpeed; asset.impulseMass = impulseMass;
        asset.alongBone = alongBone; asset.dirElevationDeg = dirElevationDeg;
        asset.pinnedBoneSlot = (int)HumanBodyBones.Hips; asset.pinnedBoneName = "Hips";
        asset.dirCount = 1; asset.hitBoneCount = 1; asset.trackCount = 1;
        asset.phaseCount = 1; asset.tauCount = points; asset.rigidBoneCount = bones;
        asset.totalElements = total;
        asset.velocities = vels; asset.trackLength = lens; asset.directionsDeg = dirsDeg;
        asset.hitBoneNames = hitNames; asset.hitBoneSlots = hitSlots;
        asset.rigidBoneNames = rNames; asset.rigidBoneSlots = rSlots;
        asset.dataFile = ta;
        UnityEditor.EditorUtility.SetDirty(asset);
        UnityEditor.AssetDatabase.SaveAssets();

        return $"冒烟结果已保存：{assetPath}\n" +
               $"  {points} 点 × {bones} 骨 = {total:N0} 元素（{ta.bytes.Length / 1024.0:F1} KB）   " +
               $"方位 {dirsDeg[0]:F0}° · 受击骨 {smokeHitBone} · J={impulseSpeed * impulseMass:F2}N·s · 控制帧率 {captureFramerate}";
    }
#endif

    /// <summary>
    /// ★ 冒烟可视化：克隆**一台独立的显示实例**，把这次保留的冒烟结果播出来。
    ///
    /// <para><b>三条约束（与运行端逐条对齐）</b>：</para>
    /// <list type="number">
    /// <item><b>只在自己的克隆上做</b> —— 不碰 worker / 对照实例，不改它们的组件（不关 Animator、
    /// 不关 RagdollBlend、不 SetActive、不隐藏谁）。</item>
    /// <item>动画<b>照常播</b>，只把相位钉到「受击相位 + τ」（这就是运行端回放的语义）。</item>
    /// <item>写回规则 = 运行端同一套：<b>只写参与集合</b>（<c>MarkActive</c> 判定出来的那几根）、
    /// 根→叶、<b>只写旋转</b>、位置一概不碰（GPU 消费端 = <c>EnemyGpuAnim.compute</c> 趟②，同式）。</item>
    /// </list>
    /// </summary>
    void StartSmokePreview()
    {
        if (LastSmoke == null || LastSmoke.track == null || LastSmoke.rows <= 0 || rigidCount <= 0)
        {
            if (enableLogs) Debug.LogWarning("[HitSmoke] 可视化跳过：没有可用的保留结果", this);
            enabled = false;
            return;
        }

        visGo = Instantiate(sourcePrefab, transform);
        visGo.name = "HitSmokePreview(显示实例)";
        visGo.transform.localPosition = new Vector3(0f, 0f, -6f);     // 放到 worker 网格外面
        visGo.transform.localRotation = Quaternion.identity;

        visAnim = visGo.GetComponentInChildren<Animator>(true);
        if (!visAnim)
        {
            if (enableLogs) Debug.LogWarning("[HitSmoke] 可视化跳过：克隆上没有 Animator", this);
            enabled = false;
            return;
        }
        visAnim.runtimeAnimatorController = controller;
        visAnim.applyRootMotion = false;
        visAnim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        visAnim.enabled = true;                                        // ★ 动画照常播
        // ⚠ 克隆上的 RagdollBlend / 渲染器一律不动：它没有窗口，平时一根骨都不写

        visRoot = visAnim.transform;
        visBones = new Transform[rigidCount];
        for (int i = 0; i < rigidCount; i++)
        {
            string nm = (LastSmoke.boneNames != null && i < LastSmoke.boneNames.Length) ? LastSmoke.boneNames[i] : null;
            if (string.IsNullOrEmpty(nm)) continue;
            if (!System.Enum.TryParse(nm, out HumanBodyBones slot)) continue;
            visBones[i] = visAnim.GetBoneTransform(slot);
        }

        visActive = BuildSmokeActiveMask();
        visOrder = BuildBoneOrder(visBones);
        visAnimLocal = new Quaternion[rigidCount];
        visTau = 0f;
        phase = Phase.SmokePreview;

        int actN = 0;
        for (int i = 0; i < visActive.Length; i++) if (visActive[i]) actN++;
        if (enableLogs) Debug.Log($"[HitSmoke] 可视化：显示实例「{visGo.name}」世界位置 {visGo.transform.position}（worker 网格外侧）\n" +
                  $"  动画照常播 + **只写参与集合 {actN}/{rigidCount} 根**（MarkActive 判定）、根→叶、只写旋转\n" +
                  $"  播一遍窗口 {windowSeconds:F2}s；按 {previewKey} 重播", this);
    }

    /// <summary>复刻 <c>RagdollBlend.MarkActive</c>（GPU 侧同规则在 <c>MonsterGpuStatic</c> 启动期算）：
    /// 参与集合 = 受击骨子树 ∪ 受击骨 → Hips 的祖先链（含 Hips）。下标 = 记录缓冲的骨轴。</summary>
    bool[] BuildSmokeActiveMask()
    {
        var mask = new bool[rigidCount];
        if (visBones == null) return mask;

        var hipsT = visAnim ? visAnim.GetBoneTransform(HumanBodyBones.Hips) : null;
        Transform hitT = null;
        for (int i = 0; i < rigidCount; i++)
        {
            string nm = (LastSmoke.boneNames != null && i < LastSmoke.boneNames.Length) ? LastSmoke.boneNames[i] : null;
            if (nm == smokeHitBone.ToString()) { hitT = visBones[i]; break; }
        }
        if (!hitT || !hipsT) return mask;

        for (int i = 0; i < rigidCount; i++)
        {
            var bt = visBones[i];
            if (!bt) continue;
            bool act = false;
            for (var p = bt; p; p = p.parent) if (p == hitT) { act = true; break; }          // ① 子树（含自身）
            if (!act)
                for (var p = hitT.parent; p; p = p.parent)                                    // ② 受击骨 → Hips 链
                {
                    if (p == bt) { act = true; break; }
                    if (p == hipsT) break;
                }
            mask[i] = act;
        }
        return mask;
    }

    /// <summary>按层级深度排「根→叶」的写入顺序（写父级世界旋转会把子级一起带走，必须根先叶后）。</summary>
    static int[] BuildBoneOrder(Transform[] bones)
    {
        int n = bones.Length;
        var depth = new int[n];
        for (int i = 0; i < n; i++) depth[i] = bones[i] ? Depth(bones[i]) : int.MaxValue;

        var idx = new int[n];
        for (int i = 0; i < n; i++) idx[i] = i;
        for (int i = 1; i < n; i++)
        {
            int key = idx[i], kd = depth[key], j = i - 1;
            while (j >= 0 && depth[idx[j]] > kd) { idx[j + 1] = idx[j]; j--; }
            idx[j + 1] = key;
        }
        return idx;
    }

    /// <summary>取记录里 τ 处的姿态（相邻 τ 点 slerp；记录里没有 τ=0 行 ⇒ 第 k 行对应 τ=(k+1)/fps）。</summary>
    Quaternion SmokeTableAt(float t, int bone)
    {
        int rows = LastSmoke.rows;
        float kf = t / dt - 1f;
        int k0 = Mathf.Clamp(Mathf.FloorToInt(kf), 0, rows - 1);
        int k1 = Mathf.Min(k0 + 1, rows - 1);
        float kt = Mathf.Clamp01(kf - k0);
        var a = LastSmoke.track[k0 * rigidCount + bone];
        var c = LastSmoke.track[k1 * rigidCount + bone];
        return kt <= 0f ? a : Quaternion.Slerp(a, c, kt);
    }

    /// <summary>每帧：τ 前进 → 动画相位钉到「受击相位(0) + τ」→ **只给参与集合**按 w 混上记录姿态。</summary>
    void StepSmokePreview()
    {
        if (!visGo || !visAnim || visBones == null) { enabled = false; return; }

        if (Input.GetKeyDown(previewKey)) visTau = 0f;
        if (visTau < windowSeconds)
        {
            visTau += Time.deltaTime;
            if (visTau > windowSeconds) visTau = windowSeconds;
        }

        // ① 动画：相位钉到「受击相位(0) + τ」后立刻求值（动画本身照常由 Animator 驱动）
        float trackLen = (trackLength != null && trackLength.Length > 0) ? trackLength[0] : 0f;
        float phasev = trackLen > 0f ? Mathf.Repeat(visTau / trackLen, 1f) : 0f;
        visAnim.SetFloat(BlendParam, (velocities != null && velocities.Length > 0) ? velocities[0] : 0f);
        visAnim.Play(StateName, 0, phasev);
        visAnim.Update(0f);

        // ② 写之前先把「纯动画」的世界旋转读出来
        for (int i = 0; i < rigidCount; i++)
            visAnimLocal[i] = visBones[i] ? visBones[i].rotation : Quaternion.identity;

        // ③ 只写参与集合：final = Slerp(动画, 模型根 × 记录姿态, w)；根→叶；只写旋转、不碰位置
        float wv = HitBakeAsset.WindowShape(Mathf.Clamp01(visTau / windowSeconds), riseFraction);
        for (int n = 0; n < visOrder.Length; n++)
        {
            int b = visOrder[n];
            if (b < 0 || b >= rigidCount) continue;
            if (visBones[b] == null) continue;
            if (!visActive[b]) continue;                    // ★ 不参与 ⇒ 一根都不写（与组件/运行端同规则）
            Quaternion physWorld = visRoot.rotation * SmokeTableAt(visTau, b);
            visBones[b].rotation = Quaternion.Slerp(visAnimLocal[b], physWorld, wv);
        }
    }

    void Abort()
    {
        aborted = true;
        enabled = false;
        if (enableLogs) Debug.LogError("[HitBake] 已中止，未写资产。", this);
    }

    #endregion

    #region worker 创建 / 骨表解析


    /// <summary>造一台 worker 实例（关 SMR、<c>offsetFilterTau = 0</c>，网格内等距摆开）。</summary>
    Worker CreateWorker(int idx)
    {
        var go = Instantiate(sourcePrefab, transform);
        go.name = $"~HitBakeWorker{idx}";
        // ★ 间隔 4 m（原来 2.5 m）：窗口里骨会甩出去，两个 worker 同时开窗时挨太近有互相碰撞的风险
        //   （一撞就不是"一格一格独立"了，烘焙与冒烟都对不上）。物理/渲染都不受间距影响。
        go.transform.localPosition = new Vector3((idx % 8) * 4f, 0f, (idx / 8) * 4f);

        var an = go.GetComponentInChildren<Animator>(true);
        an.runtimeAnimatorController = controller;
        an.applyRootMotion = false;
        an.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        an.updateMode = AnimatorUpdateMode.Normal;

        if (disableRenderers)
            foreach (var s in go.GetComponentsInChildren<SkinnedMeshRenderer>(true)) s.enabled = false;

        var rag = go.GetComponentInChildren<RagdollBlend>(true);
        if (!rag) { if (enableLogs) Debug.LogError("[HitBake] worker 上找不到 RagdollBlend", this); Abort(); return null; }
        rag.offsetFilterTau = 0f;               // 烘焙专用：关输出滤波（不动物理，避开其开销/问题）

        var (muscles, targets) = ResolveBones(go, an);
        var bodies = new Rigidbody[muscles.Length];
        for (int i = 0; i < muscles.Length; i++)
            bodies[i] = muscles[i] ? muscles[i].GetComponent<Rigidbody>() : null;

        int cols = Mathf.Max(1, muscles.Length);
        int rows = stepsExpected + 4;      // 冒烟对照侧最多多记 4 点，诊断缓冲统一按这个上限开
        return new Worker
        {
            animator = an,
            ragdoll = rag,
            muscles = muscles,
            targets = targets,
            // ★ 施力基准 = **模型根**（Animator 所在的那根 transform）：它就是"模型朝向"的载体，
            //   方位/仰角在这个坐标系里解释（0° 方位 = 该 transform 的 +z）。
            //   ⚠ 不要换成实例根（go.transform）：本 prefab 的模型根相对实例根是 yaw 180°，
            //     换过去会让同一方位给出方向相反的世界冲量（踩过）。
            impulseFrame = an.transform,
            bodies = bodies,
            buf = new Quaternion[stepsExpected * cols],
            bufBody = new Quaternion[rows * cols],
            bufGap = new float[rows * cols],
            bufGapA = new float[rows * cols],
            bufOmega = new float[rows * cols],
            bufDyn = new int[rows],
            bufKin = new int[rows],
            bufRef = new Quaternion[cols],
            bufAnim = new Quaternion[rows * cols],     // ⚠ 每步一份，必须是 rows*cols（不是 cols —— 这里踩过一次）
            wi = idx,
        };
    }

    /// <summary>从 Muscles 取物理骨，用 HumanBodyBones 槽位配上渲染骨（同名槽位）。</summary>
    static (Transform[], Transform[]) ResolveBones(GameObject go, Animator animator)
    {
        var ms = new List<Transform>(); var ts = new List<Transform>();
        Transform root = null;
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
            if (t.name == "Muscles") { root = t; break; }
        if (!root) return (ms.ToArray(), ts.ToArray());

        var all = new List<Transform>();
        foreach (var m in root.GetComponentsInChildren<Transform>(true))
            if (m != root && System.Enum.TryParse(m.name, out HumanBodyBones _)) all.Add(m);
        all.Sort((a, b) => Depth(a).CompareTo(Depth(b)));

        foreach (var m in all)
        {
            System.Enum.TryParse(m.name, out HumanBodyBones slot);
            var t = animator.GetBoneTransform(slot);
            if (!t) continue;
            ms.Add(m); ts.Add(t);
        }
        return (ms.ToArray(), ts.ToArray());
    }

    static int Depth(Transform t) { int d = 0; while (t.parent) { t = t.parent; d++; } return d; }

    #endregion

    #region 收尾


    void Finish()
    {
        // ⚠ 冒烟模式没有网格数据（data 为空）⇒ 绝不能走到写盘（曾经在这里 NRE 过）
        if (smokeSubset)
        {
            if (enableLogs) Debug.LogWarning("[HitBake] 冒烟模式：不写资产（Finish 提前返回）", this);
            enabled = false;
            return;
        }
        enabled = false;
        RestoreEnv();
        float wall = Time.realtimeSinceStartup - wallStart;

        int minR = int.MaxValue, maxR = 0; long sumR = 0;
        if (cellRecorded != null)
            for (int i = 0; i < cellCount; i++)
            {
                int v = cellRecorded[i];
                if (v < minR) minR = v;
                if (v > maxR) maxR = v;
                sumR += v;
            }

        string msg =
            $"✅ 烘焙完成\n" +
            $"  格数 {doneCells}/{cellCount}   墙钟 {wall:F0}s   平均 fps {(wall > 0 ? frames / wall : 0f):F0}\n" +
            $"  并行：上限 {maxWorkers} → 当前 {activeLimit}（降过 {parallelDrops} 次）" +
            $"   丢步 {multiStepLost}（一帧多步导致）\n" +
            (cellRecorded != null && cellCount > 0
                ? $"  每格记录点数：min {minR} / avg {sumR / (double)cellCount:F1} / max {maxR}（预期 {stepsExpected}）"
                : $"  每格记录点数：预期 {stepsExpected}（smoke 不统计）");
        if (enableLogs) Debug.Log("[HitBake] " + msg);

#if UNITY_EDITOR
        UnityEditor.EditorApplication.delayCall += () =>
        {
            string r = WriteAsset();
            if (enableLogs) Debug.Log("[HitBake] " + r);
            if (showDialogOnFinish) UnityEditor.EditorUtility.DisplayDialog("烘焙完成", msg + "\n" + r, "好");
        };
#endif
    }

    void RestoreEnv()
    {
        QualitySettings.vSyncCount = savedVSync;
        Application.runInBackground = savedRunInBg;
        if (captureFramerate > 0) Time.captureFramerate = savedCaptureFramerate;
        foreach (var c in camerasOff) if (c) c.enabled = true;
        camerasOff.Clear();
    }

    void OnDestroy()
    {
        if (visGo) Destroy(visGo);      // 只销毁自己那台显示实例
        RestoreEnv();
    }

    #endregion

    #region 落盘：重排成 HitBakeAsset 的 [dir][hitBone][track][phase][point][rigidBone]

#if UNITY_EDITOR
    string WriteAsset()
    {
        if (smokeSubset || data == null)
        {
            if (enableLogs) Debug.LogError("[HitBake] WriteAsset 被冒烟模式（或无网格数据）调用 ⇒ 拒绝写盘", this);
            return "✗ 没有网格数据（冒烟模式不写资产）";
        }
        int hc = Mathf.Max(1, hitBones.Length);
        int dirs = Mathf.Max(1, dirCount);
        int tracks = Mathf.Max(1, velocitySteps);
        int phases = Mathf.Max(1, phaseSteps);
        int points = stepsExpected;
        long total = (long)dirs * hc * tracks * phases * points * rigidCount;

        var dirsDeg = new float[dirs];
        for (int d = 0; d < dirs; d++) dirsDeg[d] = dirOffsetDeg + 360f * d / dirs;
        var hitNames = new List<string>(); var hitSlots = new List<int>();
        foreach (var b in hitBones) { hitNames.Add(b.ToString()); hitSlots.Add((int)b); }
        var rNames = new List<string>(); var rSlots = new List<int>();
        foreach (var m in workers[0].muscles)
        {
            if (!m) continue;
            rNames.Add(m.name);
            System.Enum.TryParse(m.name, out HumanBodyBones slot);
            rSlots.Add((int)slot);
        }

        string bytesPath = $"{outputFolder}/Hit_{sourcePrefab.name}.bytes";
        string assetPath = $"{outputFolder}/Hit_{sourcePrefab.name}.asset";
        if (!UnityEditor.AssetDatabase.IsValidFolder(outputFolder))
        {
            System.IO.Directory.CreateDirectory(outputFolder);
            UnityEditor.AssetDatabase.Refresh();
        }

        // 时间轴 = 物理步（每个点间隔 fixedDeltaTime；点 k ≈ 第 (k+1) 个物理步后）
        HitBakeAsset.WriteBinary(bytesPath,
            1f / dt, windowSeconds, riseFraction, 1f,
            impulseSpeed, impulseMass, alongBone, dirElevationDeg, (int)HumanBodyBones.Hips,
            tracks, dirs, hc, phases, points, rigidCount, total,
            velocities, trackLength, dirsDeg,
            hitSlots.ToArray(), rSlots.ToArray(), hitNames.ToArray(), rNames.ToArray(), data);

        UnityEditor.AssetDatabase.ImportAsset(bytesPath, UnityEditor.ImportAssetOptions.ForceUpdate);
        var ta = UnityEditor.AssetDatabase.LoadAssetAtPath<TextAsset>(bytesPath);
        if (!ta) return $"✗ .bytes 未导入：{bytesPath}";

        var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<HitBakeAsset>(assetPath);
        if (!asset) { asset = ScriptableObject.CreateInstance<HitBakeAsset>(); UnityEditor.AssetDatabase.CreateAsset(asset, assetPath); }
        asset.sourcePrefab = sourcePrefab.name;
        asset.sourceController = controller ? controller.name : "";
        asset.stateName = StateName; asset.blendParameter = BlendParam;
        // ★ 记录本版表用的姿态口径：现在只有一种 —— 物理骨（实例）的 Transform（见 §6.2）
        asset.recordedPose = "Transform";
        // ★ 记录本版表用的**帧率口径**（决定这份表对哪个"帧/步比"成立；0 = 未钉）
        asset.controlFps = captureFramerate;
        asset.fps = 1f / dt; asset.windowSeconds = windowSeconds;
        asset.riseFraction = riseFraction; asset.peakW = 1f;
        asset.impulseSpeed = impulseSpeed; asset.impulseMass = impulseMass;
        asset.alongBone = alongBone; asset.dirElevationDeg = dirElevationDeg;
        asset.pinnedBoneSlot = (int)HumanBodyBones.Hips; asset.pinnedBoneName = "Hips";
        asset.dirCount = dirs; asset.hitBoneCount = hc; asset.trackCount = tracks;
        asset.phaseCount = phases; asset.tauCount = points; asset.rigidBoneCount = rigidCount;
        asset.totalElements = total;
        asset.velocities = velocities; asset.trackLength = trackLength; asset.directionsDeg = dirsDeg;
        asset.hitBoneNames = hitNames.ToArray(); asset.hitBoneSlots = hitSlots.ToArray();
        asset.rigidBoneNames = rNames.ToArray(); asset.rigidBoneSlots = rSlots.ToArray();
        asset.dataFile = ta;
        UnityEditor.EditorUtility.SetDirty(asset);
        UnityEditor.AssetDatabase.SaveAssets();

        string pinText = captureFramerate > 0
            ? $"{captureFramerate}（帧/步 {captureFramerate * dt:F2}）"
            : "未钉（帧/步比未知）";
        return $"资产已写出：{assetPath}\n  {total:N0} 元素 = {ta.bytes.Length / 1048576.0:F1} MB   " +
               $"{dirs}方位 × {hc}骨 × {tracks}档 × {phases}相位 × {points}点(物理步) × {rigidCount}骨\n" +
               $"  口径：姿态={asset.recordedPose}  控制帧率={pinText}";
    }
#endif

    #endregion
}
