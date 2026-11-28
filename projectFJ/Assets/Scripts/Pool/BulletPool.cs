/// <summary>
/// 子弹对象池：PoolBase&lt;BulletWork&gt; 的具体池，绑定池元素为 BulletWork 组件引用。
/// - 当前内容：仅类型绑定，通用逻辑（取用/归还/预热/清空/容器归属）全部继承自基类
/// - 后续在此补充子弹特有的部分：子弹专属的容量诉求（连发、波次前的主动扩容）
/// - **不复位元素**：复位与复用表现（清轨迹、清单发数据）属于业务，由 BulletManager 在借出 /
///   归还时自己调用；池只负责借出与归还（PoolDesign.md §4.4 / §4.5）
/// 设计见 [PoolDesign.md](PoolDesign.md) §4。
/// </summary>
public class BulletPool : PoolBase<BulletWork>
{
}
