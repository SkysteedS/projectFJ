using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Mathematics;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// Scene-side owner of corpse source lookup, deterministic roll-path planning,
/// query-time height contribution, and per-Source player-ramp collision publication.
/// The corpse side consumes only the returned path snapshot; it never writes the heightfield or
/// the ramp collider directly.
/// </summary>
[DisallowMultipleComponent]
public class CorpseRollPlanner : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region Configuration, Reusable Planner State and Lifecycle

    [SerializeField] private FlowFieldService fields;
    [SerializeField] private ArenaHeightfield heightfield;
    [SerializeField] private CorpseRollSettings settings;

    private readonly List<int> pathCells = new List<int>(256);
    private readonly float[] directionAngles =
        new float[HeightfieldKernels.DirectionCount];
    private readonly int[] directionOrder =
        new int[HeightfieldKernels.DirectionCount];
    private readonly Dictionary<RampKey, CorpseRampColliderRuntime> ramps =
        new Dictionary<RampKey, CorpseRampColliderRuntime>();
    private readonly List<CorpseRampColliderRuntime> rampList =
        new List<CorpseRampColliderRuntime>(8);
    private readonly Queue<CorpseRampColliderRuntime> rampWorkQueue =
        new Queue<CorpseRampColliderRuntime>(8);
    private readonly HashSet<CorpseRampColliderRuntime> queuedRamps =
        new HashSet<CorpseRampColliderRuntime>();
    private readonly Stack<CorpseRollPlan> planPool =
        new Stack<CorpseRollPlan>(64);
    private System.Random random;

    public bool Ready =>
        ResolveReferences() && settings != null &&
        heightfield.IsReady && fields != null;

    private void Awake()
    {
        ResolveReferences();
        if (settings == null)
            if (enableLogs) Debug.LogError(
                $"[{nameof(CorpseRollPlanner)}] 未指定 CorpseRollSettings。", this);
        random = new System.Random(unchecked(
            (int)DateTime.UtcNow.Ticks ^ Environment.TickCount));
        PrewarmPlanPool();
    }

    private void Update()
    {
        AdvanceRampColliderPipeline();
    }

    private void OnDestroy()
    {
        for (int i = 0; i < rampList.Count; i++)
            rampList[i].Destroy();
        rampList.Clear();
        ramps.Clear();
        rampWorkQueue.Clear();
        queuedRamps.Clear();
        planPool.Clear();
    }

    #endregion

    #region Corpse Source Query, Roll Planning and Height Contribution

    /// <summary>
    /// Resolve the corpse's actual source field, simulate one roll path and immediately apply the
    /// final single-cell height contribution. A successful call is one corpse = one field = one cell.
    /// Source cells that already have a Source-policy route to their edge band return
    /// "source-already-connected" and do not create a roll plan or height contribution.
    /// </summary>
    public bool TryPlanAndContribute(
        int unitId,
        int bodyType,
        Vector3 anchorPosition,
        string edgeBandIdHint,
        out CorpseRollPlan plan,
        out string failure)
    {
        plan = null;
        failure = null;
        if (!ResolveReferences() || settings == null || !heightfield.IsReady)
        {
            failure = "planner-or-heightfield-not-ready";
            return false;
        }

        if (!heightfield.TrySnapNearest(
                anchorPosition,
                settings.positionSnapRadius,
                bodyType,
                out int sourceCell,
                out _))
        {
            failure = "corpse-position-cannot-snap";
            return false;
        }

        if (!TryResolveSourceBand(
                bodyType, sourceCell, edgeBandIdHint,
                out FlowFieldEdgeBandInfo sourceBand,
                out failure))
            return false;

        if (fields.IsSourceConnectedToEdge(
                sourceBand.EdgeBandId, bodyType, sourceCell))
        {
            failure = "source-already-connected";
            return false;
        }

        SimulateRoll(sourceBand.EdgeBandId, bodyType, sourceCell, pathCells);
        if (pathCells.Count == 0)
        {
            failure = "no-roll-path";
            return false;
        }

        int landingCell = pathCells[pathCells.Count - 1];
        Vector3 landingBefore = CellWorld(landingCell);
        if (!heightfield.ApplyDeltaY(
                landingBefore.x, landingBefore.y, landingBefore.z,
                settings.depositHeight))
        {
            failure = "landing-height-apply-failed";
            return false;
        }

        int finalFixedY = CellFixedY(landingCell);
        float finalSurfaceY = heightfield.FixedToWorld(finalFixedY);
        plan = RentPlan(pathCells.Count);
        Vector3[] waypoints = plan.Waypoints;
        float[] cumulativeDistances = plan.CumulativeDistances;
        float totalDistance = 0f;
        for (int i = 0; i < pathCells.Count; i++)
        {
            Vector3 point = CellWorld(pathCells[i]);
            // CellWorld is read after ApplyDeltaY, so the landing point must explicitly
            // use the surface captured before this query's contribution.
            if (i == pathCells.Count - 1)
                point.y = landingBefore.y;
            waypoints[i] = point;
            if (i > 0)
                totalDistance += Vector3.Distance(waypoints[i - 1], point);
            cumulativeDistances[i] = totalDistance;
        }

        plan.UnitId = unitId;
        plan.BodyType = bodyType;
        plan.EdgeBandId = sourceBand.EdgeBandId;
        plan.StartCell = sourceCell;
        plan.LandingCell = landingCell;
        plan.PathCount = pathCells.Count;
        plan.TotalDistance = totalDistance;
        plan.LandingSurfaceBeforeY = landingBefore.y;
        plan.FinalSurfaceY = finalSurfaceY;
        plan.HeightRevision = heightfield.HeightRevision;
        return true;
    }

    public void ReleasePlan(CorpseRollPlan plan)
    {
        if (plan == null || plan.Pooled) return;
        plan.Pooled = true;
        plan.PathCount = 0;
        plan.EdgeBandId = null;
        plan.TotalDistance = 0f;
        planPool.Push(plan);
    }

    private CorpseRollPlan RentPlan(int pathCount)
    {
        CorpseRollPlan plan = planPool.Count > 0
            ? planPool.Pop()
            : new CorpseRollPlan();
        plan.Pooled = false;
        plan.EnsureCapacity(pathCount);
        return plan;
    }

    private void PrewarmPlanPool()
    {
        const int poolSize = 64;
        int capacity = Mathf.Max(
            HeightfieldKernels.DirectionCount, pathCells.Capacity);
        while (planPool.Count < poolSize)
        {
            var plan = new CorpseRollPlan { Pooled = true };
            plan.EnsureCapacity(capacity);
            planPool.Push(plan);
        }
    }

    #endregion

    #region Ramp Landing Submission and Budgeted Publication Pipeline

    /// <summary>
    /// Called by the corpse side when the roll finishes. Height was already committed at query time;
    /// this only releases that contribution into the player-facing ramp collider.
    /// </summary>
    public bool NotifyCorpseLanded(CorpseRollPlan plan)
    {
        if (plan == null || settings == null ||
            !ResolveReferences() || !heightfield.IsReady)
            return false;

        RampKey key = new RampKey(plan.EdgeBandId, plan.BodyType);
        if (!ramps.TryGetValue(key, out CorpseRampColliderRuntime ramp))
        {
            ramp = new CorpseRampColliderRuntime(
                plan.EdgeBandId, plan.BodyType,
                settings.rampColliderLayer,
                enableLogs);
            ramps.Add(key, ramp);
            rampList.Add(ramp);
        }

        ramp.MarkCorpseLanded(plan.LandingCell);
        EnqueueRampIfNeeded(ramp);
        return true;
    }

    private void AdvanceRampColliderPipeline()
    {
        if (settings == null || !heightfield.IsReady ||
            rampList.Count == 0)
            return;

        long frameStarted = Stopwatch.GetTimestamp();
        RefreshRampWorkQueue();
        bool processedIncremental = false;

        while (ElapsedMilliseconds(
                   frameStarted, Stopwatch.GetTimestamp()) <
               settings.rampColliderFrameBudgetMs)
        {
            if (!TryPeekReadyRamp(out CorpseRampColliderRuntime ramp))
                return;

            bool largeTask =
                ramp.CookPending ||
                ramp.TopologyDirty ||
                (ramp.MeshUploadPending &&
                 ramp.DirtyHeightCells.Count == 0);
            if (largeTask)
            {
                // Large tasks occupy a frame by themselves and run only as the first work item.
                if (processedIncremental) return;
                DequeueReadyRamp(ramp);
                if (ramp.CookPending)
                {
                    ramp.CookAndSwap();
                }
                else if (ramp.TopologyDirty)
                {
                    ramp.BeginBuild(heightfield);
                    ramp.RebuildLogicalMesh(heightfield, settings);
                    ramp.EndBuild();
                    ramp.TopologyDirty = false;
                    ramp.DirtyHeightCells.Clear();
                    ramp.MeshUploadPending = true;
                }
                else
                {
                    ramp.BeginBuild(heightfield);
                    ramp.UploadPendingMesh();
                    ramp.EndBuild();
                    ramp.MeshUploadPending = false;
                    ramp.CookPending = true;
                }
                EnqueueRampIfNeeded(ramp);
                return;
            }

            DequeueReadyRamp(ramp);
            while (ramp.DirtyHeightCells.Count > 0 &&
                   ElapsedMilliseconds(
                       frameStarted, Stopwatch.GetTimestamp()) <
                   settings.rampColliderFrameBudgetMs)
            {
                int dirtyCell = default;
                foreach (int cell in ramp.DirtyHeightCells)
                {
                    dirtyCell = cell;
                    break;
                }
                ramp.DirtyHeightCells.Remove(dirtyCell);
                ramp.BeginBuild(heightfield);
                ramp.ProcessHeightCell(dirtyCell, heightfield);
                ramp.EndBuild();
            }

            if (ramp.DirtyHeightCells.Count == 0 &&
                ramp.LogicalMeshDirty)
                ramp.MeshUploadPending = true;
            EnqueueRampIfNeeded(ramp);
            processedIncremental = true;
        }
    }

    private void RefreshRampWorkQueue()
    {
        for (int i = 0; i < rampList.Count; i++)
            EnqueueRampIfNeeded(rampList[i]);
    }

    private void EnqueueRampIfNeeded(CorpseRampColliderRuntime ramp)
    {
        if (ramp == null || !ramp.HasPendingWork)
            return;
        if (queuedRamps.Add(ramp))
            rampWorkQueue.Enqueue(ramp);
    }

    private bool TryPeekReadyRamp(out CorpseRampColliderRuntime ramp)
    {
        while (rampWorkQueue.Count > 0)
        {
            ramp = rampWorkQueue.Peek();
            if (ramp != null && ramp.HasPendingWork)
                return true;

            rampWorkQueue.Dequeue();
            if (ramp != null)
                queuedRamps.Remove(ramp);
        }

        ramp = null;
        return false;
    }

    private void DequeueReadyRamp(CorpseRampColliderRuntime expected)
    {
        CorpseRampColliderRuntime ramp = rampWorkQueue.Dequeue();
        queuedRamps.Remove(ramp);
        if (ramp == expected) return;

        if (ramp != null)
            EnqueueRampIfNeeded(ramp);
        throw new InvalidOperationException(
            "CorpseRampCollider FIFO queue invariant violated.");
    }

    #endregion

    #region Source Resolution, Roll Simulation and Direction Rules

    private bool ResolveReferences()
    {
        if (fields == null)
            fields = FindObjectOfType<FlowFieldService>();
        if (heightfield == null)
            heightfield = FindObjectOfType<ArenaHeightfield>();
        return fields != null && heightfield != null;
    }

    private bool TryResolveSourceBand(
        int bodyType,
        int sourceCell,
        string edgeBandIdHint,
        out FlowFieldEdgeBandInfo sourceBand,
        out string failure)
    {
        sourceBand = default;
        failure = null;
        if (!string.IsNullOrEmpty(edgeBandIdHint) &&
            fields.IsSourceCell(edgeBandIdHint, bodyType, sourceCell) &&
            fields.TryGetEdgeBandInfo(edgeBandIdHint, bodyType, out sourceBand))
            return true;

        bool found = false;
        int matchCount = 0;
        IReadOnlyList<FlowFieldEdgeBandInfo> bands = fields.RegisteredEdgeBands;
        for (int i = 0; i < bands.Count; i++)
        {
            FlowFieldEdgeBandInfo candidate = bands[i];
            if (candidate.BodyType != bodyType ||
                !fields.IsSourceCell(candidate.EdgeBandId, bodyType, sourceCell))
                continue;
            matchCount++;
            if (!found)
            {
                sourceBand = candidate;
                found = true;
            }
        }

        if (matchCount == 1) return true;
        failure = matchCount == 0
            ? "corpse-not-on-source-cell"
            : "corpse-source-cell-ambiguous";
        if (matchCount > 1)
        {
            if (enableLogs) Debug.LogWarning(
                $"[{nameof(CorpseRollPlanner)}] cell={sourceCell} body={bodyType} " +
                $"同时属于 {matchCount} 个 Source 场，需要 edgeBandIdHint。", this);
        }
        sourceBand = default;
        return false;
    }

    private void SimulateRoll(
        string edgeBandId,
        int bodyType,
        int startCell,
        List<int> cells)
    {
        // By design this is geometric downhill rolling over the height surface; navigation
        // moveBits / adjacency / clearance are not part of the roll decision.
        cells.Clear();
        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        int reposeFixed = Mathf.Max(
            1, Mathf.RoundToInt(settings.reposeDrop / heightfield.HeightStep));
        int bandFixed = Mathf.Max(
            0, Mathf.RoundToInt(settings.choiceBand / heightfield.HeightStep));
        int currentCell = startCell;
        cells.Add(currentCell);

        for (int step = 1; step < settings.maxPathSteps; step++)
        {
            int currentColumn = HeightfieldKernels.ColOf(currentCell, k);
            int currentY = CellFixedY(currentCell);
            bool shifted = HeightfieldKernels.RowShifted(
                currentColumn / geo.columnsPerRow);
            bool limitDirection = TryGetDirectionMask(
                edgeBandId, bodyType, currentCell, out int allowedDirectionMask);

            int maxDrop = 0;
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                int neighbourColumn = currentColumn +
                    HeightfieldKernels.DirectionColumnOffset(
                        shifted, d, geo.columnsPerRow);
                if (neighbourColumn < 0 ||
                    neighbourColumn >= geo.columnCount)
                    continue;
                if (!TryFindSurfaceBelow(
                        neighbourColumn, currentY,
                        out int candidateSlot, out int neighbourY))
                    continue;
                int drop = currentY - neighbourY;
                if (drop < reposeFixed) continue;
                int candidateCell = HeightfieldKernels.CellId(
                    neighbourColumn, candidateSlot, k);
                if (limitDirection &&
                    !IsDirectionAllowed(
                        edgeBandId, bodyType, currentCell, candidateCell,
                        d, allowedDirectionMask))
                    continue;
                maxDrop = Mathf.Max(maxDrop, drop);
            }
            if (maxDrop <= 0) break;

            int candidateCount = 0;
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                int neighbourColumn = currentColumn +
                    HeightfieldKernels.DirectionColumnOffset(
                        shifted, d, geo.columnsPerRow);
                if (neighbourColumn < 0 ||
                    neighbourColumn >= geo.columnCount)
                    continue;
                if (!TryFindSurfaceBelow(
                        neighbourColumn, currentY,
                        out int candidateSlot, out int neighbourY))
                    continue;
                int drop = currentY - neighbourY;
                if (drop < reposeFixed || maxDrop - drop > bandFixed)
                    continue;
                int candidateCell = HeightfieldKernels.CellId(
                    neighbourColumn, candidateSlot, k);
                if (limitDirection &&
                    !IsDirectionAllowed(
                        edgeBandId, bodyType, currentCell, candidateCell,
                        d, allowedDirectionMask))
                    continue;
                candidateCount++;
            }
            if (candidateCount == 0) break;

            float totalWeight = 0f;
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                int neighbourColumn = currentColumn +
                    HeightfieldKernels.DirectionColumnOffset(
                        shifted, d, geo.columnsPerRow);
                if (neighbourColumn < 0 ||
                    neighbourColumn >= geo.columnCount)
                    continue;
                if (!TryFindSurfaceBelow(
                        neighbourColumn, currentY,
                        out int candidateSlot, out int neighbourY))
                    continue;
                int drop = currentY - neighbourY;
                if (drop < reposeFixed || maxDrop - drop > bandFixed)
                    continue;
                int candidateCell = HeightfieldKernels.CellId(
                    neighbourColumn, candidateSlot, k);
                if (limitDirection &&
                    !IsDirectionAllowed(
                        edgeBandId, bodyType, currentCell, candidateCell,
                        d, allowedDirectionMask))
                    continue;
                totalWeight += CandidateWeight(
                    edgeBandId, bodyType, candidateCell);
            }

            float pick = (float)random.NextDouble() * totalWeight;
            int chosenColumn = -1;
            int chosenSlot = -1;
            float cumulative = 0f;
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                int neighbourColumn = currentColumn +
                    HeightfieldKernels.DirectionColumnOffset(
                        shifted, d, geo.columnsPerRow);
                if (neighbourColumn < 0 ||
                    neighbourColumn >= geo.columnCount)
                    continue;
                if (!TryFindSurfaceBelow(
                        neighbourColumn, currentY,
                        out int candidateSlot, out int neighbourY))
                    continue;
                int drop = currentY - neighbourY;
                if (drop < reposeFixed || maxDrop - drop > bandFixed)
                    continue;
                int candidateCell = HeightfieldKernels.CellId(
                    neighbourColumn, candidateSlot, k);
                if (limitDirection &&
                    !IsDirectionAllowed(
                        edgeBandId, bodyType, currentCell, candidateCell,
                        d, allowedDirectionMask))
                    continue;
                cumulative += CandidateWeight(
                    edgeBandId, bodyType, candidateCell);
                if (cumulative < pick) continue;
                chosenColumn = neighbourColumn;
                chosenSlot = candidateSlot;
                break;
            }
            if (chosenColumn < 0) break;

            currentCell = HeightfieldKernels.CellId(chosenColumn, chosenSlot, k);
            cells.Add(currentCell);
        }
    }

    private float CandidateWeight(
        string edgeBandId,
        int bodyType,
        int candidateCell)
    {
        float weight = 1f;
        if (fields.TryGetSourceSeed(
                edgeBandId, bodyType, candidateCell,
                out FlowFieldSourceSeed seed))
        {
            weight += settings.sourcePriorityWeight /
                      (1f + Mathf.Max(0, seed.PriorityRank));
        }
        return weight;
    }

    private bool TryGetDirectionMask(
        string edgeBandId,
        int bodyType,
        int currentCell,
        out int allowedDirectionMask)
    {
        allowedDirectionMask =
            (1 << HeightfieldKernels.DirectionCount) - 1;
        if (!fields.TryGetEdgeBandDefinition(
                edgeBandId, bodyType,
                out FlowFieldEdgeBandDefinition definition) ||
            !definition.limitSourceSearchDirection ||
            !TryResolveDirection(definition, out Vector3 forward))
            return false;

        if (!fields.TryGetRouteInfo(
                edgeBandId, bodyType, FlowFieldKind.Source, currentCell,
                out long routeCost, out _) ||
            routeCost > int.MaxValue)
            return false;

        int ring = Mathf.Max(0, (int)routeCost);
        int tier1End = Mathf.Max(0, settings.tier1EndRing);
        int tier2End = Mathf.Max(tier1End, settings.tier2EndRing);
        int tier = ring <= tier1End
            ? 1
            : ring <= tier2End ? 2 : 3;

        HeightfieldGeometry geo = heightfield.Geometry;
        int k = geo.slotCapacity;
        int currentColumn = HeightfieldKernels.ColOf(currentCell, k);
        bool shifted = HeightfieldKernels.RowShifted(
            currentColumn / geo.columnsPerRow);
        Vector2 origin = heightfield.OriginXZ;
        float2 currentXZ = ColumnCenterXZ(currentColumn, origin);
        forward.y = 0f;
        forward.Normalize();

        for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
        {
            directionOrder[d] = d;
            int neighbourColumn = currentColumn +
                HeightfieldKernels.DirectionColumnOffset(
                    shifted, d, geo.columnsPerRow);
            if (neighbourColumn < 0 ||
                neighbourColumn >= geo.columnCount)
            {
                directionAngles[d] = float.MaxValue;
                continue;
            }
            float2 neighbourXZ = ColumnCenterXZ(neighbourColumn, origin);
            Vector3 direction = new Vector3(
                neighbourXZ.x - currentXZ.x,
                0f,
                neighbourXZ.y - currentXZ.y);
            directionAngles[d] = direction.sqrMagnitude > 1e-8f
                ? Vector3.Angle(forward, direction)
                : float.MaxValue;
        }

        for (int i = 0; i < HeightfieldKernels.DirectionCount - 1; i++)
        {
            int best = i;
            for (int j = i + 1;
                 j < HeightfieldKernels.DirectionCount;
                 j++)
            {
                if (directionAngles[directionOrder[j]] <
                    directionAngles[directionOrder[best]])
                    best = j;
            }
            if (best == i) continue;
            int swap = directionOrder[i];
            directionOrder[i] = directionOrder[best];
            directionOrder[best] = swap;
        }

        allowedDirectionMask = 0;
        for (int i = 0; i < tier * 2; i++)
            allowedDirectionMask |= 1 << directionOrder[i];
        return allowedDirectionMask !=
               (1 << HeightfieldKernels.DirectionCount) - 1;
    }

    private bool IsDirectionAllowed(
        string edgeBandId,
        int bodyType,
        int fromCell,
        int toCell,
        int direction,
        int allowedDirectionMask)
    {
        if (fields.IsSourceCell(edgeBandId, bodyType, fromCell) &&
            fields.IsSourceCell(edgeBandId, bodyType, toCell))
            return true;
        return (allowedDirectionMask & (1 << direction)) != 0;
    }

    private float2 ColumnCenterXZ(int column, Vector2 origin)
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        int row = HeightfieldKernels.PlayableRowOf(
            column, geo.columnsPerRow);
        int playableColumn = HeightfieldKernels.PlayableColOf(
            column, geo.columnsPerRow);
        return HeightfieldKernels.ColumnCenterXZ(
            row, playableColumn, origin.x, origin.y,
            heightfield.CellSpacing, heightfield.RowPitch);
    }

    private bool TryFindSurfaceBelow(
        int column,
        int ceilingY,
        out int slot,
        out int surfaceY)
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        int count = HeightfieldKernels.CountAt(
            heightfield.Payload, column, geo.columnStride);
        slot = -1;
        surfaceY = int.MinValue;
        for (int i = 0; i < count; i++)
        {
            int y = HeightfieldKernels.SlotYAt(
                heightfield.Payload, column, i, geo.columnStride);
            if (y >= ceilingY) continue;
            if (slot < 0 || y > surfaceY)
            {
                slot = i;
                surfaceY = y;
            }
        }
        return slot >= 0;
    }

    private Vector3 CellWorld(int cell)
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        return FlowFieldSourceBuilder.CellWorld(
            heightfield, cell, geo.slotCapacity, geo);
    }

    private int CellFixedY(int cell)
    {
        HeightfieldGeometry geo = heightfield.Geometry;
        return HeightfieldKernels.SlotYAt(
            heightfield.Payload,
            HeightfieldKernels.ColOf(cell, geo.slotCapacity),
            HeightfieldKernels.SlotOf(cell, geo.slotCapacity),
            geo.columnStride);
    }

    private static bool TryResolveDirection(
        FlowFieldEdgeBandDefinition definition,
        out Vector3 direction)
    {
        if (definition.sourceDirectionMode !=
                FlowSourceDirectionMode.WorldDirection &&
            definition.edgeFrom != null &&
            definition.edgeTo != null)
        {
            Vector3 tangent =
                definition.edgeTo.position - definition.edgeFrom.position;
            tangent.y = 0f;
            if (tangent.sqrMagnitude > 1e-8f)
            {
                direction = Vector3.Cross(
                    Vector3.up, tangent.normalized).normalized;
                if (definition.sourceDirectionMode ==
                    FlowSourceDirectionMode.EdgeNormalLeft)
                    direction = -direction;
                return true;
            }
        }

        direction = new Vector3(
            definition.sourceSearchDirection.x,
            0f,
            definition.sourceSearchDirection.z);
        if (direction.sqrMagnitude <= 1e-8f) return false;
        direction.Normalize();
        return true;
    }

    #endregion

    #region Gizmos and Lookup Types

    private void OnDrawGizmos()
    {
        if (settings == null || !settings.showRampColliderGizmos)
            return;
        for (int i = 0; i < rampList.Count; i++)
        {
            CorpseRampColliderRuntime ramp = rampList[i];
            Gizmos.color = new Color(1f, 0.55f, 0.1f, 0.95f);
            for (int j = 0; j < ramp.DebugBottomVertices.Count; j++)
                Gizmos.DrawSphere(
                    ramp.DebugBottomVertices[j], 0.025f);
            Gizmos.color = new Color(0.1f, 0.9f, 1f, 0.5f);
            Gizmos.DrawWireCube(
                ramp.LastBounds.center, ramp.LastBounds.size);
        }
    }

    private static float ElapsedMilliseconds(long start, long end)
    {
        return (float)(
            (end - start) * 1000.0 /
            Stopwatch.Frequency);
    }

    private readonly struct RampKey : IEquatable<RampKey>
    {
        private readonly string edgeBandId;
        private readonly int bodyType;

        public RampKey(string edgeBandId, int bodyType)
        {
            this.edgeBandId = edgeBandId;
            this.bodyType = bodyType;
        }

        public bool Equals(RampKey other)
        {
            return bodyType == other.bodyType &&
                   string.Equals(
                       edgeBandId, other.edgeBandId,
                       StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is RampKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((edgeBandId != null
                    ? edgeBandId.GetHashCode()
                    : 0) * 397) ^ bodyType;
            }
        }
    }

    #endregion
}

