using UnityEngine;

/// <summary>
/// 固定机枪塔的射击组件。
///
/// 与 RifleShoot 保留相同的行为：
/// - 射击间隔来自 ShootData.shootInterval；
/// - 落点在垂直于视线的瞄准平面上，按当前散布半径随机；
/// - 连续射击累积散布，停火后按 ShootData 的速率回落。
///
/// 明确不包含：
/// - PlayerData / 弹药槽 / 扣弹；
/// - 相机后坐、枪口上抬、摄像机 roll 与枪械晃动；
/// - Update / 自行决定开火时机。由 FixedDefenseAimRig 在 Working 中调用 Tick 与 TryFire。
///
/// 弹药处理尚未接入：TryFire 当前只裁决数值、组件引用与射击间隔。
/// </summary>
[DisallowMultipleComponent]
public sealed class MachineGunShoot : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 常量与 Inspector 配置

    const float MinLandingDistance = 1e-3f;
    const float MinSightSqr = 1e-6f;
    const float PerpendicularUpThreshold = 0.99f;

    [Header("数值资产")]
    [SerializeField] private ShootData shootData;
    [SerializeField] private BulletData bulletData;

    [Header("引用")]
    [SerializeField] private FixedDefenseWork defenseWork;
    [SerializeField] private BulletManager bulletManager;
    [SerializeField] private Transform muzzle;

    [Tooltip("muzzle 为空时按名称在当前子树中查找")]
    [SerializeField] private bool autoResolveMuzzleByName = true;

    [Header("调试")]
    [SerializeField] private bool logWarnings = true;
    [Tooltip("每发输出枪口起点、目标点、方向、散布与耐久变化")]
    [SerializeField] private bool logShots = true;

    #endregion

    #region 运行时状态与只读

    private float cooldownRemaining;
    private float currentSpreadRadius;
    private bool warnedMissingSetup;

    public float CooldownRemaining => cooldownRemaining;
    public float CurrentSpreadRadius => currentSpreadRadius;
    public float ShotInterval => shootData != null ? Mathf.Max(0f, shootData.shootInterval) : 0f;
    public float ProjectileSpeed =>
        bulletData != null ? Mathf.Max(0f, bulletData.bulletInitialSpeed) : 0f;
    public Vector3 ProjectileGravity =>
        bulletData != null ? bulletData.gravity : Vector3.zero;
    public bool UsesStraightLineProjectile =>
        ProjectileSpeed > 0f &&
        ProjectileGravity.sqrMagnitude <= 1e-6f;
    public bool IsReady =>
        shootData != null &&
        bulletData != null &&
        defenseWork != null &&
        defenseWork.DefenseState == FixedDefenseState.Working &&
        bulletManager != null &&
        muzzle != null &&
        cooldownRemaining <= 0f;

    #endregion

    #region Unity 生命周期与节奏推进

    private void Awake()
    {
        if (defenseWork == null)
            defenseWork = GetComponent<FixedDefenseWork>();
        if (muzzle == null && autoResolveMuzzleByName)
            muzzle = FindDescendant(transform, "Muzzle");

        currentSpreadRadius = shootData != null ? Mathf.Max(0f, shootData.spreadRadiusStart) : 0f;
        WarnMissingSetupOnce();
    }

    /// <summary>
    /// 防御 AI 每帧调用：推进射击间隔与散布回落。
    /// 组件不自行 Update，因此 Ready / Unready 状态不会产生射击节奏。
    /// </summary>
    public void Tick(float deltaTime)
    {
        float dt = Mathf.Max(0f, deltaTime);

        if (cooldownRemaining > 0f)
            cooldownRemaining = Mathf.Max(0f, cooldownRemaining - dt);

        if (shootData == null) return;

        float start = Mathf.Max(0f, shootData.spreadRadiusStart);
        if (currentSpreadRadius < start)
            currentSpreadRadius = start;
        else if (currentSpreadRadius > start)
            currentSpreadRadius = Mathf.Max(start,
                currentSpreadRadius - Mathf.Max(0f, shootData.SpreadRecoverPerSecond) * dt);
    }

    #endregion

    #region 发射入口

    /// <summary>
    /// 按当前射击环境尝试发射一发；不满足间隔或装配条件时返回 false。
    /// 弹药裁决暂未接入。
    /// </summary>
    public bool TryFire(in ShootTarget target)
    {
        if (!IsReady)
        {
            WarnMissingSetupOnce();
            return false;
        }

        Vector3 origin = muzzle.position;
        Vector3 sight = ResolveSight(in target);
        Vector3 landing = SpreadLandingPoint(target.AimPoint, sight, currentSpreadRadius);
        Vector3 direction = ResolveDirection(origin, landing, sight);

        var request = new ShotRequest(
            origin,
            ResolveRotation(direction),
            bulletData,
            false);
        float healthBeforeShot = defenseWork.CurrentHealth;
        bulletManager.Launch(in request);

        currentSpreadRadius = Mathf.Min(
            Mathf.Max(shootData.spreadRadiusStart, shootData.spreadRadiusEnd),
            currentSpreadRadius + Mathf.Max(0f, shootData.SpreadStepPerShot));

        cooldownRemaining = ShotInterval;

        if (defenseWork != null)
            defenseWork.ConsumeDurability(defenseWork.DurabilityCostPerShot);

        if (logShots)
        {
            if (enableLogs) Debug.Log($"[{nameof(MachineGunShoot)}]「{name}」发射：Muzzle={origin} · " +
                      $"Aim={target.AimPoint} · Dir={direction} · Spread={currentSpreadRadius:F3}m · " +
                      $"Durability={healthBeforeShot:F1}→{defenseWork.CurrentHealth:F1}", this);
        }

        return true;
    }

    public bool TryFire(Vector3 worldAimPoint, Vector3 worldSightDirection)
        => TryFire(new ShootTarget(worldAimPoint, worldSightDirection));

    /// <summary>清空 CD 与散布，回到可立即开火、起始散布的状态。</summary>
    public void ResetShotCycle()
    {
        cooldownRemaining = 0f;
        currentSpreadRadius = shootData != null ? Mathf.Max(0f, shootData.spreadRadiusStart) : 0f;
    }

    #endregion

    #region 方向、散布与装配辅助

    private Vector3 ResolveSight(in ShootTarget target)
    {
        Vector3 sight = target.AimDirection;
        if (sight.sqrMagnitude < MinSightSqr)
            sight = muzzle.forward;
        return sight.normalized;
    }

    private static Vector3 ResolveDirection(Vector3 origin, Vector3 landing, Vector3 sight)
    {
        Vector3 toLanding = landing - origin;
        return toLanding.sqrMagnitude < MinLandingDistance * MinLandingDistance
            ? sight
            : toLanding.normalized;
    }

    private static Quaternion ResolveRotation(Vector3 direction)
    {
        Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > PerpendicularUpThreshold
            ? Vector3.right
            : Vector3.up;
        return Quaternion.LookRotation(direction, up);
    }

    /// <summary>
    /// 在垂直于视线的瞄准平面内，按面积均匀取当前散布圆中的一点。
    /// 与 GunShoot 的散布口径一致。
    /// </summary>
    private static Vector3 SpreadLandingPoint(Vector3 center, Vector3 normal, float radius)
    {
        if (radius <= 0f) return center;

        BuildPlaneBasis(normal, out Vector3 right, out Vector3 up);
        Vector2 inCircle = Random.insideUnitCircle * radius;
        return center + right * inCircle.x + up * inCircle.y;
    }

    private static void BuildPlaneBasis(Vector3 normal, out Vector3 right, out Vector3 up)
    {
        Vector3 n = normal.normalized;
        Vector3 reference = Mathf.Abs(Vector3.Dot(n, Vector3.up)) > PerpendicularUpThreshold
            ? Vector3.right
            : Vector3.up;
        right = Vector3.Normalize(Vector3.Cross(reference, n));
        up = Vector3.Cross(n, right);
    }

    private static Transform FindDescendant(Transform root, string targetName)
    {
        if (root == null) return null;

        for (int i = 0; i < root.childCount; i++)
        {
            Transform child = root.GetChild(i);
            if (child.name == targetName) return child;

            Transform nested = FindDescendant(child, targetName);
            if (nested != null) return nested;
        }
        return null;
    }

    #endregion

    #region 开发期告警

    private void WarnMissingSetupOnce()
    {
        if (!logWarnings || warnedMissingSetup) return;
        if (shootData != null && bulletData != null && defenseWork != null &&
            bulletManager != null && muzzle != null)
            return;

        warnedMissingSetup = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(MachineGunShoot)}]「{name}」缺少 ShootData / BulletData / " +
                         "FixedDefenseWork / BulletManager / Muzzle，当前不能发射。", this);
    }

    #endregion
}
