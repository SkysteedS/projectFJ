using System.Collections;
using System.Text;
using EnemyCorpse;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;
using UnityEngine.UI;

/// <summary>
/// 单局启动、暂停与结束流程。
/// - 加载期显示半透明渐变遮罩；所有启动资源就绪后按钮才从 Loading 切到 Play。
/// - Play 后恢复玩家相机和输入；ESC 打开暂停页；收到 PlayerDeath 关卡事件时显示结束页。
/// - UI 在 Awake 运行时构建，不依赖预制体或字体资源导入设置。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(-500)]
public sealed class GameFlowController : MonoBehaviour
{
    const int UiLayer = 5;
    const int CanvasSortingOrder = 200;
    const int FinalDefenseFontSize = 32;
    const int PerformanceSampleCapacity = 32768;
    const double PerformanceLowWindowSeconds = 10d;
    const double PerformanceRefreshSeconds = 0.5d;
    static readonly Vector2 FlowButtonSize = new Vector2(300f, 66f);
    static readonly string[] StartupDependencyLabels =
    {
        "高度场 ArenaHeightfield",
        "流场 FlowFieldService",
        "对象池 PoolManager",
        "怪物 GPU 静态数据 MonsterGpuStatic",
        "怪物 GPU 渲染器 MonsterGpuRenderer",
        "尸体静态数据 CorpseStaticAssets",
        "尸体渲染器 CorpseRenderer",
        "尸体槽位 CorpseManager",
        "怪物管理器 EnemyManager",
        "空间哈希 SpatialHashManager",
        "玩家数据 PlayerData",
    };

    [Header("日志")]
    [SerializeField, Tooltip("输出启动依赖的总分结构检查日志；关闭时保留原有汇总日志。")]
    private bool enableLogs = true;

    [Header("相机（俯瞰相机由场景提供）")]
    [SerializeField] private Camera overviewCamera;
    [SerializeField] private Camera playerCamera;
    [SerializeField] private string overviewCameraName = "Overview Camera";

    [Header("启动依赖（留空自动查找）")]
    [SerializeField] private ArenaHeightfield heightfield;
    [SerializeField] private FlowFieldService flowFields;
    [SerializeField] private PoolManager poolManager;
    [SerializeField] private MonsterGpuStatic monsterGpuStatic;
    [SerializeField] private MonsterGpuRenderer monsterGpuRenderer;
    [SerializeField] private CorpseStaticAssets corpseStaticAssets;
    [SerializeField] private CorpseRenderer corpseRenderer;
    [SerializeField] private CorpseManager corpseManager;
    [SerializeField] private EnemyManager enemyManager;
    [SerializeField] private SpatialHashManager spatialHash;
    [SerializeField] private PlayerData playerData;
    [SerializeField] private PlayerStatusHud playerStatusHud;

    [Header("关卡流程")]
    [SerializeField] private LevelFlowController levelFlowController;
    [SerializeField, Tooltip("PLAY 后延迟一帧调用的关卡流程事件 ID。")]
    private string gameStartEventID = "game_start";

    [Header("关卡切换")]
#if UNITY_EDITOR
    [Tooltip("可直接拖入下一关 SceneAsset；会自动写入运行时路径")]
    [SerializeField] private UnityEditor.SceneAsset nextLevelSceneAsset;
#endif

    [Tooltip("运行时场景路径；目标必须加入 Build Settings。留空则胜利页不显示 Next Level")]
    [FormerlySerializedAs("nextLevelSceneName")]
    [SerializeField] private string nextLevelScenePath;

    [Header("表现")]
    [SerializeField] private string startTitle = "WELCOME";
    [SerializeField] private string lostTitle = "YOU LOST";
    [SerializeField] private string winTitle = "LEVEL COMPLETE";
    [SerializeField] private string pauseTitle = "PAUSED";
    [SerializeField] private string pauseSubtitle = "GAME PAUSED";
    [SerializeField] private string subtitle = "SURVIVE THE HORDE";
    [SerializeField] private string winSubtitle = "NEXT ROUTE UNLOCKED";
    [SerializeField] private Color topShade = new Color(0.10f, 0.11f, 0.12f, 0.72f);
    [SerializeField] private Color bottomShade = new Color(0.012f, 0.014f, 0.018f, 0.94f);
    [SerializeField] private Color accentColor = new Color(0.91f, 0.86f, 0.72f, 1f);

    private Canvas canvas;
    private CanvasGroup canvasGroup;
    private RectTransform startGroup;
    private RectTransform endGroup;
    private RectTransform winGroup;
    private RectTransform pauseGroup;
    private Text startTitleText;
    private Text startSubtitleText;
    private Text startButtonLabel;
    private Button startButton;
    private Button exitButton;
    private Button winNextLevelButton;
    private Button winExitButton;
    private Button continueButton;
    private Button pauseExitButton;
    private PlayerInput playerInput;
    private EnemySpawner[] spawners;
    private Text fpsText;
    private Text finalDefenseText;
    private Coroutine finalDefenseRoutine;
    private float finalDefenseRemainingSeconds;
    private int displayedFinalDefenseTenths = int.MinValue;
    private bool finalDefenseActive;
    private readonly long[] performanceSampleTimestamps =
        new long[PerformanceSampleCapacity];
    private readonly float[] performanceFrameTimesMs =
        new float[PerformanceSampleCapacity];
    private readonly float[] performanceSortBuffer =
        new float[PerformanceSampleCapacity];
    private int performanceSampleCount;
    private int performanceSampleWriteIndex;
    private long previousFrameTimestamp;
    private long performanceRefreshStartTimestamp;
    private int performanceRefreshFrameCount;
    private bool loadingReady;
    private bool started;
    private bool paused;
    private bool lost;
    private bool won;
    private bool loadingNextLevel;
    private int pauseInputBlockCount;
    private bool warnedMissingOverview;
    private bool warnedMissingLevelFlow;
    private bool warnedMissingGameStartEvent;
    private bool warnedNoHeightfieldConfiguration;
    private bool warnedNoFlowFieldConfiguration;
    private readonly StringBuilder missingBuilder = new StringBuilder(256);
    private readonly StringBuilder completedDependencyBuilder =
        new StringBuilder(256);
    private readonly StringBuilder blockedDependencyBuilder =
        new StringBuilder(256);
    private readonly StringBuilder skippedDependencyBuilder =
        new StringBuilder(256);
    private readonly bool[] startupDependencyReady =
        new bool[StartupDependencyLabels.Length];
    private readonly bool[] startupDependencyTracked =
        new bool[StartupDependencyLabels.Length];
    private bool hasStartupDependencySnapshot;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void EnsureInGameScene()
    {
        Scene scene = SceneManager.GetActiveScene();
        if (!scene.IsValid() || !string.Equals(scene.name, "GameScene", System.StringComparison.Ordinal))
            return;
        if (FindObjectOfType<GameFlowController>(true) != null) return;

        new GameObject(nameof(GameFlowController)).AddComponent<GameFlowController>();
    }

