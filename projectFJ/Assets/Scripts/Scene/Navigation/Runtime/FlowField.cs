using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;

#region Published/Candidate Buffer Storage

/// <summary>一张完整的流场缓冲。Candidate 与 Published 使用同样布局。</summary>
public sealed class FlowFieldBuffer : IDisposable
{
    public NativeArray<int> NextCell;
    public NativeArray<long> RouteCost;
    public NativeArray<int> SourceCell;
    public NativeArray<int> FirstChild;
    public NativeArray<int> NextSibling;
    public NativeArray<int> PrevSibling;
    public NativeArray<int> Heap;
    public NativeArray<int> HeapPosition;
    public NativeArray<int> HeapCount;
    public NativeArray<int> BuildState;

    public FlowFieldBuffer(int cellCount)
    {
        NextCell = new NativeArray<int>(cellCount, Allocator.Persistent);
        RouteCost = new NativeArray<long>(cellCount, Allocator.Persistent);
        SourceCell = new NativeArray<int>(cellCount, Allocator.Persistent);
        FirstChild = new NativeArray<int>(cellCount, Allocator.Persistent);
        NextSibling = new NativeArray<int>(cellCount, Allocator.Persistent);
        PrevSibling = new NativeArray<int>(cellCount, Allocator.Persistent);
        Heap = new NativeArray<int>(cellCount, Allocator.Persistent);
        HeapPosition = new NativeArray<int>(cellCount, Allocator.Persistent);
        HeapCount = new NativeArray<int>(1, Allocator.Persistent);
        BuildState = new NativeArray<int>(4, Allocator.Persistent);
    }

    public void Dispose()
    {
        Dispose(ref NextCell);
        Dispose(ref RouteCost);
        Dispose(ref SourceCell);
        Dispose(ref FirstChild);
        Dispose(ref NextSibling);
        Dispose(ref PrevSibling);
        Dispose(ref Heap);
        Dispose(ref HeapPosition);
        Dispose(ref HeapCount);
        Dispose(ref BuildState);
    }

    private static void Dispose(ref NativeArray<int> array)
    {
        if (array.IsCreated) array.Dispose();
    }

    private static void Dispose(ref NativeArray<long> array)
    {
        if (array.IsCreated) array.Dispose();
    }
}

#endregion

#region Flow Field State and Build Capture

/// <summary>
/// 一个 `(目标, 体型)` 的单张场。direct 与 source 都使用这个类型；
/// 查询读 Published；分片全量只写 Candidate，局部修复在发布缓冲上推进。
/// </summary>
public sealed class FlowField : IDisposable
{
    public readonly string TargetId;
    public readonly int BodyType;
    public readonly bool IsSourceField;
    private readonly bool requireFromMoveable;

    public FlowFieldState State { get; private set; } = FlowFieldState.Uninitialized;
    public int PublishedVersion { get; private set; } = -1;
    public int BuildingVersion { get; private set; } = -1;
    public int PublishedTargetCell { get; private set; } = -1;
    public int PublishedTargetVersion { get; private set; } = -1;
    public int BuildingTargetCell { get; private set; } = -1;
    public int BuildingTargetVersion { get; private set; } = -1;
    public int LastTargetReusedNodes { get; private set; }
    public int LastTargetInvalidatedNodes { get; private set; }
    public string LastTargetRelocationResult { get; private set; } = "not-attempted";
    public string LastLocalUpdateResult { get; private set; } = "not-attempted";
    public int LastLocalInvalidNodes { get; private set; }
    public int LastLocalBoundaryNodes { get; private set; }
    public int LastLocalSeedNodeChecks { get; private set; }
    public double LastLocalBoundaryDetectMs { get; private set; }
    public double LastLocalCollectMs { get; private set; }
    public double LastLocalGraphCopyMs { get; private set; }
    public double LastLocalMutateMs { get; private set; }
    public double LastLocalSeedMs { get; private set; }
    /// <summary>当前已发布数据，或 NoTarget/NoSource 状态已经确认到的高度版本。</summary>
    public int GraphVersion { get; private set; } = -1;
    public bool IsBuilding { get { return State == FlowFieldState.Building; } }
    public bool IsFullBuildFinished
    {
        get
        {
            return State == FlowFieldState.Building &&
                   !IsLocallyUpdating &&
                   Candidate != null &&
                   Candidate.BuildState[0] == (int)FlowBuildPhase.Done;
        }
    }
    public FlowBuildPhase BuildingBuildPhase
    {
        get
        {
            return Candidate != null && Candidate.BuildState.IsCreated
                ? (FlowBuildPhase)Candidate.BuildState[0]
                : FlowBuildPhase.Failed;
        }
    }
    public int BuildingWorkUnitsLastSlice
    {
        get
        {
            return Candidate != null && Candidate.BuildState.IsCreated
                ? Math.Max(0, Candidate.BuildState[3])
                : 0;
        }
    }
    public int BuildingCursor
    {
        get
        {
            return Candidate != null && Candidate.BuildState.IsCreated
                ? Math.Max(0, Candidate.BuildState[1])
                : 0;
        }
    }
    public bool HasPublished { get { return Published != null && PublishedVersion >= 0; } }
    public bool IsLocallyUpdating { get; private set; }
    public int LocalPendingNodes
    {
        get { return Published != null && Published.HeapCount.IsCreated
            ? Published.HeapCount[0] : 0; }
    }
    public int LocalProcessedLastSlice
    {
        get { return localState.IsCreated ? Math.Max(0, localState[1]) : 0; }
    }

