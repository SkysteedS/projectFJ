using System;
using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// 二维 XZ 数组式均匀网格。
///
/// <para>职责：把动态单位粗筛成候选快照索引。不判断命中骨、不做避障求解、不做碰撞。</para>
/// <para>多格覆盖：一个单位会写入它覆盖的每个格子；查询用 queryId 戳数组去重。</para>
/// <para>容器复用：snapshots / 桶 / entryIndices 只在容量或网格尺寸变化时重建；每帧只刷新内容。</para>
/// </summary>
public sealed class UnitSpatialHash : IDisposable
{
    #region 常量与状态

    const int JobBatchSize = 64;

    NativeArray<UnitSpatialSnapshot> snapshots;
    NativeArray<int> unitEntryCounts;
    NativeArray<int> unitEntryCellIds;
    NativeArray<int> cellStart;       // 长度 = cellCount + 1
    NativeArray<int> entryIndices;
    NativeArray<int> lastQueryId;

    // 原子里使用 ElementAt 取 ref；Burst 支持 Interlocked。
    NativeList<int> cellCounts;
    NativeList<int> cellCursor;

    int capacity;
    int maxCellsPerUnit;
    int cellCountX;
    int cellCountZ;
    int cellCount;
    float originX;
    float originZ;
    float cellSize;
    float coverageScale;
    int snapshotCount;
    int queryId;
    bool ready;
    bool disposed;

    public int Capacity => capacity;
    public int SnapshotCount => snapshotCount;
    public int CellCountX => cellCountX;
    public int CellCountZ => cellCountZ;
    public int CellCount => cellCount;
    public int MaxCellsPerUnit => maxCellsPerUnit;
    public float OriginX => originX;
    public float OriginZ => originZ;
    public float CellSize => cellSize;
    public bool IsReady => ready;

    /// <summary>供 SpatialHashManager 直接刷新前 N 条；不要长期保存数组引用。</summary>
    public NativeArray<UnitSpatialSnapshot> SnapshotBuffer => snapshots;

    #endregion

    #region 生命周期

    public UnitSpatialHash(int unitCapacity)
    {
        capacity = Mathf.Max(1, unitCapacity);
        snapshots = new NativeArray<UnitSpatialSnapshot>(capacity, Allocator.Persistent);
        lastQueryId = new NativeArray<int>(capacity, Allocator.Persistent);
        queryId = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        DisposeIfCreated(ref snapshots);
        DisposeIfCreated(ref unitEntryCounts);
        DisposeIfCreated(ref unitEntryCellIds);
        DisposeIfCreated(ref cellStart);
        DisposeIfCreated(ref entryIndices);
        DisposeIfCreated(ref lastQueryId);

        if (cellCounts.IsCreated) cellCounts.Dispose();
        if (cellCursor.IsCreated) cellCursor.Dispose();
        cellCounts = default;
        cellCursor = default;
        ready = false;
    }

    static void DisposeIfCreated<T>(ref NativeArray<T> array) where T : struct
    {
        if (array.IsCreated) array.Dispose();
        array = default;
    }

    #endregion

    #region 全量刷新

