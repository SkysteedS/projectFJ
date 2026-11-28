using UnityEngine;

/// <summary>
/// 导航速度的唯一合成与写入入口。
/// <para>
/// 流场消费与目标追踪每帧提供 SteeringVelocity；漏斗低频保存世界前视方向；
/// 避障层低频保存普通模式偏移或追踪模式绝对水平解。本类负责按固定顺序合成，
/// 执行最大速度、加速度和方向变化约束，最后写入 <see cref="EnemyProxy.DesiredVelocity"/>。
/// </para>
/// <para>
/// 这里不实现漏斗或避障求解，只固定所有已保存输入的汇合点。
/// </para>
/// </summary>
public static class EnemyVelocityComposer
{
    /// <summary>返回尚未叠加避障结果的每帧水平期望速度；垂直分量保持原样。</summary>
    public static Vector3 ResolvePreAvoidanceVelocity(
        in EnemyNavigationState state,
        Vector3 steeringVelocity,
        float currentTime,
        EnemyNavigationSettings settings)
    {
        if (!IsFinite(steeringVelocity))
            steeringVelocity = Vector3.zero;
        return ApplyFunnelDirection(
            in state, steeringVelocity, currentTime, settings);
    }

    /// <summary>
    /// 合成当前 SteeringVelocity 与有效期内的避障结果。普通模式叠加偏移，
    /// 追踪模式使用绝对水平解；没有转向意图时不单独使用避障结果推动单位。
    /// </summary>
    public static Vector3 Compose(
        in EnemyNavigationState state,
        Vector3 steeringVelocity,
        float currentTime,
        EnemyNavigationSettings settings)
    {
        if (!IsFinite(steeringVelocity))
            steeringVelocity = Vector3.zero;

        Vector3 composed =
            ApplyFunnelDirection(
                in state, steeringVelocity, currentTime, settings);
        Vector3 steeringPlanar =
            new Vector3(composed.x, 0f, composed.z);
        bool hasValidAvoidance =
            state.Avoidance.HasSolution &&
            currentTime <= state.Avoidance.ValidUntilTime;
        if (!hasValidAvoidance ||
            steeringPlanar.sqrMagnitude <= 1e-8f)
            return composed;

        if (state.Avoidance.UseSolvedPlanarVelocity)
        {
            Vector3 solved = new Vector3(
                state.Avoidance.SolvedPlanarVelocity.x,
                composed.y,
                state.Avoidance.SolvedPlanarVelocity.z);
            solved = ClampToPrimaryBoundary(in state, solved);
            return Vector3.Lerp(
                composed,
                solved,
                Mathf.Clamp01(state.AvoidanceStrength));
        }

        Vector3 offset = state.Avoidance.VelocityOffset;
        offset.y = 0f;
        if (!IsFinite(offset))
            return composed;
        if (!IsOffsetDirectionCompatible(
                in state,
                steeringPlanar,
                settings))
            return composed;

        Vector3 withAvoidance = composed + offset;
        if (!IsFinite(withAvoidance))
            withAvoidance = composed;
        if (IsReversed(
                composed,
                withAvoidance,
                settings.avoidanceBackwardTolerance))
            withAvoidance = composed;
        withAvoidance = ClampToPrimaryBoundary(
            in state, withAvoidance);
        return Vector3.Lerp(
            composed,
            withAvoidance,
            Mathf.Clamp01(state.AvoidanceStrength));
    }