    public FlowFieldBuffer Published { get; private set; }
    public FlowFieldBuffer Candidate { get; private set; }

    private NativeArray<FlowFieldSourceSeed> seeds;
    private NativeArray<int> localState;
    private NativeArray<byte> buildPayload;
    private NativeArray<ulong> buildMask;
    private NativeArray<byte> buildMoveBits;
    private readonly HashSet<int> localInvalidSet = new HashSet<int>();
    private readonly HashSet<int> localAffectedSet = new HashSet<int>();
    private readonly HashSet<int> localInvalidRootSet = new HashSet<int>();
    private readonly List<int> localInvalidRoots = new List<int>(64);
    private readonly Queue<int> localInvalidQueue = new Queue<int>(256);
    private readonly List<int> localBoundaryNodes = new List<int>(64);
    private NativeArray<ulong> localInvalidBits;
    private NativeArray<ulong> localAffectedBits;
    private NativeArray<int> localTreeValidationStamp;
    private int localTreeValidationGeneration;
    private NativeArray<int> localInvalidNodeIds;
    private NativeArray<byte> localBoundaryFlags;
    private readonly List<int> targetTraversal;
    private readonly List<int> targetPreservedNodes;
    private readonly List<int> targetInvalidNodes;
    private int seedCount;
    private bool localUpdateLimitedToAffected;

    public FlowField(string targetId, int bodyType, bool isSourceField,
                     bool requireFromMoveable,
                     int cellCount, int maximumSeedCount,
                     int targetTraversalCapacity = 256,
                     int localScratchCapacity = 256)
    {
        TargetId = targetId;
        BodyType = bodyType;
        IsSourceField = isSourceField;
        this.requireFromMoveable = requireFromMoveable;
        Published = new FlowFieldBuffer(cellCount);
        Candidate = new FlowFieldBuffer(cellCount);
        seeds = new NativeArray<FlowFieldSourceSeed>(
            Math.Max(1, maximumSeedCount), Allocator.Persistent);
        localState = new NativeArray<int>(2, Allocator.Persistent);
        int capacity = isSourceField ? 0 : Math.Max(64, targetTraversalCapacity);
        targetTraversal = new List<int>(capacity);
        targetPreservedNodes = new List<int>(capacity);
        targetInvalidNodes = new List<int>(capacity);

        // 所有 Local/边界工作区都在服务 Awake 构造场时一次分配。
        // 正常配置下运行期只复用，不因首次 Local 或失效规模增长再次分配。
        int wordCount = (cellCount + 63) >> 6;
        localInvalidBits =
            new NativeArray<ulong>(wordCount, Allocator.Persistent);
        localAffectedBits =
            new NativeArray<ulong>(wordCount, Allocator.Persistent);
        localTreeValidationStamp =
            new NativeArray<int>(cellCount, Allocator.Persistent);
        int localCapacity = Math.Max(
            64, Math.Min(cellCount, localScratchCapacity));
        localInvalidNodeIds =
            new NativeArray<int>(localCapacity, Allocator.Persistent);
        localBoundaryFlags =
            new NativeArray<byte>(localCapacity, Allocator.Persistent);
    }

    #endregion

    #region Seed Configuration and Full-Build Publication

    public void SetSeeds(IList<FlowFieldSourceSeed> sourceSeeds, int count)
    {
        seedCount = Math.Max(0, Math.Min(count, seeds.Length));
        for (int i = 0; i < seedCount; i++) seeds[i] = sourceSeeds[i];
    }

    public void SetSingleSeed(FlowFieldSourceSeed seed)
    {
        seedCount = seeds.Length > 0 ? 1 : 0;
        if (seedCount > 0) seeds[0] = seed;
    }

    public void SetSingleTarget(int targetCell, int targetVersion)
    {
        seedCount = seeds.Length > 0 ? 1 : 0;
        if (seedCount > 0)
        {
            seeds[0] = new FlowFieldSourceSeed
            {
                SourceCell = targetCell,
                RimCell = -1,
                SeedCost = 0,
            };
        }
        BuildingTargetCell = targetCell;
        BuildingTargetVersion = targetVersion;
    }

    public void SetPublishedTargetVersion(int targetVersion)
    {
        if (!IsSourceField && State == FlowFieldState.Ready && !IsBuilding)
            PublishedTargetVersion = targetVersion;
    }

    public void SetBuildingTargetVersionIfCell(int targetCell, int targetVersion)
    {
        if (!IsSourceField && IsBuilding && BuildingTargetCell == targetCell)
            BuildingTargetVersion = targetVersion;
    }

