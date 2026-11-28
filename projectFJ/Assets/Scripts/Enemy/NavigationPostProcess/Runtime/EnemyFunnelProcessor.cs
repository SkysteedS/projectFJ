using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 流场专用低频漏斗拉直。
/// <para>
/// 它只在追踪未命中时运行，从当前格沿 CurrentPath 读取未来走廊，只对格心折线的水平
/// 切向做平滑，最后保存世界空间的水平前视方向。它不检查高度或静态阻挡，
/// 不改垂直速度、不改速度大小；跨格后也不再以新的流场单步方向作为旋转基准，
/// 也不直接写代理；修正由 <see cref="EnemyVelocityComposer"/> 每帧应用。
/// </para>
/// </summary>
public sealed class EnemyFunnelProcessor
{
    private readonly List<int> corridorCells = new List<int>();
    private readonly List<Vector3> rawPoints = new List<Vector3>();

    /// <summary>
    /// 按 Source 安全上限一次性预留格链与点链容量；容量随 Play Mode 参数变化时才扩容。
    /// </summary>
    public void ReserveCorridor(int sourceSafetyCells)
    {
        int capacity = Mathf.Max(2, sourceSafetyCells + 1);
        if (corridorCells.Capacity < capacity)
            corridorCells.Capacity = capacity;
        if (rawPoints.Capacity < capacity)
            rawPoints.Capacity = capacity;
    }

    /// <summary>最近一次到期刷新是否成功产出方向修正。</summary>
    public bool LastRefreshSucceeded { get; private set; }

    /// <summary>
    /// 到期时刷新漏斗。未到期且缓存有效时不读取额外流场格。
    /// </summary>
    public bool UpdateIfDue(
        EnemyProxy proxy,
        in EnemyAIPath path,
        int currentCellId,
        FlowFieldService flowFields,
        ArenaHeightfield heightfield,
        EnemyNavigationSettings settings,
        float currentTime,
        Vector3 expectedVelocity,
        ref EnemyNavigationState state)
    {
        if (proxy == null || flowFields == null || heightfield == null ||
            settings == null || !heightfield.IsReady ||
            state.IsTracking || !path.HasValue)
        {
            state.Funnel.Reset();
            LastRefreshSucceeded = false;
            return false;
        }

        // 边缘带内部密度高且出口方向连续。Funnel 的远距离拉直容易把单位
        // 横向拧回人群，因此在边缘带内只消费 Direct 场的下一格方向。
        if (flowFields.IsEdgeBandCell(
                proxy.BodyType, currentCellId))
        {
            state.Funnel.Reset();
            state.Funnel.NextRefreshTime =
                currentTime +
                Mathf.Max(0.05f, settings.funnelRefreshIntervalSeconds);
            LastRefreshSucceeded = false;
            return false;
        }

        if (currentTime < state.Funnel.NextRefreshTime)
            return false;

        ReserveCorridor(settings.funnelSourceSafetyCells);
        float nextRefreshTime =
            currentTime + settings.funnelRefreshIntervalSeconds;
        if (!BuildCorridor(
                proxy,
                in path,
                currentCellId,
                flowFields,
                settings) ||
            !BuildPlanarPoints(proxy, heightfield))
        {
            state.Funnel.HasSolution = false;
            state.Funnel.ValidUntilTime = 0f;
            state.Funnel.NextRefreshTime = nextRefreshTime;
            LastRefreshSucceeded = false;
            return true;
        }

        float lookaheadDistance = Mathf.Clamp(
            Mathf.Max(
                PlanarSpeed(proxy.CurrentVelocity),
                PlanarSpeed(expectedVelocity)) *
            settings.funnelLookaheadSeconds +
            settings.funnelMinLookaheadDistance,
            settings.funnelMinLookaheadDistance,
            settings.funnelMaxLookaheadDistance);

        if (!TryComputePreferredDirection(
                lookaheadDistance,
                out Vector3 pathDirection))
        {
            state.Funnel.HasSolution = false;
            state.Funnel.ValidUntilTime = 0f;
            state.Funnel.NextRefreshTime = nextRefreshTime;
            LastRefreshSucceeded = false;
            return true;
        }

        if (pathDirection.sqrMagnitude <= 1e-8f ||
            PlanarSpeed(expectedVelocity) <= 1e-5f)
        {
            state.Funnel.HasSolution = false;
            state.Funnel.ValidUntilTime = 0f;
            state.Funnel.NextRefreshTime = nextRefreshTime;
            LastRefreshSucceeded = false;
            return true;
        }

        pathDirection.Normalize();
        bool hadDirection =
            state.Funnel.HasSolution &&
            IsPlanarDirection(state.Funnel.AppliedWorldDirection);
        state.Funnel.HasSolution = true;
        state.Funnel.TargetWorldDirection = pathDirection;
        state.Funnel.AppliedWorldDirection = hadDirection
            ? state.Funnel.AppliedWorldDirection
            : pathDirection;
        state.Funnel.ValidUntilTime =
            currentTime + settings.funnelResultValiditySeconds;
        state.Funnel.NextRefreshTime = nextRefreshTime;
        state.Funnel.TargetIndex = path.TargetIndex;
        state.Funnel.EdgeBandId = path.EdgeBandId;
        state.Funnel.StartCellId = currentCellId;
        state.Funnel.EndCellId =
            corridorCells[corridorCells.Count - 1];
        LastRefreshSucceeded = true;
        return true;
    }