    private void Awake()
    {
        Time.timeScale = 1f;
        ResolveReferences();
        BuildUi();
        BuildFpsUi();
        ResetPerformanceSampling();
        CacheAndDisableGameplayInput();
        ShowStartPage();
    }

    private IEnumerator Start()
    {
        // 先让所有组件的 Start 完成，再切换相机；俯瞰相机可晚于本组件初始化。
        yield return null;
        ApplyOverviewCamera();
    }

    private void Update()
    {
        UpdatePerformanceDisplay();
        if (lost || won) return;
        if (started)
        {
            if (pauseInputBlockCount == 0 &&
                Keyboard.current != null &&
                Keyboard.current.escapeKey.wasPressedThisFrame)
                TogglePause();
            // 主路径是 PlayerData -> LevelFlow(PlayerDeath) -> ShowLoss；
            // 这里保留事件漏配或未激活时的最后兜底，避免玩家血量归零后卡在游戏中。
            if (playerData != null && playerData.Health <= 0f)
                ShowLoss();
            return;
        }

        loadingReady = CheckStartupReady();

        if (startButton != null && startButton.interactable != loadingReady)
        {
            startButton.interactable = loadingReady;
            startButtonLabel.text = loadingReady ? "PLAY" : "Loading";
            startButtonLabel.color = loadingReady
                ? new Color(0.08f, 0.09f, 0.10f, 1f)
                : new Color(0.72f, 0.72f, 0.72f, 0.9f);
        }
    }

    /// <summary>
    /// 仅使用高精度 Stopwatch 测量连续 Update 之间的真实墙钟间隔。
    /// FPS = 本刷新周期内实际帧数 / 实际耗时；
    /// 1% LOW = 最近 10 秒最慢 1% 帧耗时均值换算出的 FPS。
    /// 不依赖 FrameTimingManager、ProfilerRecorder 或质量档设置。
    /// </summary>
    private void UpdatePerformanceDisplay()
    {
        if (fpsText == null) return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (previousFrameTimestamp <= 0L)
        {
            previousFrameTimestamp = now;
            performanceRefreshStartTimestamp = now;
            return;
        }

        long frameTicks = now - previousFrameTimestamp;
        previousFrameTimestamp = now;
        if (frameTicks <= 0L) return;

        float frameTimeMs =
            (float)(frameTicks * 1000d /
                    System.Diagnostics.Stopwatch.Frequency);
        performanceSampleTimestamps[performanceSampleWriteIndex] = now;
        performanceFrameTimesMs[performanceSampleWriteIndex] = frameTimeMs;
        performanceSampleWriteIndex =
            (performanceSampleWriteIndex + 1) % PerformanceSampleCapacity;
        performanceSampleCount = Mathf.Min(
            performanceSampleCount + 1,
            PerformanceSampleCapacity);

        performanceRefreshFrameCount++;
        double refreshElapsedSeconds =
            (now - performanceRefreshStartTimestamp) /
            (double)System.Diagnostics.Stopwatch.Frequency;
        if (refreshElapsedSeconds < PerformanceRefreshSeconds)
            return;

        double averageFps =
            performanceRefreshFrameCount /
            System.Math.Max(0.000001d, refreshElapsedSeconds);
        double onePercentLowFps = CalculateOnePercentLowFps(now);
        fpsText.text =
            $"FPS {averageFps:F1} | 1% LOW {onePercentLowFps:F1}";

        performanceRefreshStartTimestamp = now;
        performanceRefreshFrameCount = 0;
    }

    /// <summary>
    /// 1% Low 取滚动窗口中最慢 1% 帧耗时的平均值，再换算为 FPS。
    /// 排序只在每 0.5 秒刷新时执行一次，且复用固定缓冲区，不产生每帧分配。
    /// </summary>
    private double CalculateOnePercentLowFps(long nowTimestamp)
    {
        int count = performanceSampleCount;
        if (count <= 0) return 0d;

        long windowTicks = (long)(
            System.Diagnostics.Stopwatch.Frequency *
            PerformanceLowWindowSeconds);
        long cutoffTimestamp = nowTimestamp - windowTicks;
        int firstSampleIndex =
            performanceSampleWriteIndex - count;
        if (firstSampleIndex < 0)
            firstSampleIndex += PerformanceSampleCapacity;

        int validCount = 0;
        for (int i = 0; i < count; i++)
        {
            int sampleIndex = firstSampleIndex + i;
            if (sampleIndex >= PerformanceSampleCapacity)
                sampleIndex -= PerformanceSampleCapacity;
            if (performanceSampleTimestamps[sampleIndex] < cutoffTimestamp)
                continue;

            performanceSortBuffer[validCount++] =
                performanceFrameTimesMs[sampleIndex];
        }

        if (validCount <= 0) return 0d;

        System.Array.Sort(performanceSortBuffer, 0, validCount);
        int lowCount = Mathf.Max(
            1,
            Mathf.CeilToInt(validCount * 0.01f));
        int startIndex = validCount - lowCount;
        double slowFrameTimeSumMs = 0d;
        for (int i = startIndex; i < validCount; i++)
            slowFrameTimeSumMs += performanceSortBuffer[i];

        return slowFrameTimeSumMs > 0d
            ? lowCount * 1000d / slowFrameTimeSumMs
            : 0d;
    }

