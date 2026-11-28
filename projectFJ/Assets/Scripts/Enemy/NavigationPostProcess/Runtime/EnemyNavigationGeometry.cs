using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 导航层共享的地面、格链与物理视线查询。目标追踪用它生成坡度、
/// 验证 Direct 格链并检查世界遮挡。
/// 漏斗不调用这里的几何阻挡查询，静态可通行性完全由流场负责。
/// </summary>
public static class EnemyNavigationGeometry
{
    /// <summary>计算代理前方局部地面坡度。</summary>
    public static bool TryGetGroundSlope(
        Vector3 position,
        Vector3 horizontalDirection,
        ArenaHeightfield heightfield,
        float probeDistance,
        float searchHeight,
        out float slope,
        out float currentGroundY)
    {
        slope = 0f;
        currentGroundY = 0f;
        if (heightfield == null || !heightfield.IsReady ||
            probeDistance <= 0f || searchHeight <= 0f)
            return false;

        Vector3 planar = new Vector3(
            horizontalDirection.x, 0f, horizontalDirection.z);
        if (planar.sqrMagnitude <= 1e-8f)
            return false;
        planar.Normalize();

        float currentGround = heightfield.SampleHeight(
            position.x,
            position.y + searchHeight,
            position.z);
        if (float.IsNaN(currentGround)) return false;
        currentGroundY = currentGround;

        Vector3 ahead = position + planar * probeDistance;
        float aheadGround = heightfield.SampleHeight(
            ahead.x,
            position.y + searchHeight,
            ahead.z);
        if (float.IsNaN(aheadGround)) return false;

        slope = (aheadGround - currentGround) / probeDistance;
        return !float.IsNaN(slope) && !float.IsInfinity(slope);
    }

    /// <summary>
    /// 逐段验证搜出来的 Direct 格链：每一对相邻格都必须满足该体型的 climb/drop、
    /// 足迹、MoveBits 与天花板约束。这里不沿直线重新猜测通路。
    /// </summary>
    public static bool TryHasTraversablePath(
        List<int> path,
        int bodyType,
        ArenaHeightfield heightfield,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        if (path == null || path.Count == 0 ||
            heightfield == null || !heightfield.IsReady ||
            bodyType < 0 || bodyType >= heightfield.BodyTypeCount)
            return false;

        int moveByteOffset =
            heightfield.MoveBitsByteOffset(bodyType);
        for (int i = 1; i < path.Count; i++)
        {
            if (!FlowFieldKernels.TryLogicalTransition(
                    heightfield.Payload,
                    heightfield.AdjacencyMask,
                    heightfield.MoveBits,
                    heightfield.Geometry,
                    moveByteOffset,
                    path[i - 1],
                    path[i],
                    useFallHops,
                    Mathf.Max(1, fallHopMaxSteps),
                    fallHopNeedsDrop,
                    fallHopMinDropFixed,
                    requireFromMoveable: true))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 真正的物理视线检查。从双方抬高的视点做 Linecast，目标自身及其子 Collider
    /// 不算遮挡；其他命中层统一视为视线受阻。
    /// </summary>
    public static bool TryHasLineOfSight(
        Vector3 start,
        Vector3 end,
        Transform targetRoot,
        float sightHeight,
        float targetClearance,
        LayerMask obstacleLayers)
    {
        Vector3 from = start + Vector3.up * Mathf.Max(0f, sightHeight);
        Vector3 to = end + Vector3.up * Mathf.Max(0f, sightHeight);
        Vector3 delta = to - from;
        float distance = delta.magnitude;
        if (distance <= 1e-4f)
            return true;

        float rayDistance = Mathf.Max(
            0f,
            distance - Mathf.Max(0f, targetClearance));
        if (rayDistance <= 1e-4f)
            return true;
        if (!Physics.Raycast(
                from,
                delta / distance,
                out RaycastHit hit,
                rayDistance,
                obstacleLayers,
                QueryTriggerInteraction.Ignore))
            return true;

        if (targetRoot == null)
            return false;
        Transform hitTransform = hit.transform;
        return hitTransform == targetRoot ||
               hitTransform.IsChildOf(targetRoot) ||
               targetRoot.IsChildOf(hitTransform);
    }
}