    public void BeginBuild(
        int version,
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits)
    {
        IsLocallyUpdating = false;
        BuildingVersion = version;
        Candidate.BuildState[0] = (int)FlowBuildPhase.Reset;
        Candidate.BuildState[1] = 0;
        Candidate.HeapCount[0] = 0;
        State = seedCount > 0 || !IsSourceField
            ? FlowFieldState.Building
            : FlowFieldState.NoSource;
        if (State == FlowFieldState.Building)
        {
            CaptureBuildGraph(payload, mask, moveBits);
        }
        else
        {
            GraphVersion = version;
            BuildingVersion = -1;
        }
    }

    public JobHandle ScheduleBuildStep(
        HeightfieldGeometry geometry,
        int moveByteOffset,
        int nodeQuota,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        var job = new FlowFieldBuildJob
        {
            Payload = buildPayload,
            Mask = buildMask,
            MoveBits = buildMoveBits,
            Geometry = geometry,
            MoveByteOffset = moveByteOffset,
            NextCell = Candidate.NextCell,
            Cost = Candidate.RouteCost,
            SourceCell = Candidate.SourceCell,
            FirstChild = Candidate.FirstChild,
            NextSibling = Candidate.NextSibling,
            PrevSibling = Candidate.PrevSibling,
            Heap = Candidate.Heap,
            HeapPosition = Candidate.HeapPosition,
            HeapCount = Candidate.HeapCount,
            Seeds = seeds,
            SeedCount = seedCount,
            State = Candidate.BuildState,
            NodeQuota = Math.Max(1, nodeQuota),
            UseFallHops = useFallHops,
            FallHopMaxSteps = Math.Max(1, fallHopMaxSteps),
            FallHopNeedsDrop = fallHopNeedsDrop,
            FallHopMinDropFixed = Math.Max(0, fallHopMinDropFixed),
            RequireFromMoveable = requireFromMoveable,
        };
        return job.Schedule();
    }

    public bool TryCommitIfBuilt()
    {
        if (State != FlowFieldState.Building || IsLocallyUpdating ||
            Candidate.BuildState[0] != (int)FlowBuildPhase.Done)
            return false;

        FlowFieldBuffer oldPublished = Published;
        Published = Candidate;
        Candidate = oldPublished;
        PublishedVersion = BuildingVersion;
        GraphVersion = BuildingVersion;
        if (!IsSourceField)
        {
            PublishedTargetCell = BuildingTargetCell;
            PublishedTargetVersion = BuildingTargetVersion;
            BuildingTargetCell = -1;
            BuildingTargetVersion = -1;
        }
        BuildingVersion = -1;
        State = FlowFieldState.Ready;
        return true;
    }

    #endregion

    #region Local Repair and Target Relocation