    /// <summary>
    /// 刷新网格桶内容。调用前先把本帧单位写入 <see cref="SnapshotBuffer"/> 的前 count 条。
    /// </summary>
    /// <param name="count">本帧有效快照数。</param>
    /// <param name="center">矩形中心（XZ）。</param>
    /// <param name="width">矩形 X 方向长度。</param>
    /// <param name="length">矩形 Z 方向长度。</param>
    /// <param name="cellSize">格子边长。</param>
    /// <param name="coverageScale">覆盖半径比例（当前 1.5）。</param>
    public void Rebuild(int count, float3 center, float width, float length, float cellSize, float coverageScale)
    {
        if (disposed) return;

        snapshotCount = math.clamp(count, 0, capacity);
        this.cellSize = math.max(0.01f, cellSize);
        this.coverageScale = math.max(0f, coverageScale);
        float safeWidth = math.max(0.01f, width);
        float safeLength = math.max(0.01f, length);

        originX = center.x - safeWidth * 0.5f;
        originZ = center.z - safeLength * 0.5f;
        cellCountX = math.max(1, (int)math.ceil(safeWidth / this.cellSize));
        cellCountZ = math.max(1, (int)math.ceil(safeLength / this.cellSize));
        cellCount = cellCountX * cellCountZ;

        EnsureGridBuffers();
        EnsureEntryBuffersForCurrentSnapshots();

        ClearCellState();
        ready = true;

        if (snapshotCount == 0) return;

        var computeJob = new ComputeCoverageJob
        {
            snapshots = snapshots,
            entryCounts = unitEntryCounts,
            entryCellIds = unitEntryCellIds,
            originX = originX,
            originZ = originZ,
            invCellSize = 1f / this.cellSize,
            coverageScale = this.coverageScale,
            cellCountX = cellCountX,
            cellCountZ = cellCountZ,
            maxCellsPerUnit = maxCellsPerUnit,
        };
        JobHandle computeHandle = computeJob.Schedule(snapshotCount, JobBatchSize);

        var countJob = new CountCoverageJob
        {
            entryCounts = unitEntryCounts,
            entryCellIds = unitEntryCellIds,
            cellCounts = cellCounts,
            maxCellsPerUnit = maxCellsPerUnit,
        };
        JobHandle countHandle = countJob.Schedule(snapshotCount, JobBatchSize, computeHandle);
        countHandle.Complete();

        PrefixCellOffsets();

        var scatterJob = new ScatterCoverageJob
        {
            entryCounts = unitEntryCounts,
            entryCellIds = unitEntryCellIds,
            cellCursor = cellCursor,
            entryIndices = entryIndices,
            maxCellsPerUnit = maxCellsPerUnit,
        };
        scatterJob.Schedule(snapshotCount, JobBatchSize).Complete();
    }

    void EnsureGridBuffers()
    {
        if (cellStart.IsCreated && cellStart.Length == cellCount + 1 &&
            cellCounts.IsCreated && cellCounts.Length == cellCount)
        {
            return;
        }

        if (cellStart.IsCreated) cellStart.Dispose();
        if (cellCounts.IsCreated) cellCounts.Dispose();
        if (cellCursor.IsCreated) cellCursor.Dispose();

        cellStart = new NativeArray<int>(cellCount + 1, Allocator.Persistent);
        cellCounts = new NativeList<int>(cellCount, Allocator.Persistent);
        cellCursor = new NativeList<int>(cellCount, Allocator.Persistent);
        cellCounts.Resize(cellCount, NativeArrayOptions.ClearMemory);
        cellCursor.Resize(cellCount, NativeArrayOptions.ClearMemory);
    }

    void EnsureEntryBuffersForCurrentSnapshots()
    {
        float maxRadius = 0f;
        for (int i = 0; i < snapshotCount; i++)
            maxRadius = math.max(maxRadius, snapshots[i].Radius);

        // 覆盖 AABB 最多跨过的单轴格数：ceil(2r / cellSize) + 1。
        int maxCellsPerAxis = math.max(1, (int)math.ceil((2f * maxRadius * coverageScale) / cellSize) + 1);
        int wantedMaxCells = maxCellsPerAxis * maxCellsPerAxis;
        maxCellsPerUnit = math.max(1, wantedMaxCells);

        int requiredEntries = capacity * maxCellsPerUnit;
        if (unitEntryCounts.IsCreated && unitEntryCounts.Length == capacity &&
            unitEntryCellIds.IsCreated && unitEntryCellIds.Length >= requiredEntries &&
            entryIndices.IsCreated && entryIndices.Length >= requiredEntries)
        {
            return;
        }

        DisposeIfCreated(ref unitEntryCounts);
        DisposeIfCreated(ref unitEntryCellIds);
        DisposeIfCreated(ref entryIndices);

        unitEntryCounts = new NativeArray<int>(capacity, Allocator.Persistent);
        unitEntryCellIds = new NativeArray<int>(requiredEntries, Allocator.Persistent);
        entryIndices = new NativeArray<int>(requiredEntries, Allocator.Persistent);
    }

