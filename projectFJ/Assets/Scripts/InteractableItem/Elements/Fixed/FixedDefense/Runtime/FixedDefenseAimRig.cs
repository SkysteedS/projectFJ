using UnityEngine;

/// <summary>
/// 固定防御设施的单枢轴瞄准组件。
///
/// 机械口径：
/// - <see cref="pivot"/> 同时承担 Yaw / Pitch；
/// - Pivot 的本地 Roll 恒为 0；
/// - <see cref="muzzle"/> 的本地瞄准轴默认是 `-Z`；
/// - Muzzle 相对 Pivot 的位置偏移会在求解时参与迭代补偿。
///
/// 组件在三个业务状态下驱动姿态：Unready 低垂、Ready 抬高、Working 平放或追踪目标。
/// 只有 Working 且实际枪口角进入容差时才调用 <see cref="MachineGunShoot.TryFire"/>。
/// </summary>
[DefaultExecutionOrder(1150)]
[DisallowMultipleComponent]
public sealed class FixedDefenseAimRig : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region Inspector 配置

    [Header("机械引用")]
    [Tooltip("同时承担偏航与俯仰的旋转轴")]
    [SerializeField] private Transform pivot;

    [Tooltip("枪口 Transform；瞄准轴从它的本地方向取得")]
    [SerializeField] private Transform muzzle;

    [Tooltip("引用为空时按名称在当前层级子树中查找 Pivot / Muzzle")]
    [SerializeField] private bool autoResolveByName = true;

    [Header("工作与射击")]
    [SerializeField] private FixedDefenseWork defenseWork;
    [SerializeField] private MachineGunShoot machineGunShoot;
    [Tooltip("开：本组件在 Update 中自动瞄准并按容差射击")]
    [SerializeField] private bool driveInUpdate = true;
    [Min(0f)]
    [Tooltip("实际枪口方向与目标方向夹角小于该值时允许射击")]
    [SerializeField] private float fireAngleToleranceDegrees = 1.5f;

    [Header("状态姿态目标")]
    [Tooltip("Unready：枪口低垂姿态的世界点")]
    [SerializeField] private Transform loweredAimTarget;
    [Tooltip("Ready：枪口抬高姿态的世界点")]
    [SerializeField] private Transform raisedAimTarget;
    [Tooltip("Working 且无目标：枪口平放姿态的世界点")]
    [SerializeField] private Transform levelAimTarget;

    [Header("枪口轴")]
    [Tooltip("Muzzle 的哪一个本地方向作为射击/瞄准方向；当前机枪为 -Z")]
    [SerializeField] private Vector3 muzzleLocalAimAxis = Vector3.back;

    [Header("角度范围（度）")]
    [SerializeField] private float minYaw = -180f;
    [SerializeField] private float maxYaw = 180f;
    [SerializeField] private float minPitch = -15f;
    [SerializeField] private float maxPitch = 60f;

    [Header("角速度（度 / 秒）")]
    [Min(0f)]
    [SerializeField] private float yawDegreesPerSecond = 90f;

    [Min(0f)]
    [SerializeField] private float pitchDegreesPerSecond = 60f;

    [Tooltip("Ready / Unready 姿态转向速度倍率；1 = 使用基础角速度")]
    [Min(0f)]
    [SerializeField] private float readyUnreadyAimSpeedMultiplier = 0.5f;

    [Header("解算")]
    [Tooltip("Muzzle 随 Pivot 转动会改变位置；用于迭代反求 Pivot 角度")]
    [Range(1, 8)]
    [SerializeField] private int muzzlePositionSolveIterations = 5;

    [Header("调试")]
    [SerializeField] private bool logWarnings = true;
    [SerializeField] private bool drawAimRay = true;
    [Min(0.1f)]
    [SerializeField] private float aimRayLength = 20f;

    #endregion

    #region 运行时状态与目标

    private Vector3 muzzleAimAxisInPivot;
    private Vector3 muzzleOffsetInPivot;
    private float baseMuzzlePitchDegrees;
    private float baseMuzzleYawDegrees;
    private float currentYaw;
    private float currentPitch;
    private Vector3 externalAimPoint;
    private bool hasExternalAimPoint;
    private Vector3 externalAimAnchor;
    private Vector3 externalTargetVelocity;
    private float externalTargetSampleTime;
    private float externalProjectileSpeed;
    private int externalPredictionIterations = 4;
    private float externalPredictionMaxSeconds = 1f;
    private bool hasMovingAimTarget;
    private bool ready;
    private bool warnedMissingReferences;
    private bool warnedUnsupportedAxis;
    private bool warnedMissingDrivers;
    private bool warnedMissingPoseTargets;

    private struct PoseAimCache
    {
        public Transform Target;
        public Vector3 TargetInParent;
        public float Yaw;
        public float Pitch;
        public bool Valid;
    }

    private PoseAimCache loweredPoseAim;
    private PoseAimCache raisedPoseAim;
    private PoseAimCache levelPoseAim;

    public Transform Pivot => pivot;
    public Transform Muzzle => muzzle;
    public float CurrentYaw => currentYaw;
    public float CurrentPitch => currentPitch;
    public float FireAngleToleranceDegrees => fireAngleToleranceDegrees;
    public float MinYaw => minYaw;
    public float MaxYaw => maxYaw;
    public float MinPitch => minPitch;
    public float MaxPitch => maxPitch;
    public bool IsReady => ready;
    public float ProjectileSpeed =>
        machineGunShoot != null
            ? machineGunShoot.ProjectileSpeed
            : 0f;
    public bool UsesStraightLineProjectile =>
        machineGunShoot != null &&
        machineGunShoot.UsesStraightLineProjectile;

    /// <summary>由 AI 设置本帧目标点。</summary>
    public void SetAimPoint(Vector3 worldPoint)
    {
        externalAimPoint = worldPoint;
        externalAimAnchor = worldPoint;
        externalTargetVelocity = Vector3.zero;
        externalTargetSampleTime = Time.time;
        hasExternalAimPoint = true;
        hasMovingAimTarget = false;
    }

    /// <summary>
    /// 设置带速度的目标锚点。AimRig 每帧按当前 Muzzle 位置重新求提前量，
    /// 防止 0.1s 感知周期内的预测点快速过期。
    /// </summary>
    public void SetMovingAimTarget(
        Vector3 worldAnchor,
        Vector3 targetVelocity,
        float sampleTime,
        float projectileSpeed,
        int predictionIterations,
        float predictionMaxSeconds)
    {
        externalAimPoint = worldAnchor;
        externalAimAnchor = worldAnchor;
        externalTargetVelocity = targetVelocity;
        externalTargetSampleTime = sampleTime;
        externalProjectileSpeed = Mathf.Max(0f, projectileSpeed);
        externalPredictionIterations =
            Mathf.Clamp(predictionIterations, 1, 8);
        externalPredictionMaxSeconds =
            Mathf.Max(0f, predictionMaxSeconds);
        hasExternalAimPoint = true;
        hasMovingAimTarget = true;
    }

    /// <summary>清除 AI 目标；Working 下随后回到平放且不会射击。</summary>
    public void ClearTarget()
    {
        hasExternalAimPoint = false;
        hasMovingAimTarget = false;
        externalTargetVelocity = Vector3.zero;
    }

    #endregion

    #region Unity 生命周期与状态分派

    private void Awake()
    {
        if (defenseWork == null)
            defenseWork = GetComponent<FixedDefenseWork>();
        if (machineGunShoot == null)
            machineGunShoot = GetComponent<MachineGunShoot>();

        CaptureRig();
    }

    /// <summary>
    /// 三个业务状态都驱动炮管姿态：
    /// - Unready：低垂；
    /// - Ready：抬高；
    /// - Working：有目标时追踪并射击，无目标时平放。
    /// </summary>
    private void Update()
    {
        if (!driveInUpdate || !ready) return;
        if (defenseWork == null || machineGunShoot == null)
        {
            WarnOnce(ref warnedMissingDrivers,
                "缺少 FixedDefenseWork 或 MachineGunShoot：不会自动瞄准/射击。");
            return;
        }

        float deltaTime = Time.deltaTime;
        switch (defenseWork.DefenseState)
        {
            case FixedDefenseState.Unready:
                AimAtPoseTarget(loweredAimTarget, ref loweredPoseAim,
                    deltaTime, readyUnreadyAimSpeedMultiplier);
                return;

            case FixedDefenseState.Ready:
                AimAtPoseTarget(raisedAimTarget, ref raisedPoseAim,
                    deltaTime, readyUnreadyAimSpeedMultiplier);
                return;

            case FixedDefenseState.Working:
                TickWorkingAim(deltaTime);
                return;
        }
    }

    private void TickWorkingAim(float deltaTime)
    {
        machineGunShoot.Tick(deltaTime);

        if (!TryGetTargetPoint(out Vector3 targetPoint))
        {
            AimAtPoseTarget(levelAimTarget, ref levelPoseAim, deltaTime, 1f);
            return;
        }

        if (!AimAt(targetPoint, deltaTime)) return;
        if (!IsAimed(targetPoint, fireAngleToleranceDegrees)) return;

        Vector3 toTarget = targetPoint - muzzle.position;
        if (toTarget.sqrMagnitude <= 1e-10f) return;
        machineGunShoot.TryFire(targetPoint, toTarget.normalized);
    }

    private bool TryGetTargetPoint(out Vector3 point)
    {
        if (hasExternalAimPoint)
        {
            if (!hasMovingAimTarget || muzzle == null)
            {
                point = externalAimPoint;
                return true;
            }

            float elapsed = Mathf.Max(
                0f, Time.time - externalTargetSampleTime);
            Vector3 currentAnchor =
                externalAimAnchor +
                externalTargetVelocity * elapsed;
            point = PredictInterceptPoint(
                currentAnchor,
                externalTargetVelocity,
                muzzle.position,
                externalProjectileSpeed,
                externalPredictionIterations,
                externalPredictionMaxSeconds);
            return true;
        }

        point = default;
        return false;
    }

    /// <summary>
    /// 固定初速、无重力弹道的迭代提前量。返回目标锚点 + 速度 × 预计飞行时间。
    /// 调用方传入的 projectileSpeed 直接来自 BulletData。
    /// </summary>
    public static Vector3 PredictInterceptPoint(
        Vector3 aimAnchor,
        Vector3 targetVelocity,
        Vector3 muzzlePosition,
        float projectileSpeed,
        int iterations,
        float maxPredictionSeconds)
    {
        Vector3 predicted = aimAnchor;
        if (projectileSpeed <= 1e-4f ||
            maxPredictionSeconds <= 0f ||
            targetVelocity.sqrMagnitude <= 1e-6f)
            return predicted;

        int count = Mathf.Clamp(iterations, 1, 8);
        for (int i = 0; i < count; i++)
        {
            float flightTime = Mathf.Clamp(
                Vector3.Distance(predicted, muzzlePosition) /
                projectileSpeed,
                0f,
                maxPredictionSeconds);
            predicted = aimAnchor + targetVelocity * flightTime;
        }
        return predicted;
    }

    private void AimAtPoseTarget(
        Transform poseTarget,
        ref PoseAimCache cache,
        float deltaTime,
        float speedMultiplier)
    {
        if (poseTarget == null)
        {
            WarnOnce(ref warnedMissingPoseTargets,
                "缺少 lowered / raised / level 姿态目标引用：对应状态不会自动改变炮管姿态。");
            return;
        }

        Vector3 targetInParent = pivot.parent.InverseTransformPoint(poseTarget.position);
        bool targetChanged = !cache.Valid ||
                             cache.Target != poseTarget ||
                             (cache.TargetInParent - targetInParent).sqrMagnitude > 1e-8f;
        if (targetChanged)
        {
            if (!TrySolveMuzzleCenteredAngles(
                    poseTarget.position,
                    out float solvedYaw,
                    out float solvedPitch))
                return;

            cache.Target = poseTarget;
            cache.TargetInParent = targetInParent;
            cache.Yaw = ClampYaw(solvedYaw);
            cache.Pitch = ClampPitch(solvedPitch);
            cache.Valid = true;
        }

        float dt = Mathf.Max(0f, deltaTime);
        float speedScale = Mathf.Max(0f, speedMultiplier);
        currentYaw = Mathf.MoveTowardsAngle(
            currentYaw,
            cache.Yaw,
            yawDegreesPerSecond * speedScale * dt);
        currentPitch = Mathf.MoveTowardsAngle(
            currentPitch,
            cache.Pitch,
            pitchDegreesPerSecond * speedScale * dt);
        ApplyCurrentAngles();
    }

    #endregion

    #region 限速瞄准 API

    /// <summary>
    /// 限速转向目标世界坐标；使用基础 Yaw/Pitch 角速度。
    /// </summary>
    /// <returns>是否成功解算并应用了一帧旋转。</returns>
    public bool AimAt(Vector3 worldTargetPoint, float deltaTime)
        => AimAt(worldTargetPoint, deltaTime, 1f);

    /// <summary>按速度倍率限速转向；倍率只缩放角速度，不改变角度范围和解算结果。</summary>
    public bool AimAt(Vector3 worldTargetPoint, float deltaTime, float speedMultiplier)
    {
        if (!TrySolveMuzzleCenteredAngles(worldTargetPoint, out float targetYaw, out float targetPitch))
            return false;

        float dt = Mathf.Max(0f, deltaTime);
        float speedScale = Mathf.Max(0f, speedMultiplier);
        targetYaw = ClampYaw(targetYaw);
        targetPitch = ClampPitch(targetPitch);
        currentYaw = Mathf.MoveTowardsAngle(currentYaw, targetYaw,
            yawDegreesPerSecond * speedScale * dt);
        currentPitch = Mathf.MoveTowardsAngle(currentPitch, targetPitch,
            pitchDegreesPerSecond * speedScale * dt);
        ApplyCurrentAngles();
        return true;
    }

    /// <summary>瞬时转到目标角；用于初始化、调试或确认没有表现需求时直接调用。</summary>
    public bool SnapAimAt(Vector3 worldTargetPoint)
    {
        if (!TrySolveMuzzleCenteredAngles(worldTargetPoint, out float targetYaw, out float targetPitch))
            return false;

        currentYaw = ClampYaw(targetYaw);
        currentPitch = ClampPitch(targetPitch);
        ApplyCurrentAngles();
        return true;
    }

    public bool AimAt(Transform target, float deltaTime)
        => target != null && AimAt(target.position, deltaTime);

    public bool SnapAimAt(Transform target)
        => target != null && SnapAimAt(target.position);

    /// <summary>当前机械枪口方向与“Muzzle → 目标点”方向的夹角。</summary>
    public float GetAimErrorDegrees(Vector3 worldTargetPoint)
    {
        if (!ready) return float.PositiveInfinity;

        Vector3 toTarget = worldTargetPoint - muzzle.position;
        if (toTarget.sqrMagnitude <= 1e-10f) return 0f;

        Vector3 currentAim = GetCurrentAimDirection();
        return Vector3.Angle(currentAim, toTarget);
    }

    public bool IsAimed(Vector3 worldTargetPoint, float toleranceDegrees)
        => GetAimErrorDegrees(worldTargetPoint) <= Mathf.Max(0f, toleranceDegrees);

    #endregion

    #region Pivot / Muzzle 角度解算

    /// <summary>
    /// 目标是否落在与 AimRig 完全相同的 Yaw / Pitch 限角内。
    /// 使用未夹取角度的瞄准解算，不修改当前炮管旋转。
    /// </summary>
    public bool IsPointWithinAimLimits(Vector3 worldTargetPoint)
    {
        if (!TrySolveMuzzleCenteredAngles(worldTargetPoint, out float yaw, out float pitch, false))
            return false;

        return yaw >= minYaw && yaw <= maxYaw && pitch >= minPitch && pitch <= maxPitch;
    }

    /// <summary>
    /// 按 Muzzle 中心到目标点的方向计算 Pivot 所需机械 Yaw / Pitch。
    /// 角度边界仍来自 Pivot 限位，但观察原点与视觉绘制都使用 Muzzle。
    /// </summary>
    private bool TrySolveMuzzleCenteredAngles(Vector3 worldTargetPoint,
                                              out float solvedYaw,
                                              out float solvedPitch,
                                              bool clampToLimits = true)
    {
        solvedYaw = currentYaw;
        solvedPitch = currentPitch;
        if (!ready || pivot.parent == null || muzzle == null) return false;

        Vector3 targetInParent = pivot.parent.InverseTransformPoint(worldTargetPoint);
        float yaw = currentYaw;
        float pitch = currentPitch;

        for (int i = 0; i < muzzlePositionSolveIterations; i++)
        {
            Quaternion rotation = Quaternion.Euler(pitch, yaw, 0f);
            Vector3 muzzleInParent = pivot.localPosition + rotation * muzzleOffsetInPivot;
            Vector3 direction = targetInParent - muzzleInParent;
            if (direction.sqrMagnitude <= 1e-10f) return false;

            direction.Normalize();
            float nextYaw = NormalizeAngle(
                Mathf.Atan2(-direction.x, -direction.z) * Mathf.Rad2Deg - baseMuzzleYawDegrees);
            float nextPitch =
                Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg - baseMuzzlePitchDegrees;

            if (clampToLimits)
            {
                nextYaw = ClampYaw(nextYaw);
                nextPitch = ClampPitch(nextPitch);
            }

            bool converged =
                Mathf.Abs(Mathf.DeltaAngle(yaw, nextYaw)) < 1e-3f &&
                Mathf.Abs(pitch - nextPitch) < 1e-3f;
            yaw = nextYaw;
            pitch = nextPitch;
            if (converged) break;
        }

        solvedYaw = yaw;
        solvedPitch = pitch;
        return true;
    }

    /// <summary>
    /// 给定 Pivot 的 Yaw / Pitch，返回经过枪管固定偏置后的实际 Muzzle 世界方向。
    /// 供 AI 视觉范围 Gizmo 与限角判定共享同一几何口径。
    /// </summary>
    public Vector3 GetMuzzleDirectionForPivotAngles(float yawDegrees, float pitchDegrees)
    {
        if (pivot == null || muzzle == null) return Vector3.zero;

        Vector3 axisInPivot = muzzleAimAxisInPivot.sqrMagnitude > 1e-8f
            ? muzzleAimAxisInPivot
            : pivot.InverseTransformDirection(
                muzzle.TransformDirection(muzzleLocalAimAxis.sqrMagnitude > 1e-8f
                    ? muzzleLocalAimAxis.normalized
                    : Vector3.back)).normalized;

        Vector3 directionInParent =
            Quaternion.Euler(pitchDegrees, yawDegrees, 0f) * axisInPivot;
        return pivot.parent != null
            ? pivot.parent.TransformDirection(directionInParent).normalized
            : directionInParent.normalized;
    }

    /// <summary>
    /// 给定 Pivot Yaw / Pitch，返回该姿态下的 Muzzle 世界位置与实际瞄准方向。
    /// 视觉扫掠体使用它，避免错误地假设所有角度的射线都从同一个枪口点发出。
    /// </summary>
    public void GetMuzzlePoseForPivotAngles(float yawDegrees, float pitchDegrees,
                                            out Vector3 worldMuzzlePosition,
                                            out Vector3 worldMuzzleDirection)
    {
        worldMuzzlePosition = Vector3.zero;
        worldMuzzleDirection = Vector3.zero;
        if (pivot == null || muzzle == null || pivot.parent == null) return;

        Vector3 axisInPivot = muzzleAimAxisInPivot.sqrMagnitude > 1e-8f
            ? muzzleAimAxisInPivot
            : pivot.InverseTransformDirection(
                muzzle.TransformDirection(muzzleLocalAimAxis.sqrMagnitude > 1e-8f
                    ? muzzleLocalAimAxis.normalized
                    : Vector3.back)).normalized;
        Vector3 offsetInPivot = muzzleOffsetInPivot.sqrMagnitude > 1e-10f
            ? muzzleOffsetInPivot
            : pivot.InverseTransformPoint(muzzle.position);

        Quaternion rotation = Quaternion.Euler(pitchDegrees, yawDegrees, 0f);
        Vector3 muzzleInParent = pivot.localPosition + rotation * offsetInPivot;
        worldMuzzlePosition = pivot.parent.TransformPoint(muzzleInParent);
        worldMuzzleDirection = pivot.parent.TransformDirection(rotation * axisInPivot).normalized;
    }

    /// <summary>当前 Muzzle 实际瞄准轴的世界方向。</summary>
    public Vector3 GetCurrentAimDirection()
    {
        if (muzzle == null) return Vector3.zero;

        Vector3 axis = muzzleLocalAimAxis.sqrMagnitude > 1e-8f
            ? muzzleLocalAimAxis.normalized
            : Vector3.back;
        return muzzle.TransformDirection(axis);
    }

    private void CaptureRig()
    {
        if (pivot == null && autoResolveByName)
            pivot = FindDescendant(transform, "Pivot");
        if (muzzle == null && autoResolveByName)
            muzzle = FindDescendant(transform, "Muzzle");

        if (pivot == null || muzzle == null)
        {
            WarnOnce(ref warnedMissingReferences,
                "缺少 Pivot 或 Muzzle 引用：瞄准 API 不可用。");
            return;
        }

        if (pivot.parent == null)
        {
            WarnOnce(ref warnedMissingReferences,
                "Pivot 没有父节点：无法建立偏航 / 俯仰参考系。");
            return;
        }

        Vector3 aimAxis = muzzleLocalAimAxis.sqrMagnitude > 1e-8f
            ? muzzleLocalAimAxis.normalized
            : Vector3.back;
        // 该项在 Pivot 相对其父级的初始标定系中保持不变：
        // Pivot 自身的旋转不会改变“Muzzle 方向相对 Pivot”的局部关系。
        Vector3 forwardInPivot = pivot.InverseTransformDirection(
            muzzle.TransformDirection(aimAxis)).normalized;
        muzzleAimAxisInPivot = forwardInPivot;
        muzzleOffsetInPivot = pivot.InverseTransformPoint(muzzle.position);

        baseMuzzlePitchDegrees = Mathf.Asin(Mathf.Clamp(forwardInPivot.y, -1f, 1f)) * Mathf.Rad2Deg;
        baseMuzzleYawDegrees = Mathf.Atan2(-forwardInPivot.x, -forwardInPivot.z) * Mathf.Rad2Deg;

        // 当前模型应只包含固定 Pitch 偏置（x≈0）。如果以后换成同时带横向偏置的 RIG，
        // 两轴闭式解不再充分，需要升级为通用二自由度迭代器。
        if (Mathf.Abs(forwardInPivot.x) > 1e-3f)
        {
            WarnOnce(ref warnedUnsupportedAxis,
                "Muzzle 瞄准轴相对 Pivot 存在横向偏置：当前两轴闭式解只支持 YZ 平面内的固定偏置。");
        }

        Vector3 localEuler = pivot.localEulerAngles;
        currentPitch = ClampPitch(NormalizeAngle(localEuler.x));
        currentYaw = ClampYaw(NormalizeAngle(localEuler.y));

        if (Mathf.Abs(NormalizeAngle(localEuler.z)) > 0.01f)
        {
            WarnOnce(ref warnedUnsupportedAxis,
                "Pivot 初始 Local Roll 不为 0：瞄准组件会把 Roll 清零。");
        }

        ApplyCurrentAngles();
        InvalidatePoseAimCaches();
        ready = true;
    }

    private void InvalidatePoseAimCaches()
    {
        loweredPoseAim.Valid = false;
        raisedPoseAim.Valid = false;
        levelPoseAim.Valid = false;
    }

    private void ApplyCurrentAngles()
    {
        if (pivot == null) return;
        pivot.localRotation = Quaternion.Euler(currentPitch, currentYaw, 0f);
    }

    private float ClampYaw(float value)
        => Mathf.Clamp(NormalizeAngle(value), minYaw, maxYaw);

    private float ClampPitch(float value)
        => Mathf.Clamp(value, minPitch, maxPitch);

    private static float NormalizeAngle(float angle)
        => Mathf.DeltaAngle(0f, angle);

    #endregion

    #region 警告、Gizmos 与校验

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

    private void WarnOnce(ref bool warned, string message)
    {
        if (!logWarnings || warned) return;
        warned = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(FixedDefenseAimRig)}]「{name}」{message}", this);
    }

    private void OnDrawGizmos()
    {
        if (!drawAimRay || muzzle == null) return;

        Vector3 origin = muzzle.position;
        Vector3 direction = GetCurrentAimDirection();
        if (direction.sqrMagnitude <= 1e-8f) return;

        Vector3 end = origin + direction * Mathf.Max(0.1f, aimRayLength);
        Gizmos.color = new Color(1f, 0.35f, 0.05f, 1f);
        Gizmos.DrawLine(origin, end);
        Gizmos.DrawSphere(origin, 0.04f);
        Gizmos.DrawWireSphere(end, 0.08f);
    }

    private void OnValidate()
    {
        minYaw = Mathf.Clamp(minYaw, -180f, 180f);
        maxYaw = Mathf.Clamp(maxYaw, -180f, 180f);
        minPitch = Mathf.Clamp(minPitch, -89.5f, 89.5f);
        maxPitch = Mathf.Clamp(maxPitch, -89.5f, 89.5f);
        if (maxPitch < minPitch) maxPitch = minPitch;
        if (maxYaw < minYaw) maxYaw = minYaw;

        yawDegreesPerSecond = Mathf.Max(0f, yawDegreesPerSecond);
        pitchDegreesPerSecond = Mathf.Max(0f, pitchDegreesPerSecond);
        readyUnreadyAimSpeedMultiplier = Mathf.Max(0f, readyUnreadyAimSpeedMultiplier);
        muzzlePositionSolveIterations = Mathf.Clamp(muzzlePositionSolveIterations, 1, 8);
        aimRayLength = Mathf.Max(0.1f, aimRayLength);
        fireAngleToleranceDegrees = Mathf.Max(0f, fireAngleToleranceDegrees);
        if (muzzleLocalAimAxis.sqrMagnitude <= 1e-8f)
            muzzleLocalAimAxis = Vector3.back;
        InvalidatePoseAimCaches();
    }

    #endregion
}
