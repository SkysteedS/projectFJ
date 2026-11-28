using UnityEngine;

/// <summary>
/// 射击数值资产（ScriptableObject）：每把武器一份，管"这把武器怎么打"，不含子弹本身的物理数据。
/// - 节奏：射击间隔（同时是冲击曲线总时长）、单发还是连发。
///   **不含弹药数量**——弹药总数在 `PlayerData`（背包），武器只读与扣（ShootDesign.md §5.6）
/// - 弹道：散布半径（m）—— 落点在【垂直于视线】、以瞄点为圆心的圆内随机，方向 = 枪口 → 落点；
///   半径随连发累积增长（每发 +（上限 − 起始）/ x），并按 t 秒从上限匀速回落至起始
/// - 后坐：每发相机上抬角度（真实后坐）与相机 roll 幅度（表现，左右交替）
/// - 晃动：枪械 offset 幅度 —— 步枪填位移、手枪填旋转，另一项留 0（ShootDesign.md §7.3）
/// 曲线求值等纯计算与数据放在一起（资产级单例，支持 Play Mode 实时调参）。
/// 子弹自身的数据（初速 / 重量 / 归池寿命与射程）全在 BulletData，本资产不复用也不承载。
/// </summary>
[CreateAssetMenu(fileName = "ShootData", menuName = "Weapon/Shoot Data")]
public class ShootData : ScriptableObject
{
    #region 结构常量
    /// <summary>起振占比下限：防 0 导致除零 / 瞬间起振。</summary>
    const float MinAttackRatio = 0.05f;
    /// <summary>起振占比上限：给回落段留出余量。</summary>
    const float MaxAttackRatio = 0.95f;
    #endregion

    [Header("节奏")]
    [Tooltip("射击间隔（s）：同时是冲击曲线总时长 —— 曲线回落到 0 才允许下一发（连发不叠加）")]
    public float shootInterval = 0.1f;

    [Tooltip("是否连发：true = 按住持续射击（读 FireHeld）；false = 单发（读 FirePressed）")]
    public bool automatic = true;

    [Header("冲击曲线")]
    [Tooltip("起振占比（0~1，仅枪械 offset 用）：曲线前该比例时长从 0 冲到上限，其余时长回落到 0（单调，无回弹）")]
    [Range(MinAttackRatio, MaxAttackRatio)] public float attackRatio = 0.25f;

    [Header("散布（连发累积与回落）")]
    [Tooltip("起始散布半径（m）：未开火 / 回落完成后的落点圆半径（圆心 = 瞄点，圆垂直于视线）")]
    public float spreadRadiusStart = 0.1f;

    [Tooltip("上限散布半径（m）：连发累积到此为止（第 x 发到达上限）")]
    public float spreadRadiusEnd = 0.6f;

    [Tooltip("达到上限所需发数 x：每发累加 (上限 − 起始) / x")]
    public float spreadShotsToMax = 10f;

    [Tooltip("回落时长 t（s）：把半径从上限匀速降回起始值所需的时间（速率 = (上限 − 起始) / t）")]
    public float spreadRecoverTime = 1f;

    /// <summary>每发累加的散布半径（m）= (上限 − 起始) / 发数 x。</summary>
    public float SpreadStepPerShot
        => spreadShotsToMax > 0f
            ? Mathf.Max(0f, spreadRadiusEnd - spreadRadiusStart) / spreadShotsToMax
            : 0f;

    /// <summary>散布回落速率（m/s）= (上限 − 起始) / 回落时长 t。</summary>
    public float SpreadRecoverPerSecond
        => spreadRecoverTime > 0f
            ? Mathf.Max(0f, spreadRadiusEnd - spreadRadiusStart) / spreadRecoverTime
            : 0f;

    [Header("后坐（相机）")]
    [Tooltip("每发相机上抬角度（度）：真实后坐 —— 改相机朝向 → 改瞄点 → 改落点")]
    public float recoilUpPerShot = 0.6f;

    [Tooltip("每发相机 roll 幅度（度）：纯表现，只绕 forward 自转、左右交替")]
    public float cameraRollPerShot = 0.5f;

    [Header("枪械 offset（表现）")]
    [Tooltip("每发枪械位移幅度（枪根局部，m）：步枪（抵肩）= 沿枪管轴 Z 前后；手枪留 0")]
    public Vector3 shakeLocalOffsetPerShot = new Vector3(0f, 0f, -0.02f);

    [Tooltip("每发枪械上扬旋转幅度（枪根局部欧拉角，度）：手枪（不抵肩）= 绕横轴 X 上扬；步枪留 0")]
    public Vector3 shakeLocalEulerPerShot = Vector3.zero;

    /// <summary>
    /// 冲击曲线求值（仅枪械 offset 使用；相机 roll / 上抬各有形态，见 ShootDesign.md §7.2 / §7.4 / §7.5）：
    /// 前 attackRatio 从 0 线性冲到上限 1，其余时长线性回落到 0；单调、无回弹/振荡。
    /// </summary>
    /// <param name="progress01">距离开火的进度 0..1（0 = 刚开火，1 = 射击间隔结束）。</param>
    public float EvaluateImpulse(float progress01)
    {
        float attack = Mathf.Clamp(attackRatio, MinAttackRatio, MaxAttackRatio);
        float progress = Mathf.Clamp01(progress01);
        return progress <= attack
            ? progress / attack
            : 1f - (progress - attack) / (1f - attack);
    }
}
