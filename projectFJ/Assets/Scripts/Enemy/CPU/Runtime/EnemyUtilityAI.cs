using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

/// <summary>
/// Utility AI 初版：按单位当前格身份选择一条高层 <see cref="EnemyAIPath"/>。
/// <para>
/// 决策流程固定为：
/// 1. 按代理独立冷却决定是否重算；当前 Path 的目标不可攻击或 Edge 查询关闭时强制绕过冷却。
/// 2. 解析当前格并分派：边缘带格只比较 Direct 目标；Source 格锁定所属 EdgeIngress 并保留
///    旧目标；普通格先选最终 Target，再在该 Target 的全部 Path 候选中选 Direct 或 EdgeIngress。
/// 3. 所有评分分项归一化到 [0,1]；每个 Target / Path 再按实际启用权重之和归一化，
///    避免关闭某个权重时改变总分尺度。
/// 4. 只向代理写 CurrentPath。期望速度、避障、朝向和攻击分别留给后续导航/战斗阶段。
/// </para>
/// <para>
/// 这里不是行为树或 GOAP：没有动作前提/效果搜索，也不产生终端动作；Utility 只做有限候选的
/// 路线选择。目标状态、流场可达性与拥挤快照都是每轮重新读取的输入。
/// </para>
/// </summary>
[DisallowMultipleComponent]
public sealed class EnemyUtilityAI : MonoBehaviour, IEnemyAIController
{
    static readonly ProfilerMarker CrowdRefreshMarker =
        new ProfilerMarker("UtilityAI.Tick.RefreshCrowd");
    static readonly ProfilerMarker DecisionScanMarker =
        new ProfilerMarker("UtilityAI.Tick.DecisionScan");
    static readonly ProfilerMarker ScanTrackEdgeMarker =
        new ProfilerMarker("UtilityAI.Scan.TrackEdgeBandEntry");
    static readonly ProfilerMarker ScanPathAvailabilityMarker =
        new ProfilerMarker("UtilityAI.Scan.CurrentPathIsUnavailable");
    static readonly ProfilerMarker ScanResolvePositionMarker =
        new ProfilerMarker("UtilityAI.Scan.ResolvePosition");
    static readonly ProfilerMarker ResolveEnsureReadyMarker =
        new ProfilerMarker("UtilityAI.Resolve.EnsureReady");
    static readonly ProfilerMarker ResolveSampleHeightMarker =
        new ProfilerMarker("UtilityAI.Resolve.SampleHeight");
    static readonly ProfilerMarker ResolveCellMarker =
        new ProfilerMarker("UtilityAI.Resolve.ResolveCell");
    static readonly ProfilerMarker ResolveMoveableCheckMarker =
        new ProfilerMarker("UtilityAI.Resolve.MoveableCheck");
    static readonly ProfilerMarker ResolveSnapNearestMarker =
        new ProfilerMarker("UtilityAI.Resolve.SnapNearest");
    static readonly ProfilerMarker ScanTargetObservationMarker =
        new ProfilerMarker("UtilityAI.Scan.TargetObservation");
    static readonly ProfilerMarker ProxyDecisionMarker =
        new ProfilerMarker("UtilityAI.DecideProxy");
    static readonly ProfilerMarker BuildCandidatesMarker =
        new ProfilerMarker("UtilityAI.BuildTargetPathCandidates");
    static readonly ProfilerMarker DirectRouteQueryMarker =
        new ProfilerMarker("UtilityAI.QueryDirectRoute");
    static readonly ProfilerMarker EdgeRouteQueryMarker =
        new ProfilerMarker("UtilityAI.QueryEdgeRoute");
    static readonly ProfilerMarker SourceRouteQueryMarker =
        new ProfilerMarker("UtilityAI.QuerySourceRoute");
    static readonly ProfilerMarker ScoreTargetsMarker =
        new ProfilerMarker("UtilityAI.ScoreTargets");
    static readonly ProfilerMarker ChoosePathMarker =
        new ProfilerMarker("UtilityAI.ScorePaths");

    #region 配置与运行时状态

    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs;

    [SerializeField, Tooltip("每个单位每次真正执行路径决策时，输出全部目标、路径候选、失败原因与评分明细。")]
    private bool logDecisionDetails;

    [Header("引用")]
    [SerializeField, Tooltip("Utility 评分、归一化与查询尺度；为空时 AI 不决策。")]
    private EnemyAISettings settings;

    [SerializeField, Tooltip("目标/Edge 流场定义、路线查询与格身份的数据源。")]
    private FlowFieldService flowFields;

    [SerializeField, Tooltip("世界位置 → 格、体型可移动位与格间距的数据源。")]
    private ArenaHeightfield heightfield;

    [SerializeField, Tooltip("目标周围现有密度的单位空间哈希；未配置时只保留路径/需求评分。")]
    private SpatialHashManager spatialHash;

    [Header("目标")]
    [Tooltip("AI 参与评分的 EnemyTarget 列表；内部以 targetId 与流场目标目录对齐")]
    [SerializeField] private FlowFieldTargetProvider[] targetProviders =
        Array.Empty<FlowFieldTargetProvider>();

    // 这些容器只作主线程串行查询的复用缓冲，避免每个代理、每个候选反复分配。
    // 四段路径缓冲会被 TryGetEdgeTargetRouteCostAtCell 整体覆盖；调用期间不可重入。
    private readonly List<int> sourceLeg = new List<int>(256);
    private readonly List<int> handoffLeg = new List<int>(32);
    private readonly List<int> edgeLeg = new List<int>(128);
    private readonly List<int> targetLeg = new List<int>(256);
    private readonly HashSet<int> seenTargetIndices = new HashSet<int>();
    private readonly HashSet<string> seenEdgeBandIds =
        new HashSet<string>(StringComparer.Ordinal);
    private readonly List<TargetBinding> targetBindings = new List<TargetBinding>();
    private readonly HashSet<string> seenTargetIds =
        new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<PathDemandKey, int> pathDemandCounts =
        new Dictionary<PathDemandKey, int>();
    private readonly List<PathCandidate> pathCandidates =
        new List<PathCandidate>(32);
    private readonly List<TargetChoice> targetChoices =
        new List<TargetChoice>(8);
    private static readonly Comparison<TargetChoice> TargetChoiceComparison =
        CompareTargetChoices;
    private bool warnedMissingReferences;
    private bool warnedTargetBinding;
    private bool targetBindingsInitialized;
    private float nextCrowdRefreshTime;
    private int totalActiveEnemies;
    private NativeList<int> densityCandidates;
    private bool enablePerformanceProfiling;

    /// <summary>benchmark 用：只记录本帧 AI Tick 的 CPU 纳秒值，不开启日志。</summary>
    public bool PerformanceProfilingEnabled
    {
        get => enablePerformanceProfiling;
        set
        {
            enablePerformanceProfiling = value;
            if (!value) LastTickNanoseconds = 0L;
        }
    }

    public long LastTickNanoseconds { get; private set; }

    #endregion

    #region 候选数据模型

    /// <summary>
    /// 场景目标与流场目录的缓存绑定。前四个字段是静态身份；最后两个计数字段属于周期性拥挤快照。
    /// </summary>
    private sealed class TargetBinding
    {
        public FlowFieldTargetProvider Provider;
        public ITarget Target;
        public string TargetId;
        public int FlowTargetIndex;
        public int NearbyEnemyCount;
        public int PriorSelectedCount;
    }

    /// <summary>按流场目标下标读取当前已绑定目标的实时位置；不重新选择目标。</summary>
    public bool TryGetTargetPosition(int targetIndex, out Vector3 position)
    {
        position = default;
        EnsureTargetBindings();
        for (int i = 0; i < targetBindings.Count; i++)
        {
            TargetBinding binding = targetBindings[i];
            if (binding.FlowTargetIndex != targetIndex ||
                binding.Provider == null)
                continue;

            position = binding.Provider.TargetPosition;
            return !float.IsNaN(position.x) &&
                   !float.IsInfinity(position.x) &&
                   !float.IsNaN(position.y) &&
                   !float.IsInfinity(position.y) &&
                   !float.IsNaN(position.z) &&
                   !float.IsInfinity(position.z);
        }
        return false;
    }

    /// <summary>
    /// 路径需求统计键。体型必须参与身份，因为同 Target/Edge 文本身份在不同体型下有独立流场；
    /// EdgeBandId=null 明确表示 Direct 路径。
    /// </summary>
    private readonly struct PathDemandKey : IEquatable<PathDemandKey>
    {
        public readonly int bodyType;
        public readonly int targetIndex;
        public readonly string edgeBandId;

        public PathDemandKey(int bodyType, in EnemyAIPath path)
        {
            this.bodyType = bodyType;
            targetIndex = path.TargetIndex;
            edgeBandId = path.EdgeBandId;
        }

        public bool Equals(PathDemandKey other)
        {
            return bodyType == other.bodyType &&
                   targetIndex == other.targetIndex &&
                   string.Equals(
                       edgeBandId, other.edgeBandId, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is PathDemandKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = bodyType;
                hash = hash * 397 ^ targetIndex;
                hash = hash * 397 ^
                       StringComparer.Ordinal.GetHashCode(edgeBandId ?? string.Empty);
                return hash;
            }
        }
    }

    /// <summary>
    /// 一条 Path 候选。Direct 只有连通时才进入候选；每个同体型 EdgeIngress 无论是否完整连通
    /// 都必须进入候选。CostOpportunity 与 DemandPressure 都是 [0,1]，前者越大越优。
    /// </summary>
    private struct PathCandidate
    {
        public EnemyAIPath Path;
        public long Cost;
        public float NormalizedCost;
        public float CostOpportunity;
        public int PriorSelectedCount;
        public float DemandPressure;
        public float TargetEdgeDistance;
        public float TargetEdgeInteraction;
        public bool EdgeSourceReachable;
        public bool EdgeConnected;
        public float SelectionJitter;
        public float SelectionScore;
        public float RankingScore;
        public float AssignmentWeight;
        public float AssignmentBucket;
        public int RandomStreamKey;
    }

    /// <summary>
    /// 第一阶段的目标候选。FirstPath/PathCount 指向共享 pathCandidates 中的连续区间，
    /// 第二阶段只在该区间内为该目标比较路线。
    /// </summary>
    private struct TargetChoice
    {
        public TargetBinding Binding;
        public EnemyTargetStatus Status;
        public int FirstPath;
        public int PathCount;
        public float BestCostOpportunity;

        // 以下字段保留评分与选择快照：Baseline/各项压力只用于日志，Score 与 RankingScore
        // 参与本次目标选择。
        public float BaselineValue;
        public float DamageProgress;
        public float DemandPressure;
        public float DensityPressure;
        public float Stickiness;
        public float Score;
        public float SelectionNoise;
        public float RankingScore;
        public float WeightSum;
    }

    #endregion

    #region 公共只读属性与生命周期

    public EnemyAISettings Settings => settings;
    public FlowFieldService FlowFields => flowFields;
    public ArenaHeightfield Heightfield => heightfield;
    public int TargetCount => targetBindings.Count;

    /// <summary>benchmark 用：不修改资产，只在运行时控制完整决策日志。</summary>
    public bool DecisionDetailsLoggingEnabled
    {
        get => logDecisionDetails;
        set => logDecisionDetails = value;
    }

