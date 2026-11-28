using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Runtime collision surface for one `(edgeBand, bodyType)` Source field.
/// Two MeshColliders stay resident and alternate as working/idle slots. Each published version
/// creates a new immutable world-space Mesh for the idle slot; the retired Mesh is detached and
/// destroyed after the slot becomes idle.
/// </summary>
internal sealed class CorpseRampColliderRuntime
{
    private readonly bool enableLogs;

    #region Constants, Runtime State and Collider Slots

    private const MeshColliderCookingOptions ProductionCooking =
        MeshColliderCookingOptions.CookForFasterSimulation |
        MeshColliderCookingOptions.WeldColocatedVertices |
        MeshColliderCookingOptions.UseFastMidphase;

    private sealed class HeightAccumulator
    {
        public float X;
        public float Z;
        public float HeightSum;
        public int Count;
    }

    private static readonly Vector2Int[] Neighbours =
    {
        new Vector2Int(1, 0),
        new Vector2Int(1, -1),
        new Vector2Int(0, -1),
        new Vector2Int(-1, 0),
        new Vector2Int(-1, 1),
        new Vector2Int(0, 1),
    };

    public readonly string EdgeBandId;
    public readonly int BodyType;
    public readonly HashSet<int> LandedCells = new HashSet<int>();
    public readonly HashSet<int> DirtyHeightCells = new HashSet<int>();
    public readonly HashSet<int> CoverageCells = new HashSet<int>();
    public readonly List<Vector3> DebugBottomVertices =
        new List<Vector3>(256);

    public bool TopologyDirty;
    public bool MeshUploadPending;
    public bool CookPending;
    public bool LogicalMeshDirty;
    public bool HasPublishedCollider;
    public int ActiveSlot = -1;
    private int pendingSlot = -1;
    private int meshVersion;
    private readonly int[] colliderGenerations = new int[2];
    private Bounds pendingBounds;
    private bool cookFailureLogged;
    public Bounds LastBounds;

    private readonly GameObject root;
    private readonly Mesh[] meshes = new Mesh[2];
    private readonly MeshCollider[] colliders = new MeshCollider[2];
    private readonly List<Vector3> vertices = new List<Vector3>(4096);
    private readonly List<int> triangles = new List<int>(8192);
    private readonly HashSet<int> changedVertices = new HashSet<int>();

    private readonly Dictionary<int, int[]> innerIndices =
        new Dictionary<int, int[]>();
    private readonly Dictionary<int, int[]> edgeIndicesByCell =
        new Dictionary<int, int[]>();
    private readonly Dictionary<int, int[]> cornerIndicesByCell =
        new Dictionary<int, int[]>();
    private readonly Dictionary<int, long[]> edgeKeysByCell =
        new Dictionary<int, long[]>();
    private readonly Dictionary<int, long[]> cornerKeysByCell =
        new Dictionary<int, long[]>();
    private readonly Dictionary<long, int> edgeIndexByKey =
        new Dictionary<long, int>();
    private readonly Dictionary<long, int> cornerIndexByKey =
        new Dictionary<long, int>();
    private readonly Dictionary<long, List<int>> edgeCellsByKey =
        new Dictionary<long, List<int>>();
    private readonly Dictionary<long, List<int>> cornerCellsByKey =
        new Dictionary<long, List<int>>();

    public bool HasPendingWork =>
        TopologyDirty || DirtyHeightCells.Count > 0 ||
        MeshUploadPending || CookPending || LogicalMeshDirty;

    public CorpseRampColliderRuntime(
        string edgeBandId,
        int bodyType,
        int layer,
        bool logEnabled)
    {
        enableLogs = logEnabled;
        EdgeBandId = edgeBandId;
        BodyType = bodyType;
        root = new GameObject($"CorpseRampCollider[{edgeBandId}:{bodyType}]");
        root.layer = layer;

        for (int i = 0; i < 2; i++)
        {
            var colliderObject = new GameObject("MeshCollider_" + i);
            colliderObject.layer = layer;
            colliderObject.transform.SetParent(root.transform, false);
            MeshCollider collider = colliderObject.AddComponent<MeshCollider>();
            collider.convex = false;
            collider.cookingOptions = ProductionCooking;
            collider.enabled = false;
            colliders[i] = collider;
        }
    }

    #endregion

    #region Landing Marks, Topology Rebuild and Incremental Vertex Updates

