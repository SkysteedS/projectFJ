using UnityEngine;

/// <summary>
/// 交互物读取面契约：Waiting List 的元素类型（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §8）。
/// 读方（角色状态机 / UI / 高亮）只依赖本接口，不依赖具体元素类与叶类，因此新增交互物种类不必改读方
/// —— 与 `IBulletLauncher` 的窄接口用法同源。
///
/// 只读：本接口没有任何写入入口。交互物的状态只由元素自己经 `Mark*` 迁移；"谁能被交互"的裁决与
/// Waiting List 的写入都是管理器的事（§6.1 第 3 步 / §8）。
/// </summary>
public interface IInteractable
{
    #region 读方需要的全部信息

    /// <summary>
    /// 自缓存的宿主 Transform（与 <see cref="IPooledElement"/> 是同一份引用）：
    /// 读方用它取位置做高亮、UI 定位与调试绘制。
    /// </summary>
    Transform CachedTransform { get; }

    /// <summary>
    /// 本帧是否仍在等待玩家按键。读方从 Waiting List 取到目标之后、真正使用之前再查一次：
    /// 目标可能在同一帧内已被结算或已归还池（§8 的"同一帧重复结算守卫"）。
    /// 只查询，不改变任何状态。
    /// </summary>
    bool IsAwaitingInput { get; }

    #endregion
}

/// <summary>
/// 交互发起方契约：交互物只通过这一面认识"谁在交互"（见 §10）。
/// 存在的理由与 `ICameraRecoil` 同源——**交互物模块不得引用 PlayerContext / 角色控制器**，
/// 否则"角色 → 交互物"的单向依赖会被打破，交互物模块将无法独立装配与单独测试。
///
/// 两个成员：检测要的距离基准点（§7.2）、结算时的补给投递（§10）。
/// 后者刻意用**编号 + 数量**而不是具体字段——交互物不知道自己补的是什么，
/// "编号 → 哪一项数据"由发起方查**交互物注册表**得到（`Interacter`）。
/// </summary>
public interface IInteractor
{
    /// <summary>
    /// 可交互检测的距离基准点（世界坐标）：取角色胶囊中段（`CharacterController.center` 的世界坐标），
    /// **不是角色根节点**——根节点通常在地面上，会让"头顶"与"身后"的物品距离差不多（§7.2）。
    /// </summary>
    Vector3 DetectionCenter { get; }

    /// <summary>
    /// 补给投递：把"某个编号的资源 + 数量"交给发起方，由它查交互物注册表落到具体数据上（§10）。
    /// 交互物只知道自己配的编号与数量，**不认识 PlayerData 的字段**；
    /// 编号查不到、或数据没挂上，都由实现方自己 Debug / 告警，调用方不依赖它的结果做状态迁移。
    /// </summary>
    /// <param name="id">资源编号 = 交互物注册表里的 id = 交互物上配的编号。</param>
    /// <param name="amount">补充数量：血量按点、弹药按发（实现方自行取整）。</param>
    void AddResource(string id, float amount);
}