    private void Awake()
    {
        densityCandidates = new NativeList<int>(64, Allocator.Persistent);
        CacheReferences();
    }

    private void OnDestroy()
    {
        if (densityCandidates.IsCreated)
            densityCandidates.Dispose();
    }

    #endregion

    #region Tick 与决策分派

    /// <summary>
    /// 每个管理器帧的唯一入口。
    /// <para>
    /// 共享拥挤快照按 crowdRefreshIntervalSeconds 刷新；单代理决策按自己的
    /// AIDecisionElapsedSeconds 判断，两者互不绑定。UnitId 只作诊断与确定性随机流键；
    /// 所有跨帧业务状态写在代理对象上，activeProxies 下标只在本帧循环内使用。
    /// </para>
    /// </summary>
    public void Tick(ArraySegment<EnemyProxy> activeProxies)
    {
        long startedTimestamp = enablePerformanceProfiling
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        EnsureTargetBindings();
        if (settings == null || targetBindings.Count == 0 || !EnsureReady())
        {
            RecordTickDuration(startedTimestamp);
            return;
        }

        if (Time.time >= nextCrowdRefreshTime)
        {
            using (CrowdRefreshMarker.Auto())
                RefreshCrowdMetrics(activeProxies);
        }

        float deltaTime = Time.deltaTime;
        using (DecisionScanMarker.Auto())
        {
            for (int i = 0; i < activeProxies.Count; i++)
            {
                EnemyProxy proxy = activeProxies[i];
                if (proxy == null || !proxy.Alive || proxy.KillPending)
                    continue;

                proxy.AdvanceAIDecisionClock(deltaTime);
                using (ScanTrackEdgeMarker.Auto())
                    TrackEdgeBandEntry(proxy);
                bool forced;
                using (ScanPathAvailabilityMarker.Auto())
                    forced = CurrentPathIsUnavailable(proxy);
                if (forced)
                {
                    if (logDecisionDetails)
                    {
                        Debug.Log(
                            $"[{nameof(EnemyUtilityAI)}] Unit={proxy.UnitId} 当前 Path=" +
                            $"{DescribePath(proxy.CurrentPath)} 已不可用，绕过冷却立即重算。",
                            this);
                    }
                    proxy.RequestAIDecision();
                }

                bool intervalElapsed =
                    proxy.AIDecisionElapsedSeconds >=
                    settings.decisionIntervalSeconds;
                if (!proxy.AIDecisionRequested && !intervalElapsed)
                    continue;

                using (ProxyDecisionMarker.Auto())
                    DecideForProxy(proxy);
                proxy.MarkAIDecisionEvaluated();
            }
        }
        RecordTickDuration(startedTimestamp);
    }

    private void RecordTickDuration(long startedTimestamp)
    {
        if (!enablePerformanceProfiling || startedTimestamp == 0L)
            return;
        long elapsed =
            System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;
        LastTickNanoseconds = (long)(elapsed *
            (1e9 / System.Diagnostics.Stopwatch.Frequency));
    }

    /// <summary>
    /// 每帧只做轻量格观测；只有格号变化时才查询完整的格身份。
    /// 首次从非边缘格进入边缘格时请求立即重决策，避免旧 Edge Path 在冷却期内
    /// 让导航层停在边缘入口。位置暂时无法解析时保留上次状态，避免瞬态重复触发。
    /// </summary>
    private void TrackEdgeBandEntry(EnemyProxy proxy)
    {
        int cellId;
        bool resolved;
        using (ScanResolvePositionMarker.Auto())
        {
            resolved = TryResolvePosition(
                proxy.WorldPosition,
                proxy.BodyType,
                out cellId);
        }
        if (!resolved)
            return;

        if (cellId == proxy.AILastObservedCellId)
            return;

        if (!TryGetCellIdentityAtCell(
                cellId,
                proxy.BodyType,
                out EnemyAICellIdentity identity))
            return;

        if (proxy.ObserveAICellIdentity(
                cellId, identity.IsEdgeBandCell))
        {
            if (logDecisionDetails)
            {
                Debug.Log(
                    $"[{nameof(EnemyUtilityAI)}] Unit={proxy.UnitId} " +
                    $"进入边缘格 {cellId}，绕过决策冷却立即重算。",
                    this);
            }
            proxy.RequestAIDecision();
        }
    }

    /// <summary>
    /// 当前 Path 的最终目标若被移除、状态失效、不可攻击，或其 Edge 查询被关闭，
    /// 则请求立即决策。
    /// 它与 <see cref="TrackEdgeBandEntry"/> 的首次边缘格进入并列为强制绕过冷却的来源；
    /// 其他环境变化只影响下一次正常决策的评分。
    /// </summary>
    private bool CurrentPathIsUnavailable(EnemyProxy proxy)
    {
        EnemyAIPath path = proxy.CurrentPath;
        if (!path.HasValue) return false;
        if (path.HasEdge &&
            !flowFields.IsEdgeBandQueryEnabled(path.EdgeBandId))
            return true;
        bool found;
        EnemyAITargetObservation target;
        using (ScanTargetObservationMarker.Auto())
        {
            found = TryGetEnemyTargetObservation(
                path.TargetIndex, out target);
        }
        if (!found) return true;
        return !target.IsSelectable;
    }

    /// <summary>
    /// 路径确认守卫。Direct 路径不读取 Edge 开关；带 Edge 的路径必须在提交前
    /// 再次确认注册项仍允许 AI 查询。
    /// </summary>
    private bool IsPathQueryAvailable(in EnemyAIPath path)
    {
        return !path.HasEdge ||
               (flowFields != null &&
                flowFields.IsEdgeBandQueryEnabled(path.EdgeBandId));
    }

    /// <summary>
    /// 先解析格身份，再做三路分派。顺序有意设置为边缘带 → Source → 普通格：
    /// 若特殊身份重叠，进入边缘带后的局部语义优先，避免单位在边缘上重新选择 Edge。
    /// 位置或身份无法解析时清空 Path，让导航后处理明确进入“无路线”状态。
    /// </summary>
    private void DecideForProxy(EnemyProxy proxy)
    {
        if (!TryResolvePosition(
                proxy.WorldPosition, proxy.BodyType, out int cellId) ||
            !TryGetCellIdentityAtCell(
                cellId, proxy.BodyType, out EnemyAICellIdentity identity))
        {
            if (logDecisionDetails)
            {
                StringBuilder log = BeginDecisionLog(proxy, cellId, "RESOLVE");
                log.AppendLine("位置无法解析到该体型的可移动格，清空 Path。");
                EmitDecisionLog(log);
            }
            proxy.ClearPath();
            return;
        }

        if (identity.IsEdgeBandCell)
        {
            ChooseTargetAndPath(proxy, cellId, directOnly: true);
            return;
        }

        if (identity.IsSourceCell)
        {
            ChooseSourcePath(proxy, cellId, in identity);
            return;
        }

        ChooseTargetAndPath(proxy, cellId, directOnly: false);
    }

    #endregion

    #region Source 格决策

