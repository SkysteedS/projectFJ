using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

#region Build Phases and Graph Kernels

/// <summary>流场构建器的可持久化状态。</summary>
public enum FlowBuildPhase
{
    Reset = 0,
    Seed = 1,
    Dijkstra = 2,
    BuildForest = 3,
    Done = 4,
    Failed = 5,
}

/// <summary>
/// 流场图转移与单字段分片构建内核。所有耗时循环都 Burst 编译。
///
/// 一个 Job 只写自己字段的 Candidate 缓冲；多个目标/体型字段可把各自的同一 Job 并行调度。
/// </summary>
public static class FlowFieldKernels
{
    public const long InfiniteCost = long.MaxValue / 4;

    [BurstCompile]
    private static int FallDq(int direction)
    {
        switch (direction)
        {
            case 0: return 1;
            case 1: return -1;
            case 2: return 1;
            case 3: return 0;
            case 4: return 0;
            default: return -1;
        }
    }

    [BurstCompile]
    private static int FallDr(int direction)
    {
        switch (direction)
        {
            case 0: return 0;
            case 1: return 0;
            case 2: return -1;
            case 3: return -1;
            case 4: return 1;
            default: return 1;
        }
    }

    [BurstCompile]
    public static bool TryDirectTransition(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int toCell,
        bool requireFromMoveable)
    {
        if (fromCell < 0 || toCell < 0 ||
            fromCell >= mask.Length || toCell >= mask.Length)
            return false;
        if ((requireFromMoveable &&
             !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, fromCell)) ||
            !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, toCell))
            return false;

        int k = geo.slotCapacity;
        int fromCol = HeightfieldKernels.ColOf(fromCell, k);
        int toCol = HeightfieldKernels.ColOf(toCell, k);
        int toSlot = HeightfieldKernels.SlotOf(toCell, k);
        bool shifted = HeightfieldKernels.RowShifted(fromCol / geo.columnsPerRow);
        ulong bits = mask[fromCell];
        for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
        {
            if (fromCol + HeightfieldKernels.DirectionColumnOffset(
                    shifted, d, geo.columnsPerRow) != toCol)
                continue;
            return (bits & (1UL << (HeightfieldKernels.DirectionBitBase(d) + toSlot))) != 0;
        }
        return false;
    }

    /// <summary>
    /// 该方向是否存在至少一个同时满足几何掩码、两端 MoveBits 与体型足迹的落点。
    /// 这是避障边界使用的身体级方向查询。
    /// </summary>
    [BurstCompile]
    public static bool HasReachableDirectionForBody(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int direction,
        bool requireFromMoveable)
    {
        if (fromCell < 0 || fromCell >= mask.Length ||
            direction < 0 ||
            direction >= HeightfieldKernels.DirectionCount)
            return false;
        if (requireFromMoveable &&
            !HeightfieldKernels.MoveableBit(
                moveBits, moveByteOffset, fromCell))
            return false;

        int k = geo.slotCapacity;
        int fromCol = HeightfieldKernels.ColOf(fromCell, k);
        bool shifted = HeightfieldKernels.RowShifted(
            fromCol / geo.columnsPerRow);
        int neighborCol =
            fromCol + HeightfieldKernels.DirectionColumnOffset(
                shifted, direction, geo.columnsPerRow);
        if (neighborCol < 0 || neighborCol >= geo.columnCount)
            return false;

        int neighborCount = HeightfieldKernels.CountAt(
            payload, neighborCol, geo.columnStride);
        for (int slot = 0; slot < neighborCount; slot++)
        {
            int toCell = HeightfieldKernels.CellId(
                neighborCol, slot, k);
            if (TryDirectTransition(
                    payload,
                    mask,
                    moveBits,
                    geo,
                    moveByteOffset,
                    fromCell,
                    toCell,
                    requireFromMoveable))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 解析一条实际逻辑转移对应的六方向。Direct 先匹配邻列；如果启用了 fall-hop，
    /// 再匹配该方向最终的合法落点。fall-hop 仅在邻接落点不可达时成立。
    /// 只用于当前 Path 的真实 NextCell，不做旁路猜测。
    /// </summary>
    [BurstCompile]
    public static bool TryGetLogicalTransitionDirection(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int toCell,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        bool requireFromMoveable,
        out int direction,
        out bool usesFallHop)
    {
        direction = -1;
        usesFallHop = false;
        if (fromCell < 0 || toCell < 0 ||
            fromCell >= mask.Length || toCell >= mask.Length)
            return false;

        int k = geo.slotCapacity;
        int fromCol = HeightfieldKernels.ColOf(fromCell, k);
        int toCol = HeightfieldKernels.ColOf(toCell, k);
        bool shifted = HeightfieldKernels.RowShifted(
            fromCol / geo.columnsPerRow);

        for (int d = 0;
             d < HeightfieldKernels.DirectionCount;
             d++)
        {
            int neighborCol =
                fromCol + HeightfieldKernels.DirectionColumnOffset(
                    shifted, d, geo.columnsPerRow);
            if (neighborCol != toCol)
                continue;
            if (!TryDirectTransition(
                    payload,
                    mask,
                    moveBits,
                    geo,
                    moveByteOffset,
                    fromCell,
                    toCell,
                    requireFromMoveable))
                continue;

            direction = d;
            return true;
        }

        if (!useFallHops)
            return false;
        int maxSteps = math.max(1, fallHopMaxSteps);
        for (int d = 0;
             d < HeightfieldKernels.DirectionCount;
             d++)
        {
            int landing = FallHopLanding(
                payload,
                mask,
                moveBits,
                geo,
                moveByteOffset,
                fromCell,
                d,
                maxSteps,
                fallHopNeedsDrop,
                fallHopMinDropFixed,
                requireFromMoveable);
            if (landing != toCell)
                continue;

            direction = d;
            usesFallHop = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 从当前格到目标格所在列的轴向射线解析六方向。用于多格 fall-hop 的消费侧兜底：
    /// 目标格已经由流场返回，因此方向可由两格的轴向坐标唯一确定，不依赖逐格落点复核。
    /// </summary>
    [BurstCompile]
    public static bool TryGetCellRayDirection(
        HeightfieldGeometry geo,
        int fromCell,
        int toCell,
        out int direction)
    {
        direction = -1;
        if (fromCell < 0 || toCell < 0 ||
            fromCell == toCell ||
            fromCell >= geo.columnCount * geo.slotCapacity ||
            toCell >= geo.columnCount * geo.slotCapacity)
            return false;

        int k = geo.slotCapacity;
        int fromCol = HeightfieldKernels.ColOf(fromCell, k);
        int toCol = HeightfieldKernels.ColOf(toCell, k);
        int fromRow = HeightfieldKernels.PlayableRowOf(
            fromCol, geo.columnsPerRow);
        int toRow = HeightfieldKernels.PlayableRowOf(
            toCol, geo.columnsPerRow);
        int fromQ = HeightfieldKernels.AxialQ(
            fromRow,
            HeightfieldKernels.PlayableColOf(
                fromCol, geo.columnsPerRow));
        int toQ = HeightfieldKernels.AxialQ(
            toRow,
            HeightfieldKernels.PlayableColOf(
                toCol, geo.columnsPerRow));

        int dq = toQ - fromQ;
        int dr = toRow - fromRow;
        int steps = math.max(math.abs(dq), math.abs(dr));
        if (steps <= 0)
            return false;

        int unitQ = dq / steps;
        int unitR = dr / steps;
        if (unitQ * steps != dq || unitR * steps != dr)
            return false;

        for (int d = 0;
             d < HeightfieldKernels.DirectionCount;
             d++)
        {
            if (FallDq(d) != unitQ || FallDr(d) != unitR)
                continue;
            direction = d;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 沿同方向寻找第一个可站立落点。所有候选面统一相对起跳面判断，
    /// 不允许高过起点；中间不可站立列可轻微起伏。最终落点需满足独立的
    /// 最小净落差与最大下落阈值。
    /// </summary>
    [BurstCompile]
    public static int FallHopLanding(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int direction,
        int maxSteps,
        bool needsDrop,
        int minDropFixed,
        bool requireFromMoveable)
    {
        if (fromCell < 0 || fromCell >= mask.Length || maxSteps <= 0) return -1;
        if (requireFromMoveable &&
            !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, fromCell))
            return -1;

        // 同一方向只要有普通邻接落点，就不能越过它做 fall-hop。
        // 这条规则放在统一转移内核里，流场构图与消费侧自然保持一致。
        if (HasReachableDirectionForBody(
                payload,
                mask,
                moveBits,
                geo,
                moveByteOffset,
                fromCell,
                direction,
                requireFromMoveable))
            return -1;

        int k = geo.slotCapacity;
        int curCol = HeightfieldKernels.ColOf(fromCell, k);
        int curSlot = HeightfieldKernels.SlotOf(fromCell, k);
        int startY = HeightfieldKernels.SlotYAt(payload, curCol, curSlot, geo.columnStride);
        int row = HeightfieldKernels.PlayableRowOf(curCol, geo.columnsPerRow);
        int q = HeightfieldKernels.AxialQ(
            row, HeightfieldKernels.PlayableColOf(curCol, geo.columnsPerRow));

        for (int step = 1; step <= maxSteps; step++)
        {
            q += FallDq(direction);
            row += FallDr(direction);
            if (row < -1 || row > geo.playableRows) return -1;
            int column = HeightfieldKernels.OffsetColumn(row, q);
            if (column < -1 || column > geo.playableColumns) return -1;

            int nextCol = HeightfieldKernels.ColumnOf(row, column, geo.columnsPerRow);
            int count = HeightfieldKernels.CountAt(payload, nextCol, geo.columnStride);
            if (count == 0) return -1;

            int targetSlot = -1;
            int targetY = int.MinValue;
            for (int slot = 0; slot < count; slot++)
            {
                int y = HeightfieldKernels.SlotYAt(payload, nextCol, slot, geo.columnStride);
                // 后续候选统一与跨格落起点比较。中间列只负责保持同方向转移连续，
                // 不要求地表面逐格单调下降；轻微起伏仍属于同一次下落。
                if (y > startY) continue;
                if (y > targetY)
                {
                    targetY = y;
                    targetSlot = slot;
                }
            }
            if (targetSlot < 0) return -1;

            int totalDrop = startY - targetY;
            if (totalDrop > geo.dropFixed) return -1;

            int curCell = HeightfieldKernels.CellId(curCol, curSlot, k);
            if ((mask[curCell] &
                 (1UL << (HeightfieldKernels.DirectionBitBase(direction) + targetSlot))) == 0)
                return -1;

            int landing = HeightfieldKernels.CellId(nextCol, targetSlot, k);
            if (HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, landing))
            {
                int requiredDrop = needsDrop ? math.max(0, minDropFixed) : 0;
                if (totalDrop < requiredDrop) return -1;
                return landing;
            }

            curCol = nextCol;
            curSlot = targetSlot;
        }
        return -1;
    }

    [BurstCompile]
    public static bool TryLogicalTransition(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int toCell,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        bool requireFromMoveable)
    {
        if (fromCell < 0 || toCell < 0 ||
            (requireFromMoveable &&
             !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, fromCell)) ||
            !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, toCell))
            return false;
        if (TryDirectTransition(
                payload, mask, moveBits, geo, moveByteOffset,
                fromCell, toCell, requireFromMoveable))
            return true;
        if (!useFallHops) return false;

        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            int landing = FallHopLanding(
                payload, mask, moveBits, geo, moveByteOffset,
                fromCell, direction, fallHopMaxSteps, fallHopNeedsDrop,
                fallHopMinDropFixed,
                requireFromMoveable);
            if (landing == toCell) return true;
        }
        return false;
    }

    [BurstCompile]
    public static int LogicalOutgoingCandidate(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        int fromCell,
        int direction,
        int slot,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        bool requireFromMoveable)
    {
        if (fromCell < 0 || fromCell >= mask.Length) return -1;
        if (requireFromMoveable &&
            !HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, fromCell))
            return -1;
        int k = geo.slotCapacity;
        int fromCol = HeightfieldKernels.ColOf(fromCell, k);
        bool shifted = HeightfieldKernels.RowShifted(fromCol / geo.columnsPerRow);
        int targetCol = fromCol + HeightfieldKernels.DirectionColumnOffset(
            shifted, direction, geo.columnsPerRow);
        if (targetCol < 0 || targetCol >= geo.columnCount) return -1;

        int direct = targetCol * k + slot;
        if (TryDirectTransition(
                payload, mask, moveBits, geo, moveByteOffset,
                fromCell, direct, requireFromMoveable))
            return direct;

        if (!useFallHops) return -1;
        return FallHopLanding(
            payload, mask, moveBits, geo, moveByteOffset,
            fromCell, direction, fallHopMaxSteps, fallHopNeedsDrop,
            fallHopMinDropFixed,
            requireFromMoveable);
    }

    [BurstCompile]
    public static void RelaxPredecessors(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geo,
        int moveByteOffset,
        NativeArray<long> cost,
        NativeArray<int> nextCell,
        NativeArray<int> sourceCell,
        NativeArray<int> firstChild,
        NativeArray<int> nextSibling,
        NativeArray<int> prevSibling,
        NativeArray<int> heap,
        NativeArray<int> heapPosition,
        NativeArray<int> heapCount,
        int reachedCell,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        bool maintainTree,
        bool requireFromMoveable,
        NativeArray<ulong> allowedBits,
        bool limitToAllowedCells)
    {
        int k = geo.slotCapacity;
        long reachedCost = cost[reachedCell];
        if (reachedCost >= InfiniteCost) return;
        long relaxedCost = reachedCost + 1L;
        if (relaxedCost >= InfiniteCost) relaxedCost = InfiniteCost;

        int reachedCol = HeightfieldKernels.ColOf(reachedCell, k);
        bool reachedShifted = HeightfieldKernels.RowShifted(
            reachedCol / geo.columnsPerRow);

        // 普通相邻反向边：检查候选前驱自己的出边。
        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            int predecessorCol = reachedCol + HeightfieldKernels.DirectionColumnOffset(
                reachedShifted, direction, geo.columnsPerRow);
            if (predecessorCol < 0 || predecessorCol >= geo.columnCount) continue;

            bool predecessorShifted = HeightfieldKernels.RowShifted(
                predecessorCol / geo.columnsPerRow);
            int destinationDirection = -1;
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                if (predecessorCol + HeightfieldKernels.DirectionColumnOffset(
                        predecessorShifted, d, geo.columnsPerRow) != reachedCol)
                    continue;
                destinationDirection = d;
                break;
            }
            if (destinationDirection < 0) continue;

            for (int slot = 0; slot < k; slot++)
            {
                int predecessor = predecessorCol * k + slot;
                // 复用与正向消费完全相同的转移内核：
                // LandingMoveableOnly 必须在这里检查 reachedCell 这一落点可移动；
                // BothEndsMoveable 还同时检查 predecessor。
                if (!TryDirectTransition(
                        payload, mask, moveBits, geo, moveByteOffset,
                        predecessor, reachedCell, requireFromMoveable))
                    continue;
                if (!IsAllowedCell(
                        predecessor, allowedBits, limitToAllowedCells))
                    continue;
                TryRelax(
                    relaxedCost, reachedCell,
                    predecessor, cost, nextCell, sourceCell,
                    firstChild, nextSibling, prevSibling,
                    heap, heapPosition, heapCount, maintainTree);
            }
        }

        if (!useFallHops) return;

        // 跨格落的起点必然位于落点同一方向直线上。
        int reachedRow = HeightfieldKernels.PlayableRowOf(reachedCol, geo.columnsPerRow);
        int reachedQ = HeightfieldKernels.AxialQ(
            reachedRow, HeightfieldKernels.PlayableColOf(reachedCol, geo.columnsPerRow));

        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            for (int step = 1; step <= fallHopMaxSteps; step++)
            {
                int row = reachedRow - step * FallDr(direction);
                int q = reachedQ - step * FallDq(direction);
                if (row < -1 || row > geo.playableRows) break;
                int candidateColumn = HeightfieldKernels.OffsetColumn(row, q);
                if (candidateColumn < -1 || candidateColumn > geo.playableColumns) break;
                int predecessorCol = HeightfieldKernels.ColumnOf(
                    row, candidateColumn, geo.columnsPerRow);

                for (int slot = 0; slot < k; slot++)
                {
                    int predecessor = predecessorCol * k + slot;
                    if (requireFromMoveable &&
                        !HeightfieldKernels.MoveableBit(
                            moveBits, moveByteOffset, predecessor))
                        continue;
                    if (!IsAllowedCell(
                            predecessor, allowedBits, limitToAllowedCells))
                        continue;
                    int landing = FallHopLanding(
                        payload, mask, moveBits, geo, moveByteOffset,
                        predecessor, direction, fallHopMaxSteps,
                        fallHopNeedsDrop, fallHopMinDropFixed,
                        requireFromMoveable);
                    if (landing != reachedCell) continue;
                    TryRelax(
                        relaxedCost, reachedCell,
                        predecessor, cost, nextCell, sourceCell,
                        firstChild, nextSibling, prevSibling,
                        heap, heapPosition, heapCount, maintainTree);
                }
            }
        }
    }

    private static bool IsAllowedCell(
        int cell,
        NativeArray<ulong> allowedBits,
        bool limitToAllowedCells)
    {
        if (!limitToAllowedCells) return true;
        if (cell < 0 || !allowedBits.IsCreated) return false;
        int word = cell >> 6;
        return word < allowedBits.Length &&
               (allowedBits[word] & (1UL << (cell & 63))) != 0;
    }

    [BurstCompile]
    public static void TryRelax(
        long candidateCost,
        int parentCell,
        int cell,
        NativeArray<long> cost,
        NativeArray<int> nextCell,
        NativeArray<int> sourceCell,
        NativeArray<int> firstChild,
        NativeArray<int> nextSibling,
        NativeArray<int> prevSibling,
        NativeArray<int> heap,
        NativeArray<int> heapPosition,
        NativeArray<int> heapCount,
        bool maintainTree)
    {
        if (cell < 0 || cell >= cost.Length) return;
        if (nextCell[cell] < 0 && sourceCell[cell] == cell) return;
        if (cost[cell] <= candidateCost) return;

        if (maintainTree)
            DetachChild(cell, nextCell, firstChild, nextSibling, prevSibling);

        cost[cell] = candidateCost;
        nextCell[cell] = parentCell;
        sourceCell[cell] = sourceCell[parentCell];
        if (maintainTree)
            AttachChild(cell, parentCell, firstChild, nextSibling, prevSibling);
        HeapPushOrDecrease(cell, cost, heap, heapPosition, heapCount);
    }

    [BurstCompile]
    public static void DetachChild(
        int child,
        NativeArray<int> nextCell,
        NativeArray<int> firstChild,
        NativeArray<int> nextSibling,
        NativeArray<int> prevSibling)
    {
        int parent = nextCell[child];
        if (parent < 0 || parent >= firstChild.Length) return;

        int previous = prevSibling[child];
        int next = nextSibling[child];
        if (previous >= 0) nextSibling[previous] = next;
        else if (firstChild[parent] == child) firstChild[parent] = next;
        if (next >= 0) prevSibling[next] = previous;
        nextSibling[child] = -1;
        prevSibling[child] = -1;
    }

    [BurstCompile]
    public static void AttachChild(
        int child,
        int parent,
        NativeArray<int> firstChild,
        NativeArray<int> nextSibling,
        NativeArray<int> prevSibling)
    {
        if (parent < 0 || parent >= firstChild.Length) return;
        int oldHead = firstChild[parent];
        nextSibling[child] = oldHead;
        prevSibling[child] = -1;
        if (oldHead >= 0) prevSibling[oldHead] = child;
        firstChild[parent] = child;
    }

    [BurstCompile]
    public static void HeapPushOrDecrease(
        int cell,
        NativeArray<long> cost,
        NativeArray<int> heap,
        NativeArray<int> heapPosition,
        NativeArray<int> heapCount)
    {
        int position = heapPosition[cell];
        if (position < 0)
        {
            position = heapCount[0];
            if (position >= heap.Length) return;
            heapCount[0] = position + 1;
            heap[position] = cell;
            heapPosition[cell] = position;
        }

        while (position > 0)
        {
            int parentPosition = (position - 1) >> 1;
            int parentCell = heap[parentPosition];
            if (!ComesBefore(cell, parentCell, cost)) break;
            heap[position] = parentCell;
            heapPosition[parentCell] = position;
            position = parentPosition;
        }
        heap[position] = cell;
        heapPosition[cell] = position;
    }

    [BurstCompile]
    public static int HeapPop(
        NativeArray<long> cost,
        NativeArray<int> heap,
        NativeArray<int> heapPosition,
        NativeArray<int> heapCount)
    {
        int count = heapCount[0];
        if (count <= 0) return -1;

        int root = heap[0];
        heapPosition[root] = -1;
        count--;
        heapCount[0] = count;
        if (count == 0) return root;

        int last = heap[count];
        int position = 0;
        while (true)
        {
            int left = position * 2 + 1;
            if (left >= count) break;
            int right = left + 1;
            int child = right < count && ComesBefore(heap[right], heap[left], cost)
                ? right
                : left;
            if (!ComesBefore(heap[child], last, cost)) break;
            heap[position] = heap[child];
            heapPosition[heap[position]] = position;
            position = child;
        }
        heap[position] = last;
        heapPosition[last] = position;
        return root;
    }

    [BurstCompile]
    private static bool ComesBefore(int a, int b, NativeArray<long> cost)
    {
        long ca = cost[a];
        long cb = cost[b];
        return ca < cb || (ca == cb && a < b);
    }
}

