using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// 边缘带采样、多圈源格扫描与运行时源元数据刷新。
/// <see cref="TryBuild"/> 只在初始化/源配置变更时重建成员；高度变化只调用
/// <see cref="RebuildConnectionTargets"/> 与 <see cref="RebuildSeedPriorities"/>，
/// 不重扫源格身份。
/// </summary>
public static class FlowFieldSourceBuilder
{
    #region Result, Edge Scan and Initial Source Discovery

    public sealed class Result
    {
        public readonly List<int> RimCells = new List<int>(64);
        public readonly HashSet<int> RimCellSet = new HashSet<int>();
        public readonly List<int> SourceCells = new List<int>(256);
        public readonly HashSet<int> SourceCellSet = new HashSet<int>();
        public readonly List<int> SourceRimCells = new List<int>(256);
        public readonly List<float> SourceRimDistances = new List<float>(256);
        public readonly List<int> SourceHeightDeficitsCm = new List<int>(256);
        public readonly List<int> SourceRimDistanceSteps = new List<int>(256);
        public readonly List<int> ConnectionTargets = new List<int>(64);
        public readonly HashSet<int> ConnectionTargetSet = new HashSet<int>();
        public readonly List<FlowFieldSourceSeed> Seeds = new List<FlowFieldSourceSeed>(256);
        public int[] PriorityOrder = System.Array.Empty<int>();
        public long[] WeightedPriorityCosts = System.Array.Empty<long>();
        public int ScanHitRing = -1;
        public string ScanLog;
    }

