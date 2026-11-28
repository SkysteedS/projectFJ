using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>Burst 求解使用的单个动态邻居快照。</summary>
public struct EnemyAvoidanceNeighbor
{
    public float2 Position;
    public float2 Velocity;
    public float2 PreferredVelocity;
    public float Radius;
    public float Height;
    public float DistanceSquared;
    public float TargetDistance;
    public float PathProgress;
    public int PathRouteKey;
    public bool HasPathPriority;
    public bool InTrackingRange;
    public int UnitId;
}

/// <summary>一条二维速度半平面约束：<c>dot(Normal, v) >= MinDot</c>。</summary>
public struct EnemyAvoidanceHalfPlane
{
    public float2 Normal;
    public float MinDot;
    public bool IsBoundary;
}

/// <summary>单个单位的一次 Burst ORCA 求解输入。</summary>
public struct EnemyAvoidanceInput
{
    public float2 Position;
    public float2 Velocity;
    public float2 PreferredVelocity;
    public float Radius;
    public float Height;
    public float MaxSpeed;
    public float TimeHorizon;
    public float TargetDistance;
    public float PriorityMinimumShare;
    public float PriorityDistanceEpsilon;
    public float MinimumSolvedSpeed;
    public float BackwardTolerance;
    public float BoundaryHoldForwardRatio;
    public float SameDirectionSpeedMultiplier;
    public float PathProgress;
    public int PathRouteKey;
    public int UnitId;
    public bool HasPathPriority;
    public bool UseBestEffortRecovery;
    public float RecoverySide;
    public bool InTrackingRange;
    public bool UsePreferredCloseness;
    public int NeighborStart;
    public int NeighborCount;
    public int BoundaryStart;
    public int BoundaryCount;
    public float2 PrimaryBoundaryNormal;
    public float PrimaryBoundaryMinDot;
    public bool HasPrimaryBoundary;
}

/// <summary>Burst 求解结果；Vertical 分量不参与避障。</summary>
public struct EnemyAvoidanceResult
{
    public float2 Velocity;
    public int NeighborCount;
    public int BoundaryCount;
    public int ConflictLevel;
    public float2 PrimaryBoundaryNormal;
    public float PrimaryBoundaryMinDot;
    public bool HasPrimaryBoundary;
    public bool UsePreferredCloseness;
}

/// <summary>
/// 二维 ORCA 半平面求解器。动态邻居与高度场边界都写成半平面，最终和速度圆一起求解。
/// 连续阻塞后可以切到静态边界仍为硬约束、动态邻居改为软代价的最佳努力解。
/// </summary>
public static class EnemyAvoidanceSolver
{
    public const int ConflictOpen = 0;
    public const int ConflictAdjusted = 1;
    public const int ConflictBlocked = 2;
    public const int ConflictHeld = 3;
    public const int ConflictRecovered = 4;

    private const float SolveEpsilon = 1e-4f;
    private const float OverlapTimeStep = 0.02f;

    [BurstCompile]
    public struct SolveJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<EnemyAvoidanceInput> Inputs;
        [ReadOnly] public NativeArray<EnemyAvoidanceNeighbor> Neighbors;
        [ReadOnly] public NativeArray<EnemyAvoidanceHalfPlane> Boundaries;
        [WriteOnly] public NativeArray<EnemyAvoidanceResult> Results;

