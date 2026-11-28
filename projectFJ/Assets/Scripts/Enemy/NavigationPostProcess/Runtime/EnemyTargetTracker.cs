using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// 末端目标追踪：为 Direct Path 生成另一种 SteeringVelocity。
/// <para>
/// 进入和维持条件只依赖 Path 当前目标的位置、高度差、Direct 格链通行性和物理视线。追踪期间水平方向
/// 直接朝目标，并额外输出独立的水平朝向意图；垂直方向由前方地面坡度前馈和根高度向当前支撑面
/// 闭合共同决定。追踪不选择目标、不修改 Path、
/// 不处理避障偏移，也不直接写代理速度。
/// </para>
/// </summary>
public static class EnemyTargetTracker
{
    /// <summary>
    /// 尝试更新追踪并输出 SteeringVelocity。返回 false 时调用方应回退到流场消费。
    /// 追踪状态保存在 NavigationState 中，格链通行性与物理视线按配置间隔刷新；
    /// <paramref name="pathScratch"/> 必须由调用方跨帧复用，本函数不分配持久路径对象。
    /// </summary>
    public static bool TryEvaluate(
        EnemyProxy proxy,
        in EnemyAIPath path,
        int currentCellId,
        List<int> pathScratch,
        FlowFieldService flowFields,
        ArenaHeightfield heightfield,
        EnemyNavigationSettings settings,
        float currentTime,
        ref EnemyNavigationState state,
        out Vector3 steeringVelocity,
        out Vector3 facingDirection)
    {
        steeringVelocity = Vector3.zero;
        facingDirection = Vector3.zero;
        if (proxy == null || flowFields == null || heightfield == null ||
            settings == null || pathScratch == null || !heightfield.IsReady ||
            !path.HasValue || path.HasEdge)
        {
            state.ExitTracking();
            return false;
        }

        int targetIndex = path.TargetIndex;
        if (currentCellId < 0 ||
            !flowFields.IsDirectlyReachable(
                targetIndex,
                proxy.BodyType,
                currentCellId))
        {
            state.ExitTracking();
            return false;
        }

        if (state.TrackingTargetIndex != targetIndex)
        {
            state.IsTracking = false;
            state.TrackingHasEntered = false;
            state.TrackingTargetIndex = targetIndex;
            state.TrackingSightClear = false;
            state.TrackingNextSightCheckTime = 0f;
        }

        if (!TryGetTargetDetails(
                flowFields, targetIndex, proxy.BodyType,
                out Vector3 targetPosition,
                out Transform targetTransform,
                out string targetId))
        {
            state.ExitTracking();
            return false;
        }

        Vector3 toTarget = targetPosition - proxy.WorldPosition;
        Vector3 planar = new Vector3(toTarget.x, 0f, toTarget.z);
        float planarDistance = planar.magnitude;
        if (planarDistance > 1e-5f)
            facingDirection = planar / planarDistance;
        float heightDifference = Mathf.Abs(toTarget.y);

        float distanceLimit = state.TrackingHasEntered
            ? settings.trackingExitDistance
            : settings.trackingEnterDistance;
        if (planarDistance > distanceLimit ||
            heightDifference > settings.trackingMaxHeightDifference)
        {
            state.ExitTracking();
            return false;
        }

        if (currentTime >= state.TrackingNextSightCheckTime)
        {
            bool pathTraversable =
                flowFields.TryBuildFieldPath(
                    targetId,
                    proxy.BodyType,
                    FlowFieldKind.Direct,
                    currentCellId,
                    pathScratch) &&
                flowFields.TryGetTargetDefinition(
                    targetId,
                    proxy.BodyType,
                    out FlowFieldTargetDefinition targetDefinition) &&
                EnemyNavigationGeometry.TryHasTraversablePath(
                    pathScratch,
                    proxy.BodyType,
                    heightfield,
                    targetDefinition.useFallHops,
                    targetDefinition.useFallHops
                        ? Mathf.Max(
                            1,
                            Mathf.RoundToInt(
                                targetDefinition.fallHopMaxDistance /
                                heightfield.CellSpacing))
                        : 1,
                    targetDefinition.fallHopNeedsDrop,
                    targetDefinition.fallHopNeedsDrop
                        ? Mathf.Max(
                            1,
                            Mathf.RoundToInt(
                                targetDefinition.fallHopMinDropHeight /
                                heightfield.HeightStep))
                        : 0);
            state.TrackingSightClear =
                pathTraversable &&
                EnemyNavigationGeometry.TryHasLineOfSight(
                    proxy.WorldPosition,
                    targetPosition,
                    targetTransform,
                    settings.trackingSightHeight,
                    settings.trackingSightClearance,
                    settings.trackingObstacleLayers);
            state.TrackingNextSightCheckTime =
                currentTime + settings.trackingSightRefreshSeconds;
            if (!state.TrackingSightClear)
                state.IsTracking = false;
        }

        if (!state.TrackingSightClear)
            return false;

        state.EnterTracking(targetIndex);
        state.HasVerticalSupport = true;
        state.VerticalFallActive = false;
        bool moving = planarDistance > settings.trackingStopDistance;
        Vector3 horizontalDirection = Vector3.zero;
        float horizontalSpeed = 0f;
        float groundSlope = 0f;
        float currentGroundY;
        if (moving)
        {
            horizontalDirection =
                planar / Mathf.Max(planarDistance, 1e-5f);
            if (!EnemyNavigationGeometry.TryGetGroundSlope(
                    proxy.WorldPosition,
                    horizontalDirection,
                    heightfield,
                    settings.trackingGroundProbeDistance,
                    settings.trackingGroundSearchHeight,
                    out groundSlope,
                    out currentGroundY))
            {
                state.ExitTracking();
                state.HasVerticalSupport = false;
                return false;
            }
            horizontalSpeed = settings.maxSpeed;
        }
        else
        {
            currentGroundY = heightfield.SampleHeight(
                proxy.WorldPosition.x,
                proxy.WorldPosition.y + settings.trackingGroundSearchHeight,
                proxy.WorldPosition.z);
            if (float.IsNaN(currentGroundY))
            {
                state.ExitTracking();
                state.HasVerticalSupport = false;
                return false;
            }
        }

        float maxSlopeTangent = Mathf.Tan(
            settings.trackingMaxGroundSlopeDegrees * Mathf.Deg2Rad);
        float clampedSlope = Mathf.Clamp(
            groundSlope, -maxSlopeTangent, maxSlopeTangent);
        float slopeVerticalSpeed = horizontalSpeed * clampedSlope;
        float supportTargetY =
            currentGroundY + settings.flowRootHeightOffset;
        float heightError = supportTargetY - proxy.WorldPosition.y;
        float supportVerticalSpeed =
            Mathf.Abs(heightError) <= settings.trackingGroundingHeightEpsilon
                ? 0f
                : heightError * settings.trackingGroundingResponseGain;
        float verticalSpeed = Mathf.Clamp(
            slopeVerticalSpeed + supportVerticalSpeed,
            -settings.maxVerticalSpeed,
            settings.maxVerticalSpeed);

        steeringVelocity = new Vector3(
            horizontalDirection.x * horizontalSpeed,
            verticalSpeed,
            horizontalDirection.z * horizontalSpeed);
        return true;
    }

    public static bool TryGetTargetPosition(
        FlowFieldService flowFields,
        int targetIndex,
        int bodyType,
        out Vector3 position)
    {
        return TryGetTargetDetails(
            flowFields,
            targetIndex,
            bodyType,
            out position,
            out _,
            out _);
    }

    private static bool TryGetTargetDetails(
        FlowFieldService flowFields,
        int targetIndex,
        int bodyType,
        out Vector3 position,
        out Transform targetTransform,
        out string targetId)
    {
        position = default;
        targetTransform = null;
        targetId = null;
        if (!flowFields.TryGetTargetInfo(
                targetIndex, out FlowFieldTargetInfo target))
            return false;

        targetId = target.TargetId;
        if (target.TargetSource != null)
        {
            targetTransform = target.TargetSource.TargetTransform;
            if (targetTransform == null) return false;
            position = target.TargetSource.TargetPosition;
            return IsFinite(position);
        }

        if (!flowFields.TryGetTargetDefinition(
                target.TargetId, bodyType,
                out FlowFieldTargetDefinition definition))
            return false;

        targetTransform = definition.ResolveTargetTransform();
        if (targetTransform == null) return false;
        position = targetTransform.position;
        return IsFinite(position);
    }

    private static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
               !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
               !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }
}
