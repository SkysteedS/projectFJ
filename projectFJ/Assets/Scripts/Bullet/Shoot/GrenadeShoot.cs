using UnityEngine;

/// <summary>
/// 手雷射击组件：**投掷时机与投掷物生成都不在这里**（ShootDesign.md §7.6）。
/// - 本方法返回 true = "这一发投出去了"：由 Shoot 骨架从背包扣掉一颗手雷（`PlayerHanding.Grenade`）
///   并按 shootInterval 起 CD；
///   投掷走廊的收尾时刻跟动画 Tag 同步（时长逻辑在 `ThrowingGrenadeGroundStateBase`：投掷段 / 回收段
///   各盯 `PlayerMotionValuesSO.grenadeThrowAnimTag` / `grenadeRegetAnimTag`），
///   shootInterval 仅作每段 Tag 未命中时的兜底时长。
/// - 表现：三条通道全 0 —— 无枪械 offset、无相机 roll、无相机上抬（不是后坐现象）。
/// - **投掷物**（BulletDesign §10.1）：在出手帧的动画事件 `OnThrowGrenade` 里由投掷走廊调用
///   `LaunchProjectile(origin, rotation)` —— 状态只给出手位姿；弹药资产、管理器、Power 和 ShotRequest
///   都由本组件负责（见 `ThrowingGrenadeGroundStateBase.NotifyThrowReleased`）；
///   投出的是**子弹**（池里的 GrenadeBullet），手上那具是**武器**（投出即收纳，回收段挂回手上的下一颗）。
/// 现状：挂在 grenade.prefab 上，随武器 GameObject 激活 / 收纳。
/// </summary>
public class GrenadeShoot : Shoot
{
    private bool pendingProjectilePower;

    /// <summary>本武器占用背包里的手雷储备（`PlayerData`）。</summary>
    protected override PlayerHanding WeaponSlot => PlayerHanding.Grenade;

    protected override bool ExecuteShot(in ShootTarget target, out ShootShot shot)
    {
        pendingProjectilePower = CurrentShotPower;
        shot = default;   // 三条表现通道为 0；投掷物在出手事件里生成（见类注释）
        return true;
    }

    /// <summary>
    /// 由投掷走廊在动画出手帧调用：状态只提供出手位姿，本组件负责用自身配置和
    /// 提交投掷时缓存的 Power 构造 ShotRequest 并交给 BulletManager。
    /// </summary>
    public bool LaunchProjectile(Vector3 origin, Quaternion rotation)
    {
        bool projectilePower = pendingProjectilePower;
        pendingProjectilePower = false;

        if (bulletData == null || bulletManager == null)
            return false;

        var request = new ShotRequest(
            origin,
            rotation,
            bulletData,
            projectilePower);
        bulletManager.Launch(request);
        return true;
    }
}