#endregion

#region Burst Jobs

/// <summary>
/// 单字段分片构建。Reset → Seed → 反向 Dijkstra → 依赖森林。
/// 一个 Job 只处理一个字段，因此字段之间可并行，字段内部跨帧分片。
/// </summary>
[BurstCompile]
public struct FlowFieldBuildJob : IJob
{
    [ReadOnly] public NativeArray<byte> Payload;
    [ReadOnly] public NativeArray<ulong> Mask;
    [ReadOnly] public NativeArray<byte> MoveBits;
    public HeightfieldGeometry Geometry;
    public int MoveByteOffset;

    public NativeArray<int> NextCell;
    public NativeArray<long> Cost;
    public NativeArray<int> SourceCell;
    public NativeArray<int> FirstChild;
    public NativeArray<int> NextSibling;
    public NativeArray<int> PrevSibling;
    public NativeArray<int> Heap;
    public NativeArray<int> HeapPosition;
    public NativeArray<int> HeapCount;
    [ReadOnly] public NativeArray<FlowFieldSourceSeed> Seeds;
    public int SeedCount;

    public NativeArray<int> State;        // [phase, cursor, processedLastSlice, reserved]
    public int NodeQuota;
    public bool UseFallHops;
    public int FallHopMaxSteps;
    public bool FallHopNeedsDrop;
    public int FallHopMinDropFixed;
    public bool RequireFromMoveable;