    public static bool TryBuild(
        ArenaHeightfield heightfield,
        FlowFieldEdgeBandDefinition definition,
        out Result result,
        out string error)
    {
        result = new Result();
        error = null;

        if (heightfield == null || !heightfield.IsReady)
        {
            error = "高度场未就绪";
            return false;
        }

        if (definition.edgeFrom == null)
        {
            result.ScanLog = "未配置 edgeFrom，仅创建直达场";
            return true;
        }

        HeightfieldGeometry geo = heightfield.Geometry;
        NativeArray<byte> payload = heightfield.Payload;
        int k = geo.slotCapacity;

        Vector3 a = definition.edgeFrom.position;
        Vector3 b = definition.edgeTo != null ? definition.edgeTo.position : a;
        float length = Vector3.Distance(a, b);
        float sampleStep = definition.edgeSampleStep > 0.01f
            ? definition.edgeSampleStep
            : heightfield.CellSpacing;
        int sampleCount = Mathf.Max(1, Mathf.CeilToInt(length / sampleStep) + 1);
        HashSet<int> rimSet = result.RimCellSet;

        for (int i = 0; i < sampleCount; i++)
        {
            Vector3 point = sampleCount == 1
                ? a
                : Vector3.Lerp(a, b, i / (float)(sampleCount - 1));
            if (!heightfield.TrySnapNearest(
                    point, definition.edgeSnapRadius, -1, out int rimCell, out _))
                continue;
            if (rimSet.Add(rimCell)) result.RimCells.Add(rimCell);
        }

        if (result.RimCells.Count == 0)
        {
            error = "边缘带没有吸附到任何格";
            return false;
        }

        int referenceY = int.MaxValue;
        for (int i = 0; i < result.RimCells.Count; i++)
        {
            int cell = result.RimCells[i];
            int col = HeightfieldKernels.ColOf(cell, k);
            int y = HeightfieldKernels.SlotYAt(
                payload, col, HeightfieldKernels.SlotOf(cell, k), geo.columnStride);
            referenceY = Mathf.Min(referenceY, y);
        }

        int dropFixed = Mathf.Max(0, Mathf.RoundToInt(
            definition.sourceDropThreshold / heightfield.HeightStep));
        int referenceLow = referenceY - dropFixed;
        var scannedColumns = new HashSet<int>();
        var sourceSet = new HashSet<int>();
        int scanEndRing = Mathf.Max(1, definition.sourceFirstSearchRings);

        for (int ring = 1; ring <= scanEndRing; ring++)
        {
            int addedBefore = result.SourceCells.Count;
            for (int rimIndex = 0; rimIndex < result.RimCells.Count; rimIndex++)
            {
                int rimColumn = HeightfieldKernels.ColOf(result.RimCells[rimIndex], k);
                int row = HeightfieldKernels.PlayableRowOf(rimColumn, geo.columnsPerRow);
                int q = HeightfieldKernels.AxialQ(
                    row, HeightfieldKernels.PlayableColOf(rimColumn, geo.columnsPerRow));

                for (int dq = -ring; dq <= ring; dq++)
                {
                    int lo = Mathf.Max(-ring, -dq - ring);
                    int hi = Mathf.Min(ring, -dq + ring);
                    for (int dr = lo; dr <= hi; dr++)
                    {
                        if (Mathf.Max(Mathf.Abs(dq), Mathf.Abs(dq + dr), Mathf.Abs(dr)) != ring)
                            continue;

                        int candidateRow = row + dr;
                        int candidateColumn = HeightfieldKernels.OffsetColumn(candidateRow, q + dq);
                        if (candidateRow < -1 || candidateRow > geo.playableRows ||
                            candidateColumn < -1 || candidateColumn > geo.playableColumns)
                            continue;

                        int candidateColumnIndex = HeightfieldKernels.ColumnOf(
                            candidateRow, candidateColumn, geo.columnsPerRow);
                        if (!IsSourceDirectionAllowed(
                                heightfield, definition, candidateColumnIndex, k, geo))
                            continue;
                        if (!scannedColumns.Add(candidateColumnIndex)) continue;

                        int count = HeightfieldKernels.CountAt(
                            payload, candidateColumnIndex, geo.columnStride);
                        int bestSlot = -1;
                        int bestY = int.MinValue;
                        for (int slot = 0; slot < count; slot++)
                        {
                            int y = HeightfieldKernels.SlotYAt(
                                payload, candidateColumnIndex, slot, geo.columnStride);
                            if (y > referenceLow) continue;
                            if (y > bestY)
                            {
                                bestY = y;
                                bestSlot = slot;
                            }
                        }

                        if (bestSlot < 0) continue;
                        int sourceCell = HeightfieldKernels.CellId(
                            candidateColumnIndex, bestSlot, k);
                        if (sourceSet.Add(sourceCell))
                        {
                            result.SourceCells.Add(sourceCell);
                            result.SourceCellSet.Add(sourceCell);
                        }
                    }
                }
            }

            int added = result.SourceCells.Count - addedBefore;
            if (result.ScanHitRing < 0 && added > 0)
            {
                result.ScanHitRing = ring;
                scanEndRing = Mathf.Min(
                    24, ring + Mathf.Max(1, definition.sourceBandRingCount) - 1);
            }
        }

        result.ScanLog = string.Format(
            "边缘格 {0}，源格 {1}，首圈 {2}，扫描到圈 {3}",
            result.RimCells.Count, result.SourceCells.Count,
            result.ScanHitRing, scanEndRing);

        for (int i = 0; i < result.SourceCells.Count; i++)
        {
            int sourceCell = result.SourceCells[i];
            int rimCell = FindNearestRimCell(heightfield, result.RimCells, sourceCell, k, geo);
            float distance = HorizontalDistance(heightfield, sourceCell, rimCell, k, geo);
            int sourceY = SlotY(heightfield, sourceCell, k, geo);
            int rimY = SlotY(heightfield, rimCell, k, geo);
            int deficitCm = Mathf.RoundToInt(
                heightfield.FixedToWorld(Mathf.Max(0, rimY - sourceY)) * 100f);
            int rimSteps = Mathf.Max(0, Mathf.RoundToInt(
                distance / Mathf.Max(0.001f, heightfield.CellSpacing)));

            result.SourceRimCells.Add(rimCell);
            result.SourceRimDistances.Add(distance);
            result.SourceHeightDeficitsCm.Add(deficitCm);
            result.SourceRimDistanceSteps.Add(rimSteps);
        }

        if (result.SourceCells.Count == 0)
        {
            error = string.Format(
                "{0} 圈内没有找到满足 sourceDropThreshold 的源格",
                definition.sourceFirstSearchRings);
            return false;
        }

        result.PriorityOrder = new int[result.SourceCells.Count];
        result.WeightedPriorityCosts = new long[result.SourceCells.Count];
        RebuildConnectionTargets(heightfield, definition, result);
        RebuildSeedPriorities(heightfield, definition, result);
        return true;
    }

