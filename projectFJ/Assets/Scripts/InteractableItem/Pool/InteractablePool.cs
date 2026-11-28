/// <summary>
/// 交互物对象池：PoolBase&lt;InteractableWork&gt; 的具体池，绑定池元素为 InteractableWork 组件引用。
/// - 当前内容：仅类型绑定，通用逻辑（取用 / 归还 / 预热 / 清空 / 容器归属）全部继承自基类
/// - **不复位元素**：复位（运动链 + 交互链 + 物理状态）属于业务，由 `InteractableManager` 在归还前
///   调用 `InteractableWork.ResetForPool`；池只负责借出与归还（[PoolDesign.md](../../Pool/PoolDesign.md) §4.4 / §4.5）
/// - 一个池一个预制体 = 一种交互物；多种交互物 = 多个池，但 Waiting List 必须只有一个写者，
///   所以它们共用一个 `InteractableManager`（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §3 / §13）
/// 设计见 [InteractableDesign.md](../Docs/InteractableDesign.md) §13。
/// </summary>
public class InteractablePool : PoolBase<InteractableWork>
{
}
