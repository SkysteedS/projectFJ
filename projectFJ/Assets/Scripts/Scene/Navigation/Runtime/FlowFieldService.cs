using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>
/// 场景级流场服务。
///
/// - 目标注册表决定 `(TargetId, BodyType)` Direct 场；
/// - 边缘带注册表决定 `(EdgeBandId, BodyType)` EdgeIngress 场；
/// - 边缘带和源格只在初始化扫描一次；
/// - Source 主场固定以全部源格为候选根，普通格只走向最近源格；
/// - 源格内部由独立策略层按严格更高优先级单圈接力，再经有界路径到边缘入口；
/// - 边缘入口才结束 Source 链路，后续由 Direct 场接管；
/// - 高度变化通过 ApplyDeltaY 事件记账，按发布窗口合并并在帧预算内分片更新；
/// - 构建固定在图快照版本，旧版本先发布，再按变化日志追赶当前版本；
/// - 分片全量在 Candidate 快照上构建；Local 在 Published 上原地推进，完成后再提交版本。
/// </summary>
[DefaultExecutionOrder(250)]
public class FlowFieldService : MonoBehaviour
{
    static readonly ProfilerMarker SegmentedSourcePathMarker =
        new ProfilerMarker("FlowField.Segmented.SourcePath");
    static readonly ProfilerMarker SegmentedHandoffMarker =
        new ProfilerMarker("FlowField.Segmented.Handoff");
    static readonly ProfilerMarker SegmentedSourceToEdgeMarker =
        new ProfilerMarker("FlowField.Segmented.SourceToEdgeBfs");
    static readonly ProfilerMarker SegmentedTargetPathMarker =
        new ProfilerMarker("FlowField.Segmented.TargetPath");
    static readonly ProfilerMarker EdgeTargetCostOnlyMarker =
        new ProfilerMarker("FlowField.EdgeTarget.CostOnly");

    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含详细文件日志、警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region Runtime Types, Metrics and Scratch Buffers

    private readonly struct TargetKey : IEquatable<TargetKey>
    {
        private readonly string id;
        private readonly int bodyType;

        public TargetKey(string id, int bodyType)
        {
            this.id = id;
            this.bodyType = bodyType;
        }

        public bool Equals(TargetKey other)
        {
            return bodyType == other.bodyType &&
                   string.Equals(id, other.id, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is TargetKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((id != null ? StringComparer.Ordinal.GetHashCode(id) : 0) * 397) ^ bodyType;
            }
        }
    }

    private sealed class BuildMetrics
    {
        public bool Active;
        public double StartedAt;
        public int StartFrame;
        public int Slices;
        public int WorkItems;
        public int GraphVersion;
        public int LastActiveFieldCount;
        public double CpuMsApprox;
        public double MaxSliceMsApprox;
        public readonly long[] WorkByPhase =
            new long[(int)FlowBuildPhase.Failed + 1];
        public readonly int[] SlicesByPhase =
            new int[(int)FlowBuildPhase.Failed + 1];
        public readonly double[] CpuMsApproxByPhase =
            new double[(int)FlowBuildPhase.Failed + 1];
    }

    private struct BuildSliceProbe
    {
        public FlowField Field;
        public string Key;
        public string Kind;
        public bool IsLocal;
        public FlowBuildPhase PhaseBefore;
        public int CursorBefore;
        public int Quota;
    }

    private sealed class RouteScratch
    {
        private int[] cellIds;
        private int[] distances;
        private int[] parentIndices;
        private int[] hashKeys;
        private int[] usedHashSlots;
        private int hashMask;
        private int usedHashSlotCount;

        public int Count { get; private set; }
        public bool Overflowed { get; private set; }
        public int Capacity { get { return cellIds != null ? cellIds.Length : 0; } }

        public void Prepare(int capacity)
        {
            capacity = Math.Max(1, capacity);
            int hashCapacity = Mathf.NextPowerOfTwo(Math.Max(2, capacity * 2));
            if (cellIds == null || cellIds.Length < capacity)
            {
                cellIds = new int[capacity];
                distances = new int[capacity];
                parentIndices = new int[capacity];
            }
            if (hashKeys == null || hashKeys.Length < hashCapacity)
            {
                hashKeys = new int[hashCapacity];
                usedHashSlots = new int[hashCapacity];
                for (int i = 0; i < hashKeys.Length; i++) hashKeys[i] = -1;
            }

            for (int i = 0; i < usedHashSlotCount; i++)
                hashKeys[usedHashSlots[i]] = -1;
            usedHashSlotCount = 0;
            hashMask = hashKeys.Length - 1;
            Count = 0;
            Overflowed = false;
        }

        public int AddRoot(int cellId)
        {
            TryAdd(-1, cellId, 0);
            return Count > 0 && cellIds[0] == cellId ? 0 : -1;
        }

        public bool TryAdd(int parentIndex, int cellId, int distance)
        {
            if (cellId < 0) return false;
            int slot = (cellId * 397) & hashMask;
            while (hashKeys[slot] >= 0)
            {
                if (hashKeys[slot] == cellId) return false;
                slot = (slot + 1) & hashMask;
            }
            if (Count >= cellIds.Length)
            {
                Overflowed = true;
                return false;
            }

            int index = Count++;
            cellIds[index] = cellId;
            distances[index] = distance;
            parentIndices[index] = parentIndex;
            hashKeys[slot] = cellId;
            usedHashSlots[usedHashSlotCount++] = slot;
            return true;
        }

        public int CellAt(int index) { return cellIds[index]; }
        public int DistanceAt(int index) { return distances[index]; }

        public void CopyPath(int index, List<int> path)
        {
            path.Clear();
            for (int guard = 0; index >= 0 && guard <= Count; guard++)
            {
                path.Add(cellIds[index]);
                index = parentIndices[index];
            }
            path.Reverse();
        }
    }

    private sealed class TargetRuntime
    {
        public string Key;
        public string TargetId;
        public int TargetIndex;
        public int BodyType;
        public FlowFieldTargetDefinition Definition;
        public FlowField Direct;
        public int TargetCell;
        public int TargetVersion;
        public bool TargetDirty;
        public int DirectBuildTargetVersion;
        public readonly BuildMetrics DirectBuild = new BuildMetrics();
    }

    private sealed class EdgeBandRuntime
    {
        public string Key;
        public string EdgeBandId;
        public int BodyType;
        public FlowFieldEdgeBandDefinition Definition;
        public FlowField Source;
        public FlowFieldSourceBuilder.Result SourceData;
        public int SourcePriorityRevision;
        public bool SourcePolicyDirty = true;
        public bool SourcePolicyCandidateReady;
        public bool SourceConfigPending;
        public bool[] SourceConnectsToEdge;
        public bool[] SourcePolicyExitsToEdge;
        public int[] SourceExitCells;
        public int[] SourceHandoffTargets;
        public List<int>[] SourceHandoffPaths;
        public readonly Dictionary<int, int> SourceRouteNext =
            new Dictionary<int, int>();
        public readonly Dictionary<int, int> SourceIndexByCell =
            new Dictionary<int, int>();
        public readonly Dictionary<int, SourceToEdgeCostEntry> SourceToEdgeCosts =
            new Dictionary<int, SourceToEdgeCostEntry>();
        public bool[] SourceCandidateConnectsToEdge;
        public bool[] SourceCandidatePolicyExitsToEdge;
        public int[] SourceCandidateExitCells;
        public int[] SourceCandidateHandoffTargets;
        public List<int>[] SourceCandidateHandoffPaths;
        public readonly Dictionary<int, int> SourceCandidateRouteNext =
            new Dictionary<int, int>();
        public bool SourcePublishedHasEdgeRoute;
        public readonly BuildMetrics SourceBuild = new BuildMetrics();
        public double LastConnectionTargetsMs;
        public double LastSeedPrioritiesMs;
        public double LastSourcePolicyMs;
    }

    private readonly struct SourceToEdgeCostEntry
    {
        public readonly bool Reachable;
        public readonly int EdgeCell;
        public readonly long Cost;

        public SourceToEdgeCostEntry(bool reachable, int edgeCell, long cost)
        {
            Reachable = reachable;
            EdgeCell = edgeCell;
            Cost = cost;
        }
    }

    private readonly struct EdgeKey : IEquatable<EdgeKey>
    {
        private readonly string id;
        private readonly int bodyType;

        public EdgeKey(string id, int bodyType)
        {
            this.id = id;
            this.bodyType = bodyType;
        }

        public bool Equals(EdgeKey other)
        {
            return bodyType == other.bodyType &&
                   string.Equals(id, other.id, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is EdgeKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((id != null ? StringComparer.Ordinal.GetHashCode(id) : 0) * 397) ^
                       bodyType;
            }
        }
    }

    #endregion

    #region Inspector Configuration and Runtime State

    [Header("数据源")]
    [SerializeField] private ArenaHeightfield heightfield;

    [Tooltip("目标注册列表；同一 (targetId, bodyType) 只能注册一次")]
    [SerializeField] private List<FlowFieldTargetDefinition> targets =
        new List<FlowFieldTargetDefinition>();

    [Tooltip("边缘带注册列表；同一 (edgeBandId, bodyType) 只能注册一次")]
    [SerializeField] private List<FlowFieldEdgeBandDefinition> edgeBands =
        new List<FlowFieldEdgeBandDefinition>();

    [Header("更新调度")]
    [Tooltip("高度/目标变化被封存的发布窗口")]
    [Min(0.05f)] [SerializeField] private float publishIntervalSeconds = 0.5f;

    [Tooltip("调度切片软预算：尽量用满；当前片完成后若已到线或下一片预计超线，就不再追加")]
    [Min(0.01f)] [SerializeField] private float flowFrameQuotaCapMs = 0.20f;

    [Tooltip("启动追赶专用帧预算：首轮所有场发布并追到当前高度版本之前使用；Ready 后切回 flowFrameQuotaCapMs")]
    [Min(0.01f)] [SerializeField] private float initialFlowFrameQuotaCapMs = 10f;

    [Tooltip("Reset/BuildForest 自适应节点配额的初始值；运行时按实测耗时调整")]
    [Min(32)] [SerializeField] private int initialNodeQuota = 2048;

    [Tooltip("Dijkstra/Local 自适应节点配额的初始值；这两个阶段每个节点明显更贵")]
    [Min(32)] [SerializeField] private int initialFrontierNodeQuota = 256;

    [Tooltip("Dijkstra/Local 单阶段节点配额上限，避免低成本采样把前沿阶段放大")]
    [Min(32)] [SerializeField] private int maxFrontierNodeQuota = 4096;

    [Tooltip("单帧节点配额绝对上限，防止低负载校准把单次 Job 放大")]
    [Min(32)] [SerializeField] private int maxNodeQuotaPerFrame = 65536;

    [Tooltip("低于此工作量时使用 Burst 直接调用而不是 Job")]
    [Min(1)] [SerializeField] private int minParallelItems = 256;

    [Tooltip("批信息中受影响格超过全图此比例时，预检直接选择分片全量")]
    [Range(0.1f, 0.8f)] [SerializeField] private float maxLocalAffectedCellRatio = 0.5f;

    [Tooltip("动态目标换根参与复用/失效的节点总上限；超过则直接分片全量")]
    [Min(128)] [SerializeField] private int maxTargetRelocationNodes = 8192;

    [Header("调试 Gizmos")]
    [Tooltip("在 Scene 视图绘制所有已注册 Edge 的 Rim（边缘格）与 Source（源格）。")]
    [SerializeField] private bool drawEdgeCellGizmos = true;

    [Tooltip("边缘定义线、Edge ID / 体型 / 格数标签。")]
    [SerializeField] private bool drawEdgeLabels = true;

    [Tooltip("格子标记相对高度场面的抬高（米）。")]
    [Min(0f)] [SerializeField] private float edgeCellGizmoHeightOffset = 0.12f;

    [Tooltip("边缘格 / 源格六边形的基准外接圆半径（米）。")]
    [Min(0.01f)] [SerializeField] private float edgeCellGizmoSize = 0.28f;

    [Header("Logging")]
    [Tooltip("One line per registered target and edge band")]
    [SerializeField] private bool logInitialization;

    [Tooltip("Target submission, relocation decision and target version changes")]
    [SerializeField] private bool logTargetChanges;

    [Tooltip("Height revision planning and per-field catch-up decisions")]
    [SerializeField] private bool logHeightUpdates;

    [Tooltip("Full-build lifecycle events")]
    [SerializeField] private bool logBuildLifecycle;

    [Tooltip("Published field version changes")]
    [SerializeField] private bool logPublish;

    [Tooltip("Aggregated pressure records for height, preflight and full builds")]
    [SerializeField] private bool logBuildPressure = true;

    [Tooltip("Per-frame build-slice pressure when the soft deadline is exceeded")]
    [SerializeField] private bool logSlicePressure = true;

    [Tooltip("Log every field and every build slice; diagnostic only and can affect timing")]
    [SerializeField] private bool logBuildSliceDetails;

    private readonly List<TargetRuntime> runtimes = new List<TargetRuntime>();
    private readonly List<EdgeBandRuntime> edgeRuntimes =
        new List<EdgeBandRuntime>();
    private readonly List<FlowFieldTargetInfo> registeredTargets =
        new List<FlowFieldTargetInfo>();
    private readonly List<FlowFieldEdgeBandInfo> registeredEdgeBands =
        new List<FlowFieldEdgeBandInfo>();
    // 仅 Scene 视图调试使用；与运行时查询缓冲分开，避免 Gizmo 逻辑混入热路径。
    private readonly List<int> edgeDebugRimCells = new List<int>(256);
    private readonly List<int> edgeDebugSourceCells = new List<int>(256);
    private readonly Dictionary<TargetKey, TargetRuntime> runtimeByKey =
        new Dictionary<TargetKey, TargetRuntime>();
    private readonly Dictionary<EdgeKey, EdgeBandRuntime> edgeRuntimeByKey =
        new Dictionary<EdgeKey, EdgeBandRuntime>();
    private readonly HashSet<int> dirtyColumns = new HashSet<int>();
    private readonly HashSet<int> dirtyCells = new HashSet<int>();
    private readonly List<HeightfieldCellChange> heightChangeJournal =
        new List<HeightfieldCellChange>(1024);
    private readonly HashSet<int> journalAffectedColumns = new HashSet<int>();
    private readonly List<JobHandle> buildHandles = new List<JobHandle>(8);
    private readonly List<BuildSliceProbe> buildSliceProbes =
        new List<BuildSliceProbe>(8);
    private readonly List<int> affectedCells = new List<int>(256);
    private readonly HashSet<int> affectedCellSet = new HashSet<int>();
    private readonly HashSet<int> seenAffectedColumns = new HashSet<int>();
    private bool initialized;
    private FlowTargetSO targetCatalog;
    private bool hasPendingTargetChange;
    private bool hasPendingSourceConfigChange;
    private float nextPublishTime;
    private int lastQueuedHeightRevision = -1;
    private int adaptiveResetNodeQuota;
    private int adaptiveDijkstraNodeQuota;
    private int adaptiveForestNodeQuota;
    private int adaptiveLocalNodeQuota;
    private double lastBuildSliceMs;
    private int heightCatchUpStartedCount;
    private double heightCatchUpMaxFieldMs;
    private string heightCatchUpMaxFieldKey;
    private bool initialCatchUpComplete;
    private readonly Stopwatch frameWorkStopwatch = new Stopwatch();
    private readonly RouteScratch routeScratch = new RouteScratch();
    private readonly List<int> sourceEdgeProbePath = new List<int>(64);
    private readonly List<int> sourceEntryProbePath = new List<int>(64);
    private readonly List<int> sourceHandoffProbePath = new List<int>(16);
    private readonly List<int> sourceConnectivityProbePath =
        new List<int>(16);
    private readonly List<int> sourceWindowCells = new List<int>(128);
    private readonly HashSet<int> sourceWindowCellSet = new HashSet<int>();
    private readonly List<int> sourceOverlayPath = new List<int>(128);
    private readonly List<int> sourceEdgeCostProbePath = new List<int>(128);
    private readonly HashSet<int> sourceOverlayExitSet = new HashSet<int>();

    #endregion

    #region Readiness, Lifecycle and Registration