    #endregion

    #region Runtime Source Metadata Refresh

    /// <summary>Tester 同口径：边缘带中可站立格；站不住时取邻列同层可站立格。</summary>
    public static void RebuildConnectionTargets(
        ArenaHeightfield heightfield,
        FlowFieldEdgeBandDefinition definition,
        Result data)
    {
        data.ConnectionTargets.Clear();
        data.ConnectionTargetSet.Clear();
        if (heightfield == null || !heightfield.IsReady || data.RimCells.Count == 0)
            return;

        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        int moveOffset = heightfield.MoveBitsByteOffset(definition.bodyType);
        for (int i = 0; i < data.RimCells.Count; i++)
        {
            int rim = data.RimCells[i];
            if (HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits, moveOffset, rim))
            {
                AddConnectionTarget(data, rim);
                continue;
            }

            int rimColumn = HeightfieldKernels.ColOf(rim, k);
            int rimY = SlotY(heightfield, rim, k, geo);
            bool shifted = HeightfieldKernels.RowShifted(
                rimColumn / geo.columnsPerRow);
            for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
            {
                int neighbour = rimColumn + HeightfieldKernels.DirectionColumnOffset(
                    shifted, direction, geo.columnsPerRow);
                if (neighbour < 0 || neighbour >= geo.columnCount) continue;
                int count = HeightfieldKernels.CountAt(
                    heightfield.Payload, neighbour, geo.columnStride);
                for (int slot = 0; slot < count; slot++)
                {
                    int y = HeightfieldKernels.SlotYAt(
                        heightfield.Payload, neighbour, slot, geo.columnStride);
                    if (Mathf.Abs(y - rimY) > geo.climbFixed) continue;
                    int cell = HeightfieldKernels.CellId(neighbour, slot, k);
                    if (!HeightfieldKernels.MoveableBit(
                            heightfield.MoveBits, moveOffset, cell))
                        continue;
                    AddConnectionTarget(data, cell);
                }
            }
        }
    }

    private static void AddConnectionTarget(Result data, int cell)
    {
        if (data.ConnectionTargetSet.Add(cell))
            data.ConnectionTargets.Add(cell);
    }

    /// <summary>高度变化后只重算固定源格的权重与排序，不重扫成员。</summary>
    public static void RebuildSeedPriorities(
        ArenaHeightfield heightfield,
        FlowFieldEdgeBandDefinition definition,
        Result data)
    {
        int count = data.SourceCells.Count;
        data.Seeds.Clear();
        if (count == 0) return;

        int k = heightfield.Geometry.slotCapacity;
        for (int i = 0; i < count; i++)
        {
            int sourceCell = data.SourceCells[i];
            int rimCell = data.SourceRimCells[i];
            int sourceY = SlotY(heightfield, sourceCell, k, heightfield.Geometry);
            int rimY = SlotY(heightfield, rimCell, k, heightfield.Geometry);
            int deficitCm = Mathf.RoundToInt(
                heightfield.FixedToWorld(Mathf.Max(0, rimY - sourceY)) * 100f);
            float distance = HorizontalDistance(
                heightfield, sourceCell, rimCell, k, heightfield.Geometry);
            int rimSteps = Mathf.Max(0, Mathf.RoundToInt(
                distance / Mathf.Max(0.001f, heightfield.CellSpacing)));

            data.SourceHeightDeficitsCm[i] = deficitCm;
            data.SourceRimDistances[i] = distance;
            data.SourceRimDistanceSteps[i] = rimSteps;
            data.WeightedPriorityCosts[i] =
                (long)deficitCm * definition.sourceHeightWeight +
                (long)rimSteps * definition.sourceRimDistanceWeight;
        }

        int[] indices = data.PriorityOrder;
        for (int i = 0; i < count; i++) indices[i] = i;

        // 源格数量很小；插入排序避免 Sort 的比较委托分配。
        for (int i = 1; i < count; i++)
        {
            int current = indices[i];
            int j = i - 1;
            while (j >= 0 &&
                   CompareSourcePriority(
                       heightfield, definition, data, indices[j], current, k) > 0)
            {
                indices[j + 1] = indices[j];
                j--;
            }
            indices[j + 1] = current;
        }

        int priorityRank = 0;
        for (int rank = 0; rank < count; rank++)
        {
            int fileIndex = indices[rank];
            if (rank > 0 &&
                CompareSourcePriority(
                    heightfield, definition, data,
                    indices[rank - 1], fileIndex, k) != 0)
            {
                priorityRank++;
            }
            data.Seeds.Add(new FlowFieldSourceSeed
            {
                SourceCell = data.SourceCells[fileIndex],
                RimCell = data.SourceRimCells[fileIndex],
                RimDistance = data.SourceRimDistances[fileIndex],
                HeightDeficitCentimeters = data.SourceHeightDeficitsCm[fileIndex],
                RimDistanceSteps = data.SourceRimDistanceSteps[fileIndex],
                PriorityRank = priorityRank,
                // 优先级只推导终止源格；Source 场始终以根集合输出单 NextCell。
                SeedCost = 0,
            });
        }
    }

    private static int CompareSourcePriority(
        ArenaHeightfield heightfield,
        FlowFieldEdgeBandDefinition definition,
        Result data,
        int a,
        int b,
        int k)
    {
        if (definition.sourcePriorityMode == FlowSourcePriorityMode.IntegerWeighted)
        {
            return data.WeightedPriorityCosts[a].CompareTo(
                data.WeightedPriorityCosts[b]);
        }

        int sourceA = data.SourceCells[a];
        int sourceB = data.SourceCells[b];
        int ya = SlotY(heightfield, sourceA, k, heightfield.Geometry);
        int yb = SlotY(heightfield, sourceB, k, heightfield.Geometry);
        int cmp = yb.CompareTo(ya);
        if (cmp != 0) return cmp;
        return data.SourceRimDistanceSteps[a].CompareTo(
            data.SourceRimDistanceSteps[b]);
    }

    #endregion

    #region Direction and Geometry Helpers

    private static bool IsSourceDirectionAllowed(
        ArenaHeightfield heightfield,
        FlowFieldEdgeBandDefinition definition,
        int candidateColumn,
        int k,
        HeightfieldGeometry geo)
    {
        if (!definition.limitSourceSearchDirection ||
            definition.sourceSearchHalfAngleDegrees >= 179.9f)
            return true;
        if (!TryResolveDirection(definition, out Vector3 direction3))
            return true;

        Vector2 direction = new Vector2(direction3.x, direction3.z).normalized;
        Vector2 side = new Vector2(-direction.y, direction.x);
        Vector2 origin = heightfield.OriginXZ;
        float spacing = heightfield.CellSpacing;
        float rowPitch = heightfield.RowPitch;
        int candidateRow = HeightfieldKernels.PlayableRowOf(candidateColumn, geo.columnsPerRow);
        int candidateCol = HeightfieldKernels.PlayableColOf(candidateColumn, geo.columnsPerRow);
        float2 candidateXZ = HeightfieldKernels.ColumnCenterXZ(
            candidateRow, candidateCol, origin.x, origin.y, spacing, rowPitch);

        Vector3 edgeA = definition.edgeFrom.position;
        Vector3 edgeB = definition.edgeTo != null ? definition.edgeTo.position : edgeA;
        Vector3 edgeMid3 = (edgeA + edgeB) * 0.5f;
        Vector2 edgeMid = new Vector2(edgeMid3.x, edgeMid3.z);
        Vector2 offset = new Vector2(
            candidateXZ.x - edgeMid.x, candidateXZ.y - edgeMid.y);

        float forward = Vector2.Dot(offset, direction);
        // 允许边缘带自身所在的一圈中心点，超出后只向指定方向搜索。
        if (forward < -spacing * 0.55f) return false;

        float baseHalfWidth = new Vector2(
            edgeB.x - edgeA.x, edgeB.z - edgeA.z).magnitude * 0.5f;
        float halfWidth = baseHalfWidth +
                          Mathf.Tan(definition.sourceSearchHalfAngleDegrees * Mathf.Deg2Rad) *
                          Mathf.Max(0f, forward);
        float lateral = Mathf.Abs(Vector2.Dot(offset, side));
        return lateral <= halfWidth + 1e-4f;
    }

    private static bool TryResolveDirection(
        FlowFieldEdgeBandDefinition definition,
        out Vector3 direction)
    {
        if (definition.sourceDirectionMode != FlowSourceDirectionMode.WorldDirection &&
            definition.edgeFrom != null && definition.edgeTo != null)
        {
            Vector3 tangent = definition.edgeTo.position - definition.edgeFrom.position;
            tangent.y = 0f;
            if (tangent.sqrMagnitude > 1e-8f)
            {
                direction = Vector3.Cross(Vector3.up, tangent.normalized).normalized;
                if (definition.sourceDirectionMode == FlowSourceDirectionMode.EdgeNormalLeft)
                    direction = -direction;
                return true;
            }
        }

        direction = new Vector3(
            definition.sourceSearchDirection.x, 0f, definition.sourceSearchDirection.z);
        if (direction.sqrMagnitude <= 1e-8f) return false;
        direction.Normalize();
        return true;
    }

    private static int FindNearestRimCell(
        ArenaHeightfield heightfield,
        List<int> rimCells,
        int sourceCell,
        int k,
        HeightfieldGeometry geo)
    {
        Vector3 source = CellWorld(heightfield, sourceCell, k, geo);
        int best = rimCells[0];
        float bestSqr = float.MaxValue;
        for (int i = 0; i < rimCells.Count; i++)
        {
            Vector3 rim = CellWorld(heightfield, rimCells[i], k, geo);
            float dx = rim.x - source.x;
            float dz = rim.z - source.z;
            float sqr = dx * dx + dz * dz;
            if (sqr >= bestSqr) continue;
            bestSqr = sqr;
            best = rimCells[i];
        }
        return best;
    }

    private static float HorizontalDistance(
        ArenaHeightfield heightfield,
        int a,
        int b,
        int k,
        HeightfieldGeometry geo)
    {
        Vector3 pa = CellWorld(heightfield, a, k, geo);
        Vector3 pb = CellWorld(heightfield, b, k, geo);
        float dx = pa.x - pb.x;
        float dz = pa.z - pb.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    public static Vector3 CellWorld(
        ArenaHeightfield heightfield,
        int cellId,
        int k,
        HeightfieldGeometry geo)
    {
        if (heightfield == null || !heightfield.IsReady || k <= 0 ||
            geo.columnsPerRow <= 0 || geo.columnCount <= 0 ||
            cellId < 0 || cellId >= geo.columnCount * k)
            return Vector3.zero;

        int col = HeightfieldKernels.ColOf(cellId, k);
        int slot = HeightfieldKernels.SlotOf(cellId, k);
        int count = HeightfieldKernels.CountAt(
            heightfield.Payload, col, geo.columnStride);
        if (slot < 0 || slot >= count) return Vector3.zero;
        int row = HeightfieldKernels.PlayableRowOf(col, geo.columnsPerRow);
        int column = HeightfieldKernels.PlayableColOf(col, geo.columnsPerRow);
        Vector2 origin = heightfield.OriginXZ;
        float2 xz = HeightfieldKernels.ColumnCenterXZ(
            row, column, origin.x, origin.y, heightfield.CellSpacing, heightfield.RowPitch);
        int y = HeightfieldKernels.SlotYAt(
            heightfield.Payload, col, slot, geo.columnStride);
        return new Vector3(xz.x, heightfield.FixedToWorld(y), xz.y);
    }

    private static int SlotY(
        ArenaHeightfield heightfield,
        int cellId,
        int k,
        HeightfieldGeometry geo)
    {
        return HeightfieldKernels.SlotYAt(
            heightfield.Payload,
            HeightfieldKernels.ColOf(cellId, k),
            HeightfieldKernels.SlotOf(cellId, k),
            geo.columnStride);
    }

    #endregion
}
