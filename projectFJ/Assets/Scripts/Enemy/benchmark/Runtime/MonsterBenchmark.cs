using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using EnemyCorpse;
using RagDoll.Runtime;
using Unity.Profiling;
using UnityEngine;

/// <summary>
/// 怪物单位基准测试驱动器（Phase 0）。
///
/// <para><b>它回答的问题</b>：每多一个怪物单位，主线程要多花多少微秒、多提交多少次 draw call，
/// 以及这些成本<b>分别属于谁</b>。</para>
///
/// <para><b>用法</b>：菜单 <c>CustomTool / Enemy / 基准测试 / ① 布置基准测试台</c> → 进 Play → 等它跑完。
/// 结果落在 <c>&lt;工程根&gt;/Temp/BenchmarkResults/</c> 的 CSV 里（**临时产物**：按 AGENTS.md 的约定进 Temp，
/// 不进版本库，Unity 打开工程时可能被清空），同时打一份汇总到 Console。</para>
///
/// <para><b>两段式</b>：</para>
/// <list type="number">
/// <item><b>档位扫描</b> —— 逐档投放，测出每单位的主线程成本斜率</item>
/// <item><b>剥离实验</b> —— 固定在最大档位，依次关掉 SkinnedMeshRenderer / Animator，
/// 把"未归因的那一大块"拆到具体系统头上。没有这一步，就只能猜。</item>
/// </list>
///
/// <para><b>Editor 下的读数</b>：PlayerLoop 会包含 Editor 自身开销，绝对值偏高，<b>看斜率与差分，不看绝对值</b>。
/// 渲染计数走 <see cref="UnityEditor.UnityStats"/>（Editor 专用），
/// 因为 ProfilerRecorder 在 URP 下拿不到 Batches / SetPass Calls。</para>
///
/// <para><b>堆分配约定</b>：采样窗口内不产生任何托管分配（指标缓冲预分配、格式化只在落盘时做）。</para>
/// </summary>
[DisallowMultipleComponent]
public class MonsterBenchmark : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [SerializeField, Tooltip("阶段切换时固定输出简短进度到 Console；不受 enableLogs 控制，采样循环内不刷屏。")]
    private bool logProgress = true;

    #region 序列化参数

    [Tooltip("留空则用代码内置的默认档位")]
    public MonsterBenchmarkSettings settings;

    [Tooltip("进 Play 就自动开跑")]
    public bool autoStart = true;

    [Tooltip("跑完销毁所有测试实例")]
    public bool destroyOnFinish = true;

    [Tooltip("预热/换档时在 Game View 左上角画进度；采样窗口内不画（避免 GUI 开销污染数据）")]
    public bool showHud = true;

    [Header("运行时状态（只读）")]
    [SerializeField] bool running;
    [SerializeField] int currentUnits;
    [SerializeField] string phase;
    [SerializeField] float phaseStartedAt;
    [SerializeField] float phaseExpectedDuration;

    // ⚠ 这一组是 **③「走管理器的 GPU 绘制」那条路的接线**（历史上叫 "GpuPool 档"，那一档已删除）：
    //    绘制由 EnemyManager → MonsterGpuRenderer 做，基准只读它的输出。
    [Header("③ 的接线（管理器 GPU 绘制，开发期）")]
    [Tooltip("静态表：从它拿重打包 mesh（顶点布局带骨骼索引/权重）。留空 = ③ 跳过")]
    public MonsterGpuStatic gpuStatic;

    [Tooltip("每帧提交器（由 EnemyManager 驱动）：基准只用它的只读接口 + 分段计时")]
    public MonsterGpuRenderer gpuRenderer;

    [Tooltip("B 档材质（改造后的 toon shader）。留空 = 从实例上那份材质克隆一份，保证外观与档 A 一致")]
    public Material gpuMaterial;

    [Tooltip("场景里的 EnemyManager（可留空）：③ 的生成 / 提交 / 回收全走它 —— 基准不建记录、不调提交器、不改渲染器开关")]
    public EnemyManager manager;

    [Tooltip("场景里的 CorpseManager（可留空）：尸体压力档的成型尸体计数 / 清理只走它")]
    public CorpseManager corpseManager;

    [Tooltip("场景里的 SpatialHashManager（可留空）：只读它的每帧重建耗时，不参与生成 / 绘制")]
    public SpatialHashManager spatialHash;

    [Tooltip("场景里的导航后处理控制器（可留空，Awake 自动查找）：导航 CPU 专项读取其内存计时")]
    public EnemyNavigationController navigationController;

    [Tooltip("场景里的高度场（可留空，Awake 自动查找）：所有基准单位最终只能生成在可移动高度场面上")]
    public ArenaHeightfield heightfield;

    [Tooltip("场景里的 Utility AI（可留空，Awake 自动查找）：导航 CPU 专项读取其内存计时")]
    public EnemyUtilityAI utilityAI;

    #endregion

    #region 指标定义

    /// <summary>一个被采样的指标。<see cref="ReadValue"/> 非空时优先用它（UnityStats 之类）。</summary>
    sealed class Metric
    {
        public string Name;              // 逻辑名，稳定，用于匹配
        public string Resolved;          // 实际生效的 marker 名（诊断用）
        public ProfilerRecorder Recorder;
        public Func<long> ReadValue;
        public bool Valid;
        public double Scale = 1e6;       // 原始单位 → 毫秒；计数类指标用 1
        public readonly List<long> Samples = new List<long>(8192);

        public void Reset() => Samples.Clear();

        public void Capture()
        {
            if (!Valid || Samples.Count >= 65536) return;
            if (ReadValue != null) { Samples.Add(ReadValue()); return; }
            if (Recorder.Valid) Samples.Add(Recorder.LastValue);
        }

        public Stats Summarize() => new Stats(Samples, Scale);

        public void Dispose()
        {
            if (Recorder.Valid) Recorder.Dispose();
        }
    }

    struct Stats
    {
        public int Count;
        public double Mean, Median, P95, P99, Max;

        public Stats(List<long> src, double scale)
        {
            Count = src.Count;
            if (Count == 0) { Mean = Median = P95 = P99 = Max = double.NaN; return; }

            var copy = new long[Count];
            src.CopyTo(copy);
            Array.Sort(copy);

            double sum = 0;
            for (int i = 0; i < Count; i++) sum += copy[i];

            Mean   = sum / Count / scale;
            Median = copy[(int)(Count * 0.50)] / scale;
            P95    = copy[Mathf.Min(Count - 1, (int)(Count * 0.95))] / scale;
            P99    = copy[Mathf.Min(Count - 1, (int)(Count * 0.99))] / scale;
            Max    = copy[Count - 1] / scale;
        }
    }

    /// <summary>
    /// 指标候选表。每个逻辑指标给**多个 (类别, 名字) 候选** —— marker 名随 Unity 版本/管线变，
    /// 全对不上时该项 Valid=false，会如实写进 CSV 而不是静默丢数据。
    /// <para>scale = 1e6 表示纳秒转毫秒；scale = 1 表示原始计数。</para>
    /// </summary>
    static readonly (string label, double scale, (ProfilerCategory cat, string name)[] candidates)[] MetricDefs =
    {
        ("PlayerLoop",   1e6, new[] { (ProfilerCategory.Internal, "PlayerLoop") }),
        ("Animators",    1e6, new[] { (ProfilerCategory.Animation, "Animators.Update") }),
        ("Physics",      1e6, new[] { (ProfilerCategory.Physics, "Physics.Processing"),
                                      (ProfilerCategory.Physics, "Physics.Simulate") }),
        ("Skinning",     1e6, new[] { (ProfilerCategory.Internal, "UpdateAllSkinnedMeshes"),
                                      (ProfilerCategory.Internal, "MeshSkinning.Update"),
                                      (ProfilerCategory.Internal, "SkinnedMeshRenderer.Update") }),
        ("XformDispatch",1e6, new[] { (ProfilerCategory.Internal, "TransformChangeDispatch"),
                                      (ProfilerCategory.Internal, "TransformChangedDispatch"),
                                      (ProfilerCategory.Internal, "TransformChangeSystem") }),
        ("Behaviour",    1e6, new[] { (ProfilerCategory.Internal, "ScriptRunBehaviourUpdate"),
                                      (ProfilerCategory.Scripts,   "ScriptRunBehaviourUpdate") }),
        ("BehaviourLate",1e6, new[] { (ProfilerCategory.Internal, "ScriptRunBehaviourLateUpdate"),
                                      (ProfilerCategory.Scripts,   "ScriptRunBehaviourLateUpdate") }),
        ("RenderSubmit", 1e6, new[] { (ProfilerCategory.Internal, "DoRenderLoop_Internal"),
                                      (ProfilerCategory.Internal, "PlayerRenderCameras"),
                                      (ProfilerCategory.Internal, "RenderLoop") }),
        ("CameraRender", 1e6, new[] { (ProfilerCategory.Render, "Camera.Render") }),
        ("GfxWait",      1e6, new[] { (ProfilerCategory.Internal, "Gfx.WaitForPresentOnGfxThread"),
                                      (ProfilerCategory.Internal, "Gfx.WaitForPresent") }),
        ("GCAlloc",      1e6, new[] { (ProfilerCategory.Memory, "GC.Alloc"),
                                      (ProfilerCategory.Internal, "GC.Alloc") }),
        ("Batches",        1, new[] { (ProfilerCategory.Render, "Batches") }),
        ("SetPassCalls",   1, new[] { (ProfilerCategory.Render, "SetPass Calls") }),
        ("Triangles",      1, new[] { (ProfilerCategory.Render, "Triangles") }),
        ("Vertices",       1, new[] { (ProfilerCategory.Render, "Vertices") }),
    };

    readonly List<Metric> metrics = new List<Metric>();

    /// <summary>自算指标：帧与帧之间的真实墙钟差（Stopwatch，不依赖引擎时间系统）。</summary>
    Metric frameDelta;

    /// <summary>交叉验证用：同一帧的 <c>Time.unscaledDeltaTime</c>。两者对不上就说明帧计时被 Editor 干扰了。</summary>
    Metric unityDelta;

    /// <summary>Stopwatch 一拍等于多少纳秒（常量，避免每帧做除法）。</summary>
    static readonly double NsPerTick = 1e9 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>上一帧的 Stopwatch 时间戳。</summary>
    long lastFrameTimestamp;

    #endregion

    #region 运行时

    readonly List<GameObject> instances = new List<GameObject>();
    readonly List<RagdollBlend> ragdolls = new List<RagdollBlend>();
    readonly List<Animator> animators = new List<Animator>();
    readonly List<SkinnedMeshRenderer> skinnedMeshes = new List<SkinnedMeshRenderer>();
    readonly List<Vector3> spawnPositions = new List<Vector3>();

    float[] velocityPhase;                           // ①档位扫描用：每个实例自己的 idle↔run 摆动相位

    // ── ③ GPU 绘制（管理器实际路径）的读数状态 ──
    //  ★ 这里**没有任何"提交记录 / 派发 / 绘制"的东西**：那条路只有 EnemyManager 能走。
    //    基准只做两件事：读渲染器的只读回读、拍截图。
    int gpuDiagFrame;                                // 本档已回读几帧
    int gpuDiagMinVisible = int.MaxValue;            // 管理器提交后渲染器回读到的可见数（min/max）
    int gpuDiagMaxVisible = -1;
    int gpuDiagLastVisible = -1;
    int gpuDiagZeroFrames;
    int gpuDiagLines;
    bool managerGpuActive;                           // ③ 进行中（只用来决定是否回读）
    double managerGpuPixelDiff = -1;
    readonly System.Collections.Generic.Dictionary<string, (int a, int b, int alive)> _tierStatsByRound =
        new System.Collections.Generic.Dictionary<string, (int a, int b, int alive)>();   // 按档位行存，0 档别显示上一档的值

    bool savedIgnoreAIInputs;
    bool savedIgnoreNavigationInputs;
    bool savedNavigationPipelineEnabled;
    bool savedSuspendGpuSubmit;
    bool savedNavigationFileLogging;
    bool savedNavigationUnitEvents;
    bool savedNavigationUnitDetails;
    bool savedNavigationSourceStall;
    bool savedAIDecisionDetails;
    bool savedBenchmarkLogs;
    bool restoreNavigationFileLoggingAfterResults;
    int navigationRequestedUnits;
    int navigationSpawnResolved;
    int navigationSpawnCandidates;
    int navigationSpawnRejected;
    int navigationSpawnDuplicateCells;
    int navigationBelowSurfaceRecoveries;
    int navigationSnapSupports;
    int navigationNoSupportFalls;
    EnemySpawner[] savedActiveSpawners;
    bool[] savedSpawnerEnabled;

    // ── 像素级验证（截图抽样对比；只读，不改任何开关）──
    readonly Color32[][] _shots = new Color32[6][];  // 按 Ablation 下标存剥离档截图（抽过样）
    double[] _shotLit = new double[6];
    double[] _shotVariety = new double[6];
    bool suppressHud;                                // 抓图期间屏蔽 HUD（否则档位文字本身会进截图）
    int _shotW, _shotH;
    Color32[] _managerGpuShot;                       // ③ 那一档的截图（与 Neither 比 ⇒ 那批单位进没进画面）
    Color32[] _managerGpuBaseline;                   // ③ 生成**前**的截图（天然对照，零开关）

    const int GpuDiagMaxLines = 40;                  // 打满这么多行就停（防刷屏）
    readonly List<RoundResult> results = new List<RoundResult>();

    sealed class RoundResult
    {
        public int Units;
        public int Corpses;
        public double PixelVsBaseline = -1;
        public string Label;
        public Metric[] MetricRefs;
        public Stats[] Stats;
        public double RagdollConcurrent;
    }

    int frameCountSinceSample;
    double ragdollConcurrentSum;
    bool sampling;

    int vSyncBefore = -1;
    int targetFpsBefore = -1;

    /// <summary>缓存起来复用 —— <c>new WaitForEndOfFrame()</c> 每帧都会分配一个托管对象。</summary>
    readonly WaitForEndOfFrame endOfFrame = new WaitForEndOfFrame();

    #endregion

    #region 生命周期

    void Awake()
    {
        if (!settings) settings = ScriptableObject.CreateInstance<MonsterBenchmarkSettings>();
        if (!spatialHash) spatialHash = FindObjectOfType<SpatialHashManager>(true);
        if (!navigationController) navigationController = FindObjectOfType<EnemyNavigationController>(true);
        if (!heightfield) heightfield = FindObjectOfType<ArenaHeightfield>(true);
        if (!utilityAI) utilityAI = FindObjectOfType<EnemyUtilityAI>(true);
    }

    void OnEnable()
    {
        metrics.Clear();

        foreach (var (label, scale, candidates) in MetricDefs)
        {
            var m = new Metric { Name = label, Scale = scale };

            foreach (var (cat, candidate) in candidates)
            {
                try
                {
                    var rec = ProfilerRecorder.StartNew(cat, candidate);
                    if (rec.Valid) { m.Recorder = rec; m.Resolved = candidate; m.Valid = true; break; }
                    rec.Dispose();
                }
                catch (Exception) { /* 该名字在本版本不存在，换下一个 */ }
            }

            if (!m.Valid) m.Resolved = candidates[0].name + " ?";
            metrics.Add(m);
        }

#if UNITY_EDITOR
        AddEditorStats();
#endif

        // GPU / 渲染线程的帧时间（FrameTimingManager）——**只有它能给出"GPU 侧花了多少"**：
        // 间接绘制（RenderMeshIndirect）不进 UnityStats，也不占 PlayerLoop，只能从这儿看。
        // 取不到时（平台/设置不支持）这两行恒为 0，看 summary 里的提示。
        AddTiming("GpuFrame", t => t.gpuFrameTime);
        AddTiming("RenderThread", t => t.cpuRenderThreadFrameTime);
        AddSpatialHashMetric();
        AddNavigationCpuMetrics();

        frameDelta = new Metric { Name = "FrameDelta", Scale = 1e6, Valid = true, Resolved = "(Stopwatch)" };
        unityDelta = new Metric { Name = "UnityDelta", Scale = 1e6, Valid = true, Resolved = "(Time.unscaledDeltaTime)" };
    }

    readonly FrameTiming[] _timings = new FrameTiming[1];

    void AddSpatialHashMetric()
    {
        if (!spatialHash)
        {
            if (enableLogs) Debug.LogWarning("[MonsterBenchmark] 没接 SpatialHashManager ⇒ 本次不记录空间哈希重建耗时。", this);
            return;
        }

        metrics.Add(new Metric
        {
            Name = "SpatialHash",
            Scale = 1e6,
            Valid = true,
            Resolved = "(SpatialHashManager.RebuildNow)",
            ReadValue = () => spatialHash.LastRebuildNanoseconds,
        });
    }

    /// <summary>
    /// 导航专项只读控制器内存中的纳秒计时，不启用 EnemyNavigationLog 文件输出。
    /// </summary>
    void AddNavigationCpuMetrics()
    {
        if (navigationController != null)
        {
            metrics.Add(new Metric
            {
                Name = "NavCpu",
                Scale = 1e6,
                Valid = true,
                Resolved = "(EnemyNavigationController.LastNavigationTickNanoseconds)",
                ReadValue = () => navigationController.LastNavigationTickNanoseconds,
            });
            metrics.Add(new Metric
            {
                Name = "NavAvoidance",
                Scale = 1e6,
                Valid = true,
                Resolved = "(EnemyNavigationController.LastAvoidanceNanoseconds)",
                ReadValue = () => navigationController.LastAvoidanceNanoseconds,
            });
            metrics.Add(new Metric
            {
                Name = "NavUnits",
                Scale = 1,
                Valid = true,
                Resolved = "(EnemyNavigationController.LastActiveCount)",
                ReadValue = () => navigationController.LastActiveCount,
            });
        }

        if (utilityAI != null)
        {
            metrics.Add(new Metric
            {
                Name = "AICpu",
                Scale = 1e6,
                Valid = true,
                Resolved = "(EnemyUtilityAI.LastTickNanoseconds)",
                ReadValue = () => utilityAI.LastTickNanoseconds,
            });
        }

        if (navigationController != null || utilityAI != null)
        {
            metrics.Add(new Metric
            {
                Name = "PathfindingCpu",
                Scale = 1e6,
                Valid = true,
                Resolved = "(AI + Navigation in-memory timers)",
                ReadValue = () =>
                    (utilityAI != null ? utilityAI.LastTickNanoseconds : 0L) +
                    (navigationController != null
                        ? navigationController.LastNavigationTickNanoseconds
                        : 0L),
            });
        }
    }

    /// <summary>注册一个 FrameTiming 指标（Scale=1e6 ⇒ 内部存纳秒，输出毫秒）。</summary>
    void AddTiming(string label, Func<FrameTiming, double> pick)
    {
        metrics.Add(new Metric
        {
            Name = label,
            Scale = 1e6,
            Valid = true,
            Resolved = "(FrameTiming)",
            ReadValue = () =>
            {
                uint n = FrameTimingManager.GetLatestTimings(1, _timings);
                if (n == 0) return 0L;
                double ms = pick(_timings[0]);
                // ⚠ 取不到 / 还没准备好时会给 NaN 或垃圾值（曾见 −42 亿 ms）⇒ 一律记 0，别污染统计
                if (double.IsNaN(ms) || ms < 0 || ms > 1000) return 0L;
                return (long)(ms * 1e6);
            },
        });
    }