    private void ResetPerformanceSampling()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        performanceSampleCount = 0;
        performanceSampleWriteIndex = 0;
        performanceRefreshFrameCount = 0;
        previousFrameTimestamp = now;
        performanceRefreshStartTimestamp = now;
        if (fpsText != null)
            fpsText.text = "FPS -- | 1% LOW --";
    }

    private void ResolveReferences()
    {
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>(true);
        if (flowFields == null) flowFields = FindObjectOfType<FlowFieldService>(true);
        if (poolManager == null) poolManager = FindObjectOfType<PoolManager>(true);
        if (monsterGpuStatic == null) monsterGpuStatic = FindObjectOfType<MonsterGpuStatic>(true);
        if (monsterGpuRenderer == null) monsterGpuRenderer = FindObjectOfType<MonsterGpuRenderer>(true);
        if (corpseStaticAssets == null) corpseStaticAssets = FindObjectOfType<CorpseStaticAssets>(true);
        if (corpseRenderer == null) corpseRenderer = FindObjectOfType<CorpseRenderer>(true);
        if (corpseManager == null) corpseManager = FindObjectOfType<CorpseManager>(true);
        if (enemyManager == null) enemyManager = FindObjectOfType<EnemyManager>(true);
        if (spatialHash == null) spatialHash = FindObjectOfType<SpatialHashManager>(true);

        if (playerData == null)
        {
            PlayerEnemyTarget target = FindObjectOfType<PlayerEnemyTarget>(true);
            if (target != null) playerData = target.GetComponent<PlayerData>();
        }
        if (playerData == null) playerData = FindObjectOfType<PlayerData>(true);
        if (playerStatusHud == null)
            playerStatusHud = FindObjectOfType<PlayerStatusHud>(true);
        if (levelFlowController == null)
            levelFlowController = FindObjectOfType<LevelFlowController>(true);

        if (playerCamera == null)
        {
            GameObject namedMain = GameObject.Find("Main Camera");
            if (namedMain != null) playerCamera = namedMain.GetComponent<Camera>();
            if (playerCamera == null) playerCamera = Camera.main;
        }
        if (overviewCamera == null && !string.IsNullOrWhiteSpace(overviewCameraName))
        {
            Camera[] cameras = FindObjectsOfType<Camera>(true);
            for (int i = 0; i < cameras.Length; i++)
            {
                if (cameras[i] == null ||
                    !string.Equals(cameras[i].name, overviewCameraName, System.StringComparison.Ordinal))
                    continue;
                overviewCamera = cameras[i];
                break;
            }
        }
    }

    private void CacheAndDisableGameplayInput()
    {
        playerInput = FindObjectOfType<PlayerInput>(true);
        if (playerInput != null) playerInput.enabled = false;

        spawners = FindObjectsOfType<EnemySpawner>(true);
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null) spawners[i].enabled = false;
        }

        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = true;
            enemyManager.IgnoreNavigationInputs = true;
        }
        SetStatusHudVisible(false);
        if (finalDefenseText != null)
            finalDefenseText.gameObject.SetActive(false);
    }

    private bool CheckStartupReady()
    {
        missingBuilder.Clear();
        completedDependencyBuilder.Clear();
        blockedDependencyBuilder.Clear();
        skippedDependencyBuilder.Clear();
        bool heightfieldConfigured =
            heightfield != null && heightfield.HasConfiguration;
        bool flowFieldsConfigured =
            flowFields != null && flowFields.HasConfiguration;
        WarnSkippedConfiguration(
            ref warnedNoHeightfieldConfiguration,
            heightfieldConfigured,
            StartupDependencyLabels[0]);
        WarnSkippedConfiguration(
            ref warnedNoFlowFieldConfiguration,
            flowFieldsConfigured,
            StartupDependencyLabels[1]);

        int readyCount = 0;
        int checkedCount = 0;
        bool stateChanged = !hasStartupDependencySnapshot;

        readyCount += EvaluateDependency(
            0, heightfield, heightfieldConfigured,
            heightfield != null && heightfield.IsReady,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            1, flowFields, flowFieldsConfigured,
            flowFields != null && flowFields.IsReady,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            2, poolManager, true, poolManager != null && poolManager.IsPrewarmed,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            3, monsterGpuStatic, true,
            monsterGpuStatic != null && monsterGpuStatic.Ready,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            4, monsterGpuRenderer, true,
            monsterGpuRenderer != null && monsterGpuRenderer.Ready,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            5, corpseStaticAssets, true,
            corpseStaticAssets != null && corpseStaticAssets.Ready,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            6, corpseRenderer, true,
            corpseRenderer != null && corpseRenderer.Ready,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            7, corpseManager, true,
            corpseManager != null && corpseManager.Ready,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            8, enemyManager, true,
            enemyManager != null && enemyManager.IsReady,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            9, spatialHash, true,
            spatialHash != null && spatialHash.IsReady,
            ref checkedCount,
            ref stateChanged);
        readyCount += EvaluateDependency(
            10, playerData, true, playerData != null,
            ref checkedCount,
            ref stateChanged);

        hasStartupDependencySnapshot = true;
        if (stateChanged)
        {
            LogStartupDependencyState(
                readyCount,
                checkedCount,
                StartupDependencyLabels.Length - checkedCount);
        }

        return readyCount == checkedCount;
    }

    private int EvaluateDependency(
        int index,
        Object reference,
        bool tracked,
        bool isReady,
        ref int checkedCount,
        ref bool stateChanged)
    {
        bool hasReference = reference != null;
        bool ready = tracked && hasReference && isReady;
        bool wasReady = startupDependencyReady[index];
        bool wasTracked = startupDependencyTracked[index];
        string label = StartupDependencyLabels[index];

        if (!hasStartupDependencySnapshot ||
            tracked != wasTracked ||
            ready != wasReady)
        {
            stateChanged = true;
            if (!tracked)
            {
                skippedDependencyBuilder.Append("\n  - [跳过] ");
                skippedDependencyBuilder.Append(label);
                skippedDependencyBuilder.Append(hasReference
                    ? " | 组件存在，但没有有效配置"
                    : " | 未配置组件");
            }
            else if (ready)
            {
                completedDependencyBuilder.Append("\n  - [完成] ");
                completedDependencyBuilder.Append(label);
            }
            else
            {
                string cause = hasReference
                    ? $"组件「{reference.name}」已找到，但就绪状态为 false"
                    : "引用缺失";
                blockedDependencyBuilder.Append("\n  - [阻塞] ");
                blockedDependencyBuilder.Append(label);
                blockedDependencyBuilder.Append(" | ");
                blockedDependencyBuilder.Append(cause);
            }
        }

        startupDependencyTracked[index] = tracked;
        startupDependencyReady[index] = ready;
        if (!tracked)
            return 0;

        checkedCount++;
        if (ready)
            return 1;

        if (missingBuilder.Length > 0)
            missingBuilder.Append("、");
        missingBuilder.Append(label);
        return 0;
    }

    private void WarnSkippedConfiguration(
        ref bool warned,
        bool configured,
        string label)
    {
        if (configured)
        {
            warned = false;
            return;
        }
        if (warned)
            return;

        warned = true;
        Debug.LogWarning(
            $"[{nameof(GameFlowController)}] 未配置 {label}，跳过该项启动检查。",
            this);
    }

    private void LogStartupDependencyState(
        int readyCount,
        int checkedCount,
        int skippedCount)
    {
        if (!enableLogs)
        {
            if (readyCount == checkedCount)
            {
                string skipped = skippedCount > 0
                    ? $"（未配置跳过 {skippedCount} 项）"
                    : string.Empty;
                Debug.Log(
                    $"[{nameof(GameFlowController)}] 启动依赖已全部就绪" +
                    $"{skipped}。",
                    this);
            }
            else
            {
                Debug.LogWarning(
                    $"[{nameof(GameFlowController)}] 启动依赖尚未就绪：{missingBuilder}",
                    this);
            }
            return;
        }

        var message = new StringBuilder(768);
        message.Append($"[{nameof(GameFlowController)}][启动依赖] ");

        if (readyCount == checkedCount)
        {
            message.Append($"全部完成 {readyCount}/{checkedCount}。");
            if (skippedCount > 0)
                message.Append($" 未配置跳过 {skippedCount} 项。");
            if (completedDependencyBuilder.Length > 0)
            {
                message.Append("\n  完成项：");
                message.Append(completedDependencyBuilder);
            }
            if (skippedDependencyBuilder.Length > 0)
            {
                message.Append("\n  跳过项：");
                message.Append(skippedDependencyBuilder);
            }
            Debug.Log(message.ToString(), this);
        }
        else
        {
            message.Append(
                $"当前完成 {readyCount}/{checkedCount}；仍阻塞：{missingBuilder}");
            if (skippedCount > 0)
                message.Append($"；未配置跳过 {skippedCount} 项");
            if (completedDependencyBuilder.Length > 0)
            {
                message.Append("\n  完成项：");
                message.Append(completedDependencyBuilder);
            }
            message.Append("\n  阻塞项：");
            message.Append(blockedDependencyBuilder);
            if (skippedDependencyBuilder.Length > 0)
            {
                message.Append("\n  跳过项：");
                message.Append(skippedDependencyBuilder);
            }
            Debug.LogWarning(message.ToString(), this);
        }
    }

    private void ApplyOverviewCamera()
    {
        if (overviewCamera == null)
        {
            if (!warnedMissingOverview)
            {
                warnedMissingOverview = true;
                Debug.LogWarning(
                    $"[{nameof(GameFlowController)}] 未找到俯瞰相机。请把场景中的俯瞰 Camera 拖到 overviewCamera，或命名为 “{overviewCameraName}”。",
                    this);
            }
            return;
        }

        overviewCamera.enabled = true;
        if (playerCamera != null && playerCamera != overviewCamera)
            playerCamera.enabled = false;
    }

    private void BeginGame()
    {
        if (!loadingReady || started || lost || won) return;

        started = true;
        paused = false;
        Time.timeScale = 1f;
        ResetPerformanceSampling();
        SetCursorForGameplay(true);
        if (overviewCamera != null) overviewCamera.enabled = false;
        if (playerCamera != null) playerCamera.enabled = true;

        if (playerInput != null) playerInput.enabled = true;
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null) spawners[i].enabled = true;
        }

        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = false;
            enemyManager.IgnoreNavigationInputs = false;
        }
        SetStatusHudVisible(true);
        if (finalDefenseActive && finalDefenseText != null)
        {
            finalDefenseText.gameObject.SetActive(true);
            UpdateFinalDefenseHud();
        }

        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(false);

        if (levelFlowController != null)
        {
            levelFlowController.Activate();
            StartCoroutine(InvokeGameStartEventNextFrame());
        }
        else if (!warnedMissingLevelFlow)
        {
            warnedMissingLevelFlow = true;
            Debug.LogWarning(
                $"[{nameof(GameFlowController)}] 未找到 LevelFlowController，" +
                "本次游戏不会启动关卡流程。",
                this);
        }

        StartCoroutine(FadeOutStartPage());
    }

    /// <summary>
    /// 关卡流程激活是同步的，但 PLAY 会在同一调用栈内启用输入、刷怪器和其他玩法系统。
    /// 延迟一帧再发起 GameStart，确保这些组件先完成 OnEnable 与首帧初始化。
    /// </summary>
    private IEnumerator InvokeGameStartEventNextFrame()
    {
        yield return null;

        if (!started || lost || won ||
            levelFlowController == null || !levelFlowController.IsActive)
            yield break;

        if (string.IsNullOrWhiteSpace(gameStartEventID))
        {
            if (!warnedMissingGameStartEvent)
            {
                warnedMissingGameStartEvent = true;
                Debug.LogWarning(
                    $"[{nameof(GameFlowController)}] 未配置 Game Start Event ID，" +
                    "PLAY 后不会触发关卡开始事件。",
                    this);
            }
            yield break;
        }

        levelFlowController.Invoke(gameStartEventID);
    }

    /// <summary>
    /// 开始最终坚守计时。首次调用锁定持续时间；进行中再次调用不会重置、
    /// 延长或缩短剩余时间。计时使用缩放时间，暂停时冻结。
    /// </summary>
    public void StartFinalDefense(float durationSeconds)
    {
        if (!started || lost || won || finalDefenseActive)
            return;
        if (float.IsNaN(durationSeconds) ||
            float.IsInfinity(durationSeconds) ||
            durationSeconds < 0f)
        {
            Debug.LogWarning(
                $"[{nameof(GameFlowController)}] 坚守时间无效：{durationSeconds}",
                this);
            return;
        }

        finalDefenseActive = true;
        finalDefenseRemainingSeconds = durationSeconds;
        displayedFinalDefenseTenths = int.MinValue;
        UpdateFinalDefenseHud();
        if (finalDefenseText != null)
            finalDefenseText.gameObject.SetActive(true);
        finalDefenseRoutine = StartCoroutine(FinalDefenseCountdown());
    }

    private IEnumerator FinalDefenseCountdown()
    {
        while (true)
        {
            if (lost || won)
                yield break;

            if (finalDefenseRemainingSeconds <= 0f)
            {
                ShowWin();
                yield break;
            }

            UpdateFinalDefenseHud();
            yield return null;

            if (lost || won)
                yield break;
            finalDefenseRemainingSeconds = Mathf.Max(
                0f,
                finalDefenseRemainingSeconds - Time.deltaTime);
        }
    }

    private void UpdateFinalDefenseHud()
    {
        if (!finalDefenseActive || finalDefenseText == null)
            return;

        int tenths = Mathf.CeilToInt(
            Mathf.Max(0f, finalDefenseRemainingSeconds) * 10f);
        if (tenths == displayedFinalDefenseTenths)
            return;

        displayedFinalDefenseTenths = tenths;
        string value = (tenths * 0.1f).ToString(
            "0.0",
            System.Globalization.CultureInfo.InvariantCulture);
        finalDefenseText.text = $"还需坚守 {value}s";
    }

    private void CancelFinalDefenseTimer()
    {
        if (finalDefenseRoutine != null)
            StopCoroutine(finalDefenseRoutine);

        finalDefenseRoutine = null;
        finalDefenseActive = false;
        finalDefenseRemainingSeconds = 0f;
        displayedFinalDefenseTenths = int.MinValue;
        if (finalDefenseText != null)
            finalDefenseText.gameObject.SetActive(false);
    }

    private void TogglePause()
    {
        if (!started || lost || won)
            return;

        if (paused)
            ResumeGame();
        else
            ShowPause();
    }

    /// <summary>
    /// 暂停模态输入阻断。提示页等模态 UI 开启时增加阻断，
    /// 确保 ESC 不会继续传给 GameFlow 的暂停逻辑。
    /// </summary>
    public void PushPauseInputBlock()
    {
        pauseInputBlockCount++;
    }

    /// <summary>解除一次模态输入阻断。</summary>
    public void PopPauseInputBlock()
    {
        pauseInputBlockCount = Mathf.Max(0, pauseInputBlockCount - 1);
    }

    private void ShowPause()
    {
        if (!started || lost || won || paused)
            return;

        paused = true;
        Time.timeScale = 0f;
        SetCursorForGameplay(false);
        if (playerInput != null)
            playerInput.enabled = false;
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null)
                spawners[i].enabled = false;
        }
        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = true;
            enemyManager.IgnoreNavigationInputs = true;
        }
        SetStatusHudVisible(false);
        if (finalDefenseText != null)
            finalDefenseText.gameObject.SetActive(false);

        startGroup.gameObject.SetActive(false);
        endGroup.gameObject.SetActive(false);
        winGroup.gameObject.SetActive(false);
        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(true);
        canvasGroup.alpha = 1f;
        canvasGroup.blocksRaycasts = true;
    }

    private void ResumeGame()
    {
        if (!paused || lost || won)
            return;

        paused = false;
        Time.timeScale = 1f;
        SetCursorForGameplay(true);
        if (playerInput != null)
            playerInput.enabled = true;
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null)
                spawners[i].enabled = true;
        }
        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = false;
            enemyManager.IgnoreNavigationInputs = false;
        }
        SetStatusHudVisible(true);
        if (finalDefenseActive && finalDefenseText != null)
        {
            finalDefenseText.gameObject.SetActive(true);
            UpdateFinalDefenseHud();
        }

        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(false);
        canvasGroup.alpha = 0f;
        canvasGroup.blocksRaycasts = false;
    }

    private IEnumerator FadeOutStartPage()
    {
        float duration = 0.24f;
        float elapsed = 0f;
        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            canvasGroup.alpha = 1f - Mathf.Clamp01(elapsed / duration);
            yield return null;
        }

        canvasGroup.alpha = 0f;
        canvasGroup.blocksRaycasts = false;
        startGroup.gameObject.SetActive(false);
    }

    /// <summary>
    /// 显示失败页。可由 LevelFlowController 的 PlayerDeath UnityEvent 直接调用。
    /// </summary>
    public void ShowLoss()
    {
        if (!started || lost || won) return;
        CancelFinalDefenseTimer();
        lost = true;
        paused = false;
        Time.timeScale = 0f;
        SetCursorForGameplay(false);
        if (levelFlowController != null)
            levelFlowController.Deactivate();

        if (playerInput != null) playerInput.enabled = false;
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null) spawners[i].enabled = false;
        }

        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = true;
            enemyManager.IgnoreNavigationInputs = true;
        }
        SetStatusHudVisible(false);

        startGroup.gameObject.SetActive(false);
        endGroup.gameObject.SetActive(true);
        winGroup.gameObject.SetActive(false);
        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(false);
        canvasGroup.alpha = 1f;
        canvasGroup.blocksRaycasts = true;
    }

    /// <summary>
    /// 显示胜利页。可由 LevelFlowController 的 UnityEvent 直接调用。
    /// </summary>
    public void ShowWin()
    {
        if (!started || lost || won) return;
        if (playerData != null && playerData.Health <= 0f)
        {
            ShowLoss();
            return;
        }

        CancelFinalDefenseTimer();
        won = true;
        paused = false;
        Time.timeScale = 0f;
        SetCursorForGameplay(false);

        if (levelFlowController != null)
            levelFlowController.Deactivate();

        if (playerInput != null) playerInput.enabled = false;
        for (int i = 0; i < spawners.Length; i++)
        {
            if (spawners[i] != null) spawners[i].enabled = false;
        }

        if (enemyManager != null)
        {
            enemyManager.IgnoreAIInputs = true;
            enemyManager.IgnoreNavigationInputs = true;
        }
        SetStatusHudVisible(false);

        ConfigureWinButtons();
        startGroup.gameObject.SetActive(false);
        endGroup.gameObject.SetActive(false);
        winGroup.gameObject.SetActive(true);
        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(false);
        canvasGroup.alpha = 1f;
        canvasGroup.blocksRaycasts = true;
    }

    /// <summary>
    /// 加载下一关。每个关卡 Scene 自行包含完整的 GameFlow 结构。
    /// </summary>
    public void LoadNextLevel()
    {
        if (!won || loadingNextLevel ||
            string.IsNullOrWhiteSpace(nextLevelScenePath))
            return;

        int buildIndex = SceneUtility.GetBuildIndexByScenePath(
            nextLevelScenePath);
        if (buildIndex < 0)
        {
            Debug.LogError(
                $"[{nameof(GameFlowController)}] 下一关 Scene 未加入 Build Settings：" +
                $"「{nextLevelScenePath}」",
                this);
            return;
        }

        loadingNextLevel = true;
        Time.timeScale = 1f;
        SceneManager.LoadScene(buildIndex, LoadSceneMode.Single);
    }

    private void ConfigureWinButtons()
    {
        bool hasNextLevel = HasConfiguredNextLevel();
        winNextLevelButton.gameObject.SetActive(hasNextLevel);

        SetAnchored(
            winExitButton.GetComponent<RectTransform>(),
            new Vector2(0.5f, hasNextLevel ? 0.25f : 0.32f),
            FlowButtonSize,
            Vector2.zero);
    }

    private bool HasConfiguredNextLevel()
    {
        return !string.IsNullOrWhiteSpace(nextLevelScenePath) &&
               SceneUtility.GetBuildIndexByScenePath(nextLevelScenePath) >= 0;
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        if (nextLevelSceneAsset == null) return;

        string assetPath =
            UnityEditor.AssetDatabase.GetAssetPath(nextLevelSceneAsset);
        if (!string.IsNullOrWhiteSpace(assetPath))
            nextLevelScenePath = assetPath;
    }
