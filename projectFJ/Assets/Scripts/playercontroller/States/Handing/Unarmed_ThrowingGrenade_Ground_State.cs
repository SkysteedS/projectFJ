using UnityEngine;

/// <summary>
/// 具体状态（Handing 层叶子）：空手（Unarmed）× 投掷手雷（ThrowingGrenade）× 着地（Ground）。
/// 用途 = **投出最后一颗（库存为 0）时的投掷走廊（投掷段）**：投掷动作照常播，但 `player handing` 写 0，
/// 让动画状态机的 `Throw Grenade` 在 50% 处走 `DoNothing` 分支（手臂待机），而不是再掏出下一颗
/// （ShootDesign.md §7.6）。投掷结束后回空手待机（本段之后没有回收段）。
/// - 移动 / 转向仍沿用瞄准族（走廊基类继承 AimingGroundStateBase，TakesOverAimRig = false）。
/// - 武器根仍取 ctx.GrenadeRoot：投出后模型还挂在右手上（收纳留白，§12.7），走廊只借它读投掷时长。
/// </summary>
public class Unarmed_ThrowingGrenade_Ground_State : ThrowingGrenadeGroundStateBase
{
    protected override Transform AimWeaponRoot(PlayerContext ctx) => ctx.GrenadeRoot;
    protected override Transform AimPivot(PlayerContext ctx) => ctx.GrenadeAxisPoint;
    protected override Vector3 AimAxisOffset(PlayerContext ctx) => ctx.GrenadeAxisOffset;

    /// <summary>本段盯的序列 Tag：投掷段（`Throw Grenade`，与有库存那条投掷走廊同一段）。</summary>
    protected override string SequenceTagName(PlayerContext ctx) => ctx.Values.grenadeThrowAnimTag;

    /// <summary>
    /// 库存已空：投掷动作走完把手雷经 WeaponSwitch 收纳（这条路径不播 `Put Greande` 状态，
    /// 其 clip 里的 `PutGrenade` 事件不会触发，见基类 StoreWeapon），再回空手待机。
    /// </summary>
    protected override bool RequestAfterThrow(PlayerContext ctx, bool hasRemaining)
    {
        StoreWeapon(ctx);
        return ctx.RequestTransition(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground);
    }
}