    /// <summary>
    /// 只读取已保存的世界方向，把它按配置角速度追随到低频刷新结果。
    /// 该过程不扫描格，也不修改路径；用于消除刷新点之间的一次性角度台阶。
    /// </summary>
    public static void AdvanceAppliedDirection(
        ref EnemyNavigationState state,
        float deltaTime,
        EnemyNavigationSettings settings)
    {
        if (!state.Funnel.HasSolution ||
            settings == null ||
            deltaTime <= 0f ||
            !IsPlanarDirection(state.Funnel.TargetWorldDirection))
            return;

        Vector3 current = state.Funnel.AppliedWorldDirection;
        if (!IsPlanarDirection(current))
        {
            state.Funnel.AppliedWorldDirection =
                state.Funnel.TargetWorldDirection;
            return;
        }

        float maxRadians =
            settings.funnelDirectionTurnRateDegreesPerSecond *
            Mathf.Deg2Rad * deltaTime;
        Vector3 next = Vector3.RotateTowards(
            current,
            state.Funnel.TargetWorldDirection,
            Mathf.Max(0f, maxRadians),
            0f);
        next.y = 0f;
        state.Funnel.AppliedWorldDirection =
            next.sqrMagnitude > 1e-8f ? next.normalized : current;
    }

    private bool BuildCorridor(
        EnemyProxy proxy,
        in EnemyAIPath path,
        int currentCellId,
        FlowFieldService flowFields,
        EnemyNavigationSettings settings)
    {
        corridorCells.Clear();
        corridorCells.Add(currentCellId);

        bool edgePath = path.HasEdge;
        bool atEdge = edgePath &&
            flowFields.IsSourceEdgeCell(
                path.EdgeBandId, proxy.BodyType, currentCellId);
        bool onSource = edgePath &&
            !atEdge &&
            flowFields.IsSourceCell(
                path.EdgeBandId, proxy.BodyType, currentCellId);

        if (onSource)
        {
            AppendSourceChain(
                proxy.BodyType,
                path,
                flowFields,
                settings.funnelSourceSafetyCells);
        }
        else
        {
            AppendOrdinaryLookahead(
                proxy.BodyType,
                path,
                flowFields,
                settings.funnelLookaheadCells,
                stopAtSource: edgePath && !atEdge);
        }

        return corridorCells.Count >= 2;
    }

    private void AppendOrdinaryLookahead(
        int bodyType,
        in EnemyAIPath path,
        FlowFieldService flowFields,
        int maxCells,
        bool stopAtSource)
    {
        int current = corridorCells[0];
        for (int i = 0; i < maxCells; i++)
        {
            if (!EnemyFlowFieldPathReader.TryReadNextCell(
                    in path, bodyType, current, flowFields,
                    out int next) ||
                next < 0 || next == current)
                return;

            corridorCells.Add(next);
            current = next;

            if (stopAtSource &&
                flowFields.IsSourceCell(
                    path.EdgeBandId, bodyType, current))
                return;
        }
    }