    /// <summary>
    /// 低频偏移只在期望方向没有明显换向时有效。多格 fall-hop 跨格后，上一条 Held
    /// 结果的负期望速度不能再套到新流场方向上。
    /// </summary>
    private static bool IsOffsetDirectionCompatible(
        in EnemyNavigationState state,
        Vector3 currentPlanar,
        EnemyNavigationSettings settings)
    {
        Vector3 sourcePlanar =
            state.Avoidance.SourcePreferredVelocity;
        sourcePlanar.y = 0f;
        if (sourcePlanar.sqrMagnitude <= 1e-8f)
            return true;

        float currentLength = currentPlanar.magnitude;
        float sourceLength = sourcePlanar.magnitude;
        if (currentLength <= 1e-5f || sourceLength <= 1e-5f)
            return false;

        float alignment = Vector3.Dot(
            currentPlanar, sourcePlanar) /
            (currentLength * sourceLength);
        return alignment >=
               Mathf.Clamp01(
                   settings.avoidanceOffsetDirectionThreshold);
    }

    /// <summary>普通模式不允许低频偏移把当前消费方向整体反推。</summary>
    private static bool IsReversed(
        Vector3 currentPlanar,
        Vector3 candidatePlanar,
        float tolerance)
    {
        float currentLength = currentPlanar.magnitude;
        float candidateLength = candidatePlanar.magnitude;
        if (currentLength <= 1e-5f ||
            candidateLength <= 1e-5f)
            return false;

        float alignment = Vector3.Dot(
            currentPlanar, candidatePlanar) /
            (currentLength * candidateLength);
        return alignment < -Mathf.Clamp01(tolerance);
    }

    private static Vector3 ClampToPrimaryBoundary(
        in EnemyNavigationState state,
        Vector3 velocity)
    {
        if (!state.Avoidance.HasPrimaryBoundary)
            return velocity;

        Vector3 normal = state.Avoidance.PrimaryBoundaryNormal;
        normal.y = 0f;
        if (normal.sqrMagnitude <= 1e-8f)
            return velocity;
        normal.Normalize();

        Vector3 planar = new Vector3(velocity.x, 0f, velocity.z);
        float inwardSpeed = Vector3.Dot(planar, normal);
        float minimum = state.Avoidance.PrimaryBoundaryMinDot;
        if (inwardSpeed >= minimum)
            return velocity;

        planar += normal * (minimum - inwardSpeed);
        return new Vector3(planar.x, velocity.y, planar.z);
    }

    /// <summary>
    /// 漏斗只修正流场 SteeringVelocity 的水平方向，保留垂直分量与速度大小。
    /// 追踪期间不应用保存的漏斗结果。
    /// </summary>
    private static Vector3 ApplyFunnelDirection(
        in EnemyNavigationState state,
        Vector3 steeringVelocity,
        float currentTime,
        EnemyNavigationSettings settings)
    {
        if (state.IsTracking ||
            !state.Funnel.HasSolution ||
            currentTime > state.Funnel.ValidUntilTime)
            return steeringVelocity;

        Vector3 planar = new Vector3(
            steeringVelocity.x, 0f, steeringVelocity.z);
        if (planar.sqrMagnitude <= 1e-8f)
            return steeringVelocity;

        Vector3 preferred = state.Funnel.AppliedWorldDirection;
        preferred.y = 0f;
        if (preferred.sqrMagnitude <= 1e-8f)
            return steeringVelocity;
        preferred.Normalize();

        float maxCorrection = settings != null
            ? settings.funnelMaxCorrectionDegrees
            : 60f;
        float correctionDegrees = Vector3.SignedAngle(
            planar, preferred, Vector3.up);
        correctionDegrees = Mathf.Clamp(
            correctionDegrees, -maxCorrection, maxCorrection);
        planar = Quaternion.Euler(0f, correctionDegrees, 0f) * planar;
        return new Vector3(
            planar.x, steeringVelocity.y, planar.z);
    }