    void ClearCellState()
    {
        for (int i = 0; i < cellCount; i++)
        {
            cellCounts[i] = 0;
            cellCursor[i] = 0;
        }

        for (int i = 0; i <= cellCount; i++)
            cellStart[i] = 0;
    }

    void PrefixCellOffsets()
    {
        int running = 0;
        for (int c = 0; c < cellCount; c++)
        {
            cellStart[c] = running;
            cellCursor[c] = running;
            running += cellCounts[c];
        }
        cellStart[cellCount] = running;

        if (running > entryIndices.Length)
        {
            // 正常情况下 maxCellsPerUnit 已经覆盖；这里只做防御性扩容。
            entryIndices.Dispose();
            entryIndices = new NativeArray<int>(running, Allocator.Persistent);
        }
    }

    #endregion

    #region 查询

    /// <summary>矩形查询；返回快照索引，调用方再取快照并做精确过滤。</summary>
    public void QueryRect(float minX, float minZ, float maxX, float maxZ, NativeList<int> results)
    {
        results.Clear();
        if (!ready || snapshotCount == 0 || cellCount == 0) return;

        float gridMaxX = originX + cellCountX * cellSize;
        float gridMaxZ = originZ + cellCountZ * cellSize;
        if (maxX < originX || minX > gridMaxX || maxZ < originZ || minZ > gridMaxZ) return;

        int minCellX = CellX(minX);
        int maxCellX = CellX(maxX);
        int minCellZ = CellZ(minZ);
        int maxCellZ = CellZ(maxZ);

        minCellX = math.clamp(minCellX, 0, cellCountX - 1);
        maxCellX = math.clamp(maxCellX, 0, cellCountX - 1);
        minCellZ = math.clamp(minCellZ, 0, cellCountZ - 1);
        maxCellZ = math.clamp(maxCellZ, 0, cellCountZ - 1);

        int qid = NextQueryId();
        for (int z = minCellZ; z <= maxCellZ; z++)
        {
            int row = z * cellCountX;
            for (int x = minCellX; x <= maxCellX; x++)
            {
                int cell = row + x;
                int start = cellStart[cell];
                int end = start + cellCounts[cell];
                for (int i = start; i < end; i++)
                {
                    int unitIndex = entryIndices[i];
                    if (lastQueryId[unitIndex] == qid) continue;
                    lastQueryId[unitIndex] = qid;
                    results.Add(unitIndex);
                }
            }
        }
    }

    public void QueryPoint(float3 point, NativeList<int> results)
    {
        QueryRect(point.x, point.z, point.x, point.z, results);
    }

    public void QueryCircle(float3 center, float radius, NativeList<int> results)
    {
        float r = math.max(0f, radius);
        QueryRect(center.x - r, center.z - r, center.x + r, center.z + r, results);
    }

    /// <summary>
    /// 线段粗筛：返回线段 AABB 覆盖到的候选；真正的线段/骨骼精测由调用方完成。
    /// </summary>
    public void QuerySegment(float3 a, float3 b, float radius, NativeList<int> results)
    {
        float r = math.max(0f, radius);
        QueryRect(
            math.min(a.x, b.x) - r,
            math.min(a.z, b.z) - r,
            math.max(a.x, b.x) + r,
            math.max(a.z, b.z) + r,
            results);
    }

    public UnitSpatialSnapshot GetSnapshot(int index) => snapshots[index];

    /// <summary>测试 / 调试：世界 XZ → 网格坐标；范围外返回 false。</summary>
    public bool TryWorldToCell(float3 world, out int cellX, out int cellZ)
    {
        cellX = CellX(world.x);
        cellZ = CellZ(world.z);
        return cellX >= 0 && cellX < cellCountX && cellZ >= 0 && cellZ < cellCountZ;
    }

