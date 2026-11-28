using System;
using UnityEngine;

public enum EnemyAvoidanceStrengthPhase
{
    Normal = 0,
    Decaying = 1,
    Holding = 2,
    Restoring = 3,
}

/// <summary>
/// 低频避障求解的持久结果。普通模式保存速度偏移，追踪模式保存绝对水平解；
/// 导航消费与追踪每帧更新 SteeringVelocity，避障只在独立时间片刷新本结果。
/// </summary>
public struct EnemyAvoidanceState
{
    /// <summary>普通模式叠加到 SteeringVelocity 上的平面速度偏移（米 / 秒）。</summary>
    public Vector3 VelocityOffset;

    /// <summary>
    /// 生成 <see cref="VelocityOffset"/> 时的期望水平速度。消费方向明显改变后，
    /// 旧偏移不能再套到新方向上，否则 Held 解可能把新速度反推回去。
    /// </summary>
    public Vector3 SourcePreferredVelocity;

    /// <summary>追踪模式下保存的绝对水平解速度，避免旧偏移叠加到变化后的追踪方向。</summary>
    public Vector3 SolvedPlanarVelocity;

    /// <summary>为 true 时 Composer 使用绝对水平解；否则使用 VelocityOffset。</summary>
    public bool UseSolvedPlanarVelocity;

    /// <summary>该结果有效的截止时间（<see cref="Time.time"/> 口径）。</summary>
    public float ValidUntilTime;

    /// <summary>是否已有一次求解结果；没有时偏移按零处理。</summary>
    public bool HasSolution;

    /// <summary>该代理下一次允许求解的独立时间点。</summary>
    public float NextSolveTime;

    /// <summary>最近一次避障求解的 Time.time；用于累计连续阻塞时长。</summary>
    public float LastSolveTime;

    /// <summary>连续 Blocked/Held 的累计秒数。</summary>
    public float BlockedElapsedSeconds;

    /// <summary>最佳努力恢复的保持截止时间，避免刚脱困就立刻回到零速。</summary>
    public float RecoveryHoldUntilTime;

    /// <summary>最佳努力侧移的确定性方向：+1 左，-1 右，0 尚未选择。</summary>
    public float RecoverySide;

    /// <summary>独立计时器的求解序号，用于稳定错开多次刷新。</summary>
    public int SolveSequence;

    /// <summary>最近一次参与 ORCA 求解的动态邻居数。</summary>
    public int NeighborCount;

    /// <summary>最近一次参与求解的高度场边界半平面数。</summary>
    public int BoundaryCount;

    /// <summary>0=Open，1=Adjusted，2=Blocked，3=Held，4=Recovered。</summary>
    public int ConflictLevel;

    /// <summary>最近一次最紧边界半平面；Composer 用单个点积做跨帧钳制。</summary>
    public Vector3 PrimaryBoundaryNormal;
    public float PrimaryBoundaryMinDot;
    public bool HasPrimaryBoundary;

    public void Reset()
    {
        this = default;
    }
}

/// <summary>
/// 低频流场漏斗结果。Direct Path 与 Edge Path 都可以生成；追踪期间必须失效。
/// 保存的是世界空间下的目标前视方向和每帧追随后的当前方向，不保存相对流场基准的夹角，
/// 避免跨格后流场下一格方向变化时把旧修正叠加到新基准。
/// </summary>
public struct EnemyFunnelState
{
    /// <summary>是否存在可用方向修正。</summary>
    public bool HasSolution;

    /// <summary>最近一次低频刷新得到的世界空间水平前视方向。</summary>
    public Vector3 TargetWorldDirection;

    /// <summary>每帧向目标前视方向追随后的世界空间水平方向。</summary>
    public Vector3 AppliedWorldDirection;

    /// <summary>结果有效期截止时间。</summary>
    public float ValidUntilTime;

    /// <summary>下一次允许重建漏斗路径的时间。</summary>
    public float NextRefreshTime;

    /// <summary>刷新时使用的 Path 目标。</summary>
    public int TargetIndex;

    /// <summary>刷新时使用的 EdgeBand；Direct Path 为 null。</summary>
    public string EdgeBandId;

    /// <summary>刷新起点的格 id。</summary>
    public int StartCellId;