    private void AppendSourceChain(
        int bodyType,
        in EnemyAIPath path,
        FlowFieldService flowFields,
        int safetyCellLimit)
    {
        int guard = Mathf.Max(1, safetyCellLimit);
        while (guard-- > 0)
        {
            int current =
                corridorCells[corridorCells.Count - 1];
            if (flowFields.IsSourceEdgeCell(
                    path.EdgeBandId, bodyType, current))
                return;

            int next = -1;
            bool hasNext =
                EnemyFlowFieldPathReader.TryReadNextCell(
                    in path, bodyType, current, flowFields,
                    out next) &&
                next >= 0;

            if (!hasNext &&
                flowFields.TryGetSourceMainNext(
                    path.EdgeBandId, bodyType, current,
                    out next))
            {
                hasNext = next >= 0;
            }

            if (!hasNext ||
                next == current ||
                corridorCells.Contains(next))
                return;

            corridorCells.Add(next);
        }
    }

    private bool BuildPlanarPoints(
        EnemyProxy proxy,
        ArenaHeightfield heightfield)
    {
        rawPoints.Clear();
        rawPoints.Add(new Vector3(
            proxy.WorldPosition.x, 0f, proxy.WorldPosition.z));

        // corridor[0] 是当前格，其格心可能在代理身后；从第一个实际下一格开始采样。
        for (int i = 1; i < corridorCells.Count; i++)
        {
            if (!heightfield.TryGetCellCenterXZ(
                    corridorCells[i], out Vector2 cellXZ))
                return false;

            Vector3 point = new Vector3(cellXZ.x, 0f, cellXZ.y);
            if (HorizontalSqr(point - rawPoints[rawPoints.Count - 1]) <=
                1e-6f)
                continue;
            rawPoints.Add(point);
        }

        return rawPoints.Count >= 2;
    }

    /// <summary>
    /// 沿已经由流场保证可通的格心折线，按前视距离对路径切向做距离加权平滑。
    /// 不跳过格、不做高度或障碍检测；这里只返回平面方向。
    /// </summary>
    private bool TryComputePreferredDirection(
        float lookaheadDistance,
        out Vector3 preferredDirection)
    {
        preferredDirection = Vector3.zero;
        if (rawPoints.Count < 2 || lookaheadDistance <= 0f)
            return false;

        float remaining = lookaheadDistance;
        float totalWeight = 0f;
        Vector3 weightedDirection = Vector3.zero;
        Vector3 firstDirection = Vector3.zero;

        for (int i = 1; i < rawPoints.Count && remaining > 1e-5f; i++)
        {
            Vector3 from = rawPoints[i - 1];
            Vector3 to = rawPoints[i];
            Vector3 segment = to - from;
            segment.y = 0f;
            float length = segment.magnitude;
            if (length <= 1e-5f) continue;

            Vector3 direction = segment / length;
            if (firstDirection.sqrMagnitude <= 1e-8f)
                firstDirection = direction;

            float usedLength = Mathf.Min(length, remaining);
            float midDistance = (lookaheadDistance - remaining) +
                                usedLength * 0.5f;
            float distance01 = Mathf.Clamp01(
                midDistance / lookaheadDistance);
            float weight = usedLength *
                           Mathf.Lerp(1f, 0.5f, distance01);
            weightedDirection += direction * weight;
            totalWeight += weight;
            remaining -= usedLength;
        }

        if (totalWeight <= 1e-6f ||
            weightedDirection.sqrMagnitude <= 1e-8f)
            preferredDirection = firstDirection;
        else
            preferredDirection = weightedDirection / totalWeight;

        preferredDirection.y = 0f;
        if (preferredDirection.sqrMagnitude <= 1e-8f)
            return false;
        preferredDirection.Normalize();
        return true;
    }

    private static float PlanarSpeed(Vector3 velocity)
    {
        return new Vector2(velocity.x, velocity.z).magnitude;
    }

    private static float HorizontalSqr(Vector3 value)
    {
        return value.x * value.x + value.z * value.z;
    }

    private static bool IsPlanarDirection(Vector3 direction)
    {
        return !float.IsNaN(direction.x) &&
               !float.IsInfinity(direction.x) &&
               !float.IsNaN(direction.z) &&
               !float.IsInfinity(direction.z) &&
               HorizontalSqr(direction) > 1e-8f;
    }
}