    public void MarkCorpseLanded(int landingCell)
    {
        bool newlyLanded = LandedCells.Add(landingCell);
        // A halo cell becoming an active landing cell can expand the one-ring
        // coverage around it, so footprint changes always rebuild topology.
        if (!HasPublishedCollider || newlyLanded ||
            !CoverageCells.Contains(landingCell))
        {
            TopologyDirty = true;
            LogicalMeshDirty = true;
            return;
        }

        DirtyHeightCells.Add(landingCell);
        LogicalMeshDirty = true;
    }

    public void RebuildLogicalMesh(
        ArenaHeightfield heightfield,
        CorpseRollSettings settings)
    {
        // Known topology-frame managed allocations: temporary dictionaries, per-cell index arrays
        // and per-corner accumulators are rebuilt here. Only height-only updates are incremental.
        vertices.Clear();
        triangles.Clear();
        innerIndices.Clear();
        edgeIndicesByCell.Clear();
        cornerIndicesByCell.Clear();
        edgeKeysByCell.Clear();
        cornerKeysByCell.Clear();
        edgeIndexByKey.Clear();
        cornerIndexByKey.Clear();
        edgeCellsByKey.Clear();
        cornerCellsByKey.Clear();
        DebugBottomVertices.Clear();

        RebuildCoverage(heightfield);
        var edgeAccumulators = new Dictionary<long, HeightAccumulator>(
            CoverageCells.Count * 3);
        var cornerAccumulators = new Dictionary<long, HeightAccumulator>(
            CoverageCells.Count * 2);
        float cornerRadius = heightfield.CellSpacing / Mathf.Sqrt(3f);

        var coverage = new List<int>(CoverageCells);
        coverage.Sort();
        for (int ci = 0; ci < coverage.Count; ci++)
        {
            int cell = coverage[ci];
            Vector3 center = CellWorld(heightfield, cell);
            float height = CellWorldY(heightfield, cell);
            var corners = new Vector3[6];
            var cornerKeys = new long[6];
            for (int i = 0; i < 6; i++)
            {
                float angle = Mathf.Deg2Rad * (90f + 60f * i);
                corners[i] = new Vector3(
                    center.x + Mathf.Cos(angle) * cornerRadius,
                    height,
                    center.z + Mathf.Sin(angle) * cornerRadius);
                long key = XZKey(corners[i].x, corners[i].z);
                cornerKeys[i] = key;
                if (!cornerAccumulators.TryGetValue(
                        key, out HeightAccumulator accumulator))
                {
                    accumulator = new HeightAccumulator
                    {
                        X = corners[i].x,
                        Z = corners[i].z,
                    };
                    cornerAccumulators.Add(key, accumulator);
                }
                accumulator.HeightSum += height;
                accumulator.Count++;
                AddOwner(cornerCellsByKey, key, cell);
            }
            cornerKeysByCell[cell] = cornerKeys;

            var edgeKeys = new long[6];
            for (int i = 0; i < 6; i++)
            {
                Vector3 a = corners[i];
                Vector3 b = corners[(i + 1) % 6];
                float x = (a.x + b.x) * 0.5f;
                float z = (a.z + b.z) * 0.5f;
                long key = XZKey(x, z);
                edgeKeys[i] = key;
                if (!edgeAccumulators.TryGetValue(
                        key, out HeightAccumulator accumulator))
                {
                    accumulator = new HeightAccumulator { X = x, Z = z };
                    edgeAccumulators.Add(key, accumulator);
                }
                accumulator.HeightSum += height;
                accumulator.Count++;
                AddOwner(edgeCellsByKey, key, cell);
            }
            edgeKeysByCell[cell] = edgeKeys;
        }

        foreach (KeyValuePair<long, HeightAccumulator> pair in
                 cornerAccumulators)
        {
            HeightAccumulator corner = pair.Value;
            cornerIndexByKey[pair.Key] = vertices.Count;
            vertices.Add(new Vector3(
                corner.X,
                corner.HeightSum / Mathf.Max(1, corner.Count),
                corner.Z));
        }
        foreach (KeyValuePair<long, HeightAccumulator> pair in
                 edgeAccumulators)
        {
            HeightAccumulator edge = pair.Value;
            edgeIndexByKey[pair.Key] = vertices.Count;
            vertices.Add(new Vector3(
                edge.X,
                edge.HeightSum / Mathf.Max(1, edge.Count),
                edge.Z));
        }

        for (int ci = 0; ci < coverage.Count; ci++)
        {
            int cell = coverage[ci];
            Vector3 center = CellWorld(heightfield, cell);
            float height = CellWorldY(heightfield, cell);
            var inner = new int[6];
            var edges = new int[6];
            var corners = new int[6];
            for (int i = 0; i < 6; i++)
            {
                long cornerKey = cornerKeysByCell[cell][i];
                int cornerIndex = cornerIndexByKey[cornerKey];
                Vector3 corner = vertices[cornerIndex];
                inner[i] = vertices.Count;
                vertices.Add(new Vector3(
                    (center.x + corner.x) * 0.5f,
                    height,
                    (center.z + corner.z) * 0.5f));
                edges[i] = edgeIndexByKey[edgeKeysByCell[cell][i]];
                corners[i] = cornerIndex;
            }
            innerIndices[cell] = inner;
            edgeIndicesByCell[cell] = edges;
            cornerIndicesByCell[cell] = corners;
        }

        for (int ci = 0; ci < coverage.Count; ci++)
        {
            int[] inner = innerIndices[coverage[ci]];
            for (int i = 1; i < 5; i++)
            {
                AddTriangleUp(
                    vertices, triangles,
                    inner[0], inner[i], inner[i + 1]);
            }
        }

        for (int ci = 0; ci < coverage.Count; ci++)
        {
            int cell = coverage[ci];
            int[] inner = innerIndices[cell];
            int[] edges = edgeIndicesByCell[cell];
            int[] corners = cornerIndicesByCell[cell];
            for (int i = 0; i < 6; i++)
            {
                int next = (i + 1) % 6;
                int previous = (i + 5) % 6;
                AddTriangleUp(
                    vertices, triangles,
                    inner[i], inner[next], edges[i]);
                AddTriangleUp(
                    vertices, triangles,
                    inner[i], edges[previous], corners[i]);
                AddTriangleUp(
                    vertices, triangles,
                    inner[i], corners[i], edges[i]);
            }
        }

        float bottomY = settings.rampColliderBottomWorldY;
        for (int ci = 0; ci < coverage.Count; ci++)
        {
            int cell = coverage[ci];
            long[] keys = cornerKeysByCell[cell];
            int[] corners = cornerIndicesByCell[cell];
            int[] edges = edgeIndicesByCell[cell];
            for (int i = 0; i < 6; i++)
            {
                int next = (i + 1) % 6;
                if (HasCoverageNeighbourAcrossEdge(
                        cell, keys[i], keys[next]))
                    continue;
                AddWallSegment(
                    cell, corners[i], edges[i], bottomY);
                AddWallSegment(
                    cell, edges[i], corners[next], bottomY);
            }
        }

        LogicalMeshDirty = true;
    }

