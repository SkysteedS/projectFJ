/// <summary>
/// AI 对场景 EnemyTarget 与流场目标目录对齐后的只读快照。
/// <para>
/// targetId 是 AI 配置、场景 provider 与流场目录之间的唯一关联键；FlowTargetIndex 由 targetId
/// 反查得到。这里的 Health 与 Attackable 来自目标实现本身，NearbyEnemyCount / PriorSelectedCount
/// 来自 AI 的周期性拥挤快照，因此同一结构混合了实时状态和低频统计量。
/// </para>
/// </summary>
public readonly struct EnemyAITargetObservation
{
    /// <summary>流场目标目录中的下标；用于生成 EnemyAIPath.TargetIndex。</summary>
    public readonly int FlowTargetIndex;

    /// <summary>稳定目标 id；必须与流场注册 targetId 完全一致。</summary>
    public readonly string TargetId;

    /// <summary>目标实现提供的实时有效性与可攻击状态。</summary>
    public readonly EnemyTargetStatus Status;

    /// <summary>最近一次拥挤快照中，目标固定半径内的单位数。</summary>
    public readonly int NearbyEnemyCount;

    /// <summary>最近一次拥挤快照中，CurrentPath 指向该目标的活体单位数。</summary>
    public readonly int PriorSelectedCount;

    /// <summary>最近一次拥挤快照统计的全部活体单位数，是上述两个计数的共同分母。</summary>
    public readonly int TotalEnemyCount;

    /// <summary>已成功绑定流场下标与非空 targetId。</summary>
    public bool IsAligned =>
        FlowTargetIndex >= 0 && !string.IsNullOrEmpty(TargetId);

    /// <summary>
    /// 可作为评分候选：结构上已对齐、目标数据有效且当前可被攻击。
    /// 不可选目标应在评分前跳过，不能通过零分继续参与比较。
    /// </summary>
    public bool IsSelectable =>
        IsAligned && Status.Valid && Status.Attackable;

    /// <summary>
    /// 实时生命比例 [0,1]。MaxHealth 非正时按 0 处理；不可选目标的此值不参与评分。
    /// </summary>
    public float Health01 =>
        Status.MaxHealth > 0f
            ? System.Math.Clamp(Status.Health / Status.MaxHealth, 0f, 1f)
            : 0f;

    /// <summary>受伤进度 [0,1]；0 = 满血，1 = 空血，越高越适合优先补刀。</summary>
    public float DamageProgress01 => 1f - Health01;

    /// <summary>
    /// 目标周围“现有密度压力” [0,1]：NearbyEnemyCount / TotalEnemyCount。
    /// 0 = 目标附近没有其他活体，1 = 全部活体都挤在该半径内；评分实际使用 1 - 该值来分散。
    /// </summary>
    public float Density01 =>
        TotalEnemyCount > 0
            ? System.Math.Clamp(
                (float)NearbyEnemyCount / TotalEnemyCount, 0f, 1f)
            : 0f;

    /// <summary>
    /// 上一版拥挤快照中的“目标需求压力” [0,1]：选中该目标的活体 / 全部活体。
    /// 0 = 没有单位选择它，1 = 全部单位都选择它；它反映可能继续增加的集中度，
    /// 与 <see cref="Density01"/> 的当前空间占用相区分。
    /// </summary>
    public float PriorDemand01 =>
        TotalEnemyCount > 0
            ? System.Math.Clamp(
                (float)PriorSelectedCount / TotalEnemyCount, 0f, 1f)
            : 0f;

    public EnemyAITargetObservation(
        int flowTargetIndex,
        string targetId,
        EnemyTargetStatus status,
        int nearbyEnemyCount,
        int priorSelectedCount,
        int totalEnemyCount)
    {
        FlowTargetIndex = flowTargetIndex;
        TargetId = targetId;
        Status = status;
        NearbyEnemyCount = nearbyEnemyCount;
        PriorSelectedCount = priorSelectedCount;
        TotalEnemyCount = totalEnemyCount;
    }
}

/// <summary>
/// 上一版拥挤快照中，某条具体高层路径的需求压力。
/// 路径身份是 BodyType + TargetIndex + 可选 EdgeBandId；EdgeBandId 为 null 表示 Direct。
/// 使用 BodyType 是因为不同体型拥有独立流场，同一 Target/Edge 文本身份不能代表同一条可通行路线。
/// </summary>
public readonly struct EnemyAIPathDemandObservation
{
    /// <summary>被统计的高层路径；评分时按完整 Path 比较。</summary>
    public readonly EnemyAIPath Path;

    /// <summary>该路径所属体型下标。</summary>
    public readonly int BodyType;

    /// <summary>上一版快照中选择完全相同 Target + Edge 路径的活体数。</summary>
    public readonly int PriorSelectedCount;

    /// <summary>上一版快照中的全部活体数，作为需求比例的归一化分母。</summary>
    public readonly int TotalEnemyCount;

    /// <summary>
    /// 路径需求压力 [0,1]。0 = 无人选择，1 = 全部活体选择同一条路径；
    /// 路径评分实际使用 1 - Demand01 来鼓励分流。
    /// </summary>
    public float Demand01 =>
        TotalEnemyCount > 0
            ? System.Math.Clamp(
                (float)PriorSelectedCount / TotalEnemyCount, 0f, 1f)
            : 0f;

    public EnemyAIPathDemandObservation(
        in EnemyAIPath path,
        int bodyType,
        int priorSelectedCount,
        int totalEnemyCount)
    {
        Path = path;
        BodyType = bodyType;
        PriorSelectedCount = priorSelectedCount;
        TotalEnemyCount = totalEnemyCount;
    }
}