    /// <summary>
    /// 是否至少配置了一个真实目标或边缘带。空组件不算已配置，
    /// 关卡框架阶段可以跳过它的启动门禁。
    /// </summary>
    public bool HasConfiguration
    {
        get
        {
            if (heightfield == null || !heightfield.HasConfiguration)
                return false;

            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    FlowFieldTargetDefinition target = targets[i];
                    if (target != null && target.HasTargetSource())
                        return true;
                }
            }
            if (edgeBands != null)
            {
                for (int i = 0; i < edgeBands.Count; i++)
                {
                    FlowFieldEdgeBandDefinition edge = edgeBands[i];
                    if (edge != null && edge.HasEdgeBand())
                        return true;
                }
            }
            return false;
        }
    }

    public bool IsReady
    {
        get
        {
            if (!initialized || runtimes.Count == 0 || HasBuildWork() ||
                hasPendingTargetChange || hasPendingSourceConfigChange ||
                HasTargetDirty()) return false;
            int version = heightfield != null ? heightfield.HeightRevision : -1;
            for (int i = 0; i < runtimes.Count; i++)
            {
                TargetRuntime runtime = runtimes[i];
                if (runtime.Direct.GraphVersion < version) return false;
            }
            for (int i = 0; i < edgeRuntimes.Count; i++)
            {
                EdgeBandRuntime edge = edgeRuntimes[i];
                if (edge.Source.GraphVersion < version ||
                    edge.SourcePolicyDirty ||
                    edge.SourcePolicyCandidateReady)
                    return false;
            }
            return true;
        }
    }
    public IReadOnlyList<FlowFieldTargetInfo> RegisteredTargets
    {
        get { return registeredTargets; }
    }
    public IReadOnlyList<FlowFieldEdgeBandInfo> RegisteredEdgeBands
    {
        get { return registeredEdgeBands; }
    }

    /// <summary>
    /// 按 EdgeBandId 查询 AI 是否可采用该 Edge。该变量只筛选 AI 的最终路线消费，
    /// 不参与 Edge 注册、源格场构建、边缘带身份或通行数据。
    /// </summary>
    public bool IsEdgeBandQueryEnabled(string edgeBandId)
    {
        if (string.IsNullOrWhiteSpace(edgeBandId)) return false;

        for (int i = 0; i < registeredEdgeBands.Count; i++)
        {
            FlowFieldEdgeBandInfo edge = registeredEdgeBands[i];
            if (!string.Equals(edge.EdgeBandId, edgeBandId, StringComparison.Ordinal))
                continue;
            return edge.Definition != null && edge.Definition.aiQueryEnabled;
        }
        return false;
    }

    /// <summary>
    /// 按 EdgeBandId 设置 AI 是否可采用该 Edge。同一 ID 的所有注册项共享同一筛选结果；
    /// 不接收 BodyType，也不会触发流场重建。
    /// </summary>
    public void SetEdgeBandQueryEnabled(string edgeBandId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(edgeBandId)) return;

        for (int i = 0; i < registeredEdgeBands.Count; i++)
        {
            FlowFieldEdgeBandInfo edge = registeredEdgeBands[i];
            if (edge.Definition == null ||
                !string.Equals(edge.EdgeBandId, edgeBandId, StringComparison.Ordinal))
                continue;
            edge.Definition.aiQueryEnabled = enabled;
        }
    }

    /// <summary>供 UnityEvent 直接绑定的单参数入口。不触发流场重建。</summary>
    public void EnableEdgeBandQuery(string edgeBandId)
    {
        SetEdgeBandQueryEnabled(edgeBandId, true);
    }

    /// <summary>供 UnityEvent 直接绑定的单参数入口。不触发流场重建。</summary>
    public void DisableEdgeBandQuery(string edgeBandId)
    {
        SetEdgeBandQueryEnabled(edgeBandId, false);
    }

    public FlowTargetSO TargetCatalog { get { return targetCatalog; } }
    public IReadOnlyList<string> TargetIds
    {
        get
        {
            return targetCatalog != null
                ? targetCatalog.TargetIds
                : Array.Empty<string>();
        }
    }
    public int HeightRevision { get { return heightfield != null ? heightfield.HeightRevision : 0; } }

    /// <summary>启动追赶阶段的每帧软预算；首轮 Ready 后自动切回常规预算。</summary>
    public float ActiveFrameQuotaCapMs =>
        initialCatchUpComplete
            ? Mathf.Max(0.01f, flowFrameQuotaCapMs)
            : Mathf.Max(0.01f, initialFlowFrameQuotaCapMs);

    private void Awake()
    {
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>();
        adaptiveResetNodeQuota = ClampLinearQuota(initialNodeQuota);
        adaptiveForestNodeQuota = ClampLinearQuota(initialNodeQuota);
        adaptiveDijkstraNodeQuota = ClampFrontierQuota(initialFrontierNodeQuota);
        adaptiveLocalNodeQuota = ClampFrontierQuota(initialFrontierNodeQuota);
        initialCatchUpComplete = false;

        if (heightfield == null || !heightfield.IsReady)
        {
            if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", "ArenaHeightfield is missing or not ready.", this);
            return;
        }

        heightfield.HeightCellChanged += OnHeightCellChanged;
        InitializeTargets();
        initialized = true;
        nextPublishTime = Time.time + publishIntervalSeconds;
        QueueAllFields(heightfield.HeightRevision);
    }

    private void OnDestroy()
    {
        if (heightfield != null) heightfield.HeightCellChanged -= OnHeightCellChanged;
        for (int i = 0; i < runtimes.Count; i++)
            runtimes[i].Direct?.Dispose();
        for (int i = 0; i < edgeRuntimes.Count; i++)
            edgeRuntimes[i].Source?.Dispose();
        runtimes.Clear();
        edgeRuntimes.Clear();
        registeredTargets.Clear();
        registeredEdgeBands.Clear();
        targetCatalog = null;
        runtimeByKey.Clear();
        edgeRuntimeByKey.Clear();
    }

    private void OnDrawGizmos()
    {
        if (!drawEdgeCellGizmos ||
            !Application.isPlaying ||
            !initialized ||
            heightfield == null ||
            !heightfield.IsReady)
            return;

        float size = Mathf.Max(0.01f, edgeCellGizmoSize);
        float heightOffset =
            Mathf.Max(0f, edgeCellGizmoHeightOffset);
        Color rimColor = new Color(0.66f, 0.20f, 1f, 0.95f);
        Color sourceColor = new Color(1f, 0.45f, 0.06f, 0.95f);
        for (int edgeIndex = 0;
             edgeIndex < registeredEdgeBands.Count;
             edgeIndex++)
        {
            FlowFieldEdgeBandInfo edge =
                registeredEdgeBands[edgeIndex];
            int rimCount = CopyRimCells(
                edge.EdgeBandId,
                edge.BodyType,
                edgeDebugRimCells);
            int sourceCount = CopySourceCells(
                edge.EdgeBandId,
                edge.BodyType,
                edgeDebugSourceCells);

            float layerOffset =
                heightOffset + edge.BodyType * 0.035f;

            Gizmos.color = rimColor;
            for (int i = 0; i < edgeDebugRimCells.Count; i++)
            {
                if (!heightfield.TryGetCellWorld(
                        edgeDebugRimCells[i],
                        out Vector3 world))
                    continue;
                world.y += layerOffset;
                DrawEdgeCellHex(world, size);
            }

            Gizmos.color = sourceColor;
            for (int i = 0; i < edgeDebugSourceCells.Count; i++)
            {
                if (!heightfield.TryGetCellWorld(
                        edgeDebugSourceCells[i],
                        out Vector3 world))
                    continue;
                world.y += layerOffset + 0.04f;
                DrawEdgeCellHex(world, size * 0.72f);
            }

#if UNITY_EDITOR
            if (drawEdgeLabels &&
                edge.Definition != null &&
                edge.Definition.edgeFrom != null)
            {
                Vector3 a = edge.Definition.edgeFrom.position;
                Vector3 b = edge.Definition.edgeTo != null
                    ? edge.Definition.edgeTo.position
                    : a + Vector3.right * size;
                Gizmos.color = sourceColor;
                Gizmos.DrawLine(a, b);
                UnityEditor.Handles.Label(
                    (a + b) * 0.5f + Vector3.up * 0.6f,
                    $"{edge.EdgeBandId} · body {edge.BodyType}\n" +
                    $"rim={rimCount} source={sourceCount}");
            }
#endif
        }
    }

    private static void DrawEdgeCellHex(
        Vector3 center,
        float radius)
    {
        Vector3 previous = default;
        for (int i = 0; i <= 6; i++)
        {
            float angle = Mathf.Deg2Rad * (90f + 60f * i);
            Vector3 point = center + new Vector3(
                Mathf.Cos(angle) * radius,
                0f,
                Mathf.Sin(angle) * radius);
            if (i > 0)
                Gizmos.DrawLine(previous, point);
            previous = point;
        }
    }

    private void LateUpdate()
    {
        if (!initialized) return;

        TickBuilds();

        if (dirtyColumns.Count == 0 && dirtyCells.Count == 0 &&
            !hasPendingTargetChange && !hasPendingSourceConfigChange && !HasTargetDirty() &&
            lastQueuedHeightRevision == heightfield.HeightRevision)
            return;
        if (Time.time < nextPublishTime) return;

        bool heightPending = dirtyColumns.Count > 0 || dirtyCells.Count > 0 ||
                             lastQueuedHeightRevision != heightfield.HeightRevision;
        bool targetPending = hasPendingTargetChange || HasTargetDirty();
        bool sourceConfigPending = hasPendingSourceConfigChange;
        if (heightPending)
        {
            PlanHeightFieldChanges(heightfield.HeightRevision);
        }
        if (targetPending)
        {
            QueueTargetChangedFields(heightfield.HeightRevision);
            hasPendingTargetChange = false;
        }
        if (sourceConfigPending)
        {
            hasPendingSourceConfigChange =
                QueueSourceConfigChanges(heightfield.HeightRevision);
        }
        dirtyColumns.Clear();
        dirtyCells.Clear();
        nextPublishTime = Time.time + Mathf.Max(0.05f, publishIntervalSeconds);
        TrimHeightChangeJournalIfCaughtUp();
    }

    private void InitializeTargets()
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        int cellCount = heightfield.CellCount;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        registeredTargets.Clear();
        targetCatalog = null;

        for (int i = 0; i < targets.Count; i++)
        {
            FlowFieldTargetDefinition definition = targets[i];
            if (definition == null || !definition.HasTargetSource())
            {
                if (enableLogs) FlowLog.Warning(enableLogs, "Flow.Warning", "Skip target without provider: " + i, this);
                continue;
            }

            FlowFieldTargetProvider targetSource = definition.targetSource;
            if (!targetSource.HasConfiguredTargetIndex)
            {
                if (enableLogs) FlowLog.Error(
                    enableLogs,
                    "Flow.Error",
                    "Target entry " + i + " references provider「" + targetSource.name +
                    "」with targetIndex=-1, but the provider is listed in FlowFieldService targets.",
                    this);
                continue;
            }

            if (!targetSource.TryValidateTargetConfiguration(out string targetConfigError))
            {
                if (enableLogs) FlowLog.Error(
                    enableLogs,
                    "Flow.Error",
                    "Target entry " + i + "「" + targetSource.name + "」: " +
                    targetConfigError,
                    this);
                continue;
            }

            string id = definition.ResolveId(i);
            if (string.IsNullOrEmpty(id))
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", "Invalid FlowTargetSO index: " + i, this);
                continue;
            }
            string key = id + "|" + definition.bodyType;
            if (!keys.Add(key))
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", "Duplicate target/body registration: " + key, this);
                continue;
            }

            if (definition.bodyType < 0 || definition.bodyType >= heightfield.BodyTypeCount)
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", string.Format(
                    "key={0} bodyType={1} exceeds body count {2}",
                    key, definition.bodyType, heightfield.BodyTypeCount), this);
                continue;
            }

            FlowTargetSO providerCatalog = definition.targetSource != null
                ? definition.targetSource.TargetCatalog
                : null;
            if (providerCatalog != null)
            {
                if (targetCatalog == null)
                    targetCatalog = providerCatalog;
                else if (targetCatalog != providerCatalog)
                    if (enableLogs) FlowLog.Warning(enableLogs,
                        "Flow.Warning",
                        "Multiple FlowTargetSO assets; using the first catalog.", this);
            }

            if (!TryResolveTargetCell(definition, out int targetCell, out string targetError))
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", string.Format(
                    "Target snap failed: key={0} error={1}", key, targetError), this);
                continue;
            }

            int targetTraversalCapacity = Mathf.Min(
                cellCount,
                Mathf.Max(128, maxTargetRelocationNodes));
            int localScratchCapacity = Mathf.Min(
                cellCount,
                Mathf.CeilToInt(cellCount * maxLocalAffectedCellRatio));
            var runtime = new TargetRuntime
            {
                Key = key,
                TargetId = id,
                TargetIndex = definition.ResolveTargetIndex(),
                BodyType = definition.bodyType,
                Definition = definition,
                Direct = new FlowField(
                    id, definition.bodyType, false,
                    definition.transitionRule ==
                    FlowTransitionRule.BothEndsMoveable,
                    cellCount, 1, targetTraversalCapacity,
                    localScratchCapacity),
                TargetCell = targetCell,
                TargetVersion = 0,
            };
            runtimes.Add(runtime);
            runtimeByKey.Add(new TargetKey(id, definition.bodyType), runtime);
            if (runtime.TargetIndex >= 0)
            {
                bool alreadyListed = false;
                for (int targetListIndex = 0;
                     targetListIndex < registeredTargets.Count;
                     targetListIndex++)
                {
                    if (registeredTargets[targetListIndex].TargetIndex !=
                        runtime.TargetIndex)
                        continue;
                    alreadyListed = true;
                    break;
                }
                if (!alreadyListed)
                {
                    registeredTargets.Add(new FlowFieldTargetInfo(
                        runtime.TargetIndex, runtime.TargetId,
                        definition.ResolveTargetKind(), definition.targetSource));
                }
            }

            if (logInitialization)
            {
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Init.Target", string.Format(
                    "key={0} targetCell={1} kind={2} body={3}",
                    key, targetCell, definition.ResolveTargetKind(),
                    definition.bodyType), this);
            }
        }

        if (runtimes.Count == 0)
            if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", "No valid target registrations.", this);

        InitializeEdgeBands(cellCount);
    }

    private void InitializeEdgeBands(int cellCount)
    {
        edgeRuntimes.Clear();
        registeredEdgeBands.Clear();
        edgeRuntimeByKey.Clear();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int localScratchCapacity = Mathf.Min(
            cellCount,
            Mathf.CeilToInt(cellCount * maxLocalAffectedCellRatio));

        for (int i = 0; i < edgeBands.Count; i++)
        {
            FlowFieldEdgeBandDefinition definition = edgeBands[i];
            if (definition == null || !definition.HasEdgeBand())
            {
                if (enableLogs) FlowLog.Warning(enableLogs, "Flow.Warning", "Skip edge band without edgeFrom: " + i, this);
                continue;
            }
            if (definition.bodyType < 0 ||
                definition.bodyType >= heightfield.BodyTypeCount)
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", string.Format(
                    "edge={0} bodyType={1} exceeds body count {2}",
                    i, definition.bodyType, heightfield.BodyTypeCount), this);
                continue;
            }

            string id = definition.ResolveId(i);
            string key = id + "|" + definition.bodyType;
            if (!keys.Add(key))
            {
                if (enableLogs) FlowLog.Error(enableLogs,
                    "Flow.Error", "Duplicate edge band/body registration: " + key, this);
                continue;
            }
            if (!FlowFieldSourceBuilder.TryBuild(
                    heightfield, definition, out FlowFieldSourceBuilder.Result sourceData,
                    out string error))
            {
                if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", string.Format(
                    "Edge band init failed: key={0} error={1}", key, error), this);
                continue;
            }

            var runtime = new EdgeBandRuntime
            {
                Key = key,
                EdgeBandId = id,
                BodyType = definition.bodyType,
                Definition = definition,
                SourceData = sourceData,
                Source = new FlowField(
                    id, definition.bodyType, true,
                    definition.transitionRule == FlowTransitionRule.BothEndsMoveable,
                    cellCount, Mathf.Max(
                        1,
                        Mathf.Max(
                            sourceData.SourceCells.Count,
                            sourceData.RimCells.Count *
                            (HeightfieldKernels.DirectionCount + 1))),
                    256, localScratchCapacity),
            };
            for (int seedIndex = 0;
                 seedIndex < sourceData.Seeds.Count;
                 seedIndex++)
            {
                runtime.SourceIndexByCell[sourceData.Seeds[seedIndex].SourceCell] =
                    seedIndex;
            }
            edgeRuntimes.Add(runtime);
            edgeRuntimeByKey.Add(new EdgeKey(id, definition.bodyType), runtime);
            registeredEdgeBands.Add(new FlowFieldEdgeBandInfo(id, definition.bodyType, definition));
            if (logInitialization)
            {
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Init.Edge", string.Format(
                    "key={0} scan={1}", key, sourceData.ScanLog), this);
            }
        }
    }

    private bool TryResolveTargetCell(
        FlowFieldTargetDefinition definition,
        out int targetCell,
        out string error)
    {
        targetCell = -1;
        error = null;

        if (definition.targetSource != null)
        {
            return definition.targetSource.TryResolveTargetCell(
                heightfield, definition.bodyType, out targetCell, out error);
        }

        if (definition.target == null)
        {
            error = "没有目标提供器或兼容 Transform";
            return false;
        }

        // 旧场景可能把新增字段序列化成 0；0 会让 TrySnapNearest 直接拒绝查询。
        float snapRadius = definition.targetSnapRadius > 0.01f
            ? definition.targetSnapRadius
            : 3f;
        bool found = heightfield.TrySnapNearest(
            definition.target.position, snapRadius, -1, out int closestCell, out _);
        if (found)
        {
            int moveOffset = heightfield.MoveBitsByteOffset(definition.bodyType);
            if (HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits, moveOffset, closestCell))
            {
                targetCell = closestCell;
                return true;
            }
        }

        // 目标标记可能落在崖边或墙根（几何面存在但不是该体型可移动格）。
        float moveableRadius = Mathf.Max(snapRadius, heightfield.CellSpacing * 4f);
        if (heightfield.TrySnapNearest(
                definition.target.position, moveableRadius, definition.bodyType,
                out int moveableCell, out Vector3 surface))
        {
            targetCell = moveableCell;
            return true;
        }

        error = string.Format(
            "position={0}, snapRadius={1:F2}m, fallbackRadius={2:F2}m, body={3}，" +
            "找不到该体型的可移动落点",
            definition.target.position, snapRadius, moveableRadius, definition.bodyType);
        return false;
    }

    private void OnHeightCellChanged(HeightfieldCellChange change)
    {
        heightChangeJournal.Add(change);
        dirtyColumns.Add(change.Column);
        dirtyCells.Add(change.CellId);
        ExpandDirtyColumn(heightfield, change.Column, dirtyColumns);
        if (logHeightUpdates)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Height.Change", string.Format(
                "H={0} column={1} cell={2} old={3} new={4}",
                change.HeightRevision, change.Column, change.CellId,
                change.OldFixedY, change.NewFixedY), this);
        }
    }

    private static void ExpandDirtyColumn(
        ArenaHeightfield heightfield,
        int column,
        HashSet<int> destination)
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        int row = HeightfieldKernels.PlayableRowOf(column, geo.columnsPerRow);
        int q = HeightfieldKernels.AxialQ(
            row, HeightfieldKernels.PlayableColOf(column, geo.columnsPerRow));
        NativeArray<int2> ball = heightfield.NeighbourBall;
        for (int i = 0; i < ball.Length; i++)
        {
            int r = row + ball[i].y;
            int c = HeightfieldKernels.OffsetColumn(r, q + ball[i].x);
            if (r < -1 || r > geo.playableRows || c < -1 || c > geo.playableColumns)
                continue;
            destination.Add(HeightfieldKernels.ColumnOf(r, c, geo.columnsPerRow));
        }
    }

    #endregion

    #region Change Planning

    private void QueueAllFields(int version)
    {
        for (int i = 0; i < runtimes.Count; i++)
            QueueDirectRuntime(runtimes[i], version);
        for (int i = 0; i < edgeRuntimes.Count; i++)
            QueueEdgeBandRuntime(edgeRuntimes[i], version);
        lastQueuedHeightRevision = version;
    }

    private void PlanHeightFieldChanges(int version)
    {
        long setupStarted = Stopwatch.GetTimestamp();
        CollectAffectedCells();
        affectedCellSet.Clear();
        for (int i = 0; i < affectedCells.Count; i++)
            affectedCellSet.Add(affectedCells[i]);
        int maxLocalNodes = Mathf.CeilToInt(
            heightfield.CellCount * maxLocalAffectedCellRatio);
        bool localAffectedWithinBudget =
            affectedCells.Count <= maxLocalNodes;

        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            string directDecision =
                runtime.Direct.GraphVersion < lastQueuedHeightRevision &&
                !runtime.Direct.IsBuilding
                    ? "Deferred(CatchUp)"
                    : PlanDirectHeightUpdate(
                        runtime, version, maxLocalNodes, localAffectedWithinBudget);

            if (logHeightUpdates)
            {
                string localReason = directDecision == "Full"
                    ? " local=" + runtime.Direct.LastLocalUpdateResult
                    : string.Empty;
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Height.Plan", string.Format(
                    "H={0} key={1} affected={2} direct={3}{4}",
                    version, runtime.Key, affectedCells.Count,
                    directDecision, localReason), this);
            }
        }

        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            string sourceDecision =
                runtime.Source.GraphVersion < lastQueuedHeightRevision &&
                !runtime.Source.IsBuilding
                    ? "Deferred(CatchUp)"
                    : PlanSourceHeightUpdate(
                        runtime, version, maxLocalNodes, localAffectedWithinBudget);
            if (logHeightUpdates)
            {
                string localReason = sourceDecision == "Full"
                    ? " local=" + runtime.Source.LastLocalUpdateResult
                    : string.Empty;
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Height.Plan", string.Format(
                    "H={0} key={1} affected={2} source={3}{4}",
                    version, runtime.Key, affectedCells.Count,
                    sourceDecision, localReason), this);
            }
        }

        lastQueuedHeightRevision = version;
        if (logBuildPressure)
        {
            double setupMs =
                (Stopwatch.GetTimestamp() - setupStarted) * 1000.0 /
                Stopwatch.Frequency;
            if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Height", string.Format(
                "phase=publish H={0} setupMs={1:F3} " +
                "fields={2} affected={3} heightfieldFlushMs={4:F3} flushColumns={5}",
                version, setupMs, runtimes.Count + edgeRuntimes.Count,
                affectedCells.Count, heightfield.LastFlushMilliseconds,
                heightfield.LastFlushColumnCount), this);
        }
    }

    private string PlanDirectHeightUpdate(
        TargetRuntime runtime,
        int version,
        int maxLocalNodes,
        bool localAffectedWithinBudget)
    {
        if (!runtime.Direct.IsBuilding && runtime.Direct.GraphVersion >= version)
            return "Current";

        int targetCell = runtime.Direct.PublishedTargetCell;
        int targetVersion = runtime.Direct.PublishedTargetVersion;
        int moveOffset = heightfield.MoveBitsByteOffset(runtime.Definition.bodyType);
        bool targetValid = targetCell >= 0 &&
                           targetCell < heightfield.CellCount &&
                           HeightfieldKernels.MoveableBit(
                               heightfield.MoveBits, moveOffset, targetCell);

        if (runtime.Direct.IsBuilding)
            return "Deferred(Building)";
        if (!targetValid)
        {
            runtime.Direct.SetNoTarget(version, targetVersion);
            return "NoTarget";
        }
        if (localAffectedWithinBudget &&
            runtime.Direct.TryStartLocalUpdate(
                heightfield.Payload, heightfield.AdjacencyMask, heightfield.MoveBits,
                heightfield.Geometry, moveOffset, affectedCells, version, maxLocalNodes,
                runtime.Definition.useFallHops, FallHopMaxSteps(runtime.Definition),
                runtime.Definition.fallHopNeedsDrop,
                FallHopMinDropFixed(runtime.Definition)))
        {
            runtime.Direct.CompleteLocalDecreaseIfDone();
            return "Local";
        }

        QueueDirectRuntime(runtime, version, targetCell, targetVersion);
        return "Full";
    }

    private string PlanSourceHeightUpdate(
        EdgeBandRuntime runtime,
        int version,
        int maxLocalNodes,
        bool localAffectedWithinBudget)
    {
        if (!runtime.Source.IsBuilding && runtime.Source.GraphVersion >= version)
            return "Current";

        bool policyMayChange = SourcePolicyMayChange(runtime);
        bool sourcePriorityChanged = false;
        for (int seedIndex = 0; seedIndex < runtime.SourceData.Seeds.Count; seedIndex++)
        {
            if (!affectedCellSet.Contains(runtime.SourceData.Seeds[seedIndex].SourceCell))
                continue;
            sourcePriorityChanged = true;
            break;
        }
        bool sourceWindowAffected = BuildSourceWindow(runtime);
        bool sourceWindowCoversBatch =
            sourceWindowAffected &&
            sourceWindowCells.Count == affectedCells.Count;
        // 有界窗口只在“整批变化都落在窗口内”且源根不依赖起点净空时启用。
        // 混合批次或 BothEndsMoveable 必须保守走完整局部更新，否则会漏掉窗口外变化，
        // 或留下指向失效源根的窗口外后代。
        bool useBoundedSourceWindow =
            runtime.Definition.transitionRule ==
            FlowTransitionRule.LandingMoveableOnly &&
            sourceWindowCoversBatch;
        List<int> sourceUpdateCells =
            useBoundedSourceWindow ? sourceWindowCells : affectedCells;

        if (policyMayChange || sourcePriorityChanged)
            runtime.SourcePolicyDirty = true;

        if (runtime.Source.IsBuilding)
            return "Deferred(Building)";
        if (policyMayChange || runtime.SourcePolicyDirty)
        {
            long connectionStarted = Stopwatch.GetTimestamp();
            FlowFieldSourceBuilder.RebuildConnectionTargets(
                heightfield, runtime.Definition, runtime.SourceData);
            runtime.LastConnectionTargetsMs =
                (Stopwatch.GetTimestamp() - connectionStarted) * 1000.0 /
                Stopwatch.Frequency;
        }
        else
        {
            runtime.LastConnectionTargetsMs = 0.0;
        }
        if (sourcePriorityChanged)
        {
            long priorityStarted = Stopwatch.GetTimestamp();
            FlowFieldSourceBuilder.RebuildSeedPriorities(
                heightfield, runtime.Definition, runtime.SourceData);
            runtime.LastSeedPrioritiesMs =
                (Stopwatch.GetTimestamp() - priorityStarted) * 1000.0 /
                Stopwatch.Frequency;
            runtime.SourcePriorityRevision++;
        }
        else
        {
            runtime.LastSeedPrioritiesMs = 0.0;
        }

        if (runtime.SourcePolicyDirty)
        {
            long policyStarted = Stopwatch.GetTimestamp();
            PrepareSourcePolicyCandidate(runtime);
            runtime.LastSourcePolicyMs =
                (Stopwatch.GetTimestamp() - policyStarted) * 1000.0 /
                Stopwatch.Frequency;
        }
        else
        {
            runtime.LastSourcePolicyMs = 0.0;
        }

        bool sourceAffectedWithinBudget =
            localAffectedWithinBudget &&
            sourceUpdateCells.Count <= maxLocalNodes;
        if (sourceAffectedWithinBudget &&
            runtime.Source.TryStartLocalUpdate(
                heightfield.Payload, heightfield.AdjacencyMask, heightfield.MoveBits,
                heightfield.Geometry,
                heightfield.MoveBitsByteOffset(runtime.Definition.bodyType),
                sourceUpdateCells, version, maxLocalNodes,
                runtime.Definition.useFallHops, FallHopMaxSteps(runtime.Definition),
                runtime.Definition.fallHopNeedsDrop,
                FallHopMinDropFixed(runtime.Definition),
                useBoundedSourceWindow))
        {
            if (runtime.Source.CompleteLocalDecreaseIfDone())
                PublishSourcePolicyCandidate(runtime);
            return useBoundedSourceWindow ? "Local(SourceWindow)" : "Local";
        }

        runtime.Source.SetSeeds(
            runtime.SourceData.Seeds, runtime.SourceData.Seeds.Count);
        BeginMeasuredBuild(
            runtime.Source, runtime.SourceBuild, version, runtime.Key, "source");
        return "Full";
    }

    private void CollectAffectedCells()
    {
        affectedCells.Clear();
        seenAffectedColumns.Clear();
        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;

        int maxFallSteps = 1;
        for (int i = 0; i < runtimes.Count; i++)
            maxFallSteps = Mathf.Max(maxFallSteps, FallHopMaxSteps(runtimes[i].Definition));
        for (int i = 0; i < edgeRuntimes.Count; i++)
            maxFallSteps = Mathf.Max(maxFallSteps, FallHopMaxSteps(edgeRuntimes[i].Definition));

        // 高度场自身已经给出了 mask / moveBits 的一圈闭包。
        foreach (int dirtyColumn in dirtyColumns)
        {
            if (dirtyColumn < 0 || dirtyColumn >= geo.columnCount) continue;
            AddColumnCells(dirtyColumn, geo, k);
        }

        // 跨格落的起点位于变化格同一直线的上游；只扩展这六条走廊。
        foreach (int changedCell in dirtyCells)
            AddFallCorridors(changedCell, geo, k, maxFallSteps);
    }

    private void CollectAffectedCellsSince(int version)
    {
        affectedCells.Clear();
        seenAffectedColumns.Clear();
        journalAffectedColumns.Clear();
        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;

        int maxFallSteps = 1;
        for (int i = 0; i < runtimes.Count; i++)
            maxFallSteps = Mathf.Max(maxFallSteps, FallHopMaxSteps(runtimes[i].Definition));
        for (int i = 0; i < edgeRuntimes.Count; i++)
            maxFallSteps = Mathf.Max(maxFallSteps, FallHopMaxSteps(edgeRuntimes[i].Definition));

        int firstChange = FirstHeightChangeAfter(version);
        for (int i = firstChange; i < heightChangeJournal.Count; i++)
        {
            HeightfieldCellChange change = heightChangeJournal[i];
            if (change.Column >= 0 && change.Column < geo.columnCount)
            {
                journalAffectedColumns.Add(change.Column);
                ExpandDirtyColumn(heightfield, change.Column, journalAffectedColumns);
            }
        }

        foreach (int column in journalAffectedColumns)
            AddColumnCells(column, geo, k);

        for (int i = firstChange; i < heightChangeJournal.Count; i++)
        {
            HeightfieldCellChange change = heightChangeJournal[i];
            AddFallCorridors(change.CellId, geo, k, maxFallSteps);
        }
        journalAffectedColumns.Clear();
    }

    private int FirstHeightChangeAfter(int version)
    {
        int low = 0;
        int high = heightChangeJournal.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (heightChangeJournal[middle].HeightRevision <= version)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private void AddFallCorridors(
        int changedCell,
        HeightfieldGeometry geo,
        int k,
        int maxFallSteps)
    {
        int changedColumn = HeightfieldKernels.ColOf(changedCell, k);
        int row = HeightfieldKernels.PlayableRowOf(changedColumn, geo.columnsPerRow);
        int q = HeightfieldKernels.AxialQ(
            row, HeightfieldKernels.PlayableColOf(changedColumn, geo.columnsPerRow));

        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            for (int step = 1; step <= maxFallSteps; step++)
            {
                int corridorRow = row - step * FallDr[direction];
                int corridorQ = q - step * FallDq[direction];
                if (corridorRow < -1 || corridorRow > geo.playableRows) break;
                int c = HeightfieldKernels.OffsetColumn(corridorRow, corridorQ);
                if (c < -1 || c > geo.playableColumns) break;
                int column = HeightfieldKernels.ColumnOf(
                    corridorRow, c, geo.columnsPerRow);
                AddColumnCells(column, geo, k);
            }
        }
    }

    private static readonly int[] FallDq = { 1, -1, 1, 0, 0, -1 };
    private static readonly int[] FallDr = { 0, 0, -1, -1, 1, 1 };

    private void AddColumnCells(
        int column,
        HeightfieldGeometry geo,
        int k)
    {
        if (!seenAffectedColumns.Add(column)) return;
        int count = HeightfieldKernels.CountAt(
            heightfield.Payload, column, geo.columnStride);
        for (int slot = 0; slot < count; slot++)
        {
            int cell = HeightfieldKernels.CellId(column, slot, k);
            affectedCells.Add(cell);
        }
    }

    private void QueueTargetChangedFields(int version)
    {
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            if (!runtime.TargetDirty || runtime.Direct.IsBuilding) continue;

            int targetCell = runtime.TargetCell;
            int targetVersion = runtime.TargetVersion;
            int moveOffset = heightfield.MoveBitsByteOffset(runtime.Definition.bodyType);
            bool targetValid = targetCell >= 0 &&
                               targetCell < heightfield.CellCount &&
                               HeightfieldKernels.MoveableBit(
                                   heightfield.MoveBits, moveOffset, targetCell);
            if (!targetValid)
            {
                runtime.Direct.SetNoTarget(version, targetVersion);
                runtime.TargetDirty = false;
                if (logTargetChanges)
                {
                    if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Target", string.Format(
                        "H={0} key={1} target={2} v={3} decision=NoTarget",
                        version, runtime.Key, targetCell, targetVersion), this);
                }
                continue;
            }

            if (runtime.Direct.GraphVersion < version) continue;
            if (runtime.Direct.PublishedTargetCell == targetCell)
            {
                runtime.Direct.SetPublishedTargetVersion(targetVersion);
                runtime.TargetDirty = false;
                continue;
            }

            int maxRelocationNodes = Mathf.Min(
                Mathf.CeilToInt(heightfield.CellCount * maxLocalAffectedCellRatio),
                Mathf.Max(128, maxTargetRelocationNodes));
            int oldTargetCell = runtime.Direct.PublishedTargetCell;
            long preflightStarted = Stopwatch.GetTimestamp();
            bool localStarted = runtime.Direct.TryStartTargetRelocation(
                    heightfield.Payload, heightfield.AdjacencyMask, heightfield.MoveBits,
                    heightfield.Geometry, moveOffset,
                    targetCell, targetVersion, version, maxRelocationNodes,
                    runtime.Definition.useFallHops,
                    FallHopMaxSteps(runtime.Definition),
                    runtime.Definition.fallHopNeedsDrop,
                    FallHopMinDropFixed(runtime.Definition));
            double targetPreflightMs =
                (Stopwatch.GetTimestamp() - preflightStarted) * 1000.0 / Stopwatch.Frequency;
            if (localStarted)
            {
                runtime.Direct.CompleteLocalDecreaseIfDone();
                runtime.TargetDirty = false;
                if (logTargetChanges)
                {
                    if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Target", string.Format(
                        "H={0} key={1} from={2} to={3} v={4} reused={5} invalid={6} " +
                        "decision=Local preflightMs={7:F3}",
                        version, runtime.Key, oldTargetCell,
                        targetCell, targetVersion,
                        runtime.Direct.LastTargetReusedNodes,
                        runtime.Direct.LastTargetInvalidatedNodes,
                        targetPreflightMs), this);
                }
                if (logBuildPressure)
                {
                    if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Target", string.Format(
                        "H={0} key={1} from={2} to={3} v={4} " +
                        "decision=Local preflightMs={5:F3} reused={6} invalid={7} cap={8}",
                        version, runtime.Key, oldTargetCell, targetCell, targetVersion,
                        targetPreflightMs, runtime.Direct.LastTargetReusedNodes,
                        runtime.Direct.LastTargetInvalidatedNodes, maxRelocationNodes), this);
                }
                continue;
            }

            QueueDirectRuntime(runtime, version, targetCell, targetVersion);
            runtime.TargetDirty = false;
            if (logTargetChanges)
            {
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Target", string.Format(
                    "H={0} key={1} from={2} to={3} v={4} decision=Full " +
                    "reason={5} reused={6} invalid={7} cap={8} preflightMs={9:F3}",
                    version, runtime.Key, oldTargetCell, targetCell, targetVersion,
                    runtime.Direct.LastTargetRelocationResult,
                    runtime.Direct.LastTargetReusedNodes,
                    runtime.Direct.LastTargetInvalidatedNodes,
                    maxRelocationNodes, targetPreflightMs), this);
            }
            if (logBuildPressure)
            {
                if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Target", string.Format(
                    "H={0} key={1} from={2} to={3} v={4} " +
                    "decision=Full reason={5} preflightMs={6:F3} reused={7} invalid={8} cap={9}",
                    version, runtime.Key, oldTargetCell, targetCell, targetVersion,
                    runtime.Direct.LastTargetRelocationResult, targetPreflightMs,
                    runtime.Direct.LastTargetReusedNodes,
                    runtime.Direct.LastTargetInvalidatedNodes,
                    maxRelocationNodes), this);
            }
        }
        lastQueuedHeightRevision = version;
    }

    private bool QueueSourceConfigChanges(int version)
    {
        bool stillPending = false;
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            // 每条边缘带只消费一次当前配置变更；正在 Building 的场保留 pending，
            // 完成后再排一次，不能把“仍在构建”误当成“整次配置变更尚未派发”。
            if (!runtime.SourceConfigPending) continue;
            if (runtime.Source == null || runtime.SourceData == null)
            {
                runtime.SourceConfigPending = false;
                continue;
            }
            if (runtime.Source.IsBuilding)
            {
                stillPending = true;
                continue;
            }

            FlowFieldSourceBuilder.RebuildSeedPriorities(
                heightfield, runtime.Definition, runtime.SourceData);
            runtime.SourcePriorityRevision++;
            FlowFieldSourceBuilder.RebuildConnectionTargets(
                heightfield, runtime.Definition, runtime.SourceData);
            runtime.SourcePolicyDirty = true;
            runtime.Source.SetSeeds(
                runtime.SourceData.Seeds, runtime.SourceData.Seeds.Count);
            PrepareSourcePolicyCandidate(runtime);
            BeginMeasuredBuild(
                runtime.Source, runtime.SourceBuild, version, runtime.Key, "source");
            runtime.SourceConfigPending = false;
            if (logHeightUpdates)
            {
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Source.Config", string.Format(
                    "H={0} key={1} decision=Full priorityRev={2}",
                    version, runtime.Key, runtime.SourcePriorityRevision), this);
            }
        }
        return stillPending;
    }

    private void OnValidate()
    {
#if UNITY_EDITOR
        if (Application.isPlaying && initialized)
        {
            hasPendingSourceConfigChange = true;
            for (int i = 0; i < edgeRuntimes.Count; i++)
                edgeRuntimes[i].SourceConfigPending = true;
        }
#endif
    }

    private bool HasTargetDirty()
    {
        for (int i = 0; i < runtimes.Count; i++)
        {
            if (runtimes[i].TargetDirty) return true;
        }
        return false;
    }

    private void QueueDirectRuntime(TargetRuntime runtime, int version)
    {
        int targetCell = runtime.Direct.HasPublished
            ? runtime.Direct.PublishedTargetCell
            : runtime.TargetCell;
        int targetVersion = runtime.Direct.HasPublished
            ? runtime.Direct.PublishedTargetVersion
            : runtime.TargetVersion;
        QueueDirectRuntime(runtime, version, targetCell, targetVersion);
    }

    private void QueueDirectRuntime(
        TargetRuntime runtime,
        int version,
        int targetCell,
        int targetVersion)
    {
        int moveOffset = heightfield.MoveBitsByteOffset(runtime.Definition.bodyType);
        bool targetValid = targetCell >= 0 && targetCell < heightfield.CellCount &&
                           HeightfieldKernels.MoveableBit(
                               heightfield.MoveBits, moveOffset, targetCell);
        if (!targetValid)
        {
            runtime.Direct.SetNoTarget(version, targetVersion);
        }
        else
        {
            runtime.Direct.SetSingleTarget(targetCell, targetVersion);
            runtime.DirectBuildTargetVersion = targetVersion;
            BeginMeasuredBuild(
                runtime.Direct, runtime.DirectBuild, version, runtime.Key, "direct");
        }
    }

    private void QueueEdgeBandRuntime(EdgeBandRuntime runtime, int version)
    {
        runtime.Source.SetSeeds(
            runtime.SourceData.Seeds, runtime.SourceData.Seeds.Count);
        runtime.SourcePolicyDirty = true;
        PrepareSourcePolicyCandidate(runtime);
        BeginMeasuredBuild(
            runtime.Source, runtime.SourceBuild, version, runtime.Key, "source");
    }

    private void BeginMeasuredBuild(
        FlowField field,
        BuildMetrics metrics,
        int version,
        string key,
        string kind)
    {
        metrics.Active = true;
        metrics.StartedAt = Time.realtimeSinceStartupAsDouble;
        metrics.StartFrame = Time.frameCount;
        metrics.Slices = 0;
        metrics.WorkItems = 0;
        metrics.GraphVersion = version;
        metrics.CpuMsApprox = 0.0;
        metrics.MaxSliceMsApprox = 0.0;
        Array.Clear(metrics.WorkByPhase, 0, metrics.WorkByPhase.Length);
        Array.Clear(metrics.SlicesByPhase, 0, metrics.SlicesByPhase.Length);
        Array.Clear(
            metrics.CpuMsApproxByPhase, 0,
            metrics.CpuMsApproxByPhase.Length);
        BeginFieldBuild(field, version);
        if (logBuildLifecycle)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Build", string.Format(
                "key={0} kind={1} graphV={2} queued",
                key, kind, version), this);
        }
    }

    private void BeginFieldBuild(FlowField field, int version)
    {
        field.BeginBuild(
            version,
            heightfield.Payload,
            heightfield.AdjacencyMask,
            heightfield.MoveBits);
    }

    #endregion

    #region Build Scheduling and Publication

    private void TickBuilds()
    {
        frameWorkStopwatch.Restart();
        int rounds = 0;
        double maxSliceMs = 0.0;
        double maxStepMs = 0.0;
        const int maxRoundsPerFrame = 64;
        float frameQuotaCapMs = ActiveFrameQuotaCapMs;

        while (rounds < maxRoundsPerFrame)
        {
            double elapsedMs = frameWorkStopwatch.Elapsed.TotalMilliseconds;
            if (elapsedMs >= frameQuotaCapMs) break;
            if (rounds > 0 &&
                lastBuildSliceMs > 0.001 &&
                elapsedMs + lastBuildSliceMs > frameQuotaCapMs)
                break;

            long heightSetupStarted = Stopwatch.GetTimestamp();
            bool heightSetupStartedAny = TryStartReadyHeightCatchUps();
            if (heightSetupStartedAny && logBuildPressure)
            {
                double setupMs =
                    (Stopwatch.GetTimestamp() - heightSetupStarted) * 1000.0 /
                    Stopwatch.Frequency;
                if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Height", string.Format(
                    "phase=catchup H={0} setupMs={1:F3} fields={2} " +
                    "maxFieldMs={3:F3} maxField={4} heightfieldFlushMs={5:F3} " +
                    "flushColumns={6} affected={7}",
                    heightfield.HeightRevision, setupMs, heightCatchUpStartedCount,
                    heightCatchUpMaxFieldMs,
                    heightCatchUpMaxFieldKey ?? "none",
                    heightfield.LastFlushMilliseconds,
                    heightfield.LastFlushColumnCount,
                    affectedCells.Count), this);
            }
            if (!HasBuildWork()) break;
            if (frameWorkStopwatch.Elapsed.TotalMilliseconds >= frameQuotaCapMs)
                break;

            if (!RunBuildSliceRound(out _, out double buildRoundMs)) break;
            double stepMs =
                frameWorkStopwatch.Elapsed.TotalMilliseconds - elapsedMs;
            lastBuildSliceMs = stepMs;
            maxSliceMs = Math.Max(maxSliceMs, buildRoundMs);
            maxStepMs = Math.Max(maxStepMs, stepMs);
            CommitFinishedBuilds();
            rounds++;
        }

        TrimHeightChangeJournalIfCaughtUp();
        if (!initialCatchUpComplete && IsReady)
            initialCatchUpComplete = true;

        double tickMs = frameWorkStopwatch.Elapsed.TotalMilliseconds;
        if (logSlicePressure && rounds > 0 &&
            (maxSliceMs > frameQuotaCapMs * 1.25 ||
             maxStepMs > frameQuotaCapMs * 1.5 ||
             tickMs > frameQuotaCapMs * 1.5))
        {
            if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Slice", string.Format(
                "H={0} rounds={1} maxSliceMs={2:F3} " +
                "maxStepMs={3:F3} tickMs={4:F3} frameCapMs={5:F2} " +
                "quota=[reset={6} dijkstra={7} forest={8} local={9}]",
                heightfield.HeightRevision, rounds, maxSliceMs,
                maxStepMs, tickMs, frameQuotaCapMs,
                adaptiveResetNodeQuota, adaptiveDijkstraNodeQuota,
                adaptiveForestNodeQuota, adaptiveLocalNodeQuota), this);
        }
    }

    private bool RunBuildSliceRound(
        out int processed,
        out double buildRoundMs)
    {
        long roundStarted = Stopwatch.GetTimestamp();
        // Lists are reused, but their arrays may grow once when active field/probe count
        // reaches a new peak.
        buildHandles.Clear();
        buildSliceProbes.Clear();
        int fieldCount = 0;
        for (int i = 0; i < runtimes.Count; i++)
            if (runtimes[i].Direct.IsBuilding) fieldCount++;
        for (int i = 0; i < edgeRuntimes.Count; i++)
            if (edgeRuntimes[i].Source.IsBuilding) fieldCount++;
        if (fieldCount == 0)
        {
            processed = 0;
            buildRoundMs = 0.0;
            return false;
        }

        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            int fieldQuota = QuotaForField(runtime.Direct, fieldCount);
            AddBuildSliceProbe(runtime.Direct, runtime.Key, "direct", fieldQuota);
            int moveOffset = heightfield.MoveBitsByteOffset(runtime.Definition.bodyType);
            ScheduleFieldSlice(
                runtime.Direct, runtime.Definition, moveOffset, fieldQuota);
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            int fieldQuota = QuotaForField(runtime.Source, fieldCount);
            AddBuildSliceProbe(runtime.Source, runtime.Key, "source", fieldQuota);
            int moveOffset = heightfield.MoveBitsByteOffset(runtime.BodyType);
            ScheduleFieldSlice(
                runtime.Source, runtime.Definition, moveOffset, fieldQuota);
        }

        if (buildHandles.Count > 0)
        {
            JobHandle combined = default;
            for (int i = 0; i < buildHandles.Count; i++)
            {
                combined = i == 0
                    ? buildHandles[i]
                    : JobHandle.CombineDependencies(combined, buildHandles[i]);
            }
            combined.Complete();
        }

        processed = 0;
        buildRoundMs =
            (Stopwatch.GetTimestamp() - roundStarted) * 1000.0 / Stopwatch.Frequency;
        double cpuShareMs = buildRoundMs / Mathf.Max(1, fieldCount);
        LogBuildPhaseRound(buildRoundMs, cpuShareMs);
        UpdateAdaptiveQuotas(cpuShareMs);
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            int directProcessed = ReadBuildProgress(runtime.Direct);
            if (runtime.DirectBuild.Active)
            {
                runtime.DirectBuild.Slices++;
                runtime.DirectBuild.LastActiveFieldCount = fieldCount;
                runtime.DirectBuild.CpuMsApprox += cpuShareMs;
                runtime.DirectBuild.MaxSliceMsApprox = Math.Max(
                    runtime.DirectBuild.MaxSliceMsApprox, cpuShareMs);
            }
            runtime.DirectBuild.WorkItems += directProcessed;
            processed += directProcessed;
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            int sourceProcessed = ReadBuildProgress(runtime.Source);
            if (runtime.SourceBuild.Active)
            {
                runtime.SourceBuild.Slices++;
                runtime.SourceBuild.LastActiveFieldCount = fieldCount;
                runtime.SourceBuild.CpuMsApprox += cpuShareMs;
                runtime.SourceBuild.MaxSliceMsApprox = Math.Max(
                    runtime.SourceBuild.MaxSliceMsApprox, cpuShareMs);
            }
            runtime.SourceBuild.WorkItems += sourceProcessed;
            processed += sourceProcessed;
        }
        return true;
    }

    private void AddBuildSliceProbe(
        FlowField field,
        string key,
        string kind,
        int quota)
    {
        if (field == null || !field.IsBuilding) return;
        // Known allocation risk at a new active-field peak.
        buildSliceProbes.Add(new BuildSliceProbe
        {
            Field = field,
            Key = key,
            Kind = kind,
            IsLocal = field.IsLocallyUpdating,
            PhaseBefore = field.IsLocallyUpdating
                ? FlowBuildPhase.Failed
                : field.BuildingBuildPhase,
            CursorBefore = field.BuildingCursor,
            Quota = quota,
        });
    }

    private void LogBuildPhaseRound(double roundMs, double cpuShareMs)
    {
        if (!logBuildPressure || buildSliceProbes.Count == 0) return;
        bool logThisRound =
            logBuildSliceDetails ||
            roundMs > ActiveFrameQuotaCapMs * 1.25;

        for (int i = 0; i < buildSliceProbes.Count; i++)
        {
            BuildSliceProbe probe = buildSliceProbes[i];
            if (probe.Field == null || !probe.Field.IsBuilding) continue;

            if (probe.IsLocal)
            {
                if (!logThisRound) continue;
                if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.LocalPhase", string.Format(
                    "key={0} kind={1} phase=Local work={2} pending={3} " +
                    "quota={4} roundMs={5:F3} cpuShareMs={6:F3} fields={7}",
                    probe.Key, probe.Kind,
                    probe.Field.LocalProcessedLastSlice,
                    probe.Field.LocalPendingNodes,
                    probe.Quota, roundMs, cpuShareMs,
                    buildSliceProbes.Count), this);
                continue;
            }

            FlowBuildPhase phaseAfter = probe.Field.BuildingBuildPhase;
            int phaseIndex = Mathf.Clamp(
                (int)probe.PhaseBefore, 0,
                (int)FlowBuildPhase.Failed);
            int workUnits = probe.Field.BuildingWorkUnitsLastSlice;
            BuildMetrics metrics = probe.Kind == "source"
                ? FindSourceMetrics(probe.Key)
                : FindDirectMetrics(probe.Key);
            if (metrics != null && metrics.Active)
            {
                metrics.WorkByPhase[phaseIndex] += workUnits;
                metrics.SlicesByPhase[phaseIndex]++;
                metrics.CpuMsApproxByPhase[phaseIndex] += cpuShareMs;
            }

            if (!logThisRound && phaseAfter == probe.PhaseBefore) continue;
            if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.BuildPhase", string.Format(
                "key={0} kind={1} phase={2}->{3} work={4} " +
                "cursor={5}->{6} quota={7} roundMs={8:F3} " +
                "cpuShareMs={9:F3} fields={10}",
                probe.Key, probe.Kind, probe.PhaseBefore, phaseAfter,
                workUnits, probe.CursorBefore, probe.Field.BuildingCursor,
                probe.Quota, roundMs, cpuShareMs,
                buildSliceProbes.Count), this);
        }
    }

    private BuildMetrics FindDirectMetrics(string key)
    {
        for (int i = 0; i < runtimes.Count; i++)
        {
            if (runtimes[i].Key == key) return runtimes[i].DirectBuild;
        }
        return null;
    }

    private BuildMetrics FindSourceMetrics(string key)
    {
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            if (edgeRuntimes[i].Key == key) return edgeRuntimes[i].SourceBuild;
        }
        return null;
    }

    private static string FormatBuildPhaseBreakdown(BuildMetrics metrics)
    {
        return string.Format(
            "Reset {0}/{1}/{2:F3}ms, Seed {3}/{4}/{5:F3}ms, " +
            "Dijkstra {6}/{7}/{8:F3}ms, Forest {9}/{10}/{11:F3}ms",
            metrics.WorkByPhase[(int)FlowBuildPhase.Reset],
            metrics.SlicesByPhase[(int)FlowBuildPhase.Reset],
            metrics.CpuMsApproxByPhase[(int)FlowBuildPhase.Reset],
            metrics.WorkByPhase[(int)FlowBuildPhase.Seed],
            metrics.SlicesByPhase[(int)FlowBuildPhase.Seed],
            metrics.CpuMsApproxByPhase[(int)FlowBuildPhase.Seed],
            metrics.WorkByPhase[(int)FlowBuildPhase.Dijkstra],
            metrics.SlicesByPhase[(int)FlowBuildPhase.Dijkstra],
            metrics.CpuMsApproxByPhase[(int)FlowBuildPhase.Dijkstra],
            metrics.WorkByPhase[(int)FlowBuildPhase.BuildForest],
            metrics.SlicesByPhase[(int)FlowBuildPhase.BuildForest],
            metrics.CpuMsApproxByPhase[(int)FlowBuildPhase.BuildForest]);
    }

    private string FormatAdaptiveQuotaSnapshot()
    {
        return string.Format(
            "reset={0}, dijkstra={1}, forest={2}, local={3}",
            adaptiveResetNodeQuota, adaptiveDijkstraNodeQuota,
            adaptiveForestNodeQuota, adaptiveLocalNodeQuota);
    }

    private void ScheduleFieldSlice(
        FlowField field,
        FlowFieldTargetDefinition definition,
        int moveOffset,
        int nodeQuota)
    {
        ScheduleFieldSliceCore(
            field, moveOffset, nodeQuota,
            definition.useFallHops,
            FallHopMaxSteps(definition),
            definition.fallHopNeedsDrop,
            FallHopMinDropFixed(definition));
    }

    private void ScheduleFieldSlice(
        FlowField field,
        FlowFieldEdgeBandDefinition definition,
        int moveOffset,
        int nodeQuota)
    {
        ScheduleFieldSliceCore(
            field, moveOffset, nodeQuota,
            definition.useFallHops,
            FallHopMaxSteps(definition),
            definition.fallHopNeedsDrop,
            FallHopMinDropFixed(definition));
    }

    private void ScheduleFieldSliceCore(
        FlowField field,
        int moveOffset,
        int nodeQuota,
        bool useFallHops,
        int maxFallSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        if (!field.IsBuilding) return;

        if (field.IsLocallyUpdating)
        {
            if (field.LocalPendingNodes <= minParallelItems)
            {
                field.RunLocalDecreaseStep(
                    heightfield.Geometry, moveOffset, nodeQuota,
                    useFallHops, maxFallSteps, fallHopNeedsDrop,
                    fallHopMinDropFixed);
            }
            else
            {
                buildHandles.Add(field.ScheduleLocalDecreaseStep(
                    heightfield.Geometry, moveOffset, nodeQuota,
                    useFallHops, maxFallSteps, fallHopNeedsDrop,
                    fallHopMinDropFixed));
            }
            return;
        }

        buildHandles.Add(field.ScheduleBuildStep(
            heightfield.Geometry, moveOffset, nodeQuota,
            useFallHops, maxFallSteps, fallHopNeedsDrop,
            fallHopMinDropFixed));
    }

    private static int ReadBuildProgress(FlowField field)
    {
        if (field == null || !field.IsBuilding) return 0;
        if (field.IsLocallyUpdating) return field.LocalProcessedLastSlice;
        return field.BuildingWorkUnitsLastSlice;
    }

    private int QuotaForField(FlowField field, int fieldCount)
    {
        int adaptiveQuota;
        if (field.IsLocallyUpdating)
        {
            adaptiveQuota = adaptiveLocalNodeQuota;
        }
        else
        {
            switch (field.BuildingBuildPhase)
            {
                case FlowBuildPhase.Reset:
                    adaptiveQuota = adaptiveResetNodeQuota;
                    break;
                case FlowBuildPhase.Dijkstra:
                    adaptiveQuota = adaptiveDijkstraNodeQuota;
                    break;
                case FlowBuildPhase.BuildForest:
                    adaptiveQuota = adaptiveForestNodeQuota;
                    break;
                default:
                    adaptiveQuota = 32;
                    break;
            }
        }
        return Mathf.Max(32, adaptiveQuota / Mathf.Max(1, fieldCount));
    }

    private void UpdateAdaptiveQuotas(double fieldElapsedMs)
    {
        for (int i = 0; i < buildSliceProbes.Count; i++)
        {
            BuildSliceProbe probe = buildSliceProbes[i];
            if (probe.Field == null || !probe.Field.IsBuilding) continue;
            int workUnits = ReadBuildProgress(probe.Field);
            if (workUnits <= 0) continue;

            int measuredQuota = fieldElapsedMs > 0.001
                ? Mathf.FloorToInt(
                    (float)(workUnits / fieldElapsedMs) *
                    ActiveFrameQuotaCapMs)
                : probe.Quota;
            measuredQuota = Mathf.Max(32, measuredQuota);

            if (probe.IsLocal)
            {
                adaptiveLocalNodeQuota = ClampFrontierQuota(measuredQuota);
                continue;
            }

            switch (probe.PhaseBefore)
            {
                case FlowBuildPhase.Reset:
                    adaptiveResetNodeQuota = ClampLinearQuota(measuredQuota);
                    break;
                case FlowBuildPhase.Dijkstra:
                    adaptiveDijkstraNodeQuota = ClampFrontierQuota(measuredQuota);
                    break;
                case FlowBuildPhase.BuildForest:
                    adaptiveForestNodeQuota = ClampLinearQuota(measuredQuota);
                    break;
            }
        }
    }

    private int ClampLinearQuota(int value)
    {
        return Mathf.Clamp(value, 32, maxNodeQuotaPerFrame);
    }

    private int ClampFrontierQuota(int value)
    {
        return Mathf.Clamp(
            value, 32,
            Mathf.Min(maxNodeQuotaPerFrame, maxFrontierNodeQuota));
    }

    private void CommitFinishedBuilds()
    {
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            CommitFinishedField(
                runtime.Direct, runtime.Key, "direct",
                runtime.DirectBuild, runtime.TargetVersion,
                runtime.DirectBuildTargetVersion);
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            int previousVersion = runtime.Source.PublishedVersion;
            CommitFinishedField(
                runtime.Source, runtime.Key, "source",
                runtime.SourceBuild, -1, -1);
            if (runtime.Source.PublishedVersion != previousVersion)
                PublishSourcePolicyCandidate(runtime);
        }
    }

    private void CommitFinishedField(
        FlowField field,
        string key,
        string kind,
        BuildMetrics metrics,
        int latestTargetVersion,
        int buildTargetVersion)
    {
        if (field.IsFullBuildFinished)
        {
            int builtVersion = field.BuildingVersion;
            bool committed = field.TryCommitIfBuilt();
            if (committed && logPublish)
            {
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Publish", string.Format(
                    "H={0} key={1} kind={2} published={3}",
                    builtVersion, key, kind, field.PublishedVersion), this);
            }
            if (committed && logBuildPressure && metrics.Active)
            {
                double wallMs =
                    (Time.realtimeSinceStartupAsDouble - metrics.StartedAt) * 1000.0;
                int wallFrames = Time.frameCount - metrics.StartFrame + 1;
                string phaseBreakdown = FormatBuildPhaseBreakdown(metrics);
                string quotaSnapshot = FormatAdaptiveQuotaSnapshot();
                if (enableLogs) FlowLog.Pressure(enableLogs, "Flow.Pressure.Build", string.Format(
                    "key={0} kind={1} graphV={2} " +
                    "buildTargetV={3} publishedTargetV={4} latestTargetV={5} " +
                    "wallMs={6:F2} frames={7} slices={8} work={9} " +
                    "cpuApproxMs={10:F3} maxSliceApproxMs={11:F3} " +
                    "quota=[{12}] frameCapMs={13:F2} activeFields={14} " +
                    "phases=[{15}]",
                    key,
                    kind,
                    metrics.GraphVersion,
                    buildTargetVersion,
                    field.PublishedTargetVersion,
                    latestTargetVersion,
                    wallMs,
                    wallFrames,
                    metrics.Slices,
                    metrics.WorkItems,
                    metrics.CpuMsApprox,
                    metrics.MaxSliceMsApprox,
                    quotaSnapshot,
                    ActiveFrameQuotaCapMs,
                    metrics.LastActiveFieldCount,
                    phaseBreakdown), this);
            }
            if (committed)
            {
                metrics.Active = false;
                if (logBuildLifecycle)
                {
                    if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Build", string.Format(
                        "key={0} kind={1} graphV={2} published",
                        key, kind, metrics.GraphVersion), this);
                }
            }
        }

        if (field.CompleteLocalDecreaseIfDone() && logPublish)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Publish", string.Format(
                "H={0} key={1} kind={2} local={3}",
                field.PublishedVersion, key, kind, field.PublishedVersion), this);
        }
    }

    private bool TryStartReadyHeightCatchUps()
    {
        bool started = false;
        heightCatchUpStartedCount = 0;
        heightCatchUpMaxFieldMs = 0.0;
        heightCatchUpMaxFieldKey = null;
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            bool fieldStarted = TryStartDirectHeightCatchUp(runtime.Direct, runtime);
            started |= fieldStarted;
            if (fieldStarted)
            {
                heightCatchUpStartedCount++;
                return started;
            }
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            bool fieldStarted = TryStartEdgeHeightCatchUp(runtime.Source, runtime);
            started |= fieldStarted;
            if (fieldStarted)
            {
                heightCatchUpStartedCount++;
                return started;
            }
        }
        return started;
    }

    private bool TryStartDirectHeightCatchUp(FlowField field, TargetRuntime runtime)
    {
        long setupStarted = Stopwatch.GetTimestamp();
        int currentRevision = heightfield.HeightRevision;
        if (field.IsBuilding || field.GraphVersion >= currentRevision)
            return false;

        int fromVersion = field.GraphVersion;
        CollectAffectedCellsSince(fromVersion);
        PrepareAffectedCellScratch();
        int maxLocalNodes = Mathf.CeilToInt(
            heightfield.CellCount * maxLocalAffectedCellRatio);
        bool localAffectedWithinBudget =
            affectedCells.Count <= maxLocalNodes;

        string decision = PlanDirectHeightUpdate(
            runtime, currentRevision, maxLocalNodes, localAffectedWithinBudget);
        double setupMs =
            (Stopwatch.GetTimestamp() - setupStarted) * 1000.0 / Stopwatch.Frequency;
        if (setupMs > heightCatchUpMaxFieldMs)
        {
            heightCatchUpMaxFieldMs = setupMs;
            heightCatchUpMaxFieldKey = runtime.Key + "|direct";
        }

        if (logHeightUpdates)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Height.CatchUp", string.Format(
                "H={0} from={1} key={2} direct affected={3} " +
                "decision={4} setupMs={5:F3} localResult={6} invalid={7} " +
                "seedChecks={8} collectMs={9:F3} copyMs={10:F3} mutateMs={11:F3} " +
                "seedMs={12:F3} boundary={13} boundaryDetectMs={14:F3}",
                currentRevision, fromVersion, runtime.Key,
                affectedCells.Count, decision, setupMs,
                field.LastLocalUpdateResult,
                field.LastLocalInvalidNodes,
                field.LastLocalSeedNodeChecks,
                field.LastLocalCollectMs,
                field.LastLocalGraphCopyMs,
                field.LastLocalMutateMs,
                field.LastLocalSeedMs,
                field.LastLocalBoundaryNodes,
                field.LastLocalBoundaryDetectMs), this);
        }
        return field.IsBuilding || field.GraphVersion >= currentRevision;
    }

    private bool TryStartEdgeHeightCatchUp(FlowField field, EdgeBandRuntime runtime)
    {
        long setupStarted = Stopwatch.GetTimestamp();
        int currentRevision = heightfield.HeightRevision;
        if (field.IsBuilding || field.GraphVersion >= currentRevision)
            return false;

        int fromVersion = field.GraphVersion;
        CollectAffectedCellsSince(fromVersion);
        PrepareAffectedCellScratch();
        int maxLocalNodes = Mathf.CeilToInt(
            heightfield.CellCount * maxLocalAffectedCellRatio);
        bool localAffectedWithinBudget = affectedCells.Count <= maxLocalNodes;
        string decision = PlanSourceHeightUpdate(
            runtime, currentRevision, maxLocalNodes, localAffectedWithinBudget);
        double setupMs =
            (Stopwatch.GetTimestamp() - setupStarted) * 1000.0 / Stopwatch.Frequency;
        if (setupMs > heightCatchUpMaxFieldMs)
        {
            heightCatchUpMaxFieldMs = setupMs;
            heightCatchUpMaxFieldKey = runtime.Key + "|source";
        }
        if (logHeightUpdates)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Height.CatchUp", string.Format(
                "H={0} from={1} key={2} source affected={3} " +
                "decision={4} setupMs={5:F3} localResult={6} invalid={7} " +
                "seedChecks={8} collectMs={9:F3} copyMs={10:F3} mutateMs={11:F3} " +
                "seedMs={12:F3} boundary={13} boundaryDetectMs={14:F3} " +
                "connectionMs={15:F3} priorityMs={16:F3} " +
                "policyMs={17:F3} routeCap={18} overflow={19}",
                currentRevision, fromVersion, runtime.Key,
                affectedCells.Count, decision, setupMs,
                field.LastLocalUpdateResult,
                field.LastLocalInvalidNodes,
                field.LastLocalSeedNodeChecks,
                field.LastLocalCollectMs,
                field.LastLocalGraphCopyMs,
                field.LastLocalMutateMs,
                field.LastLocalSeedMs,
                field.LastLocalBoundaryNodes,
                field.LastLocalBoundaryDetectMs,
                runtime.LastConnectionTargetsMs,
                runtime.LastSeedPrioritiesMs,
                runtime.LastSourcePolicyMs,
                routeScratch.Capacity,
                routeScratch.Overflowed), this);
        }
        return field.IsBuilding || field.GraphVersion >= currentRevision;
    }

    private void PrepareAffectedCellScratch()
    {
        affectedCellSet.Clear();
        for (int i = 0; i < affectedCells.Count; i++)
            affectedCellSet.Add(affectedCells[i]);
    }

    private void TrimHeightChangeJournalIfCaughtUp()
    {
        if (HasBuildWork()) return;
        int currentRevision = heightfield.HeightRevision;
        for (int i = 0; i < runtimes.Count; i++)
        {
            if (runtimes[i].Direct.GraphVersion < currentRevision) return;
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            if (edgeRuntimes[i].Source.GraphVersion < currentRevision) return;
        }

        heightChangeJournal.Clear();
        journalAffectedColumns.Clear();
        dirtyColumns.Clear();
        dirtyCells.Clear();
        lastQueuedHeightRevision = currentRevision;
    }

    private int FallHopMaxSteps(FlowFieldTargetDefinition definition)
    {
        if (!definition.useFallHops || definition.fallHopMaxDistance <= 0f) return 1;
        return Mathf.Max(1, Mathf.RoundToInt(
            definition.fallHopMaxDistance / heightfield.CellSpacing));
    }

    private int FallHopMaxSteps(FlowFieldEdgeBandDefinition definition)
    {
        if (!definition.useFallHops || definition.fallHopMaxDistance <= 0f) return 1;
        return Mathf.Max(1, Mathf.RoundToInt(
            definition.fallHopMaxDistance / heightfield.CellSpacing));
    }

    private int FallHopMinDropFixed(FlowFieldTargetDefinition definition)
    {
        if (!definition.useFallHops || !definition.fallHopNeedsDrop) return 0;
        return Mathf.Max(1, Mathf.RoundToInt(
            definition.fallHopMinDropHeight / heightfield.HeightStep));
    }

    private int FallHopMinDropFixed(FlowFieldEdgeBandDefinition definition)
    {
        if (!definition.useFallHops || !definition.fallHopNeedsDrop) return 0;
        return Mathf.Max(1, Mathf.RoundToInt(
            definition.fallHopMinDropHeight / heightfield.HeightStep));
    }

    private bool HasBuildWork()
    {
        for (int i = 0; i < runtimes.Count; i++)
        {
            if (runtimes[i].Direct.IsBuilding) return true;
        }
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            if (edgeRuntimes[i].Source.IsBuilding) return true;
        }
        return false;
    }

    #endregion

    #region Public Queries and Source Routing

    public void SubmitTargetCell(string targetId, int bodyType, int cellId, int targetVersion)
    {
        TargetRuntime runtime = FindRuntime(targetId, bodyType);
        if (runtime == null) return;
        SubmitRuntimeTargetCell(runtime, cellId, targetVersion);
    }

    /// <summary>按目标提供器提交到它注册的全部体型场。</summary>
    public bool SubmitTargetCell(
        FlowFieldTargetProvider targetSource,
        int cellId,
        int targetVersion)
    {
        if (targetSource == null) return false;
        if (targetSource.TargetKind != FlowFieldTargetKind.Dynamic)
        {
            if (enableLogs) FlowLog.Warning(enableLogs,
                "Flow.Warning",
                "Static provider rejects dynamic target submit: " + targetSource.name,
                targetSource);
            return false;
        }

        bool submitted = false;
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            if (runtime.Definition.targetSource != targetSource) continue;
            submitted |= SubmitRuntimeTargetCell(runtime, cellId, targetVersion);
        }
        return submitted;
    }

    private bool SubmitRuntimeTargetCell(
        TargetRuntime runtime,
        int cellId,
        int targetVersion)
    {
        if (runtime.Definition.ResolveTargetKind() != FlowFieldTargetKind.Dynamic)
        {
            if (enableLogs) FlowLog.Warning(enableLogs,
                "Flow.Warning",
                "Static target rejects dynamic target submit: " + runtime.Key, this);
            return false;
        }
        if (targetVersion <= runtime.TargetVersion && runtime.TargetVersion != 0) return false;
        if (cellId < 0)
        {
            runtime.TargetCell = -1;
            runtime.TargetVersion = targetVersion;
            runtime.TargetDirty = true;
            hasPendingTargetChange = true;
            return true;
        }
        if (cellId == runtime.TargetCell)
        {
            runtime.TargetVersion = targetVersion;
            if (!runtime.Direct.IsBuilding &&
                runtime.Direct.PublishedTargetCell == cellId)
                runtime.Direct.SetPublishedTargetVersion(targetVersion);
            else
                runtime.Direct.SetBuildingTargetVersionIfCell(cellId, targetVersion);
            return true;
        }

        runtime.TargetCell = cellId;
        runtime.TargetVersion = targetVersion;
        runtime.TargetDirty = true;
        hasPendingTargetChange = true;
        return true;
    }

    public bool TryGetNext(
        string fieldId, int bodyType, FlowFieldKind kind, int cellId, out int nextCell)
    {
        if (kind == FlowFieldKind.Source)
            return TryGetEdgeIngressNext(
                fieldId, bodyType, cellId, out nextCell);

        FlowField field = ResolveField(fieldId, bodyType, kind);
        if (field == null)
        {
            nextCell = -1;
            return false;
        }
        return field.TryGetNext(cellId, out nextCell);
    }

    /// <summary>只读最近源格外场；完整导航应使用 TryGetEdgeIngressNext。</summary>
    public bool TryGetSourceMainNext(
        string edgeBandId, int bodyType, int cellId, out int nextCell)
    {
        nextCell = -1;
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime == null) return false;
        if (IsSourceEdgeCell(edgeBandId, bodyType, cellId))
            return true;
        return runtime.Source.TryGetNext(cellId, out nextCell);
    }

    public bool TryGetNext(
        int targetIndex,
        int bodyType,
        FlowFieldKind kind,
        int cellId,
        out int nextCell)
    {
        if (kind != FlowFieldKind.Direct)
        {
            nextCell = -1;
            return false;
        }
        TargetRuntime runtime = FindRuntime(targetIndex, bodyType);
        FlowField field = runtime != null ? runtime.Direct : null;
        if (field == null)
        {
            nextCell = -1;
            return false;
        }
        return field.TryGetNext(cellId, out nextCell);
    }

    public bool IsDirectlyReachable(int targetIndex, int bodyType, int cellId)
    {
        TargetRuntime runtime = FindRuntime(targetIndex, bodyType);
        return runtime != null && runtime.Direct.IsReachable(cellId);
    }

    public bool TryGetDirectNext(
        int targetIndex, int bodyType, int cellId, out int nextCell)
    {
        return TryGetNext(
            targetIndex, bodyType, FlowFieldKind.Direct, cellId, out nextCell);
    }

    /// <summary>
    /// 正式边缘带单步导航：最近源格主场 + 源格优先级交接 + edge leg。
    /// 只有边缘入口返回 nextCell=-1；源格本身不是正常终点。
    /// </summary>
    public bool TryGetEdgeIngressNext(
        string edgeBandId, int bodyType, int cellId, out int nextCell)
    {
        nextCell = -1;
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime == null) return false;
        if (IsSourceEdgeCell(edgeBandId, bodyType, cellId))
            return true;
        if (runtime.SourceRouteNext.TryGetValue(cellId, out nextCell))
            return true;
        if (IsSourceCell(edgeBandId, bodyType, cellId))
            return false;
        return runtime.Source.TryGetNext(cellId, out nextCell);
    }

    public bool SourceNavigatesToEdge(string edgeBandId, int bodyType)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        return runtime != null && runtime.SourcePublishedHasEdgeRoute;
    }

    /// <summary>
    /// Whether the specific SourceCell currently has a Source-policy route to this edge band.
    /// This is a read-only query using the published Source policy and reusable scratch path.
    /// </summary>
    public bool IsSourceConnectedToEdge(
        string edgeBandId,
        int bodyType,
        int sourceCell)
    {
        return TryGetSourceConnectionTarget(
            edgeBandId, bodyType, sourceCell, out _);
    }

    /// <summary>
    /// 查询 Source 格是否已物理连通，并在当前图可走时返回通往边缘带的第一步。
    /// 返回的 next 只供正式 Source 场发布前临时消费，不替代正式流场结果。
    /// </summary>
    public bool TryGetSourceConnectionTarget(
        string edgeBandId,
        int bodyType,
        int sourceCell,
        out int temporaryNextCell)
    {
        temporaryNextCell = -1;
        if (!IsSourceCell(edgeBandId, bodyType, sourceCell))
            return false;
        if (TryBuildSourceRoutingPath(
                edgeBandId, bodyType, sourceCell,
                sourceConnectivityProbePath,
                out _, out bool policyConnects) &&
            policyConnects)
        {
            if (sourceConnectivityProbePath.Count >= 2)
                temporaryNextCell = sourceConnectivityProbePath[1];
            return true;
        }

        // The published policy can lag the latest height revision. Probe the current graph as
        // well, so a SourceCell that has just become connected cannot contribute more corpses.
        if (!TryBuildSourceToEdgePath(
                edgeBandId, bodyType, sourceCell,
                sourceConnectivityProbePath, out _))
            return false;
        if (sourceConnectivityProbePath.Count >= 2)
            temporaryNextCell = sourceConnectivityProbePath[1];
        return true;
    }

    /// <summary>边缘带及其衔接格在 Source 场中一律终止，由 Direct 场接手。</summary>
    public bool IsSourceEdgeCell(string edgeBandId, int bodyType, int cellId)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null || cellId < 0) return false;
        if (runtime.SourceData.ConnectionTargetSet.Contains(cellId)) return true;
        return runtime.SourceData.RimCellSet.Contains(cellId);
    }

    /// <summary>
    /// 当前格是否属于任一体型匹配的边缘带。该查询只服务低频导航后处理，
    /// 不是每帧流场消费路径。
    /// </summary>
    public bool IsEdgeBandCell(int bodyType, int cellId)
    {
        if (cellId < 0) return false;
        for (int i = 0; i < edgeRuntimes.Count; i++)
        {
            EdgeBandRuntime runtime = edgeRuntimes[i];
            if (runtime?.Definition == null ||
                runtime.Definition.bodyType != bodyType ||
                runtime.SourceData == null)
                continue;
            if (runtime.SourceData.ConnectionTargetSet.Contains(cellId) ||
                runtime.SourceData.RimCellSet.Contains(cellId))
                return true;
        }
        return false;
    }

    public bool IsDirectlyReachable(string targetId, int bodyType, int cellId)
    {
        TargetRuntime runtime = FindRuntime(targetId, bodyType);
        return runtime != null && runtime.Direct.IsReachable(cellId);
    }

    public bool IsSourceCell(string edgeBandId, int bodyType, int cellId)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        return runtime != null && runtime.SourceData != null &&
               runtime.SourceData.SourceCellSet.Contains(cellId);
    }

    public int GetSourceCellCount(string edgeBandId, int bodyType)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        return runtime?.SourceData?.SourceCells.Count ?? 0;
    }

    public bool TryGetEdgeEntry(
        string edgeBandId,
        int bodyType,
        int currentCell,
        out int entryCell)
    {
        entryCell = -1;
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime == null || !runtime.SourcePublishedHasEdgeRoute)
            return false;
        if (!TryBuildFieldPath(
                edgeBandId, bodyType, FlowFieldKind.Source,
                currentCell, sourceEntryProbePath) ||
            sourceEntryProbePath.Count == 0)
            return false;
        int nearestSource = sourceEntryProbePath[sourceEntryProbePath.Count - 1];
        if (!TryBuildSourceRoutingPath(
                edgeBandId, bodyType, nearestSource,
                sourceHandoffProbePath, out int exitSourceCell,
                out bool connectsToEdge) ||
            !connectsToEdge)
            return false;
        return TryBuildSourceToEdgePath(
            edgeBandId, bodyType, exitSourceCell,
            sourceEdgeProbePath, out entryCell);
    }

    public bool CanReachTargetViaEdge(
        string edgeBandId,
        int bodyType,
        int currentCell,
        int targetIndex)
    {
        return TryGetEdgeEntry(
                   edgeBandId, bodyType, currentCell, out int entryCell) &&
               IsDirectlyReachable(targetIndex, bodyType, entryCell);
    }

    public int CopyReachableTargetsForEdge(
        string edgeBandId,
        int bodyType,
        List<int> destination)
    {
        destination.Clear();
        EdgeBandRuntime edge = FindEdgeRuntime(edgeBandId, bodyType);
        if (edge == null || !edge.SourcePublishedHasEdgeRoute) return 0;
        for (int targetIndex = 0; targetIndex < runtimes.Count; targetIndex++)
        {
            TargetRuntime target = runtimes[targetIndex];
            if (target.BodyType != bodyType || target.TargetIndex < 0) continue;
            bool reachable = false;
            for (int i = 0; i < edge.SourceData.ConnectionTargets.Count; i++)
            {
                if (!target.Direct.IsReachable(edge.SourceData.ConnectionTargets[i]))
                    continue;
                reachable = true;
                break;
            }
            if (reachable && !destination.Contains(target.TargetIndex))
                destination.Add(target.TargetIndex);
        }
        return destination.Count;
    }

    public bool EdgeBandCanReachTarget(
        string edgeBandId,
        int bodyType,
        int targetIndex)
    {
        EdgeBandRuntime edge = FindEdgeRuntime(edgeBandId, bodyType);
        TargetRuntime target = FindRuntime(targetIndex, bodyType);
        if (edge == null || target == null ||
            !edge.SourcePublishedHasEdgeRoute)
            return false;
        for (int i = 0; i < edge.SourceData.ConnectionTargets.Count; i++)
        {
            if (target.Direct.IsReachable(edge.SourceData.ConnectionTargets[i]))
                return true;
        }
        return false;
    }

    public int CopyReachableTargetsForEdgeEntry(
        string edgeBandId,
        int bodyType,
        int entryCell,
        List<int> destination)
    {
        destination.Clear();
        EdgeBandRuntime edge = FindEdgeRuntime(edgeBandId, bodyType);
        if (edge == null ||
            !edge.SourceData.ConnectionTargetSet.Contains(entryCell))
            return 0;
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime target = runtimes[i];
            if (target.BodyType != bodyType || target.TargetIndex < 0) continue;
            if (!target.Direct.IsReachable(entryCell)) continue;
            if (!destination.Contains(target.TargetIndex))
                destination.Add(target.TargetIndex);
        }
        return destination.Count;
    }

    public bool TryGetRouteInfo(
        string fieldId,
        int bodyType,
        FlowFieldKind kind,
        int cellId,
        out long routeCost,
        out int sourceCell)
    {
        FlowField field = ResolveField(fieldId, bodyType, kind);
        if (field == null || !field.IsReachable(cellId))
        {
            routeCost = FlowFieldKernels.InfiniteCost;
            sourceCell = -1;
            return false;
        }
        routeCost = field.GetCost(cellId);
        sourceCell = kind == FlowFieldKind.Source ? field.GetSourceCell(cellId) : cellId;
        return true;
    }

    public bool TryGetSourceSeed(
        string edgeBandId,
        int bodyType,
        int sourceCell,
        out FlowFieldSourceSeed seed)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData != null)
        {
            List<FlowFieldSourceSeed> seeds = runtime.SourceData.Seeds;
            for (int i = 0; i < seeds.Count; i++)
            {
                if (seeds[i].SourceCell != sourceCell) continue;
                seed = seeds[i];
                return true;
            }
        }
        seed = default;
        return false;
    }

    public bool TryGetTargetInfo(int targetIndex, out FlowFieldTargetInfo info)
    {
        for (int i = 0; i < registeredTargets.Count; i++)
        {
            if (registeredTargets[i].TargetIndex != targetIndex) continue;
            info = registeredTargets[i];
            return true;
        }
        info = default;
        return false;
    }

    public bool TryGetEdgeBandInfo(
        string edgeBandId, int bodyType, out FlowFieldEdgeBandInfo info)
    {
        for (int i = 0; i < registeredEdgeBands.Count; i++)
        {
            FlowFieldEdgeBandInfo candidate = registeredEdgeBands[i];
            if (candidate.BodyType != bodyType ||
                !string.Equals(
                    candidate.EdgeBandId, edgeBandId, StringComparison.Ordinal))
                continue;
            info = candidate;
            return true;
        }
        info = default;
        return false;
    }

    public bool TryGetEdgeBandDefinition(
        string edgeBandId,
        int bodyType,
        out FlowFieldEdgeBandDefinition definition)
    {
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        definition = runtime?.Definition;
        return definition != null;
    }

    public bool TryGetTargetCell(int targetIndex, int bodyType, out int cellId)
    {
        TargetRuntime runtime = FindRuntime(targetIndex, bodyType);
        if (runtime == null)
        {
            cellId = -1;
            return false;
        }
        cellId = runtime.Direct.PublishedTargetCell >= 0
            ? runtime.Direct.PublishedTargetCell
            : runtime.TargetCell;
        return cellId >= 0;
    }

    public bool TryGetTargetCell(string targetId, int bodyType, out int cellId)
    {
        TargetRuntime runtime = FindRuntime(targetId, bodyType);
        if (runtime == null)
        {
            cellId = -1;
            return false;
        }
        cellId = runtime.Direct.PublishedTargetCell >= 0
            ? runtime.Direct.PublishedTargetCell
            : runtime.TargetCell;
        return cellId >= 0;
    }

    /// <summary>供 Edit Mode 调试器读取注册配置；不要求流场已初始化。</summary>
    public bool TryGetTargetDefinition(
        string targetId, int bodyType, out FlowFieldTargetDefinition definition)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            FlowFieldTargetDefinition candidate = targets[i];
            if (candidate == null || candidate.bodyType != bodyType) continue;
            if (!string.Equals(candidate.ResolveId(i), targetId, StringComparison.Ordinal))
                continue;
            definition = candidate;
            return true;
        }
        definition = null;
        return false;
    }

    public int CopyRimCells(string edgeBandId, int bodyType, List<int> destination)
    {
        destination.Clear();
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null) return 0;
        destination.AddRange(runtime.SourceData.RimCells);
        return destination.Count;
    }

    public int CopySourceCells(string edgeBandId, int bodyType, List<int> destination)
    {
        destination.Clear();
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null) return 0;
        destination.AddRange(runtime.SourceData.SourceCells);
        return destination.Count;
    }

    public FlowFieldState GetFieldState(
        string fieldId, int bodyType, FlowFieldKind kind)
    {
        FlowField field = ResolveField(fieldId, bodyType, kind);
        if (field != null) return field.State;
        return kind == FlowFieldKind.Direct
            ? FlowFieldState.Uninitialized
            : FlowFieldState.NoSource;
    }

    /// <summary>沿指定场读取完整格链；沿到场源时返回 true。</summary>
    public bool TryBuildFieldPath(
        string fieldId,
        int bodyType,
        FlowFieldKind kind,
        int startCell,
        List<int> path)
    {
        path.Clear();
        bool terminal = kind == FlowFieldKind.Direct
            ? IsDirectlyReachable(fieldId, bodyType, startCell)
            : IsSourceCell(fieldId, bodyType, startCell) ||
              IsSourceEdgeCell(fieldId, bodyType, startCell);
        bool started = kind == FlowFieldKind.Source
            ? TryGetSourceMainNext(
                fieldId, bodyType, startCell, out int next)
            : TryGetNext(fieldId, bodyType, kind, startCell, out next);
        if (!started &&
            !terminal)
            return false;

        int cell = startCell;
        int guard = Mathf.Max(1, heightfield != null ? heightfield.CellCount : 1);
        while (guard-- > 0)
        {
            path.Add(cell);
            if (kind == FlowFieldKind.Source &&
                IsSourceEdgeCell(fieldId, bodyType, cell))
                return true;
            bool advanced = kind == FlowFieldKind.Source
                ? TryGetSourceMainNext(fieldId, bodyType, cell, out next)
                : TryGetNext(fieldId, bodyType, kind, cell, out next);
            if (!advanced)
                return false;
            if (next < 0) return true;
            if (next == cell) return false;
            cell = next;
        }
        return false;
    }

    /// <summary>
    /// 源格策略的连通探测：从源格做限定列圈数的有界 BFS，判断能否走到边缘衔接格。
    /// 结果用于独立交接策略和消费覆盖层，不写入 Source 主场。
    /// </summary>
    public bool TryBuildSourceToEdgePath(
        string edgeBandId,
        int bodyType,
        int sourceCell,
        List<int> path,
        out int edgeCell)
    {
        path.Clear();
        edgeCell = -1;
        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null || runtime.Definition == null ||
            sourceCell < 0 || heightfield == null || !heightfield.IsReady ||
            runtime.SourceData.ConnectionTargets.Count == 0)
            return false;

        HeightfieldGeometry geo = heightfield.Geometry;
        NativeArray<ulong> mask = heightfield.AdjacencyMask;
        NativeArray<byte> moveBits = heightfield.MoveBits;
        NativeArray<byte> payload = heightfield.Payload;
        int k = geo.slotCapacity;
        int cellCount = heightfield.CellCount;
        int moveOffset = heightfield.MoveBitsByteOffset(bodyType);
        int maxRings = Mathf.Max(1, runtime.Definition.connectedSearchRings);
        int maxFallSteps = FallHopMaxSteps(runtime.Definition);
        if (runtime.Definition.transitionRule ==
                FlowTransitionRule.BothEndsMoveable &&
            !HeightfieldKernels.MoveableBit(
                moveBits, moveOffset, sourceCell))
            return false;
        PrepareRouteScratch(maxRings, k);

        int sourceColumn = HeightfieldKernels.ColOf(sourceCell, k);
        int sourceRow = HeightfieldKernels.PlayableRowOf(
            sourceColumn, geo.columnsPerRow);
        int sourceQ = HeightfieldKernels.AxialQ(
            sourceRow, HeightfieldKernels.PlayableColOf(sourceColumn, geo.columnsPerRow));
        int head = 0;
        int reachedIndex = -1;
        routeScratch.AddRoot(sourceCell);

        while (head < routeScratch.Count)
        {
            int current = routeScratch.CellAt(head);
            if (runtime.SourceData.ConnectionTargetSet.Contains(current))
            {
                reachedIndex = head;
                head++;
                break;
            }

            int currentColumn = HeightfieldKernels.ColOf(current, k);
            bool shifted = HeightfieldKernels.RowShifted(
                currentColumn / geo.columnsPerRow);
            ulong bits = mask[current];
            for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
            {
                int neighbourBase = currentColumn * k +
                    HeightfieldKernels.DirectionCellOffset(
                        shifted, direction, geo.columnsPerRow, k);
                for (int slot = 0; slot < k; slot++)
                {
                    if ((bits & (1UL << (
                            direction * HeightfieldKernels.SlotsPerDirection + slot))) == 0)
                        continue;
                    int next = neighbourBase + slot;
                    TryQueueBounded(
                        head, next, sourceRow, sourceQ, maxRings,
                        moveBits, moveOffset, geo);
                }

                // 跨格落与普通边是两个独立候选来源；普通边存在但落点不可移动时，
                // 不能因此跳过同方向可能合法的下落落点。
                if (!runtime.Definition.useFallHops) continue;
                int landing = FlowFieldKernels.FallHopLanding(
                    payload, mask, moveBits, geo, moveOffset, current, direction,
                    maxFallSteps, runtime.Definition.fallHopNeedsDrop,
                    FallHopMinDropFixed(runtime.Definition),
                    runtime.Definition.transitionRule ==
                    FlowTransitionRule.BothEndsMoveable);
                TryQueueBounded(
                    head, landing, sourceRow, sourceQ, maxRings,
                    moveBits, moveOffset, geo);
            }
            head++;
        }

        if (reachedIndex < 0 || routeScratch.Overflowed) return false;
        edgeCell = routeScratch.CellAt(reachedIndex);
        routeScratch.CopyPath(reachedIndex, path);
        return true;
    }

    /// <summary>
    /// 源格只影响自身及外一圈。命中该窗口时使用不向下游扩散的局部更新，
    /// 普通外层地形变化仍走完整依赖森林增量。
    /// </summary>
    private bool BuildSourceWindow(EdgeBandRuntime runtime)
    {
        sourceWindowCells.Clear();
        sourceWindowCellSet.Clear();
        if (affectedCells.Count == 0 || runtime?.SourceData == null ||
            runtime.SourceData.Seeds.Count == 0)
            return false;

        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        for (int affectedIndex = 0; affectedIndex < affectedCells.Count; affectedIndex++)
        {
            int affected = affectedCells[affectedIndex];
            if (affected < 0 || affected >= heightfield.CellCount) continue;
            int affectedColumn = HeightfieldKernels.ColOf(affected, k);
            int affectedRow = HeightfieldKernels.PlayableRowOf(
                affectedColumn, geo.columnsPerRow);
            int affectedQ = HeightfieldKernels.AxialQ(
                affectedRow,
                HeightfieldKernels.PlayableColOf(affectedColumn, geo.columnsPerRow));

            for (int seedIndex = 0; seedIndex < runtime.SourceData.Seeds.Count; seedIndex++)
            {
                int source = runtime.SourceData.Seeds[seedIndex].SourceCell;
                int sourceColumn = HeightfieldKernels.ColOf(source, k);
                int sourceRow = HeightfieldKernels.PlayableRowOf(
                    sourceColumn, geo.columnsPerRow);
                int sourceQ = HeightfieldKernels.AxialQ(
                    sourceRow,
                    HeightfieldKernels.PlayableColOf(sourceColumn, geo.columnsPerRow));
                if (HeightfieldKernels.HexDistance(
                        new int2(affectedQ - sourceQ, affectedRow - sourceRow)) <= 1)
                {
                    if (sourceWindowCellSet.Add(affected))
                        sourceWindowCells.Add(affected);
                    break;
                }
            }
        }
        return sourceWindowCells.Count > 0;
    }

    private bool SourcePolicyMayChange(EdgeBandRuntime runtime)
    {
        if (affectedCells.Count == 0 || runtime?.SourceData == null ||
            runtime.SourceData.Seeds.Count == 0)
            return false;

        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        int maxRings = Mathf.Max(
            1, runtime.Definition.connectedSearchRings);
        for (int affectedIndex = 0; affectedIndex < affectedCells.Count; affectedIndex++)
        {
            int affected = affectedCells[affectedIndex];
            if (affected < 0 || affected >= heightfield.CellCount) continue;
            if (runtime.SourceData.RimCellSet.Contains(affected) ||
                runtime.SourceData.ConnectionTargetSet.Contains(affected))
                return true;
            int affectedColumn = HeightfieldKernels.ColOf(affected, k);
            int affectedRow = HeightfieldKernels.PlayableRowOf(
                affectedColumn, geo.columnsPerRow);
            int affectedQ = HeightfieldKernels.AxialQ(
                affectedRow,
                HeightfieldKernels.PlayableColOf(affectedColumn, geo.columnsPerRow));

            for (int seedIndex = 0; seedIndex < runtime.SourceData.Seeds.Count; seedIndex++)
            {
                int source = runtime.SourceData.Seeds[seedIndex].SourceCell;
                int sourceColumn = HeightfieldKernels.ColOf(source, k);
                int sourceRow = HeightfieldKernels.PlayableRowOf(
                    sourceColumn, geo.columnsPerRow);
                int sourceQ = HeightfieldKernels.AxialQ(
                    sourceRow,
                    HeightfieldKernels.PlayableColOf(sourceColumn, geo.columnsPerRow));
                if (HeightfieldKernels.HexDistance(
                        new int2(affectedQ - sourceQ, affectedRow - sourceRow)) <= maxRings)
                    return true;
            }
        }
        return false;
    }

    private static bool HasSourceEdgeRoute(bool[] exitsToEdge)
    {
        if (exitsToEdge == null) return false;
        for (int i = 0; i < exitsToEdge.Length; i++)
        {
            if (exitsToEdge[i]) return true;
        }
        return false;
    }

    private static void EnsureSourcePolicyStorage(
        EdgeBandRuntime runtime,
        int count)
    {
        EnsureSourcePolicyStorage(
            ref runtime.SourceConnectsToEdge,
            ref runtime.SourcePolicyExitsToEdge,
            ref runtime.SourceExitCells,
            ref runtime.SourceHandoffTargets,
            ref runtime.SourceHandoffPaths,
            count);
        EnsureSourcePolicyStorage(
            ref runtime.SourceCandidateConnectsToEdge,
            ref runtime.SourceCandidatePolicyExitsToEdge,
            ref runtime.SourceCandidateExitCells,
            ref runtime.SourceCandidateHandoffTargets,
            ref runtime.SourceCandidateHandoffPaths,
            count);
    }

    private static void EnsureSourcePolicyStorage(
        ref bool[] connectsToEdge,
        ref bool[] exitsToEdge,
        ref int[] exitCells,
        ref int[] handoffTargets,
        ref List<int>[] handoffPaths,
        int count)
    {
        if (connectsToEdge == null || connectsToEdge.Length != count)
        {
            connectsToEdge = new bool[count];
            exitsToEdge = new bool[count];
            exitCells = new int[count];
            handoffTargets = new int[count];
        }
        if (handoffPaths == null || handoffPaths.Length != count)
        {
            // Source membership is fixed after initialization; this is limited to source-config
            // changes that alter the registered seed count.
            handoffPaths = new List<int>[count];
            for (int i = 0; i < count; i++)
                handoffPaths[i] = new List<int>(64);
        }
    }

    /// <summary>
    /// 生成候选源格策略。候选在 Source 主场发布新版本时再整体切换，
    /// 避免消费者读到“新策略 + 旧最近源格场”的混合版本。
    /// </summary>
    private void PrepareSourcePolicyCandidate(EdgeBandRuntime runtime)
    {
        int graphVersion = runtime.Source.GraphVersion;
        if (logHeightUpdates)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Source.Policy", string.Format(
                "H={0} key={1} graphV={2} priorityRev={3}",
                heightfield.HeightRevision,
                runtime.Key,
                graphVersion,
                runtime.SourcePriorityRevision), this);
        }

        List<FlowFieldSourceSeed> seeds = runtime.SourceData.Seeds;
        int count = seeds.Count;
        EnsureSourcePolicyStorage(runtime, count);

        for (int i = 0; i < count; i++)
        {
            int sourceCell = seeds[i].SourceCell;
            bool connects = TryBuildSourceToEdgePath(
                runtime.EdgeBandId, runtime.BodyType,
                sourceCell, sourceEdgeProbePath, out _);
            runtime.SourceCandidateConnectsToEdge[i] = connects;
            runtime.SourceCandidateExitCells[i] = -1;
            runtime.SourceCandidatePolicyExitsToEdge[i] = false;
            runtime.SourceCandidateHandoffTargets[i] = -1;
            runtime.SourceCandidateHandoffPaths[i].Clear();
        }

        for (int sourceIndex = 0; sourceIndex < count; sourceIndex++)
        {
            int sourceCell = seeds[sourceIndex].SourceCell;
            if (runtime.SourceCandidateConnectsToEdge[sourceIndex])
            {
                runtime.SourceCandidateExitCells[sourceIndex] = sourceCell;
                runtime.SourceCandidatePolicyExitsToEdge[sourceIndex] = true;
                runtime.SourceCandidateHandoffTargets[sourceIndex] = sourceCell;
                continue;
            }

            if (!TryFindBestHigherPrioritySource(
                    runtime, sourceIndex,
                    out int targetSourceCell, sourceHandoffProbePath))
            {
                runtime.SourceCandidateExitCells[sourceIndex] = sourceCell;
                runtime.SourceCandidateHandoffTargets[sourceIndex] = sourceCell;
                continue;
            }

            int targetIndex = FindSourceIndex(runtime.SourceData, targetSourceCell);
            if (targetIndex < 0)
            {
                runtime.SourceCandidateExitCells[sourceIndex] = sourceCell;
                runtime.SourceCandidateHandoffTargets[sourceIndex] = sourceCell;
                continue;
            }
            runtime.SourceCandidateHandoffTargets[sourceIndex] = targetSourceCell;
            List<int> handoff = runtime.SourceCandidateHandoffPaths[sourceIndex];
            handoff.AddRange(sourceHandoffProbePath);
            if (sourceHandoffProbePath.Count == 2 &&
                sourceHandoffProbePath[1] == targetSourceCell)
            {
                List<int> targetPath =
                    runtime.SourceCandidateHandoffPaths[targetIndex];
                for (int pathIndex = 1; pathIndex < targetPath.Count; pathIndex++)
                    handoff.Add(targetPath[pathIndex]);
            }
            runtime.SourceCandidateExitCells[sourceIndex] =
                runtime.SourceCandidateExitCells[targetIndex];
            runtime.SourceCandidatePolicyExitsToEdge[sourceIndex] =
                runtime.SourceCandidatePolicyExitsToEdge[targetIndex];
        }

        RebuildSourceRouteOverlay(runtime, true);
        runtime.SourcePolicyCandidateReady = true;
        LogSourceNavigation(runtime);
    }

    private void PublishSourcePolicyCandidate(EdgeBandRuntime runtime)
    {
        if (!runtime.SourcePolicyCandidateReady) return;

        Swap(ref runtime.SourceConnectsToEdge,
             ref runtime.SourceCandidateConnectsToEdge);
        Swap(ref runtime.SourcePolicyExitsToEdge,
             ref runtime.SourceCandidatePolicyExitsToEdge);
        Swap(ref runtime.SourceExitCells,
             ref runtime.SourceCandidateExitCells);
        Swap(ref runtime.SourceHandoffTargets,
             ref runtime.SourceCandidateHandoffTargets);
        Swap(ref runtime.SourceHandoffPaths,
             ref runtime.SourceCandidateHandoffPaths);

        runtime.SourceRouteNext.Clear();
        foreach (KeyValuePair<int, int> pair in runtime.SourceCandidateRouteNext)
            runtime.SourceRouteNext[pair.Key] = pair.Value;
        runtime.SourceCandidateRouteNext.Clear();

        runtime.SourcePolicyCandidateReady = false;
        runtime.SourcePolicyDirty = false;
        runtime.SourcePublishedHasEdgeRoute =
            HasSourceEdgeRoute(runtime.SourcePolicyExitsToEdge);
        runtime.SourceToEdgeCosts.Clear();
    }

    private static void Swap<T>(ref T left, ref T right)
    {
        T temporary = left;
        left = right;
        right = temporary;
    }

    private void LogSourceNavigation(EdgeBandRuntime runtime)
    {
        if (!logHeightUpdates || runtime?.SourceData == null)
            return;

        int moveOffset = heightfield.MoveBitsByteOffset(runtime.BodyType);
        for (int i = 0; i < runtime.SourceData.Seeds.Count; i++)
        {
            FlowFieldSourceSeed seed = runtime.SourceData.Seeds[i];
            int sourceCell = seed.SourceCell;
            runtime.Source.TryGetNext(sourceCell, out int mainNext);
            bool selected =
                runtime.SourceCandidateRouteNext.TryGetValue(
                    sourceCell, out int routeNext);
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Source.Nav", string.Format(
                "H={0} key={1} source={2} rank={3} move={4} rim={5} " +
                "connection={6} connects={7} target={8} exit={9} " +
                "exitEdge={10} handoff={11} mainNext={12} selected={13}",
                heightfield.HeightRevision,
                runtime.Key,
                sourceCell,
                seed.PriorityRank,
                HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits, moveOffset, sourceCell),
                runtime.SourceData.RimCellSet.Contains(sourceCell),
                runtime.SourceData.ConnectionTargetSet.Contains(sourceCell),
                runtime.SourceCandidateConnectsToEdge[i],
                runtime.SourceCandidateHandoffTargets[i],
                runtime.SourceCandidateExitCells[i],
                runtime.SourceCandidatePolicyExitsToEdge[i],
                runtime.SourceCandidateHandoffPaths[i].Count,
                mainNext,
                selected ? routeNext : -1), this);

            for (int candidateIndex = 0;
                 candidateIndex < runtime.SourceData.Seeds.Count;
                 candidateIndex++)
            {
                if (candidateIndex == i) continue;
                FlowFieldSourceSeed candidate =
                    runtime.SourceData.Seeds[candidateIndex];
                bool reachable = TryFindDirectOutgoingTowards(
                    runtime, i, candidateIndex,
                    out int outgoingCell, out int direction);
                if (direction < 0) continue;
                if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Source.Edge", string.Format(
                    "H={0} key={1} from={2} fromRank={3} to={4} " +
                    "toRank={5} direction={6} reachable={7} outgoing={8} " +
                    "toMove={9} selected={10}",
                    heightfield.HeightRevision,
                    runtime.Key,
                    sourceCell,
                    seed.PriorityRank,
                    candidate.SourceCell,
                    candidate.PriorityRank,
                    direction,
                    reachable,
                    outgoingCell,
                    HeightfieldKernels.MoveableBit(
                        heightfield.MoveBits, moveOffset,
                        candidate.SourceCell),
                    runtime.SourceCandidateHandoffTargets[i] ==
                    candidate.SourceCell), this);
            }
        }
    }

    private void RebuildSourceRouteOverlay(
        EdgeBandRuntime runtime,
        bool useCandidate)
    {
        List<int>[] handoffPaths = useCandidate
            ? runtime.SourceCandidateHandoffPaths
            : runtime.SourceHandoffPaths;
        bool[] exitsToEdge = useCandidate
            ? runtime.SourceCandidatePolicyExitsToEdge
            : runtime.SourcePolicyExitsToEdge;
        int[] exitCells = useCandidate
            ? runtime.SourceCandidateExitCells
            : runtime.SourceExitCells;
        Dictionary<int, int> routeNext = useCandidate
            ? runtime.SourceCandidateRouteNext
            : runtime.SourceRouteNext;

        routeNext.Clear();
        sourceOverlayExitSet.Clear();
        for (int sourceIndex = 0;
             sourceIndex < handoffPaths.Length;
             sourceIndex++)
        {
            AssignSourceRoutePath(
                routeNext,
                handoffPaths[sourceIndex]);
            if (!exitsToEdge[sourceIndex])
                continue;

            int exitSourceCell = exitCells[sourceIndex];
            if (exitSourceCell < 0 ||
                !sourceOverlayExitSet.Add(exitSourceCell))
                continue;
            if (!TryBuildSourceToEdgePath(
                    runtime.EdgeBandId, runtime.BodyType,
                    exitSourceCell, sourceOverlayPath, out _))
                continue;
            AssignSourceRoutePath(routeNext, sourceOverlayPath);
        }
    }

    private static void AssignSourceRoutePath(
        Dictionary<int, int> destination,
        List<int> path)
    {
        for (int i = 0; i + 1 < path.Count; i++)
        {
            if (!destination.ContainsKey(path[i]))
                destination.Add(path[i], path[i + 1]);
        }
    }

    private bool TryFindBestHigherPrioritySource(
        EdgeBandRuntime runtime,
        int sourceIndex,
        out int targetSourceCell,
        List<int> path)
    {
        targetSourceCell = -1;
        path.Clear();
        if (runtime?.SourceData == null || runtime.SourceData.Seeds.Count == 0)
            return false;

        FlowFieldSourceSeed sourceSeed = runtime.SourceData.Seeds[sourceIndex];
        int sourceCell = sourceSeed.SourceCell;

        // Seeds 已按更高优先级在前排列。先筛周边源格，再按该顺序检查直接出边。
        for (int candidateIndex = 0;
             candidateIndex < runtime.SourceData.Seeds.Count;
             candidateIndex++)
        {
            if (candidateIndex == sourceIndex) continue;
            FlowFieldSourceSeed candidate =
                runtime.SourceData.Seeds[candidateIndex];
            if (candidate.PriorityRank >= sourceSeed.PriorityRank)
                continue;

            if (!TryFindDirectOutgoingTowards(
                    runtime, sourceIndex, candidateIndex,
                    out int selectedOutgoingCell, out _))
                continue;
            targetSourceCell = candidate.SourceCell;
            path.Add(sourceCell);
            path.Add(selectedOutgoingCell);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 在源格六方向中寻找通向候选源格所在列的合法直接落点。
    /// The caller has already selected and priority-filtered the higher-priority source target.
    /// This helper only returns the first directly reachable navigation cell toward that target;
    /// the returned cell need not be the target SourceCell itself.
    /// </summary>
    private bool TryFindDirectOutgoingTowards(
        EdgeBandRuntime runtime,
        int sourceIndex,
        int candidateIndex,
        out int outgoingCell,
        out int direction)
    {
        outgoingCell = -1;
        direction = -1;
        if (runtime?.SourceData == null ||
            sourceIndex < 0 ||
            sourceIndex >= runtime.SourceData.Seeds.Count ||
            candidateIndex < 0 ||
            candidateIndex >= runtime.SourceData.Seeds.Count)
            return false;

        int sourceCell = runtime.SourceData.Seeds[sourceIndex].SourceCell;
        int candidateCell =
            runtime.SourceData.Seeds[candidateIndex].SourceCell;
        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        int sourceColumn = HeightfieldKernels.ColOf(sourceCell, k);
        int candidateColumn = HeightfieldKernels.ColOf(candidateCell, k);
        bool shifted = HeightfieldKernels.RowShifted(
            sourceColumn / geo.columnsPerRow);
        for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
        {
            if (sourceColumn + HeightfieldKernels.DirectionColumnOffset(
                    shifted, d, geo.columnsPerRow) != candidateColumn)
                continue;
            direction = d;
            break;
        }
        if (direction < 0) return false;

        int moveOffset =
            heightfield.MoveBitsByteOffset(runtime.BodyType);
        bool requireFromMoveable =
            runtime.Definition.transitionRule ==
            FlowTransitionRule.BothEndsMoveable;
        for (int slot = 0; slot < k; slot++)
        {
            int candidate = FlowFieldKernels.LogicalOutgoingCandidate(
                heightfield.Payload,
                heightfield.AdjacencyMask,
                heightfield.MoveBits,
                geo,
                moveOffset,
                sourceCell,
                direction,
                slot,
                false,
                1,
                false,
                0,
                requireFromMoveable);
            if (candidate < 0) continue;
            if (candidate == candidateCell)
            {
                outgoingCell = candidate;
                return true;
            }
            if (outgoingCell < 0)
                outgoingCell = candidate;
        }
        return outgoingCell >= 0;
    }

    private void TryQueueBounded(
        int fromIndex,
        int cell,
        int sourceRow,
        int sourceQ,
        int maxRings,
        NativeArray<byte> moveBits,
        int moveOffset,
        HeightfieldGeometry geo)
    {
        if (cell < 0 || cell >= heightfield.CellCount ||
            !HeightfieldKernels.MoveableBit(moveBits, moveOffset, cell))
            return;
        int column = HeightfieldKernels.ColOf(cell, geo.slotCapacity);
        int row = HeightfieldKernels.PlayableRowOf(column, geo.columnsPerRow);
        int q = HeightfieldKernels.AxialQ(
            row, HeightfieldKernels.PlayableColOf(column, geo.columnsPerRow));
        if (HeightfieldKernels.HexDistance(
                new int2(q - sourceQ, row - sourceRow)) > maxRings)
            return;
        routeScratch.TryAdd(
            fromIndex, cell, routeScratch.DistanceAt(fromIndex) + 1);
    }

    private void PrepareRouteScratch(int maxRings, int slotCapacity)
    {
        // Arrays are retained between calls; a larger ring/slot configuration can allocate once.
        long columnCapacity = 3L * maxRings * (maxRings + 1L) + 1L;
        long nodeCapacity = columnCapacity * Math.Max(1, slotCapacity);
        routeScratch.Prepare((int)Math.Min(int.MaxValue / 4L, nodeCapacity));
    }

    private static int FindSourceIndex(
        FlowFieldSourceBuilder.Result sourceData,
        int sourceCell)
    {
        if (sourceData == null) return -1;
        for (int i = 0; i < sourceData.Seeds.Count; i++)
        {
            if (sourceData.Seeds[i].SourceCell == sourceCell)
                return i;
        }
        return -1;
    }

    public bool IsWaypointConnected(
        string targetId,
        int bodyType,
        int sourceCell,
        List<int> reusablePath)
    {
        return TryBuildSourceToEdgePath(
            targetId, bodyType, sourceCell, reusablePath, out _);
    }

    /// <summary>
    /// 源格交接层：输入 Source 主场走到的最近源格，输出优先级交接路径、终止源格，
    /// 以及终止源格当前是否连通本边缘带。该路径不写入 Source 主场。
    /// </summary>
    public bool TryBuildSourceRoutingPath(
        string edgeBandId,
        int bodyType,
        int sourceCell,
        List<int> handoffPath,
        out int exitSourceCell,
        out bool connectsToEdge)
    {
        handoffPath.Clear();
        exitSourceCell = -1;
        connectsToEdge = false;

        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null) return false;

        int sourceIndex = FindSourceIndex(runtime.SourceData, sourceCell);
        if (sourceIndex < 0 ||
            runtime.SourceExitCells == null ||
            sourceIndex >= runtime.SourceExitCells.Length ||
            runtime.SourceHandoffPaths == null ||
            sourceIndex >= runtime.SourceHandoffPaths.Length)
            return false;

        exitSourceCell = runtime.SourceExitCells[sourceIndex];
        connectsToEdge = runtime.SourcePolicyExitsToEdge[sourceIndex];
        if (exitSourceCell < 0) return false;
        handoffPath.AddRange(runtime.SourceHandoffPaths[sourceIndex]);
        return true;
    }

    /// <summary>
    /// 调试用完整分段：最近源格 → 优先级交接 → 边缘入口 → Direct 目标。
    /// </summary>
    public bool TryBuildSegmentedPath(
        string targetId,
        string edgeBandId,
        int bodyType,
        int startCell,
        List<int> sourceLeg,
        List<int> handoffLeg,
        List<int> edgeLeg,
        List<int> targetLeg,
        out int nearestSourceCell,
        out int exitSourceCell,
        out int edgeCell,
        out int targetCell)
    {
        sourceLeg.Clear();
        handoffLeg.Clear();
        edgeLeg.Clear();
        targetLeg.Clear();
        nearestSourceCell = -1;
        exitSourceCell = -1;
        edgeCell = -1;
        targetCell = -1;

        bool sourceBuilt;
        using (SegmentedSourcePathMarker.Auto())
        {
            sourceBuilt = TryBuildFieldPath(
                edgeBandId, bodyType, FlowFieldKind.Source,
                startCell, sourceLeg);
        }
        if (!sourceBuilt || sourceLeg.Count == 0)
            return false;
        nearestSourceCell = sourceLeg[sourceLeg.Count - 1];

        bool handoffBuilt;
        bool connectsToEdge;
        using (SegmentedHandoffMarker.Auto())
        {
            handoffBuilt = TryBuildSourceRoutingPath(
                edgeBandId, bodyType, nearestSourceCell,
                handoffLeg, out exitSourceCell, out connectsToEdge);
        }
        if (!handoffBuilt || !connectsToEdge)
            return false;

        bool edgeBuilt;
        using (SegmentedSourceToEdgeMarker.Auto())
        {
            edgeBuilt = TryBuildSourceToEdgePath(
                edgeBandId, bodyType, exitSourceCell,
                edgeLeg, out edgeCell);
        }
        if (!edgeBuilt || edgeLeg.Count == 0)
            return false;

        bool targetBuilt;
        using (SegmentedTargetPathMarker.Auto())
        {
            targetBuilt = TryBuildFieldPath(
                targetId, bodyType, FlowFieldKind.Direct,
                edgeCell, targetLeg);
        }
        if (!targetBuilt || targetLeg.Count == 0)
            return false;
        targetCell = targetLeg[targetLeg.Count - 1];
        return true;
    }

    /// <summary>
    /// 读取四段 Edge 路线的成本与端点，不生成 Source / Direct 完整路径。
    /// Source→Edge 的 BFS 结果按源格出口缓存；首次查询后同出口复用。
    /// </summary>
    public bool TryGetEdgeTargetRouteCostInfo(
        string targetId,
        string edgeBandId,
        int bodyType,
        int startCell,
        out int nearestSourceCell,
        out int exitSourceCell,
        out int edgeCell,
        out int targetCell,
        out long pathCost)
    {
        using var markerScope = EdgeTargetCostOnlyMarker.Auto();
        nearestSourceCell = -1;
        exitSourceCell = -1;
        edgeCell = -1;
        targetCell = -1;
        pathCost = FlowFieldKernels.InfiniteCost;

        EdgeBandRuntime runtime = FindEdgeRuntime(edgeBandId, bodyType);
        if (runtime?.SourceData == null || runtime.Definition == null)
            return false;

        if (!TryGetRouteInfo(
                edgeBandId, bodyType, FlowFieldKind.Source, startCell,
                out long sourceCost, out nearestSourceCell))
            return false;

        if (!runtime.SourceIndexByCell.TryGetValue(
                nearestSourceCell, out int sourceIndex) ||
            runtime.SourceExitCells == null ||
            runtime.SourcePolicyExitsToEdge == null ||
            runtime.SourceHandoffPaths == null ||
            sourceIndex < 0 ||
            sourceIndex >= runtime.SourceExitCells.Length ||
            sourceIndex >= runtime.SourcePolicyExitsToEdge.Length ||
            sourceIndex >= runtime.SourceHandoffPaths.Length)
            return false;

        exitSourceCell = runtime.SourceExitCells[sourceIndex];
        if (!runtime.SourcePolicyExitsToEdge[sourceIndex] ||
            exitSourceCell < 0)
            return false;

        if (!runtime.SourceToEdgeCosts.TryGetValue(
                exitSourceCell, out SourceToEdgeCostEntry edgeCost))
        {
            bool reachable;
            int resolvedEdgeCell;
            using (SegmentedSourceToEdgeMarker.Auto())
            {
                reachable = TryBuildSourceToEdgePath(
                    edgeBandId, bodyType, exitSourceCell,
                    sourceEdgeCostProbePath, out resolvedEdgeCell);
            }
            long edges = reachable && sourceEdgeCostProbePath.Count > 1
                ? sourceEdgeCostProbePath.Count - 1L
                : 0L;
            edgeCost = new SourceToEdgeCostEntry(
                reachable,
                reachable ? resolvedEdgeCell : -1,
                edges);
            runtime.SourceToEdgeCosts[exitSourceCell] = edgeCost;
        }
        if (!edgeCost.Reachable)
            return false;

        edgeCell = edgeCost.EdgeCell;
        if (!TryGetRouteInfo(
                targetId, bodyType, FlowFieldKind.Direct, edgeCell,
                out long targetCost, out _))
            return false;

        TryGetTargetCell(targetId, bodyType, out targetCell);
        List<int> handoffPath = runtime.SourceHandoffPaths[sourceIndex];
        long handoffCost =
            handoffPath != null && handoffPath.Count > 1
                ? handoffPath.Count - 1L
                : 0L;
        pathCost = sourceCost + handoffCost + edgeCost.Cost + targetCost;
        return true;
    }

    /// <summary>
    /// 旧的简化调试接口：查询格→最近源格→交接源格→边缘入口→目标。
    /// 正式消费必须逐格调用 TryGetNext，不应依赖本方法返回的路径。
    /// </summary>
    public bool TryBuildSegmentedPath(
        string targetId,
        string edgeBandId,
        int bodyType,
        int startCell,
        List<int> sourceLeg,
        List<int> targetLeg,
        out int sourceTargetCell,
        out int targetCell)
    {
        sourceLeg.Clear();
        targetLeg.Clear();
        sourceTargetCell = targetCell = -1;

        if (!TryBuildFieldPath(
                edgeBandId, bodyType, FlowFieldKind.Source, startCell, sourceLeg) ||
            sourceLeg.Count == 0)
            return false;
        sourceTargetCell = sourceLeg[sourceLeg.Count - 1];
        if (!TryBuildSourceRoutingPath(
                edgeBandId, bodyType, sourceTargetCell,
                sourceHandoffProbePath, out int exitSourceCell,
                out bool connectsToEdge) ||
            !connectsToEdge ||
            !TryBuildSourceToEdgePath(
                edgeBandId, bodyType, exitSourceCell,
                sourceEdgeProbePath, out int edgeCell))
            return false;

        if (!TryBuildFieldPath(
                targetId, bodyType, FlowFieldKind.Direct,
                edgeCell, targetLeg) ||
            targetLeg.Count == 0)
            return false;
        targetCell = targetLeg[targetLeg.Count - 1];
        return true;
    }

    public bool HasPublishedField(
        string fieldId, int bodyType, FlowFieldKind kind)
    {
        FlowField field = ResolveField(fieldId, bodyType, kind);
        return field != null && field.HasPublished;
    }

    public bool TryGetFieldVersions(
        string fieldId,
        int bodyType,
        FlowFieldKind kind,
        out int publishedVersion,
        out int buildingVersion)
    {
        FlowField field = ResolveField(fieldId, bodyType, kind);
        if (field == null)
        {
            publishedVersion = -1;
            buildingVersion = -1;
            return false;
        }
        publishedVersion = field.PublishedVersion;
        buildingVersion = field.BuildingVersion;
        return true;
    }

    private TargetRuntime FindRuntime(string targetId, int bodyType)
    {
        if (string.IsNullOrEmpty(targetId)) return null;
        runtimeByKey.TryGetValue(new TargetKey(targetId, bodyType), out TargetRuntime runtime);
        return runtime;
    }

    private EdgeBandRuntime FindEdgeRuntime(string edgeBandId, int bodyType)
    {
        if (string.IsNullOrEmpty(edgeBandId)) return null;
        edgeRuntimeByKey.TryGetValue(
            new EdgeKey(edgeBandId, bodyType), out EdgeBandRuntime runtime);
        return runtime;
    }

    private FlowField ResolveField(
        string fieldId, int bodyType, FlowFieldKind kind)
    {
        if (kind == FlowFieldKind.Direct)
        {
            TargetRuntime runtime = FindRuntime(fieldId, bodyType);
            return runtime != null ? runtime.Direct : null;
        }
        EdgeBandRuntime edge = FindEdgeRuntime(fieldId, bodyType);
        return edge != null ? edge.Source : null;
    }

    private TargetRuntime FindRuntime(int targetIndex, int bodyType)
    {
        if (targetIndex < 0) return null;
        for (int i = 0; i < runtimes.Count; i++)
        {
            TargetRuntime runtime = runtimes[i];
            if (runtime.TargetIndex == targetIndex &&
                runtime.BodyType == bodyType)
                return runtime;
        }
        return null;
    }

    #endregion
}
