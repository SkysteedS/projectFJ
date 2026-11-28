using Unity.Mathematics;

/// <summary>
/// 空间哈希消费的一帧单位快照。
/// <para>由 <c>SpatialHashManager</c> 从活体代理刷新；空间哈希不读取 BodyType / 体型表。</para>
/// <para>数组按容量预分配并复用，每帧只覆盖前 N 条。</para>
/// </summary>
public struct UnitSpatialSnapshot
{
    /// <summary>怪物层稳定标识（slotIndex 会变，不能当身份）。</summary>
    public int UnitId;

    /// <summary>
    /// 本帧代理在 EnemyManager.ActiveAgents 中的槽位。只在当前帧有效；
    /// 查询后可用 UnitId + SlotIndex 做数组反查（槽位复用后必须校验 UnitId）。
    /// </summary>
    public int ProxySlotIndex;

    /// <summary>世界锚点；XZ 参与二维网格，Y 留给后续垂直过滤。</summary>
    public float3 Position;

    /// <summary>当前速度（米 / 秒）；避障后续使用，不参与网格插入。</summary>
    public float3 Velocity;

    /// <summary>代理生成时快照的身高（米）。</summary>
    public float Height;

    /// <summary>代理生成时快照的体型半径（米）；空间哈希按覆盖比例换算覆盖半径。</summary>
    public float Radius;
}
