using UnityEngine;

/// <summary>
/// 子弹数据（ScriptableObject 资产）：子弹自身的物理数据与归池口径，每把武器一份。
/// - 弹道：初速、重力加速度（枪弹为 0 = 无下坠）、重量（当前无阻力模型，重量先存档）
/// - 判定：扫掠半径、命中层 —— 推进与检测在子弹元素内（BulletWork.Tick），这两项由它逐帧读
/// - 归池：寿命与最大射程 —— "这一发什么时候算结束"是子弹自身的语义，不属于武器手感（ShootData）
/// 子弹元素从发射请求（ShotRequest）拿到本资产的引用，一切数值都从这里读：发射请求只带
/// "这一发在哪、朝哪"（BulletDesign.md §3 / §4）。
/// </summary>
[CreateAssetMenu(fileName = "BulletData", menuName = "Weapon/Bullet Data")]
public class BulletData : ScriptableObject
{
    [Tooltip("子弹初速（m/s）：出膛速度，瞄准落点/弹道计算使用")]
    public float bulletInitialSpeed = 800f;

    [Tooltip("重力加速度（世界坐标，m/s²）：逐帧叠加到速度上。枪弹留 0（不做弹道下坠，BulletDesign.md §6.1）；" +
             "手雷等抛物线弹种填 (0,-15,0) —— 注意与 PlayerMotionValuesSO.gravity 的口径保持一致")]
    public Vector3 gravity = Vector3.zero;

    [Tooltip("子弹重量（kg）：命中冲量 = 重量 × 当前速度大小；当前速度已包含重力累积")]
    [Min(0f)] public float bulletWeight = 0.02f;

    [Tooltip("命中怪物时直接扣除的生命值（临时口径）")]
    [Min(0f)] public float damage = 10f;

    [Tooltip("带能量 Buff 时的伤害倍率；爆炸等非 Data.damage 固定伤害也使用该倍率")]
    [Min(0f)] public float powerDamageMultiplier = 2f;

    [Tooltip("子弹寿命（s）：飞行超过该时长归池")]
    public float bulletLifetime = 3f;

    [Tooltip("最大射程（m）：飞行距离超过该值归池")]
    public float maxRange = 500f;

    [Tooltip("扫掠半径（m）：命中检测用的球半径（子弹体积很小，用球扫掠；需要更长弹体时再改胶囊）")]
    public float sweepRadius = 0.02f;

    [Tooltip("命中层：子弹能命中哪些层。默认屏蔽 Player(6) 层 —— 子弹不该打到射击者自己")]
    public LayerMask hitLayerMask = ~(1 << 6);
}
