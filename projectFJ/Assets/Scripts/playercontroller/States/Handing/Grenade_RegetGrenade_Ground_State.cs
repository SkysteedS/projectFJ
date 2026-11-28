using UnityEngine;

/// <summary>
/// 具体状态（Handing 层叶子）：手雷（Grenade）× 回收手雷（RegettingGrenade）× 着地（Ground）。
/// **回收段走廊**（两段走廊的第二段）：动画在投掷段结束后播 `Reget Grenade`
/// （把下一颗手雷掏出来，clip 内含 `GrabGrenade` 动画事件）。
/// - **本段由走廊自己把武器挂回手上**（`GrabWeaponToHand()` → WeaponSwitch 的使用中挂点 =
///   手腕 + 挂点基准 local）：于是父级写序为「投掷（枪根已在手腕）→ 回收：走廊挂回手腕 →
///   回瞄准：瞄准接管挂到轴点下」，不会出现"挂点事件落进瞄准期、把瞄准接管的父级抢走"。
///   clip 内的 `GrabGrenade` 事件做的是同一件事（幂等，重复调用无副作用）——走廊显式调用是为了
///   不依赖动画事件也能成立（事件被删/改名时仍正确）。
/// - 移动 / 转向沿用瞄准族（继承 ThrowingGrenadeGroundStateBase，TakesOverAimRig = false，手臂交给动画）；
/// - **右臂 ChainIK target 由走廊每帧写到"瞄准位"**（基类 `UpdateAimWristTarget`）：本段 ik 层覆盖 clip
///   （`reget grenade ik`）在 t∈[0, 0.317s] 把 `right arm chain ik weight` 从 0 拉到 1，
///   target 必须是瞄准位（= 回瞄准后瞄准态会写出的同一个值），否则 IK 一上来就把手拉向旧世界值 → 手跳；
/// - 本段盯的序列 Tag = `PlayerMotionValuesSO.grenadeRegetAnimTag`（控制器里 `Reget Grenade` 的 Tag）
///   —— 该状态切向不带此 Tag 的状态（`Grenade Aiming`）那一帧即本段收尾；
/// - 收尾去向：回 (Grenade × Aiming × Ground)（进入时重新接管枪根 = rebind）。
///   为什么等回收段也播完才回瞄准：瞄准接管在 Enter 当帧就把枪根挂到轴点下并捕获握位，
///   若此时手臂还在掏雷动作里，接管基准与手臂姿势会错位（详见 player-controller-design §6.6）。
/// 可调：序列 Tag 名见 PlayerMotionValuesSO.grenadeRegetAnimTag。
/// </summary>
public class Grenade_RegetGrenade_Ground_State : ThrowingGrenadeGroundStateBase
{
    protected override Transform AimWeaponRoot(PlayerContext ctx) => ctx.GrenadeRoot;
    protected override Transform AimPivot(PlayerContext ctx) => ctx.GrenadeAxisPoint;
    protected override Vector3 AimAxisOffset(PlayerContext ctx) => ctx.GrenadeAxisOffset;

    /// <summary>本段盯的序列 Tag：回收段（`Reget Grenade`）。</summary>
    protected override string SequenceTagName(PlayerContext ctx) => ctx.Values.grenadeRegetAnimTag;

    public override void Enter(PlayerContext ctx)
    {
        base.Enter(ctx);

        // 回收走廊进入即把武器挂回手上（父级 = 手腕 + 挂点基准 local + SetActive(true)）：
        // 本走廊是这段动作里武器挂点的权威调用点（与"投出最后一颗时显式收纳"对称）。
        GrabWeaponToHand(ctx);
    }

    /// <summary>
    /// 回收结束 → 回瞄准（进入时重新接管枪根）。
    /// 注：本走廊只会在"还有库存"分支被进入（空库存走 Unarmed × ThrowingGrenade 那条走廊），
    /// 故忽略 hasRemaining；若异常情况下库存已空，同样回瞄准（下一帧由瞄准态按库存/输入自行收尾）。
    /// </summary>
    protected override bool RequestAfterThrow(PlayerContext ctx, bool hasRemaining)
        => ctx.RequestTransition(PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground);
}