    public void Execute()
    {
        FlowBuildPhase phase = (FlowBuildPhase)State[0];
        int cursor = State[1];
        int processed = 0;
        int stepQuota = NodeQuota;
        State[2] = 0;
        State[3] = 0;

        if (phase == FlowBuildPhase.Reset)
        {
            int end = math.min(Cost.Length, cursor + stepQuota);
            for (int i = cursor; i < end; i++)
            {
                NextCell[i] = -1;
                Cost[i] = FlowFieldKernels.InfiniteCost;
                SourceCell[i] = -1;
                FirstChild[i] = -1;
                NextSibling[i] = -1;
                PrevSibling[i] = -1;
                HeapPosition[i] = -1;
            }
            State[2] = end - cursor;
            State[3] = end - cursor;
            State[1] = end;
            if (end < Cost.Length) return;

            HeapCount[0] = 0;
            State[0] = (int)FlowBuildPhase.Seed;
            State[1] = 0;
            return;
        }

        if (phase == FlowBuildPhase.Seed)
        {
            for (int i = 0; i < SeedCount; i++)
            {
                FlowFieldSourceSeed seed = Seeds[i];
                int cell = seed.SourceCell;
                if (cell < 0 || cell >= Cost.Length) continue;
                if (RequireFromMoveable &&
                    !HeightfieldKernels.MoveableBit(
                        MoveBits, MoveByteOffset, cell))
                    continue;

                long seedCost = seed.SeedCost;
                if (Cost[cell] <= seedCost) continue;
                Cost[cell] = seedCost;
                NextCell[cell] = -1;
                SourceCell[cell] = cell;
                FlowFieldKernels.HeapPushOrDecrease(
                    cell, Cost, Heap, HeapPosition, HeapCount);
            }

            State[3] = SeedCount;
            State[0] = HeapCount[0] > 0
                ? (int)FlowBuildPhase.Dijkstra
                : (int)FlowBuildPhase.Done;
            return;
        }

        if (phase == FlowBuildPhase.Dijkstra)
        {
            while (processed < stepQuota && HeapCount[0] > 0)
            {
                int cell = FlowFieldKernels.HeapPop(
                    Cost, Heap, HeapPosition, HeapCount);
                if (cell < 0) break;
                FlowFieldKernels.RelaxPredecessors(
                    Payload, Mask, MoveBits, Geometry, MoveByteOffset,
                    Cost, NextCell, SourceCell,
                    FirstChild, NextSibling, PrevSibling,
                    Heap, HeapPosition, HeapCount,
                    cell, UseFallHops, FallHopMaxSteps, FallHopNeedsDrop,
                    FallHopMinDropFixed,
                    false, RequireFromMoveable, default, false);
                processed++;
            }
            State[2] = processed;
            State[3] = processed;

            if (HeapCount[0] == 0)
            {
                State[0] = (int)FlowBuildPhase.BuildForest;
                State[1] = 0;
            }
            return;
        }

        if (phase == FlowBuildPhase.BuildForest)
        {
            int end = math.min(Cost.Length, cursor + stepQuota);
            for (int cell = cursor; cell < end; cell++)
            {
                int parent = NextCell[cell];
                if (parent < 0 || parent >= Cost.Length ||
                    Cost[cell] >= FlowFieldKernels.InfiniteCost)
                    continue;

                NextSibling[cell] = FirstChild[parent];
                PrevSibling[cell] = -1;
                int oldHead = FirstChild[parent];
                if (oldHead >= 0) PrevSibling[oldHead] = cell;
                FirstChild[parent] = cell;
            }
            State[2] = end - cursor;
            State[3] = end - cursor;
            State[1] = end;
            if (end >= Cost.Length) State[0] = (int)FlowBuildPhase.Done;
        }
    }
}

