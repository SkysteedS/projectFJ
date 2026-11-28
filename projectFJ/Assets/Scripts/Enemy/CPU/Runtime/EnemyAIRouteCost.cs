/// <summary>
/// 一次路线查询的结构状态。
/// Unavailable：输入或流场定义不完整，查询没有形成有效路线语义；
/// Disconnected：输入有效，但当前没有可连通路线；
/// Connected：全部必要路段可达，成本字段有效。
/// </summary>
public enum EnemyAIRouteStatus : byte
{
    Unavailable = 0,
    Disconnected = 1,
    Connected = 2,
}

/// <summary>
/// 某个世界位置解析出的导航格身份。
/// <para>
/// Source 格表示 EdgeIngress Source 流场的终止格；边缘带格表示实际可走的边缘带格。
/// 两者是不同身份；在防御性分派中若一条格同时命中两者，调用方优先按边缘带格处理。
/// 同一格可能被多条 EdgeIngress 命中，因此这里记录命中数量和注册顺序中的第一个 id，
/// 具体取舍由 AI 决策阶段完成。
/// </para>
/// </summary>
public readonly struct EnemyAICellIdentity
{
    /// <summary>身高/体型 id，对应独立流场与可移动位图。</summary>
    public readonly int BodyType;

    /// <summary>heightfield 的线性格下标。</summary>
    public readonly int CellId;

    /// <summary>该体型在当前格是否有可移动位。</summary>
    public readonly bool Moveable;

    /// <summary>是否为至少一条 EdgeIngress 的 Source 流场源格。</summary>
    public readonly bool IsSourceCell;

    /// <summary>是否为至少一条 EdgeIngress 的边缘带格。</summary>
    public readonly bool IsEdgeBandCell;

    /// <summary>第一条命中 Source 关系的 EdgeBandId；仅作无偏好时的确定性命中。</summary>
    public readonly string SourceEdgeBandId;

    /// <summary>第一条命中的边缘带 EdgeBandId；仅作无偏好时的确定性命中。</summary>
    public readonly string EdgeBandId;

    /// <summary>当前格同时命中的不同 Source EdgeIngress 数量。</summary>
    public readonly int SourceEdgeBandCount;

    /// <summary>当前格同时命中的不同边缘带数量。</summary>
    public readonly int EdgeBandCount;

    /// <summary>可移动且不属于 Source 格或边缘带格的普通格。</summary>
    public bool IsOrdinaryCell =>
        Moveable && !IsSourceCell && !IsEdgeBandCell;

    public EnemyAICellIdentity(
        int bodyType,
        int cellId,
        bool moveable,
        bool isSourceCell,
        bool isEdgeBandCell,
        string sourceEdgeBandId,
        string edgeBandId,
        int sourceEdgeBandCount,
        int edgeBandCount)
    {
        BodyType = bodyType;
        CellId = cellId;
        Moveable = moveable;
        IsSourceCell = isSourceCell;
        IsEdgeBandCell = isEdgeBandCell;
        SourceEdgeBandId = sourceEdgeBandId;
        EdgeBandId = edgeBandId;
        SourceEdgeBandCount = sourceEdgeBandCount;
        EdgeBandCount = edgeBandCount;
    }
}

/// <summary>
/// 从指定起点格沿一个 EdgeIngress Source 场走到最近源格的成本。
/// 该结果只描述 Source 主场这一段，不包含源格交接、边缘带或最后到目标的 Direct 段。
/// </summary>
public readonly struct EnemyAISourceRouteCost
{
    /// <summary>查询使用的体型 id。</summary>
    public readonly int BodyType;

    /// <summary>Source 场对应的 EdgeIngress id。</summary>
    public readonly string EdgeBandId;

    /// <summary>查询起点格。</summary>
    public readonly int StartCell;

    /// <summary>沿 Source 场到达的最近源格；不可达时调用方不应消费。</summary>
    public readonly int SourceCell;

    /// <summary>
    /// 流场广义路径成本（当前每条基础边为 1），不是欧氏距离。
    /// 不可达时为 <see cref="FlowFieldKernels.InfiniteCost"/>。
    /// </summary>
    public readonly long PathCost;

    /// <summary>
    /// 饱和归一化成本 [0,1]：cost / (cost + settings.pathCostNormalizationReference)。
    /// 0 = 很短，趋近 1 = 很贵；不可达固定为 1。
    /// </summary>
    public readonly float NormalizedCost;

    /// <summary>PathCost × CellSpacing 的近似米数；只用于展示/调试，不替代真实几何距离。</summary>
    public readonly float ApproxMeters;

    /// <summary>Source 场起点到最近源格是否连通。</summary>
    public readonly bool Reachable;

    public EnemyAISourceRouteCost(
        int bodyType,
        string edgeBandId,
        int startCell,
        int sourceCell,
        long pathCost,
        float normalizedCost,
        float approxMeters,
        bool reachable)
    {
        BodyType = bodyType;
        EdgeBandId = edgeBandId;
        StartCell = startCell;
        SourceCell = sourceCell;
        PathCost = pathCost;
        NormalizedCost = normalizedCost;
        ApproxMeters = approxMeters;
        Reachable = reachable;
    }
}

