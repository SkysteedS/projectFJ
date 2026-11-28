using UnityEngine;

/// <summary>
/// 具体状态（Handing 层叶子）：手雷（Grenade）× 投掷手雷（ThrowingGrenade）× 着地（Ground）。
/// **投掷段走廊**（两段走廊的第一段，流程由 ThrowingGrenadeGroundStateBase 承载）：
/// - 武器根 / 轴点 / offset = ctx.GrenadeRoot / ctx.GrenadeAxisPoint / ctx.GrenadeAxisOffset
///   （本段不做接管，只按武器根解析 Shoot 读库存与时长）；
/// - 本段盯的序列 Tag = `PlayerMotionValuesSO.grenadeThrowAnimTag`（控制器里 `Throw Grenade` 的 Tag）
///   —— 该状态切向不带此 Tag 的状态（`Reget Grenade` 或 `DoNothing`）那一帧即本段收尾；
/// - 收尾去向：**回收走廊**（`RegettingGrenade`：把下一颗挂回手上）。
///   本组合只会在"还有库存"分支被进入（投出最后一颗走的是 Unarmed × ThrowingGrenade，见㉙），
///   故不按 hasRemaining 分流 —— 若真出现库存为空的异常，仍进回收走廊（动画同样会播 `Reget Grenade`），
///   由回收走廊结束时回瞄准、再由瞄准态按库存/输入自行收尾，不会卡在走廊里。
/// 可调参数：投掷时长兜底 = GrenadeShootData.shootInterval。
/// </summary>
public class Grenade_ThrowingGrenade_Ground_State : ThrowingGrenadeGroundStateBase
{
    protected override Transform AimWeaponRoot(PlayerContext ctx) => ctx.GrenadeRoot;
    protected override Transform AimPivot(PlayerContext ctx) => ctx.GrenadeAxisPoint;
    protected override Vector3 AimAxisOffset(PlayerContext ctx) => ctx.GrenadeAxisOffset;

    /// <summary>本段盯的序列 Tag：投掷段（`Throw Grenade`）。</summary>
    protected override string SequenceTagName(PlayerContext ctx) => ctx.Values.grenadeThrowAnimTag;

    /// <summary>投掷段结束 → 回收走廊（把下一颗挂回手上）。</summary>
    protected override bool RequestAfterThrow(PlayerContext ctx, bool hasRemaining)
        => ctx.RequestTransition(PlayerHanding.Grenade, PlayerHandPosture.RegettingGrenade, PlayerBodyPosture.Ground);
}