    public bool ProcessHeightCell(
        int cell,
        ArenaHeightfield heightfield)
    {
        if (!innerIndices.TryGetValue(cell, out int[] inner) ||
            !edgeIndicesByCell.TryGetValue(cell, out int[] edges) ||
            !cornerIndicesByCell.TryGetValue(cell, out int[] corners))
        {
            TopologyDirty = true;
            return false;
        }

        changedVertices.Clear();
        float height = CellWorldY(heightfield, cell);
        for (int i = 0; i < 6; i++)
            SetVertexHeight(heightfield, inner[i], height);
        long[] edgeKeys = edgeKeysByCell[cell];
        for (int i = 0; i < 6; i++)
        {
            SetVertexHeight(
                heightfield,
                edgeIndexByKey[edgeKeys[i]],
                AverageHeight(heightfield, edgeCellsByKey[edgeKeys[i]]));
        }
        long[] cornerKeys = cornerKeysByCell[cell];
        for (int i = 0; i < 6; i++)
        {
            SetVertexHeight(
                heightfield,
                cornerIndexByKey[cornerKeys[i]],
                AverageHeight(heightfield, cornerCellsByKey[cornerKeys[i]]));
        }
        LogicalMeshDirty = true;
        return true;
    }

    #endregion

    #region Immutable Mesh Upload, Bake, Failure Recovery and Working/Idle Swap