    /// <summary>走廊终点格；仅用于诊断和失效判断。</summary>
    public int EndCellId;

    public void Reset()
    {
        this = default;
    }
}

/// <summary>
/// 单个代理的导航后处理运行态。它是值结构，放在定长 <see cref="EnemyProxy"/> 上，
/// 不引入逐单位 GameObject 或组件。
/// </summary>
public struct EnemyNavigationState
{
    /// <summary>
    /// 每帧 SteeringVelocity 与持久 Avoidance（相对偏移或绝对水平解）合成后，
    /// 再经加速度和转向约束得到的最终平面速度。
    /// </summary>
    public Vector3 SmoothedVelocity;

    /// <summary>本帧上一级运动来源给出的基础速度：流场消费或目标追踪。</summary>
    public Vector3 LastSteeringVelocity;

    /// <summary>跨帧保留的低频避障结果。</summary>
    public EnemyAvoidanceState Avoidance;

    /// <summary>跨帧保留的低频流场拉直方向修正。</summary>
    public EnemyFunnelState Funnel;

    /// <summary>
    /// 物理速度超过基础移速时，动画取速使用的缩放。仅表现层消费，
    /// 不改变 Position 积分和导航速度。
    /// </summary>
    public float AnimationSpeedScale;

    /// <summary>当前是否处于末端目标追踪状态。</summary>
    public bool IsTracking;

    /// <summary>是否存在追踪朝向意图；退出追踪后仍会短暂保留以完成渐变。</summary>
    public bool HasFacingIntent;

    /// <summary>追踪目标的最后有效世界水平朝向。</summary>
    public Vector3 FacingWorldDirection;

    /// <summary>0=跟速度方向，1=完全面向追踪目标。</summary>
    public float FacingBlend;

    /// <summary>当前候选目标是否曾经成功进入过追踪；用于退出距离迟滞。</summary>
    public bool TrackingHasEntered;

    /// <summary>当前追踪的目标下标；非追踪状态为 -1。</summary>
    public int TrackingTargetIndex;

    /// <summary>最近一次 Direct 路径通行性与物理视线检查是否同时通过。</summary>
    public bool TrackingSightClear;

    /// <summary>下一次允许刷新路径通行性与视线结果的 Time.time。</summary>
    public float TrackingNextSightCheckTime;

    /// <summary>是否已经记录过一条 Path 形制。</summary>
    public bool HasRoute;

    /// <summary>避障同路优先使用的当前格路径剩余成本；不可用时为 +∞。</summary>
    public float AvoidancePathProgress;

    /// <summary>计算 <see cref="AvoidancePathProgress"/> 时所在的格。</summary>
    public int AvoidanceProgressCellId;

    /// <summary>避障同路优先的稳定路线键：Target + Edge + Direct/Source。</summary>
    public int AvoidancePathRouteKey;

    /// <summary>当前是否存在可比较的局部路径进度。</summary>
    public bool HasAvoidancePathProgress;

    /// <summary>上一次消费的 TargetIndex。</summary>
    public int RouteTargetIndex;

    /// <summary>上一次消费的 EdgeBandId；null 表示 Direct。</summary>
    public string RouteEdgeBandId;

    /// <summary>当前解析到的格。</summary>
    public int CurrentCellId;

    /// <summary>本帧读取到的下一格；-1 表示没有下一格。</summary>
    public int NextCellId;

    /// <summary>本帧流场垂直速度使用的目标世界 Y。</summary>
    public float FlowTargetY;

    /// <summary>本帧流场消费生成的垂直 SteeringVelocity。</summary>
    public float FlowVerticalVelocity;

    /// <summary>当前 XZ 列是否存在真实支撑面；只有吸附结果带回实际面高度时才算支撑。</summary>
    public bool HasVerticalSupport;

    /// <summary>当前没有真实支撑，垂直速度正在接管下坠。</summary>
    public bool VerticalFallActive;

    /// <summary>上一帧是否处于“根低于支撑面、正在恢复”的状态。</summary>
    public bool WasBelowSurface;

    /// <summary>上一帧是否只能依靠高度场吸附得到支撑。</summary>
    public bool WasSnapSupport;

    /// <summary>上一帧是否处于无支撑下坠状态。</summary>
    public bool WasNoSupportFall;