/// <summary>
/// 单调下降局部更新：只新增更便宜路线，不处理删边/变贵。
/// 删除类变化由预检直接选择分片全量重建。
/// </summary>
[BurstCompile]
public struct FlowFieldRelaxStepJob : IJob
{
    [ReadOnly] public NativeArray<byte> Payload;
    [ReadOnly] public NativeArray<ulong> Mask;
    [ReadOnly] public NativeArray<byte> MoveBits;
    public HeightfieldGeometry Geometry;
    public int MoveByteOffset;

    public NativeArray<int> NextCell;
    public NativeArray<long> Cost;
    public NativeArray<int> SourceCell;
    public NativeArray<int> FirstChild;
    public NativeArray<int> NextSibling;
    public NativeArray<int> PrevSibling;
    public NativeArray<int> Heap;
    public NativeArray<int> HeapPosition;
    public NativeArray<int> HeapCount;
    [ReadOnly] public NativeArray<ulong> AllowedBits;
    public bool LimitToAllowedCells;
    public NativeArray<int> LocalState;     // 0 = active, 1 = done

    public int NodeQuota;
    public bool UseFallHops;
    public int FallHopMaxSteps;
    public bool FallHopNeedsDrop;
    public int FallHopMinDropFixed;
    public bool RequireFromMoveable;