        public void Execute(int index)
        {
            EnemyAvoidanceInput input = Inputs[index];
            var constraints = new FixedList512Bytes<EnemyAvoidanceHalfPlane>();

            int neighborEnd = input.NeighborStart + input.NeighborCount;
            for (int i = input.NeighborStart; i < neighborEnd; i++)
                AddOrcaConstraint(
                    in input, Neighbors[i], ref constraints);

            int boundaryEnd = input.BoundaryStart + input.BoundaryCount;
            for (int i = input.BoundaryStart; i < boundaryEnd; i++)
            {
                EnemyAvoidanceHalfPlane boundary = Boundaries[i];
                boundary.IsBoundary = true;
                constraints.Add(boundary);
            }

            bool preferredBlockedByBoundary = false;
            for (int i = input.BoundaryStart; i < boundaryEnd; i++)
            {
                EnemyAvoidanceHalfPlane boundary = Boundaries[i];
                if (math.dot(
                        boundary.Normal,
                        input.PreferredVelocity) <
                    boundary.MinDot - SolveEpsilon)
                {
                    preferredBlockedByBoundary = true;
                    break;
                }
            }

            int conflict;
            float2 solved = SolveVelocity(
                input.PreferredVelocity,
                input.MaxSpeed,
                input.UsePreferredCloseness,
                input.BackwardTolerance,
                input.BoundaryHoldForwardRatio,
                input.SameDirectionSpeedMultiplier,
                preferredBlockedByBoundary,
                constraints,
                out conflict);
            float minimumSolvedSpeedSquared =
                input.MinimumSolvedSpeed * input.MinimumSolvedSpeed;
            if (math.lengthsq(solved) < minimumSolvedSpeedSquared)
            {
                solved = float2.zero;
                if (conflict == ConflictOpen ||
                    conflict == ConflictAdjusted)
                    conflict = ConflictHeld;
            }

            bool needsRecovery =
                input.UseBestEffortRecovery &&
                (conflict == ConflictBlocked ||
                 conflict == ConflictHeld ||
                 math.lengthsq(solved) < minimumSolvedSpeedSquared);
            if (needsRecovery)
            {
                float2 recovered = SolveBestEffort(
                    in input,
                    constraints,
                    out bool recoveredByBoundary);
                if (math.lengthsq(recovered) >= minimumSolvedSpeedSquared)
                {
                    solved = recovered;
                    conflict = ConflictRecovered;
                }
                else
                {
                    solved = float2.zero;
                    conflict = recoveredByBoundary
                        ? ConflictHeld
                        : ConflictBlocked;
                }
            }

            Results[index] = new EnemyAvoidanceResult
            {
                Velocity = solved,
                NeighborCount = input.NeighborCount,
                BoundaryCount = input.BoundaryCount,
                ConflictLevel = conflict,
                PrimaryBoundaryNormal = input.PrimaryBoundaryNormal,
                PrimaryBoundaryMinDot = input.PrimaryBoundaryMinDot,
                HasPrimaryBoundary = input.HasPrimaryBoundary,
                UsePreferredCloseness = input.UsePreferredCloseness,
            };
        }
    }

    private static void AddOrcaConstraint(
        in EnemyAvoidanceInput self,
        in EnemyAvoidanceNeighbor other,
        ref FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints)
    {
        float2 relativePosition = other.Position - self.Position;
        float2 relativeVelocity = self.Velocity - other.Velocity;
        float distanceSquared = math.lengthsq(relativePosition);
        float combinedRadius = self.Radius + other.Radius;
        float combinedRadiusSquared = combinedRadius * combinedRadius;
        float responsibility = ResolveResponsibility(
            in self, in other, distanceSquared);
        float invTimeHorizon = 1f / math.max(self.TimeHorizon, SolveEpsilon);

        float2 lineDirection;
        float2 u;
        if (distanceSquared > combinedRadiusSquared)
        {
            float2 w = relativeVelocity - invTimeHorizon * relativePosition;
            float wLengthSquared = math.lengthsq(w);
            float dotWRelative = math.dot(w, relativePosition);
            if (dotWRelative < 0f &&
                dotWRelative * dotWRelative >
                combinedRadiusSquared * wLengthSquared)
            {
                float wLength = math.sqrt(math.max(wLengthSquared, 1e-12f));
                float2 unitW = w / wLength;
                lineDirection = new float2(unitW.y, -unitW.x);
                u = (combinedRadius * invTimeHorizon - wLength) * unitW;
            }
            else
            {
                float leg = math.sqrt(math.max(
                    distanceSquared - combinedRadiusSquared, 0f));
                if (relativePosition.x * w.y -
                    relativePosition.y * w.x > 0f)
                {
                    lineDirection = new float2(
                        relativePosition.x * leg -
                        relativePosition.y * combinedRadius,
                        relativePosition.x * combinedRadius +
                        relativePosition.y * leg) /
                        math.max(distanceSquared, 1e-12f);
                }
                else
                {
                    lineDirection = -new float2(
                        relativePosition.x * leg +
                        relativePosition.y * combinedRadius,
                        -relativePosition.x * combinedRadius +
                        relativePosition.y * leg) /
                        math.max(distanceSquared, 1e-12f);
                }

                float dotRelativeLine =
                    math.dot(relativeVelocity, lineDirection);
                u = dotRelativeLine * lineDirection - relativeVelocity;
            }
        }
        else
        {
            float invTimeStep = 1f / OverlapTimeStep;
            float2 w = relativeVelocity - invTimeStep * relativePosition;
            float wLength = math.length(w);
            if (wLength <= 1e-6f)
            {
                float2 fallback = math.normalizesafe(
                    -relativePosition, new float2(0f, 1f));
                AddHalfPlane(
                    new float2(-fallback.y, fallback.x),
                    math.dot(new float2(-fallback.y, fallback.x),
                             self.Velocity),
                    ref constraints);
                return;
            }

            float2 unitW = w / wLength;
            lineDirection = new float2(unitW.y, -unitW.x);
            float separationCorrection =
                combinedRadius * invTimeStep - wLength;
            separationCorrection = math.clamp(
                separationCorrection,
                -self.MaxSpeed,
                self.MaxSpeed);
            u = separationCorrection * unitW;
        }

        float directionLengthSquared = math.lengthsq(lineDirection);
        if (directionLengthSquared <= 1e-10f ||
            !math.all(math.isfinite(lineDirection)))
            return;
        lineDirection /= math.sqrt(directionLengthSquared);

        float2 point = self.Velocity + responsibility * u;
        float2 normal = new float2(-lineDirection.y, lineDirection.x);
        AddHalfPlane(normal, math.dot(normal, point), ref constraints);
    }

    private static float ResolveResponsibility(
        in EnemyAvoidanceInput self,
        in EnemyAvoidanceNeighbor other,
        float distanceSquared)
    {
        float responsibility;
        bool sameRouteDirection = HasSameRoutePriority(in self, in other);
        if (self.InTrackingRange != other.InTrackingRange)
        {
            responsibility = self.InTrackingRange ? 0f : 1f;
        }
        else if (sameRouteDirection)
        {
            if (math.abs(self.PathProgress - other.PathProgress) <=
                self.PriorityDistanceEpsilon)
            {
                // 完全并列时用稳定身份打破对称，保证总有一个队首。
                responsibility = self.UnitId < other.UnitId ? 0f : 1f;
            }
            else
            {
                // PathProgress 越小，说明离当前路线终点越近；前车不向后车让行。
                responsibility = self.PathProgress < other.PathProgress
                    ? 0f
                    : 1f;
            }
        }
        else
        {
            bool selfHasTarget =
                math.isfinite(self.TargetDistance) &&
                self.TargetDistance >= 0f;
            bool otherHasTarget =
                math.isfinite(other.TargetDistance) &&
                other.TargetDistance >= 0f;
            if (!selfHasTarget && !otherHasTarget)
            {
                responsibility = 0.5f;
            }
            else if (!selfHasTarget)
            {
                responsibility = 1f;
            }
            else if (!otherHasTarget)
            {
                responsibility = 0f;
            }
            else
            {
                float selfDistance = math.max(
                    self.PriorityDistanceEpsilon,
                    self.TargetDistance);
                float otherDistance = math.max(
                    self.PriorityDistanceEpsilon,
                    other.TargetDistance);
                responsibility =
                    selfDistance / (selfDistance + otherDistance);
            }
        }

        float combinedRadius = self.Radius + other.Radius;
        bool emergencyOverlap =
            distanceSquared <=
            combinedRadius * combinedRadius;
        if (!emergencyOverlap)
            return math.saturate(responsibility);
        if (sameRouteDirection)
            return responsibility;

        float minimum = math.clamp(
            self.PriorityMinimumShare, 0f, 0.5f);
        return math.clamp(responsibility, minimum, 1f - minimum);
    }

    private static bool HasSameRoutePriority(
        in EnemyAvoidanceInput self,
        in EnemyAvoidanceNeighbor other)
    {
        if (!self.HasPathPriority ||
            !other.HasPathPriority ||
            self.PathRouteKey != other.PathRouteKey ||
            !math.isfinite(self.PathProgress) ||
            !math.isfinite(other.PathProgress))
            return false;

        float2 selfDirection = math.normalizesafe(
            self.PreferredVelocity, float2.zero);
        float2 otherDirection = math.normalizesafe(
            other.PreferredVelocity, float2.zero);
        return math.lengthsq(selfDirection) > 1e-6f &&
               math.lengthsq(otherDirection) > 1e-6f &&
               math.dot(selfDirection, otherDirection) >= 0.8f;
    }

    private static void AddHalfPlane(
        float2 normal,
        float minDot,
        ref FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints)
    {
        float lengthSquared = math.lengthsq(normal);
        if (lengthSquared <= 1e-10f ||
            !math.all(math.isfinite(normal)) ||
            !math.isfinite(minDot))
            return;
        normal /= math.sqrt(lengthSquared);
        constraints.Add(new EnemyAvoidanceHalfPlane
        {
            Normal = normal,
            MinDot = minDot / math.sqrt(lengthSquared),
            IsBoundary = false,
        });
    }

    private static float2 SolveVelocity(
        float2 preferredVelocity,
        float maxSpeed,
        bool usePreferredCloseness,
        float backwardTolerance,
        float boundaryHoldForwardRatio,
        float sameDirectionSpeedMultiplier,
        bool preferredBlockedByBoundary,
        in FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints,
        out int conflict)
    {
        conflict = ConflictOpen;
        float preferredSpeed = math.length(preferredVelocity);
        float baseMaxSpeed = math.max(0f, maxSpeed);
        float targetSpeed = math.min(preferredSpeed, baseMaxSpeed);
        if (targetSpeed <= SolveEpsilon)
            return float2.zero;

        float2 preferredDirection = preferredVelocity / preferredSpeed;
        float speedMultiplier =
            math.clamp(sameDirectionSpeedMultiplier, 1f, 1.3f);
        float overspeed = baseMaxSpeed * speedMultiplier;
        bool allowOverspeed =
            baseMaxSpeed > SolveEpsilon &&
            preferredSpeed >= baseMaxSpeed * 0.95f;
        float candidateMaxSpeed = allowOverspeed
            ? math.max(targetSpeed, overspeed)
            : targetSpeed;
        bool found = false;
        float2 best = float2.zero;
        float bestSpeedSquared = -1f;
        float bestAlignment = float.NegativeInfinity;
        float bestCloseness = float.PositiveInfinity;

        Consider(
            preferredDirection * candidateMaxSpeed,
            preferredVelocity,
            targetSpeed,
            candidateMaxSpeed,
            constraints,
            usePreferredCloseness,
            math.saturate(backwardTolerance),
            ref found,
            ref best,
            ref bestSpeedSquared,
            ref bestAlignment,
            ref bestCloseness);

        for (int i = 0; i < constraints.Length; i++)
        {
            EnemyAvoidanceHalfPlane plane = constraints[i];
            float2 tangent = new float2(-plane.Normal.y, plane.Normal.x);
            float preferredTangent = math.dot(preferredVelocity, tangent);
            Consider(
                plane.Normal * plane.MinDot + tangent * preferredTangent,
                preferredVelocity,
                targetSpeed,
                candidateMaxSpeed,
                constraints,
                usePreferredCloseness,
                math.saturate(backwardTolerance),
                ref found,
                ref best,
                ref bestSpeedSquared,
                ref bestAlignment,
                ref bestCloseness);

            AddCircleLineIntersections(
                plane,
                targetSpeed,
                preferredVelocity,
                targetSpeed,
                candidateMaxSpeed,
                constraints,
                usePreferredCloseness,
                math.saturate(backwardTolerance),
                ref found,
                ref best,
                ref bestSpeedSquared,
                ref bestAlignment,
                ref bestCloseness);
            AddCircleLineIntersections(
                plane,
                candidateMaxSpeed,
                preferredVelocity,
                targetSpeed,
                candidateMaxSpeed,
                constraints,
                usePreferredCloseness,
                math.saturate(backwardTolerance),
                ref found,
                ref best,
                ref bestSpeedSquared,
                ref bestAlignment,
                ref bestCloseness);

            for (int j = i + 1; j < constraints.Length; j++)
            {
                EnemyAvoidanceHalfPlane other = constraints[j];
                float determinant =
                    plane.Normal.x * other.Normal.y -
                    plane.Normal.y * other.Normal.x;
                if (math.abs(determinant) <= 1e-6f)
                    continue;

                float2 intersection = new float2(
                    (plane.MinDot * other.Normal.y -
                     other.MinDot * plane.Normal.y) / determinant,
                    (other.MinDot * plane.Normal.x -
                     plane.MinDot * other.Normal.x) / determinant);
                Consider(
                    intersection,
                    preferredVelocity,
                    targetSpeed,
                    candidateMaxSpeed,
                    constraints,
                    usePreferredCloseness,
                    math.saturate(backwardTolerance),
                    ref found,
                    ref best,
                    ref bestSpeedSquared,
                    ref bestAlignment,
                    ref bestCloseness);
            }
        }

        Consider(
            float2.zero,
            preferredVelocity,
            targetSpeed,
            candidateMaxSpeed,
            constraints,
            usePreferredCloseness,
            math.saturate(backwardTolerance),
            ref found,
            ref best,
            ref bestSpeedSquared,
            ref bestAlignment,
            ref bestCloseness);

        if (!found)
        {
            conflict = preferredBlockedByBoundary
                ? ConflictHeld
                : ConflictBlocked;
            return float2.zero;
        }

        float bestSpeedSquaredFinal = math.lengthsq(best);
        if (bestSpeedSquaredFinal <= SolveEpsilon * SolveEpsilon)
        {
            conflict = usePreferredCloseness ||
                       preferredBlockedByBoundary
                ? ConflictHeld
                : ConflictBlocked;
            return float2.zero;
        }

        float bestSpeed = math.sqrt(bestSpeedSquaredFinal);
        float forwardAlignment =
            math.dot(best, preferredDirection) /
            math.max(bestSpeed, SolveEpsilon);
        if (!usePreferredCloseness &&
            preferredBlockedByBoundary &&
            forwardAlignment <
            math.saturate(boundaryHoldForwardRatio))
        {
            conflict = ConflictHeld;
            return float2.zero;
        }

        if (bestSpeedSquaredFinal <
            math.lengthsq(preferredVelocity) * 0.96f ||
            math.dot(math.normalizesafe(best),
                     preferredDirection) < 0.985f)
            conflict = ConflictAdjusted;
        return best;
    }

    /// <summary>
    /// ORCA 连续阻塞后的最佳努力解。静态边界仍是硬约束；动态邻居改为
    /// “违反量越小越好”，确保狭窄入口不会把所有人的速度永久压成零。
    /// </summary>
    private static float2 SolveBestEffort(
        in EnemyAvoidanceInput input,
        in FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints,
        out bool blockedByBoundary)
    {
        blockedByBoundary = false;
        float preferredSpeed = math.length(input.PreferredVelocity);
        if (preferredSpeed <= SolveEpsilon)
            return float2.zero;

        float2 preferredDirection =
            input.PreferredVelocity / preferredSpeed;
        float2 preferredSide = new float2(
            -preferredDirection.y,
            preferredDirection.x);
        if (input.RecoverySide < 0f)
            preferredSide = -preferredSide;

        float baseMaxSpeed = math.max(0f, input.MaxSpeed);
        float normalSpeed = math.min(preferredSpeed, baseMaxSpeed);
        float speedMultiplier =
            math.clamp(input.SameDirectionSpeedMultiplier, 1f, 1.3f);
        bool allowOverspeed =
            baseMaxSpeed > SolveEpsilon &&
            preferredSpeed >= baseMaxSpeed * 0.95f;
        float forwardSpeed =
            allowOverspeed
                ? baseMaxSpeed * speedMultiplier
                : normalSpeed;

        float2 best = float2.zero;
        float bestScore = float.NegativeInfinity;
        for (int angleIndex = 0; angleIndex < 9; angleIndex++)
        {
            float angleDegrees = -80f + angleIndex * 20f;
            float radians = math.radians(angleDegrees);
            float cosine = math.cos(radians);
            float sine = math.sin(radians);
            float2 direction = new float2(
                preferredDirection.x * cosine -
                preferredDirection.y * sine,
                preferredDirection.x * sine +
                preferredDirection.y * cosine);
            bool sameDirection = math.dot(direction, preferredDirection) >= 0.985f;
            float candidateMaxSpeed =
                sameDirection
                    ? forwardSpeed
                    : math.max(normalSpeed, 0f);

            for (int speedIndex = 0; speedIndex < 4; speedIndex++)
            {
                float speedScale = 0.35f + speedIndex * 0.2166667f;
                float2 candidate =
                    direction * candidateMaxSpeed * speedScale;
                if (math.lengthsq(candidate) <= SolveEpsilon * SolveEpsilon)
                    continue;

                float boundaryViolation = 0f;
                float dynamicViolation = 0f;
                for (int constraintIndex = 0;
                     constraintIndex < constraints.Length;
                     constraintIndex++)
                {
                    EnemyAvoidanceHalfPlane plane =
                        constraints[constraintIndex];
                    float violation = math.max(
                        0f,
                        plane.MinDot -
                        math.dot(plane.Normal, candidate));
                    if (plane.IsBoundary)
                        boundaryViolation += violation;
                    else
                        dynamicViolation += violation;
                }

                if (boundaryViolation > 1e-3f)
                {
                    blockedByBoundary = true;
                    continue;
                }

                float forward = math.dot(candidate, preferredDirection);
                float side = math.dot(candidate, preferredSide);
                float score =
                    forward -
                    dynamicViolation * 1.25f +
                    side * 0.12f;
                if (score <= bestScore)
                    continue;

                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private static void AddCircleLineIntersections(
        in EnemyAvoidanceHalfPlane plane,
        float radius,
        float2 preferredVelocity,
        float normalSpeedLimit,
        float candidateSpeedLimit,
        in FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints,
        bool usePreferredCloseness,
        float backwardTolerance,
        ref bool found,
        ref float2 best,
        ref float bestSpeedSquared,
        ref float bestAlignment,
        ref float bestCloseness)
    {
        if (radius <= SolveEpsilon)
            return;
        float distance = plane.MinDot;
        float remaining = radius * radius - distance * distance;
        if (remaining < 0f)
            return;

        float2 closest = plane.Normal * distance;
        float2 tangent = new float2(-plane.Normal.y, plane.Normal.x);
        float halfChord = math.sqrt(math.max(remaining, 0f));
        Consider(
            closest + tangent * halfChord,
            preferredVelocity,
            normalSpeedLimit,
            candidateSpeedLimit,
            constraints,
            usePreferredCloseness,
            backwardTolerance,
            ref found,
            ref best,
            ref bestSpeedSquared,
            ref bestAlignment,
            ref bestCloseness);
        Consider(
            closest - tangent * halfChord,
            preferredVelocity,
            normalSpeedLimit,
            candidateSpeedLimit,
            constraints,
            usePreferredCloseness,
            backwardTolerance,
            ref found,
            ref best,
            ref bestSpeedSquared,
            ref bestAlignment,
            ref bestCloseness);
    }

    private static void Consider(
        float2 candidate,
        float2 preferredVelocity,
        float normalSpeedLimit,
        float candidateSpeedLimit,
        in FixedList512Bytes<EnemyAvoidanceHalfPlane> constraints,
        bool usePreferredCloseness,
        float backwardTolerance,
        ref bool found,
        ref float2 best,
        ref float bestSpeedSquared,
        ref float bestAlignment,
        ref float bestCloseness)
    {
        if (!math.all(math.isfinite(candidate)))
            return;

        float candidateSpeedSquared = math.lengthsq(candidate);
        float candidateLimitSquared =
            candidateSpeedLimit * candidateSpeedLimit;
        if (candidateSpeedSquared > candidateLimitSquared)
        {
            if (candidateSpeedSquared <= 1e-12f)
                candidate = float2.zero;
            else
                candidate *= candidateSpeedLimit /
                             math.sqrt(candidateSpeedSquared);
            candidateSpeedSquared = math.lengthsq(candidate);
        }

        float preferredSpeedSquared =
            math.lengthsq(preferredVelocity);
        if (!usePreferredCloseness &&
            candidateSpeedSquared > 1e-10f &&
            preferredSpeedSquared > 1e-10f)
        {
            float forwardAlignment =
                math.dot(candidate, preferredVelocity) /
                math.sqrt(candidateSpeedSquared *
                          preferredSpeedSquared);
            if (forwardAlignment < -backwardTolerance)
                return;
        }

        if (candidateSpeedSquared >
            normalSpeedLimit * normalSpeedLimit + 1e-6f &&
            preferredSpeedSquared > 1e-10f)
        {
            float overspeedAlignment =
                math.dot(candidate, preferredVelocity) /
                math.sqrt(candidateSpeedSquared *
                          preferredSpeedSquared);
            if (overspeedAlignment < 0.985f)
                return;
        }

        for (int i = 0; i < constraints.Length; i++)
        {
            EnemyAvoidanceHalfPlane plane = constraints[i];
            if (math.dot(plane.Normal, candidate) <
                plane.MinDot - SolveEpsilon)
                return;
        }

        float alignment = math.dot(candidate, preferredVelocity);
        float closeness =
            math.lengthsq(candidate - preferredVelocity);
        bool better;
        if (usePreferredCloseness)
        {
            bool betterCloseness =
                closeness < bestCloseness - 1e-6f;
            bool sameCloseness =
                math.abs(closeness - bestCloseness) <= 1e-6f;
            better =
                betterCloseness ||
                (sameCloseness &&
                 candidateSpeedSquared > bestSpeedSquared + 1e-6f);
        }
        else
        {
            bool betterSpeed =
                candidateSpeedSquared > bestSpeedSquared + 1e-6f;
            bool sameSpeed =
                math.abs(candidateSpeedSquared - bestSpeedSquared) <= 1e-6f;
            better =
                betterSpeed ||
                (sameSpeed &&
                 alignment > bestAlignment + 1e-6f);
        }

        if (!found || better)
        {
            found = true;
            best = candidate;
            bestSpeedSquared = candidateSpeedSquared;
            bestAlignment = alignment;
            bestCloseness = closeness;
        }
    }
}