    /// <summary>
    /// 批次预检后启动局部更新：先按依赖森林收集失效子树，超过预算直接返回 false
    /// 交给分片全量；否则在 Published 上原地失效、从边界恢复并传播下降路线。
    /// </summary>
    public bool TryStartLocalUpdate(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geometry,
        int moveByteOffset,
        List<int> affectedCells,
        int graphVersion,
        int maxInvalidNodes,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        bool limitInvalidationToAffected = false)
    {
        LastLocalUpdateResult = "rejected";
        LastLocalInvalidNodes = 0;
        LastLocalBoundaryNodes = 0;
        LastLocalSeedNodeChecks = 0;
        LastLocalBoundaryDetectMs = 0.0;
        LastLocalCollectMs = 0.0;
        LastLocalGraphCopyMs = 0.0;
        LastLocalMutateMs = 0.0;
        LastLocalSeedMs = 0.0;
        localUpdateLimitedToAffected = limitInvalidationToAffected;
        long localStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (PublishedVersion < 0 || IsBuilding || IsLocallyUpdating || State != FlowFieldState.Ready)
        {
            LastLocalUpdateResult =
                IsBuilding ? "field-building" :
                IsLocallyUpdating ? "already-local-updating" :
                State != FlowFieldState.Ready ? "field-not-ready" :
                "no-published-field";
            return false;
        }

        if (!IsSourceField)
        {
            BuildingTargetCell = PublishedTargetCell;
            BuildingTargetVersion = PublishedTargetVersion;
        }

        localInvalidSet.Clear();
        localAffectedSet.Clear();
        localInvalidRootSet.Clear();
        localInvalidRoots.Clear();
        localInvalidQueue.Clear();

        if (limitInvalidationToAffected)
        {
            for (int i = 0; i < affectedCells.Count; i++)
            {
                int cell = affectedCells[i];
                if (cell >= 0 && cell < Published.NextCell.Length)
                    localAffectedSet.Add(cell);
            }
            BuildLocalAffectedBits();
        }

        for (int i = 0; i < affectedCells.Count; i++)
        {
            int cell = affectedCells[i];
            if (cell < 0 || cell >= Published.NextCell.Length) continue;
            int next = Published.NextCell[cell];
            if (next >= 0 && !FlowFieldKernels.TryLogicalTransition(
                    payload, mask, moveBits, geometry, moveByteOffset,
                cell, next, useFallHops, fallHopMaxSteps,
                fallHopNeedsDrop, fallHopMinDropFixed,
                requireFromMoveable))
                AddInvalidRoot(cell);

            int childGeneration = NextLocalTreeValidationGeneration();
            int child = Published.FirstChild[cell];
            while (child >= 0)
            {
                if (!TryMarkLocalTreeCell(child, childGeneration))
                {
                    LastLocalUpdateResult = "invalid-child-chain";
                    LastLocalCollectMs = ElapsedMs(localStarted);
                    return false;
                }
                if (Published.NextCell[child] == cell &&
                    !FlowFieldKernels.TryLogicalTransition(
                        payload, mask, moveBits, geometry, moveByteOffset,
                        child, cell, useFallHops, fallHopMaxSteps,
                        fallHopNeedsDrop, fallHopMinDropFixed,
                        requireFromMoveable))
                {
                    if (!limitInvalidationToAffected ||
                        localAffectedSet.Contains(child))
                        AddInvalidRoot(child);
                }
                child = Published.NextSibling[child];
            }
        }

        if (IsSourceField && limitInvalidationToAffected)
        {
            for (int i = 0; i < seedCount; i++)
            {
                int cell = seeds[i].SourceCell;
                if (cell < 0 || cell >= Published.RouteCost.Length ||
                    !localAffectedSet.Contains(cell))
                    continue;
                if (requireFromMoveable &&
                    !HeightfieldKernels.MoveableBit(
                        moveBits, moveByteOffset, cell))
                    AddInvalidRoot(cell);
            }
        }

        for (int i = 0; i < localInvalidRoots.Count; i++)
            localInvalidQueue.Enqueue(localInvalidRoots[i]);

        while (localInvalidQueue.Count > 0)
        {
            int cell = localInvalidQueue.Dequeue();
            if (!localInvalidSet.Add(cell)) continue;
            if (localInvalidSet.Count > maxInvalidNodes)
            {
                LastLocalInvalidNodes = localInvalidSet.Count;
                LastLocalCollectMs = ElapsedMs(localStarted);
                LastLocalUpdateResult =
                    "invalid-subtree-over-budget:" + localInvalidSet.Count;
                return false;
            }

            int childGeneration = NextLocalTreeValidationGeneration();
            int child = Published.FirstChild[cell];
            while (child >= 0)
            {
                if (!TryMarkLocalTreeCell(child, childGeneration))
                {
                    LastLocalUpdateResult = "invalid-child-chain";
                    LastLocalCollectMs = ElapsedMs(localStarted);
                    return false;
                }
                if (Published.NextCell[child] == cell)
                {
                    if (!limitInvalidationToAffected ||
                        localAffectedSet.Contains(child))
                        localInvalidQueue.Enqueue(child);
                }
                child = Published.NextSibling[child];
            }
        }

        LastLocalInvalidNodes = localInvalidSet.Count;
        LastLocalCollectMs = ElapsedMs(localStarted);
        CollectLocalBoundary(
            payload, mask, moveBits, geometry, moveByteOffset,
            useFallHops, fallHopMaxSteps, fallHopNeedsDrop,
            fallHopMinDropFixed);
        long graphCopyStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        CaptureBuildGraph(payload, mask, moveBits);
        LastLocalGraphCopyMs = ElapsedMs(graphCopyStarted);
        long mutateStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (localInvalidSet.Count > 0)
        {
            foreach (int cell in localInvalidSet)
            {
                FlowFieldKernels.DetachChild(
                    cell, Published.NextCell, Published.FirstChild,
                    Published.NextSibling, Published.PrevSibling);
                Published.RouteCost[cell] = FlowFieldKernels.InfiniteCost;
                Published.NextCell[cell] = -1;
                Published.SourceCell[cell] = -1;
            }
        }

        Published.HeapCount[0] = 0;
        localState[0] = 0;
        localState[1] = 0;
        int k = geometry.slotCapacity;

        // 失效区域里的活动源仍以自身为根恢复。
        for (int i = 0; i < seedCount; i++)
        {
            FlowFieldSourceSeed seed = seeds[i];
            int cell = seed.SourceCell;
            bool recoverAffectedRoot =
                IsSourceField && limitInvalidationToAffected &&
                localAffectedSet.Contains(cell);
            if ((!localInvalidSet.Contains(cell) && !recoverAffectedRoot) ||
                cell < 0 || cell >= Published.RouteCost.Length)
                continue;
            if (requireFromMoveable &&
                !HeightfieldKernels.MoveableBit(
                    moveBits, moveByteOffset, cell))
                continue;
            if (Published.RouteCost[cell] == seed.SeedCost &&
                Published.NextCell[cell] < 0 &&
                Published.SourceCell[cell] == cell)
                continue;

            FlowFieldKernels.DetachChild(
                cell, Published.NextCell, Published.FirstChild,
                Published.NextSibling, Published.PrevSibling);
            long cost = seed.SeedCost;
            Published.RouteCost[cell] = cost;
            Published.NextCell[cell] = -1;
            Published.SourceCell[cell] = cell;
            FlowFieldKernels.HeapPushOrDecrease(
                cell, Published.RouteCost,
                Published.Heap, Published.HeapPosition, Published.HeapCount);
        }

        LastLocalMutateMs = ElapsedMs(mutateStarted);
        // 从失效区域连向有效区域的边界、以及所有新增边出发。
        long seedStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < affectedCells.Count; i++)
        {
            LastLocalSeedNodeChecks++;
            TrySeedCellFromOutgoing(
                affectedCells[i], payload, mask, moveBits, geometry, moveByteOffset,
                useFallHops, fallHopMaxSteps, fallHopNeedsDrop,
                fallHopMinDropFixed, k);
        }