#endif

    private void ExitGame()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private void BuildUi()
    {
        EnsureEventSystem();

        var canvasObject = new GameObject(
            "Game Flow Canvas",
            typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler),
            typeof(GraphicRaycaster), typeof(CanvasGroup));
        canvasObject.layer = UiLayer;
        canvasObject.transform.SetParent(transform, false);

        canvas = canvasObject.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = CanvasSortingOrder;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        canvasGroup = canvasObject.GetComponent<CanvasGroup>();
        canvasGroup.interactable = true;
        canvasGroup.blocksRaycasts = true;

        var shadeObject = new GameObject(
            "Gradient Shade",
            typeof(RectTransform), typeof(CanvasRenderer), typeof(GameFlowGradientGraphic));
        shadeObject.layer = UiLayer;
        shadeObject.transform.SetParent(canvasObject.transform, false);
        RectTransform shadeRect = shadeObject.GetComponent<RectTransform>();
        Stretch(shadeRect);
        GameFlowGradientGraphic shade = shadeObject.GetComponent<GameFlowGradientGraphic>();
        shade.raycastTarget = false;
        shade.TopColor = topShade;
        shade.BottomColor = bottomShade;
        shade.SetVerticesDirty();

        startGroup = CreateContentGroup("Start Page");
        Text welcomeLabel = CreateText(startGroup, "Title", 100, FontStyle.Bold,
            TextAnchor.MiddleCenter, accentColor);
        welcomeLabel.text = startTitle;
        startTitleText = welcomeLabel;
        SetAnchored(welcomeLabel.rectTransform, new Vector2(0.5f, 0.58f),
            new Vector2(1280f, 150f), new Vector2(0f, 0f));

        startSubtitleText = CreateText(startGroup, "Subtitle", 24, FontStyle.Normal,
            TextAnchor.MiddleCenter, new Color(0.78f, 0.78f, 0.76f, 0.9f));
        startSubtitleText.text = subtitle;
        SetAnchored(startSubtitleText.rectTransform, new Vector2(0.5f, 0.46f),
            new Vector2(900f, 42f), new Vector2(0f, 0f));

        startButton = CreateButton(startGroup, "Start Button", out startButtonLabel);
        SetAnchored(startButton.GetComponent<RectTransform>(), new Vector2(0.5f, 0.32f),
            FlowButtonSize, Vector2.zero);
        startButtonLabel.text = "Loading";
        startButtonLabel.color = new Color(0.72f, 0.72f, 0.72f, 0.9f);
        startButton.interactable = false;
        startButton.onClick.AddListener(BeginGame);

        endGroup = CreateContentGroup("End Page");
        endGroup.gameObject.SetActive(false);

        Text endTitle = CreateText(endGroup, "Title", 104, FontStyle.Bold,
            TextAnchor.MiddleCenter, new Color(0.90f, 0.30f, 0.23f, 1f));
        endTitle.text = lostTitle;
        SetAnchored(endTitle.rectTransform, new Vector2(0.5f, 0.59f),
            new Vector2(1280f, 160f), Vector2.zero);

        Text endSubtitle = CreateText(endGroup, "Subtitle", 23, FontStyle.Normal,
            TextAnchor.MiddleCenter, new Color(0.78f, 0.76f, 0.72f, 0.9f));
        endSubtitle.text = "THE HORDE OVERWHELMED YOU";
        SetAnchored(endSubtitle.rectTransform, new Vector2(0.5f, 0.47f),
            new Vector2(900f, 42f), Vector2.zero);

        Text exitLabel;
        exitButton = CreateButton(endGroup, "Exit Button", out exitLabel);
        exitLabel.text = "EXIT";
        SetAnchored(exitButton.GetComponent<RectTransform>(), new Vector2(0.5f, 0.32f),
            FlowButtonSize, Vector2.zero);
        exitButton.onClick.AddListener(ExitGame);

        winGroup = CreateContentGroup("Win Page");
        winGroup.gameObject.SetActive(false);

        Text winTitleText = CreateText(
            winGroup,
            "Title",
            104,
            FontStyle.Bold,
            TextAnchor.MiddleCenter,
            new Color(0.52f, 0.90f, 0.60f, 1f));
        winTitleText.text = winTitle;
        SetAnchored(
            winTitleText.rectTransform,
            new Vector2(0.5f, 0.59f),
            new Vector2(1280f, 160f),
            Vector2.zero);

        Text winSubtitleText = CreateText(
            winGroup,
            "Subtitle",
            23,
            FontStyle.Normal,
            TextAnchor.MiddleCenter,
            new Color(0.78f, 0.86f, 0.78f, 0.9f));
        winSubtitleText.text = winSubtitle;
        SetAnchored(
            winSubtitleText.rectTransform,
            new Vector2(0.5f, 0.47f),
            new Vector2(900f, 42f),
            Vector2.zero);

        Text winNextLabel;
        winNextLevelButton = CreateButton(
            winGroup,
            "Next Level Button",
            out winNextLabel);
        winNextLabel.text = "NEXT LEVEL";
        SetAnchored(
            winNextLevelButton.GetComponent<RectTransform>(),
            new Vector2(0.5f, 0.36f),
            FlowButtonSize,
            Vector2.zero);
        winNextLevelButton.onClick.AddListener(LoadNextLevel);

        Text winExitLabel;
        winExitButton = CreateButton(
            winGroup,
            "Exit Button",
            out winExitLabel);
        winExitLabel.text = "EXIT";
        SetAnchored(
            winExitButton.GetComponent<RectTransform>(),
            new Vector2(0.5f, 0.25f),
            FlowButtonSize,
            Vector2.zero);
        winExitButton.onClick.AddListener(ExitGame);

        pauseGroup = CreateContentGroup("Pause Page");
        pauseGroup.gameObject.SetActive(false);

        Text pauseTitleText = CreateText(
            pauseGroup, "Title", 104, FontStyle.Bold,
            TextAnchor.MiddleCenter,
            new Color(0.90f, 0.86f, 0.72f, 1f));
        pauseTitleText.text = pauseTitle;
        SetAnchored(
            pauseTitleText.rectTransform,
            new Vector2(0.5f, 0.59f),
            new Vector2(1280f, 160f),
            Vector2.zero);

        Text pauseSubtitleText = CreateText(
            pauseGroup, "Subtitle", 23, FontStyle.Normal,
            TextAnchor.MiddleCenter,
            new Color(0.78f, 0.76f, 0.72f, 0.9f));
        pauseSubtitleText.text = pauseSubtitle;
        SetAnchored(
            pauseSubtitleText.rectTransform,
            new Vector2(0.5f, 0.47f),
            new Vector2(900f, 42f),
            Vector2.zero);

        Text continueLabel;
        continueButton = CreateButton(
            pauseGroup, "Continue Button", out continueLabel);
        continueLabel.text = "CONTINUE";
        SetAnchored(
            continueButton.GetComponent<RectTransform>(),
            new Vector2(0.5f, 0.36f),
            FlowButtonSize,
            Vector2.zero);
        continueButton.onClick.AddListener(ResumeGame);

        Text pauseExitLabel;
        pauseExitButton = CreateButton(
            pauseGroup, "Exit Button", out pauseExitLabel);
        pauseExitLabel.text = "EXIT";
        SetAnchored(
            pauseExitButton.GetComponent<RectTransform>(),
            new Vector2(0.5f, 0.25f),
            FlowButtonSize,
            Vector2.zero);
        pauseExitButton.onClick.AddListener(ExitGame);
    }

    private void BuildFpsUi()
    {
        var fpsCanvasObject = new GameObject(
            "FPS Canvas",
            typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        fpsCanvasObject.layer = UiLayer;
        fpsCanvasObject.transform.SetParent(transform, false);

        Canvas fpsCanvas = fpsCanvasObject.GetComponent<Canvas>();
        fpsCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        fpsCanvas.sortingOrder = CanvasSortingOrder + 10;

        CanvasScaler scaler = fpsCanvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode =
            CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        fpsText = CreateText(
            fpsCanvasObject.transform,
            "FPS",
            18,
            FontStyle.Bold,
            TextAnchor.UpperLeft,
            new Color(0.92f, 0.94f, 0.96f, 0.94f));
        RectTransform rect = fpsText.rectTransform;
        rect.anchorMin = new Vector2(0f, 1f);
        rect.anchorMax = new Vector2(0f, 1f);
        rect.pivot = new Vector2(0f, 1f);
        rect.sizeDelta = new Vector2(360f, 30f);
        rect.anchoredPosition = new Vector2(18f, -14f);
        fpsText.text = "FPS -- | 1% LOW --";

        Outline outline = fpsText.gameObject.AddComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = new Vector2(1f, -1f);

        finalDefenseText = CreateText(
            fpsCanvasObject.transform,
            "Final Defense Countdown",
            FinalDefenseFontSize,
            FontStyle.Bold,
            TextAnchor.MiddleCenter,
            new Color(1f, 0.92f, 0.72f, 1f));
        RectTransform finalDefenseRect = finalDefenseText.rectTransform;
        finalDefenseRect.anchorMin = new Vector2(0.5f, 1f);
        finalDefenseRect.anchorMax = new Vector2(0.5f, 1f);
        finalDefenseRect.pivot = new Vector2(0.5f, 1f);
        finalDefenseRect.sizeDelta = new Vector2(760f, 64f);
        finalDefenseRect.anchoredPosition = new Vector2(0f, -42f);

        Outline finalDefenseOutline =
            finalDefenseText.gameObject.AddComponent<Outline>();
        finalDefenseOutline.effectColor = new Color(0f, 0f, 0f, 0.92f);
        finalDefenseOutline.effectDistance = new Vector2(1.5f, -1.5f);
        finalDefenseText.gameObject.SetActive(false);
    }

    private static void EnsureEventSystem()
    {
        EventSystem eventSystem = FindObjectOfType<EventSystem>(true);
        if (eventSystem == null)
        {
            var eventSystemObject = new GameObject(
                "Game Flow EventSystem",
                typeof(EventSystem), typeof(InputSystemUIInputModule));
            eventSystem = eventSystemObject.GetComponent<EventSystem>();
        }

        eventSystem.enabled = true;
        BaseInputModule module = eventSystem.GetComponent<BaseInputModule>();
        if (module == null)
        {
            InputSystemUIInputModule inputModule =
                eventSystem.gameObject.AddComponent<InputSystemUIInputModule>();
            inputModule.AssignDefaultActions();
            module = inputModule;
        }
        module.enabled = true;
    }

    private void ShowStartPage()
    {
        SetCursorForGameplay(false);
        startGroup.gameObject.SetActive(true);
        endGroup.gameObject.SetActive(false);
        winGroup.gameObject.SetActive(false);
        if (pauseGroup != null)
            pauseGroup.gameObject.SetActive(false);
        SetStatusHudVisible(false);
        canvasGroup.alpha = 1f;
        canvasGroup.blocksRaycasts = true;
    }

    /// <summary>
    /// 游戏进行时隐藏并锁定鼠标；开始页和结果页必须恢复鼠标，
    /// 否则 UI 按钮无法被点击，且玩家无法正常退出。
    /// </summary>
    private static void SetCursorForGameplay(bool gameplayActive)
    {
        Cursor.visible = !gameplayActive;
        Cursor.lockState = gameplayActive
            ? CursorLockMode.Locked
            : CursorLockMode.None;
    }

    private void SetStatusHudVisible(bool visible)
    {
        if (playerStatusHud != null)
            playerStatusHud.SetVisible(visible);
    }

    private RectTransform CreateContentGroup(string objectName)
    {
        var content = new GameObject(objectName, typeof(RectTransform));
        content.layer = UiLayer;
        RectTransform rect = content.GetComponent<RectTransform>();
        rect.SetParent(canvas.transform, false);
        Stretch(rect);
        return rect;
    }

    private Button CreateButton(Transform parent, string objectName, out Text label)
    {
        var buttonObject = new GameObject(
            objectName,
            typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
        buttonObject.layer = UiLayer;
        buttonObject.transform.SetParent(parent, false);

        Image image = buttonObject.GetComponent<Image>();
        image.color = new Color(0.86f, 0.84f, 0.78f, 0.96f);

        Button button = buttonObject.GetComponent<Button>();
        ColorBlock colors = button.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(1f, 0.97f, 0.88f, 1f);
        colors.pressedColor = new Color(0.69f, 0.67f, 0.62f, 1f);
        colors.disabledColor = new Color(0.24f, 0.25f, 0.27f, 0.96f);
        colors.colorMultiplier = 1f;
        colors.fadeDuration = 0.1f;
        button.colors = colors;
        button.navigation = new Navigation { mode = Navigation.Mode.None };

        label = CreateText(buttonObject.transform, "Label", 27, FontStyle.Bold,
            TextAnchor.MiddleCenter, new Color(0.08f, 0.09f, 0.10f, 1f));
        Stretch(label.rectTransform);
        return button;
    }

    private static Text CreateText(
        Transform parent, string objectName, int size, FontStyle style,
        TextAnchor alignment, Color color)
    {
        var textObject = new GameObject(
            objectName,
            typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
        textObject.layer = UiLayer;
        textObject.transform.SetParent(parent, false);

        Text text = textObject.GetComponent<Text>();
        text.font = ResolveFont();
        text.fontSize = size;
        text.fontStyle = style;
        text.alignment = alignment;
        text.color = color;
        text.raycastTarget = false;
        text.horizontalOverflow = HorizontalWrapMode.Overflow;
        text.verticalOverflow = VerticalWrapMode.Overflow;
        return text;
    }

    private static Font ResolveFont()
    {
        Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return font;
    }

    private static void SetAnchored(
        RectTransform rect, Vector2 anchor, Vector2 size, Vector2 position)
    {
        rect.anchorMin = anchor;
        rect.anchorMax = anchor;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = size;
        rect.anchoredPosition = position;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }
}

/// <summary>无贴图的灰黑纵向渐变，避免引入额外 Sprite 资源。</summary>
public sealed class GameFlowGradientGraphic : MaskableGraphic
{
    public Color TopColor;
    public Color BottomColor;

    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        Rect rect = GetPixelAdjustedRect();
        vh.AddVert(new Vector3(rect.xMin, rect.yMin), BottomColor, Vector2.zero);
        vh.AddVert(new Vector3(rect.xMin, rect.yMax), TopColor, Vector2.up);
        vh.AddVert(new Vector3(rect.xMax, rect.yMax), TopColor, Vector2.one);
        vh.AddVert(new Vector3(rect.xMax, rect.yMin), BottomColor, Vector2.right);
        vh.AddTriangle(0, 1, 2);
        vh.AddTriangle(0, 2, 3);
    }
}
