using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>通过空间哈希与视线筛选后得到的防御设施候选单位。</summary>
public readonly struct FixedDefenseCandidate
{
    public readonly int UnitId;
    public readonly int ProxySlotIndex;
    public readonly Vector3 RootPosition;
    public readonly Vector3 AimAnchorPoint;
    public readonly Vector3 AimPoint;
    public readonly Vector3 Velocity;
    public readonly float Height;
    public readonly float Radius;
    public readonly float MuzzleDistance;
    public readonly float Hp;
    public readonly float MaxHp;
    public readonly float PlanarSpeed;
    public readonly float DistanceUtility;
    public readonly float LeadSeconds;
    public readonly float HealthUtility;
    public readonly float SpeedUtility;
    public readonly bool SpeedFactorIncluded;
    public readonly float Score;

    public FixedDefenseCandidate(UnitSpatialSnapshot snapshot,
                                 Vector3 aimAnchorPoint,
                                 Vector3 aimPoint,
                                 float muzzleDistance,
                                 float leadSeconds,
                                 float hp, float maxHp,
                                 float distanceUtility, float healthUtility,
                                 float speedUtility, bool speedFactorIncluded)
    {
        UnitId = snapshot.UnitId;
        ProxySlotIndex = snapshot.ProxySlotIndex;
        RootPosition = snapshot.Position;
        AimAnchorPoint = aimAnchorPoint;
        AimPoint = aimPoint;
        Velocity = snapshot.Velocity;
        Height = snapshot.Height;
        Radius = snapshot.Radius;
        MuzzleDistance = muzzleDistance;
        LeadSeconds = leadSeconds;
        Hp = hp;
        MaxHp = maxHp;
        PlanarSpeed = new Vector2(snapshot.Velocity.x, snapshot.Velocity.z).magnitude;
        DistanceUtility = distanceUtility;
        HealthUtility = healthUtility;
        SpeedUtility = speedUtility;
        SpeedFactorIncluded = speedFactorIncluded;
        Score = distanceUtility * healthUtility *
                (speedFactorIncluded ? speedUtility : 1f);
    }
}