/// <summary>
/// Completed world-space roll snapshot returned to the corpse side.
/// Treat it as read-only after publication. Instances and their two capacity buffers are pooled by
/// <see cref="CorpseRollPlanner"/> and released after the landing notification is consumed.
/// </summary>
public sealed class CorpseRollPlan
{
    public int UnitId;
    public int BodyType;
    public string EdgeBandId;
    public int StartCell;
    public int LandingCell;
    public Vector3[] Waypoints;
    public float[] CumulativeDistances;
    public int PathCount;
    public float TotalDistance;
    public float LandingSurfaceBeforeY;
    public float FinalSurfaceY;
    public int HeightRevision;
    internal bool Pooled;

    internal void EnsureCapacity(int count)
    {
        if (Waypoints == null || Waypoints.Length < count)
            Waypoints = new Vector3[count];
        if (CumulativeDistances == null ||
            CumulativeDistances.Length < count)
            CumulativeDistances = new float[count];
    }

    public Vector3 Sample(float normalizedDistance)
    {
        if (Waypoints == null || PathCount <= 0)
            return Vector3.zero;
        if (PathCount == 1 || TotalDistance <= 1e-5f)
            return Waypoints[PathCount - 1];

        float distance = Mathf.Clamp01(normalizedDistance) * TotalDistance;
        for (int i = 1; i < PathCount; i++)
        {
            if (distance > CumulativeDistances[i]) continue;
            float span = CumulativeDistances[i] - CumulativeDistances[i - 1];
            float t = span <= 1e-5f
                ? 1f
                : (distance - CumulativeDistances[i - 1]) / span;
            return Vector3.LerpUnclamped(
                Waypoints[i - 1], Waypoints[i], t);
        }
        return Waypoints[PathCount - 1];
    }
}
