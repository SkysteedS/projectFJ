using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// 怪物导航后处理入口。
/// <para>
/// 每帧消费 <see cref="EnemyProxy.CurrentPath"/> 的 Target/Edge 形制，读取 Direct 或
/// EdgeIngress 的下一格，并把格心方向转换为 SteeringVelocity。它不直接写代理速度，
/// 统一交给 <see cref="EnemyVelocityComposer"/> 与持久避障结果合成。
/// </para>
/// <para>
/// 本类不选择目标 / Edge。局部避障作为独立计时、批处理的 Burst 阶段接入；
/// 普通模式保存水平偏移，追踪模式保存绝对水平解速度。每帧必须保留的流场消费、
/// 垂直速度与速度连续性不依赖避障帧。
/// </para>
/// </summary>
[DisallowMultipleComponent]
public sealed class EnemyNavigationController : MonoBehaviour,
    IEnemyNavigationController
{
    #region 配置

    [Header("日志")]
    [SerializeField, Tooltip("启用导航后处理日志与引用错误。")]
    private bool enableLogs;

    [Header("引用")]
    [SerializeField, Tooltip("导航运动与源格停驻参数；为空时导航不工作。")]
    private EnemyNavigationSettings settings;

    [SerializeField, Tooltip("当前 Path 的 Direct / EdgeIngress 单步查询源。")]
    private FlowFieldService flowFields;

    [SerializeField, Tooltip("世界位置解析、体型可移动位与格心查询源。")]
    private ArenaHeightfield heightfield;

    [SerializeField, Tooltip("动态单位圆形邻域查询源；留空时运行时自动查找。")]
    private SpatialHashManager spatialHash;

    [SerializeField, Tooltip("接收 Source 格停驻牺牲信号的外部组件；留空时信号不落地。")]
    private MonoBehaviour sourceStallSinkSource;

    [Header("测试开关")]
    [SerializeField, Tooltip("关闭后不再读取流场，未处于追踪时输出零 SteeringVelocity。")]
    private bool enableFlowConsumption = true;

    [SerializeField, Tooltip("关闭后不进入目标追踪，并立即清除追踪状态。")]
    private bool enableTargetTracking = true;

    [SerializeField, Tooltip("关闭后流场漏斗失效，不再生成或应用方向修正。")]
    private bool enableFunnelStraightening = true;

    [SerializeField, Tooltip("关闭后不建立或应用动态避障结果。")]
    private bool enableAvoidance = true;

    [SerializeField, Tooltip("关闭后不再发送 Source 格停驻牺牲信号。")]
    private bool enableSourceStallSignal = true;

    [Header("文件日志")]
    [SerializeField, Tooltip("开启后直接写入 Temp/EnemyNavigationDiagnostics.log。")]
    private bool enableFileLogging;

    [SerializeField, Tooltip("是否记录追踪进入/退出、漏斗刷新和源格牺牲等事件。")]
    private bool logUnitEvents = true;

    [SerializeField, Tooltip("按间隔记录每个存活单位的导航状态快照。数据量较大，性能测量时建议关闭。")]
    private bool logUnitDetails;

    #endregion

    #region 运行时状态

    private IEnemySourceStallSink sourceStallSink;
    private bool warnedMissingReferences;
    private bool warnedMissingSourceStallSink;
    private readonly EnemyFunnelProcessor funnelProcessor =
        new EnemyFunnelProcessor();
    private bool appliedFileLogging;
    private bool appliedUnitDetails;
    private double nextSummaryLogTime;
    private double summaryTotalMilliseconds;
    private double summaryMaxMilliseconds;
    private int summaryFrameCount;
    private int frameFunnelRefreshCount;
    private int summaryFunnelRefreshCount;
    private bool featureSwitchesInitialized;
    private bool appliedFlowConsumption = true;
    private bool appliedTargetTracking = true;
    private bool appliedFunnelStraightening = true;
    private bool appliedAvoidance = true;
    private bool appliedSourceStallSignal = true;

    // 稳态热路径只复用以下容器；容量仅在设置上限提高或首次初始化时增长。
    private NativeList<int> avoidanceQueryResults;
    private NativeArray<EnemyAvoidanceInput> avoidanceInputs;
    private NativeArray<EnemyAvoidanceNeighbor> avoidanceNeighbors;
    private NativeArray<EnemyAvoidanceHalfPlane> avoidanceBoundaries;
    private NativeArray<EnemyAvoidanceResult> avoidanceResults;
    private readonly List<int> avoidanceCandidateIndices =
        new List<int>(128);
    private EnemyAvoidanceNeighbor[] avoidanceNeighborScratch =
        Array.Empty<EnemyAvoidanceNeighbor>();
    private readonly Dictionary<long, Vector3> avoidanceTargetPositionCache =
        new Dictionary<long, Vector3>(64);
    private readonly HashSet<long> avoidanceInvalidTargetCache =
        new HashSet<long>(32);
    // TryBuildFieldPath 的逐单位临时格链；跨代理复用，容量只在遇到更长路径时增长。
    private readonly List<int> trackingPathScratch = new List<int>(64);
    private int summaryAvoidanceSolveCount;
    private int frameAvoidanceSolveCount;
    private int summaryAvoidanceBlockedCount;
    private int frameAvoidanceBlockedCount;
    private int frameAvoidanceMaxBatch;
    private int summaryAvoidanceMaxBatch;
    private double frameAvoidanceMilliseconds;
    private double summaryAvoidanceMilliseconds;
    private double summaryAvoidanceMaxMilliseconds;
    private int avoidanceScanCursor;
    private bool avoidanceDisabledCleared;
    private bool enablePerformanceProfiling;

    /// <summary>benchmark 用：只在本帧结束时保留 nav / avoidance CPU 纳秒读数，不写日志。</summary>
    public bool PerformanceProfilingEnabled
    {
        get => enablePerformanceProfiling;
        set
        {
            enablePerformanceProfiling = value;
            if (!value)
            {
                LastNavigationTickNanoseconds = 0L;
                LastAvoidanceNanoseconds = 0L;
                LastActiveCount = 0;
            }
        }
    }

    public long LastNavigationTickNanoseconds { get; private set; }
    public long LastAvoidanceNanoseconds { get; private set; }
    public int LastActiveCount { get; private set; }

    /// <summary>流场垂直根高度相对代理根高度的偏移；测试生成可复用同一口径。</summary>
    public float RootHeightOffset =>
        settings != null ? settings.flowRootHeightOffset : 0f;

    /// <summary>根低于支撑面且由垂直守卫恢复的进入次数。</summary>
    public int BelowSurfaceRecoveryCount { get; private set; }

    /// <summary>当前位置列无可用面、只能靠 XZ 吸附建立支撑的进入次数。</summary>
    public int SnapSupportCount { get; private set; }

    /// <summary>确实找不到支撑并进入下坠状态的进入次数。</summary>
    public int NoSupportFallCount { get; private set; }

    /// <summary>在新一轮基准或测试生成前清零接地诊断累计值。</summary>
    public void ResetGroundingDiagnostics()
    {
        BelowSurfaceRecoveryCount = 0;
        SnapSupportCount = 0;
        NoSupportFallCount = 0;
    }

    /// <summary>累计发出的源格停驻信号数，供调试与测试读取。</summary>
    public int SourceStallSignalCount { get; private set; }

    public bool FlowConsumptionEnabled
    {
        get => enableFlowConsumption;
        set => enableFlowConsumption = value;
    }

    public bool TargetTrackingEnabled
    {
        get => enableTargetTracking;
        set => enableTargetTracking = value;
    }

    public bool FunnelStraighteningEnabled
    {
        get => enableFunnelStraightening;
        set => enableFunnelStraightening = value;
    }

    public bool AvoidanceEnabled
    {
        get => enableAvoidance;
        set => enableAvoidance = value;
    }

    public bool SourceStallSignalEnabled
    {
        get => enableSourceStallSignal;
        set => enableSourceStallSignal = value;
    }

    public bool FileLoggingEnabled
    {
        get => enableFileLogging;
        set => enableFileLogging = value;
    }

    public bool UnitEventLoggingEnabled
    {
        get => logUnitEvents;
        set => logUnitEvents = value;
    }

    public bool UnitDetailLoggingEnabled
    {
        get => logUnitDetails;
        set => logUnitDetails = value;
    }

    private bool CanLogUnitEvents =>
        EnemyNavigationLog.Enabled && logUnitEvents;

    #endregion

    #region 生命周期

    private void Awake()
    {
        avoidanceQueryResults =
            new NativeList<int>(512, Allocator.Persistent);
        CacheReferences();
        if (settings != null)
        {
            funnelProcessor.ReserveCorridor(
                settings.funnelSourceSafetyCells);
            EnsureAvoidanceBuffers(
                Mathf.Max(1, settings.maxAvoidanceSolvesPerFrame),
                Mathf.Max(1, settings.maxAvoidanceNeighbors));
            WarmUpAvoidanceJob();
        }
        SyncLoggingConfiguration(true);
    }

    private void OnDestroy()
    {
        DisposeAvoidanceBuffers();
        if (avoidanceQueryResults.IsCreated)
            avoidanceQueryResults.Dispose();
    }

    /// <summary>
    /// 每帧消费一次 Path，并更新每个可移动单位的 DesiredVelocity。
    /// 先求解本帧到期的避障批次，再逐单位消费 Path 并写入 Composer 最终速度。
    /// </summary>
    public void Tick(ArraySegment<EnemyProxy> activeProxies)
    {
        SyncLoggingConfiguration(false);
        SyncFeatureSwitchLog();
        if (!enableAvoidance)
        {
            if (!avoidanceDisabledCleared)
            {
                ClearAvoidanceStates(activeProxies);
                avoidanceDisabledCleared = true;
            }
        }
        else
        {
            avoidanceDisabledCleared = false;
        }
        if (!EnsureReady())
            return;

        float deltaTime = Time.deltaTime;
        if (deltaTime <= 0f || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime))
            return;

        bool captureTiming =
            enablePerformanceProfiling || EnemyNavigationLog.Enabled;
        long startedTimestamp = captureTiming
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        float currentTime = Time.time;
        frameFunnelRefreshCount = 0;
        frameAvoidanceSolveCount = 0;
        frameAvoidanceBlockedCount = 0;
        frameAvoidanceMaxBatch = 0;
        frameAvoidanceMilliseconds = 0.0;
        long avoidanceStartedTimestamp = captureTiming
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        TickAvoidance(activeProxies, currentTime);
        if (captureTiming)
        {
            long avoidanceTicks =
                System.Diagnostics.Stopwatch.GetTimestamp() -
                avoidanceStartedTimestamp;
            LastAvoidanceNanoseconds =
                (long)(avoidanceTicks *
                       (1e9 / System.Diagnostics.Stopwatch.Frequency));
            frameAvoidanceMilliseconds =
                LastAvoidanceNanoseconds / 1e6;
        }
        for (int i = 0; i < activeProxies.Count; i++)
        {
            EnemyProxy proxy = activeProxies[i];
            if (proxy == null || !proxy.Alive)
                continue;

            TickProxy(proxy, deltaTime, currentTime);
            LogUnitDetailsIfDue(proxy, currentTime);
        }

        if (captureTiming)
        {
            long elapsedTicks =
                System.Diagnostics.Stopwatch.GetTimestamp() -
                startedTimestamp;
            LastNavigationTickNanoseconds =
                (long)(elapsedTicks *
                       (1e9 / System.Diagnostics.Stopwatch.Frequency));
            LastActiveCount = activeProxies.Count;
            if (EnemyNavigationLog.Enabled)
            {
                AccumulateSummary(
                    LastNavigationTickNanoseconds / 1e6,
                    activeProxies);
            }
        }
    }

    #endregion

    #region 动态避障

    private static void ClearAvoidanceStates(
        ArraySegment<EnemyProxy> activeProxies)
    {
        for (int i = 0; i < activeProxies.Count; i++)
        {
            EnemyProxy proxy = activeProxies[i];
            if (proxy == null)
                continue;
            EnemyNavigationState state = proxy.NavigationState;
            state.Avoidance.Reset();
            proxy.NavigationState = state;
        }
    }

    private void TickAvoidance(
        ArraySegment<EnemyProxy> activeProxies,
        float currentTime)
    {
        if (!enableAvoidance ||
            settings == null ||
            spatialHash == null ||
            spatialHash.Hash == null ||
            !spatialHash.Hash.IsReady ||
            !heightfield.IsReady ||
            activeProxies.Count == 0)
            return;

        avoidanceCandidateIndices.Clear();
        avoidanceTargetPositionCache.Clear();
        avoidanceInvalidTargetCache.Clear();
        int maxSolves = Mathf.Min(
            Mathf.Max(1, settings.maxAvoidanceSolvesPerFrame),
            activeProxies.Count);
        int start = Mathf.Clamp(
            avoidanceScanCursor, 0, activeProxies.Count - 1);
        float interval = Mathf.Max(
            0.02f, settings.avoidanceSolveIntervalSeconds);

        for (int scan = 0;
             scan < activeProxies.Count &&
             avoidanceCandidateIndices.Count < maxSolves;
             scan++)
        {
            int index = (start + scan) % activeProxies.Count;
            EnemyProxy proxy = activeProxies[index];
            if (proxy == null ||
                !proxy.Alive ||
                proxy.KillPending ||
                !proxy.CanMove ||
                !proxy.CurrentPath.HasValue)
                continue;

            EnemyNavigationState state = proxy.NavigationState;
            if (state.IsOnSourceCell)
            {
                state.Avoidance.Reset();
                state.Avoidance.NextSolveTime =
                    currentTime + interval;
                state.AvoidanceStrength = 0f;
                proxy.NavigationState = state;
                continue;
            }

            if (state.AvoidanceStrengthPhase ==
                    EnemyAvoidanceStrengthPhase.Normal &&
                state.Avoidance.BlockedElapsedSeconds >=
                    settings.avoidanceBlockedRecoverySeconds)
            {
                state.BeginAvoidanceStrengthDecay(
                    currentTime,
                    settings.avoidanceStrengthDecaySeconds);
                proxy.NavigationState = state;
            }

            if (state.Avoidance.NextSolveTime <= 0f)
            {
                state.Avoidance.NextSolveTime =
                    currentTime +
                    interval * (0.2f + 0.8f *
                        DeterministicUnit01(
                            proxy.UnitId, state.Avoidance.SolveSequence));
                proxy.NavigationState = state;
                continue;
            }

            if (currentTime + 1e-5f < state.Avoidance.NextSolveTime)
                continue;

            Vector3 preferred =
                EnemyVelocityComposer.ResolvePreAvoidanceVelocity(
                    in state,
                    state.LastSteeringVelocity,
                    currentTime,
                    settings);
            float preferredSpeedSquared =
                preferred.x * preferred.x + preferred.z * preferred.z;
            if (preferredSpeedSquared <=
                settings.avoidanceMinimumSpeed *
                settings.avoidanceMinimumSpeed)
            {
                state.Avoidance.HasSolution = false;
                state.Avoidance.UseSolvedPlanarVelocity = false;
                ScheduleNextAvoidanceSolve(
                    ref state, proxy.UnitId, currentTime);
                proxy.NavigationState = state;
                continue;
            }

            avoidanceCandidateIndices.Add(index);
        }

        avoidanceScanCursor = activeProxies.Count > 0
            ? (start + 1) % activeProxies.Count
            : 0;
        if (avoidanceCandidateIndices.Count == 0)
            return;

        int solveCount = avoidanceCandidateIndices.Count;
        frameAvoidanceMaxBatch = Mathf.Max(
            frameAvoidanceMaxBatch, solveCount);
        EnsureAvoidanceBuffers(
            Mathf.Max(1, settings.maxAvoidanceSolvesPerFrame),
            Mathf.Max(1, settings.maxAvoidanceNeighbors));
        FillAvoidanceInputs(
            activeProxies,
            currentTime);

        var job = new EnemyAvoidanceSolver.SolveJob
        {
            Inputs = avoidanceInputs,
            Neighbors = avoidanceNeighbors,
            Boundaries = avoidanceBoundaries,
            Results = avoidanceResults,
        };
        job.Schedule(solveCount, 32).Complete();
        ApplyAvoidanceResults(
            activeProxies,
            currentTime);
    }

    private void FillAvoidanceInputs(
        ArraySegment<EnemyProxy> activeProxies,
        float currentTime)
    {
        int maxNeighbors = Mathf.Max(1, settings.maxAvoidanceNeighbors);

        UnitSpatialHash hash = spatialHash.Hash;
        float queryRadius = settings.avoidanceNeighborRadius;
        float queryRadiusSquared = queryRadius * queryRadius;

        for (int solveIndex = 0;
             solveIndex < avoidanceCandidateIndices.Count;
             solveIndex++)
        {
            EnemyProxy proxy =
                activeProxies[avoidanceCandidateIndices[solveIndex]];
            EnemyNavigationState state = proxy.NavigationState;
            Vector3 preferred =
                EnemyVelocityComposer.ResolvePreAvoidanceVelocity(
                    in state,
                    state.LastSteeringVelocity,
                    currentTime,
                    settings);
            TryResolveAvoidanceTargetMetrics(
                proxy,
                in state,
                out float targetDistance,
                out bool inTrackingRange);
            bool useBestEffortRecovery =
                state.Avoidance.BlockedElapsedSeconds >=
                settings.avoidanceBlockedRecoverySeconds ||
                currentTime <= state.Avoidance.RecoveryHoldUntilTime;
            float recoverySide = state.Avoidance.RecoverySide;
            if (useBestEffortRecovery && math.abs(recoverySide) <= 1e-4f)
            {
                recoverySide =
                    DeterministicUnit01(
                        proxy.UnitId,
                        state.Avoidance.SolveSequence) < 0.5f
                        ? -1f
                        : 1f;
            }

            int neighborStart = solveIndex * maxNeighbors;
            int neighborCount = CollectAvoidanceNeighbors(
                proxy,
                activeProxies,
                hash,
                queryRadiusSquared,
                maxNeighbors,
                neighborStart,
                currentTime);
            int boundaryStart = solveIndex * 6;
            int boundaryCount = BuildBoundaryHalfPlanes(
                proxy,
                boundaryStart,
                out EnemyAvoidanceHalfPlane primaryBoundary);

            avoidanceInputs[solveIndex] = new EnemyAvoidanceInput
            {
                Position = new float2(
                    proxy.WorldPosition.x, proxy.WorldPosition.z),
                Velocity = new float2(
                    proxy.CurrentVelocity.x, proxy.CurrentVelocity.z),
                PreferredVelocity = new float2(
                    preferred.x, preferred.z),
                Radius = Mathf.Max(
                    0.01f,
                    proxy.BodyRadius + settings.avoidanceRadiusPadding),
                Height = Mathf.Max(0.01f, proxy.BodyHeight),
                MaxSpeed = settings.maxSpeed,
                TimeHorizon = settings.avoidanceTimeHorizonSeconds,
                TargetDistance = targetDistance,
                PriorityMinimumShare =
                    settings.avoidancePriorityMinimumShare,
                PriorityDistanceEpsilon =
                    settings.avoidancePriorityDistanceEpsilon,
                MinimumSolvedSpeed =
                    settings.avoidanceMinimumSolvedSpeed,
                BackwardTolerance =
                    settings.avoidanceBackwardTolerance,
                BoundaryHoldForwardRatio =
                    settings.avoidanceBoundaryHoldForwardRatio,
                SameDirectionSpeedMultiplier =
                    settings.avoidanceSameDirectionSpeedMultiplier,
                PathProgress = state.AvoidancePathProgress,
                PathRouteKey = state.AvoidancePathRouteKey,
                UnitId = proxy.UnitId,
                HasPathPriority = state.HasAvoidancePathProgress,
                UseBestEffortRecovery = useBestEffortRecovery,
                RecoverySide = recoverySide,
                InTrackingRange = inTrackingRange,
                UsePreferredCloseness = state.IsTracking,
                NeighborStart = neighborStart,
                NeighborCount = neighborCount,
                BoundaryStart = boundaryStart,
                BoundaryCount = boundaryCount,
                PrimaryBoundaryNormal = primaryBoundary.Normal,
                PrimaryBoundaryMinDot = primaryBoundary.MinDot,
                HasPrimaryBoundary = boundaryCount > 0,
            };
        }
    }

    #endregion

    #region 邻域与边界

    private int CollectAvoidanceNeighbors(
        EnemyProxy proxy,
        ArraySegment<EnemyProxy> activeProxies,
        UnitSpatialHash hash,
        float queryRadiusSquared,
        int maxNeighbors,
        int outputStart,
        float currentTime)
    {
        hash.QueryCircle(
            new float3(
                proxy.WorldPosition.x,
                proxy.WorldPosition.y,
                proxy.WorldPosition.z),
            settings.avoidanceNeighborRadius,
            avoidanceQueryResults);

        int selectedCount = 0;
        for (int i = 0; i < avoidanceQueryResults.Length; i++)
        {
            UnitSpatialSnapshot snapshot =
                hash.GetSnapshot(avoidanceQueryResults[i]);
            if (snapshot.UnitId == proxy.UnitId)
                continue;

            float dx = snapshot.Position.x - proxy.WorldPosition.x;
            float dz = snapshot.Position.z - proxy.WorldPosition.z;
            float distanceSquared = dx * dx + dz * dz;
            if (distanceSquared > queryRadiusSquared)
                continue;

            float selfBottom = proxy.WorldPosition.y;
            float selfTop = selfBottom + proxy.BodyHeight;
            float otherBottom = snapshot.Position.y;
            float otherTop = otherBottom + snapshot.Height;
            float verticalPadding = settings.avoidanceVerticalPadding;
            if (selfBottom > otherTop + verticalPadding ||
                otherBottom > selfTop + verticalPadding)
                continue;

            EnemyProxy otherProxy =
                ResolveAvoidanceNeighborProxy(
                    activeProxies, snapshot);
            float otherTargetDistance = float.PositiveInfinity;
            bool otherInTrackingRange = false;
            Vector3 otherPreferred = snapshot.Velocity;
            float otherPathProgress = float.PositiveInfinity;
            int otherPathRouteKey = 0;
            bool otherHasPathPriority = false;
            if (otherProxy != null)
            {
                EnemyNavigationState otherState =
                    otherProxy.NavigationState;
                TryResolveAvoidanceTargetMetrics(
                    otherProxy,
                    in otherState,
                    out otherTargetDistance,
                    out otherInTrackingRange);
                otherPreferred =
                    EnemyVelocityComposer.ResolvePreAvoidanceVelocity(
                        in otherState,
                        otherState.LastSteeringVelocity,
                        currentTime,
                        settings);
                otherPathProgress =
                    otherState.AvoidancePathProgress;
                otherPathRouteKey =
                    otherState.AvoidancePathRouteKey;
                otherHasPathPriority =
                    otherState.HasAvoidancePathProgress;
            }

            var candidate = new EnemyAvoidanceNeighbor
            {
                Position = new float2(
                    snapshot.Position.x, snapshot.Position.z),
                Velocity = new float2(
                    snapshot.Velocity.x, snapshot.Velocity.z),
                PreferredVelocity = new float2(
                    otherPreferred.x, otherPreferred.z),
                Radius = Mathf.Max(0.01f, snapshot.Radius),
                Height = Mathf.Max(0.01f, snapshot.Height),
                DistanceSquared = distanceSquared,
                TargetDistance = otherTargetDistance,
                PathProgress = otherPathProgress,
                PathRouteKey = otherPathRouteKey,
                HasPathPriority = otherHasPathPriority,
                InTrackingRange = otherInTrackingRange,
                UnitId = snapshot.UnitId,
            };
            InsertNearestNeighbor(
                candidate,
                ref selectedCount,
                maxNeighbors);
        }

        for (int i = 0; i < selectedCount; i++)
        {
            avoidanceNeighbors[outputStart + i] =
                avoidanceNeighborScratch[i];
        }
        return selectedCount;
    }

    private static EnemyProxy ResolveAvoidanceNeighborProxy(
        ArraySegment<EnemyProxy> activeProxies,
        in UnitSpatialSnapshot snapshot)
    {
        int index = snapshot.ProxySlotIndex;
        if (index < 0 || index >= activeProxies.Count)
            return null;

        // TickNavigation 的 ArraySegment 从 proxies[0] 开始。
        int arrayIndex = activeProxies.Offset + index;
        if (activeProxies.Array == null ||
            arrayIndex < 0 ||
            arrayIndex >= activeProxies.Array.Length)
            return null;
        EnemyProxy proxy = activeProxies.Array[arrayIndex];
        return proxy != null && proxy.UnitId == snapshot.UnitId
            ? proxy
            : null;
    }

    private bool TryResolveAvoidanceTargetMetrics(
        EnemyProxy proxy,
        in EnemyNavigationState state,
        out float targetDistance,
        out bool inTrackingRange)
    {
        targetDistance = float.PositiveInfinity;
        inTrackingRange = false;
        if (proxy == null || !proxy.CurrentPath.HasValue)
            return false;

        EnemyAIPath path = proxy.CurrentPath;
        if (!TryGetAvoidanceTargetPosition(
                path.TargetIndex,
                proxy.BodyType,
                out Vector3 targetPosition))
            return false;

        Vector3 delta = targetPosition - proxy.WorldPosition;
        delta.y = 0f;
        targetDistance = delta.magnitude;
        float range = state.TrackingHasEntered
            ? settings.trackingExitDistance
            : settings.trackingEnterDistance;
        inTrackingRange = targetDistance <= range;
        return true;
    }

    private bool TryGetAvoidanceTargetPosition(
        int targetIndex,
        int bodyType,
        out Vector3 position)
    {
        long key =
            ((long)targetIndex << 32) |
            (uint)bodyType;
        if (avoidanceTargetPositionCache.TryGetValue(
                key, out position))
            return true;
        if (avoidanceInvalidTargetCache.Contains(key))
        {
            position = default;
            return false;
        }

        if (EnemyTargetTracker.TryGetTargetPosition(
                flowFields,
                targetIndex,
                bodyType,
                out position))
        {
            avoidanceTargetPositionCache.Add(key, position);
            return true;
        }

        avoidanceInvalidTargetCache.Add(key);
        position = default;
        return false;
    }

    private void InsertNearestNeighbor(
        in EnemyAvoidanceNeighbor candidate,
        ref int selectedCount,
        int maxNeighbors)
    {
        if (selectedCount < maxNeighbors)
        {
            avoidanceNeighborScratch[selectedCount] = candidate;
            selectedCount++;
        }
        else if (CompareAvoidanceNeighbors(
                     candidate,
                     avoidanceNeighborScratch[maxNeighbors - 1]) >= 0)
        {
            return;
        }
        else
        {
            avoidanceNeighborScratch[maxNeighbors - 1] = candidate;
        }

        int index = selectedCount < maxNeighbors
            ? selectedCount - 1
            : maxNeighbors - 1;
        while (index > 0 &&
               CompareAvoidanceNeighbors(
                   avoidanceNeighborScratch[index],
                   avoidanceNeighborScratch[index - 1]) < 0)
        {
            EnemyAvoidanceNeighbor previous =
                avoidanceNeighborScratch[index - 1];
            avoidanceNeighborScratch[index - 1] =
                avoidanceNeighborScratch[index];
            avoidanceNeighborScratch[index] = previous;
            index--;
        }
    }

    private static int CompareAvoidanceNeighbors(
        in EnemyAvoidanceNeighbor a,
        in EnemyAvoidanceNeighbor b)
    {
        int distanceOrder =
            a.DistanceSquared.CompareTo(b.DistanceSquared);
        return distanceOrder != 0
            ? distanceOrder
            : a.UnitId.CompareTo(b.UnitId);
    }

    /// <summary>
    /// 缓存当前代理沿实际 Path 的剩余成本。数值越小表示越接近当前路线终点；
    /// 仅在所在格变化或路线重置后重算。
    /// </summary>
    private void UpdateAvoidancePathProgress(
        EnemyProxy proxy,
        ref EnemyNavigationState state,
        int currentCellId)
    {
        if (state.HasAvoidancePathProgress &&
            state.AvoidanceProgressCellId == currentCellId)
            return;

        state.AvoidanceProgressCellId = currentCellId;
        state.HasAvoidancePathProgress = false;
        state.AvoidancePathProgress = float.PositiveInfinity;
        state.AvoidancePathRouteKey = 0;

        EnemyAIPath path = proxy.CurrentPath;
        if (!path.HasValue ||
            currentCellId < 0 ||
            !flowFields.TryGetTargetInfo(
                path.TargetIndex, out FlowFieldTargetInfo target))
            return;

        int fieldKind = 1;
        if (path.HasEdge &&
            flowFields.TryGetRouteInfo(
                path.EdgeBandId,
                proxy.BodyType,
                FlowFieldKind.Source,
                currentCellId,
                out long sourceCost,
                out int sourceCell) &&
            sourceCell >= 0)
        {
            SetAvoidancePathProgress(
                ref state,
                sourceCost,
                BuildAvoidancePathRouteKey(
                    path.TargetIndex, fieldKind, path.EdgeBandId));
            return;
        }

        fieldKind = 0;
        if (flowFields.TryGetRouteInfo(
                target.TargetId,
                proxy.BodyType,
                FlowFieldKind.Direct,
                currentCellId,
                out long directCost,
                out _))
        {
            SetAvoidancePathProgress(
                ref state,
                directCost,
                BuildAvoidancePathRouteKey(
                    path.TargetIndex, fieldKind, null));
        }
    }

    private static void SetAvoidancePathProgress(
        ref EnemyNavigationState state,
        long pathCost,
        int routeKey)
    {
        state.AvoidancePathProgress = pathCost;
        state.AvoidancePathRouteKey = routeKey;
        state.HasAvoidancePathProgress = true;
    }

    private static int BuildAvoidancePathRouteKey(
        int targetIndex,
        int fieldKind,
        string edgeBandId)
    {
        unchecked
        {
            uint hash = 2166136261u;
            hash = (hash ^ (uint)targetIndex) * 16777619u;
            hash = (hash ^ (uint)fieldKind) * 16777619u;
            if (!string.IsNullOrEmpty(edgeBandId))
            {
                for (int i = 0; i < edgeBandId.Length; i++)
                    hash = (hash ^ edgeBandId[i]) * 16777619u;
            }
            return (int)hash;
        }
    }

    private int BuildBoundaryHalfPlanes(
        EnemyProxy proxy,
        int outputStart,
        out EnemyAvoidanceHalfPlane primaryBoundary)
    {
        primaryBoundary = default;
        if (!heightfield.IsReady)
            return 0;

        // 边界必须锚定在未吸附的实际格；实际格无效或不可移动时，
        // 退回上一有效导航格，不能把边界建到附近合法格上。
        if (!TryResolvePhysicalCell(
                proxy.WorldPosition,
                proxy.BodyType,
                out int currentCell))
            currentCell = proxy.NavigationState.CurrentCellId;
        if (currentCell < 0)
            return 0;

        HeightfieldGeometry geometry = heightfield.Geometry;
        int slotCapacity = geometry.slotCapacity;
        int currentColumn =
            HeightfieldKernels.ColOf(currentCell, slotCapacity);
        if (currentColumn < 0 ||
            currentColumn >= geometry.columnCount)
            return 0;

        bool shifted = HeightfieldKernels.RowShifted(
            currentColumn / geometry.columnsPerRow);
        int moveByteOffset =
            heightfield.MoveBitsByteOffset(proxy.BodyType);
        bool useFallHops = false;
        int fallHopMaxSteps = 1;
        bool fallHopNeedsDrop = false;
        int fallHopMinDropFixed = 0;
        EnemyAIPath path = proxy.CurrentPath;
        if (path.HasValue &&
            flowFields.TryGetTargetInfo(
                path.TargetIndex, out FlowFieldTargetInfo targetInfo) &&
            flowFields.TryGetTargetDefinition(
                targetInfo.TargetId,
                proxy.BodyType,
                out FlowFieldTargetDefinition targetDefinition))
        {
            useFallHops = targetDefinition.useFallHops;
            fallHopNeedsDrop = targetDefinition.fallHopNeedsDrop;
            if (fallHopNeedsDrop)
            {
                fallHopMinDropFixed = Mathf.Max(
                    1,
                    Mathf.RoundToInt(
                        targetDefinition.fallHopMinDropHeight /
                        heightfield.HeightStep));
            }
            if (useFallHops && targetDefinition.fallHopMaxDistance > 0f)
            {
                fallHopMaxSteps = Mathf.Max(
                    1,
                    Mathf.RoundToInt(
                        targetDefinition.fallHopMaxDistance /
                        heightfield.CellSpacing));
            }
        }

        int nextDirection = -1;
        bool nextRequiresMinimumFallSpeed = false;
        if (path.HasValue &&
            EnemyFlowFieldPathReader.TryReadNextCell(
                in path,
                proxy.BodyType,
                currentCell,
                flowFields,
                out int exactNextCell) &&
            exactNextCell >= 0)
        {
            bool directionResolved =
                FlowFieldKernels.TryGetLogicalTransitionDirection(
                    heightfield.Payload,
                    heightfield.AdjacencyMask,
                    heightfield.MoveBits,
                    geometry,
                    moveByteOffset,
                    currentCell,
                    exactNextCell,
                    useFallHops,
                    fallHopMaxSteps,
                    fallHopNeedsDrop,
                    fallHopMinDropFixed,
                    requireFromMoveable: true,
                    out nextDirection,
                    out bool nextUsesFallHop);

            // fall-hop 可能跨多个邻列。逐格落点复核失败时，NextCell 的轴向射线
            // 仍是唯一的真实路线方向；不能因此退化成“没有可行前向”。
            bool nextUsesRayFallback = false;
            if (!directionResolved)
            {
                directionResolved =
                    FlowFieldKernels.TryGetCellRayDirection(
                        geometry,
                        currentCell,
                        exactNextCell,
                        out nextDirection);
                nextUsesRayFallback = directionResolved;
            }

            if (directionResolved)
            {
                int nextColumn =
                    HeightfieldKernels.ColOf(
                        exactNextCell, slotCapacity);
                int nextSlot =
                    HeightfieldKernels.SlotOf(
                        exactNextCell, slotCapacity);
                int currentSlot =
                    HeightfieldKernels.SlotOf(
                        currentCell, slotCapacity);
                int currentY = HeightfieldKernels.SlotYAt(
                    heightfield.Payload,
                    currentColumn,
                    currentSlot,
                    geometry.columnStride);
                int nextY = HeightfieldKernels.SlotYAt(
                    heightfield.Payload,
                    nextColumn,
                    nextSlot,
                    geometry.columnStride);
                nextRequiresMinimumFallSpeed =
                    nextUsesFallHop ||
                    nextUsesRayFallback ||
                    nextY < currentY;
            }
        }

        float2 currentCenter = ColumnCenterXZ(
            currentColumn, geometry);
        float2 position = new float2(
            proxy.WorldPosition.x, proxy.WorldPosition.z);
        float2 nextDirectionForward = default;
        bool hasNextDirectionForward =
            nextRequiresMinimumFallSpeed &&
            nextDirection >= 0;
        if (hasNextDirectionForward)
        {
            int nextDirectionColumn =
                currentColumn +
                HeightfieldKernels.DirectionColumnOffset(
                    shifted,
                    nextDirection,
                    geometry.columnsPerRow);
            float2 nextDirectionCenter =
                ColumnCenterXZ(
                    nextDirectionColumn,
                    geometry);
            float2 nextDirectionDelta =
                nextDirectionCenter - currentCenter;
            float nextDirectionLength =
                math.length(nextDirectionDelta);
            if (nextDirectionLength > 1e-5f)
                nextDirectionForward =
                    nextDirectionDelta / nextDirectionLength;
            else
                hasNextDirectionForward = false;
        }
        float safeMargin =
            Mathf.Max(0.01f, proxy.BodyRadius) +
            settings.avoidanceBoundaryMargin;
        float horizon = Mathf.Max(
            settings.avoidanceBoundaryHorizonSeconds,
            settings.avoidanceResultValiditySeconds);
        int boundaryCount = 0;

        for (int direction = 0;
             direction < HeightfieldKernels.DirectionCount;
             direction++)
        {
            bool directReachable =
                FlowFieldKernels.HasReachableDirectionForBody(
                    heightfield.Payload,
                    heightfield.AdjacencyMask,
                    heightfield.MoveBits,
                    geometry,
                    moveByteOffset,
                    currentCell,
                    direction,
                    requireFromMoveable: true);

            if (directReachable &&
                (direction != nextDirection ||
                 !nextRequiresMinimumFallSpeed))
                continue;

            int neighborColumn =
                currentColumn +
                HeightfieldKernels.DirectionColumnOffset(
                    shifted,
                    direction,
                    geometry.columnsPerRow);
            float2 neighborCenter =
                ColumnCenterXZ(neighborColumn, geometry);
            float2 towardNeighbor = neighborCenter - currentCenter;
            float centerDistance =
                math.length(towardNeighbor);
            if (centerDistance <= 1e-5f)
                continue;

            float2 blockedDirection =
                towardNeighbor / centerDistance;
            if (direction == nextDirection)
            {
                avoidanceBoundaries[outputStart + boundaryCount] =
                    new EnemyAvoidanceHalfPlane
                    {
                        Normal = blockedDirection,
                        MinDot = Mathf.Max(
                            0.1f,
                            settings.avoidanceFallHopMinimumSpeed),
                    };
                boundaryCount++;
                continue;
            }

            // 当前路线已获得最低前向速度许可时，相邻的不可达边不能
            // 反过来把这条许可方向夹死。否则六边形格的一条合法 fall-hop
            // 会被两侧 inward plane 合围成零速。
            float2 inwardNormal = -blockedDirection;
            if (hasNextDirectionForward &&
                math.dot(inwardNormal, nextDirectionForward) < -1e-4f)
                continue;

            float2 boundaryPoint =
                currentCenter +
                blockedDirection * (centerDistance * 0.5f);
            float2 normal = inwardNormal;
            float signedDistance =
                math.dot(normal, position - boundaryPoint);
            avoidanceBoundaries[outputStart + boundaryCount] =
                new EnemyAvoidanceHalfPlane
                {
                    Normal = normal,
                    MinDot = (safeMargin - signedDistance) / horizon,
                };
            EnemyAvoidanceHalfPlane added =
                avoidanceBoundaries[outputStart + boundaryCount];
            if (boundaryCount == 0 ||
                added.MinDot > primaryBoundary.MinDot)
                primaryBoundary = added;
            boundaryCount++;
        }

        return boundaryCount;
    }

    private bool TryResolvePhysicalCell(
        Vector3 position,
        int bodyType,
        out int cellId)
    {
        cellId = -1;
        if (heightfield == null || !heightfield.IsReady ||
            settings == null ||
            bodyType < 0 || bodyType >= heightfield.BodyTypeCount)
            return false;

        float surfaceY = heightfield.SampleHeight(
            position.x,
            position.y + settings.flowGroundSearchHeight,
            position.z);
        if (float.IsNaN(surfaceY))
            return false;

        int resolved = heightfield.ResolveCell(
            position.x, surfaceY, position.z);
        if (resolved < 0 ||
            !HeightfieldKernels.MoveableBit(
                heightfield.MoveBits,
                heightfield.MoveBitsByteOffset(bodyType),
                resolved))
            return false;

        cellId = resolved;
        return true;
    }

    private float2 ColumnCenterXZ(
        int column,
        HeightfieldGeometry geometry)
    {
        int row = HeightfieldKernels.PlayableRowOf(
            column, geometry.columnsPerRow);
        int playableColumn = HeightfieldKernels.PlayableColOf(
            column, geometry.columnsPerRow);
        Vector2 origin = heightfield.OriginXZ;
        return HeightfieldKernels.ColumnCenterXZ(
            row,
            playableColumn,
            origin.x,
            origin.y,
            heightfield.CellSpacing,
            heightfield.RowPitch);
    }

    #endregion

    #region 结果应用与缓冲

    private void ApplyAvoidanceResults(
        ArraySegment<EnemyProxy> activeProxies,
        float currentTime)
    {
        for (int i = 0; i < avoidanceCandidateIndices.Count; i++)
        {
            EnemyProxy proxy =
                activeProxies[avoidanceCandidateIndices[i]];
            if (proxy == null || !proxy.Alive)
                continue;

            EnemyNavigationState state = proxy.NavigationState;
            EnemyAvoidanceResult result = avoidanceResults[i];
            EnemyAvoidanceInput input = avoidanceInputs[i];
            float2 offset =
                result.Velocity - input.PreferredVelocity;
            if (math.lengthsq(offset) <= 1e-8f)
                offset = float2.zero;

            state.Avoidance.VelocityOffset =
                new Vector3(offset.x, 0f, offset.y);
            state.Avoidance.SourcePreferredVelocity =
                new Vector3(
                    input.PreferredVelocity.x,
                    0f,
                    input.PreferredVelocity.y);
            state.Avoidance.SolvedPlanarVelocity = new Vector3(
                result.Velocity.x, 0f, result.Velocity.y);
            state.Avoidance.UseSolvedPlanarVelocity =
                result.UsePreferredCloseness;
            state.Avoidance.HasSolution = true;
            state.Avoidance.ValidUntilTime =
                currentTime +
                Mathf.Max(
                    settings.avoidanceSolveIntervalSeconds,
                    settings.avoidanceResultValiditySeconds);
            state.Avoidance.NeighborCount =
                result.NeighborCount;
            state.Avoidance.BoundaryCount =
                result.BoundaryCount;
            state.Avoidance.ConflictLevel =
                result.ConflictLevel;
            state.Avoidance.PrimaryBoundaryNormal = new Vector3(
                result.PrimaryBoundaryNormal.x,
                0f,
                result.PrimaryBoundaryNormal.y);
            state.Avoidance.PrimaryBoundaryMinDot =
                result.PrimaryBoundaryMinDot;
            state.Avoidance.HasPrimaryBoundary =
                result.HasPrimaryBoundary;
            float solveElapsed = state.Avoidance.LastSolveTime > 0f
                ? Mathf.Max(0f, currentTime - state.Avoidance.LastSolveTime)
                : Mathf.Max(0.02f, settings.avoidanceSolveIntervalSeconds);
            state.Avoidance.LastSolveTime = currentTime;
            bool blocked =
                result.ConflictLevel ==
                    EnemyAvoidanceSolver.ConflictBlocked ||
                result.ConflictLevel ==
                    EnemyAvoidanceSolver.ConflictHeld;
            if (blocked)
            {
                state.Avoidance.BlockedElapsedSeconds += solveElapsed;
            }
            else if (result.ConflictLevel ==
                     EnemyAvoidanceSolver.ConflictRecovered)
            {
                state.Avoidance.BlockedElapsedSeconds =
                    Mathf.Max(
                        state.Avoidance.BlockedElapsedSeconds,
                        settings.avoidanceBlockedRecoverySeconds);
                state.Avoidance.RecoveryHoldUntilTime =
                    currentTime +
                    settings.avoidanceRecoveryHoldSeconds;
            }
            else if (currentTime >
                     state.Avoidance.RecoveryHoldUntilTime)
            {
                state.Avoidance.BlockedElapsedSeconds = 0f;
                state.Avoidance.RecoverySide = 0f;
            }

            if (state.Avoidance.BlockedElapsedSeconds >=
                    settings.avoidanceBlockedRecoverySeconds &&
                Mathf.Abs(state.Avoidance.RecoverySide) <= 1e-4f)
            {
                state.Avoidance.RecoverySide =
                    DeterministicUnit01(
                        proxy.UnitId,
                        state.Avoidance.SolveSequence) < 0.5f
                        ? -1f
                        : 1f;
            }

            if (state.AvoidanceStrengthPhase ==
                EnemyAvoidanceStrengthPhase.Decaying)
            {
                float2 blended = math.lerp(
                    input.PreferredVelocity,
                    result.Velocity,
                    Mathf.Clamp01(state.AvoidanceStrength));
                float minimumSpeed =
                    settings.avoidanceMinimumSolvedSpeed;
                if (math.lengthsq(blended) >=
                    minimumSpeed * minimumSpeed)
                {
                    float holdSeconds =
                        settings.avoidanceRecoveryHoldSeconds;
                    state.HoldAvoidanceStrength(
                        currentTime,
                        holdSeconds);
                    state.Avoidance.BlockedElapsedSeconds = 0f;
                    state.Avoidance.RecoveryHoldUntilTime =
                        currentTime + holdSeconds;
                }
            }

            ScheduleNextAvoidanceSolve(
                ref state, proxy.UnitId, currentTime);
            proxy.NavigationState = state;

            frameAvoidanceSolveCount++;
            if (result.ConflictLevel ==
                EnemyAvoidanceSolver.ConflictBlocked)
                frameAvoidanceBlockedCount++;
        }
    }

    private void ScheduleNextAvoidanceSolve(
        ref EnemyNavigationState state,
        int unitId,
        float currentTime)
    {
        float interval =
            Mathf.Max(0.02f, settings.avoidanceSolveIntervalSeconds);
        int sequence = state.Avoidance.SolveSequence + 1;
        state.Avoidance.SolveSequence = sequence;
        float jitter =
            0.85f + 0.3f * DeterministicUnit01(unitId, sequence);
        state.Avoidance.NextSolveTime =
            currentTime + interval * jitter;
    }

    private static float DeterministicUnit01(int unitId, int sequence)
    {
        uint hash = (uint)unitId * 747796405u +
                    (uint)sequence * 2891336453u;
        hash = ((hash >> ((int)(hash >> 28) + 4)) ^ hash) *
               277803737u;
        hash = (hash >> 22) ^ hash;
        return (hash & 0x00FFFFFFu) / 16777216f;
    }

    private void EnsureAvoidanceBuffers(
        int solveCount,
        int maxNeighbors)
    {
        if (avoidanceCandidateIndices.Capacity < solveCount)
            avoidanceCandidateIndices.Capacity = solveCount;
        EnsureNativeArray(ref avoidanceInputs, solveCount);
        EnsureNativeArray(ref avoidanceResults, solveCount);
        EnsureNativeArray(
            ref avoidanceNeighbors,
            solveCount * maxNeighbors);
        EnsureNativeArray(
            ref avoidanceBoundaries,
            solveCount * 6);
        if (avoidanceNeighborScratch.Length < maxNeighbors)
            avoidanceNeighborScratch =
                new EnemyAvoidanceNeighbor[maxNeighbors];
    }

    private void WarmUpAvoidanceJob()
    {
        if (!avoidanceInputs.IsCreated ||
            !avoidanceNeighbors.IsCreated ||
            !avoidanceBoundaries.IsCreated ||
            !avoidanceResults.IsCreated)
            return;

        avoidanceInputs[0] = default;
        var job = new EnemyAvoidanceSolver.SolveJob
        {
            Inputs = avoidanceInputs,
            Neighbors = avoidanceNeighbors,
            Boundaries = avoidanceBoundaries,
            Results = avoidanceResults,
        };
        job.Schedule(1, 1).Complete();
    }

    private static void EnsureNativeArray<T>(
        ref NativeArray<T> array,
        int requiredLength)
        where T : struct
    {
        if (array.IsCreated && array.Length >= requiredLength)
            return;
        if (array.IsCreated)
            array.Dispose();
        array = new NativeArray<T>(
            Mathf.Max(1, requiredLength),
            Allocator.Persistent,
            NativeArrayOptions.ClearMemory);
    }

    private void DisposeAvoidanceBuffers()
    {
        DisposeIfCreated(ref avoidanceInputs);
        DisposeIfCreated(ref avoidanceNeighbors);
        DisposeIfCreated(ref avoidanceBoundaries);
        DisposeIfCreated(ref avoidanceResults);
    }

    private static void DisposeIfCreated<T>(ref NativeArray<T> array)
        where T : struct
    {
        if (array.IsCreated)
            array.Dispose();
        array = default;
    }

    #endregion

    #region 缓存重置与日志统计

    /// <summary>清空所有存活代理的导航缓存；由管理器在总开关切换时调用。</summary>
    public void Reset(ArraySegment<EnemyProxy> activeProxies)
    {
        for (int i = 0; i < activeProxies.Count; i++)
        {
            EnemyProxy proxy = activeProxies[i];
            if (proxy == null) continue;
            proxy.NavigationState.Reset();
            proxy.SetDesiredVelocity(Vector3.zero);
        }
    }

    private void SyncLoggingConfiguration(bool force)
    {
        if (!force &&
            appliedFileLogging == enableFileLogging &&
            appliedUnitDetails == logUnitDetails)
            return;

        appliedFileLogging = enableFileLogging;
        appliedUnitDetails = logUnitDetails;
        EnemyNavigationLog.Configure(
            enableFileLogging, logUnitDetails, this);
        if (!enableFileLogging) return;

        nextSummaryLogTime =
            Time.realtimeSinceStartupAsDouble +
            ResolveSummaryInterval();
        EnemyNavigationLog.Event(
            "Nav.Init",
            $"flow={enableFlowConsumption} " +
            $"tracking={enableTargetTracking} " +
            $"funnel={enableFunnelStraightening} " +
            $"avoidance={enableAvoidance} " +
            $"sourceStall={enableSourceStallSignal} " +
            $"logFile={EnemyNavigationLog.FilePath}");
    }

    private void SyncFeatureSwitchLog()
    {
        if (!featureSwitchesInitialized)
        {
            featureSwitchesInitialized = true;
            appliedFlowConsumption = enableFlowConsumption;
            appliedTargetTracking = enableTargetTracking;
            appliedFunnelStraightening = enableFunnelStraightening;
            appliedAvoidance = enableAvoidance;
            appliedSourceStallSignal = enableSourceStallSignal;
            return;
        }

        if (appliedFlowConsumption == enableFlowConsumption &&
            appliedTargetTracking == enableTargetTracking &&
            appliedFunnelStraightening == enableFunnelStraightening &&
            appliedAvoidance == enableAvoidance &&
            appliedSourceStallSignal == enableSourceStallSignal)
            return;

        appliedFlowConsumption = enableFlowConsumption;
        appliedTargetTracking = enableTargetTracking;
        appliedFunnelStraightening = enableFunnelStraightening;
        appliedAvoidance = enableAvoidance;
        appliedSourceStallSignal = enableSourceStallSignal;
        EnemyNavigationLog.Event(
            "Nav.Switch",
            $"flow={enableFlowConsumption} " +
            $"tracking={enableTargetTracking} " +
            $"funnel={enableFunnelStraightening} " +
            $"avoidance={enableAvoidance} " +
            $"sourceStall={enableSourceStallSignal}");
    }

    private void AccumulateSummary(
        double elapsedMilliseconds,
        ArraySegment<EnemyProxy> activeProxies)
    {
        summaryTotalMilliseconds += elapsedMilliseconds;
        summaryMaxMilliseconds = Math.Max(
            summaryMaxMilliseconds, elapsedMilliseconds);
        summaryFrameCount++;
        summaryFunnelRefreshCount += frameFunnelRefreshCount;
        summaryAvoidanceSolveCount += frameAvoidanceSolveCount;
        summaryAvoidanceBlockedCount += frameAvoidanceBlockedCount;
        summaryAvoidanceMaxBatch = Math.Max(
            summaryAvoidanceMaxBatch, frameAvoidanceMaxBatch);
        summaryAvoidanceMilliseconds += frameAvoidanceMilliseconds;
        summaryAvoidanceMaxMilliseconds = Math.Max(
            summaryAvoidanceMaxMilliseconds,
            frameAvoidanceMilliseconds);

        double now = Time.realtimeSinceStartupAsDouble;
        float navigationTime = Time.time;
        if (now < nextSummaryLogTime)
            return;

        int active = 0;
        int tracking = 0;
        int funnel = 0;
        int avoidance = 0;
        int avoidanceBlocked = 0;
        int avoidanceRecovered = 0;
        int source = 0;
        int sourceWaiting = 0;
        int sourceNoAvoidance = 0;
        int avoidanceRamping = 0;
        int avoidanceDecaying = 0;
        int avoidanceHolding = 0;
        int avoidanceRestoring = 0;
        int frozen = 0;
        int noPath = 0;
        for (int i = 0; i < activeProxies.Count; i++)
        {
            EnemyProxy proxy = activeProxies[i];
            if (proxy == null || !proxy.Alive) continue;
            active++;
            EnemyNavigationState state = proxy.NavigationState;
            if (state.IsTracking) tracking++;
            if (state.Funnel.HasSolution &&
                navigationTime <= state.Funnel.ValidUntilTime)
                funnel++;
            if (state.Avoidance.HasSolution &&
                navigationTime <= state.Avoidance.ValidUntilTime)
            {
                avoidance++;
                if (state.Avoidance.ConflictLevel ==
                    EnemyAvoidanceSolver.ConflictBlocked)
                    avoidanceBlocked++;
                else if (state.Avoidance.ConflictLevel ==
                         EnemyAvoidanceSolver.ConflictRecovered)
                    avoidanceRecovered++;
            }
            if (state.IsOnSourceCell) source++;
            if (state.IsOnSourceCell &&
                state.SourceNeedsRampContribution)
                sourceWaiting++;
            if (state.IsOnSourceCell)
                sourceNoAvoidance++;
            if (!state.IsOnSourceCell &&
                state.AvoidanceStrength < 0.999f)
                avoidanceRamping++;
            if (state.AvoidanceStrengthPhase ==
                EnemyAvoidanceStrengthPhase.Decaying)
                avoidanceDecaying++;
            else if (state.AvoidanceStrengthPhase ==
                     EnemyAvoidanceStrengthPhase.Holding)
                avoidanceHolding++;
            else if (state.AvoidanceStrengthPhase ==
                     EnemyAvoidanceStrengthPhase.Restoring)
                avoidanceRestoring++;
            if (!proxy.CanMove) frozen++;
            if (!proxy.CurrentPath.HasValue) noPath++;
        }

        double average =
            summaryFrameCount > 0
                ? summaryTotalMilliseconds / summaryFrameCount
                : 0.0;
        EnemyNavigationLog.Summary(
            $"active={active} tracking={tracking} " +
            $"funnel={funnel} source={source} sourceWaiting={sourceWaiting} " +
            $"sourceNoAvoidance={sourceNoAvoidance} " +
            $"avoidanceRamping={avoidanceRamping} " +
            $"avoidanceDecaying={avoidanceDecaying} " +
            $"avoidanceHolding={avoidanceHolding} " +
            $"avoidanceRestoring={avoidanceRestoring} " +
            $"avoidance={avoidance} avoidanceBlocked={avoidanceBlocked} " +
            $"avoidanceRecovered={avoidanceRecovered} " +
            $"frozen={frozen} noPath={noPath} " +
            $"belowSurfaceRecoveries={BelowSurfaceRecoveryCount} " +
            $"snapSupports={SnapSupportCount} " +
            $"noSupportFalls={NoSupportFallCount} " +
            $"funnelRefresh={summaryFunnelRefreshCount} " +
            $"avoidanceSolve={summaryAvoidanceSolveCount} " +
            $"avoidanceBlockedSolves={summaryAvoidanceBlockedCount} " +
            $"avoidanceBatchMax={summaryAvoidanceMaxBatch} " +
            $"avoidanceAvgMs=" +
            (summaryFrameCount > 0
                ? (summaryAvoidanceMilliseconds / summaryFrameCount).ToString("F4")
                : "0.0000") +
            $" avoidanceMaxMs=" +
            summaryAvoidanceMaxMilliseconds.ToString("F4") +
            $" tickAvgMs={average:F4} " +
            $"tickMaxMs={summaryMaxMilliseconds:F4} " +
            $"stallSignals={SourceStallSignalCount}");

        summaryTotalMilliseconds = 0.0;
        summaryMaxMilliseconds = 0.0;
        summaryFrameCount = 0;
        summaryFunnelRefreshCount = 0;
        summaryAvoidanceSolveCount = 0;
        summaryAvoidanceBlockedCount = 0;
        summaryAvoidanceMaxBatch = 0;
        summaryAvoidanceMilliseconds = 0.0;
        summaryAvoidanceMaxMilliseconds = 0.0;
        nextSummaryLogTime =
            now + ResolveSummaryInterval();
    }

    private void LogUnitDetailsIfDue(
        EnemyProxy proxy,
        float currentTime)
    {
        if (!EnemyNavigationLog.UnitDetailsEnabled ||
            !logUnitDetails ||
            settings == null ||
            currentTime < proxy.NavigationState.NextUnitLogTime)
            return;

        EnemyNavigationState state = proxy.NavigationState;
        EnemyAIPath path = proxy.CurrentPath;
        float funnelAppliedDegrees = GetFunnelAppliedDegrees(in state);
        float funnelYawDegrees = GetPlanarYawDegrees(
            state.Funnel.AppliedWorldDirection);
        state.NextUnitLogTime =
            currentTime +
            Mathf.Max(0.1f, settings.logUnitIntervalSeconds);
        proxy.NavigationState = state;

        EnemyNavigationLog.Unit(
            $"unit={proxy.UnitId} tier={proxy.Tier} " +
            $"target={path.TargetIndex} " +
            $"edge={path.EdgeBandId ?? "-"} " +
            $"cell={state.CurrentCellId} next={state.NextCellId} " +
            $"tracking={state.IsTracking} " +
            $"facing={state.HasFacingIntent} " +
            $"facingBlend={state.FacingBlend:F3} " +
            $"facingYaw=" +
            GetPlanarYawDegrees(state.FacingWorldDirection)
                .ToString("F2") +
            $"funnel={state.Funnel.HasSolution} " +
            $"funnelDeg=" +
            funnelAppliedDegrees.ToString("F2") +
            $" funnelYaw=" +
            funnelYawDegrees.ToString("F2") +
            $" avoidance={state.Avoidance.HasSolution}" +
            $"/{state.Avoidance.ConflictLevel}" +
            $" blockedSec={state.Avoidance.BlockedElapsedSeconds:F3}" +
            $" recoverSide={state.Avoidance.RecoverySide:F0}" +
            $" avoidN={state.Avoidance.NeighborCount}" +
            $" avoidB={state.Avoidance.BoundaryCount}" +
            $" avoidSrc={state.Avoidance.SourcePreferredVelocity} " +
            $"avoidOff={state.Avoidance.VelocityOffset} " +
            $"avoidV={state.Avoidance.SolvedPlanarVelocity} " +
            $" flowTargetY={state.FlowTargetY:F3} " +
            $"flowVelY={state.FlowVerticalVelocity:F3} " +
            $"support={state.HasVerticalSupport} " +
            $"falling={state.VerticalFallActive} " +
            $"belowSurface={state.WasBelowSurface} " +
            $"snapSupport={state.WasSnapSupport} " +
            $" source={state.IsOnSourceCell} " +
            $" sourceWait={state.SourceNeedsRampContribution} " +
            $" avoidStrength={state.AvoidanceStrength:F3} " +
            $" avoidPhase={state.AvoidanceStrengthPhase} " +
            $"pos={proxy.WorldPosition} " +
            $"yaw={proxy.Yaw:F1} " +
            $"vel={proxy.CurrentVelocity} " +
            $"desired={proxy.DesiredVelocity} " +
            $"animScale={state.AnimationSpeedScale:F3}");
    }

    private float ResolveSummaryInterval()
    {
        return settings != null
            ? Mathf.Max(0.1f, settings.logSummaryIntervalSeconds)
            : 1f;
    }

    #endregion

    #region Path 消费与运动合成

    private void TickProxy(
        EnemyProxy proxy,
        float deltaTime,
        float currentTime)
    {
        EnemyNavigationState state = proxy.NavigationState;
        EnemyAIPath path = proxy.CurrentPath;
        bool hadPreviousRoute = state.HasRoute;
        int previousTarget = state.RouteTargetIndex;
        string previousEdge = state.RouteEdgeBandId;
        bool routeChanged = state.ObserveRoute(in path);
        if (routeChanged &&
            CanLogUnitEvents &&
            (hadPreviousRoute || path.HasValue))
        {
            EnemyNavigationLog.Event(
                "Nav.Route",
                $"unit={proxy.UnitId} " +
                $"from={DescribeRoute(hadPreviousRoute, previousTarget, previousEdge)} " +
                $"to={DescribeRoute(path.HasValue, path.TargetIndex, path.EdgeBandId)}");
        }

        if (!proxy.CanMove || proxy.KillPending)
        {
            proxy.NavigationState = state;
            return;
        }

        proxy.SetTurnSpeedDegreesPerSecond(
            settings.turnSpeedDegreesPerSecond);

        if (!path.HasValue)
        {
            UpdateTrackingFacingIntent(
                proxy, ref state, false, default, deltaTime);
            state.MarkNotSource();
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            proxy.NavigationState = state;
            return;
        }

        bool resolvedCurrentCell = TryResolveCurrentCell(
            proxy.WorldPosition,
            proxy.BodyType,
            out int currentCellId,
            out bool hasDirectSupport,
            out float directSupportY,
            out bool belowSurface,
            out bool snapSupport,
            out bool noSupportFall);
        ObserveGroundingDiagnostics(
            ref state,
            belowSurface,
            snapSupport,
            noSupportFall);
        if (!resolvedCurrentCell)
        {
            UpdateTrackingFacingIntent(
                proxy, ref state, false, default, deltaTime);
            state.MarkNotSource();
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            proxy.NavigationState = state;
            return;
        }

        state.CurrentCellId = currentCellId;
        UpdateAvoidancePathProgress(proxy, ref state, currentCellId);
        UpdateSourceIdentity(
            ref state, in path, proxy.BodyType,
            currentCellId, currentTime);
        state.UpdateAvoidanceStrength(
            currentTime,
            settings.avoidanceStrengthRestoreSeconds);

        if (settings.avoidancePreferSourceWaiting &&
            state.IsOnSourceCell &&
            state.SourceNeedsRampContribution)
        {
            state.NextCellId = -1;
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            TickSourceStall(proxy, ref state, deltaTime);
            proxy.NavigationState = state;
            return;
        }

        bool wasTracking = state.IsTracking;
        Vector3 trackingVelocity = default;
        Vector3 trackingFacingDirection = default;
        bool trackingHit = false;
        if (enableTargetTracking)
        {
            trackingHit = EnemyTargetTracker.TryEvaluate(
                proxy,
                in path,
                currentCellId,
                trackingPathScratch,
                flowFields,
                heightfield,
                settings,
                currentTime,
                ref state,
                out trackingVelocity,
                out trackingFacingDirection);
        }
        if (!enableTargetTracking)
            state.ExitTracking();

        if (wasTracking != state.IsTracking)
        {
            state.Avoidance.Reset();
            if (CanLogUnitEvents)
            {
                EnemyNavigationLog.Event(
                    "Nav.Tracking",
                    $"unit={proxy.UnitId} " +
                    (state.IsTracking ? "enter" : "exit"));
            }
        }

        UpdateTrackingFacingIntent(
            proxy,
            ref state,
            trackingHit,
            trackingFacingDirection,
            deltaTime);

        if (trackingHit)
        {
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, trackingVelocity,
                currentTime, deltaTime, settings);
            TickSourceStall(proxy, ref state, deltaTime);
            proxy.NavigationState = state;
            return;
        }

        if (!enableFlowConsumption)
        {
            state.NextCellId = -1;
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, Vector3.zero,
                currentTime, deltaTime, settings);
            proxy.NavigationState = state;
            return;
        }

        bool readPublishedNext =
            EnemyFlowFieldPathReader.TryReadNextCell(
                in path,
                proxy.BodyType,
                currentCellId,
                flowFields,
                out int nextCellId) &&
            nextCellId >= 0;
        bool usingTemporarySourceNext = false;
        if (readPublishedNext)
        {
            state.ClearSourceTemporaryNext();
        }
        else if (state.IsOnSourceCell &&
                 state.HasSourceTemporaryNextCell &&
                 state.SourceTemporaryForCell == currentCellId)
        {
            nextCellId = state.SourceTemporaryNextCell;
            usingTemporarySourceNext = true;
        }

        if (nextCellId < 0)
        {
            state.NextCellId = -1;
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            TickSourceStall(proxy, ref state, deltaTime);
            proxy.NavigationState = state;
            return;
        }

        state.NextCellId = nextCellId;
        if (!heightfield.TryGetCellWorld(nextCellId, out Vector3 nextPoint))
        {
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            TickSourceStall(proxy, ref state, deltaTime);
            proxy.NavigationState = state;
            return;
        }

        Vector3 direction = nextPoint - proxy.WorldPosition;
        direction.y = 0f;
        float directionSqr = direction.sqrMagnitude;
        if (directionSqr <= 1e-8f)
        {
            state.Funnel.Reset();
            state.FlowTargetY = 0f;
            state.FlowVerticalVelocity = 0f;
            Vector3 groundingVelocity =
                ResolveGroundingVelocity(proxy, ref state);
            EnemyVelocityComposer.ComposeAndWrite(
                proxy, ref state, groundingVelocity,
                currentTime, deltaTime, settings);
            TickSourceStall(proxy, ref state, deltaTime);
            proxy.NavigationState = state;
            return;
        }

        direction *= 1f / Mathf.Sqrt(directionSqr);
        float targetY = 0f;
        float verticalSpeed;
        if (hasDirectSupport)
        {
            float nextTargetY =
                nextPoint.y + settings.flowRootHeightOffset;
            float currentSupportY =
                directSupportY + settings.flowRootHeightOffset;
            targetY = Mathf.Max(nextTargetY, currentSupportY);
            verticalSpeed = ResolveFlowVerticalSpeed(
                proxy.WorldPosition.y, targetY);
            state.HasVerticalSupport = true;
            state.VerticalFallActive = false;
        }
        else
        {
            verticalSpeed = ResolveFallVerticalSpeed();
            state.HasVerticalSupport = false;
            state.VerticalFallActive = true;
        }
        state.FlowTargetY = targetY;
        state.FlowVerticalVelocity = verticalSpeed;
        Vector3 targetVelocity = new Vector3(
            direction.x * settings.maxSpeed,
            verticalSpeed,
            direction.z * settings.maxSpeed);
        if (enableFunnelStraightening &&
            !usingTemporarySourceNext)
        {
            if (funnelProcessor.UpdateIfDue(
                    proxy,
                    in path,
                    currentCellId,
                    flowFields,
                    heightfield,
                    settings,
                    currentTime,
                    targetVelocity,
                    ref state))
            {
                frameFunnelRefreshCount++;
                if (CanLogUnitEvents)
                {
                    EnemyNavigationLog.Event(
                        "Nav.Funnel",
                        $"unit={proxy.UnitId} " +
                        $"ok={funnelProcessor.LastRefreshSucceeded} " +
                        $"targetDeg=" +
                        GetPlanarSignedAngle(
                            targetVelocity,
                            state.Funnel.TargetWorldDirection)
                            .ToString("F2") +
                        $" appliedDeg=" +
                        GetPlanarSignedAngle(
                            targetVelocity,
                            state.Funnel.AppliedWorldDirection)
                            .ToString("F2") +
                        $" targetYaw=" +
                        GetPlanarYawDegrees(
                            state.Funnel.TargetWorldDirection)
                            .ToString("F2") +
                        $" appliedYaw=" +
                        GetPlanarYawDegrees(
                            state.Funnel.AppliedWorldDirection)
                            .ToString("F2") +
                        $" start={state.Funnel.StartCellId} " +
                        $"end={state.Funnel.EndCellId}");
                }
            }
        }
        else
        {
            state.Funnel.Reset();
        }
        EnemyVelocityComposer.ComposeAndWrite(
            proxy, ref state, targetVelocity,
            currentTime, deltaTime, settings);
        TickSourceStall(proxy, ref state, deltaTime);
        proxy.NavigationState = state;
    }

    /// <summary>
    /// 追踪只写朝向意图。退出追踪时保留最后方向，并按独立时长淡回移动方向；
    /// 代理仍是最终 Yaw 的唯一写者。
    /// </summary>
    private void UpdateTrackingFacingIntent(
        EnemyProxy proxy,
        ref EnemyNavigationState state,
        bool trackingActive,
        Vector3 targetDirection,
        float deltaTime)
    {
        if (trackingActive)
        {
            Vector3 planar = new Vector3(
                targetDirection.x, 0f, targetDirection.z);
            if (planar.sqrMagnitude > 1e-8f)
            {
                state.HasFacingIntent = true;
                state.FacingWorldDirection = planar.normalized;
            }
        }

        float duration = trackingActive
            ? settings.trackingFacingBlendInSeconds
            : settings.trackingFacingBlendOutSeconds;
        float targetBlend = trackingActive ? 1f : 0f;
        state.FacingBlend = Mathf.MoveTowards(
            state.FacingBlend,
            targetBlend,
            deltaTime / Mathf.Max(0.01f, duration));

        if (!trackingActive && state.FacingBlend <= 1e-5f)
        {
            state.FacingBlend = 0f;
            state.HasFacingIntent = false;
        }

        proxy.SetFacingIntent(
            state.HasFacingIntent,
            state.FacingWorldDirection,
            state.FacingBlend);
    }

    /// <summary>
    /// Path 已结束或暂时没有下一格时，不再产生水平位移。真实支撑仍存在时向支撑面 Y
    /// 收敛；没有真实支撑时输出下坠目标，避免吸附格或旧高度把代理悬空冻结。
    /// </summary>
    private Vector3 ResolveGroundingVelocity(
        EnemyProxy proxy,
        ref EnemyNavigationState state)
    {
        state.FlowTargetY = 0f;
        state.FlowVerticalVelocity = 0f;
        if (heightfield == null || !heightfield.IsReady)
            return Vector3.zero;

        float queryY =
            proxy.WorldPosition.y + settings.flowGroundSearchHeight;
        float surfaceY = heightfield.SampleHeight(
            proxy.WorldPosition.x,
            queryY,
            proxy.WorldPosition.z);
        bool snapSupport = false;
        if (float.IsNaN(surfaceY))
        {
            float snapRadius = Mathf.Max(
                heightfield.CellSpacing,
                settings.positionSnapRadius);
            if (heightfield.TrySnapNearest(
                    new Vector3(
                        proxy.WorldPosition.x,
                        queryY,
                        proxy.WorldPosition.z),
                    snapRadius,
                    proxy.BodyType,
                    out int _,
                    out Vector3 surface))
            {
                surfaceY = surface.y;
                snapSupport = true;
            }
            else
            {
                ObserveGroundingDiagnostics(
                    ref state,
                    false,
                    false,
                    true);
                state.HasVerticalSupport = false;
                state.VerticalFallActive = true;
                float fallSpeed = ResolveFallVerticalSpeed();
                state.FlowVerticalVelocity = fallSpeed;
                return new Vector3(0f, fallSpeed, 0f);
            }
        }

        ObserveGroundingDiagnostics(
            ref state,
            surfaceY >
                proxy.WorldPosition.y + settings.flowVerticalHeightEpsilon,
            snapSupport,
            false);
        float targetY = surfaceY + settings.flowRootHeightOffset;
        float verticalSpeed = ResolveFlowVerticalSpeed(
            proxy.WorldPosition.y, targetY);
        state.FlowTargetY = targetY;
        state.FlowVerticalVelocity = verticalSpeed;
        state.HasVerticalSupport = true;
        state.VerticalFallActive = false;
        return new Vector3(0f, verticalSpeed, 0f);
    }

    private float ResolveFlowVerticalSpeed(
        float currentY,
        float targetY)
    {
        float heightError = targetY - currentY;
        if (Mathf.Abs(heightError) <=
            settings.flowVerticalHeightEpsilon)
            return 0f;

        return Mathf.Clamp(
            heightError * settings.flowVerticalResponseGain,
            -settings.maxVerticalSpeed,
            settings.maxVerticalSpeed);
    }

    private float ResolveFallVerticalSpeed()
    {
        return -Mathf.Max(0f, settings.fallTerminalSpeed);
    }

    private static float GetFunnelAppliedDegrees(
        in EnemyNavigationState state)
    {
        return GetPlanarSignedAngle(
            state.LastSteeringVelocity,
            state.Funnel.AppliedWorldDirection);
    }

    private static float GetPlanarSignedAngle(
        Vector3 from,
        Vector3 to)
    {
        Vector3 planarFrom = new Vector3(from.x, 0f, from.z);
        Vector3 planarTo = new Vector3(to.x, 0f, to.z);
        if (planarFrom.sqrMagnitude <= 1e-8f ||
            planarTo.sqrMagnitude <= 1e-8f)
            return 0f;
        return Vector3.SignedAngle(planarFrom, planarTo, Vector3.up);
    }

    private static float GetPlanarYawDegrees(Vector3 direction)
    {
        if (direction.x * direction.x + direction.z * direction.z <= 1e-8f)
            return 0f;
        return Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
    }

    private bool TryResolveCurrentCell(
        Vector3 position,
        int bodyType,
        out int cellId,
        out bool hasDirectSupport,
        out float directSupportY,
        out bool belowSurface,
        out bool snapSupport,
        out bool noSupportFall)
    {
        cellId = -1;
        hasDirectSupport = false;
        directSupportY = float.NaN;
        belowSurface = false;
        snapSupport = false;
        noSupportFall = false;
        if (heightfield == null || !heightfield.IsReady ||
            bodyType < 0 || bodyType >= heightfield.BodyTypeCount)
            return false;

        float queryY = position.y + settings.flowGroundSearchHeight;
        float sampledSurfaceY = heightfield.SampleHeight(
            position.x, queryY, position.z);
        belowSurface =
            !float.IsNaN(sampledSurfaceY) &&
            sampledSurfaceY >
                position.y + settings.flowVerticalHeightEpsilon;
        if (!float.IsNaN(sampledSurfaceY))
        {
            hasDirectSupport = true;
            directSupportY = sampledSurfaceY;
            int resolved = heightfield.ResolveCell(
                position.x, sampledSurfaceY, position.z);
            if (resolved >= 0 &&
                HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits,
                    heightfield.MoveBitsByteOffset(bodyType),
                    resolved))
            {
                cellId = resolved;
                return true;
            }
        }

        float snapRadius = Mathf.Max(
            heightfield.CellSpacing,
            settings.positionSnapRadius);
        bool snapped = heightfield.TrySnapNearest(
            new Vector3(position.x, queryY, position.z),
            snapRadius,
            bodyType,
            out int snappedCell,
            out Vector3 surface);
        if (snapped)
        {
            cellId = snappedCell;
            hasDirectSupport = true;
            directSupportY = surface.y;
            belowSurface =
                surface.y >
                position.y + settings.flowVerticalHeightEpsilon;
            snapSupport = true;
        }
        else
        {
            noSupportFall = true;
        }
        return snapped;
    }

    private void ObserveGroundingDiagnostics(
        ref EnemyNavigationState state,
        bool belowSurface,
        bool snapSupport,
        bool noSupportFall)
    {
        if (belowSurface && !state.WasBelowSurface)
            BelowSurfaceRecoveryCount++;
        if (snapSupport && !state.WasSnapSupport)
            SnapSupportCount++;
        if (noSupportFall && !state.WasNoSupportFall)
            NoSupportFallCount++;

        state.WasBelowSurface = belowSurface;
        state.WasSnapSupport = snapSupport;
        state.WasNoSupportFall = noSupportFall;
    }

    private static string DescribeRoute(
        bool hasRoute,
        int targetIndex,
        string edgeBandId)
    {
        if (!hasRoute) return "<none>";
        return string.IsNullOrEmpty(edgeBandId)
            ? $"target{targetIndex}:direct"
            : $"target{targetIndex}:edge[{edgeBandId}]";
    }

    #endregion

    #region Source 格停驻

    private void UpdateSourceIdentity(
        ref EnemyNavigationState state,
        in EnemyAIPath path,
        int bodyType,
        int currentCellId,
        float currentTime)
    {
        if (path.HasEdge &&
            flowFields.IsSourceCell(
                path.EdgeBandId,
                bodyType,
                currentCellId))
        {
            state.MarkSource(currentCellId, path.EdgeBandId);
            RefreshSourceRampContributionNeed(
                ref state,
                path.EdgeBandId,
                bodyType,
                currentCellId,
                currentTime);
            return;
        }

        bool wasOnSourceCell = state.IsOnSourceCell;
        state.MarkNotSource();
        if (wasOnSourceCell)
        {
            state.BeginSourceAvoidanceRamp(
                currentTime,
                settings.sourceExitAvoidanceRampSeconds);
        }
    }

    private void RefreshSourceRampContributionNeed(
        ref EnemyNavigationState state,
        string edgeBandId,
        int bodyType,
        int sourceCellId,
        float currentTime)
    {
        int heightRevision = heightfield.HeightRevision;
        if (currentTime < state.NextSourceRampCheckTime &&
            heightRevision == state.SourceRampHeightRevision)
            return;

        state.NextSourceRampCheckTime = currentTime + 0.2f;
        state.SourceRampHeightRevision = heightRevision;

        bool connected = flowFields.TryGetSourceConnectionTarget(
            edgeBandId,
            bodyType,
            sourceCellId,
            out int temporaryNextCell);
        if (!connected)
        {
            state.SourceWaitingForConnection = true;
            state.SourceNeedsRampContribution = true;
            state.ClearSourceTemporaryNext();
            state.Avoidance.Reset();
            return;
        }

        state.SourceNeedsRampContribution = false;
        state.SourceWaitingForConnection = false;
        state.SetSourceTemporaryNext(
            sourceCellId,
            temporaryNextCell);
    }

    private void TickSourceStall(
        EnemyProxy proxy,
        ref EnemyNavigationState state,
        float deltaTime)
    {
        if (!enableSourceStallSignal ||
            !settings.reportSourceStall ||
            !state.IsOnSourceCell ||
            !state.SourceNeedsRampContribution ||
            state.SourceCellId < 0 ||
            string.IsNullOrEmpty(state.SourceEdgeBandId))
        {
            state.ResetStallProgress();
            return;
        }

        Vector3 offset =
            proxy.WorldPosition - state.StallAnchorPosition;
        offset.y = 0f;
        float threshold = settings.sourceStallDisplacement;
        bool establishmentFrame =
            !state.HasStallAnchor ||
            offset.sqrMagnitude >= threshold * threshold;
        if (establishmentFrame)
        {
            state.HasStallAnchor = true;
            state.StallAnchorPosition = proxy.WorldPosition;
            state.SourceStallElapsedSeconds = 0f;
            state.SourceStallReported = false;
            return;
        }

        state.SourceStallElapsedSeconds += deltaTime;
        if (state.SourceStallReported ||
            state.SourceStallElapsedSeconds <
                settings.sourceStallSeconds)
            return;

        state.SourceStallReported = true;
        // 回调可直接调用 EnemyManager.Kill；先把 Source 身份写回代理，
        // 保证下一帧死亡交割仍能拿到正确的 SourceCell / EdgeBand。
        proxy.NavigationState = state;
        SourceStallSignalCount++;
        if (CanLogUnitEvents)
        {
            EnemyNavigationLog.Event(
                "Nav.SourceStall",
                $"unit={proxy.UnitId} cell={state.SourceCellId} " +
                $"edge={state.SourceEdgeBandId}");
        }
        if (sourceStallSink == null)
        {
            if (enableLogs && !warnedMissingSourceStallSink)
            {
                warnedMissingSourceStallSink = true;
                Debug.LogWarning(
                    $"[{nameof(EnemyNavigationController)}] 检测到源格停驻，" +
                    "但未配置 IEnemySourceStallSink，牺牲信号不会触发死亡。",
                    this);
            }
            return;
        }

        try
        {
            sourceStallSink.OnEnemySourceStall(
                proxy,
                state.SourceCellId,
                state.SourceEdgeBandId);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception, this);
        }
    }

    #endregion

    #region 引用

    private void CacheReferences()
    {
        if (flowFields == null)
            flowFields = FindObjectOfType<FlowFieldService>();
        if (heightfield == null)
            heightfield = FindObjectOfType<ArenaHeightfield>();
        if (spatialHash == null)
            spatialHash = FindObjectOfType<SpatialHashManager>();

        if (sourceStallSinkSource != null)
            sourceStallSink = sourceStallSinkSource as IEnemySourceStallSink;
        if (sourceStallSinkSource != null && sourceStallSink == null &&
            enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnemyNavigationController)}] sourceStallSinkSource " +
                "没有实现 IEnemySourceStallSink。",
                this);
        }
    }

    private bool EnsureReady()
    {
        if (settings == null)
            return false;
        if (flowFields == null || heightfield == null)
            CacheReferences();

        bool ready = flowFields != null &&
                     heightfield != null &&
                     heightfield.IsReady;
        if (!ready && enableLogs && !warnedMissingReferences)
        {
            warnedMissingReferences = true;
            Debug.LogWarning(
                $"[{nameof(EnemyNavigationController)}] 缺少 FlowFieldService " +
                "或未就绪的 ArenaHeightfield，导航后处理暂停。",
                this);
        }
        else if (ready)
        {
            warnedMissingReferences = false;
        }
        return ready;
    }

    #endregion
}