    /// <summary>当前格是否属于当前 Path 的 EdgeIngress Source 集合。</summary>
    public bool IsOnSourceCell;

    /// <summary>当前 Source 格 id；非 Source 时为 -1。</summary>
    public int SourceCellId;

    /// <summary>当前 Source 格对应 EdgeBandId；非 Source 时为 null。</summary>
    public string SourceEdgeBandId;

    /// <summary>正式 Source 场尚未发布 next 时，实时连通探测缓存的第一步。</summary>
    public int SourceTemporaryNextCell;

    /// <summary>缓存临时 next 时所在的 Source 格。</summary>
    public int SourceTemporaryForCell;

    /// <summary>是否存在可消费的 Source 临时 next。</summary>
    public bool HasSourceTemporaryNextCell;

    /// <summary>
    /// 当前 Source 格仍需形成坡道贡献。为 true 时优先原地等待，
    /// 不启用避障恢复解和同向超速。
    /// </summary>
    public bool SourceNeedsRampContribution;

    /// <summary>
    /// 当前 Source 格曾观测到未接通，后续接通时必须经过错峰释放，不能整批同帧恢复 ORCA。
    /// </summary>
    public bool SourceWaitingForConnection;

    /// <summary>
    /// 避障结果对最终水平速度的影响比例。Source 格内恒为 0；离开 Source 后
    /// 在配置时长内从 0 平滑增加到 1。
    /// </summary>
    public float AvoidanceStrength;

    /// <summary>避障强度当前所处的衰减 / 保持 / 恢复阶段。</summary>
    public EnemyAvoidanceStrengthPhase AvoidanceStrengthPhase;

    /// <summary>当前强度渐变开始时间。</summary>
    public float AvoidanceStrengthTransitionStartTime;

    /// <summary>当前强度渐变结束时间。</summary>
    public float AvoidanceStrengthTransitionEndTime;

    /// <summary>当前强度渐变开始时的强度。</summary>
    public float AvoidanceStrengthTransitionFrom;

    /// <summary>找到速度后保持当前避障强度的截止时间。</summary>
    public float AvoidanceStrengthHoldUntilTime;

    /// <summary>下一次刷新当前 Source 格接通状态的 Time.time。</summary>
    public float NextSourceRampCheckTime;

    /// <summary>上次刷新 Source 接通状态时的高度场版本。</summary>
    public int SourceRampHeightRevision;

    /// <summary>是否已经建立停驻位移锚点。</summary>
    public bool HasStallAnchor;

    /// <summary>停驻位移锚点世界位置。</summary>
    public Vector3 StallAnchorPosition;

    /// <summary>当前停驻周期已持续的秒数。</summary>
    public float SourceStallElapsedSeconds;

    /// <summary>当前停驻周期是否已经发过牺牲信号。</summary>
    public bool SourceStallReported;

    /// <summary>下一次允许写逐单位诊断快照的 Time.time。</summary>
    public float NextUnitLogTime;

    /// <summary>生成 / 回收时完全复位。</summary>
    public void Reset()
    {
        this = default;
        AnimationSpeedScale = 1f;
        AvoidanceStrength = 1f;
        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Normal;
        AvoidancePathProgress = float.PositiveInfinity;
        CurrentCellId = -1;
        NextCellId = -1;
        AvoidanceProgressCellId = -1;
        SourceCellId = -1;
        SourceTemporaryNextCell = -1;
        SourceTemporaryForCell = -1;
        TrackingTargetIndex = -1;
        NextUnitLogTime = 0f;
    }

    /// <summary>
    /// 记录本帧 Path 形制。Target 或 Edge 改变时返回 true，并清掉只属于旧路线的停驻状态。
    /// 平滑速度故意保留，让换目标时仍按加速度连续转向。
    /// </summary>
    public bool ObserveRoute(in EnemyAIPath path)
    {
        bool same = HasRoute == path.HasValue &&
                    RouteTargetIndex == path.TargetIndex &&
                    string.Equals(
                        RouteEdgeBandId,
                        path.EdgeBandId,
                        StringComparison.Ordinal);
        if (same) return false;

        HasRoute = path.HasValue;
        RouteTargetIndex = path.TargetIndex;
        RouteEdgeBandId = path.EdgeBandId;
        CurrentCellId = -1;
        NextCellId = -1;
        Funnel.Reset();
        Avoidance.Reset();
        AvoidancePathProgress = float.PositiveInfinity;
        AvoidanceProgressCellId = -1;
        AvoidancePathRouteKey = 0;
        HasAvoidancePathProgress = false;
        SourceWaitingForConnection = false;
        AvoidanceStrength = 1f;
        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Normal;
        ResetAvoidanceStrengthTransition();
        ExitTracking();
        MarkNotSource();
        return true;
    }