#if UNITY_EDITOR
    /// <summary>
    /// 渲染计数走 UnityStats —— ProfilerRecorder 在 URP 下拿不到 Batches / SetPass Calls
    /// （Renderer 模块的计数器不在 recorder 的可枚举集合里）。
    /// </summary>
    void AddEditorStats()
    {
        void Add(string label, Func<long> read)
            => metrics.Add(new Metric { Name = label, Scale = 1, Valid = true, Resolved = "UnityStats", ReadValue = read });

        Add("Batches(US)", () => UnityEditor.UnityStats.batches);
        Add("SetPass(US)", () => UnityEditor.UnityStats.setPassCalls);
        Add("DrawCalls(US)", () => UnityEditor.UnityStats.drawCalls);
        Add("Triangles(US)", () => UnityEditor.UnityStats.triangles);
        Add("Vertices(US)", () => UnityEditor.UnityStats.vertices);
        Add("StaticBatch(US)", () => UnityEditor.UnityStats.staticBatches);
        Add("DynamicBatch(US)", () => UnityEditor.UnityStats.dynamicBatches);
    }
#endif

    void OnDisable()
    {
        foreach (var m in metrics) m?.Dispose();
    }

    void Start()
    {
        if (autoStart) StartCoroutine(RunAll());
    }

    #endregion

    #region 主流程

    public void Begin()
    {
        if (!running) StartCoroutine(RunAll());
    }

    IEnumerator RunAll()
    {
        if (running) yield break;
        running = true;
        BeginProgress("基准准备");

        // ── 只跑 GPU 流程（走管理器）：跳过①档位扫描、②剥离实验，连 prefab 实例化都不做 ──
        if (settings.onlyGpuPath)
        {
            ApplyEnvironment();
            if (enableLogs) Debug.Log("[MonsterBenchmark] ★ 只跑 **EnemyManager 正式链路**：\n" +
                      "  · 跳过①档位扫描、②剥离实验、以及 prefab 实例化（场上不会有任何怪物 prefab）；\n" +
                      "  · 导航专项：" + (settings.runNavigationCpuTest
                          ? settings.navigationUnitCount + " 存活单位，AI→导航→代理→GPU 提交"
                          : "关闭"));
            if (settings.runNavigationCpuTest)
                yield return RunNavigationCpuTest();
            else
                yield return RunManagerGpuSweep();
            RestoreEnvironment();
            BeginProgress("保存结果");
            WriteResults();
            RestoreNavigationFileLoggingAfterResults();
            running = false;
            FinishProgress("完成");
            yield break;
        }

        if (!settings.monsterPrefab)
        {
            if (enableLogs) Debug.LogError("[MonsterBenchmark] 没有指定怪物 prefab。用菜单 Monster / ① 布置基准测试台。", this);
            running = false;
            yield break;
        }

        var counts = (settings.unitCounts != null && settings.unitCounts.Length > 0)
            ? settings.unitCounts
            : new[] { 1, 10, 25, 50, 100, 200, 350, 500 };

        ApplyEnvironment();

        int maxUnits = 0;
        foreach (int c in counts) maxUnits = Mathf.Max(maxUnits, c);

        BeginProgress("实例化 " + maxUnits + " 个单位");
        if (enableLogs) Debug.Log($"[MonsterBenchmark] 开始：最大档位 {maxUnits} 个单位，共 {counts.Length} 档。" +
                  $"\n  预热 {settings.warmupSeconds}s + 采样 {settings.sampleSeconds}s / 档");
        yield return null;

        float t0 = Time.realtimeSinceStartup;
        BuildInstances(maxUnits);
        if (enableLogs) Debug.Log($"[MonsterBenchmark] 实例化完成，用时 {Time.realtimeSinceStartup - t0:F1}s。");
        yield return null;

        // ── ① 档位扫描 ──
        foreach (int n in counts)
        {
            currentUnits = n;
            ActivateUpTo(n);

            BeginProgress($"预热 {n} 个单位（{settings.warmupSeconds:F1}s）",
                          settings.warmupSeconds);
            yield return Warmup(settings.warmupSeconds);

            yield return SampleRound(n, n.ToString());

            var fd = FindStat(n, "FrameDelta");
            double fps = fd.Mean > 0.0001 ? 1000.0 / fd.Mean : 0;
            if (enableLogs) Debug.Log($"[MonsterBenchmark] {n,4} 个单位 → 帧时间 {fd.Mean:F2} ms ({fps:F0} fps)，" +
                      $"PlayerLoop {FindStat(n, "PlayerLoop").Mean:F2} ms，" +
                      $"Animator {FindStat(n, "Animators").Mean:F2} ms，" +
                      $"GPU {FindStat(n, "GpuFrame").Mean:F2} ms，" +
                      $"Batches {FindStat(n, "Batches(US)").Mean:F0}");
        }

        // ── ② 剥离实验（只开关组件，不碰 GPU 绘制）──
        if (settings.runAblation && maxUnits > 0)
            yield return RunAblation(Mathf.Clamp(settings.ablationUnits, 1, maxUnits));

        // ── ③ GPU 绘制 · 管理器实际路径（唯一允许的 GPU 绘制口径）──
        if (settings.runManagerGpuTest)
        {
            // 先把①那批实例整个收掉：这一档场上只留管理器生成出来的单位
            DestroyInstances();
            yield return null;
            yield return null;
            yield return RunManagerGpuSweep();
        }

        RestoreEnvironment();
        BeginProgress("保存结果");
        WriteResults();
        running = false;

        if (destroyOnFinish)
        {
            BeginProgress("清理测试实例");
            DestroyInstances();
        }
        FinishProgress("完成");
    }

    IEnumerator SampleRound(int units, string label)
    {
        BeginProgress($"采样 {label}（{settings.sampleSeconds:F1}s）",
                      settings.sampleSeconds);
        ResetMetrics();
        sampling = true;
        yield return Sample(settings.sampleSeconds);
        sampling = false;
        RecordRound(units, label);
    }

    /// <summary>
    /// 剥离实验：固定在同一个单位数，依次关掉 SkinnedMeshRenderer / Animator。
    /// <para>差额归属：Full−NoSMR = 蒙皮矩阵 + draw call 提交；Full−NoAnim = 动画求值 + 骨骼写入及其连带的蒙皮更新。</para>
    /// </summary>
    IEnumerator RunAblation(int units)
    {
        currentUnits = units;
        ActivateUpTo(units);

        // 只有"开关组件"这四档（基准**不**在这里碰 GPU 绘制：那条路走③的管理器实际路径）
        var modes = new[] { Ablation.Full, Ablation.NoSkinnedMesh, Ablation.NoAnimator, Ablation.Neither };
        foreach (var mode in modes)
        {
            ApplyAblation(mode);
            BeginProgress($"剥离 {mode} @ {units}");
            if (enableLogs) Debug.Log($"[MonsterBenchmark] 剥离实验：{mode} @ {units} 个单位");
            yield return Warmup(settings.ablationWarmupSeconds);

            BeginProgress($"采样剥离 {mode} @ {units}（{settings.ablationSampleSeconds:F1}s）",
                          settings.ablationSampleSeconds);
            ResetMetrics();
            sampling = true;
            yield return Sample(settings.ablationSampleSeconds);
            sampling = false;
            RecordRound(units, "ABL:" + mode);

            // 像素验证：**每一档都拍**（前两档互为对照，用来证明"抓拍本身是好的"）
            yield return VerifyGpuPixels(mode, units);
        }

        ApplyAblation(Ablation.Full);
    }

    enum Ablation { Full, NoSkinnedMesh, NoAnimator, Neither }

    void ApplyAblation(Ablation mode)
    {
        bool smrOn  = mode != Ablation.NoSkinnedMesh && mode != Ablation.Neither;
        bool animOn = mode != Ablation.NoAnimator    && mode != Ablation.Neither;

        for (int i = 0; i < currentUnits; i++)
        {
            if (i < skinnedMeshes.Count && skinnedMeshes[i] && skinnedMeshes[i].enabled != smrOn)
                skinnedMeshes[i].enabled = smrOn;
            if (i < animators.Count && animators[i] && animators[i].enabled != animOn)
                animators[i].enabled = animOn;
        }

        // 换档说明（基准里"看见一瞬间怪物"到底属于哪一档，靠它对齐时间轴）
        if (enableLogs) Debug.Log($"[MonsterBenchmark] 剥离档 {mode}：Animator {(animOn ? "开" : "关")}、" +
                  $"SkinnedMeshRenderer {(smrOn ? "开" : "关")}", this);
    }

    /// <summary>进入 GPU 绘制档前清一次回读计数（只数读数，不碰提交）。</summary>
    void ResetGpuDiag()
    {
        gpuDiagFrame = 0;
        gpuDiagMinVisible = int.MaxValue;
        gpuDiagMaxVisible = -1;
        gpuDiagLastVisible = -1;
        gpuDiagZeroFrames = 0;
        gpuDiagLines = 0;
    }

    /// <summary>
    /// 每帧**只回读**渲染器暴露的只读计数（可见数 / 间接绘制 instanceCount / 整批包围盒）。
    /// <para>★ 基准在这里**不提交任何东西、也不改渲染器的任何开关**：提交由 <c>EnemyManager</c> 在
    /// LateUpdate 做，基准只读它的输出。</para>
    /// </summary>
    void DiagManagerGpuFrame()
    {
        if (!settings.pixelChecks || gpuRenderer == null || !gpuRenderer.Ready) return;

        int submittedNow = manager != null ? manager.SubmitCount : 0;
        if (submittedNow <= 0) return;                 // 尸体档没有活体记录，不能沿用上一档的可见数

        gpuDiagFrame++;
        bool head = gpuDiagFrame <= settings.pixelDiagFrames;
        if (!head && gpuDiagFrame % 60 != 0) return;          // 头几帧 + 之后每 60 帧一次

        // ⚠ 渲染器**还没提交过**时，`_visibleCount` 里是未初始化显存（实测读出来 0xCDCDCDCD = -842150451、
        //   以及 809512960 这类垃圾）。注意判据不能用"管理器本帧的提交条数"：管理器在它自己的 Update 里
        //   就把 recordCount 写好了，而**提交发生在更晚的 LateUpdate**（本协程跑在两者之间）⇒ 必须看
        //   渲染器自己"上一次提交了多少条"。
        if (gpuRenderer.LastSubmittedCount <= 0) return;

        string state = gpuRenderer.DescribeFrameState();      // 同步回读（开发期）
        int visible = gpuRenderer.LastVisibleCount;

        // 可见数永远 ≤ 本帧提交条数（剔除只会减少）；越界 = 读到了垃圾，直接丢
        if (visible < 0 || visible > gpuRenderer.LastSubmittedCount) return;

        if (visible < gpuDiagMinVisible) gpuDiagMinVisible = visible;
        if (visible > gpuDiagMaxVisible) gpuDiagMaxVisible = visible;
        if (visible == 0) gpuDiagZeroFrames++;

        // 只在头几帧打一行（异常时也打：可见数变了说明剔除在抖），其余帧静默 —— 读数进汇总，不刷屏
        bool changed = visible != gpuDiagLastVisible;
        gpuDiagLastVisible = visible;
        if (!head && !changed) return;
        if (gpuDiagLines++ >= GpuDiagMaxLines) return;

        if (head)
            if (enableLogs) Debug.Log($"[Benchmark·GPU 绘制] 回读：{state}　管理器本帧提交 {submittedNow} 条", this);
    }

    // ══════════════════════════════════════════════════════════
    //  ③ GPU 绘制 · 管理器实际路径（唯一的那条路）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// 500 存活单位导航专项：走 EnemyManager 的正式 AI→导航→代理积分→GPU 提交链路。
    /// 采样期间导航与 AI 只保留内存计时，不启用文件日志、逐单位日志或控制台决策日志。
    /// </summary>
    IEnumerator RunNavigationCpuTest()
    {
        if (manager == null || navigationController == null)
        {
            if (enableLogs)
                Debug.LogWarning(
                    "[Benchmark·导航 CPU] 未接 EnemyManager / EnemyNavigationController，跳过。",
                    this);
            yield break;
        }

        BeginNavigationCpuCapture();
        BeginProgress("导航 CPU 1/6 · 清理场上已有活体");
        yield return ClearExistingLiveForBenchmark();
        if (corpseManager != null)
        {
            corpseManager.ClearAllForBenchmark();
            yield return null;
        }
        if (navigationController != null)
            navigationController.ResetGroundingDiagnostics();

        int requestedUnits = Mathf.Max(1, settings.navigationUnitCount);
        navigationRequestedUnits = requestedUnits;
        var alive = new List<EnemyProxy>(requestedUnits);
        BeginProgress($"导航 CPU 2/6 · 生成单位（请求 {requestedUnits}）");
        SpawnLiveUnits(requestedUnits, alive);
        currentUnits = alive.Count;
        if (currentUnits != requestedUnits)
        {
            Debug.LogError(
                "[Benchmark·导航 CPU] 高度场可用出生点为 " +
                $"{navigationSpawnResolved}，请求 {requestedUnits}，" +
                $"实际生成 {currentUnits}。请扩大相机覆盖区、减小 unitSpacing " +
                "或检查可移动高度场面。",
                this);
        }

        if (enableLogs)
            Debug.Log(
                "[Benchmark·导航 CPU] 正式 EnemyManager 链路：" +
                $"请求 {requestedUnits}，实际存活 {currentUnits}；" +
                $"预热 {settings.navigationWarmupSeconds}s + " +
                $"采样 {settings.navigationSampleSeconds}s。采样期间不写导航日志。",
                this);

        BeginProgress(
            $"导航 CPU 3/6 · 预热（单位 {currentUnits}/{requestedUnits}，{settings.navigationWarmupSeconds:F1}s）",
            settings.navigationWarmupSeconds);
        yield return Warmup(settings.navigationWarmupSeconds);
        ResetMetrics();
        BeginProgress(
            $"导航 CPU 4/6 · 正式采样（单位 {currentUnits}/{requestedUnits}，{settings.navigationSampleSeconds:F1}s）",
            settings.navigationSampleSeconds);
        sampling = true;
        yield return Sample(settings.navigationSampleSeconds);
        sampling = false;
        navigationBelowSurfaceRecoveries =
            navigationController.BelowSurfaceRecoveryCount;
        navigationSnapSupports =
            navigationController.SnapSupportCount;
        navigationNoSupportFalls =
            navigationController.NoSupportFallCount;
        BeginProgress("导航 CPU 5/6 · 记录样本并回收单位");
        RecordRound(currentUnits, "NAV:" + currentUnits);

        for (int i = 0; i < alive.Count; i++)
            manager.Kill(alive[i]);
        if (alive.Count > 0)
        {
            yield return null;
            yield return null;
        }

        currentUnits = 0;
        EndNavigationCpuCapture();
        BeginProgress("导航 CPU 6/6 · 准备写出结果");
    }

    IEnumerator ClearExistingLiveForBenchmark()
    {
        var existing = new List<EnemyProxy>(manager.ActiveCount);
        ArraySegment<EnemyProxy> active = manager.ActiveAgents;
        for (int i = 0; i < active.Count; i++)
        {
            EnemyProxy proxy = active[i];
            if (proxy != null)
                existing.Add(proxy);
        }

        for (int i = 0; i < existing.Count; i++)
            manager.Kill(existing[i]);
        if (existing.Count > 0)
        {
            yield return null;
            yield return null;
        }

        int guard = 0;
        while (manager.ActiveCount > 0 && guard++ < 12)
            yield return null;
    }

    void BeginNavigationCpuCapture()
    {
        savedBenchmarkLogs = enableLogs;
        enableLogs = false;
        savedIgnoreAIInputs = manager.IgnoreAIInputs;
        savedIgnoreNavigationInputs = manager.IgnoreNavigationInputs;
        savedNavigationPipelineEnabled = manager.NavigationPipelineEnabled;
        savedSuspendGpuSubmit = manager.SuspendGpuSubmit;

        manager.IgnoreAIInputs = false;
        manager.IgnoreNavigationInputs = false;
        manager.NavigationPipelineEnabled = true;
        manager.SuspendGpuSubmit = false;

        if (navigationController != null)
        {
            savedNavigationFileLogging = navigationController.FileLoggingEnabled;
            restoreNavigationFileLoggingAfterResults = true;
            savedNavigationUnitEvents = navigationController.UnitEventLoggingEnabled;
            savedNavigationUnitDetails = navigationController.UnitDetailLoggingEnabled;
            savedNavigationSourceStall = navigationController.SourceStallSignalEnabled;
            navigationController.FileLoggingEnabled = false;
            navigationController.UnitEventLoggingEnabled = false;
            navigationController.UnitDetailLoggingEnabled = false;
            // Source 停驻牺牲也是实际玩法/坡道链路的一部分，基准观察期间必须保留。
            navigationController.SourceStallSignalEnabled = true;
            navigationController.PerformanceProfilingEnabled = true;
        }
        if (utilityAI != null)
        {
            savedAIDecisionDetails = utilityAI.DecisionDetailsLoggingEnabled;
            utilityAI.DecisionDetailsLoggingEnabled = false;
            utilityAI.PerformanceProfilingEnabled = true;
        }

        savedActiveSpawners = FindObjectsOfType<EnemySpawner>(true);
        if (savedActiveSpawners != null)
        {
            savedSpawnerEnabled =
                new bool[savedActiveSpawners.Length];
            for (int i = 0; i < savedActiveSpawners.Length; i++)
            {
                EnemySpawner spawner = savedActiveSpawners[i];
                if (spawner == null)
                    continue;
                savedSpawnerEnabled[i] = spawner.enabled;
                spawner.enabled = false;
            }
        }

        // benchmark 采样阶段只保留内存指标，立刻关闭并刷新已有文件 writer。
        EnemyNavigationLog.Configure(false, false, this);
    }

    void EndNavigationCpuCapture()
    {
        if (navigationController != null)
        {
            navigationController.PerformanceProfilingEnabled = false;
            navigationController.UnitEventLoggingEnabled = savedNavigationUnitEvents;
            navigationController.UnitDetailLoggingEnabled = savedNavigationUnitDetails;
            navigationController.SourceStallSignalEnabled =
                savedNavigationSourceStall;
        }
        if (utilityAI != null)
        {
            utilityAI.PerformanceProfilingEnabled = false;
            utilityAI.DecisionDetailsLoggingEnabled = savedAIDecisionDetails;
        }

        manager.IgnoreAIInputs = savedIgnoreAIInputs;
        manager.IgnoreNavigationInputs = savedIgnoreNavigationInputs;
        manager.NavigationPipelineEnabled = savedNavigationPipelineEnabled;
        manager.SuspendGpuSubmit = savedSuspendGpuSubmit;
        enableLogs = savedBenchmarkLogs;

        if (savedActiveSpawners != null)
        {
            for (int i = 0; i < savedActiveSpawners.Length; i++)
            {
                if (savedActiveSpawners[i] != null)
                    savedActiveSpawners[i].enabled =
                        savedSpawnerEnabled[i];
            }
            savedActiveSpawners = null;
            savedSpawnerEnabled = null;
        }
    }

    void RestoreNavigationFileLoggingAfterResults()
    {
        if (!restoreNavigationFileLoggingAfterResults ||
            navigationController == null)
            return;
        navigationController.FileLoggingEnabled =
            savedNavigationFileLogging;
        restoreNavigationFileLoggingAfterResults = false;
    }

    IEnumerator RunManagerGpuSweep()
    {
        // ③ 的档位循环：单位档、尸体档、单位+尸体混合档。**只走管理器**：
        // 生成、提交、回收全是它的活，基准只记录读数。
        // 对比项：先跑一遍 0 档底座（一个单位都不生成）—— 汇总里的"净成本"就是拿它减出来的
        if (settings.compareWithFloor)
            yield return RunManagerGpu(0, 0, "MANAGER:0",
                settings.managerGpuWarmupSeconds, settings.managerGpuSampleSeconds);

        var counts = (settings.managerGpuCounts != null && settings.managerGpuCounts.Length > 0)
            ? settings.managerGpuCounts
            : new[] { 500 };

        foreach (int c in counts)
        {
            int units = Mathf.Clamp(c, 0, 500);
            yield return RunManagerGpu(units, 0, "MANAGER:" + units,
                settings.managerGpuWarmupSeconds, settings.managerGpuSampleSeconds);
        }

        if (settings.runCorpseOnlyScenario && settings.corpseOnlyCount > 0)
        {
            int corpses = Mathf.Max(0, settings.corpseOnlyCount);
            yield return RunManagerGpu(0, corpses, "MANAGER:CORPSE:" + corpses,
                settings.managerGpuWarmupSeconds, settings.managerGpuSampleSeconds);
        }

        if (settings.runMixedCorpseScenario &&
            (settings.mixedUnitCount > 0 || settings.mixedCorpseCount > 0))
        {
            int units = Mathf.Clamp(settings.mixedUnitCount, 0, 500);
            int corpses = Mathf.Max(0, settings.mixedCorpseCount);
            yield return RunManagerGpu(units, corpses, "MANAGER:MIX:" + units + "+" + corpses,
                settings.managerGpuWarmupSeconds, settings.managerGpuSampleSeconds);
        }
    }

    /// <summary>
    /// **走 `EnemyManager` 的 GPU 绘制**：生成、档位仲裁、写提交缓冲、派发、间接绘制**全由管理器做**；
    /// 基准只记录读数（帧时间 / PlayerLoop / GPU 帧时间 / 各 marker / 渲染器的只读回读 / 一张截图）。
    /// <para>基准**没有任何**"建记录、调提交器、改渲染器开关"的代码 —— 这是刻意的：绘制的口径只能有一条。</para>
    /// </summary>
    IEnumerator RunManagerGpu(int units, int corpses, string label, float warmupSeconds, float sampleSeconds)
    {
        if (manager == null)
        {
            if (enableLogs) Debug.LogWarning("[Benchmark·GPU 绘制] 没接 EnemyManager（菜单 ① 会自动接）⇒ 跳过这一档。", this);
            yield break;
        }
        if (corpses > 0 && corpseManager == null)
        {
            if (enableLogs) Debug.LogWarning("[Benchmark·GPU 绘制] 没接 CorpseManager ⇒ 跳过尸体压力档 " + label + "。", this);
            yield break;
        }

        // 每一轮从干净状态开始：上一轮的单位已由管理器回收，尸体只由尸体管理器持有。
        if (corpseManager != null)
        {
            corpseManager.ClearAllForBenchmark();
            yield return null;
        }
        managerGpuPixelDiff = -1;

        // 先拍一张"还没有这批单位"的对照（零开关、纯观察）：生成后再拍一张，两张之差就是那批单位的像素
        yield return CaptureManagerGpuShot("生成前");

        // 先通过真实的 Spawn→Kill 链路生成尸体；尸体侧再从 EnemyManager 的交接点接管。
        if (corpses > 0)
            yield return SpawnCorpseSeed(corpses);

        // 再生成保留在场上的活体单位。单位/尸体都用同一套视锥撒点。
        var alive = new List<EnemyProxy>(Mathf.Max(1, units));
        if (units > 0)
        {
            SpawnLiveUnits(units, alive);
        }

        ResetGpuDiag();
        managerGpuActive = true;
        // 打开提交器自带的分段计时（**测量用，不改变画什么**；关掉时每段只有一次 bool 判断）
        if (gpuRenderer != null) { gpuRenderer.Profile.Enabled = true; gpuRenderer.Profile.Reset(); }

        var stats0 = manager.GetStats();
        int corpseCount0 = corpseManager != null ? corpseManager.CorpseCount : 0;
        if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 管理器实际路径 @" + label +
                  "：单位 " + alive.Count + " / 尸体 " + corpseCount0 +
                  " 个（档位仲裁 / 记录由管理器在**它的下一帧**完成，所以此刻统计还是 " +
                  stats0.TierACount + "/" + stats0.SubmitCount + "；采样结束时再报真实值），" +
                  "预热 " + warmupSeconds + "s + 采样 " + sampleSeconds + "s。" +
                  "**生成与提交全由管理器做，基准只记录读数**。", this);

        BeginProgress($"GPU 绘制（管理器）· {label} · 预热 {warmupSeconds:F1}s",
                      warmupSeconds);
        yield return Warmup(warmupSeconds);

        ResetMetrics();
        if (gpuRenderer != null) gpuRenderer.Profile.Reset();   // 分段只统计采样窗口
        BeginProgress($"GPU 绘制（管理器）· {label} · 采样 {sampleSeconds:F1}s",
                      sampleSeconds);
        sampling = true;
        yield return Sample(sampleSeconds);
        sampling = false;
        RecordRound(units, label, corpseManager != null ? corpseManager.CorpseCount : 0);

        managerGpuActive = false;
        var snap = manager.GetStats();
        _tierStatsByRound[label] = (snap.TierACount, snap.SubmitCount, manager.ActiveCount);

        var stats = manager.GetStats();
        var r = results[results.Count - 1];
        if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] " + label + "（单位 " + units + " / 尸体 " + r.Corpses +
                  "；档 A " + stats.TierACount + " / 档 B " + stats.SubmitCount +
                  "）→ 帧时间 " + StatOf(r, "FrameDelta").Mean.ToString("F2") + " ms（" +
                  (1000.0 / Mathf.Max(0.0001f, (float)StatOf(r, "FrameDelta").Mean)).ToString("F0") + " fps）、" +
                  "PlayerLoop " + StatOf(r, "PlayerLoop").Mean.ToString("F2") +
                  " ms、GPU " + StatOf(r, "GpuFrame").Mean.ToString("F2") +
                  " ms、GfxWait " + StatOf(r, "GfxWait").Mean.ToString("F2") +
                  " ms、DrawCalls " + StatOf(r, "DrawCalls(US)").Mean.ToString("F0") +
                  (spatialHash != null
                      ? "、SpatialHash " + StatOf(r, "SpatialHash").Mean.ToString("F3") + " ms"
                      : "、SpatialHash 未接线") +
                  "、可见数回读 min=" + (gpuDiagMinVisible == int.MaxValue ? -1 : gpuDiagMinVisible) +
                  " max=" + gpuDiagMaxVisible + "（" + gpuDiagFrame + " 帧）" +
                  GpuFrameSanityNote(r), this);

        yield return VerifyManagerGpuPixels(units, r.Corpses);
        r.PixelVsBaseline = managerGpuPixelDiff;

        // 收尾：活体走管理器死亡接口；尸体由尸体管理器显式清掉，供下一档复用同一份 GPU 资源。
        for (int i = 0; i < alive.Count; i++) manager.Kill(alive[i]);
        if (alive.Count > 0)
        {
            yield return null;
            yield return null;
        }
        if (corpseManager != null)
        {
            corpseManager.ClearAllForBenchmark();
            yield return null;
        }
        if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 已清理 " + alive.Count + " 个活体 / " + r.Corpses + " 具尸体。", this);
    }

    void SpawnLiveUnits(int units, List<EnemyProxy> alive)
    {
        spawnPositions.Clear();
        BuildSpawnPositions(units);
        for (int i = 0; i < spawnPositions.Count && alive.Count < units; i++)
        {
            float yaw = settings.randomizeFacing ? (i * 137.508f) % 360f : 0f;
            var proxy = manager.Spawn(spawnPositions[i], yaw);
            if (proxy != null) alive.Add(proxy);
        }
    }

    IEnumerator SpawnCorpseSeed(int count)
    {
        spawnPositions.Clear();
        BuildSpawnPositions(count);
        var seed = new List<EnemyProxy>(count);
        for (int i = 0; i < spawnPositions.Count && seed.Count < count; i++)
        {
            float yaw = settings.randomizeFacing ? (i * 137.508f) % 360f : 0f;
            var proxy = manager.Spawn(spawnPositions[i], yaw);
            if (proxy != null) seed.Add(proxy);
        }

        for (int i = 0; i < seed.Count; i++)
            manager.Kill(seed[i]);

        // 让 EnemyManager.Update 统一交割；CorpseManager 的 TakeCorpse 再建代理。
        yield return null;
        int guard = 0;
        while (corpseManager.CorpseCount < count && guard++ < 12)
            yield return null;

        if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 尸体种子：请求 " + count +
                  "，已交接 " + corpseManager.CorpseCount +
                  "（Dying " + corpseManager.DyingCount + " / Pool " + corpseManager.PoolCount + "）。", this);
    }

    /// <summary>
    /// GPU 帧时间的可靠性提示：这台机器上 `FrameTimingManager.gpuFrameTime` 经常给 0、或明显低于
    /// `GfxWait`。**两者矛盾时不要拿 `GfxWait` 顶替 GPU 时间** —— `GfxWait` 是"CPU 等 GPU 的时间"
    /// （属于 **CPU 的余量**），GPU 侧要用**档位差**（500 档 − 0 档底座）或 Profiler 的 GPU 模块 / Nsight。
    /// </summary>
    static string GpuFrameSanityNote(RoundResult r)
    {
        double gpu = StatOf(r, "GpuFrame").Mean;
        double wait = StatOf(r, "GfxWait").Mean;
        if (wait <= 0.0001) return "";
        if (gpu <= 0.0001) return "　← ⚠ GPU 帧时间读数为 0（FrameTiming 没取到）⇒ GPU 侧改用档位差 / Profiler 的 GPU 模块";
        if (gpu < wait * 0.5)
            return "　← ⚠ GPU 帧时间 " + gpu.ToString("F2") + " 明显低于 GfxWait " + wait.ToString("F2") +
                   " ⇒ 该读数不可信，GPU 侧改用档位差 / Profiler 的 GPU 模块";
        return "";
    }

    /// <summary>拍一张截图（抓图期间屏蔽 HUD；不改任何开关）。</summary>
    IEnumerator CaptureManagerGpuShot(string tag)
    {
        if (!settings.pixelChecks) yield break;

        suppressHud = true;
        yield return null;
        yield return endOfFrame;
        Color32[] shot = GrabScreen(4);
        suppressHud = false;

        if (shot == null)
        {
            if (enableLogs) Debug.LogWarning("[Benchmark·GPU 绘制] 截图失败（" + tag + "）⇒ 跳过像素读数。", this);
            yield break;
        }

        if (tag == "生成前")
        {
            _managerGpuBaseline = shot;
            if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 已拍对照（生成前）：亮像素 " +
                      (LitRatio(shot) * 100).ToString("F2") + "%、变化度 " +
                      (VarietyRatio(shot) * 100).ToString("F2") + "%", this);
        }
        else
        {
            _managerGpuShot = shot;
        }
    }

    /// <summary>
    /// 像素读数（**只拍不改**）：生成前 / 生成后 两张截图之差 = 这批单位占的像素。
    /// <para>不动任何开关（不停提交、不改投影）：生成前那一张天然就是"什么都不画"的参照。</para>
    /// </summary>
    IEnumerator VerifyManagerGpuPixels(int units, int corpses)
    {
        if (!settings.pixelChecks) yield break;

        yield return CaptureManagerGpuShot("生成后");
        if (_managerGpuShot == null) yield break;

        double lit = LitRatio(_managerGpuShot);
        double variety = VarietyRatio(_managerGpuShot);
        double vsBaseline = _managerGpuBaseline != null ? DiffRatio(_managerGpuBaseline, _managerGpuShot) : -1;
        managerGpuPixelDiff = vsBaseline;

        int total = units + corpses;
        if (total <= 0)
        {
            if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 像素读数（0 档 = 底座，没有单位/尸体）：亮像素 " + (lit * 100).ToString("F2") +
                      "%、变化度 " + (variety * 100).ToString("F2") + "%（本档只用来当减法的基准）", this);
            yield break;
        }

        string subject = corpses > 0
            ? units + " 个单位 + " + corpses + " 具尸体"
            : units + " 个单位";
        if (enableLogs) Debug.Log("[Benchmark·GPU 绘制] 像素读数（" + subject + "）：亮像素 " + (lit * 100).ToString("F2") +
                  "%、画面变化度 " + (variety * 100).ToString("F2") + "%" +
                  (vsBaseline >= 0
                      ? "、**与「生成前」的差异 " + (vsBaseline * 100).ToString("F2") + "%**"
                      : "") +
                  (vsBaseline > 0.02
                      ? "　⇒ 管理器这条链路确实把这批单位画在屏幕上 ✓"
                      : (vsBaseline >= 0 ? "　⇒ ⚠ 与「生成前」几乎一样：这批单位没进画面" : "")), this);
    }


    // ── 像素级验证：截图抽样对比（回答"屏幕上到底有没有、有多少、有没有影子"）──

    /// <summary>抓一张 Game View 的截图并抽样（每 <paramref name="stride"/> 像素取一个）。返回 null = 抓不到。</summary>
    Color32[] GrabScreen(int stride)
    {
        Texture2D tex = ScreenCapture.CaptureScreenshotAsTexture();
        if (tex == null) return null;

        int w = Mathf.Max(1, tex.width / stride);
        int h = Mathf.Max(1, tex.height / stride);
        var src = tex.GetPixels32();
        var dst = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            int sy = y * stride;
            for (int x = 0; x < w; x++) dst[y * w + x] = src[sy * tex.width + x * stride];
        }
        _shotW = w;
        _shotH = h;
        Destroy(tex);
        return dst;
    }

    /// <summary>亮像素占比（luma &gt; 0.12）：0 = 全黑/纯背景，越大说明画面上有东西。</summary>
    static double LitRatio(Color32[] px)
    {
        if (px == null || px.Length == 0) return -1;
        int lit = 0;
        for (int i = 0; i < px.Length; i++)
        {
            float luma = (0.299f * px[i].r + 0.587f * px[i].g + 0.114f * px[i].b) / 255f;
            if (luma > 0.12f) lit++;
        }
        return (double)lit / px.Length;
    }

    /// <summary>
    /// 画面"变化度"：与左上角像素差 &gt; 24 的像素占比。
    /// <para>**判据用**：≈0 说明整张图是均匀色块（纯背景 or 抓拍到的根本不是画面）—— 先看这个再看别的。</para>
    /// </summary>
    static double VarietyRatio(Color32[] px)
    {
        if (px == null || px.Length == 0) return -1;
        Color32 c0 = px[0];
        int n = 0;
        for (int i = 0; i < px.Length; i++)
        {
            int d = Mathf.Abs(px[i].r - c0.r) + Mathf.Abs(px[i].g - c0.g) + Mathf.Abs(px[i].b - c0.b);
            if (d > 24) n++;
        }
        return (double)n / px.Length;
    }

    /// <summary>两张截图的"明显不同"像素占比（单像素差 &gt; 8/255 才算）。</summary>
    static double DiffRatio(Color32[] a, Color32[] b)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return -1;
        int diff = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b);
            if (d > 24) diff++;               // 24/765 ≈ 8/255 的通道均差
        }
        return (double)diff / a.Length;
    }

    /// <summary>
    /// ② 剥离档的像素读数：本档一张抽样截图，与 <c>Full</c> / <c>Neither</c> 比。
    /// <para>这四档全是**常驻开关**（SMR / Animator 的 enabled），所以抓图时机没有讲究；
    /// 抓图期间屏蔽 HUD（否则档位文字本身会进截图，造成 0.0x% 的假差异）。</para>
    /// </summary>
    IEnumerator VerifyGpuPixels(Ablation mode, int units)
    {
        if (!settings.pixelChecks) yield break;

        suppressHud = true;
        yield return endOfFrame;                     // 等这一帧真的画完

        Color32[] shot = GrabScreen(4);
        if (shot == null)
        {
            suppressHud = false;
            if (enableLogs) Debug.LogWarning("[Benchmark·像素验证] 截图失败（ScreenCapture 返回 null）⇒ 跳过本档。", this);
            yield break;
        }

        double lit = LitRatio(shot);
        double variety = VarietyRatio(shot);
        double vsFull = _shots[(int)Ablation.Full] != null ? DiffRatio(_shots[(int)Ablation.Full], shot) : -1;
        double vsNeither = _shots[(int)Ablation.Neither] != null ? DiffRatio(_shots[(int)Ablation.Neither], shot) : -1;

        _shots[(int)mode] = shot;
        _shotLit[(int)mode] = lit;
        _shotVariety[(int)mode] = variety;

        suppressHud = false;
        if (enableLogs) Debug.Log("[Benchmark·像素验证] " + mode + " @ " + units + "：亮像素 " + (lit * 100).ToString("F2") +
                  "%、画面变化度 " + (variety * 100).ToString("F2") + "%" +
                  (vsFull >= 0 ? "、与 Full 的差异 " + (vsFull * 100).ToString("F2") + "%" : "") +
                  (vsNeither >= 0 ? "、与 Neither 的差异 " + (vsNeither * 100).ToString("F2") + "%" : ""), this);
    }

    /// <summary>
    /// 像素验证表：每档一张抽样截图 → 亮像素占比 / 画面变化度 / 与 Full、与 Neither 的差异。
    /// <para>**这张表自己就能验证自己**：<c>Full</c>（SMR 画 500 个）与 <c>NoSkinnedMesh</c>（不画）互为对照 ——
    /// 这两档必须差很多，否则说明抓拍到的不是游戏画面（比如抓到了编辑器窗口：整张图均匀、变化度 ≈ 0），
    /// 那么这一轮的像素结论都不作数。</para>
    /// </summary>
    void AppendPixelTable(StringBuilder sb, List<RoundResult> abls)
    {
        if (_shots[(int)Ablation.Full] == null) return;      // 没拍到（开关关了 / 抓拍失败）

        sb.AppendLine();
        sb.AppendLine("    像素验证（每档抽样截图；变化度 ≈0 = 均匀图，说明抓拍可疑）：");
        sb.AppendLine("      档                    亮像素%   变化度%   与Full差%  与Neither差%");
        for (int i = 0; i < abls.Count && i < 6; i++)
        {
            int m = (int)System.Enum.Parse(typeof(Ablation), abls[i].Label.Substring(4));
            if (_shots[m] == null) continue;
            double vsFull = DiffRatio(_shots[(int)Ablation.Full], _shots[m]);
            double vsNeither = DiffRatio(_shots[(int)Ablation.Neither], _shots[m]);
            sb.AppendFormat("      {0,-20} {1,8:F2} {2,9:F2} {3,11:F2} {4,13:F2}\n",
                abls[i].Label.Substring(4), _shotLit[m] * 100, _shotVariety[m] * 100,
                vsFull * 100, vsNeither * 100);
        }

        // 自证：SMR 画出来的那档必须与"什么都不画"的档差很多
        double control = DiffRatio(_shots[(int)Ablation.NoSkinnedMesh], _shots[(int)Ablation.Full]);
        sb.AppendLine("      判读：");
        sb.AppendLine(control >= 0.02
            ? "        ✓ 对照档（Full vs NoSkinnedMesh）差异 " + (control * 100).ToString("F2") +
              "% ⇒ 抓拍是好的（SMR 画出来的那批看得见）"
            : "        ✗ 对照档（Full vs NoSkinnedMesh）差异只有 " + (control * 100).ToString("F2") +
              "% ⇒ **抓拍到的不是游戏画面**，本表其余结论不作数");
    }

    void ApplyEnvironment()
    {
        if (!settings.forceUncappedFramerate) return;
        vSyncBefore = QualitySettings.vSyncCount;
        targetFpsBefore = Application.targetFrameRate;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
    }

    void RestoreEnvironment()
    {
        if (!settings.forceUncappedFramerate) return;
        if (vSyncBefore >= 0) QualitySettings.vSyncCount = vSyncBefore;
        if (targetFpsBefore > -100) Application.targetFrameRate = targetFpsBefore;
    }

    #endregion

    #region 投放

    void BuildInstances(int maxUnits)
    {
        spawnPositions.Clear();
        BuildSpawnPositions(maxUnits);

        velocityPhase = new float[maxUnits];
        for (int i = 0; i < maxUnits; i++)
            velocityPhase[i] = UnityEngine.Random.value * 2f;

        for (int i = 0; i < maxUnits; i++)
        {
            var rot = settings.randomizeFacing
                ? Quaternion.Euler(0f, UnityEngine.Random.value * 360f, 0f)
                : Quaternion.identity;

            var go = Instantiate(settings.monsterPrefab, spawnPositions[i], rot, transform);
            go.name = "Monster_" + i;
            go.SetActive(false);

            // Animator：prefab 里那个 Controller 是显式置空的，不兜底的话动画根本不跑
            var animator = go.GetComponentInChildren<Animator>(true);
            if (animator)
            {
                if (!animator.runtimeAnimatorController && settings.fallbackController)
                    animator.runtimeAnimatorController = settings.fallbackController;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;   // 测最坏情况：不做剔除
            }

            instances.Add(go);
            animators.Add(animator);
            ragdolls.Add(go.GetComponent<RagdollBlend>());
            skinnedMeshes.Add(go.GetComponentInChildren<SkinnedMeshRenderer>(true));
        }

        int bound = 0;
        foreach (var s in skinnedMeshes) if (s) bound++;
        if (enableLogs) Debug.Log($"[MonsterBenchmark] 装配完成：{instances.Count} 个实例，其中 {bound} 个带 SkinnedMeshRenderer，" +
                  $"{ragdolls.FindAll(r => r).Count} 个带 RagdollBlend。");

        if (animators.Count > 0 && animators[0] && !animators[0].runtimeAnimatorController)
            if (enableLogs) Debug.LogWarning("[MonsterBenchmark] Animator 没有 Controller 且没配兜底 —— " +
                             "动画不会跑，Animator 与蒙皮成本会严重偏低。", this);
    }

    void ActivateUpTo(int n)
    {
        for (int i = 0; i < instances.Count; i++)
        {
            bool on = i < n;
            if (instances[i].activeSelf != on) instances[i].SetActive(on);
        }
    }

    void DestroyInstances()
    {
        foreach (var go in instances) if (go) Destroy(go);
        instances.Clear();
        ragdolls.Clear();
        animators.Clear();
        skinnedMeshes.Clear();
    }

    /// <summary>
    /// 撒点。候选覆盖整个高度场并优先选择相机视锥内位置；最终位置必须经
    /// ArenaHeightfield 的可移动面校验，不使用物理地面作为出生高度。
    /// </summary>
    void BuildSpawnPositions(int count)
    {
        if (heightfield == null)
            heightfield = FindObjectOfType<ArenaHeightfield>(true);
        if (heightfield == null || !heightfield.IsReady)
        {
            navigationSpawnResolved = 0;
            navigationSpawnCandidates = 0;
            navigationSpawnRejected = 0;
            navigationSpawnDuplicateCells = 0;
            Debug.LogError(
                "[MonsterBenchmark] ArenaHeightfield 未就绪，拒绝使用物理地面撒点。",
                this);
            return;
        }

        var cam = Camera.main;
        float groundY = heightfield.HeightOriginY;
        Bounds area;

        if (settings.fitToCameraView && cam)
            area = HeightfieldPlayableArea(groundY);
        else
        {
            var c = transform.position;
            area = new Bounds(new Vector3(c.x, groundY, c.z),
                              new Vector3(settings.spawnRadius * 2f, 1f, settings.spawnRadius * 2f));
        }

        float side = Mathf.Sqrt(count);
        float cell = Mathf.Max(settings.unitSpacing, Mathf.Sqrt(area.size.x * area.size.z) / side);

        var planes = cam ? GeometryUtility.CalculateFrustumPlanes(cam) : null;
        var candidates = new List<Vector3>(count);

        var snappedVisible = new List<Vector3>(count);
        var snappedFallback = new List<Vector3>(count);
        var usedCells = new HashSet<int>();
        int attempts = 0;
        for (; attempts < 8; attempts++)
        {
            candidates.Clear();
            snappedVisible.Clear();
            snappedFallback.Clear();
            usedCells.Clear();
            navigationSpawnRejected = 0;
            navigationSpawnDuplicateCells = 0;
            ScanGrid(area, cell, groundY, candidates);
            navigationSpawnCandidates = candidates.Count;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (!TryResolveHeightfieldSpawn(
                        candidates[i],
                        usedCells,
                        out Vector3 spawn))
                    continue;

                if (planes == null ||
                    GeometryUtility.TestPlanesAABB(
                        planes,
                        new Bounds(spawn, Vector3.one)))
                    snappedVisible.Add(spawn);
                else
                    snappedFallback.Add(spawn);
            }

            if (snappedVisible.Count >= count) break;
            if (cell <= settings.unitSpacing * 1.01f) break;
            cell = Mathf.Max(
                settings.unitSpacing, cell * 0.78f);
        }

        navigationSpawnResolved =
            snappedVisible.Count + snappedFallback.Count;
        if (snappedVisible.Count >= count)
        {
            for (int i = 0; i < count; i++)
                spawnPositions.Add(
                    snappedVisible[
                        (int)((long)i * snappedVisible.Count / count)]);
        }
        else
        {
            if (enableLogs) Debug.LogWarning($"[MonsterBenchmark] 高度场视锥内只放得下 {snappedVisible.Count} 个（需要 {count} 个），" +
                             $"已用视锥外的位置补齐 —— 想全部可见就抬高/拉远主相机，或调小 unitSpacing。" +
                             $"视锥外那部分不在画面上，渲染类数字会偏低。", this);
            spawnPositions.AddRange(snappedVisible);
            for (int i = 0;
                 i < snappedFallback.Count &&
                 spawnPositions.Count < count;
                 i++)
                spawnPositions.Add(snappedFallback[i]);
        }

        if (enableLogs)
            Debug.Log(
                $"[MonsterBenchmark] 高度场撒点：区域 {area.size.x:F0} × " +
                $"{area.size.z:F0} 单位，格距 {cell:F2}（加密 {attempts} 次），" +
                $"候选 {navigationSpawnCandidates}，可用 {navigationSpawnResolved} 点（视锥内 {snappedVisible.Count} / " +
                $"外 {snappedFallback.Count}），拒绝 {navigationSpawnRejected}，" +
                $"重复格 {navigationSpawnDuplicateCells}。");
    }

    Bounds HeightfieldPlayableArea(float groundY)
    {
        HeightfieldGeometry geometry = heightfield.Geometry;
        Vector2 origin = heightfield.OriginXZ;
        float spacing = heightfield.CellSpacing;
        float rowPitch = heightfield.RowPitch;
        float width = Mathf.Max(
            spacing,
            geometry.playableColumns * spacing);
        float depth = Mathf.Max(
            rowPitch,
            geometry.playableRows * rowPitch);
        var area = new Bounds(
            new Vector3(
                origin.x + (width - spacing) * 0.5f,
                groundY,
                origin.y + (depth - rowPitch) * 0.5f),
            new Vector3(width, 1f, depth));
        return area;
    }

    /// <summary>
    /// 物理射线只用于判断多层高度场里应选哪一层；最终 cell、可移动性和世界位置
    /// 全部来自 ArenaHeightfield。
    /// </summary>
    bool TryResolveHeightfieldSpawn(
        Vector3 candidate,
        HashSet<int> usedCells,
        out Vector3 spawn)
    {
        spawn = default;
        float topY =
            heightfield.HeightOriginY +
            SceneNavData.MaxFixedHeight * heightfield.HeightStep;
        float probeY = topY;
        var rayOrigin = new Vector3(
            candidate.x, topY + 1f, candidate.z);
        if (Physics.Raycast(
                rayOrigin,
                Vector3.down,
                out RaycastHit hit,
                Mathf.Max(1f, topY - heightfield.HeightOriginY + 2f),
                ~0,
                QueryTriggerInteraction.Ignore))
        {
            probeY = hit.point.y;
        }

        float surfaceY = heightfield.SampleHeight(
            candidate.x,
            probeY + heightfield.HeightStep * 2f,
            candidate.z);
        int cellId = float.IsNaN(surfaceY)
            ? -1
            : heightfield.ResolveCell(
                candidate.x, surfaceY, candidate.z);
        float spawnX = candidate.x;
        float spawnZ = candidate.z;

        if (cellId < 0 ||
            !HeightfieldKernels.MoveableBit(
                heightfield.MoveBits,
                heightfield.MoveBitsByteOffset(0),
                cellId))
        {
            Vector3 query = new Vector3(
                candidate.x,
                float.IsNaN(surfaceY) ? probeY : surfaceY,
                candidate.z);
            if (!heightfield.TrySnapNearest(
                    query,
                    settings.navigationSpawnSnapRadius,
                    0,
                    out cellId,
                    out Vector3 surface))
            {
                navigationSpawnRejected++;
                return false;
            }
            surfaceY = surface.y;
            spawnX = surface.x;
            spawnZ = surface.z;
        }

        if (!usedCells.Add(cellId))
        {
            navigationSpawnDuplicateCells++;
            return false;
        }

        float rootOffset =
            navigationController != null
                ? navigationController.RootHeightOffset
                : 0f;
        spawn = new Vector3(
            spawnX, surfaceY + rootOffset, spawnZ);
        return true;
    }

    /// <summary>在一张抖动网格上撒点，按视锥测试分拣成"可见"与"不可见"两堆。</summary>
    static void ScanGrid(
        Bounds area,
        float cell,
        float groundY,
        List<Vector3> candidates)
    {
        int cols = Mathf.Max(1, Mathf.CeilToInt(area.size.x / cell));
        int rows = Mathf.Max(1, Mathf.CeilToInt(area.size.z / cell));

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var p = new Vector3(
                    area.min.x + (c + 0.5f) * cell + UnityEngine.Random.Range(-0.3f, 0.3f) * cell,
                    groundY,
                    area.min.z + (r + 0.5f) * cell + UnityEngine.Random.Range(-0.3f, 0.3f) * cell);

                candidates.Add(p);
            }
        }
    }

    #endregion

    #region 预热 / 采样 / 受击注入

    IEnumerator Warmup(float seconds)
    {
        float end = Time.realtimeSinceStartup + seconds;
        while (Time.realtimeSinceStartup < end)
        {
            DriveAnimators();
            if (managerGpuActive) DiagManagerGpuFrame();   // ③：只回读，提交由管理器做
            yield return null;
        }
    }

    IEnumerator Sample(float seconds)
    {
        float end = Time.realtimeSinceStartup + seconds;
        float hitInterval = settings.hitsPerSecond > 0f ? 1f / settings.hitsPerSecond : 0f;
        float nextHit = hitInterval > 0f ? Time.realtimeSinceStartup : float.MaxValue;
        lastFrameTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

        while (Time.realtimeSinceStartup < end)
        {
            DriveAnimators();

            // ③：只回读（提交由管理器在 LateUpdate 做）
            if (managerGpuActive) DiagManagerGpuFrame();

            if (hitInterval > 0f && Time.realtimeSinceStartup >= nextHit)
            {
                nextHit = Time.realtimeSinceStartup + hitInterval;
                InjectHit();
            }

            // ★ 自驱动路径的每帧入口：RagdollBlend 不再注册 Unity 生命周期回调 ——
            //   由基准显式推一步（本协程在帧末恢复，动画求值早已发生；这一步的开销本来就在基线里）。
            if (hitInterval > 0f) TickRagdolls();

            yield return endOfFrame;

            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            frameDelta.Samples.Add((long)((nowTs - lastFrameTimestamp) * NsPerTick));
            lastFrameTimestamp = nowTs;
            unityDelta.Samples.Add((long)(Time.unscaledDeltaTime * 1e9));
            FrameTimingManager.CaptureFrameTimings();     // GPU / 渲染线程那两行靠它
            foreach (var m in metrics) m.Capture();

            // ★ 只有真在测布娃娃时才统计并发 —— 否则每帧遍历 500 个单位纯属往基线里掺沙子
            if (hitInterval > 0f)
            {
                ragdollConcurrentSum += CountActiveRagdolls();
                frameCountSinceSample++;
            }
        }
    }

    /// <summary>
    /// 用 velocity 参数把每个单位在 idle ↔ run 之间推来推去。
    /// 全员静止播 idle 的话，BlendTree 采样与蒙皮成本会被严重低估 —— 那是"假基线"。
    /// </summary>
    void DriveAnimators()
    {
        if (!settings.driveLocomotion || string.IsNullOrEmpty(settings.velocityParameter)) return;

        float dt = Time.unscaledDeltaTime;
        float lo = settings.velocityRange.x, hi = settings.velocityRange.y;

        for (int i = 0; i < currentUnits && i < animators.Count; i++)
        {
            var a = animators[i];
            if (!a || !a.isActiveAndEnabled) continue;      // disabled 的会在这里被跳过

            velocityPhase[i] += dt * 0.25f;
            if (velocityPhase[i] > 2f) velocityPhase[i] -= 2f;

            float k = velocityPhase[i] < 1f ? velocityPhase[i] : 2f - velocityPhase[i];
            a.SetFloat(settings.velocityParameter, Mathf.Lerp(lo, hi, k));
        }
    }

    void InjectHit()
    {
        if (currentUnits == 0 || ragdolls.Count == 0) return;
        if (settings.maxRagdollUnits > 0 && CountActiveRagdolls() >= settings.maxRagdollUnits) return;

        var bones = settings.hitBones;
        if (bones == null || bones.Length == 0) return;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int i = UnityEngine.Random.Range(0, Mathf.Min(currentUnits, ragdolls.Count));
            var rb = ragdolls[i];
            // 已在窗口内就换一个：重触发只**续期**（不产生新窗口），打在它身上不增加并发数，
            // 却会把这个单位的窗口拖长 ⇒ 会污染"并发数 = 多少 ms"这条曲线
            if (!rb || rb.IsActive) continue;

            var dir = new Vector3(
                UnityEngine.Random.Range(-1f, 1f),
                UnityEngine.Random.Range(0.3f, 1f),
                UnityEngine.Random.Range(-1f, 1f)).normalized;

            rb.Hit(bones[UnityEngine.Random.Range(0, bones.Length)], dir * settings.hitImpulse, 1f);
            return;
        }
    }

    int CountActiveRagdolls()
    {
        int n = 0;
        for (int i = 0; i < currentUnits && i < ragdolls.Count; i++)
            if (ragdolls[i] && ragdolls[i].IsActive) n++;
        return n;
    }

    /// <summary>
    /// 自驱动路径的每帧推进：<c>RagdollBlend</c> 不再注册 Unity 生命周期回调，由基准显式调。
    /// 只推当前在场的那几个（没窗口的进去就返回，成本可忽略）。
    /// </summary>
    void TickRagdolls()
    {
        for (int i = 0; i < currentUnits && i < ragdolls.Count; i++)
        {
            var r = ragdolls[i];
            if (r) r.TickSelfDriven();
        }
    }

    #endregion

    #region 统计与落盘

    void ResetMetrics()
    {
        frameDelta.Reset();
        unityDelta.Reset();
        foreach (var m in metrics) m.Reset();
        frameCountSinceSample = 0;
        ragdollConcurrentSum = 0;
    }

    void RecordRound(int units, string label, int corpses = 0)
    {
        var r = new RoundResult
        {
            Units = units,
            Corpses = corpses,
            Label = label,
            MetricRefs = metrics.ToArray(),
            Stats = new Stats[metrics.Count + 2],
        };
        for (int i = 0; i < metrics.Count; i++) r.Stats[i] = metrics[i].Summarize();
        r.Stats[metrics.Count] = frameDelta.Summarize();
        r.Stats[metrics.Count + 1] = unityDelta.Summarize();
        r.RagdollConcurrent = frameCountSinceSample > 0 ? ragdollConcurrentSum / frameCountSinceSample : 0;
        results.Add(r);
    }

    Stats FindStat(int units, string label)
    {
        // 只用于 Console 打印，取档位扫描那一轮（剥离那几轮的 Label 带 "ABL:" 前缀）
        string key = units.ToString();
        foreach (var r in results)
        {
            if (r.Units != units || r.Label != key) continue;
            return StatIn(r, label);
        }
        return default;
    }

    static Stats StatOf(RoundResult r, string label) => StatIn(r, label);

    /// <summary>
    /// ★ FrameDelta / UnityDelta 存在 Stats 数组的**尾部**，不在 MetricRefs 里 ——
    /// 统一走这里查，别再在别处对 MetricRefs 手写循环（漏掉它们会让帧时间恒为 0）。
    /// </summary>
    static Stats StatIn(RoundResult r, string label)
    {
        if (label == "FrameDelta") return r.Stats[r.MetricRefs.Length];
        if (label == "UnityDelta") return r.Stats[r.MetricRefs.Length + 1];
        for (int i = 0; i < r.MetricRefs.Length; i++)
            if (r.MetricRefs[i].Name == label) return r.Stats[i];
        return default;
    }

    void WriteResults()
    {
        string root = Path.GetDirectoryName(Application.dataPath);
        string dir = Path.Combine(root, settings.outputFolderName);
        Directory.CreateDirectory(dir);

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string path = Path.Combine(dir, $"monster_bench_{stamp}.csv");

        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(128 * 1024);

        sb.AppendLine("# Monster Unit Benchmark (Phase 0)");
        sb.AppendLine("# time," + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", ci));
        sb.AppendLine("# cpu," + SystemInfo.processorType + " (" + SystemInfo.processorCount + " threads)");
        sb.AppendLine("# gpu," + SystemInfo.graphicsDeviceName);
        sb.AppendLine("# resolution," + Screen.width + "x" + Screen.height);
        sb.AppendLine("# quality," + QualitySettings.names[QualitySettings.GetQualityLevel()]);
        sb.AppendLine("# vsync," + QualitySettings.vSyncCount + ",targetFps," + Application.targetFrameRate);
        sb.AppendLine("# editor," + Application.isEditor);
        sb.AppendLine("# warmup," + settings.warmupSeconds.ToString(ci) + ",sample," + settings.sampleSeconds.ToString(ci));
        sb.AppendLine("# ablationWarmup," + settings.ablationWarmupSeconds.ToString(ci) + ",ablationSample," + settings.ablationSampleSeconds.ToString(ci));
        sb.AppendLine("# hitsPerSecond," + settings.hitsPerSecond.ToString(ci) + ",maxRagdollUnits," + settings.maxRagdollUnits);
        sb.AppendLine("# fitToCameraView," + settings.fitToCameraView + ",spawnedUnits," + instances.Count);
        sb.AppendLine("# 时间类指标单位 ms；Batches/SetPass/DrawCalls/Triangles/Vertices 为**个数**");
        sb.AppendLine("# valid=0 表示该计数器在本版本取不到；resolved 是实际生效的 marker 名");

        // ③ GPU 绘制（管理器实际路径）读数：全部"读出来的"，基准不参与绘制
        var managerRow = results.FindLast(r => r.Label.StartsWith("MANAGER:", StringComparison.Ordinal));
        if (managerRow != null)
        {
            sb.AppendLine("# managerGpu,units=" + managerRow.Units +
                          ",frameDeltaMs=" + StatOf(managerRow, "FrameDelta").Mean.ToString("F3", ci) +
                          ",playerLoopMs=" + StatOf(managerRow, "PlayerLoop").Mean.ToString("F3", ci) +
                          ",gfxWaitMs=" + StatOf(managerRow, "GfxWait").Mean.ToString("F3", ci) +
                          ",gpuFrameMs=" + StatOf(managerRow, "GpuFrame").Mean.ToString("F3", ci) +
                          ",drawCalls=" + StatOf(managerRow, "DrawCalls(US)").Mean.ToString("F0", ci) +
                          ",triangles=" + StatOf(managerRow, "Triangles(US)").Mean.ToString("F0", ci));
            sb.AppendLine("# managerGpuVisible," +
                          (gpuDiagMinVisible == int.MaxValue ? -1 : gpuDiagMinVisible) + "," +
                          gpuDiagMaxVisible + "," + gpuDiagZeroFrames + "," + gpuDiagFrame);
            foreach (var row in results.FindAll(r => r.Label.StartsWith("MANAGER:", StringComparison.Ordinal)))
            {
                sb.AppendLine("# managerScenario," + row.Label +
                              ",units=" + row.Units + ",corpses=" + row.Corpses +
                              ",pixelVsBaseline=" + (row.PixelVsBaseline >= 0
                                  ? row.PixelVsBaseline.ToString("F5", ci)
                                  : "-1"));
            }
            if (_managerGpuShot != null && _managerGpuBaseline != null)
                sb.AppendLine("# managerGpuPixels,lit=" + LitRatio(_managerGpuShot).ToString("F5", ci) +
                              ",vsBaseline(生成前)=" + DiffRatio(_managerGpuBaseline, _managerGpuShot).ToString("F5", ci));
        }

        var navigationRow = results.FindLast(
            r => r.Label.StartsWith("NAV:", StringComparison.Ordinal));
        if (navigationRow != null)
        {
            sb.AppendLine(
                "# navigationCpu,units=" + navigationRow.Units +
                ",requested=" + navigationRequestedUnits +
                ",aiMs=" + StatOf(navigationRow, "AICpu").Mean.ToString("F4", ci) +
                ",navMs=" + StatOf(navigationRow, "NavCpu").Mean.ToString("F4", ci) +
                ",avoidanceMs=" + StatOf(navigationRow, "NavAvoidance").Mean.ToString("F4", ci) +
                ",pathfindingMs=" + StatOf(navigationRow, "PathfindingCpu").Mean.ToString("F4", ci) +
                ",activeMetric=" + StatOf(navigationRow, "NavUnits").Mean.ToString("F1", ci) +
                ",frameMs=" + StatOf(navigationRow, "FrameDelta").Mean.ToString("F4", ci));
            sb.AppendLine(
                "# navigationSpawn,requested=" + navigationRequestedUnits +
                ",actual=" + navigationRow.Units +
                ",candidates=" + navigationSpawnCandidates +
                ",heightfieldResolved=" + navigationSpawnResolved +
                ",rejected=" + navigationSpawnRejected +
                ",duplicateCells=" + navigationSpawnDuplicateCells);
            sb.AppendLine(
                "# navigationGrounding,belowSurfaceRecoveries=" +
                navigationBelowSurfaceRecoveries +
                ",snapSupports=" + navigationSnapSupports +
                ",noSupportFalls=" + navigationNoSupportFalls);
        }
        if (_shots[(int)Ablation.Full] != null)
        {
            sb.AppendLine("# pixelVerify,controlDiff(Full vs NoSMR)=" +
                          DiffRatio(_shots[(int)Ablation.Full], _shots[(int)Ablation.NoSkinnedMesh]).ToString("F5", ci));
        }

        sb.AppendLine();
        sb.AppendLine("# 指标 → marker 解析结果");
        foreach (var m in metrics)
            sb.AppendLine($"#   {m.Name,-16} valid={m.Valid} resolved={m.Resolved} scale={m.Scale.ToString(ci)}");

        // 长表
        sb.AppendLine();
        sb.AppendLine("units,label,metric,valid,mean,median,p95,p99,max,samples");
        foreach (var r in results)
        {
            for (int i = 0; i < r.MetricRefs.Length; i++)
                AppendRow(sb, ci, r, r.MetricRefs[i].Name, r.MetricRefs[i].Valid, r.Stats[i]);

            AppendRow(sb, ci, r, "FrameDelta", true, r.Stats[r.MetricRefs.Length]);
            AppendRow(sb, ci, r, "UnityDelta", true, r.Stats[r.MetricRefs.Length + 1]);

            sb.Append(r.Units).Append(',').Append(r.Label).Append(",ragdoll_concurrent,1,")
              .Append(r.RagdollConcurrent.ToString("F2", ci)).AppendLine(",,,,,");
        }

        // 宽表：时间类
        sb.AppendLine();
        sb.AppendLine("# pivot (mean): units,label," + TimeCols());
        foreach (var r in results)
        {
            sb.Append(r.Units).Append(',').Append(r.Label);
            foreach (var m in r.MetricRefs)
            {
                if (m.Scale != 1e6) continue;
                sb.Append(',').Append(StatOf(r, m.Name).Mean.ToString("F3", ci));
            }
            sb.Append(',').Append(StatOf(r, "FrameDelta").Mean.ToString("F3", ci));
            sb.AppendLine();
        }

        // 宽表：计数类
        sb.AppendLine();
        sb.AppendLine("# pivot (count): units,label," + CountCols());
        foreach (var r in results)
        {
            sb.Append(r.Units).Append(',').Append(r.Label);
            foreach (var m in r.MetricRefs)
            {
                if (m.Scale != 1) continue;
                sb.Append(',').Append(StatOf(r, m.Name).Mean.ToString("F0", ci));
            }
            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString());
        if (enableLogs) Debug.Log($"[MonsterBenchmark] 结果已落盘：{path}");

        LogSummary();
    }

    string TimeCols()
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (var m in metrics)
        {
            if (m.Scale != 1e6) continue;
            if (!first) sb.Append(',');
            sb.Append(m.Name); first = false;
        }
        sb.Append(",FrameDelta");
        return sb.ToString();
    }

    string CountCols()
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (var m in metrics)
        {
            if (m.Scale != 1) continue;
            if (!first) sb.Append(',');
            sb.Append(m.Name); first = false;
        }
        return sb.ToString();
    }

    static void AppendRow(StringBuilder sb, CultureInfo ci, RoundResult r, string name, bool valid, Stats s)
    {
        sb.Append(r.Units).Append(',').Append(r.Label).Append(',').Append(name).Append(',').Append(valid ? 1 : 0).Append(',')
          .Append(s.Mean.ToString("F4", ci)).Append(',')
          .Append(s.Median.ToString("F4", ci)).Append(',')
          .Append(s.P95.ToString("F4", ci)).Append(',')
          .Append(s.P99.ToString("F4", ci)).Append(',')
          .Append(s.Max.ToString("F4", ci)).Append(',')
          .Append(s.Count).AppendLine();
    }

    void LogSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("══ 怪物单位基准测试汇总 ══");

        bool hasUnitRows = results.Exists(r =>
            !r.Label.StartsWith("ABL:", StringComparison.Ordinal) &&
            !r.Label.StartsWith("MANAGER:", StringComparison.Ordinal) &&
            !r.Label.StartsWith("NAV:", StringComparison.Ordinal));

        if (hasUnitRows)
        {
            sb.AppendLine("  [① 档位扫描]");
            sb.AppendLine("    单位  帧时间ms  PlayerLoop  Animator  Physics  蒙皮  Xform   Batches  DrawCalls  Tris    GPUms");
            foreach (var r in results)
            {
                if (r.Label.StartsWith("ABL:", StringComparison.Ordinal)) continue;
                if (r.Label.StartsWith("MANAGER:", StringComparison.Ordinal)) continue;
                if (r.Label.StartsWith("NAV:", StringComparison.Ordinal)) continue;
                sb.AppendFormat("    {0,5} {1,9:F2} {2,10:F2} {3,9:F2} {4,8:F2} {5,6:F2} {6,6:F2} {7,9:F0} {8,10:F0} {9,6:F0} {10,8:F2}\n",
                    r.Units,
                    StatOf(r, "FrameDelta").Mean,
                    StatOf(r, "PlayerLoop").Mean,
                    StatOf(r, "Animators").Mean,
                    StatOf(r, "Physics").Mean,
                    StatOf(r, "Skinning").Mean,
                    StatOf(r, "XformDispatch").Mean,
                    StatOf(r, "Batches(US)").Mean,
                    StatOf(r, "DrawCalls(US)").Mean,
                    StatOf(r, "Triangles(US)").Mean,
                    StatOf(r, "GpuFrame").Mean);
            }
        }

        sb.AppendLine();
        sb.AppendLine("    边际成本（相邻档位差分 ÷ 新增单位数）：");
        RoundResult prev = null;
        foreach (var r in results)
        {
            if (r.Label.StartsWith("ABL:", StringComparison.Ordinal)) continue;
            if (r.Label.StartsWith("MANAGER:", StringComparison.Ordinal)) continue;   // ③ 有自己的小节
            if (r.Label.StartsWith("NAV:", StringComparison.Ordinal)) continue;
            if (prev != null)
            {
                int dn = r.Units - prev.Units;
                if (dn > 0)
                    sb.AppendFormat("      {0,4} → {1,4} (+{2,3})  帧时间 {3,7:F2} µs/个   Animator {4,6:F2}   " +
                                    "draw call {5,6:F2}   三角面 {6,7:F0}\n",
                        prev.Units, r.Units, dn,
                        (StatOf(r, "FrameDelta").Mean - StatOf(prev, "FrameDelta").Mean) * 1000 / dn,
                        (StatOf(r, "Animators").Mean - StatOf(prev, "Animators").Mean) * 1000 / dn,
                        (StatOf(r, "DrawCalls(US)").Mean - StatOf(prev, "DrawCalls(US)").Mean) / dn,
                        (StatOf(r, "Triangles(US)").Mean - StatOf(prev, "Triangles(US)").Mean) / dn);
            }
            prev = r;
        }

        // 剥离实验
        var abls = results.FindAll(r => r.Label.StartsWith("ABL:", StringComparison.Ordinal));
        if (abls.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("  [② 剥离实验]  (@ " + abls[0].Units + " 个单位)");
            sb.AppendLine("    模式              帧时间ms  PlayerLoop  Animator  蒙皮   Batches  DrawCalls   Triangles    GPUms");
            foreach (var r in abls)
                sb.AppendFormat("    {0,-16} {1,9:F2} {2,10:F2} {3,9:F2} {4,6:F2} {5,9:F0} {6,10:F0} {7,12:F0} {8,8:F2}\n",
                    r.Label.Substring(4),
                    StatOf(r, "FrameDelta").Mean,
                    StatOf(r, "PlayerLoop").Mean,
                    StatOf(r, "Animators").Mean,
                    StatOf(r, "Skinning").Mean,
                    StatOf(r, "Batches(US)").Mean,
                    StatOf(r, "DrawCalls(US)").Mean,
                    StatOf(r, "Triangles(US)").Mean,
                    StatOf(r, "GpuFrame").Mean);

            var full = abls.Find(r => r.Label == "ABL:Full");
            var noSmr = abls.Find(r => r.Label == "ABL:NoSkinnedMesh");
            var noAnim = abls.Find(r => r.Label == "ABL:NoAnimator");
            var neither = abls.Find(r => r.Label == "ABL:Neither");
            if (full != null && noSmr != null && noAnim != null && neither != null)
            {
                double f = StatOf(full, "FrameDelta").Mean;
                sb.AppendLine();
                sb.AppendLine("    差额归属：");
                sb.AppendFormat("      完整 {0:F2} ms\n", f);
                sb.AppendFormat("      渲染侧（蒙皮矩阵 + draw call 提交）  −{0,6:F2} ms   ← 关掉 SkinnedMeshRenderer\n",
                    f - StatOf(noSmr, "FrameDelta").Mean);
                sb.AppendFormat("      动画侧（求值 + 骨骼写入）            −{0,6:F2} ms   ← 关掉 Animator\n",
                    f - StatOf(noAnim, "FrameDelta").Mean);
                sb.AppendFormat("      两者合计                            −{0,6:F2} ms\n", f - StatOf(neither, "FrameDelta").Mean);
                sb.AppendFormat("      剩余（单位容器/物理/剔除底座）        {0,6:F2} ms\n", StatOf(neither, "FrameDelta").Mean);
            }

            // ② 的像素验证表（用于"抓拍本身是好的"这条对照）
            AppendPixelTable(sb, abls);
        }

        // ── ③ GPU 绘制 · 管理器实际路径（读数全在这里；基准不参与绘制）──
        var managerGpu = results.FindLast(r => r.Label.StartsWith("MANAGER:", StringComparison.Ordinal));
        if (managerGpu != null)
        {
            double mgMs = StatOf(managerGpu, "FrameDelta").Mean;
            sb.AppendLine();
            sb.AppendLine("  [③ GPU 绘制 · **走 EnemyManager**（生成与提交全由管理器做，基准只记录读数）]");
            sb.AppendLine("    单位 尸体  帧时间ms  PlayerLoop  GfxWait  GPUms  DrawCalls  档A/档B      上屏自证");
            foreach (var row in results.FindAll(r => r.Label.StartsWith("MANAGER:", StringComparison.Ordinal)))
            {
                double rowMs = StatOf(row, "FrameDelta").Mean;
                _tierStatsByRound.TryGetValue(row.Label, out var tier);
                sb.AppendFormat("    {0,4} {1,4} {2,9:F2} {3,10:F2} {4,8:F2} {5,7:F2} {6,9:F0} {7,11} {8,10}",
                    row.Units, row.Corpses, rowMs, StatOf(row, "PlayerLoop").Mean, StatOf(row, "GfxWait").Mean,
                    StatOf(row, "GpuFrame").Mean, StatOf(row, "DrawCalls(US)").Mean,
                    tier.a + "/" + tier.b,
                    (row.PixelVsBaseline >= 0
                        ? (row.PixelVsBaseline * 100).ToString("F2") + "%"
                        : "—"));
                int entities = row.Units + row.Corpses;
                if (entities > 0)
                    sb.AppendFormat("　（{0:F2} µs/实体）", rowMs * 1000 / entities);
                sb.AppendLine();
            }
            sb.AppendLine("    └ 档 A = 离玩家近、由管理器实体化成真 Animator + SMR 的单位；档 B = 留在 GPU 池、由管理器提交绘制的单位。");
            if (spatialHash != null)
            {
                sb.AppendFormat("    空间哈希重建（SpatialHashManager，含快照刷新 + Burst 重建 + 完成等待）：{0:F3} ms/帧（均值）\n",
                    StatOf(managerGpu, "SpatialHash").Mean);
            }

            // 有 0 档（底座）就直接把"怪物模块自身的净成本"减出来
            var floorRow = results.Find(r => r.Label == "MANAGER:0");
            var topRow = results.FindAll(r => r.Label.StartsWith("MANAGER:", StringComparison.Ordinal))
                                .FindLast(r => r.Units > 0 || r.Corpses > 0);
            if (floorRow != null && topRow != null && (topRow.Units + topRow.Corpses) > 0)
            {
                int topEntities = topRow.Units + topRow.Corpses;
                double dF = StatOf(topRow, "FrameDelta").Mean - StatOf(floorRow, "FrameDelta").Mean;
                double dP = StatOf(topRow, "PlayerLoop").Mean - StatOf(floorRow, "PlayerLoop").Mean;
                double dW = StatOf(topRow, "GfxWait").Mean - StatOf(floorRow, "GfxWait").Mean;
                // ★ 两本账分开：CPU 侧看"CPU 占用"（寻路/AI 的预算从这里扣）；
                //   GPU 侧看"GPU 帧时间"（尸体绘制这类加 GPU 负载的从这里扣）
                double topFrame = StatOf(topRow, "FrameDelta").Mean;
                double topWait = StatOf(topRow, "GfxWait").Mean;
                double floorFrame = StatOf(floorRow, "FrameDelta").Mean;
                double floorWait = StatOf(floorRow, "GfxWait").Mean;
                double topCpu = topFrame - topWait;            // 本档 CPU 占用
                double floorCpu = floorFrame - floorWait;      // 底座 CPU 占用
                bool floorCpuBound = floorWait <= 0.05;        // 底座没有等 GPU ⇒ 那一帧是 CPU 受限

                sb.AppendFormat("    ★ 净成本（{0} 实体 − 0 档底座）：帧时间 {1:+0.00;-0.00} ms（{2:F2} µs/实体）、" +
                                "DrawCalls {3:+0;-0}、Triangles {4:+#;-#}（间接绘制不计入 Triangles）\n",
                    topEntities, dF, dF * 1000 / topEntities,
                    StatOf(topRow, "DrawCalls(US)").Mean - StatOf(floorRow, "DrawCalls(US)").Mean,
                    StatOf(topRow, "Triangles(US)").Mean - StatOf(floorRow, "Triangles(US)").Mean);
                sb.AppendFormat("      ├ CPU 侧（**寻路 / AI 的预算从这里扣**）：CPU 占用 = 帧时间 − 等 GPU = " +
                                "{0:F2} ms（底座 {1:F2}）⇒ 怪物模块 CPU 增量 ≈ **{2:+0.00;-0.00} ms**" +
                                "（提交器内 0.05 + 管理器单位逻辑 ≈{3:F2} + 其它）\n",
                    topCpu, floorCpu, topCpu - floorCpu, Mathf.Max(0f, (float)(dP - dW - 0.05)));
                sb.AppendFormat("      └ GPU 侧（**尸体绘制这类加 GPU 负载的从这里扣**）：本档 {0} ⇒ GPU 帧 ≈ **{1:F2} ms**（GPU 是墙，" +
                                "帧时间 ≈ GPU）；底座档 {2} ⇒ 怪物模块 GPU 增量 ≥ **{3:F2} ms**（下界；准确值要用 Profiler 的 GPU 模块 / Nsight）\n",
                    topWait > 0.05 ? "GPU-bound（GfxWait " + topWait.ToString("F2") + "）" : "CPU-bound（GfxWait≈0，GPU 测不到）",
                    topWait > 0.05 ? topFrame : double.NaN,
                    floorCpuBound ? "CPU-bound（等 GPU≈0）⇒ GPU(底座) ≤ " + floorFrame.ToString("F2") : "GfxWait " + floorWait.ToString("F2"),
                    topFrame - floorFrame);      // GPU 增量的下界（底座是 CPU 受限时就是"净成本"本身）
                sb.AppendLine("      ⚠ 别把两本账混起来：`GfxWait` 是 **CPU 等 GPU 的时间（= CPU 的余量）**，" +
                              "不是「GPU 为怪物花的钱」；GPU 侧要用上面的差值 / GPU 模块来量。");
            }

            sb.AppendLine("    提交器内（管理器驱动的那次提交）：" +
                          (gpuRenderer != null ? gpuRenderer.Profile.Describe() : "（没接）"));
            sb.AppendLine("    GPU 侧：FrameTiming 读数 " + StatOf(managerGpu, "GpuFrame").Mean.ToString("F2") +
                          " ms（本机不可信）· CPU 等 GPU（GfxWait）" + StatOf(managerGpu, "GfxWait").Mean.ToString("F2") +
                          " ms" + GpuFrameSanityNote(managerGpu));
            sb.AppendLine("    ★ 两本账别混：**CPU 占用 = 帧时间 − GfxWait**（上面 ├ 那一行），" +
                          "**GPU 侧用档位差给下界**（上面 └ 那一行）或 Profiler 的 GPU 模块；" +
                          "`GfxWait` 大只说明「CPU 还有余量」，不代表「GPU 没花钱」。（Editor 实测，Player 下需复核）");
        }

        var navigationRow = results.FindLast(
            r => r.Label.StartsWith("NAV:", StringComparison.Ordinal));
        if (navigationRow != null)
        {
            double aiMs = StatOf(navigationRow, "AICpu").Mean;
            double navMs = StatOf(navigationRow, "NavCpu").Mean;
            double avoidMs = StatOf(navigationRow, "NavAvoidance").Mean;
            double pathMs = StatOf(navigationRow, "PathfindingCpu").Mean;
            double frameMs = StatOf(navigationRow, "FrameDelta").Mean;
            sb.AppendLine();
            sb.AppendLine("  [导航 CPU 专项 · 正式 EnemyManager 链路]");
            sb.AppendFormat(
                "    单位 {0}  帧时间 {1:F3} ms  AI {2:F3} ms  导航 {3:F3} ms  " +
                "避障 {4:F3} ms  寻路合计 {5:F3} ms（{6:F2} µs/单位）\n",
                navigationRow.Units, frameMs, aiMs, navMs, avoidMs, pathMs,
                navigationRow.Units > 0 ? pathMs * 1000 / navigationRow.Units : 0);
            if (navigationRequestedUnits != navigationRow.Units)
            {
                sb.AppendFormat(
                    "    ⚠ 请求 {0}，实际存活 {1}；请检查 EnemySettings.capacity 与撒点数量。\n",
                    navigationRequestedUnits, navigationRow.Units);
            }
            sb.AppendFormat(
                "    高度场出生点 {0}（拒绝 {1}，重复格 {2}）；" +
                "地面恢复 {3}、吸附支撑 {4}、无支撑下落 {5}。\n",
                navigationSpawnResolved,
                navigationSpawnRejected,
                navigationSpawnDuplicateCells,
                navigationBelowSurfaceRecoveries,
                navigationSnapSupports,
                navigationNoSupportFalls);
            sb.AppendLine(
                "    采样期间只读内存计时；导航文件日志、逐单位日志与 AI 决策日志均关闭。");
        }

        if (enableLogs) Debug.Log(sb.ToString());
    }

    #endregion

    #region HUD

    void OnGUI()
    {
        // 采样窗口内一律不画（避免 GUI 开销污染数据）；抓图期间也不画（HUD 上的档位文字本身会进截图）
        if (!showHud || sampling || suppressHud) return;
        if (!running && phase != "完成") return;

        var style = new GUIStyle(GUI.skin.label)
        {
            fontSize = 14,
            normal = { textColor = Color.white },
        };
        GUI.Box(new Rect(8, 8, 520, 126), GUIContent.none);
        GUI.Label(new Rect(16, 12, 500, 24), "MonsterBenchmark  " + phase, style);
        GUI.Label(new Rect(16, 36, 500, 24), $"当前单位：{currentUnits}", style);

        float elapsed = Mathf.Max(0f, Time.realtimeSinceStartup - phaseStartedAt);
        string progressText;
        float progress01 = 0f;
        if (phaseExpectedDuration > 0.001f)
        {
            progress01 = Mathf.Clamp01(elapsed / phaseExpectedDuration);
            progressText = $"{progress01 * 100f:F0}%  {elapsed:F1}/{phaseExpectedDuration:F1}s" +
                           $"  剩余 {Mathf.Max(0f, phaseExpectedDuration - elapsed):F1}s";
        }
        else
        {
            progressText = $"本阶段已用 {elapsed:F1}s";
        }

        GUI.Label(new Rect(16, 60, 500, 24), progressText, style);
        var bar = new Rect(16, 88, 496, 16);
        GUI.Box(bar, GUIContent.none);
        if (progress01 > 0f)
        {
            Color previous = GUI.color;
            GUI.color = new Color(0.25f, 0.75f, 1f, 1f);
            GUI.DrawTexture(new Rect(bar.x + 1f, bar.y + 1f,
                                     (bar.width - 2f) * progress01, bar.height - 2f),
                            Texture2D.whiteTexture);
            GUI.color = previous;
        }
        GUI.Label(new Rect(16, 106, 500, 24),
                  "采样窗口内隐藏 HUD；阶段切换仍会写入 Console。", style);
    }

    #endregion

    #region 进度

    void BeginProgress(string text, float expectedDuration = 0f)
    {
        phase = text;
        phaseStartedAt = Time.realtimeSinceStartup;
        phaseExpectedDuration = Mathf.Max(0f, expectedDuration);
        if (logProgress)
        {
            string durationText = phaseExpectedDuration > 0.001f
                ? $"（预计 {phaseExpectedDuration:F1}s）"
                : string.Empty;
            Debug.Log("[MonsterBenchmark][进度] " + text + durationText, this);
        }
    }

    void FinishProgress(string text)
    {
        phase = text;
        phaseExpectedDuration = Mathf.Max(0.001f,
            Time.realtimeSinceStartup - phaseStartedAt);
        if (logProgress)
            Debug.Log("[MonsterBenchmark][进度] " + text, this);
    }

    #endregion
}
