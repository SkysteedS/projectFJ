/// <summary>
/// 档 A 实体化槽位池：`PoolBase&lt;EnemyBody&gt;` 的具体池，绑定池元素为 [EnemyBody] 组件引用。
/// - 当前内容：仅类型绑定，通用逻辑（取用 / 归还 / 预热 / 清空 / 容器归属 / EDF 预算）全部继承自基类
/// - **不复位元素**：复位与交接（写位姿、摆动画相位、布娃娃复位）属于业务，由 [EnemyManager] 在借出 / 归还时
///   自己调用；池只负责借出与归还（[PoolDesign.md](../../Pool/PoolDesign.md) §4.4 / §4.5）
/// - 数量含义：这个池管的是"近处实体化槽位"（数量由两条距离阈值卡住），**不是怪物本体** ——
///   怪物本体的数量变化永远不触发 Instantiate / Destroy（见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §6）；
///   池的保有量由水位线按需增长，管理器不设数量上限
/// 设计见 [PoolDesign.md](../../Pool/PoolDesign.md) §4。
/// </summary>
public class EnemyPool : PoolBase<EnemyBody>
{
}