    /// <summary>进入末端追踪；候选目标与视线缓存由追踪层维护。</summary>
    public void EnterTracking(int targetIndex)
    {
        IsTracking = true;
        TrackingHasEntered = true;
        TrackingTargetIndex = targetIndex;
    }

    /// <summary>退出追踪并清掉只属于追踪状态的结果。</summary>
    public void ExitTracking()
    {
        IsTracking = false;
        TrackingHasEntered = false;
        TrackingTargetIndex = -1;
        TrackingSightClear = false;
        TrackingNextSightCheckTime = 0f;
    }

    /// <summary>进入当前 Path 的 Source 格。</summary>
    public void MarkSource(int cellId, string edgeBandId)
    {
        bool unchanged = IsOnSourceCell &&
                         SourceCellId == cellId &&
                         string.Equals(
                             SourceEdgeBandId,
                             edgeBandId,
                             StringComparison.Ordinal);
        if (unchanged) return;

        IsOnSourceCell = true;
        SourceCellId = cellId;
        SourceEdgeBandId = edgeBandId;
        ClearSourceTemporaryNext();
        SourceNeedsRampContribution = true;
        SourceWaitingForConnection = false;
        AvoidanceStrength = 0f;
        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Normal;
        ResetAvoidanceStrengthTransition();
        NextSourceRampCheckTime = 0f;
        Funnel.Reset();
        Avoidance.Reset();
        ResetStallProgress();
    }

    /// <summary>离开 Source 格并解除已上报锁。</summary>
    public void MarkNotSource()
    {
        bool leftSource = IsOnSourceCell;
        IsOnSourceCell = false;
        SourceCellId = -1;
        SourceEdgeBandId = null;
        ClearSourceTemporaryNext();
        SourceNeedsRampContribution = false;
        SourceWaitingForConnection = false;
        NextSourceRampCheckTime = 0f;
        SourceRampHeightRevision = 0;
        if (leftSource)
            Funnel.Reset();
        ResetStallProgress();
    }

    /// <summary>离开 Source 格后启动避障强度平滑恢复。</summary>
    public void BeginSourceAvoidanceRamp(float currentTime, float duration)
        => BeginAvoidanceStrengthRestore(currentTime, duration, 0f);

    /// <summary>连续阻塞后开始逐步降低 ORCA 对最终速度的影响。</summary>
    public void BeginAvoidanceStrengthDecay(float currentTime, float duration)
    {
        if (AvoidanceStrengthPhase != EnemyAvoidanceStrengthPhase.Normal)
            return;

        if (duration <= 0f)
        {
            AvoidanceStrength = 0f;
            AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Decaying;
            ResetAvoidanceStrengthTransition();
            return;
        }

        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Decaying;
        AvoidanceStrengthTransitionFrom = AvoidanceStrength;
        AvoidanceStrengthTransitionStartTime = currentTime;
        AvoidanceStrengthTransitionEndTime = currentTime + duration;
    }

    /// <summary>找到有效速度后锁定当前避障强度，先离开原始拥挤位置。</summary>
    public void HoldAvoidanceStrength(float currentTime, float duration)
    {
        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Holding;
        AvoidanceStrengthTransitionFrom = AvoidanceStrength;
        AvoidanceStrengthTransitionStartTime = 0f;
        AvoidanceStrengthTransitionEndTime = 0f;
        AvoidanceStrengthHoldUntilTime =
            currentTime + Mathf.Max(0f, duration);
    }

