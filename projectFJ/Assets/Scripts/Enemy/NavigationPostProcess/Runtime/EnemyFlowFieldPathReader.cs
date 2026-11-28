/// <summary>
/// 单一流场单步读取入口。主消费、漏斗和调试不得各自复制 Edge 交接判定。
/// </summary>
public static class EnemyFlowFieldPathReader
{
    /// <summary>
    /// 按 CurrentPath 读取下一格。Edge 路径在当前格已经到达边缘入口时，
    /// 直接用保留的 TargetIndex 读取 Direct 场，作为 AI Path 更新的消费端守卫。
    /// </summary>
    public static bool TryReadNextCell(
        in EnemyAIPath path,
        int bodyType,
        int currentCellId,
        FlowFieldService flowFields,
        out int nextCellId)
    {
        nextCellId = -1;
        if (flowFields == null || !path.HasValue || currentCellId < 0)
            return false;

        if (!path.HasEdge)
        {
            return flowFields.TryGetDirectNext(
                path.TargetIndex,
                bodyType,
                currentCellId,
                out nextCellId);
        }

        if (flowFields.IsSourceEdgeCell(
                path.EdgeBandId,
                bodyType,
                currentCellId))
        {
            return flowFields.TryGetDirectNext(
                path.TargetIndex,
                bodyType,
                currentCellId,
                out nextCellId);
        }

        return flowFields.TryGetEdgeIngressNext(
            path.EdgeBandId,
            bodyType,
            currentCellId,
            out nextCellId);
    }
}