    public float UploadPendingMesh()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int targetSlot = GetTargetSlot();
        MeshCollider targetCollider = colliders[targetSlot];
        // The target slot is idle. Detach and retire its previous Mesh before
        // creating the next immutable version used by the stable MeshCollider.
        targetCollider.enabled = false;
        targetCollider.sharedMesh = null;

        Mesh previous = meshes[targetSlot];
        // The stable Collider receives a new immutable Mesh each published version. This is an
        // intentional event-frame allocation required to avoid reuse of stale cooked data.
        Mesh target = new Mesh
        {
            name = $"CorpseRamp[{EdgeBandId}:{BodyType}]" +
                   $"_slot{targetSlot}_v{meshVersion++}",
            indexFormat = UnityEngine.Rendering.IndexFormat.UInt32,
        };
        meshes[targetSlot] = target;
        target.SetVertices(vertices);
        target.subMeshCount = 1;
        target.SetTriangles(triangles, 0, false);
        target.RecalculateBounds();
        pendingSlot = targetSlot;
        pendingBounds = target.bounds;
        if (previous != null)
            Object.Destroy(previous);
        return ElapsedMilliseconds(
            started, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    public float CookAndSwap()
    {
        int targetSlot = pendingSlot >= 0
            ? pendingSlot
            : GetTargetSlot();
        MeshCollider targetCollider = colliders[targetSlot];
        int previousActive = ActiveSlot;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool cooked = TryCook(
            targetCollider, targetSlot, ProductionCooking);

        if (!cooked)
        {
            MeshCollider replacement = TryReplaceCollider(
                targetCollider, targetSlot);
            if (replacement != null)
            {
                targetCollider = replacement;
                cooked = true;
            }
        }

        if (!cooked)
        {
            targetCollider.enabled = false;
            CookPending = false;
            MeshUploadPending = false;
            if (!cookFailureLogged)
            {
                if (enableLogs) Debug.LogError(
                    $"[CorpseRampCollider] publish failed " +
                    $"band={EdgeBandId} body={BodyType}; " +
                    $"keeping previous active slot={previousActive}",
                    targetCollider);
                cookFailureLogged = true;
            }
            // Do not retry the same failed logical version every frame. The next
            // corpse landing marks the ramp dirty again and will build a new mesh.
            LogicalMeshDirty = false;
            pendingSlot = -1;
            return ElapsedMilliseconds(
                started, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        targetCollider.cookingOptions = ProductionCooking;
        targetCollider.enabled = true;
        if (HasPublishedCollider && previousActive >= 0 &&
            previousActive < colliders.Length)
            colliders[previousActive].enabled = false;
        ActiveSlot = targetSlot;
        HasPublishedCollider = true;
        cookFailureLogged = false;
        LastBounds = pendingBounds;
        CookPending = false;
        MeshUploadPending = false;
        LogicalMeshDirty = false;
        pendingSlot = -1;
        return ElapsedMilliseconds(
            started, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    private bool TryCook(
        MeshCollider collider,
        int slot,
        MeshColliderCookingOptions options)
    {
        return TryAssignMesh(collider, meshes[slot], options);
    }

    private MeshCollider TryReplaceCollider(
        MeshCollider failedCollider,
        int slot)
    {
        int generation = ++colliderGenerations[slot];
        var replacementObject = new GameObject(
            $"MeshCollider_{slot}_r{generation}");
        replacementObject.layer = root.layer;
        replacementObject.transform.SetParent(root.transform, false);
        MeshCollider replacement =
            replacementObject.AddComponent<MeshCollider>();
        replacement.convex = false;
        if (!TryAssignMesh(replacement, meshes[slot], ProductionCooking))
        {
            Object.Destroy(replacementObject);
            return null;
        }

        colliders[slot] = replacement;
        if (failedCollider != null)
            Object.Destroy(failedCollider.gameObject);
        return replacement;
    }

    private static bool TryAssignMesh(
        MeshCollider collider,
        Mesh mesh,
        MeshColliderCookingOptions options)
    {
        collider.enabled = false;
        collider.sharedMesh = null;
        collider.cookingOptions = options;
        // MeshCollider's implicit runtime cook can transiently return a null
        // sharedMesh while Unity is preparing changing mesh data. Bake first so
        // assignment is backed by completed collision data.
        Physics.BakeMesh(mesh.GetInstanceID(), false, options);
        collider.sharedMesh = mesh;
        return collider.sharedMesh == mesh;
    }

    public void Destroy()
    {
        if (root != null) Object.Destroy(root);
        for (int i = 0; i < meshes.Length; i++)
            if (meshes[i] != null) Object.Destroy(meshes[i]);
    }

    #endregion

    #region Coverage and Boundary Mesh Construction

    private void RebuildCoverage(ArenaHeightfield heightfield)
    {
        // Contract: each Source ramp exposes one surface cell per XZ column.
        var byColumn = new Dictionary<int, int>();
        int k = heightfield.Geometry.slotCapacity;
        foreach (int cell in LandedCells)
        {
            int column = HeightfieldKernels.ColOf(cell, k);
            if (!byColumn.ContainsKey(column))
                byColumn.Add(column, cell);
        }

        foreach (int activeCell in LandedCells)
        {
            int column = HeightfieldKernels.ColOf(activeCell, k);
            bool shifted = HeightfieldKernels.RowShifted(
                column / heightfield.Geometry.columnsPerRow);
            int referenceY = CellFixedY(heightfield, activeCell);
            for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
            {
                int neighbourColumn = column +
                    HeightfieldKernels.DirectionColumnOffset(
                        shifted, d, heightfield.Geometry.columnsPerRow);
                if (neighbourColumn < 0 ||
                    neighbourColumn >= heightfield.Geometry.columnCount ||
                    byColumn.ContainsKey(neighbourColumn))
                    continue;
                if (!TryFindNearestSurfaceCell(
                        heightfield, neighbourColumn,
                        referenceY, out int haloCell))
                    continue;
                byColumn.Add(neighbourColumn, haloCell);
            }
        }

        CoverageCells.Clear();
        foreach (int cell in byColumn.Values)
            CoverageCells.Add(cell);
    }

    private bool HasCoverageNeighbourAcrossEdge(
        int cell,
        long cornerA,
        long cornerB)
    {
        int k = CurrentHeightfield.Geometry.slotCapacity;
        int column = HeightfieldKernels.ColOf(cell, k);
        bool shifted = HeightfieldKernels.RowShifted(
            column / CurrentHeightfield.Geometry.columnsPerRow);
        for (int d = 0; d < HeightfieldKernels.DirectionCount; d++)
        {
            int neighbourColumn = column +
                HeightfieldKernels.DirectionColumnOffset(
                    shifted, d, CurrentHeightfield.Geometry.columnsPerRow);
            if (neighbourColumn < 0 ||
                neighbourColumn >= CurrentHeightfield.Geometry.columnCount)
                continue;
            for (int slot = 0; slot < k; slot++)
            {
                int candidate = HeightfieldKernels.CellId(
                    neighbourColumn, slot, k);
                if (!CoverageCells.Contains(candidate) ||
                    !cornerKeysByCell.TryGetValue(
                        candidate, out long[] keys))
                    continue;
                bool hasA = false;
                bool hasB = false;
                for (int i = 0; i < keys.Length; i++)
                {
                    if (keys[i] == cornerA) hasA = true;
                    if (keys[i] == cornerB) hasB = true;
                }
                if (hasA && hasB) return true;
            }
        }
        return false;
    }

    private void AddWallSegment(
        int cell,
        int topA,
        int topB,
        float bottomY)
    {
        int bottomA = vertices.Count;
        vertices.Add(new Vector3(
            vertices[topA].x, bottomY, vertices[topA].z));
        int bottomB = vertices.Count;
        vertices.Add(new Vector3(
            vertices[topB].x, bottomY, vertices[topB].z));
        DebugBottomVertices.Add(vertices[bottomA]);
        DebugBottomVertices.Add(vertices[bottomB]);

        Vector3 center = CellWorld(CurrentHeightfield, cell);
        Vector2 midpoint = new Vector2(
            (vertices[topA].x + vertices[topB].x) * 0.5f,
            (vertices[topA].z + vertices[topB].z) * 0.5f);
        Vector2 outward = (
            midpoint - new Vector2(center.x, center.z)).normalized;
        AddWallTriangleOutward(
            topA, bottomA, topB, outward);
        AddWallTriangleOutward(
            topB, bottomA, bottomB, outward);
    }

    private void AddWallTriangleOutward(
        int a,
        int b,
        int c,
        Vector2 outward)
    {
        Vector3 normal = Vector3.Cross(
            vertices[b] - vertices[a],
            vertices[c] - vertices[a]);
        if (normal.x * outward.x + normal.z * outward.y < 0f)
        {
            int swap = b;
            b = c;
            c = swap;
        }
        triangles.Add(a);
        triangles.Add(b);
        triangles.Add(c);
    }

    private void AddTriangleUp(
        List<Vector3> vertices,
        List<int> triangles,
        int a,
        int b,
        int c)
    {
        Vector3 normal = Vector3.Cross(
            vertices[b] - vertices[a],
            vertices[c] - vertices[a]);
        if (normal.y < 0f)
        {
            int swap = b;
            b = c;
            c = swap;
        }
        triangles.Add(a);
        triangles.Add(b);
        triangles.Add(c);
    }

    private void SetVertexHeight(
        ArenaHeightfield heightfield,
        int index,
        float height)
    {
        Vector3 vertex = vertices[index];
        if (Mathf.Approximately(vertex.y, height)) return;
        vertex.y = height;
        vertices[index] = vertex;
        changedVertices.Add(index);
    }

    private float AverageHeight(
        ArenaHeightfield heightfield,
        List<int> owners)
    {
        if (owners == null || owners.Count == 0) return 0f;
        float sum = 0f;
        for (int i = 0; i < owners.Count; i++)
            sum += CellWorldY(heightfield, owners[i]);
        return sum / owners.Count;
    }

    private int GetTargetSlot()
    {
        return HasPublishedCollider ? 1 - ActiveSlot : 0;
    }

    private static void AddOwner(
        Dictionary<long, List<int>> owners,
        long key,
        int cell)
    {
        if (!owners.TryGetValue(key, out List<int> list))
        {
            list = new List<int>(3);
            owners.Add(key, list);
        }
        if (!list.Contains(cell)) list.Add(cell);
    }

    #endregion

    #region Heightfield Reads and Source-Field Build Context

    private static bool TryFindNearestSurfaceCell(
        ArenaHeightfield heightfield,
        int column,
        int referenceY,
        out int cell)
    {
        cell = -1;
        int count = HeightfieldKernels.CountAt(
            heightfield.Payload, column,
            heightfield.Geometry.columnStride);
        int bestDelta = int.MaxValue;
        for (int slot = 0; slot < count; slot++)
        {
            int y = HeightfieldKernels.SlotYAt(
                heightfield.Payload, column, slot,
                heightfield.Geometry.columnStride);
            int delta = Mathf.Abs(y - referenceY);
            if (delta >= bestDelta) continue;
            bestDelta = delta;
            cell = HeightfieldKernels.CellId(
                column, slot, heightfield.Geometry.slotCapacity);
        }
        return cell >= 0;
    }

    private static Vector3 CellWorld(
        ArenaHeightfield heightfield,
        int cell)
    {
        return FlowFieldSourceBuilder.CellWorld(
            heightfield, cell,
            heightfield.Geometry.slotCapacity,
            heightfield.Geometry);
    }

    private static float CellWorldY(
        ArenaHeightfield heightfield,
        int cell)
    {
        int y = CellFixedY(heightfield, cell);
        return heightfield.FixedToWorld(y);
    }

    private static int CellFixedY(
        ArenaHeightfield heightfield,
        int cell)
    {
        int k = heightfield.Geometry.slotCapacity;
        return HeightfieldKernels.SlotYAt(
            heightfield.Payload,
            HeightfieldKernels.ColOf(cell, k),
            HeightfieldKernels.SlotOf(cell, k),
            heightfield.Geometry.columnStride);
    }

    private static long XZKey(float x, float z)
    {
        long ix = Mathf.RoundToInt(x * 10000f);
        long iz = Mathf.RoundToInt(z * 10000f);
        return (ix << 32) ^ (iz & 0xffffffffL);
    }

    private static float ElapsedMilliseconds(long start, long end)
    {
        return (float)(
            (end - start) * 1000.0 /
            System.Diagnostics.Stopwatch.Frequency);
    }

    private ArenaHeightfield CurrentHeightfield
    {
        get
        {
            // Set for the duration of one synchronous mesh-build call.
            return currentHeightfield;
        }
    }

    private ArenaHeightfield currentHeightfield;

    public void BeginBuild(ArenaHeightfield heightfield)
    {
        currentHeightfield = heightfield;
    }

    public void EndBuild()
    {
        currentHeightfield = null;
    }

    #endregion
}