    /// <summary>合成、限速、平滑并写入代理；这是导航运动速度的唯一写点。</summary>
    public static void ComposeAndWrite(
        EnemyProxy proxy,
        ref EnemyNavigationState state,
        Vector3 steeringVelocity,
        float currentTime,
        float deltaTime,
        EnemyNavigationSettings settings)
    {
        if (proxy == null || settings == null || deltaTime <= 0f)
            return;

        if (!IsFinite(steeringVelocity))
            steeringVelocity = Vector3.zero;
        state.LastSteeringVelocity = steeringVelocity;
        EnemyFunnelProcessor.AdvanceAppliedDirection(
            ref state, deltaTime, settings);

        Vector3 targetVelocity = Compose(
            in state, steeringVelocity, currentTime, settings);
        float maxSpeed = Mathf.Max(0f, settings.maxSpeed);
        float physicalMaxSpeed =
            maxSpeed *
            Mathf.Clamp(
                settings.avoidanceSameDirectionSpeedMultiplier,
                1f,
                1.3f);
        Vector3 targetPlanar =
            new Vector3(targetVelocity.x, 0f, targetVelocity.z);
        if (targetPlanar.sqrMagnitude >
            physicalMaxSpeed * physicalMaxSpeed)
        {
            targetPlanar =
                targetPlanar.normalized * physicalMaxSpeed;
        }
        float targetVertical = Mathf.Clamp(
            targetVelocity.y,
            -Mathf.Max(settings.maxVerticalSpeed, settings.fallTerminalSpeed),
            settings.maxVerticalSpeed);

        Vector3 current = state.SmoothedVelocity;
        if (!IsFinite(current))
            current = Vector3.zero;
        Vector3 currentPlanar =
            new Vector3(current.x, 0f, current.z);

        float currentSpeed = currentPlanar.magnitude;
        float targetSpeed = targetPlanar.magnitude;
        float speedDelta = targetSpeed >= currentSpeed
            ? settings.acceleration * deltaTime
            : settings.deceleration * deltaTime;
        float nextSpeed = Mathf.MoveTowards(
            currentSpeed, targetSpeed, Mathf.Max(0f, speedDelta));

        Vector3 currentDirection = currentSpeed > 1e-5f
            ? currentPlanar * (1f / currentSpeed)
            : Vector3.zero;
        Vector3 targetDirection = targetSpeed > 1e-5f
            ? targetPlanar * (1f / targetSpeed)
            : Vector3.zero;

        Vector3 nextDirection = currentDirection;
        if (targetSpeed > 1e-5f)
        {
            if (currentSpeed <= 1e-5f)
            {
                nextDirection = targetDirection;
            }
            else
            {
                float referenceSpeed = Mathf.Max(
                    1e-3f, Mathf.Max(currentSpeed, nextSpeed));
                float maxRadians = settings.velocityDirectionAcceleration *
                                   deltaTime / referenceSpeed;
                nextDirection = Vector3.RotateTowards(
                    currentDirection,
                    targetDirection,
                    Mathf.Max(0f, maxRadians),
                    0f);
            }
        }

        Vector3 nextPlanar = nextDirection * nextSpeed;
        float nextVertical = Mathf.MoveTowards(
            current.y,
            targetVertical,
            Mathf.Max(0f, settings.verticalAcceleration * deltaTime));

        Vector3 next = new Vector3(
            nextPlanar.x, nextVertical, nextPlanar.z);

        float epsilon = settings.velocityEpsilon;
        if (nextPlanar.sqrMagnitude <= epsilon * epsilon)
            next.x = next.z = 0f;
        if (Mathf.Abs(next.y) <= epsilon)
            next.y = 0f;
        if (next.sqrMagnitude <= epsilon * epsilon)
            next = Vector3.zero;

        state.SmoothedVelocity = next;
        float finalPlanarSpeed =
            new Vector3(next.x, 0f, next.z).magnitude;
        state.AnimationSpeedScale =
            finalPlanarSpeed > maxSpeed &&
            finalPlanarSpeed > 1e-5f &&
            maxSpeed > 1e-5f
                ? maxSpeed / finalPlanarSpeed
                : 1f;
        proxy.SetDesiredVelocity(next);
    }

    private static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
               !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
               !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }
}