    /// <summary>测试 / 调试：取格子中心的 XZ（Y=0）。</summary>
    public bool TryGetCellCenter(int cellX, int cellZ, out float3 center)
    {
        if (cellX < 0 || cellX >= cellCountX || cellZ < 0 || cellZ >= cellCountZ)
        {
            center = default;
            return false;
        }

        center = new float3(
            originX + (cellX + 0.5f) * cellSize,
            0f,
            originZ + (cellZ + 0.5f) * cellSize);
        return true;
    }

    int CellX(float x) => (int)math.floor((x - originX) / cellSize);
    int CellZ(float z) => (int)math.floor((z - originZ) / cellSize);

    int NextQueryId()
    {
        queryId++;
        if (queryId > 0) return queryId;

        queryId = 1;
        for (int i = 0; i < lastQueryId.Length; i++)
            lastQueryId[i] = 0;
        return queryId;
    }

    #endregion

    #region Burst Jobs

    [BurstCompile]
    struct ComputeCoverageJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<UnitSpatialSnapshot> snapshots;
        [WriteOnly] public NativeArray<int> entryCounts;
        [WriteOnly]
        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeArray<int> entryCellIds;
        public float originX;
        public float originZ;
        public float invCellSize;
        public float coverageScale;
        public int cellCountX;
        public int cellCountZ;
        public int maxCellsPerUnit;

        public void Execute(int index)
        {
            UnitSpatialSnapshot s = snapshots[index];
            float radius = math.max(0f, s.Radius * coverageScale);

            int minX = (int)math.floor((s.Position.x - radius - originX) * invCellSize);
            int maxX = (int)math.floor((s.Position.x + radius - originX) * invCellSize);
            int minZ = (int)math.floor((s.Position.z - radius - originZ) * invCellSize);
            int maxZ = (int)math.floor((s.Position.z + radius - originZ) * invCellSize);

            if (maxX < 0 || maxZ < 0 || minX >= cellCountX || minZ >= cellCountZ)
            {
                entryCounts[index] = 0;
                return;
            }

            minX = math.clamp(minX, 0, cellCountX - 1);
            maxX = math.clamp(maxX, 0, cellCountX - 1);
            minZ = math.clamp(minZ, 0, cellCountZ - 1);
            maxZ = math.clamp(maxZ, 0, cellCountZ - 1);

            int baseIndex = index * maxCellsPerUnit;
            int count = 0;
            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * cellCountX;
                for (int x = minX; x <= maxX; x++)
                {
                    if (count >= maxCellsPerUnit) break;
                    entryCellIds[baseIndex + count] = row + x;
                    count++;
                }
                if (count >= maxCellsPerUnit) break;
            }
            entryCounts[index] = count;
        }
    }

    [BurstCompile]
    struct CountCoverageJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> entryCounts;
        [ReadOnly]
        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeArray<int> entryCellIds;
        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeList<int> cellCounts;
        public int maxCellsPerUnit;

        public void Execute(int index)
        {
            int baseIndex = index * maxCellsPerUnit;
            int count = entryCounts[index];
            for (int i = 0; i < count; i++)
            {
                int cell = entryCellIds[baseIndex + i];
                Interlocked.Increment(ref cellCounts.ElementAt(cell));
            }
        }
    }

    [BurstCompile]
    struct ScatterCoverageJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> entryCounts;
        [ReadOnly]
        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeArray<int> entryCellIds;
        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeList<int> cellCursor;

        [NativeDisableParallelForRestriction]
        [NativeDisableContainerSafetyRestriction]
        public NativeArray<int> entryIndices;
        public int maxCellsPerUnit;

        public void Execute(int index)
        {
            int baseIndex = index * maxCellsPerUnit;
            int count = entryCounts[index];
            for (int i = 0; i < count; i++)
            {
                int cell = entryCellIds[baseIndex + i];
                int slot = Interlocked.Increment(ref cellCursor.ElementAt(cell)) - 1;
                entryIndices[slot] = index;
            }
        }
    }

    #endregion
}