/// <summary>
/// 一条 EdgeIngress 高层路线的完整分段成本：
/// 当前格 → EdgeIngress Source 场的最近源格 → 源格出口交接 → 边缘入口格 → 目标 Direct 格。
/// <para>
/// PathCost 是四段路径边数之和。只有 Status=Connected 时所有中间格才构成一条可消费的链路；
/// Disconnected 仍保留查询上下文，便于调试不可达组合；Unavailable 表示输入本身无效。
/// </para>
/// </summary>
public readonly struct EnemyAIEdgeTargetRouteCost
{
    /// <summary>查询使用的体型 id。</summary>
    public readonly int BodyType;

    /// <summary>最终目标在流场目录中的下标。</summary>
    public readonly int TargetIndex;

    /// <summary>最终目标的稳定流场 id。</summary>
    public readonly string TargetId;

    /// <summary>本路线经过的 EdgeIngress id。</summary>
    public readonly string EdgeBandId;

    /// <summary>查询起点格。</summary>
    public readonly int StartCell;

    /// <summary>Source 场中距离起点最近的源格。</summary>
    public readonly int NearestSourceCell;

    /// <summary>用于进入边缘带的源格出口；与最近 Source 源格是链路交接关系。</summary>
    public readonly int ExitSourceCell;

    /// <summary>边缘带上的入口格。</summary>
    public readonly int EdgeCell;

    /// <summary>最终目标 Direct 场对应的目标格。</summary>
    public readonly int TargetCell;

    /// <summary>
    /// 四段路径广义成本之和。当前每段按 (格数 - 1) 计边数；不可达时为
    /// <see cref="FlowFieldKernels.InfiniteCost"/>。
    /// </summary>
    public readonly long PathCost;

    /// <summary>
    /// 完整链路的饱和归一化成本 [0,1]；0 = 很短，趋近 1 = 很贵，不可达固定为 1。
    /// </summary>
    public readonly float NormalizedCost;

    /// <summary>PathCost × CellSpacing 的近似米数；仅用于诊断，不能当作碰撞距离。</summary>
    public readonly float ApproxMeters;

    /// <summary>完整四段链路是否连通；等价于 Status == Connected。</summary>
    public readonly bool Reachable;

    /// <summary>查询结构状态；区分输入无效与路线不连通。</summary>
    public readonly EnemyAIRouteStatus Status;

    public EnemyAIEdgeTargetRouteCost(
        int bodyType,
        int targetIndex,
        string targetId,
        string edgeBandId,
        int startCell,
        int nearestSourceCell,
        int exitSourceCell,
        int edgeCell,
        int targetCell,
        long pathCost,
        float normalizedCost,
        float approxMeters,
        EnemyAIRouteStatus status)
    {
        BodyType = bodyType;
        TargetIndex = targetIndex;
        TargetId = targetId;
        EdgeBandId = edgeBandId;
        StartCell = startCell;
        NearestSourceCell = nearestSourceCell;
        ExitSourceCell = exitSourceCell;
        EdgeCell = edgeCell;
        TargetCell = targetCell;
        PathCost = pathCost;
        NormalizedCost = normalizedCost;
        ApproxMeters = approxMeters;
        Status = status;
        Reachable = status == EnemyAIRouteStatus.Connected;
    }
}

/// <summary>
/// 单个目标沿 Direct 场从起点格到目标格的原始路线成本。
/// 该结构不涉及 EdgeIngress，也不表示目标当前是否可攻击；攻击状态由独立的目标查询判断。
/// </summary>
public readonly struct EnemyAIDirectTargetRouteCost
{
    /// <summary>查询使用的体型 id。</summary>
    public readonly int BodyType;

    /// <summary>最终目标在流场目录中的下标。</summary>
    public readonly int TargetIndex;

    /// <summary>最终目标的稳定流场 id。</summary>
    public readonly string TargetId;

    /// <summary>Direct 场查询起点格。</summary>
    public readonly int StartCell;

    /// <summary>起点到目标格在当前 Direct 场中是否连通。</summary>
    public readonly bool Reachable;

    /// <summary>Direct 场广义路径成本；不可达时为 <see cref="FlowFieldKernels.InfiniteCost"/>。</summary>
    public readonly long PathCost;

    /// <summary>饱和归一化成本 [0,1]；不可达固定为 1。</summary>
    public readonly float NormalizedCost;

    /// <summary>PathCost × CellSpacing 的近似米数；用于展示/调试。</summary>
    public readonly float ApproxMeters;

    /// <summary>目标 Direct 场对应的目标格；流场尚未提供目标格时可能无效。</summary>
    public readonly int TargetCell;

    public EnemyAIDirectTargetRouteCost(
        int bodyType,
        int targetIndex,
        string targetId,
        int startCell,
        bool reachable,
        long pathCost,
        float normalizedCost,
        float approxMeters,
        int targetCell)
    {
        BodyType = bodyType;
        TargetIndex = targetIndex;
        TargetId = targetId;
        StartCell = startCell;
        Reachable = reachable;
        PathCost = pathCost;
        NormalizedCost = normalizedCost;
        ApproxMeters = approxMeters;
        TargetCell = targetCell;
    }
}