/// <summary>
/// 固定防御设施 AI 的感知阶段：
/// 空间哈希粗筛 → 精确距离 / AimRig 限角过滤 → 静态环境视线 → 候选队列。
/// 视线通过后计算 Utility 分数、降序排序，并把 BestCandidate 的胸口点写入 AimRig。
/// </summary>
[DefaultExecutionOrder(1120)]
[DisallowMultipleComponent]
public sealed class FixedDefenseTurretAI : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 配置与常量

    const float TargetHeightRatio = 0.5f;
    const int InitialHashCapacity = 64;
    const float MinScoredSpeed = 1e-4f;
    static readonly Comparison<FixedDefenseCandidate> CandidateScoreOrder = CompareCandidates;

    [SerializeField] private FixedDefenseWork defenseWork;
    [SerializeField] private FixedDefenseAimRig aimRig;
    [SerializeField] private SpatialHashManager spatialHash;
    [SerializeField] private EnemyManager enemyManager;
    [SerializeField] private FixedDefenseAISettings settings;

    [Header("调试")]
    [SerializeField] private bool logQueryResults = true;
    [SerializeField] private bool drawCandidateGizmos = true;
    [SerializeField] private bool drawVisionGizmo = true;
    [Range(4, 32)]
    [SerializeField] private int visionGizmoSegments = 16;

    #endregion

    #region 运行时状态与只读

    private readonly List<FixedDefenseCandidate> candidates = new List<FixedDefenseCandidate>();
    private NativeList<int> hashIndices;
    private float nextQueryTime;
    private long lastPerceptionTicks;
    private bool wasWorking;
    private bool warnedMissingSetup;
    private FixedDefenseCandidate bestCandidate;
    private bool hasBestCandidate;

    public IReadOnlyList<FixedDefenseCandidate> CandidateQueue => candidates;
    public bool HasBestCandidate => hasBestCandidate;
    public FixedDefenseCandidate BestCandidate => bestCandidate;
    public bool IsPerceptionActive =>
        defenseWork != null && defenseWork.DefenseState == FixedDefenseState.Working;
    public int LastHashCandidateCount { get; private set; }
    public int LastAimRejectedCount { get; private set; }
    public int LastInvalidTargetCount { get; private set; }
    public int LastBlockedCount { get; private set; }
    public double LastPerceptionMilliseconds =>
        lastPerceptionTicks > 0
            ? lastPerceptionTicks * (1000.0 / Stopwatch.Frequency)
            : 0.0;

    #endregion

    #region Unity 生命周期与刷新调度

    private void Awake()
    {
        if (defenseWork == null)
            defenseWork = GetComponent<FixedDefenseWork>();
        if (aimRig == null)
            aimRig = GetComponent<FixedDefenseAimRig>();
        if (enemyManager == null)
            enemyManager = FindObjectOfType<EnemyManager>();

        hashIndices = new NativeList<int>(InitialHashCapacity, Allocator.Persistent);
    }

    private void OnDestroy()
    {
        if (hashIndices.IsCreated)
            hashIndices.Dispose();
    }

    private void Update()
    {
        if (defenseWork == null || aimRig == null || spatialHash == null ||
            enemyManager == null || settings == null)
        {
            WarnMissingSetupOnce();
            ClearCandidates();
            return;
        }

        if (defenseWork.DefenseState != FixedDefenseState.Working)
        {
            if (wasWorking)
            {
                wasWorking = false;
                nextQueryTime = 0f;
                ClearCandidates();
            }
            return;
        }

        if (!wasWorking)
        {
            wasWorking = true;
            nextQueryTime = 0f;
        }

        if (Time.time < nextQueryTime) return;
        nextQueryTime = Time.time + Mathf.Max(0f, settings.candidateRefreshInterval);
        RefreshCandidates();
    }

    #endregion

    #region 候选筛选与评分

    private void RefreshCandidates()
    {
        lastPerceptionTicks = 0;
        long startTicks = Stopwatch.GetTimestamp();
        candidates.Clear();
        hasBestCandidate = false;
        bestCandidate = default;
        LastHashCandidateCount = 0;
        LastAimRejectedCount = 0;
        LastInvalidTargetCount = 0;
        LastBlockedCount = 0;

        UnitSpatialHash hash = spatialHash.Hash;
        if (hash == null || !hash.IsReady || aimRig.Muzzle == null || aimRig.Pivot == null)
        {
            aimRig.ClearTarget();
            lastPerceptionTicks = Stopwatch.GetTimestamp() - startTicks;
            return;
        }

        bool useLeadPrediction =
            settings.leadMovingTargets &&
            aimRig.UsesStraightLineProjectile;
        float projectileSpeed =
            useLeadPrediction ? aimRig.ProjectileSpeed : 0f;
        float pivotMuzzleRadius = Vector3.Distance(
            aimRig.Pivot.position, aimRig.Muzzle.position);
        float queryRadius =
            Mathf.Max(0.1f, settings.viewDistance) +
            pivotMuzzleRadius +
            (useLeadPrediction
                ? Mathf.Max(0f, settings.leadQueryPadding)
                : 0f);
        hash.QueryCircle(
            new Unity.Mathematics.float3(aimRig.Pivot.position.x,
                                         aimRig.Pivot.position.y,
                                         aimRig.Pivot.position.z),
            queryRadius,
            hashIndices);

        LastHashCandidateCount = hashIndices.Length;
        Vector3 rayOrigin = aimRig.Muzzle.position;

        for (int i = 0; i < hashIndices.Length; i++)
        {
            UnitSpatialSnapshot snapshot = hash.GetSnapshot(hashIndices[i]);
            Vector3 rootPosition = new Vector3(
                snapshot.Position.x, snapshot.Position.y, snapshot.Position.z);
            Vector3 aimAnchor =
                rootPosition +
                Vector3.up * snapshot.Height * TargetHeightRatio;
            Vector3 targetVelocity = new Vector3(
                snapshot.Velocity.x,
                snapshot.Velocity.y,
                snapshot.Velocity.z);
            Vector3 aimPoint = useLeadPrediction
                ? FixedDefenseAimRig.PredictInterceptPoint(
                    aimAnchor,
                    targetVelocity,
                    rayOrigin,
                    projectileSpeed,
                    settings.leadPredictionIterations,
                    settings.leadPredictionMaxSeconds)
                : aimAnchor;
            float distance = Vector3.Distance(rayOrigin, aimPoint);

            // QueryCircle 是 XZ AABB 粗筛，并且覆盖半径大于单位半径；
            // 这里必须再做三维距离与 AimRig 同一套 Yaw/Pitch 限角过滤。
            if (distance > settings.viewDistance || !aimRig.IsPointWithinAimLimits(aimPoint))
            {
                LastAimRejectedCount++;
                continue;
            }

            if (IsLineOfSightBlocked(rayOrigin, aimPoint, distance))
            {
                LastBlockedCount++;
                continue;
            }

            if (!enemyManager.TryGetUnitBySlot(
                    snapshot.ProxySlotIndex, snapshot.UnitId, out EnemyProxy proxy) ||
                proxy == null || !proxy.Alive || proxy.KillPending)
            {
                LastInvalidTargetCount++;
                continue;
            }

            float distanceUtility = 1f - Mathf.Clamp01(distance / Mathf.Max(0.1f, settings.viewDistance));
            float healthRatio = proxy.MaxHp > 0f ? Mathf.Clamp01(proxy.Hp / proxy.MaxHp) : 0f;
            float healthUtility = 1f - healthRatio;
            float planarSpeed = new Vector2(snapshot.Velocity.x, snapshot.Velocity.z).magnitude;
            bool includeSpeedFactor = planarSpeed > MinScoredSpeed;
            float speedUtility = includeSpeedFactor
                ? Mathf.Clamp01(planarSpeed / Mathf.Max(0.01f, settings.speedNormalizationReference))
                : 0f;

            float leadSeconds = useLeadPrediction &&
                                projectileSpeed > 1e-4f
                ? distance / projectileSpeed
                : 0f;
            var candidate = new FixedDefenseCandidate(
                snapshot,
                aimAnchor,
                aimPoint,
                distance,
                leadSeconds,
                proxy.Hp, proxy.MaxHp,
                distanceUtility, healthUtility, speedUtility, includeSpeedFactor);
            candidates.Add(candidate);
        }

        candidates.Sort(CandidateScoreOrder);
        PublishBestTarget();

        if (logQueryResults)
        {
            lastPerceptionTicks = Stopwatch.GetTimestamp() - startTicks;
            string bestText = hasBestCandidate
                ? $"Best UnitId={bestCandidate.UnitId} Score={bestCandidate.Score:F4} " +
                  $"Lead={bestCandidate.LeadSeconds:F3}s"
                : "Best=(无)";
            if (enableLogs) Debug.Log($"[{nameof(FixedDefenseTurretAI)}]「{name}」视觉筛选：哈希 {LastHashCandidateCount} · " +
                      $"进入对比队列 {candidates.Count} · 距离/限角剔除 {LastAimRejectedCount} · " +
                      $"失效剔除 {LastInvalidTargetCount} · 遮挡剔除 {LastBlockedCount} · {bestText} · " +
                      $"CPU {LastPerceptionMilliseconds:F3}ms", this);
        }
        else
        {
            lastPerceptionTicks = Stopwatch.GetTimestamp() - startTicks;
        }
    }

    #endregion

    #region 视线、排序与目标发布

    private bool IsLineOfSightBlocked(Vector3 rayOrigin, Vector3 aimPoint, float distance)
    {
        float rayDistance = Mathf.Max(0f, distance - Mathf.Max(0f, settings.lineOfSightEndMargin));
        if (rayDistance <= 0f) return false;

        Vector3 direction = (aimPoint - rayOrigin) / Mathf.Max(distance, 1e-6f);
        return Physics.Raycast(
            rayOrigin,
            direction,
            rayDistance,
            settings.lineOfSightMask,
            QueryTriggerInteraction.Ignore);
    }

    private void PublishBestTarget()
    {
        if (candidates.Count > 0)
        {
            bestCandidate = candidates[0];
            hasBestCandidate = true;
            if (settings.leadMovingTargets &&
                aimRig.UsesStraightLineProjectile)
            {
                aimRig.SetMovingAimTarget(
                    bestCandidate.AimAnchorPoint,
                    bestCandidate.Velocity,
                    Time.time,
                    aimRig.ProjectileSpeed,
                    settings.leadPredictionIterations,
                    settings.leadPredictionMaxSeconds);
            }
            else
            {
                aimRig.SetAimPoint(bestCandidate.AimAnchorPoint);
            }
        }
        else
        {
            bestCandidate = default;
            hasBestCandidate = false;
            aimRig.ClearTarget();
        }
    }

    private static int CompareCandidates(FixedDefenseCandidate a, FixedDefenseCandidate b)
    {
        int scoreOrder = b.Score.CompareTo(a.Score);
        if (scoreOrder != 0) return scoreOrder;

        int distanceOrder = a.MuzzleDistance.CompareTo(b.MuzzleDistance);
        if (distanceOrder != 0) return distanceOrder;
        return a.UnitId.CompareTo(b.UnitId);
    }

    #endregion

    #region 清理与开发期告警

    private void ClearCandidates()
    {
        candidates.Clear();
        bestCandidate = default;
        hasBestCandidate = false;
        if (aimRig != null)
            aimRig.ClearTarget();
        LastHashCandidateCount = 0;
        LastAimRejectedCount = 0;
        LastInvalidTargetCount = 0;
        LastBlockedCount = 0;
    }

    private void WarnMissingSetupOnce()
    {
        if (warnedMissingSetup) return;
        warnedMissingSetup = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(FixedDefenseTurretAI)}]「{name}」缺少 FixedDefenseWork / " +
                         "FixedDefenseAimRig / SpatialHashManager / EnemyManager / AI Settings，感知不工作。", this);
    }

    #endregion

    #region Gizmos

    private void OnDrawGizmos()
    {
        if (aimRig == null || aimRig.Muzzle == null) return;

        if (drawVisionGizmo && settings != null)
            DrawVisionGizmo();

        if (!drawCandidateGizmos) return;

        Gizmos.color = new Color(0.9f, 0.25f, 1f, 1f);
        Vector3 origin = aimRig.Muzzle.position;
        for (int i = 0; i < candidates.Count; i++)
        {
            FixedDefenseCandidate candidate = candidates[i];
            Gizmos.DrawLine(origin, candidate.AimPoint);
            Gizmos.DrawWireSphere(candidate.AimPoint, 0.12f);
        }
    }

    /// <summary>
    /// Scene 视图线框视觉范围：Pivot 限角对应的移动 Muzzle 扫掠体。
    /// 每条边界由 Pivot→对应姿态的 Muzzle→枪口外端点组成。
    /// 不调用 Debug.DrawLine，也不会出现在 Game 视图。
    /// </summary>
    private void DrawVisionGizmo()
    {
        Vector3 pivotOrigin = aimRig.Pivot.position;
        float distance = Mathf.Max(0.1f, settings.viewDistance);
        float minYaw = aimRig.MinYaw;
        float maxYaw = aimRig.MaxYaw;
        float minPitch = aimRig.MinPitch;
        float maxPitch = aimRig.MaxPitch;

        Gizmos.color = new Color(0.15f, 0.9f, 1f, 0.8f);
        DrawSweptAngularArc(pivotOrigin, distance, minPitch, minYaw, maxYaw, false);
        DrawSweptAngularArc(pivotOrigin, distance, maxPitch, minYaw, maxYaw, false);
        DrawSweptAngularArc(pivotOrigin, distance, minYaw, minPitch, maxPitch, true);
        DrawSweptAngularArc(pivotOrigin, distance, maxYaw, minPitch, maxPitch, true);

        DrawSweptCornerRay(pivotOrigin, distance, minYaw, minPitch);
        DrawSweptCornerRay(pivotOrigin, distance, maxYaw, minPitch);
        DrawSweptCornerRay(pivotOrigin, distance, minYaw, maxPitch);
        DrawSweptCornerRay(pivotOrigin, distance, maxYaw, maxPitch);
    }

    private void DrawSweptAngularArc(Vector3 pivotOrigin, float distance,
                                     float fixedAngle, float fromAngle, float toAngle,
                                     bool pitchVaries)
    {
        int segments = Mathf.Max(4, visionGizmoSegments);
        GetSweptSample(distance,
            pitchVaries ? fixedAngle : fromAngle,
            pitchVaries ? fromAngle : fixedAngle,
            out Vector3 previousMuzzle, out Vector3 previousEnd);

        for (int i = 1; i <= segments; i++)
        {
            float angle = Mathf.Lerp(fromAngle, toAngle, i / (float)segments);
            GetSweptSample(distance,
                pitchVaries ? fixedAngle : angle,
                pitchVaries ? angle : fixedAngle,
                out Vector3 nextMuzzle, out Vector3 nextEnd);

            Gizmos.DrawLine(pivotOrigin, nextMuzzle);
            Gizmos.DrawLine(nextMuzzle, nextEnd);
            Gizmos.DrawLine(previousMuzzle, nextMuzzle);
            Gizmos.DrawLine(previousEnd, nextEnd);
            previousMuzzle = nextMuzzle;
            previousEnd = nextEnd;
        }
    }

    private void DrawSweptCornerRay(Vector3 pivotOrigin, float distance, float yaw, float pitch)
    {
        GetSweptSample(distance, yaw, pitch,
            out Vector3 muzzlePosition, out Vector3 end);
        Gizmos.DrawLine(pivotOrigin, muzzlePosition);
        Gizmos.DrawLine(muzzlePosition, end);
    }

    private void GetSweptSample(float distance, float yaw, float pitch,
                                out Vector3 muzzlePosition, out Vector3 end)
    {
        aimRig.GetMuzzlePoseForPivotAngles(
            yaw, pitch, out muzzlePosition, out Vector3 direction);
        end = muzzlePosition + direction * distance;
    }

    #endregion
}
