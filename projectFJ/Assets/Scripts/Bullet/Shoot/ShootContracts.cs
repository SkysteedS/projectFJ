using UnityEngine;

#region 射击输入（状态机 → Shoot）
/// <summary>
/// 射击输入（状态机 → Shoot）：瞄准态给出的本帧射击环境。只读值类型，无堆分配。
/// </summary>
public readonly struct ShootTarget
{
    /// <summary>
    /// 本帧瞄点（世界坐标）：视野中心射线的命中点（未命中时是视线远点），也是落点圆的圆心。
    /// 瞄准态即 `ctx.LastAimPoint`（BulletDesign.md §5.4 的"准星基准点"）。
    /// </summary>
    public readonly Vector3 AimPoint;

    /// <summary>本帧视线方向（单位向量，来自相机 forward）：落点圆所在平面的法线 —— 圆垂直于视线。</summary>
    public readonly Vector3 AimDirection;

    public ShootTarget(Vector3 aimPoint, Vector3 aimDirection)
    {
        AimPoint = aimPoint;
        AimDirection = aimDirection;
    }
}
#endregion

#region 发射请求（Shoot → 子弹管理器）
/// <summary>
/// 发射请求（Shoot → 子弹管理器）：一次发射的完整入参。
/// 只带"这一发在哪、朝哪"：位置与朝向是纯值，其余数值（初速 / 重力 / 重量 / 寿命 / 射程 / 扫掠半径 /
/// 命中层）全在 <see cref="Bullet"/> 指向的资产里，子弹元素按引用读（BulletDesign.md §3 / §4）。
/// 管理器只负责借池、把请求交给子弹、按相位调度、终态归还。
/// 只读值类型，按只读引用传递，无堆分配。
/// </summary>
public readonly struct ShotRequest
{
    /// <summary>起点（枪口世界坐标）。</summary>
    public readonly Vector3 Origin;
    /// <summary>出膛朝向：飞行方向 = `Rotation * Vector3.forward`（枪口 → 散布落点）。</summary>
    public readonly Quaternion Rotation;
    /// <summary>子弹数值资产：初速 / 重力 / 重量 / 归池寿命与最大射程 / 扫掠半径 / 命中层（BulletData）。</summary>
    public readonly BulletData Bullet;
    /// <summary>本发是否带能量 Buff：由 Shoot 在提交时查询一次并固定到子弹。</summary>
    public readonly bool Power;

    public ShotRequest(Vector3 origin, Quaternion rotation, BulletData bullet, bool power)
    {
        Origin = origin;
        Rotation = rotation;
        Bullet = bullet;
        Power = power;
    }
}

/// <summary>
/// 子弹发射接收口：由场景级的子弹管理器实现（BulletManager，BulletDesign.md §4）。
/// 实现者是 `BulletManager`（2026-09-15 落地）；武器侧现在直接持 `Shoot.bulletManager` 引用调用它
/// （管理器与弹种 1:1，BulletDesign.md §3），因此本接口当前**没有多态消费者**，仅作为管理器的发射契约保留。
/// </summary>
public interface IBulletLauncher
{
    /// <summary>接收一次发射请求（借池 / 交给子弹初始化 / 注册进在飞列表）。</summary>
    void Launch(in ShotRequest request);
}
#endregion

#region 射击结果（Shoot → 状态机）
/// <summary>
/// 射击结果（Shoot → 状态机）：状态机只消费相机侧参数（`RecoilUpDeg` / `RollDeg`）；
/// 发射请求已在 `GunShoot.ExecuteShot` 内交给 `bulletManager`（ShootDesign.md §5.2 / §8）。
/// 只读值类型，无堆分配。
/// </summary>
public readonly struct ShootShot
{
    /// <summary>
    /// 发射请求（起点 / 朝向 / 弹药资产）。发射时已由 `GunShoot.ExecuteShot` 交给
    /// `Shoot.bulletManager`（`BulletManager`），这里供接线核对与调试。
    /// </summary>
    public readonly ShotRequest Request;
    /// <summary>相机上抬角度（度）：真实后坐 —— 改相机朝向 → 改瞄点 → 改落点；0 = 该武器不产生。</summary>
    public readonly float RecoilUpDeg;
    /// <summary>相机 roll 角度（度）：纯表现、forward 不变；左右交替由 GunShoot 逐发取反。</summary>
    public readonly float RollDeg;
    /// <summary>是否需要重新执行瞄准接管（手雷换新后为 true；枪械恒 false）。
    /// 投掷物已接入（出手事件的 `OnThrowGrenade`），但**投出的是池里的子弹、手上那具武器不换实例**，
    /// 所以当前恒为 false 且无消费者（ShootDesign.md §7.6 / §12.7）。</summary>
    public readonly bool RequiresRigRebind;

    public ShootShot(in ShotRequest request, float recoilUpDeg, float rollDeg, bool requiresRigRebind)
    {
        Request = request;
        RecoilUpDeg = recoilUpDeg;
        RollDeg = rollDeg;
        RequiresRigRebind = requiresRigRebind;
    }
}
#endregion