    private void BeginAvoidanceStrengthRestore(
        float currentTime,
        float duration,
        float fromStrength)
    {
        if (duration <= 0f)
        {
            AvoidanceStrength = 1f;
            AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Normal;
            ResetAvoidanceStrengthTransition();
            return;
        }

        AvoidanceStrength = Mathf.Clamp01(fromStrength);
        AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Restoring;
        AvoidanceStrengthTransitionFrom = AvoidanceStrength;
        AvoidanceStrengthTransitionStartTime = currentTime;
        AvoidanceStrengthTransitionEndTime = currentTime + duration;
    }

    /// <summary>推进普通格衰减、恢复以及 Source 出口恢复。</summary>
    public void UpdateAvoidanceStrength(
        float currentTime,
        float restoreDuration)
    {
        if (IsOnSourceCell)
        {
            AvoidanceStrength = 0f;
            AvoidanceStrengthPhase = EnemyAvoidanceStrengthPhase.Normal;
            ResetAvoidanceStrengthTransition();
            return;
        }

        switch (AvoidanceStrengthPhase)
        {
            case EnemyAvoidanceStrengthPhase.Decaying:
            {
                if (AvoidanceStrengthTransitionEndTime <= 0f)
                {
                    AvoidanceStrength = 0f;
                    return;
                }

                float duration = Mathf.Max(
                    0.001f,
                    AvoidanceStrengthTransitionEndTime -
                    AvoidanceStrengthTransitionStartTime);
                float progress = Mathf.Clamp01(
                    (currentTime - AvoidanceStrengthTransitionStartTime) /
                    duration);
                AvoidanceStrength = Mathf.Lerp(
                    AvoidanceStrengthTransitionFrom,
                    0f,
                    Mathf.SmoothStep(0f, 1f, progress));
                return;
            }

            case EnemyAvoidanceStrengthPhase.Holding:
                if (currentTime < AvoidanceStrengthHoldUntilTime)
                    return;
                BeginAvoidanceStrengthRestore(
                    currentTime,
                    restoreDuration,
                    AvoidanceStrength);
                return;

            case EnemyAvoidanceStrengthPhase.Restoring:
            {
                if (AvoidanceStrengthTransitionEndTime <= 0f ||
                    currentTime >= AvoidanceStrengthTransitionEndTime)
                {
                    AvoidanceStrength = 1f;
                    AvoidanceStrengthPhase =
                        EnemyAvoidanceStrengthPhase.Normal;
                    ResetAvoidanceStrengthTransition();
                    return;
                }

                float duration = Mathf.Max(
                    0.001f,
                    AvoidanceStrengthTransitionEndTime -
                    AvoidanceStrengthTransitionStartTime);
                float progress = Mathf.Clamp01(
                    (currentTime - AvoidanceStrengthTransitionStartTime) /
                    duration);
                AvoidanceStrength = Mathf.Lerp(
                    AvoidanceStrengthTransitionFrom,
                    1f,
                    Mathf.SmoothStep(0f, 1f, progress));
                return;
            }

            default:
                AvoidanceStrength = 1f;
                return;
        }
    }

    private void ResetAvoidanceStrengthTransition()
    {
        AvoidanceStrengthTransitionFrom = AvoidanceStrength;
        AvoidanceStrengthTransitionStartTime = 0f;
        AvoidanceStrengthTransitionEndTime = 0f;
        AvoidanceStrengthHoldUntilTime = 0f;
    }

    /// <summary>重置停驻锚点、计时与上报锁。</summary>
    public void ResetStallProgress()
    {
        HasStallAnchor = false;
        StallAnchorPosition = default;
        SourceStallElapsedSeconds = 0f;
        SourceStallReported = false;
    }

    /// <summary>缓存实时连通探测的第一步；它只用于正式 Source 场发布前的过渡。</summary>
    public void SetSourceTemporaryNext(int sourceCell, int nextCell)
    {
        SourceTemporaryForCell = sourceCell;
        SourceTemporaryNextCell = nextCell;
        HasSourceTemporaryNextCell =
            sourceCell >= 0 && nextCell >= 0 && nextCell != sourceCell;
    }

    /// <summary>正式 Source 场已发布 next 或离开 Source 后清除临时结果。</summary>
    public void ClearSourceTemporaryNext()
    {
        SourceTemporaryForCell = -1;
        SourceTemporaryNextCell = -1;
        HasSourceTemporaryNextCell = false;
    }
}