    public void Execute()
    {
        int processed = 0;
        while (processed < NodeQuota && HeapCount[0] > 0)
        {
            int cell = FlowFieldKernels.HeapPop(
                Cost, Heap, HeapPosition, HeapCount);
            if (cell < 0) break;
            FlowFieldKernels.RelaxPredecessors(
                Payload, Mask, MoveBits, Geometry, MoveByteOffset,
                Cost, NextCell, SourceCell,
                FirstChild, NextSibling, PrevSibling,
                Heap, HeapPosition, HeapCount,
                cell, UseFallHops, FallHopMaxSteps, FallHopNeedsDrop,
                FallHopMinDropFixed,
                true, RequireFromMoveable,
                AllowedBits, LimitToAllowedCells);
            processed++;
        }
        LocalState[1] = processed;
        if (HeapCount[0] == 0) LocalState[0] = 1;
    }
}

/// <summary>
/// 在失效依赖子树中标记那些当前出边仍能到达有效可达到格的节点；
/// 它们构成局部重建所需的精确修复边界。
/// </summary>
[BurstCompile]
public struct FlowFieldBoundaryJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<int> InvalidNodes;
    [ReadOnly] public NativeArray<ulong> InvalidBits;
    [ReadOnly] public NativeArray<byte> Payload;
    [ReadOnly] public NativeArray<ulong> Mask;
    [ReadOnly] public NativeArray<byte> MoveBits;
    [ReadOnly] public NativeArray<long> Cost;
    public HeightfieldGeometry Geometry;
    public int MoveByteOffset;
    public bool UseFallHops;
    public int FallHopMaxSteps;
    public bool FallHopNeedsDrop;
    public int FallHopMinDropFixed;
    public bool RequireFromMoveable;
    public NativeArray<byte> BoundaryFlags;

    public void Execute(int index)
    {
        int cell = InvalidNodes[index];
        if (cell < 0 || cell >= InvalidBits.Length * 64) return;
        int k = Geometry.slotCapacity;
        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            for (int slot = 0; slot < k; slot++)
            {
                int candidate = FlowFieldKernels.LogicalOutgoingCandidate(
                    Payload, Mask, MoveBits, Geometry, MoveByteOffset,
                    cell, direction, slot, UseFallHops,
                    FallHopMaxSteps, FallHopNeedsDrop,
                    FallHopMinDropFixed, RequireFromMoveable);
                if (candidate < 0 || candidate == cell ||
                    Cost[candidate] >= FlowFieldKernels.InfiniteCost)
                    continue;
                int word = candidate >> 6;
                ulong bit = 1UL << (candidate & 63);
                if ((InvalidBits[word] & bit) != 0) continue;
                BoundaryFlags[index] = 1;
                return;
            }
        }
    }
}

#endregion