    /// <summary>
    /// Source 格阶段不再执行目标评分：
    /// - EdgeIngress 固定为当前 Source 场所属 EdgeIngress；旧 Path 的 Edge 在仍命中当前格时优先保留。
    /// - 旧 Target 不参与本阶段路线查询，但仍保存在 Path 中，作为进入边缘带后的选择先验。
    /// - 只有旧 Target 已失效时才退化为第一个有效目标，不能把 Target 置空而丢失跨阶段信息。
    /// </summary>
    private void ChooseSourcePath(
        EnemyProxy proxy,
        int cellId,
        in EnemyAICellIdentity identity)
    {
        EnemyAIPath previous = proxy.CurrentPath;
        StringBuilder log = BeginDecisionLog(proxy, cellId, "SOURCE");
        log?.Append("上一 Path=");
        log?.AppendLine(DescribePath(previous));
        log?.Append("SourceEdgeBandId=");
        log?.Append(identity.SourceEdgeBandId ?? "-");
        log?.AppendLine("；Source 格阶段不重新评分最终目标。");

        string edgeBandId = null;
        if (previous.HasEdge &&
            flowFields.IsSourceCell(
                previous.EdgeBandId, proxy.BodyType, cellId))
        {
            edgeBandId = previous.EdgeBandId;
            log?.Append("保留上一 Edge=");
            log?.AppendLine(edgeBandId);
        }
        else if (!string.IsNullOrEmpty(identity.SourceEdgeBandId))
        {
            edgeBandId = identity.SourceEdgeBandId;
            log?.Append("采用格身份 Edge=");
            log?.AppendLine(edgeBandId);
        }

        if (string.IsNullOrEmpty(edgeBandId))
        {
            log?.AppendLine("结果：当前 Source 格没有可用 Edge，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }

        if (!flowFields.IsEdgeBandQueryEnabled(edgeBandId))
        {
            log?.Append("当前 Source Edge=").Append(edgeBandId);
            log?.AppendLine(" 的 AI 查询已关闭；不采用 Edge Path，改为仅评估 Direct 路线。");
            EmitDecisionLog(log);
            ChooseTargetAndPath(proxy, cellId, directOnly: true);
            return;
        }

        TargetBinding retained = previous.HasValue
            ? FindTargetBinding(previous.TargetIndex)
            : null;
        if (retained != null)
        {
            EnemyTargetStatus status = retained.Target.GetEnemyTargetStatus();
            if (!status.Valid || !status.Attackable)
            {
                log?.Append("上一 Target=");
                log?.Append(retained.TargetId);
                log?.Append(" 不可选（Valid=");
                log?.Append(status.Valid);
                log?.Append(", Attackable=");
                log?.Append(status.Attackable);
                log?.AppendLine("）。");
                retained = null;
            }
            else
            {
                log?.Append("保留上一 Target=");
                log?.Append(retained.TargetId);
                log?.AppendLine("，作为进入边缘带后的先验。");
            }
        }
        if (retained == null)
        {
            for (int i = 0; i < targetBindings.Count; i++)
            {
                TargetBinding candidate = targetBindings[i];
                if (candidate.Provider == null) continue;
                EnemyTargetStatus status = candidate.Target.GetEnemyTargetStatus();
                if (!status.Valid || !status.Attackable) continue;
                retained = candidate;
                log?.Append("没有可保留的上一 Target，回退为首个有效 Target=");
                log?.AppendLine(retained.TargetId);
                break;
            }
        }

        if (retained == null)
        {
            log?.AppendLine("结果：没有有效目标，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }

        EnemyAIPath selected = new EnemyAIPath(
            retained.FlowTargetIndex, edgeBandId);
        if (!IsPathQueryAvailable(selected))
        {
            log?.Append("结果：Path=").Append(DescribePath(selected));
            log?.AppendLine(" 在确认时已不可用，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }
        log?.Append("结果：Path=");
        log?.AppendLine(DescribePath(selected));
        EmitDecisionLog(log);
        proxy.SetPath(selected);
    }

    #endregion

    #region Target / Path 候选与评分

    #region 目标与路径候选构建

    /// <summary>
    /// 普通格执行完整两阶段评分；边缘带格通过 <paramref name="directOnly"/> 只生成 Direct 候选。
    /// <para>
    /// 候选构建阶段先跳过不可攻击目标。Direct 只有连通时才加入；同一体型下注册的每条
    /// EdgeIngress 都必须加入，并分别标记 EdgeConnected / SourceReachable / Unreachable。
    /// 这样尚未由尸体接通边缘带的 Source 格仍然能收到单位，后续高度变化可把同一路径升级。
    /// </para>
    /// </summary>
    private void ChooseTargetAndPath(
        EnemyProxy proxy,
        int startCell,
        bool directOnly)
    {
        pathCandidates.Clear();
        targetChoices.Clear();
        StringBuilder log = BeginDecisionLog(
            proxy, startCell, directOnly ? "EDGE_BAND_DIRECT_ONLY" : "TARGET_PATH");
        log?.Append("当前 Path=");
        log?.AppendLine(DescribePath(proxy.CurrentPath));
        log?.Append("规则：Direct 仅连通入候选，所有同体型 Edge 保留；再比较 Target 与 Path。");
        log?.AppendLine();
        log?.Append("拥挤快照总活体=");
        log?.AppendLine(totalActiveEnemies.ToString());
        if (log != null)
        {
            log.Append("TargetWeights: Baseline=").Append(settings.targetBaselineWeight)
                .Append(" Damage=").Append(settings.targetHealthWeight)
                .Append(" PathCost=").Append(settings.targetPathCostWeight)
                .Append(" Demand=").Append(settings.targetGlobalDemandWeight)
                .Append(" Density=").Append(settings.targetDensityWeight)
                .Append(" Stickiness=").AppendLine(settings.targetStickinessWeight.ToString("F3"));
        }

        using (BuildCandidatesMarker.Auto())
        {
            for (int i = 0; i < targetBindings.Count; i++)
            {
                TargetBinding binding = targetBindings[i];
                if (binding.Provider == null) continue;

                EnemyTargetStatus status = binding.Target.GetEnemyTargetStatus();
                if (!status.Valid || !status.Attackable)
                {
                    log?.Append("跳过 Target[").Append(binding.FlowTargetIndex);
                    log?.Append("] ").Append(binding.TargetId);
                    log?.Append("：Valid=").Append(status.Valid);
                    log?.Append(", Attackable=").Append(status.Attackable);
                    log?.AppendLine();
                    continue;
                }

                log?.Append("Target[").Append(binding.FlowTargetIndex);
                log?.Append("] ").Append(binding.TargetId);
                log?.Append("：Valid=true, Attackable=true, HP=");
                log?.Append(status.Health.ToString("F1")).Append('/');
                log?.AppendLine(status.MaxHealth.ToString("F1"));

                int firstPath = pathCandidates.Count;
                bool directReachable;
                long directCost;
                using (DirectRouteQueryMarker.Auto())
                {
                    directReachable = TryGetDirectTargetCostAtCell(
                        startCell,
                        proxy.BodyType,
                        binding.FlowTargetIndex,
                        out directCost,
                        out _);
                }
                if (directReachable)
                {
                    AddPathCandidate(
                        new EnemyAIPath(binding.FlowTargetIndex, null),
                        directCost,
                        NormalizePathCost(directCost),
                        proxy.BodyType);
                    log?.Append("  Direct 可达：Cost=").Append(directCost);
                    log?.Append(", Normalized=");
                    log?.AppendLine(pathCandidates[pathCandidates.Count - 1]
                        .NormalizedCost.ToString("F4"));
                }
                else
                {
                    log?.AppendLine("  Direct 不可达。");
                }

                if (!directOnly)
                {
                    IReadOnlyList<FlowFieldEdgeBandInfo> edges =
                        flowFields.RegisteredEdgeBands;
                    int candidateEdgeCount = 0;
                    int reachableEdgeCount = 0;
                    int sourceOnlyEdgeCount = 0;
                    int unreachableEdgeCount = 0;
                    seenEdgeBandIds.Clear();
                    for (int edgeIndex = 0; edgeIndex < edges.Count; edgeIndex++)
                    {
                        FlowFieldEdgeBandInfo edge = edges[edgeIndex];
                        if (edge.Definition == null ||
                            !edge.Definition.aiQueryEnabled)
                        {
                            log?.Append("  跳过 Edge[").Append(edge.EdgeBandId ?? "-");
                            log?.AppendLine("]：AI 查询已关闭。");
                            continue;
                        }
                        if (edge.BodyType != proxy.BodyType)
                        {
                            log?.Append("  跳过 Edge[").Append(edge.EdgeBandId ?? "-");
                            log?.Append("]：BodyType=").Append(edge.BodyType);
                            log?.Append("，当前 BodyType=").AppendLine(proxy.BodyType.ToString());
                            continue;
                        }
                        if (string.IsNullOrEmpty(edge.EdgeBandId))
                        {
                            log?.AppendLine("  跳过注册表中的空 EdgeBandId。");
                            continue;
                        }
                        if (!seenEdgeBandIds.Add(edge.EdgeBandId))
                        {
                            log?.Append("  跳过重复 Edge=").AppendLine(edge.EdgeBandId);
                            continue;
                        }

                        candidateEdgeCount++;
                        bool edgeReachable;
                        EnemyAIEdgeTargetRouteCost routeCost;
                        using (EdgeRouteQueryMarker.Auto())
                        {
                            edgeReachable = TryGetEdgeTargetRouteCostAtCell(
                                startCell, proxy.BodyType, edge.EdgeBandId,
                                binding.FlowTargetIndex,
                                out routeCost);
                        }
                        if (!edgeReachable)
                        {
                            log?.Append("  Edge[").Append(edge.EdgeBandId);
                            log?.Append("] 不可用：Status=").Append(routeCost.Status);
                            log?.Append(", PathCost=").Append(routeCost.PathCost);
                            log?.Append("，原因=");
                            log?.AppendLine(DescribeEdgeFailure(
                                startCell,
                                proxy.BodyType,
                                edge.EdgeBandId,
                                binding.FlowTargetIndex));

                            bool sourceReachable;
                            EnemyAISourceRouteCost sourceCost;
                            using (SourceRouteQueryMarker.Auto())
                            {
                                sourceReachable = TryGetSourceRouteCostAtCell(
                                    startCell, proxy.BodyType, edge.EdgeBandId,
                                    out sourceCost);
                            }
                            if (sourceReachable)
                            {
                                AddPathCandidate(
                                    new EnemyAIPath(
                                        binding.FlowTargetIndex, edge.EdgeBandId),
                                    sourceCost.PathCost,
                                    sourceCost.NormalizedCost,
                                    proxy.BodyType,
                                    edgeConnected: false,
                                    edgeSourceReachable: true);
                                sourceOnlyEdgeCount++;
                                log?.Append("    -> 保留 Source 段候选：SourceCost=");
                                log?.Append(sourceCost.PathCost);
                                log?.Append(", Normalized=");
                                log?.Append(sourceCost.NormalizedCost.ToString("F4"));
                                log?.Append(", SourceCell=");
                                log?.AppendLine(sourceCost.SourceCell.ToString());
                            }
                            else
                            {
                                AddPathCandidate(
                                    new EnemyAIPath(
                                        binding.FlowTargetIndex, edge.EdgeBandId),
                                    FlowFieldKernels.InfiniteCost,
                                    1f,
                                    proxy.BodyType,
                                    edgeConnected: false,
                                    edgeSourceReachable: false);
                                unreachableEdgeCount++;
                                log?.AppendLine(
                                    "    -> Source 主场也不可达；Edge 候选仍保留，但标记为 Unreachable。");
                            }
                            continue;
                        }

                        reachableEdgeCount++;
                        AddPathCandidate(
                            new EnemyAIPath(
                                binding.FlowTargetIndex, edge.EdgeBandId),
                            routeCost.PathCost,
                            routeCost.NormalizedCost,
                            proxy.BodyType);
                        log?.Append("  Edge[").Append(edge.EdgeBandId);
                        log?.Append("] 可达：Cost=").Append(routeCost.PathCost);
                        log?.Append(", Normalized=").Append(routeCost.NormalizedCost.ToString("F4"));
                        log?.Append(", Source=").Append(routeCost.NearestSourceCell);
                        log?.Append(", Exit=").Append(routeCost.ExitSourceCell);
                        log?.Append(", EdgeCell=").Append(routeCost.EdgeCell);
                        log?.AppendLine();
                    }
                    log?.Append("  Edge 汇总：候选=").Append(candidateEdgeCount);
                    log?.Append(", 完整可达=").Append(reachableEdgeCount);
                    log?.Append(", 仅到源格=").Append(sourceOnlyEdgeCount);
                    log?.Append(", 完全不可达=").AppendLine(unreachableEdgeCount.ToString());
                }

                int pathCount = pathCandidates.Count - firstPath;
                if (pathCount == 0)
                {
                    log?.AppendLine("  该目标没有任何 Path 候选，不进入目标评分。");
                    continue;
                }

                float bestCostOpportunity = 0f;
                for (int pathIndex = firstPath;
                     pathIndex < firstPath + pathCount;
                     pathIndex++)
                {
                    bestCostOpportunity = Mathf.Max(
                        bestCostOpportunity,
                        pathCandidates[pathIndex].CostOpportunity);
                }

                targetChoices.Add(new TargetChoice
                {
                    Binding = binding,
                    Status = status,
                    FirstPath = firstPath,
                    PathCount = pathCount,
                    BestCostOpportunity = bestCostOpportunity,
                });
            }
        }

        if (targetChoices.Count == 0)
        {
            log?.AppendLine("结果：没有任何“可攻击且至少一条 Path 可达”的目标，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }

        using (ScoreTargetsMarker.Auto())
        {
            for (int i = 0; i < targetChoices.Count; i++)
            {
                TargetChoice choice = targetChoices[i];
                float health01 = choice.Status.MaxHealth > 0f
                    ? Mathf.Clamp01(choice.Status.Health / choice.Status.MaxHealth)
                    : 0f;
                float targetDemand = NormalizeCount(
                    choice.Binding.PriorSelectedCount);
                float targetDensity = NormalizeCount(
                    choice.Binding.NearbyEnemyCount);
                float targetStickiness =
                    proxy.CurrentPath.HasValue &&
                    proxy.CurrentPath.TargetIndex == choice.Binding.FlowTargetIndex
                        ? 1f
                        : 0f;
                float baseline = settings.ResolveTargetBaselineWeight(
                    choice.Binding.FlowTargetIndex, choice.Binding.TargetId);
                float damageProgress = 1f - health01;

                float weighted = 0f;
                float weightSum = 0f;
                AddWeighted(ref weighted, ref weightSum,
                    baseline, settings.targetBaselineWeight);
                AddWeighted(ref weighted, ref weightSum,
                    damageProgress, settings.targetHealthWeight);
                AddWeighted(ref weighted, ref weightSum,
                    choice.BestCostOpportunity, settings.targetPathCostWeight);
                AddWeighted(ref weighted, ref weightSum,
                    1f - targetDemand, settings.targetGlobalDemandWeight);
                AddWeighted(ref weighted, ref weightSum,
                    1f - targetDensity, settings.targetDensityWeight);
                AddWeighted(ref weighted, ref weightSum,
                    targetStickiness, settings.targetStickinessWeight);
                choice.Score = NormalizeWeighted(weighted, weightSum);
                choice.SelectionNoise =
                    settings.targetSelectionTemperature > 0f
                        ? settings.targetSelectionTemperature *
                          SampleStandardGumbel(
                              proxy.UnitId,
                              Time.frameCount,
                              choice.Binding.FlowTargetIndex)
                        : 0f;
                choice.RankingScore =
                    choice.Score + choice.SelectionNoise;
                choice.BaselineValue = baseline;
                choice.DamageProgress = damageProgress;
                choice.DemandPressure = targetDemand;
                choice.DensityPressure = targetDensity;
                choice.Stickiness = targetStickiness;
                choice.WeightSum = weightSum;
                targetChoices[i] = choice;
            }
        }

        targetChoices.Sort(TargetChoiceComparison);
        if (log != null)
        {
            log.AppendLine("TARGET 评分（按 Gumbel Rank 降序）：");
            for (int i = 0; i < targetChoices.Count; i++)
            {
                TargetChoice choice = targetChoices[i];
                log.Append("  [").Append(i).Append("] ")
                    .Append(choice.Binding.TargetId)
                    .Append(" Idx=").Append(choice.Binding.FlowTargetIndex)
                    .Append(" Score=").Append(choice.Score.ToString("F4"))
                    .Append(" Noise=").Append(choice.SelectionNoise.ToString("F4"))
                    .Append(" Rank=").Append(choice.RankingScore.ToString("F4"))
                    .Append(" Baseline=").Append(choice.BaselineValue.ToString("F3"))
                    .Append(" Damage=").Append(choice.DamageProgress.ToString("F3"))
                    .Append(" CostOpportunity=").Append(choice.BestCostOpportunity.ToString("F3"))
                    .Append(" DemandPressure=").Append(choice.DemandPressure.ToString("F3"))
                    .Append(" (").Append(choice.Binding.PriorSelectedCount)
                    .Append('/').Append(totalActiveEnemies).Append(')')
                    .Append(" DensityPressure=").Append(choice.DensityPressure.ToString("F3"))
                    .Append(" (").Append(choice.Binding.NearbyEnemyCount)
                    .Append('/').Append(totalActiveEnemies).Append(')')
                    .Append(" Stickiness=").Append(choice.Stickiness.ToString("F3"))
                    .Append(" WeightSum=").AppendLine(choice.WeightSum.ToString("F3"));
            }
        }

        int selectedPath = ChoosePath(proxy, targetChoices[0], log);
        if (selectedPath < 0)
        {
            log?.AppendLine("结果：目标已选出，但其 Path 候选评分失败，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }

        PathCandidate selectedCandidate = pathCandidates[selectedPath];
        EnemyAIPath selected = selectedCandidate.Path;
        if (!IsPathQueryAvailable(selected))
        {
            log?.Append("结果：Path=").Append(DescribePath(selected));
            log?.AppendLine(" 在确认时已不可用，清空 Path。");
            EmitDecisionLog(log);
            proxy.ClearPath();
            return;
        }
        log?.Append("结果：Target=").Append(targetChoices[0].Binding.TargetId);
        log?.Append(" Path=");
        log?.Append(DescribePath(selected));
        log?.Append(" State=");
        log?.AppendLine(DescribePathCompletion(selectedCandidate));
        EmitDecisionLog(log);
        proxy.SetPath(selected);
    }

    #endregion

    #region Target–Edge 亲和度

    /// <summary>
    /// 计算最终目标到 EdgeIngress 折线段的水平最近距离，并饱和成 [0,1] 亲和度。
    /// 0 = 达到或超过参考距离（不再吸引），1 = 目标贴在该 Edge 上。
    /// </summary>
    private float ResolveTargetEdgeInteraction(
        int targetIndex,
        string edgeBandId,
        int bodyType,
        out float distance)
    {
        distance = settings.targetEdgeInteractionReferenceDistance;
        if (!flowFields.TryGetTargetInfo(
                targetIndex, out FlowFieldTargetInfo target) ||
            !flowFields.TryGetEdgeBandDefinition(
                edgeBandId, bodyType, out FlowFieldEdgeBandDefinition edge))
            return 0f;

        Vector3 targetPosition;
        if (target.TargetSource != null)
        {
            targetPosition = target.TargetSource.TargetPosition;
        }
        else if (flowFields.TryGetTargetCell(
                     targetIndex, bodyType, out int targetCell))
        {
            HeightfieldGeometry geometry = heightfield.Geometry;
            targetPosition = FlowFieldSourceBuilder.CellWorld(
                heightfield,
                targetCell,
                geometry.slotCapacity,
                geometry);
        }
        else
        {
            return 0f;
        }

        if (edge.edgeFrom == null) return 0f;
        Vector3 edgeStart = edge.edgeFrom.position;
        Vector3 edgeEnd = edge.edgeTo != null
            ? edge.edgeTo.position
            : edgeStart;
        distance = HorizontalDistanceToSegment(
            targetPosition, edgeStart, edgeEnd);
        float reference = Mathf.Max(
            0.01f, settings.targetEdgeInteractionReferenceDistance);
        return 1f - Mathf.Clamp01(distance / reference);
    }

    private static float HorizontalDistanceToSegment(
        Vector3 point,
        Vector3 start,
        Vector3 end)
    {
        Vector2 p = new Vector2(point.x, point.z);
        Vector2 a = new Vector2(start.x, start.z);
        Vector2 b = new Vector2(end.x, end.z);
        Vector2 segment = b - a;
        float lengthSqr = segment.sqrMagnitude;
        float t = lengthSqr > 1e-8f
            ? Mathf.Clamp01(Vector2.Dot(p - a, segment) / lengthSqr)
            : 0f;
        return Vector2.Distance(p, a + segment * t);
    }

    #endregion

    #region 路径候选评分

    /// <summary>
    /// 把一条路线加入候选，并从上一版共享快照读取需求压力。
    /// Edge 在这里计算 Target–Edge 亲和度；Direct 使用固定亲和值。
    /// </summary>
    private void AddPathCandidate(
        in EnemyAIPath path,
        long cost,
        float normalizedCost,
        int bodyType,
        bool edgeConnected = true,
        bool edgeSourceReachable = true)
    {
        var key = new PathDemandKey(bodyType, in path);
        pathDemandCounts.TryGetValue(key, out int demandCount);
        float targetEdgeDistance = 0f;
        float targetEdgeInteraction = path.HasEdge
            ? ResolveTargetEdgeInteraction(
                path.TargetIndex,
                path.EdgeBandId,
                bodyType,
                out targetEdgeDistance)
            : settings.directTargetEdgeInteractionValue;
        pathCandidates.Add(new PathCandidate
        {
            Path = path,
            Cost = cost,
            NormalizedCost = Mathf.Clamp01(normalizedCost),
            CostOpportunity = 1f - Mathf.Clamp01(normalizedCost),
            PriorSelectedCount = demandCount,
            DemandPressure = NormalizeCount(demandCount),
            TargetEdgeDistance = targetEdgeDistance,
            TargetEdgeInteraction = targetEdgeInteraction,
            EdgeSourceReachable = edgeSourceReachable,
            EdgeConnected = edgeConnected,
            RandomStreamKey = BuildPathRandomStreamKey(in path, bodyType),
        });
    }

    /// <summary>
    /// 仅在失败日志开启时逐段探测 Edge 路线，指出完整组合查询失败发生在哪一段。
    /// 这会复用分段缓冲，因此不能与同一时刻的 Path 构建交错执行。
    /// </summary>
    private string DescribeEdgeFailure(
        int startCell,
        int bodyType,
        string edgeBandId,
        int targetIndex)
    {
        if (!flowFields.TryGetTargetInfo(
                targetIndex, out FlowFieldTargetInfo target) ||
            string.IsNullOrEmpty(target.TargetId))
            return "目标未注册到流场";
        if (!flowFields.TryGetTargetDefinition(target.TargetId, bodyType, out _))
            return "目标缺少当前体型定义";
        if (!flowFields.TryGetEdgeBandDefinition(edgeBandId, bodyType, out _))
            return "EdgeIngress 缺少当前体型定义";
        if (!flowFields.HasPublishedField(
                target.TargetId, bodyType, FlowFieldKind.Direct))
            return "目标 Direct 场尚未发布";
        if (!flowFields.TryGetRouteInfo(
                edgeBandId, bodyType, FlowFieldKind.Source, startCell,
                out _, out int nearestSourceCell))
            return "Source 场无法从起点到达最近源格";
        if (!flowFields.TryBuildSourceRoutingPath(
                edgeBandId, bodyType, nearestSourceCell,
                handoffLeg, out int sourceExitCell, out bool connectsToEdge))
            return $"最近源格 {nearestSourceCell} 的交接策略构建失败";
        if (!connectsToEdge)
            return $"最近源格 {nearestSourceCell} 的交接策略不连接边缘带";
        if (!flowFields.TryBuildSourceToEdgePath(
                edgeBandId, bodyType, sourceExitCell,
                edgeLeg, out int edgeCell))
            return $"源格出口 {sourceExitCell} 到边缘入口不连通";
        if (!flowFields.TryBuildFieldPath(
                target.TargetId, bodyType, FlowFieldKind.Direct,
                edgeCell, targetLeg))
            return $"边缘入口 {edgeCell} 到目标的 Direct 场不连通";

        return "四段单独探测均连通，但完整组合查询失败";
    }

    /// <summary>
    /// 第二阶段只比较第一阶段胜出 Target 的 Path 候选。
    /// 评分使用路线模式基准、低成本机会、低路径需求与完整 Path 粘性。
    /// 原始 PathScore 加一次很小的均匀随机容差后排序，避免多个单位在临界值整批切换；
    /// 随机 Rank 仍同分时用原始流场成本裁决。
    /// </summary>
    private int ChoosePath(
        EnemyProxy proxy,
        in TargetChoice target,
        StringBuilder log)
    {
        using var choosePathScope = ChoosePathMarker.Auto();
        int bestIndex = -1;
        float bestRankingScore = float.NegativeInfinity;
        long bestCost = long.MaxValue;

        EnemyAIPath previous = proxy.CurrentPath;
        log?.Append("PATH 评分：Target=");
        log?.Append(target.Binding.TargetId);
        log?.Append(" Idx=");
        log?.AppendLine(target.Binding.FlowTargetIndex.ToString());
        if (log != null)
        {
            log.Append("  PathWeights: Mode=").Append(settings.pathModeWeight)
                .Append(" DirectBase=").Append(settings.directBaseWeight)
                .Append(" EdgeBase=").Append(settings.edgeBaseWeight)
                .Append(" Cost=").Append(settings.pathCostWeight)
                .Append(" Demand=").Append(settings.pathDemandWeight)
                .Append(" Stickiness=").Append(settings.pathStickinessWeight)
                .Append(" SourceStickiness=")
                .Append(settings.sourcePathStickinessValue)
                .Append(" Temperature=")
                .Append(settings.pathSelectionTemperature)
                .Append(" DistributionMinScore=")
                .Append(settings.pathDistributionMinScore)
                .Append(" MinHold=")
                .Append(settings.pathMinimumHoldSeconds)
                .Append(" SwitchMargin=")
                .Append(settings.pathSwitchScoreMargin)
                .Append(" TargetEdge=").Append(settings.targetEdgeInteractionWeight)
                .Append(" DirectTargetEdge=").Append(settings.directTargetEdgeInteractionValue)
                .Append(" Jitter=").Append(settings.pathSelectionJitter)
                .Append(" ReferenceDistance=")
                .AppendLine(settings.targetEdgeInteractionReferenceDistance.ToString("F2"));
        }
        for (int pathIndex = target.FirstPath;
             pathIndex < target.FirstPath + target.PathCount;
             pathIndex++)
        {
            PathCandidate candidate = pathCandidates[pathIndex];
            // 完整 Edge 才享受 Edge 模式基础偏好。SourceOnly 与 Direct 使用同一基准，
            // 由 Target–Edge 亲和决定谁更近更有吸引力；完全不可达 Edge 仍保留但不加分。
            float modeWeight;
            if (!candidate.Path.HasEdge)
                modeWeight = settings.directBaseWeight;
            else if (candidate.EdgeConnected)
                modeWeight = settings.edgeBaseWeight;
            else if (candidate.EdgeSourceReachable)
                modeWeight = settings.directBaseWeight;
            else
                modeWeight = 0f;

            bool sameAsPrevious =
                previous.HasValue &&
                previous.TargetIndex == candidate.Path.TargetIndex &&
                string.Equals(
                    previous.EdgeBandId,
                    candidate.Path.EdgeBandId,
                    StringComparison.Ordinal);
            float pathStickiness = 0f;
            if (sameAsPrevious)
            {
                if (!candidate.Path.HasEdge ||
                    candidate.EdgeConnected)
                    pathStickiness = 1f;
                else if (candidate.EdgeSourceReachable)
                    pathStickiness =
                        settings.sourcePathStickinessValue;
            }
            float targetEdgeInteraction =
                candidate.Path.HasEdge && !candidate.EdgeSourceReachable
                    ? 0f
                    : candidate.TargetEdgeInteraction;

            // 第二阶段公式：
            // pathModeBase × pathModeWeight
            // + targetEdgeInteraction × targetEdgeInteractionWeight
            // + (1 - NormalizedCost) × pathCostWeight
            // + (1 - PathDemand01) × pathDemandWeight
            // + pathStickiness × pathStickinessWeight。
            // 完整 Edge 的 edgeBase 通常更高；未接通的 SourceOnly Edge 与 Direct 同基准。
            // 该 Score 之后再叠加有界均匀 Jitter，仅用于最终路径排名。
            float weighted = 0f;
            float weightSum = 0f;
            AddWeighted(ref weighted, ref weightSum,
                modeWeight, settings.pathModeWeight);
            AddWeighted(ref weighted, ref weightSum,
                targetEdgeInteraction, settings.targetEdgeInteractionWeight);
            AddWeighted(ref weighted, ref weightSum,
                candidate.CostOpportunity, settings.pathCostWeight);
            AddWeighted(ref weighted, ref weightSum,
                1f - candidate.DemandPressure, settings.pathDemandWeight);
            AddWeighted(ref weighted, ref weightSum,
                pathStickiness, settings.pathStickinessWeight);
            float score = NormalizeWeighted(weighted, weightSum);
            candidate.SelectionScore = score;
            candidate.SelectionJitter =
                settings.pathSelectionJitter > 0f
                    ? (DeterministicUniform01(
                           proxy.UnitId,
                           0,
                           candidate.RandomStreamKey) * 2f - 1f) *
                      settings.pathSelectionJitter
                    : 0f;
            candidate.RankingScore = score + candidate.SelectionJitter;

            if (log != null)
            {
                log.Append("  ")
                    .Append(candidate.Path.HasEdge ? "Edge[" + candidate.Path.EdgeBandId + "]" : "Direct")
                    .Append(" State=").Append(DescribePathCompletion(candidate))
                    .Append(" Cost=").Append(candidate.Cost)
                    .Append(" Normalized=").Append(candidate.NormalizedCost.ToString("F4"))
                    .Append(" CostOpportunity=").Append(candidate.CostOpportunity.ToString("F3"))
                    .Append(" DemandPressure=").Append(candidate.DemandPressure.ToString("F3"))
                    .Append(" (").Append(candidate.PriorSelectedCount)
                    .Append('/').Append(totalActiveEnemies).Append(')')
                    .Append(" TargetEdgeDistance=").Append(candidate.TargetEdgeDistance.ToString("F2"))
                    .Append(" TargetEdgeInteraction=").Append(candidate.TargetEdgeInteraction.ToString("F3"))
                    .Append(candidate.Path.HasEdge && !candidate.EdgeSourceReachable
                        ? " (Unreachable=>0)"
                        : "")
                    .Append(" ModeBase=").Append(modeWeight.ToString("F3"))
                    .Append(" Stickiness=").Append(pathStickiness.ToString("F3"))
                    .Append(" Score=").Append(score.ToString("F4"))
                    .Append(" Jitter=").Append(candidate.SelectionJitter.ToString("F4"))
                    .Append(" Rank=").AppendLine(candidate.RankingScore.ToString("F4"));
            }

            if (candidate.RankingScore > bestRankingScore + 1e-5f ||
                (Mathf.Abs(candidate.RankingScore - bestRankingScore) <= 1e-5f &&
                 candidate.Cost < bestCost))
            {
                bestRankingScore = candidate.RankingScore;
                bestCost = candidate.Cost;
                bestIndex = pathIndex;
            }
        }
        return SelectDistributedPath(
            proxy, in target, bestIndex, bestRankingScore, log);
    }

    /// <summary>
    /// 先剔除原始 PathScore 低于阈值的低价值路线，再用稳定分位把剩余 PathScore
    /// 转换为确定性分流，而不是让全体单位在同一快照上
    /// 各自做一次 argmax。UnitId 的固定分位只在分值对应的概率边界变化时跨越，
    /// 再叠加最短保持与切换阈值，避免整批同时换路。
    /// </summary>
    private int SelectDistributedPath(
        EnemyProxy proxy,
        in TargetChoice target,
        int fallbackIndex,
        float bestRankingScore,
        StringBuilder log)
    {
        if (fallbackIndex < 0)
            return -1;

        float temperature = settings != null
            ? Mathf.Max(0.01f, settings.pathSelectionTemperature)
            : 0.08f;
        float minDistributionScore = settings != null
            ? Mathf.Clamp01(settings.pathDistributionMinScore)
            : 0.5f;
        float assignmentBucket = DeterministicUniform01(
            proxy.UnitId,
            0,
            BuildPathAssignmentStreamKey(
                target.Binding.FlowTargetIndex,
                proxy.BodyType));
        float totalWeight = 0f;
        int end = target.FirstPath + target.PathCount;
        bool hasScoreEligiblePath = false;
        for (int index = target.FirstPath; index < end; index++)
        {
            PathCandidate candidate = pathCandidates[index];
            bool viable =
                !candidate.Path.HasEdge ||
                candidate.EdgeSourceReachable;
            if (viable &&
                candidate.SelectionScore >= minDistributionScore)
            {
                hasScoreEligiblePath = true;
                break;
            }
        }

        for (int index = target.FirstPath; index < end; index++)
        {
            PathCandidate candidate = pathCandidates[index];
            bool viable =
                !candidate.Path.HasEdge ||
                candidate.EdgeSourceReachable;
            // 阈值检查使用未叠加 Jitter 的原始 Score；最高分保底候选始终保留，
            // 避免整组路线都低于阈值时无路可选。
            bool eligibleForDistribution =
                viable &&
                (hasScoreEligiblePath
                    ? candidate.SelectionScore >= minDistributionScore
                    : index == fallbackIndex);
            float weight = eligibleForDistribution
                ? Mathf.Exp(
                    (candidate.RankingScore - bestRankingScore) /
                    temperature)
                : 0f;
            candidate.AssignmentWeight = weight;
            candidate.AssignmentBucket = assignmentBucket;
            pathCandidates[index] = candidate;
            totalWeight += weight;
        }

        int sampledIndex = fallbackIndex;
        if (totalWeight > 0f)
        {
            float cursor = assignmentBucket * totalWeight;
            float accumulated = 0f;
            for (int index = target.FirstPath; index < end; index++)
            {
                PathCandidate candidate = pathCandidates[index];
                if (candidate.AssignmentWeight <= 0f)
                    continue;
                accumulated += candidate.AssignmentWeight;
                sampledIndex = index;
                if (cursor < accumulated)
                    break;
            }
        }

        int previousIndex = -1;
        EnemyAIPath previous = proxy.CurrentPath;
        if (previous.HasValue)
        {
            for (int index = target.FirstPath; index < end; index++)
            {
                PathCandidate candidate = pathCandidates[index];
                if (!candidate.Path.HasValue ||
                    candidate.Path.TargetIndex != previous.TargetIndex ||
                    !string.Equals(
                        candidate.Path.EdgeBandId,
                        previous.EdgeBandId,
                        StringComparison.Ordinal) ||
                    (candidate.Path.HasEdge &&
                     !candidate.EdgeSourceReachable) ||
                    candidate.SelectionScore < minDistributionScore)
                    continue;
                previousIndex = index;
                break;
            }
        }

        int selectedIndex = sampledIndex;
        bool heldPrevious = false;
        if (previousIndex >= 0 &&
            selectedIndex != previousIndex)
        {
            float stableSeconds = proxy.PathSelectedAtTime > 0f
                ? Time.time - proxy.PathSelectedAtTime
                : float.PositiveInfinity;
            float sampledRank =
                pathCandidates[selectedIndex].RankingScore;
            float previousRank =
                pathCandidates[previousIndex].RankingScore;
            if (stableSeconds < settings.pathMinimumHoldSeconds ||
                sampledRank <
                previousRank + settings.pathSwitchScoreMargin)
            {
                selectedIndex = previousIndex;
                heldPrevious = true;
            }
        }

        if (log != null)
        {
            log.Append("  Path稳定分配: Temperature=")
                .Append(temperature.ToString("F3"))
                .Append(" MinScore=")
                .Append(minDistributionScore.ToString("F3"))
                .Append(" Bucket=")
                .Append(assignmentBucket.ToString("F4"))
                .Append(" Sampled=")
                .Append(DescribePath(pathCandidates[sampledIndex].Path))
                .Append(" Selected=")
                .Append(DescribePath(pathCandidates[selectedIndex].Path))
                .Append(" Held=")
                .AppendLine(heldPrevious ? "true" : "false");
            for (int index = target.FirstPath; index < end; index++)
            {
                PathCandidate candidate = pathCandidates[index];
                log.Append("    Path选择 Weight=")
                    .Append(candidate.AssignmentWeight.ToString("F4"))
                    .Append(" Score=")
                    .Append(candidate.SelectionScore.ToString("F4"))
                    .Append(" Rank=")
                    .Append(candidate.RankingScore.ToString("F4"))
                    .Append(" ")
                    .AppendLine(DescribePath(candidate.Path));
            }
            log.Append("  胜出 Path=");
            log.Append(DescribePath(pathCandidates[selectedIndex].Path));
            log.Append(" State=");
            log.AppendLine(
                DescribePathCompletion(
                    pathCandidates[selectedIndex]));
        }
        return selectedIndex;
    }

    #endregion

    #endregion

    #region 随机排名

    /// <summary>
    /// 只累加权重大于 0 的分项，并同步累加实际 weightSum；
    /// 这样关闭某项后总分仍保持 [0,1]，无需手工重新归一化所有权重。
    /// </summary>
    private static void AddWeighted(
        ref float weighted, ref float weightSum, float value, float weight)
    {
        if (weight <= 0f) return;
        weighted += Mathf.Clamp01(value) * weight;
        weightSum += weight;
    }

    private static float NormalizeWeighted(float weighted, float weightSum)
    {
        return weightSum > 0f
            ? Mathf.Clamp01(weighted / weightSum)
            : 0f;
    }

    private static int CompareTargetChoices(TargetChoice a, TargetChoice b)
    {
        // 选择使用 Gumbel-Softmax 的随机 Rank；原始 Score 保留用于日志解释和后续 Path 评分。
        int scoreOrder = b.RankingScore.CompareTo(a.RankingScore);
        if (scoreOrder != 0) return scoreOrder;
        int costOrder = b.BestCostOpportunity.CompareTo(a.BestCostOpportunity);
        if (costOrder != 0) return costOrder;
        return a.Binding.FlowTargetIndex.CompareTo(b.Binding.FlowTargetIndex);
    }

    /// <summary>
    /// Path 随机容差的稳定身份键：BodyType + TargetIndex + 可选 EdgeBandId，不使用列表下标。
    /// 字符串使用固定 FNV-1a 哈希，避免 RuntimeHelpers 的进程级字符串哈希造成跨运行差异。
    /// </summary>
    private static int BuildPathRandomStreamKey(
        in EnemyAIPath path,
        int bodyType)
    {
        unchecked
        {
            uint hash = 2166136261u;
            hash = (hash ^ (uint)bodyType) * 16777619u;
            hash = (hash ^ (uint)path.TargetIndex) * 16777619u;
            if (path.HasEdge)
            {
                string edgeBandId = path.EdgeBandId;
                for (int i = 0; i < edgeBandId.Length; i++)
                    hash = (hash ^ edgeBandId[i]) * 16777619u;
            }
            else
            {
                hash = (hash ^ 0x2d6964u) * 16777619u;
            }
            return (int)hash;
        }
    }

    private static int BuildPathAssignmentStreamKey(
        int targetIndex,
        int bodyType)
    {
        unchecked
        {
            uint hash = 2166136261u;
            hash = (hash ^ (uint)targetIndex) * 16777619u;
            hash = (hash ^ (uint)bodyType) * 16777619u;
            hash = (hash ^ 0x70617468u) * 16777619u;
            return (int)hash;
        }
    }

    /// <summary>
    /// 无全局随机数状态的确定性标准 Gumbel 样本。对每个候选独立取值后做
    /// argmax(Score + Temperature × noise)，与按 softmax(Score / Temperature) 抽样等价。
    /// </summary>
    private static float SampleStandardGumbel(
        int unitId,
        int frame,
        int streamKey)
    {
        float uniform = Mathf.Clamp(
            DeterministicUniform01(unitId, frame, streamKey),
            1e-6f,
            1f - 1e-6f);
        return -Mathf.Log(-Mathf.Log(uniform));
    }

    /// <summary>
    /// 无全局随机数状态的确定性 [0,1) 哈希。相同 UnitId / 帧 / 随机流键得到相同值，
    /// 保证同一帧可复现，同时让不同单位不会共用同一个硬阈值。
    /// </summary>
    private static float DeterministicUniform01(
        int unitId,
        int frame,
        int streamKey)
    {
        uint hash = (uint)unitId * 73856093u ^
                    (uint)frame * 19349663u ^
                    (uint)streamKey * 83492791u;
        hash ^= hash >> 16;
        hash *= 0x7feb352du;
        hash ^= hash >> 15;
        hash *= 0x846ca68bu;
        hash ^= hash >> 16;
        return (hash & 0x00FFFFFFu) / 16777216f;
    }

    #endregion

    #region 日志与诊断

    private StringBuilder BeginDecisionLog(
        EnemyProxy proxy,
        int cellId,
        string phase)
    {
        if (!logDecisionDetails) return null;

        var log = new StringBuilder(1536);
        log.Append("[EnemyUtilityAI] 寻路 Unit=").Append(proxy.UnitId);
        log.Append(" BodyType=").Append(proxy.BodyType);
        log.Append(" Cell=").Append(cellId);
        log.Append(" Phase=").Append(phase);
        log.Append(" Pos=").Append(proxy.WorldPosition.ToString("F2"));
        log.AppendLine();
        return log;
    }

    private void EmitDecisionLog(StringBuilder log)
    {
        if (log == null) return;
        string text = log.ToString();
        Debug.Log(text, this);
        if (EnemyNavigationLog.Enabled)
            EnemyNavigationLog.Event("Nav.AI", text);
    }

    private static string DescribePath(in EnemyAIPath path)
    {
        if (!path.HasValue) return "<none>";
        return path.HasEdge
            ? $"Target[{path.TargetIndex}] + Edge[{path.EdgeBandId}]"
            : $"Target[{path.TargetIndex}] + Direct";
    }

    private static string DescribePathCompletion(in PathCandidate candidate)
    {
        if (!candidate.Path.HasEdge) return "Direct";
        if (candidate.EdgeConnected) return "EdgeConnected";
        return candidate.EdgeSourceReachable
            ? "SourceReachable"
            : "Unreachable";
    }

    #endregion

    #region 就绪检查与目标绑定

    private void CacheReferences()
    {
        if (flowFields == null) flowFields = FindObjectOfType<FlowFieldService>();
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>();
        if (spatialHash == null) spatialHash = FindObjectOfType<SpatialHashManager>();

        bool ready = flowFields != null && heightfield != null && heightfield.IsReady;
        if (!ready && !warnedMissingReferences && enableLogs)
        {
            warnedMissingReferences = true;
            Debug.LogWarning(
                $"[{nameof(EnemyUtilityAI)}] 缺少 FlowFieldService 或未就绪的 ArenaHeightfield：" +
                "路线成本工具不可用。", this);
        }
        else if (ready)
        {
            warnedMissingReferences = false;
        }
    }

    private bool EnsureReady()
    {
        CacheReferences();
        return flowFields != null && heightfield != null && heightfield.IsReady;
    }

    private bool IsBodyTypeValid(int bodyType)
    {
        return bodyType >= 0 && bodyType < heightfield.BodyTypeCount;
    }

    /// <summary>
    /// 以 targetId 为唯一关联键，把场景 EnemyTarget 与流场注册目标对齐。
    /// <para>
    /// FlowTargetIndex 从流场目录反查，场景数组顺序不作为身份。未实现 ITarget、重复 id 或
    /// 未注册的目标不会进入候选。若流场目录尚未就绪且一个目标都没绑定，则保持未初始化，
    /// 下一帧重试；一旦至少绑定了一个目标，本初版不会在运行中自动补入后来注册的目标。
    /// </para>
    /// </summary>
    private void EnsureTargetBindings()
    {
        if (targetBindingsInitialized || flowFields == null) return;

        targetBindings.Clear();
        seenTargetIds.Clear();
        for (int i = 0; i < targetProviders.Length; i++)
        {
            FlowFieldTargetProvider provider = targetProviders[i];
            if (provider == null) continue;

            if (!provider.TryValidateTargetConfiguration(out string configError))
            {
                if (!warnedTargetBinding && enableLogs)
                {
                    warnedTargetBinding = true;
                    Debug.LogWarning(
                        $"[{nameof(EnemyUtilityAI)}] Target Provider「{provider.name}」配置无效：" +
                        configError,
                        provider);
                }
                continue;
            }

            if (!provider.HasConfiguredTargetIndex)
                continue;

            if (!provider.TryResolveTargetId(out string targetId) ||
                string.IsNullOrEmpty(targetId) ||
                !seenTargetIds.Add(targetId))
                continue;

            int flowTargetIndex = ResolveFlowTargetIndex(targetId);
            if (flowTargetIndex < 0)
            {
                if (!warnedTargetBinding && enableLogs)
                {
                    warnedTargetBinding = true;
                    Debug.LogWarning(
                        $"[{nameof(EnemyUtilityAI)}] 目标「{targetId}」未能在流场目标列表中" +
                        "按 targetId 对齐，将在后续重试。", provider);
                }
                continue;
            }

            ITarget target = provider as ITarget;
            if (target == null)
            {
                if (!warnedTargetBinding && enableLogs)
                {
                    warnedTargetBinding = true;
                    Debug.LogWarning(
                        $"[{nameof(EnemyUtilityAI)}] 流场目标「{targetId}」没有实现 ITarget，" +
                        "不能读取可攻击状态与血量。", provider);
                }
                continue;
            }

            targetBindings.Add(new TargetBinding
            {
                Provider = provider,
                Target = target,
                TargetId = targetId,
                FlowTargetIndex = flowTargetIndex,
            });
        }

        // 流场尚未完成 target 注册时保留“未初始化”，下一帧继续尝试。
        targetBindingsInitialized =
            targetProviders.Length == 0 ||
            targetBindings.Count > 0 ||
            flowFields.RegisteredTargets.Count == 0;
    }

    /// <summary>
    /// 优先按当前已注册目标反查下标；目录已创建但尚未发布注册项时退回 TargetCatalog。
    /// 无法解析返回 -1，由绑定流程跳过该目标。
    /// </summary>
    private int ResolveFlowTargetIndex(string targetId)
    {
        if (string.IsNullOrEmpty(targetId)) return -1;

        IReadOnlyList<FlowFieldTargetInfo> targets = flowFields.RegisteredTargets;
        for (int i = 0; i < targets.Count; i++)
        {
            FlowFieldTargetInfo target = targets[i];
            if (string.Equals(target.TargetId, targetId, StringComparison.Ordinal))
                return target.TargetIndex;
        }

        return flowFields.TargetCatalog != null
            ? flowFields.TargetCatalog.IndexOf(targetId)
            : -1;
    }

    #endregion

    #region 拥挤快照

    /// <summary>
    /// 刷新全 AI 共享的拥挤快照：
    /// - PriorSelectedCount / pathDemandCounts：统计刷新瞬间各代理 CurrentPath 的目标与完整路径；
    /// - NearbyEnemyCount：查询目标半径内空间哈希，并以 XZ 距离做二次精确过滤；
    /// - totalActiveEnemies：前两类计数的统一分母。
    /// <para>
    /// “上一轮”是最近一次刷新快照，不是代理此刻再决策后的结果，因此同一帧内所有代理看到一致数据。
    /// 空间哈希即使缺失，也仍刷新目标/路径需求计数；此时目标周围密度保持 0。
    /// </para>
    /// </summary>
    private void RefreshCrowdMetrics(ArraySegment<EnemyProxy> activeProxies)
    {
        nextCrowdRefreshTime = Time.time +
            Mathf.Max(0.05f, settings.crowdRefreshIntervalSeconds);
        totalActiveEnemies = 0;
        pathDemandCounts.Clear();

        for (int i = 0; i < targetBindings.Count; i++)
        {
            targetBindings[i].NearbyEnemyCount = 0;
            targetBindings[i].PriorSelectedCount = 0;
        }

        for (int i = 0; i < activeProxies.Count; i++)
        {
            EnemyProxy proxy = activeProxies[i];
            if (proxy == null || !proxy.Alive || proxy.KillPending)
                continue;

            totalActiveEnemies++;
            if (!proxy.CurrentPath.HasValue)
                continue;

            TargetBinding binding =
                FindTargetBinding(proxy.CurrentPath.TargetIndex);
            if (binding != null)
                binding.PriorSelectedCount++;

            var pathKey = new PathDemandKey(
                proxy.BodyType, proxy.CurrentPath);
            pathDemandCounts.TryGetValue(pathKey, out int pathCount);
            pathDemandCounts[pathKey] = pathCount + 1;
        }

        UnitSpatialHash hash = spatialHash != null ? spatialHash.Hash : null;
        if (hash == null || !hash.IsReady)
            return;

        float radius = Mathf.Max(0.1f, settings.targetDensityRadius);
        float radiusSqr = radius * radius;
        for (int i = 0; i < targetBindings.Count; i++)
        {
            TargetBinding binding = targetBindings[i];
            if (binding.Provider == null) continue;

            Vector3 targetPosition = binding.Provider.TargetPosition;
            hash.QueryCircle(
                new float3(targetPosition.x, targetPosition.y, targetPosition.z),
                radius,
                densityCandidates);

            int count = 0;
            for (int candidateIndex = 0;
                 candidateIndex < densityCandidates.Length;
                 candidateIndex++)
            {
                UnitSpatialSnapshot snapshot =
                    hash.GetSnapshot(densityCandidates[candidateIndex]);
                float dx = snapshot.Position.x - targetPosition.x;
                float dz = snapshot.Position.z - targetPosition.z;
                if (dx * dx + dz * dz <= radiusSqr)
                    count++;
            }
            binding.NearbyEnemyCount = count;
        }
    }

    private TargetBinding FindTargetBinding(int flowTargetIndex)
    {
        for (int i = 0; i < targetBindings.Count; i++)
        {
            TargetBinding binding = targetBindings[i];
            if (binding.FlowTargetIndex == flowTargetIndex)
                return binding;
        }
        return null;
    }

    /// <summary>
    /// 把活体计数转为 [0,1] 比例。0 表示无需求/无邻近单位，1 表示全部活体都计入；
    /// 总数为 0 或计数非正时返回 0，避免除零和负压力。
    /// </summary>
    private float NormalizeCount(int count)
    {
        if (totalActiveEnemies <= 0 || count <= 0) return 0f;
        return Mathf.Clamp01((float)count / totalActiveEnemies);
    }

    #endregion

    #region 公共查询 API

    /// <summary>
    /// 世界坐标 → 当前格：先向下采样得到表面并校验该体型可移动位；只有直接解析失败时，
    /// 才在对应该体型的可移动面附近做最近吸附。吸附半径至少为一个格间距。
    /// </summary>
    public bool TryResolvePosition(Vector3 position, int bodyType, out int cellId)
    {
        cellId = -1;
        bool ensured;
        using (ResolveEnsureReadyMarker.Auto())
            ensured = EnsureReady();
        if (!ensured || !IsBodyTypeValid(bodyType)) return false;

        float surfaceY;
        using (ResolveSampleHeightMarker.Auto())
        {
            surfaceY = heightfield.SampleHeight(
                position.x, position.y, position.z);
        }
        if (!float.IsNaN(surfaceY))
        {
            using (ResolveCellMarker.Auto())
            {
                cellId = heightfield.ResolveCell(
                    position.x, surfaceY, position.z);
            }
            if (cellId >= 0 &&
                CheckResolvedCellMoveable(cellId, bodyType))
                return true;
        }

        float snapRadius = settings != null
            ? Mathf.Max(heightfield.CellSpacing, settings.positionSnapRadius)
            : heightfield.CellSpacing;
        using (ResolveSnapNearestMarker.Auto())
        {
            return heightfield.TrySnapNearest(
                position, snapRadius, bodyType, out cellId, out _);
        }
    }

    private bool CheckResolvedCellMoveable(int cellId, int bodyType)
    {
        using var scope = ResolveMoveableCheckMarker.Auto();
        return HeightfieldKernels.MoveableBit(
            heightfield.MoveBits,
            heightfield.MoveBitsByteOffset(bodyType),
            cellId);
    }

    /// <summary>解析世界位置所在格，并读取普通格、Source 格、边缘带格身份。</summary>
    public bool TryGetCellIdentity(
        Vector3 position, int bodyType, out EnemyAICellIdentity identity)
    {
        identity = default;
        if (!EnsureReady() || !IsBodyTypeValid(bodyType))
            return false;

        if (!TryResolvePosition(position, bodyType, out int cellId))
            return false;
        return TryGetCellIdentityAtCell(cellId, bodyType, out identity);
    }

    /// <summary>
    /// 读取指定格的导航身份。Source 与边缘带分别查询各 EdgeIngress 的源格/边缘带格集合；
    /// 它们不是同一种格身份。结果中同时给出命中数量和注册顺序最早的 id，便于后续确定性处理。
    /// </summary>
    public bool TryGetCellIdentityAtCell(
        int cellId, int bodyType, out EnemyAICellIdentity identity)
    {
        identity = default;
        if (!EnsureReady() || !IsBodyTypeValid(bodyType) ||
            cellId < 0 || cellId >= heightfield.CellCount)
            return false;

        bool moveable = HeightfieldKernels.MoveableBit(
            heightfield.MoveBits,
            heightfield.MoveBitsByteOffset(bodyType),
            cellId);
        bool isSource = false;
        bool isEdgeBand = false;
        string sourceEdgeBandId = null;
        string edgeBandId = null;
        int sourceCount = 0;
        int edgeBandCount = 0;

        seenEdgeBandIds.Clear();
        IReadOnlyList<FlowFieldEdgeBandInfo> edges = flowFields.RegisteredEdgeBands;
        for (int i = 0; i < edges.Count; i++)
        {
            FlowFieldEdgeBandInfo edge = edges[i];
            if (edge.BodyType != bodyType ||
                string.IsNullOrEmpty(edge.EdgeBandId) ||
                !seenEdgeBandIds.Add(edge.EdgeBandId))
                continue;

            if (flowFields.IsSourceCell(edge.EdgeBandId, bodyType, cellId))
            {
                isSource = true;
                sourceCount++;
                if (sourceEdgeBandId == null)
                    sourceEdgeBandId = edge.EdgeBandId;
            }
            if (flowFields.IsSourceEdgeCell(edge.EdgeBandId, bodyType, cellId))
            {
                isEdgeBand = true;
                edgeBandCount++;
                if (edgeBandId == null)
                    edgeBandId = edge.EdgeBandId;
            }
        }

        identity = new EnemyAICellIdentity(
            bodyType,
            cellId,
            moveable,
            isSource,
            isEdgeBand,
            sourceEdgeBandId,
            edgeBandId,
            sourceCount,
            edgeBandCount);
        return true;
    }

    /// <summary>
    /// 读取 AI 已绑定目标的只读快照，输出顺序与成功绑定的 targetProviders 顺序一致。
    /// Health/Attackable 是调用时实时值；密度与需求字段来自最近一次拥挤刷新。
    /// </summary>
    public int FillEnemyTargetObservations(
        List<EnemyAITargetObservation> destination)
    {
        if (destination == null) return 0;
        destination.Clear();
        EnsureTargetBindings();

        for (int i = 0; i < targetBindings.Count; i++)
        {
            TargetBinding binding = targetBindings[i];
            if (binding.Provider == null) continue;
            destination.Add(new EnemyAITargetObservation(
                binding.FlowTargetIndex,
                binding.TargetId,
                binding.Target.GetEnemyTargetStatus(),
                binding.NearbyEnemyCount,
                binding.PriorSelectedCount,
                totalActiveEnemies));
        }
        return destination.Count;
    }

    /// <summary>按流场目标下标读取目标快照；找不到已绑定目标时返回 false。</summary>
    public bool TryGetEnemyTargetObservation(
        int flowTargetIndex,
        out EnemyAITargetObservation observation)
    {
        EnsureTargetBindings();
        for (int i = 0; i < targetBindings.Count; i++)
        {
            TargetBinding binding = targetBindings[i];
            if (binding.Provider == null ||
                binding.FlowTargetIndex != flowTargetIndex)
                continue;

            observation = new EnemyAITargetObservation(
                binding.FlowTargetIndex,
                binding.TargetId,
                binding.Target.GetEnemyTargetStatus(),
                binding.NearbyEnemyCount,
                binding.PriorSelectedCount,
                totalActiveEnemies);
            return true;
        }

        observation = default;
        return false;
    }

    /// <summary>按稳定 targetId 读取目标快照；找不到时返回 false，不做近似或大小写匹配。</summary>
    public bool TryGetEnemyTargetObservation(
        string targetId,
        out EnemyAITargetObservation observation)
    {
        EnsureTargetBindings();
        if (!string.IsNullOrEmpty(targetId))
        {
            for (int i = 0; i < targetBindings.Count; i++)
            {
                TargetBinding binding = targetBindings[i];
                if (binding.Provider == null ||
                    !string.Equals(binding.TargetId, targetId, StringComparison.Ordinal))
                    continue;

                observation = new EnemyAITargetObservation(
                    binding.FlowTargetIndex,
                    binding.TargetId,
                    binding.Target.GetEnemyTargetStatus(),
                    binding.NearbyEnemyCount,
                    binding.PriorSelectedCount,
                    totalActiveEnemies);
                return true;
            }
        }

        observation = default;
        return false;
    }

    /// <summary>
    /// 按 BodyType + TargetIndex + 可选 EdgeBandId 读取最近一次拥挤快照中的路径需求。
    /// 没有任何活体选择该完整路径时返回 false；调用方应把缺失视为需求压力 0。
    /// </summary>
    public bool TryGetPathDemandObservation(
        int bodyType,
        in EnemyAIPath path,
        out EnemyAIPathDemandObservation observation)
    {
        if (!path.HasValue)
        {
            observation = default;
            return false;
        }

        var key = new PathDemandKey(bodyType, in path);
        if (!pathDemandCounts.TryGetValue(key, out int count))
        {
            observation = default;
            return false;
        }

        observation = new EnemyAIPathDemandObservation(
            in path, bodyType, count, totalActiveEnemies);
        return true;
    }

    /// <summary>导出最近一次拥挤快照中所有出现过的路径需求，主要用于调试和诊断。</summary>
    public int FillPathDemandObservations(
        List<EnemyAIPathDemandObservation> destination)
    {
        if (destination == null) return 0;
        destination.Clear();

        foreach (KeyValuePair<PathDemandKey, int> pair in pathDemandCounts)
        {
            var path = new EnemyAIPath(
                pair.Key.targetIndex, pair.Key.edgeBandId);
            destination.Add(new EnemyAIPathDemandObservation(
                in path, pair.Key.bodyType, pair.Value, totalActiveEnemies));
        }
        return destination.Count;
    }

    /// <summary>
    /// 从世界位置解析起点格，再读取到指定目标的 Direct 场成本。
    /// 位置无法解析或路线不连通都返回 false；引用输出参数在失败时保持安全哨兵值。
    /// </summary>
    public bool TryGetDirectTargetCost(
        Vector3 position, int bodyType, int targetIndex,
        out long pathCost, out float approxMeters, out int startCell)
    {
        pathCost = FlowFieldKernels.InfiniteCost;
        approxMeters = float.PositiveInfinity;
        startCell = -1;
        if (!TryResolvePosition(position, bodyType, out startCell))
            return false;
        return TryGetDirectTargetCostAtCell(
            startCell, bodyType, targetIndex, out pathCost, out approxMeters);
    }

    /// <summary>
    /// 已在格上下文中时使用的 Direct 查询；适合批量评分前只解析一次位置。
    /// 只有目标定义存在且 Direct 场可从 startCell 连通时才返回 true。
    /// </summary>
    public bool TryGetDirectTargetCostAtCell(
        int startCell, int bodyType, int targetIndex,
        out long pathCost, out float approxMeters)
    {
        pathCost = FlowFieldKernels.InfiniteCost;
        approxMeters = float.PositiveInfinity;
        if (!EnsureReady() || !IsBodyTypeValid(bodyType) ||
            !flowFields.TryGetTargetInfo(targetIndex, out FlowFieldTargetInfo target) ||
            string.IsNullOrEmpty(target.TargetId) ||
            !flowFields.TryGetTargetDefinition(target.TargetId, bodyType, out _))
            return false;

        if (!flowFields.TryGetRouteInfo(
                target.TargetId, bodyType, FlowFieldKind.Direct,
                startCell, out pathCost, out _))
            return false;

        approxMeters = PathCostToMeters(pathCost);
        return true;
    }

    /// <summary>
    /// 从世界位置读取指定 EdgeIngress Source 场到最近源格的成本。
    /// 该查询不包含源格交接、边缘带和最后到目标的 Direct 段。
    /// </summary>
    public bool TryGetSourceRouteCost(
        Vector3 position, int bodyType, string edgeBandId,
        out EnemyAISourceRouteCost cost)
    {
        cost = default;
        if (!TryResolvePosition(position, bodyType, out int startCell))
            return false;
        return TryGetSourceRouteCostAtCell(
            startCell, bodyType, edgeBandId, out cost);
    }

    /// <summary>
    /// 读取从指定格沿 Source 场到最近源格的成本；不包含源格交接、边缘带与最后目标段。
    /// 不连通时仍返回带 Disconnected 语义的 cost 输出，但方法返回 false。
    /// </summary>
    public bool TryGetSourceRouteCostAtCell(
        int startCell, int bodyType, string edgeBandId,
        out EnemyAISourceRouteCost cost)
    {
        cost = default;
        if (!EnsureReady() || !IsBodyTypeValid(bodyType) ||
            string.IsNullOrEmpty(edgeBandId) ||
            !flowFields.IsEdgeBandQueryEnabled(edgeBandId))
            return false;

        bool reachable = flowFields.TryGetRouteInfo(
            edgeBandId, bodyType, FlowFieldKind.Source, startCell,
            out long pathCost, out int sourceCell);
        cost = new EnemyAISourceRouteCost(
            bodyType,
            edgeBandId,
            startCell,
            sourceCell,
            reachable ? pathCost : FlowFieldKernels.InfiniteCost,
            reachable ? NormalizePathCost(pathCost) : 1f,
            reachable ? PathCostToMeters(pathCost) : float.PositiveInfinity,
            reachable);
        return reachable;
    }

    /// <summary>
    /// 读取“当前位置 → 最近源格 → 源格交接 → 边缘入口 → 目标”的完整成本。
    /// 本方法复用分段路径容器，只应在主线程串行调用；正式接入每帧大量单位前必须增加格级缓存。
    /// </summary>
    public bool TryGetEdgeTargetRouteCost(
        Vector3 position, int bodyType, string edgeBandId, int targetIndex,
        out EnemyAIEdgeTargetRouteCost cost)
    {
        cost = default;
        if (!TryResolvePosition(position, bodyType, out int startCell))
            return false;
        return TryGetEdgeTargetRouteCostAtCell(
            startCell, bodyType, edgeBandId, targetIndex, out cost);
    }

    /// <summary>
    /// 格上下文版本的完整边缘路线成本查询。Source / Direct 读取已发布场成本，
    /// Source→Edge 使用按源格出口缓存的连通结果，不构造完整路径。
    /// 无法完整连通时仍返回 Disconnected 上下文，候选保留由调用方负责。
    /// </summary>
    public bool TryGetEdgeTargetRouteCostAtCell(
        int startCell, int bodyType, string edgeBandId, int targetIndex,
        out EnemyAIEdgeTargetRouteCost cost)
    {
        cost = default;
        if (!EnsureReady() || !IsBodyTypeValid(bodyType) ||
            string.IsNullOrEmpty(edgeBandId) ||
            !flowFields.IsEdgeBandQueryEnabled(edgeBandId) ||
            !flowFields.TryGetTargetInfo(targetIndex, out FlowFieldTargetInfo target) ||
            string.IsNullOrEmpty(target.TargetId) ||
            !flowFields.TryGetTargetDefinition(target.TargetId, bodyType, out _) ||
            !flowFields.TryGetEdgeBandDefinition(edgeBandId, bodyType, out _))
            return false;

        bool reachable = flowFields.TryGetEdgeTargetRouteCostInfo(
            target.TargetId, edgeBandId, bodyType, startCell,
            out int nearestSourceCell,
            out int exitSourceCell,
            out int edgeCell,
            out int targetCell,
            out long pathCost);
        EnemyAIRouteStatus status = reachable
            ? EnemyAIRouteStatus.Connected
            : EnemyAIRouteStatus.Disconnected;
        cost = new EnemyAIEdgeTargetRouteCost(
            bodyType,
            targetIndex,
            target.TargetId,
            edgeBandId,
            startCell,
            nearestSourceCell,
            exitSourceCell,
            edgeCell,
            targetCell,
            pathCost,
            reachable ? NormalizePathCost(pathCost) : 1f,
            reachable ? PathCostToMeters(pathCost) : float.PositiveInfinity,
            status);
        return reachable;
    }

    /// <summary>
    /// 按位置汇总所有同体型目标的 Direct 原始成本。
    /// 输出保持流场注册顺序，不比较目标、不选择路线；不连通目标也会以 Reachable=false
    /// 和无穷原始成本保留，便于调试与独立后处理。
    /// </summary>
    public int FillDirectTargetRouteCosts(
        Vector3 position, int bodyType,
        List<EnemyAIDirectTargetRouteCost> destination)
    {
        if (destination == null) return 0;
        destination.Clear();
        if (!TryResolvePosition(position, bodyType, out int startCell))
            return 0;

        seenTargetIndices.Clear();
        IReadOnlyList<FlowFieldTargetInfo> targets = flowFields.RegisteredTargets;
        for (int i = 0; i < targets.Count; i++)
        {
            FlowFieldTargetInfo target = targets[i];
            if (!seenTargetIndices.Add(target.TargetIndex))
                continue;
            if (string.IsNullOrEmpty(target.TargetId))
                continue;
            if (!flowFields.TryGetTargetDefinition(
                    target.TargetId, bodyType, out _))
                continue;

            bool reachable = flowFields.TryGetRouteInfo(
                target.TargetId, bodyType, FlowFieldKind.Direct, startCell,
                out long pathCost, out _);

            flowFields.TryGetTargetCell(
                target.TargetId, bodyType, out int targetCell);
            destination.Add(new EnemyAIDirectTargetRouteCost(
                bodyType,
                target.TargetIndex,
                target.TargetId,
                startCell,
                reachable,
                reachable ? pathCost : FlowFieldKernels.InfiniteCost,
                reachable ? NormalizePathCost(pathCost) : 1f,
                reachable ? PathCostToMeters(pathCost) : float.PositiveInfinity,
                targetCell));
        }
        return destination.Count;
    }

    /// <summary>
    /// 按位置汇总所有同体型 EdgeIngress 的“到最近源格”成本。
    /// 与 Direct 汇总一样只产出原始查询结果；不连通项仍保留在输出中。
    /// </summary>
    public int FillSourceRouteCosts(
        Vector3 position, int bodyType, List<EnemyAISourceRouteCost> destination)
    {
        if (destination == null) return 0;
        destination.Clear();
        if (!TryResolvePosition(position, bodyType, out int startCell))
            return 0;

        seenEdgeBandIds.Clear();
        IReadOnlyList<FlowFieldEdgeBandInfo> edges = flowFields.RegisteredEdgeBands;
        for (int i = 0; i < edges.Count; i++)
        {
            FlowFieldEdgeBandInfo edge = edges[i];
            if (edge.BodyType != bodyType ||
                string.IsNullOrEmpty(edge.EdgeBandId) ||
                !seenEdgeBandIds.Add(edge.EdgeBandId))
                continue;

            TryGetSourceRouteCostAtCell(
                startCell, bodyType, edge.EdgeBandId,
                out EnemyAISourceRouteCost cost);
            destination.Add(cost);
        }
        return destination.Count;
    }

    /// <summary>
    /// 枚举所有“目标 × EdgeIngress”完整路线成本。不可达结果也会保留，便于调试路线组合；
    /// 调用方必须先检查每个结果的 Reachable/Status，不能默认列表中的项都可消费。
    /// </summary>
    public int FillEdgeTargetRouteCosts(
        Vector3 position, int bodyType, List<EnemyAIEdgeTargetRouteCost> destination)
    {
        if (destination == null) return 0;
        destination.Clear();
        if (!TryResolvePosition(position, bodyType, out int startCell))
            return 0;

        seenTargetIndices.Clear();
        IReadOnlyList<FlowFieldTargetInfo> targets = flowFields.RegisteredTargets;
        IReadOnlyList<FlowFieldEdgeBandInfo> edges = flowFields.RegisteredEdgeBands;
        for (int targetIndex = 0; targetIndex < targets.Count; targetIndex++)
        {
            FlowFieldTargetInfo target = targets[targetIndex];
            if (!seenTargetIndices.Add(target.TargetIndex) ||
                string.IsNullOrEmpty(target.TargetId) ||
                !flowFields.TryGetTargetDefinition(
                    target.TargetId, bodyType, out _) ||
                !flowFields.HasPublishedField(
                    target.TargetId, bodyType, FlowFieldKind.Direct))
                continue;

            seenEdgeBandIds.Clear();
            for (int edgeIndex = 0; edgeIndex < edges.Count; edgeIndex++)
            {
                FlowFieldEdgeBandInfo edge = edges[edgeIndex];
                if (edge.BodyType != bodyType ||
                    string.IsNullOrEmpty(edge.EdgeBandId) ||
                    !seenEdgeBandIds.Add(edge.EdgeBandId))
                    continue;

                TryGetEdgeTargetRouteCostAtCell(
                    startCell, bodyType, edge.EdgeBandId, target.TargetIndex,
                    out EnemyAIEdgeTargetRouteCost cost);
                destination.Add(cost);
            }
        }
        return destination.Count;
    }

    #endregion

    #region 成本工具

    /// <summary>
    /// 将流场广义格步成本换算成近似米数。当前基础边代价为 1，故直接乘格间距；
    /// 若流场引入非单位边权，这个值只能作为展示估计。
    /// </summary>
    private float PathCostToMeters(long pathCost)
    {
        if (pathCost < 0 || pathCost >= FlowFieldKernels.InfiniteCost)
            return float.PositiveInfinity;
        return pathCost * heightfield.CellSpacing;
    }

    /// <summary>
    /// 将非负路径成本饱和归一化到 [0,1] 压力：
    /// cost / (cost + reference)。0 = 极短路线，趋近 1 = 很贵；不可达固定为 1。
    /// 使用饱和函数而不是除以固定最大值，可避免超长地图把绝大多数普通路线压到同一比例。
    /// </summary>
    public float NormalizePathCost(long pathCost)
    {
        if (pathCost < 0 || pathCost >= FlowFieldKernels.InfiniteCost)
            return 1f;
        float reference = settings != null
            ? Mathf.Max(0.01f, settings.pathCostNormalizationReference)
            : 100f;
        float cost = pathCost;
        return Mathf.Clamp01(cost / (cost + reference));
    }

    #endregion
}