        for (int i = 0; i < localBoundaryNodes.Count; i++)
        {
            LastLocalSeedNodeChecks++;
            TrySeedCellFromOutgoing(
                localBoundaryNodes[i], payload, mask, moveBits, geometry, moveByteOffset,
                useFallHops, fallHopMaxSteps, fallHopNeedsDrop,
                fallHopMinDropFixed, k);
        }
        LastLocalSeedMs = ElapsedMs(seedStarted);

        if (Published.HeapCount[0] == 0)
        {
            localState[0] = 1;
            IsLocallyUpdating = true;
            State = FlowFieldState.Building;
            BuildingVersion = graphVersion;
            LastLocalUpdateResult = "local-no-relax";
            return true;
        }

        IsLocallyUpdating = true;
        State = FlowFieldState.Building;
        BuildingVersion = graphVersion;
        LastLocalUpdateResult =
            limitInvalidationToAffected ? "local-bounded" : "local";
        return true;
    }

    private void CollectLocalBoundary(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geometry,
        int moveByteOffset,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        localBoundaryNodes.Clear();
        LastLocalBoundaryNodes = 0;
        if (localInvalidSet.Count == 0) return;

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int invalidCount = localInvalidSet.Count;
        EnsureLocalBoundaryArrays(invalidCount);
        for (int i = 0; i < localInvalidBits.Length; i++) localInvalidBits[i] = 0;

        int nodeIndex = 0;
        foreach (int cell in localInvalidSet)
        {
            localInvalidNodeIds[nodeIndex] = cell;
            localBoundaryFlags[nodeIndex] = 0;
            int word = cell >> 6;
            localInvalidBits[word] |= 1UL << (cell & 63);
            nodeIndex++;
        }

        var job = new FlowFieldBoundaryJob
        {
            InvalidNodes = localInvalidNodeIds,
            InvalidBits = localInvalidBits,
            Payload = payload,
            Mask = mask,
            MoveBits = moveBits,
            Cost = Published.RouteCost,
            Geometry = geometry,
            MoveByteOffset = moveByteOffset,
            UseFallHops = useFallHops,
            FallHopMaxSteps = Math.Max(1, fallHopMaxSteps),
            FallHopNeedsDrop = fallHopNeedsDrop,
            FallHopMinDropFixed = Math.Max(0, fallHopMinDropFixed),
            RequireFromMoveable = requireFromMoveable,
            BoundaryFlags = localBoundaryFlags,
        };
        job.Schedule(invalidCount, 64).Complete();

        for (int i = 0; i < invalidCount; i++)
        {
            if (localBoundaryFlags[i] == 0) continue;
            localBoundaryNodes.Add(localInvalidNodeIds[i]);
        }
        LastLocalBoundaryNodes = localBoundaryNodes.Count;
        LastLocalBoundaryDetectMs = ElapsedMs(started);
    }

    private void EnsureLocalBoundaryArrays(int invalidCount)
    {
        int capacity = Math.Max(64, invalidCount);
        if (localInvalidNodeIds.Length < capacity)
        {
            localInvalidNodeIds.Dispose();
            localBoundaryFlags.Dispose();
            localInvalidNodeIds = new NativeArray<int>(capacity, Allocator.Persistent);
            localBoundaryFlags = new NativeArray<byte>(capacity, Allocator.Persistent);
        }
    }

    private void BuildLocalAffectedBits()
    {
        for (int i = 0; i < localAffectedBits.Length; i++)
            localAffectedBits[i] = 0;
        foreach (int cell in localAffectedSet)
            localAffectedBits[cell >> 6] |= 1UL << (cell & 63);
    }

    private int NextLocalTreeValidationGeneration()
    {
        if (localTreeValidationGeneration == int.MaxValue)
        {
            for (int i = 0; i < localTreeValidationStamp.Length; i++)
                localTreeValidationStamp[i] = 0;
            localTreeValidationGeneration = 0;
        }
        return ++localTreeValidationGeneration;
    }

    private bool TryMarkLocalTreeCell(int cell, int generation)
    {
        if (cell < 0 || cell >= localTreeValidationStamp.Length)
            return false;
        if (localTreeValidationStamp[cell] == generation)
            return false;
        localTreeValidationStamp[cell] = generation;
        return true;
    }

    private static double ElapsedMs(long started)
    {
        return (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 /
               System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>
    /// 单源直达场换根：复用新目标在旧场中的整棵子树，其余可达区域按预算失效并重算。
    /// 新目标不可达、旧森林不完整或失效区域超预算时返回 false，由调用方转分片全量。
    /// </summary>
    public bool TryStartTargetRelocation(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geometry,
        int moveByteOffset,
        int newTargetCell,
        int newTargetVersion,
        int graphVersion,
        int maxLocalNodes,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        LastTargetRelocationResult = "rejected";
        LastTargetReusedNodes = 0;
        LastTargetInvalidatedNodes = 0;
        if (IsSourceField)
        {
            LastTargetRelocationResult = "source-field";
            return false;
        }
        if (PublishedVersion < 0 || State != FlowFieldState.Ready)
        {
            LastTargetRelocationResult = "field-not-ready";
            return false;
        }
        if (IsBuilding || IsLocallyUpdating)
        {
            LastTargetRelocationResult = IsLocallyUpdating
                ? "already-local-updating"
                : "field-building";
            return false;
        }
        if (PublishedTargetCell < 0)
        {
            LastTargetRelocationResult = "no-published-target";
            return false;
        }
        if (newTargetCell < 0 || newTargetCell >= Published.NextCell.Length)
        {
            LastTargetRelocationResult = "new-target-invalid-cell";
            return false;
        }
        if (!HeightfieldKernels.MoveableBit(moveBits, moveByteOffset, newTargetCell))
        {
            LastTargetRelocationResult = "new-target-not-moveable";
            return false;
        }
        if (Published.RouteCost[newTargetCell] >= FlowFieldKernels.InfiniteCost)
        {
            LastTargetRelocationResult = "new-target-not-reachable-in-old-field";
            return false;
        }

        if (newTargetCell == PublishedTargetCell)
        {
            PublishedTargetVersion = newTargetVersion;
            LastTargetRelocationResult = "same-target";
            return true;
        }

        int oldGoal = PublishedTargetCell;
        if (Published.RouteCost[oldGoal] != 0 || Published.NextCell[oldGoal] >= 0)
        {
            LastTargetRelocationResult = "old-root-invalid";
            return false;
        }
        int cursor = newTargetCell;
        bool reachesOldGoal = false;
        for (int step = 0; step < Published.NextCell.Length; step++)
        {
            if (cursor == oldGoal)
            {
                reachesOldGoal = true;
                break;
            }
            int next = Published.NextCell[cursor];
            if (next < 0 || next >= Published.NextCell.Length || next == cursor) break;
            cursor = next;
        }
        if (!reachesOldGoal)
        {
            LastTargetRelocationResult = "new-target-path-does-not-reach-old-root";
            return false;
        }

        long oldGoalDistance = Published.RouteCost[newTargetCell];
        targetPreservedNodes.Clear();
        targetTraversal.Clear();
        targetTraversal.Add(newTargetCell);
        for (int i = 0; i < targetTraversal.Count; i++)
        {
            if (targetTraversal.Count > Published.NextCell.Length) return false;
            int cell = targetTraversal[i];
            if (targetPreservedNodes.Count >= maxLocalNodes)
            {
                LastTargetReusedNodes = targetPreservedNodes.Count;
                LastTargetRelocationResult = "preserved-subtree-over-budget";
                return false;
            }
            if (Published.RouteCost[cell] < oldGoalDistance)
            {
                LastTargetReusedNodes = targetPreservedNodes.Count;
                LastTargetRelocationResult = "preserved-cost-invariant";
                return false;
            }
            targetPreservedNodes.Add(cell);
            int childGeneration = NextLocalTreeValidationGeneration();
            int child = Published.FirstChild[cell];
            while (child >= 0)
            {
                if (!TryMarkLocalTreeCell(child, childGeneration))
                {
                    LastTargetRelocationResult = "invalid-child-chain";
                    return false;
                }
                if (Published.NextCell[child] == cell)
                    targetTraversal.Add(child);
                child = Published.NextSibling[child];
            }
        }

        targetInvalidNodes.Clear();
        targetTraversal.Clear();
        targetTraversal.Add(oldGoal);
        for (int i = 0; i < targetTraversal.Count; i++)
        {
            int cell = targetTraversal[i];
            if (cell == newTargetCell) continue;
            if (targetPreservedNodes.Count + targetInvalidNodes.Count >= maxLocalNodes)
            {
                LastTargetReusedNodes = targetPreservedNodes.Count;
                LastTargetInvalidatedNodes = targetInvalidNodes.Count;
                LastTargetRelocationResult = "remaining-region-over-budget";
                return false;
            }
            targetInvalidNodes.Add(cell);
            int childGeneration = NextLocalTreeValidationGeneration();
            int child = Published.FirstChild[cell];
            while (child >= 0)
            {
                if (!TryMarkLocalTreeCell(child, childGeneration))
                {
                    LastTargetRelocationResult = "invalid-child-chain";
                    return false;
                }
                if (Published.NextCell[child] == cell)
                    targetTraversal.Add(child);
                child = Published.NextSibling[child];
            }
        }

        CaptureBuildGraph(payload, mask, moveBits);

        FlowFieldKernels.DetachChild(
            newTargetCell, Published.NextCell,
            Published.FirstChild, Published.NextSibling, Published.PrevSibling);
        Published.NextCell[newTargetCell] = -1;
        Published.RouteCost[newTargetCell] = 0;
        Published.SourceCell[newTargetCell] = newTargetCell;

        for (int i = 1; i < targetPreservedNodes.Count; i++)
        {
            int cell = targetPreservedNodes[i];
            Published.RouteCost[cell] -= oldGoalDistance;
            Published.SourceCell[cell] = newTargetCell;
        }

        for (int i = 0; i < targetInvalidNodes.Count; i++)
            FlowFieldKernels.DetachChild(
                targetInvalidNodes[i], Published.NextCell,
                Published.FirstChild, Published.NextSibling, Published.PrevSibling);
        for (int i = 0; i < targetInvalidNodes.Count; i++)
        {
            int cell = targetInvalidNodes[i];
            Published.RouteCost[cell] = FlowFieldKernels.InfiniteCost;
            Published.NextCell[cell] = -1;
            Published.SourceCell[cell] = -1;
            Published.FirstChild[cell] = -1;
            Published.NextSibling[cell] = -1;
            Published.PrevSibling[cell] = -1;
            Published.HeapPosition[cell] = -1;
        }

        Published.HeapCount[0] = 0;
        localState[0] = 0;
        localState[1] = 0;
        for (int i = 0; i < targetPreservedNodes.Count; i++)
        {
            int cell = targetPreservedNodes[i];
            Published.HeapPosition[cell] = -1;
            FlowFieldKernels.HeapPushOrDecrease(
                cell, Published.RouteCost,
                Published.Heap, Published.HeapPosition, Published.HeapCount);
        }
        LastTargetReusedNodes = targetPreservedNodes.Count;
        LastTargetInvalidatedNodes = targetInvalidNodes.Count;
        LastTargetRelocationResult = "local";
        BuildingTargetCell = newTargetCell;
        BuildingTargetVersion = newTargetVersion;
        IsLocallyUpdating = true;
        State = FlowFieldState.Building;
        BuildingVersion = graphVersion;
        return true;
    }

    #endregion

    #region Local Relax Completion and Read Queries

    private void AddInvalidRoot(int cell)
    {
        if (localInvalidRootSet.Add(cell)) localInvalidRoots.Add(cell);
    }

    private void TrySeedCellFromOutgoing(
        int cell,
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits,
        HeightfieldGeometry geometry,
        int moveByteOffset,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed,
        int k)
    {
        if (cell < 0 || cell >= Published.NextCell.Length) return;
        for (int direction = 0; direction < HeightfieldKernels.DirectionCount; direction++)
        {
            for (int slot = 0; slot < k; slot++)
            {
                int candidate = FlowFieldKernels.LogicalOutgoingCandidate(
                    payload, mask, moveBits, geometry, moveByteOffset,
                    cell, direction, slot, useFallHops,
                    fallHopMaxSteps, fallHopNeedsDrop,
                    fallHopMinDropFixed,
                    requireFromMoveable);
                if (candidate < 0 || candidate == cell ||
                    Published.RouteCost[candidate] >= FlowFieldKernels.InfiniteCost)
                    continue;

                    long candidateCost = Published.RouteCost[candidate] + 1L;
                FlowFieldKernels.TryRelax(
                    candidateCost, candidate, cell,
                    Published.RouteCost, Published.NextCell, Published.SourceCell,
                    Published.FirstChild, Published.NextSibling, Published.PrevSibling,
                    Published.Heap, Published.HeapPosition, Published.HeapCount, true);
            }
        }
    }

    public JobHandle ScheduleLocalDecreaseStep(
        HeightfieldGeometry geometry,
        int moveByteOffset,
        int nodeQuota,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        FlowFieldRelaxStepJob job = CreateLocalDecreaseJob(
            geometry, moveByteOffset,
            nodeQuota, useFallHops, fallHopMaxSteps, fallHopNeedsDrop,
            fallHopMinDropFixed);
        return job.Schedule();
    }

    public void RunLocalDecreaseStep(
        HeightfieldGeometry geometry,
        int moveByteOffset,
        int nodeQuota,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        FlowFieldRelaxStepJob job = CreateLocalDecreaseJob(
            geometry, moveByteOffset,
            nodeQuota, useFallHops, fallHopMaxSteps, fallHopNeedsDrop,
            fallHopMinDropFixed);
        job.Run();
    }

    private FlowFieldRelaxStepJob CreateLocalDecreaseJob(
        HeightfieldGeometry geometry,
        int moveByteOffset,
        int nodeQuota,
        bool useFallHops,
        int fallHopMaxSteps,
        bool fallHopNeedsDrop,
        int fallHopMinDropFixed)
    {
        return new FlowFieldRelaxStepJob
        {
            Payload = buildPayload,
            Mask = buildMask,
            MoveBits = buildMoveBits,
            Geometry = geometry,
            MoveByteOffset = moveByteOffset,
            NextCell = Published.NextCell,
            Cost = Published.RouteCost,
            SourceCell = Published.SourceCell,
            FirstChild = Published.FirstChild,
            NextSibling = Published.NextSibling,
            PrevSibling = Published.PrevSibling,
            Heap = Published.Heap,
            HeapPosition = Published.HeapPosition,
            HeapCount = Published.HeapCount,
            AllowedBits = localAffectedBits,
            LimitToAllowedCells = localUpdateLimitedToAffected,
            LocalState = localState,
            NodeQuota = Math.Max(1, nodeQuota),
            UseFallHops = useFallHops,
            FallHopMaxSteps = Math.Max(1, fallHopMaxSteps),
            FallHopNeedsDrop = fallHopNeedsDrop,
            FallHopMinDropFixed = Math.Max(0, fallHopMinDropFixed),
            RequireFromMoveable = requireFromMoveable,
        };
    }

    public bool CompleteLocalDecreaseIfDone()
    {
        if (!IsLocallyUpdating || localState[0] != 1) return false;
        IsLocallyUpdating = false;
        PublishedVersion = BuildingVersion;
        GraphVersion = BuildingVersion;
        if (!IsSourceField)
        {
            PublishedTargetCell = BuildingTargetCell;
            PublishedTargetVersion = BuildingTargetVersion;
            BuildingTargetCell = -1;
            BuildingTargetVersion = -1;
        }
        BuildingVersion = -1;
        State = FlowFieldState.Ready;
        return true;
    }

    public void SetNoTarget(int version, int targetVersion = -1)
    {
        State = FlowFieldState.NoTarget;
        BuildingVersion = -1;
        GraphVersion = version;
        PublishedTargetCell = -1;
        PublishedTargetVersion = targetVersion;
        BuildingTargetCell = -1;
        BuildingTargetVersion = -1;
    }

    public bool TryGetNext(int cellId, out int nextCell)
    {
        // Local updates intentionally expose a bounded-lag view while Published is refined;
        // callers that require fully converged initial navigation gate on IsReady.
        if (Published == null || PublishedVersion < 0 ||
            State == FlowFieldState.Uninitialized ||
            State == FlowFieldState.NoTarget ||
            State == FlowFieldState.NoSource ||
            State == FlowFieldState.Failed ||
            cellId < 0 || cellId >= Published.NextCell.Length ||
            Published.RouteCost[cellId] >= FlowFieldKernels.InfiniteCost)
        {
            nextCell = -1;
            return false;
        }
        nextCell = Published.NextCell[cellId];
        return true;
    }

    public bool IsReachable(int cellId)
    {
        // Same bounded-lag semantics as TryGetNext.
        return Published != null &&
               PublishedVersion >= 0 &&
               State != FlowFieldState.Uninitialized &&
               State != FlowFieldState.NoTarget &&
               State != FlowFieldState.NoSource &&
               State != FlowFieldState.Failed &&
               cellId >= 0 && cellId < Published.RouteCost.Length &&
               Published.RouteCost[cellId] < FlowFieldKernels.InfiniteCost;
    }

    public long GetCost(int cellId)
    {
        if (!IsReachable(cellId)) return FlowFieldKernels.InfiniteCost;
        return Published.RouteCost[cellId];
    }

    public int GetSourceCell(int cellId)
    {
        if (!IsReachable(cellId) || !IsSourceField) return -1;
        return Published.SourceCell[cellId];
    }

    private void CaptureBuildGraph(
        NativeArray<byte> payload,
        NativeArray<ulong> mask,
        NativeArray<byte> moveBits)
    {
        EnsureBuildArray(ref buildPayload, payload.Length);
        EnsureBuildArray(ref buildMask, mask.Length);
        EnsureBuildArray(ref buildMoveBits, moveBits.Length);
        buildPayload.CopyFrom(payload);
        buildMask.CopyFrom(mask);
        buildMoveBits.CopyFrom(moveBits);
    }

    private static void EnsureBuildArray<T>(
        ref NativeArray<T> destination,
        int length) where T : struct
    {
        if (destination.IsCreated && destination.Length == length) return;
        if (destination.IsCreated) destination.Dispose();
        destination = new NativeArray<T>(Math.Max(1, length), Allocator.Persistent);
    }

    public void Dispose()
    {
        Published?.Dispose();
        Candidate?.Dispose();
        Published = null;
        Candidate = null;
        if (seeds.IsCreated) seeds.Dispose();
        if (localState.IsCreated) localState.Dispose();
        if (buildPayload.IsCreated) buildPayload.Dispose();
        if (buildMask.IsCreated) buildMask.Dispose();
        if (buildMoveBits.IsCreated) buildMoveBits.Dispose();
        if (localInvalidBits.IsCreated) localInvalidBits.Dispose();
        if (localAffectedBits.IsCreated) localAffectedBits.Dispose();
        if (localTreeValidationStamp.IsCreated)
            localTreeValidationStamp.Dispose();
        if (localInvalidNodeIds.IsCreated) localInvalidNodeIds.Dispose();
        if (localBoundaryFlags.IsCreated) localBoundaryFlags.Dispose();
    }
}

#endregion
