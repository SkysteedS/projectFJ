using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>一次已经落地的 ApplyDeltaY 写操作。只用于下游记账，不提供额外写入入口。</summary>
public readonly struct HeightfieldCellChange
{
    public readonly int Column;
    public readonly int CellId;
    public readonly int OldFixedY;
    public readonly int NewFixedY;
    public readonly int HeightRevision;

    public HeightfieldCellChange(int column, int cellId, int oldFixedY, int newFixedY, int heightRevision)
    {
        Column = column;
        CellId = cellId;
        OldFixedY = oldFixedY;
        NewFixedY = newFixedY;
        HeightRevision = heightRevision;
    }
}

/// <summary>
/// 分层高度场（场景级服务）：把烘焙产物读成运行时数据，并提供**消费侧三个入口**与下游（寻路）数据面。
///
/// 模型（详见 [SceneLayeredHeightfieldDesign.md](../SceneLayeredHeightfieldDesign.md)）：
/// - 列 = 正六边形柱，列内最多 K 个面（槽）；<c>cellId = col * K + slot</c>，**列内没有边**，所有边都跨列；
/// - 「挡住」完全由高度差表达；「能不能通行」由邻接掩码承担，而它是几何的**纯函数**。
///
/// 四份数据：
/// | 数据 | 谁写 | 何时 |
/// | --- | --- | --- |
/// | <c>payload</c>（列头：count / slotY / ceilY / slotFlags） | **只在主线程**，<see cref="ApplyDeltaY"/> 内部 | 调用即写，查询立刻可见 |
/// | <c>adjacencyMask</c>（uint64/格，6 方向 × 8 槽） | Burst 内核 | 加载时全量；运行期帧末重算受影响列 |
/// | <c>moveBits</c>（每体型一份位图） | Burst 内核 | 同上 |
/// | <c>pendingColumns</c>（本帧待重算列） | 主线程记账 | 同帧建、帧末用完即弃 |
///
/// 三条纪律：
/// 1. **资产是只读基线**：加载时把载荷拷进自己的 <c>NativeArray</c>，之后只碰副本（设计文档 §4.5）。
///    验收：跑一轮盖印 + 移动后，<c>git status</c> 里 <c>SceneNavData.asset</c> 不应有改动。
/// 2. **没有"脏位"**：维护的是邻接表本身，帧内同步完成；本帧待重算列只是批处理的工作清单，
///    不跨帧存活、消费方看不见（设计文档 §0.8 / §8）。
/// 3. **<c>slotY</c> 的写只发生在主线程**：<see cref="ApplyDeltaY"/> 是唯一写入口；Burst/Job 只读
///    <c>payload</c>、只写派生量。这条是并行正确性的地基——派生量的每个输出元素只有一个写者。
///
/// 时序：<c>Awake</c> 一次性加载并全量构建（首帧内完成）；运行期在**帧末**（<c>LateUpdate</c>，
/// 执行顺序 200，晚于默认顺序的写入方）统一重算本帧累积的列。查询请在 <c>Start</c> 及以后调用。
/// </summary>
[DefaultExecutionOrder(200)]
public class ArenaHeightfield : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含详细文件日志、警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Header("数据源")]
    [Tooltip("高度场烘焙产物。留空则按下面的兜底路径读取（仅编辑器；打包后必须显式指定）")]
    [SerializeField] private SceneNavData navData;

    [Tooltip("可选：显式兜底路径；留空则按当前场景同名目录推导 SceneNavData.asset")]
    [SerializeField] private string fallbackAssetPath = string.Empty;

    [Tooltip("体型表：决定可移动位图分几份（不改烘焙，只影响运行时派生）")]
    [SerializeField] private HeightfieldBodyTypesSO bodyTypes;

    [Header("判据")]
    [Tooltip("列内选面的高度容差（m）：查询高度 ±容差之内的面里取**最高**的那个；一个都没有 ⇒ ResolveCell 返回 −1、SampleHeight 返回 NaN")]
    [Min(0f)] [SerializeField] private float resolveTolerance = 0.05f;

    [Tooltip("本帧待重算列超过这个数量才开 Job 并行；不超过就直接 Burst 调用（省下 5~20µs 调度开销）")]
    [Min(1)] [SerializeField] private int parallelThreshold = 256;

    [Header("Gizmo（Scene 视图核对：运行时读到的数据 vs 烘焙结果）")]
    [Tooltip("开关：画的就是运行时 NativeArray 里的内容，颜色与烘焙工具一致")]
    [SerializeField] private bool showGizmo;

    [Tooltip("抽稀步长（每 N 格画一个）")]
    [Range(1, 64)] [SerializeField] private int gizmoStep = 4;

    [Tooltip("画空洞列（灰）")]
    [SerializeField] private bool showVoidColumns;

    [Tooltip("多层列画层间竖线（画的是各面真实高度：有几层、跨多高）")]
    [SerializeField] private bool showLayerLines = true;

    [Header("Logging")]
    [Tooltip("Emit one pressure line whenever deferred heightfield columns are flushed")]
    [SerializeField] private bool logFlushPressure;

    #endregion

    #region 运行时数据

    // —— 载荷副本（可变：slotY 会被 ApplyDeltaY 改写）与两份派生量 ——
    private NativeArray<byte> payload;              // 列头记录流（AoS，与资产逐字节同布局）
    private NativeArray<ulong> adjacencyMask;       // 1 格 1 个 uint64，bit = 方向 * 8 + 槽
    private NativeArray<byte> moveBits;            // 每体型一份位图，扁平存放：体型 * bytesPerType

    // —— 本帧待重算列（批处理清单）：同帧建、帧末用完即弃 ——
    private NativeList<int> pendingColumns;
    private NativeArray<int> pendingMark;           // 去重标记：存 generation，避免每帧清零整张表
    private int generation = 1;

    // —— 邻域球（轴向偏移），半径 = Rmax；半径 R_t 的体型按六边形距离筛出自己那一圈 ——
    private NativeArray<int2> neighbourBall;
    private NativeArray<int> typeWindowRadius;      // 每体型的足迹窗口半径 R_t = ceil(半径 / d)
    private NativeArray<int> typeHeightFixed;       // 每体型的定点体高

    // —— 加载时快照的标量（之后不再读资产） ——
    private HeightfieldGeometry geometry;
    private float originX, originZ;                 // 可玩区 (0,0) 格心世界 XZ
    private float spacing;                          // 格心间距 d
    private float rowPitch;                         // 行间距 1.5s
    private float cellCircumRadius;                 // 外接圆半径 s = d/√3（= 六边形边长）
    private float heightStep;                       // 定点步长（米/单位）
    private float heightOriginY;                    // 定点 0 对应的世界 Y
    private float climbHeight;                      // 台阶高度（世界值，仅供诊断/gizmo 用）
    private float dropHeight;                       // 下落阈值（世界值，仅供诊断）
    private int cellCount;                          // 格总数 = 列数 × K
    private int bytesPerType;                       // 每体型位图字节数 = ceil(格数 / 8)
    private int typeCount;
    private int maxWindowRadius;
    private bool ready;

    private int lastFlushColumnCount;
    private double lastFlushMilliseconds;
    private long totalFlushedColumns;
    private int heightRevision;

    // 帧级复用的并行重算 Job（结构体）：里面的数组只在 Load 里换新，所以在那里建一次；
    // 每帧只重绑 DirtyColumns（见 FlushPending 的说明）。
    private RebuildAdjacencyJob rebuildJob;

    /// <summary>数据是否已就绪（<c>Awake</c> 里加载并全量构建完成）。未就绪时所有查询都返回"没有面"。</summary>
    public bool IsReady { get { return ready; } }

    /// <summary>
    /// 是否配置了可供加载的高度场数据源。仅存在组件但未指定数据源时，
    /// 视为尚未配置，而不是一个正在准备中的阻塞项。
    /// </summary>
    public bool HasConfiguration =>
        navData != null || !string.IsNullOrWhiteSpace(fallbackAssetPath);

    /// <summary>最近一次帧末重算处理的列数（诊断）。</summary>
    public int LastFlushColumnCount { get { return lastFlushColumnCount; } }
    public double LastFlushMilliseconds { get { return lastFlushMilliseconds; } }

    /// <summary>累计重算过的列数（诊断）。</summary>
    public long TotalFlushedColumns { get { return totalFlushedColumns; } }

    /// <summary>当前还没重算的列数（正常在帧末后恒为 0）。</summary>
    public int PendingColumnCount { get { return ready ? pendingColumns.Length : 0; } }

    /// <summary>已经真实写入的 ApplyDeltaY 次数。流场用它判断目标/源格元数据是否需要重算。</summary>
    public int HeightRevision { get { return heightRevision; } }

    /// <summary>一次 ApplyDeltaY 成功改变定点高度后触发。监听方只能读，不得写回高度场。</summary>
    public event Action<HeightfieldCellChange> HeightCellChanged;

    #endregion

    #region 下游（寻路）数据面

    /// <summary>列头记录流（只读约定：**除了 <see cref="ApplyDeltaY"/> 内部，任何地方都不要写它**）。</summary>
    public NativeArray<byte> Payload { get { return payload; } }

    /// <summary>邻接掩码：<c>bit = 方向 * 8 + 槽</c>，仅当"落点存在 ∧ −下落阈值 ≤ 高差 ≤ 台阶高度"时置位。</summary>
    public NativeArray<ulong> AdjacencyMask { get { return adjacencyMask; } }

    /// <summary>可移动位图（扁平存放，每体型一段；段起点见 <see cref="MoveBitsByteOffset"/>）。</summary>
    public NativeArray<byte> MoveBits { get { return moveBits; } }

    /// <summary>第 <paramref name="bodyType"/> 个体型的位图段起点（字节）。</summary>
    public int MoveBitsByteOffset(int bodyType) { return bodyType * bytesPerType; }

    /// <summary>几何上下文（维度 + 定点化后的台阶/下落阈值）：Burst 侧与主线程侧共用。</summary>
    public HeightfieldGeometry Geometry { get { return geometry; } }

    /// <summary>邻域球（轴向偏移，半径 = 最大足迹窗口半径）：掩码重算与位图重算共用同一份。</summary>
    public NativeArray<int2> NeighbourBall { get { return neighbourBall; } }

    /// <summary>体型数量（= 位图份数）。</summary>
    public int BodyTypeCount { get { return typeCount; } }

    /// <summary>格总数（= 列数 × K）。</summary>
    public int CellCount { get { return cellCount; } }

    /// <summary>格心间距 d（m）。</summary>
    public float CellSpacing { get { return spacing; } }

    /// <summary>可玩区 (0,0) 格心的世界 XZ。</summary>
    public Vector2 OriginXZ { get { return new Vector2(originX, originZ); } }

    /// <summary>行间距 1.5s（m）。</summary>
    public float RowPitch { get { return rowPitch; } }

    /// <summary>固定点步长（米/单位）。</summary>
    public float HeightStep { get { return heightStep; } }

    /// <summary>定点 0 对应的世界 Y。</summary>
    public float HeightOriginY { get { return heightOriginY; } }

    #endregion

    #region 生命周期

    private void Awake()
    {
        Load();
    }

    private void LateUpdate()
    {
        FlushPending();
    }

    private void OnDestroy()
    {
        DisposeAll();
    }

    #endregion

    #region 加载（首帧一次做完）

    /// <summary>
    /// 读取烘焙产物 → 拷贝载荷 → 分配派生数组 → **全量构建**（Burst/Job，首帧内 <c>Complete</c>）。
    /// 失败时留下明确错误并保持未就绪（所有查询返回"没有面"）。
    /// </summary>
    public bool Load()
    {
        if (ready) return true;

        SceneNavData source = navData;
#if UNITY_EDITOR
        string resolvedFallback = !string.IsNullOrEmpty(fallbackAssetPath)
            ? fallbackAssetPath
            : GetSceneNavDataAssetPath();
        if (source == null && !string.IsNullOrEmpty(resolvedFallback))
            source = AssetDatabase.LoadAssetAtPath<SceneNavData>(resolvedFallback);
#endif
        if (source == null)
        {
            if (enableLogs) FlowLog.Error(enableLogs,
                "Flow.Error",
                "Heightfield has no SceneNavData source; assign one or bake this scene.", this);
            return false;
        }

        if (!source.Validate(out string assetError))
        {
            if (enableLogs) FlowLog.Error(enableLogs,
                "Flow.Error",
                "Heightfield asset validation failed: " + assetError +
                " source=" + source.name, this);
            return false;
        }

        string bodyError = null;
        if (bodyTypes == null) bodyError = "未指定 HeightfieldBodyTypesSO（没有体型就没有可移动位图，寻路侧无从判通行）";
        else bodyTypes.Validate(out bodyError);

        if (bodyError != null)
        {
            if (enableLogs) FlowLog.Error(enableLogs, "Flow.Error", "Body-type table unavailable: " + bodyError, this);
            return false;
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        // ① 标量快照：之后不再读资产
        int slotCapacity = source.SlotCapacity;
        geometry = new HeightfieldGeometry
        {
            slotCapacity = slotCapacity,
            columnStride = SceneNavData.HeaderStride(slotCapacity),
            columnsPerRow = source.ColumnsPerRow,
            columnCount = source.ColumnsPerRow * source.RowCount,
            playableColumns = source.PlayableColumns,
            playableRows = source.PlayableRows,
        };
        originX = source.PlayableOriginXZ.x;
        originZ = source.PlayableOriginXZ.y;
        spacing = source.CellSpacing;
        cellCircumRadius = source.CellCircumRadius;
        rowPitch = source.RowPitch;
        heightStep = source.HeightStep;
        heightOriginY = source.HeightOriginY;
        climbHeight = source.ClimbHeight;
        dropHeight = source.DropHeight;

        // 判据阈值定点化：热路径全程整数比较（浮点只出现在转换入口，设计文档 §9）
        geometry.climbFixed = Mathf.Max(0, Mathf.RoundToInt(climbHeight / heightStep));
        geometry.dropFixed = Mathf.Max(0, Mathf.RoundToInt(dropHeight / heightStep));

        cellCount = geometry.columnCount * slotCapacity;
        bytesPerType = (cellCount + 7) / 8;

        // ② 载荷拷贝（资产在磁盘上是十六进制块，这里只读它的只读视图）
        payload = new NativeArray<byte>(source.Payload.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        source.Payload.CopyTo(payload.AsSpan());
        ZeroHalo();

        // ③ 体型 → 窗口半径 / 定点体高
        typeCount = bodyTypes.Count;
        typeWindowRadius = new NativeArray<int>(typeCount, Allocator.Persistent);
        typeHeightFixed = new NativeArray<int>(typeCount, Allocator.Persistent);
        maxWindowRadius = 1;   // 掩码与位图统一按 max(1, Rmax) 圈重算（一条管线，设计文档 §6.2）
        float inradius = spacing * 0.5f;      // 六边形内切半径 = 格距/2（这才是"这一格能容纳的横向半径"）
        for (int t = 0; t < typeCount; t++)
        {
            HeightfieldBodyType type = bodyTypes.Get(t);

            // **探进圈数**（2026-10 改）：窗口该查几圈，取决于"身体**探出本格**多远"，
            // 而不是"身体半径占几个格心距"。身体半径 ≤ 内切半径 ⇒ 完全落在本格内 ⇒ **不查邻圈（R = 0）**，
            // 此时"横向容得下"已经由**格距设计**保证（格距 ≥ 体型直径），不该再逐格去卡邻列高差
            // —— 否则会出现"站在崖边 / 墙脚也非法"，连"从平台走下来"都做不到（实测）。
            // 身体半径 > 内切半径 ⇒ 探进第 1 圈（再大就继续往外）。
            int windowRadius = Mathf.Max(0, Mathf.CeilToInt(type.radius / inradius) - 1);
            typeWindowRadius[t] = windowRadius;
            typeHeightFixed[t] = Mathf.Max(0, Mathf.RoundToInt(type.height / heightStep));
            if (windowRadius > maxWindowRadius) maxWindowRadius = windowRadius;
        }

        neighbourBall = BuildNeighbourBall(maxWindowRadius, Allocator.Persistent);

        // ④ 派生数组 + 批处理清单
        adjacencyMask = new NativeArray<ulong>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        moveBits = new NativeArray<byte>(typeCount * bytesPerType, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        pendingColumns = new NativeList<int>(1024, Allocator.Persistent);
        pendingMark = new NativeArray<int>(geometry.columnCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);

        // 帧级复用的并行重算 Job：数组在这里换新，所以缓存也只在这里重建（DirtyColumns 由帧末重绑）
        rebuildJob = new RebuildAdjacencyJob
        {
            Payload = payload,
            AdjacencyMask = adjacencyMask,
            Geometry = geometry,
        };

        // ⑤ 全量构建：两个并行 Job，首帧内做完（此后每帧只有增量那条路径）
        var adjacencyJob = new BuildAdjacencyJob
        {
            Payload = payload,
            AdjacencyMask = adjacencyMask,
            Geometry = geometry,
        };
        JobHandle handle = adjacencyJob.Schedule(geometry.columnCount, 64);

        var moveBitsJob = new BuildMoveBitsJob
        {
            Payload = payload,
            AdjacencyMask = adjacencyMask,
            MoveBits = moveBits,
            Geometry = geometry,
            Ball = neighbourBall,
            TypeWindowRadius = typeWindowRadius,
            TypeHeightFixed = typeHeightFixed,
            BytesPerType = bytesPerType,
            CellCount = cellCount,
            ClimbFixed = geometry.climbFixed,
        };
        handle = moveBitsJob.Schedule(typeCount * bytesPerType, 64, handle);
        handle.Complete();

        ready = true;

        double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Init.Heightfield", string.Format(
            "已加载：{0} 列 × K={1} = {2} 格｜可玩 {3} × {4}｜d={5}m 台阶={6}m 下落={7}m｜" +
            "掩码 {8:F2}MB 位图 {9:F1}KB × {10} 体型｜Rmax={11}｜全量构建 {12:F1}ms（来源：{13}，烘于 {14}）",
            geometry.columnCount, slotCapacity, cellCount, geometry.playableColumns, geometry.playableRows,
            spacing, climbHeight, dropHeight,
            adjacencyMask.Length * sizeof(ulong) / 1048576.0, bytesPerType / 1024.0, typeCount, maxWindowRadius,
            elapsedMs, source.name, source.BakedAtUtc), this);

        return true;
    }

#if UNITY_EDITOR
    static string GetSceneNavDataAssetPath()
    {
        Scene scene = SceneManager.GetActiveScene();
        if (!scene.IsValid() || string.IsNullOrEmpty(scene.path)) return string.Empty;

        string sceneDirectory = System.IO.Path.GetDirectoryName(scene.path)?.Replace('\\', '/');
        string sceneName = System.IO.Path.GetFileNameWithoutExtension(scene.path);
        if (string.IsNullOrEmpty(sceneDirectory) || string.IsNullOrEmpty(sceneName)) return string.Empty;

        string leafDirectory = System.IO.Path.GetFileName(sceneDirectory);
        string assetDirectory = string.Equals(leafDirectory, sceneName, StringComparison.OrdinalIgnoreCase)
            ? sceneDirectory
            : sceneDirectory + "/" + sceneName;
        return assetDirectory + "/SceneNavData.asset";
    }
#endif

    /// <summary>
    /// halo 列**显式清零**（设计文档 §3.3 纪律 3）：邻域扫描会读到它，不能依赖分配出来的内容。
    /// 烘焙产物里本来就是 0，这一步是"不依赖上游"的保险。
    /// </summary>
    private void ZeroHalo()
    {
        int stride = geometry.columnStride;
        int columns = geometry.columnsPerRow;
        int rows = geometry.columnCount / columns;

        for (int c = 0; c < columns; c++)
        {
            ClearRecord(0 * columns + c, stride);
            ClearRecord((rows - 1) * columns + c, stride);
        }
        for (int r = 0; r < rows; r++)
        {
            ClearRecord(r * columns, stride);
            ClearRecord(r * columns + columns - 1, stride);
        }
    }

    private void ClearRecord(int col, int stride)
    {
        int offset = col * stride;
        for (int b = 0; b < stride; b++) payload[offset + b] = 0;
    }

    /// <summary>
    /// 生成半径 <paramref name="radius"/> 的六边形邻域球（**轴向偏移**，与行列奇偶无关，因此可以一份共用）。
    /// 含中心 (0,0)。
    /// </summary>
    public static NativeArray<int2> BuildNeighbourBall(int radius, Allocator allocator)
    {
        if (radius < 0) radius = 0;
        int count = 0;
        for (int dq = -radius; dq <= radius; dq++)
        {
            for (int dr = -radius; dr <= radius; dr++)
            {
                if (HeightfieldKernels.HexDistance(new int2(dq, dr)) <= radius) count++;
            }
        }

        var ball = new NativeArray<int2>(count, allocator, NativeArrayOptions.UninitializedMemory);
        int index = 0;
        for (int dq = -radius; dq <= radius; dq++)
        {
            for (int dr = -radius; dr <= radius; dr++)
            {
                if (HeightfieldKernels.HexDistance(new int2(dq, dr)) <= radius) ball[index++] = new int2(dq, dr);
            }
        }
        return ball;
    }

    private void DisposeAll()
    {
        ready = false;
        if (payload.IsCreated) payload.Dispose();
        if (adjacencyMask.IsCreated) adjacencyMask.Dispose();
        if (moveBits.IsCreated) moveBits.Dispose();
        if (pendingColumns.IsCreated) pendingColumns.Dispose();
        if (pendingMark.IsCreated) pendingMark.Dispose();
        if (neighbourBall.IsCreated) neighbourBall.Dispose();
        if (typeWindowRadius.IsCreated) typeWindowRadius.Dispose();
        if (typeHeightFixed.IsCreated) typeHeightFixed.Dispose();
        rebuildJob = default(RebuildAdjacencyJob);   // 缓存的 Job 不能留着已释放的数组句柄
    }

    #endregion

    #region 消费侧 API（三个入口）

    /// <summary>
    /// **查格子**：世界坐标 → <c>cellId</c>。列内取"与 <paramref name="y"/> 相差不超过
    /// <see cref="resolveTolerance"/> 的面里最高的那个"。
    /// </summary>
    /// <returns><c>cellId</c>；该高度上没有面（或该列是空洞 / 场地外）返回 <b>−1</b>。</returns>
    public int ResolveCell(float x, float y, float z)
    {
        if (!ready) return -1;
        int col = HeightfieldKernels.WorldToColumn(x, z, originX, originZ, spacing, rowPitch, geometry);
        if (col < 0) return -1;
        int slot = HeightfieldKernels.ResolveSlot(payload, col, WorldToFixed(y), ToleranceFixed(),
                                                 geometry.slotCapacity, geometry.columnStride);
        return slot < 0 ? -1 : HeightfieldKernels.CellId(col, slot, geometry.slotCapacity);
    }

    /// <summary>
    /// **取高度**：该列里 **≤ <paramref name="y"/> 的最高面**的世界高度 —— "我下面最高的那个面"。
    ///
    /// 与 <see cref="ResolveCell"/> 的区别（两个入口的语义本来就不同）：
    /// - `ResolveCell` 是"**我在哪一格**"，用 ±容差窗口，超出就返回 −1；
    /// - `SampleHeight` 是"**我下面最高的面多高**"，**没有窗口** —— 从空中往下查也能查到地面，
    ///   这正是掉落物落地 / 下落单位 / 找地面要的。
    /// </summary>
    /// <returns>世界 Y；**空列**（`count == 0`）或整列都比 `y` 高 ⇒ <c>float.NaN</c>。</returns>
    public float SampleHeight(float x, float y, float z)
    {
        if (!ready) return float.NaN;
        int col = HeightfieldKernels.WorldToColumn(x, z, originX, originZ, spacing, rowPitch, geometry);
        if (col < 0) return float.NaN;
        if (HeightfieldKernels.HighestSlotAtOrBelow(payload, col, WorldToFixed(y), geometry.columnStride,
                                                    out int fixedY))
        {
            return FixedToWorld(fixedY);
        }
        return float.NaN;
    }

    /// <summary>
    /// **找最近的可落点**（给 transform 用）：把 <paramref name="position"/> 吸附到高度场上最近的那个面。
    ///
    /// 为什么不能复用 <see cref="SampleHeight"/>：**要找的点自己就可能落在空列上**（或干脆在场地外），
    /// 那时"本列有没有面"根本无从谈起。所以这里**把 XZ 一圈圈向外扫**，扫到高度场覆盖范围内
    /// （有面的列）才谈"最近"。
    ///
    /// 规则：
    /// - 以 `position` 所在列为 0 圈，逐圈向外扫到平面半径 <paramref name="maxRadius"/>；
    /// - 跳过**空列**；`bodyType ≥ 0` 时只认该体型**可移动**的格（刷怪点用），传 **−1** 则不筛体型（掉落物用）；
    /// - 取扫描范围内**三维距离最近**的那个面（垂直距离不截断，只在"最近"里参与比较）；
    /// - 同一列有多个面时（多层）自然按距离挑到最合适的那个。
    /// </summary>
    /// <returns>找到返回 true，并给出 <paramref name="cellId"/> 与吸附后的世界坐标 <paramref name="surface"/>。</returns>
    public bool TrySnapNearest(Vector3 position, float maxRadius, int bodyType, out int cellId, out Vector3 surface)
    {
        cellId = -1;
        surface = position;
        if (!ready || maxRadius <= 0f) return false;

        bool found = HeightfieldKernels.TrySnapNearest(payload, moveBits, geometry,
            position.x, position.y, position.z, originX, originZ, spacing, rowPitch,
            heightOriginY, heightStep, maxRadius, bodyType, bytesPerType,
            out int foundCell, out float2 foundXZ, out int foundFixedY);
        if (!found) return false;

        cellId = foundCell;
        surface = new Vector3(foundXZ.x, FixedToWorld(foundFixedY), foundXZ.y);
        return true;
    }

    /// <summary>
    /// 格 id → 格心世界坐标。只读当前已发布的高度场；格号不存在或槽位越界时返回 false。
    /// 导航消费使用这个入口，避免依赖流场构建器的内部格心工具。
    /// </summary>
    public bool TryGetCellWorld(int cellId, out Vector3 world)
    {
        world = default;
        if (!ready || cellId < 0 ||
            cellId >= geometry.columnCount * geometry.slotCapacity)
            return false;

        int col = HeightfieldKernels.ColOf(cellId, geometry.slotCapacity);
        int slot = HeightfieldKernels.SlotOf(cellId, geometry.slotCapacity);
        int count = HeightfieldKernels.CountAt(
            payload, col, geometry.columnStride);
        if (slot < 0 || slot >= count) return false;

        int row = HeightfieldKernels.PlayableRowOf(
            col, geometry.columnsPerRow);
        int column = HeightfieldKernels.PlayableColOf(
            col, geometry.columnsPerRow);
        float2 xz = HeightfieldKernels.ColumnCenterXZ(
            row,
            column,
            originX,
            originZ,
            spacing,
            rowPitch);
        int fixedY = HeightfieldKernels.SlotYAt(
            payload, col, slot, geometry.columnStride);
        world = new Vector3(xz.x, FixedToWorld(fixedY), xz.y);
        return true;
    }

    /// <summary>
    /// 格 id → 水平格心。只返回 XZ，不读取该格的面高度。
    /// 供只关心平面路径方向、不参与贴地或垂直判断的消费者使用。
    /// </summary>
    public bool TryGetCellCenterXZ(int cellId, out Vector2 centerXZ)
    {
        centerXZ = default;
        if (!ready || cellId < 0 ||
            cellId >= geometry.columnCount * geometry.slotCapacity)
            return false;

        int col = HeightfieldKernels.ColOf(cellId, geometry.slotCapacity);
        int slot = HeightfieldKernels.SlotOf(cellId, geometry.slotCapacity);
        int count = HeightfieldKernels.CountAt(
            payload, col, geometry.columnStride);
        if (slot < 0 || slot >= count) return false;

        int row = HeightfieldKernels.PlayableRowOf(
            col, geometry.columnsPerRow);
        int column = HeightfieldKernels.PlayableColOf(
            col, geometry.columnsPerRow);
        float2 xz = HeightfieldKernels.ColumnCenterXZ(
            row,
            column,
            originX,
            originZ,
            spacing,
            rowPitch);
        centerXZ = new Vector2(xz.x, xz.y);
        return true;
    }

    /// <summary>
    /// **改高度**：把 <paramref name="deltaY"/> 加到 <c>(x, y, z)</c> 解析到的那个面上（**唯一写
    /// <c>slotY</c> 的入口，只在主线程调用**）。查格子与写高度都在这里完成；半径、影响范围、核函数、
    /// 撤销记录都由业务层负责 —— 它按自己的足迹对每一列各调一次本方法即可。
    ///
    /// 写入即生效（查询立刻看到新值）；受影响的列进入"本帧待重算列"，帧末统一重算邻接表与位图。
    /// <c>ceilY</c> 不动（盖印不改结构、不改天花板）。
    /// </summary>
    /// <returns>解析到面并接受这次修改返回 true；该高度上没有面（−1）返回 false。</returns>
    public bool ApplyDeltaY(float x, float y, float z, float deltaY)
    {
        if (!ready) return false;

        int col = HeightfieldKernels.WorldToColumn(x, z, originX, originZ, spacing, rowPitch, geometry);
        if (col < 0) return false;

        int slot = HeightfieldKernels.ResolveSlot(payload, col, WorldToFixed(y), ToleranceFixed(),
                                                 geometry.slotCapacity, geometry.columnStride);
        if (slot < 0) return false;

        int deltaFixed = Mathf.RoundToInt(deltaY / heightStep);
        int oldFixedY = HeightfieldKernels.SlotYAt(payload, col, slot, geometry.columnStride);
        if (deltaFixed != 0 &&
            HeightfieldKernels.ApplyDeltaY(payload, col, slot, deltaFixed, geometry.columnStride))
        {
            MarkPending(col);
            heightRevision++;
            int newFixedY = HeightfieldKernels.SlotYAt(payload, col, slot, geometry.columnStride);
            HeightCellChanged?.Invoke(new HeightfieldCellChange(
                col, HeightfieldKernels.CellId(col, slot, geometry.slotCapacity),
                oldFixedY, newFixedY, heightRevision));
        }
        return true;
    }

    /// <summary>世界 Y → 定点值（**查询用**：不钳位到可存范围，但要夹进 int16 以免比较溢出）。</summary>
    private int WorldToFixed(float worldY)
    {
        int value = Mathf.RoundToInt((worldY - heightOriginY) / heightStep);
        return Mathf.Clamp(value, short.MinValue, short.MaxValue);
    }

    /// <summary>定点值 → 世界 Y。</summary>
    public float FixedToWorld(int fixedValue) { return heightOriginY + fixedValue * heightStep; }

    /// <summary>当前容差对应的定点步数（≤ 0 表示只认精确相等；容差是 Inspector 参数，允许 Play Mode 调）。</summary>
    private int ToleranceFixed()
    {
        return Mathf.Max(0, Mathf.RoundToInt(resolveTolerance / heightStep));
    }

    #endregion

    #region 增量维护（本帧待重算列 → 帧末重算）

    /// <summary>
    /// 把"改动列 + <c>max(1, Rmax)</c> 圈"并进本帧待重算列（同帧去重，设计文档 §0.8 步骤 3）。
    /// 掩码只需要 1 圈（本列 + 6 邻列），位图需要 R 圈 —— 统一按大的一圈走，一条管线。
    /// </summary>
    private void MarkPending(int col)
    {
        int columnsPerRow = geometry.columnsPerRow;
        int row = HeightfieldKernels.PlayableRowOf(col, columnsPerRow);
        int q = HeightfieldKernels.AxialQ(row, HeightfieldKernels.PlayableColOf(col, columnsPerRow));

        for (int i = 0; i < neighbourBall.Length; i++)
        {
            int2 offset = neighbourBall[i];
            int r = row + offset.y;
            if (r < -1 || r > geometry.playableRows) continue;
            int c = HeightfieldKernels.OffsetColumn(r, q + offset.x);
            if (c < -1 || c > geometry.playableColumns) continue;

            int target = HeightfieldKernels.ColumnOf(r, c, columnsPerRow);
            if (pendingMark[target] == generation) continue;
            pendingMark[target] = generation;
            pendingColumns.Add(target);
        }
    }

    /// <summary>
    /// 帧末重算：小清单走**一次** Burst 直接调用（一次处理整张清单，省下逐列跨界调用与 Job 调度开销），
    /// 大清单走 <c>IJobParallelFor</c> 并**同帧 <c>Complete</c>**（保证"帧内一致"：下游读到的一定是本帧最新）。
    /// 位图那段按列串行（<c>cellId</c> 按字节打包，两列共用一个字节，并行会读改写竞争）。
    ///
    /// <see cref="rebuildJob"/> 是帧级复用的结构体：里面的数组只在 <see cref="Load"/> 里换新，所以那边建一次；
    /// 但 <c>DirtyColumns</c> **必须每帧重绑** —— 它是 <c>pendingColumns.AsArray()</c> 的视图，
    /// 而 <c>NativeList</c> 扩容会重新分配缓冲区，缓存下来的视图会指向已释放内存。
    /// </summary>
    /// <returns>本帧重算的列数。</returns>
    public int FlushPending()
    {
        if (!ready || pendingColumns.Length == 0)
        {
            lastFlushMilliseconds = 0.0;
            return 0;
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = pendingColumns.Length;
        NativeArray<int> columns = pendingColumns.AsArray();

        if (count >= parallelThreshold)
        {
            rebuildJob.DirtyColumns = columns;
            rebuildJob.Schedule(count, 32).Complete();
        }
        else
        {
            HeightfieldKernels.RebuildAdjacencyForColumns(payload, adjacencyMask, geometry, columns, count);
        }

        HeightfieldKernels.RebuildMoveBitsForColumns(
            payload, adjacencyMask, moveBits, columns, count, geometry,
            neighbourBall, typeWindowRadius, typeHeightFixed,
            typeCount, bytesPerType, geometry.climbFixed);

        pendingColumns.Clear();
        AdvanceGeneration();

        lastFlushColumnCount = count;
        totalFlushedColumns += count;
        lastFlushMilliseconds =
            (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 /
            System.Diagnostics.Stopwatch.Frequency;
        if (logFlushPressure)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Pressure.Heightfield", string.Format(
                "revision={0} columns={1} flushMs={2:F3}",
                heightRevision, count, lastFlushMilliseconds), this);
        }
        return count;
    }

    /// <summary>推进去重代次；代次涨满时把标记表清零重来（防溢出，几万列一次清零可忽略）。</summary>
    private void AdvanceGeneration()
    {
        generation++;
        if (generation != int.MaxValue) return;
        for (int i = 0; i < pendingMark.Length; i++) pendingMark[i] = 0;
        generation = 1;
    }

    #endregion

    #region Gizmo（Scene 视图核对：与烘焙工具同色同义）

    private static readonly Color SingleLayerColor = new Color(0.35f, 0.9f, 0.4f, 0.9f);    // 绿：单面
    private static readonly Color MultiLayerColor = new Color(0.2f, 0.85f, 0.95f, 1f);       // 青：多层
    private static readonly Color VoidColor = new Color(0.6f, 0.6f, 0.6f, 0.6f);             // 灰：空洞
    private static readonly Color LayerLineColor = new Color(1f, 0.8f, 0.2f, 0.8f);          // 层间竖线

    private const int MaxGizmoHexes = 20000;

    /// <summary>
    /// 把**运行时数组**里的每一列画出来，用于核对"读完之后是不是和烘焙结果一致"：
    /// 灰 = 空洞、绿 = 单面、青 = 多层；**每个面各画一个六边形**（几层就叠几个，层间距直接看得见），
    /// 多层再补一条层间竖线。读取发生在 <c>Awake</c>，所以进 Play Mode 才有效。
    ///
    /// **这里只画"读到了什么"，不判"这层是不是假的"**：假层是烘焙侧的判据（烘焙工具的体高参数），
    /// 运行时对"站不站得住"的权威回答是按体型的 <c>moveBits</c>（横向窗口 + 纵向净空），
    /// 两者口径不同，不能混在一个颜色里。
    /// </summary>
    private void OnDrawGizmos()
    {
        if (!showGizmo || !ready) return;

        int step = Mathf.Max(1, gizmoStep);
        int rows = geometry.playableRows;
        int columns = geometry.playableColumns;
        int stride = geometry.columnStride;

        // 面高的合理区间由定点取值范围自己推出来：越界就是数据坏了，硬画只会刷屏
        float yLo = heightOriginY - 1f;
        float yHi = heightOriginY + SceneNavData.MaxFixedHeight * heightStep + 1f;

        int drawn = 0, skipped = 0, voidInRange = 0, multiLayer = 0;
        float firstBadY = 0f;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                if ((r * columns + c) % step != 0) continue;

                float2 xz = HeightfieldKernels.ColumnCenterXZ(r, c, originX, originZ, spacing, rowPitch);
                if (!IsDrawable(xz.x) || !IsDrawable(xz.y)) { skipped++; continue; }

                int col = HeightfieldKernels.ColumnOf(r, c, geometry.columnsPerRow);
                int count = HeightfieldKernels.CountAt(payload, col, stride);
                if (count == 0)
                {
                    voidInRange++;
                    if (!showVoidColumns) continue;
                }

                Gizmos.color = count == 0 ? VoidColor : count == 1 ? SingleLayerColor : MultiLayerColor;

                // **每个面各画一个六边形**：几层就叠几个，层间距直接看得见（与烘焙工具同一口径）
                int faceCount = Mathf.Max(1, count);
                for (int s = 0; s < faceCount; s++)
                {
                    float faceY = count == 0 ? heightOriginY : FixedToWorld(HeightfieldKernels.SlotYAt(payload, col, s, stride));
                    if (!IsDrawable(faceY) || (count > 0 && (faceY < yLo || faceY > yHi)))
                    {
                        if (skipped == 0) firstBadY = faceY;
                        skipped++;
                        continue;
                    }

                    DrawHex(new Vector3(xz.x, faceY, xz.y), cellCircumRadius);

                    drawn++;
                    if (drawn >= MaxGizmoHexes) goto Done;
                }

                if (count >= 2) multiLayer++;

                if (showLayerLines && count >= 2)
                {
                    Gizmos.color = LayerLineColor;
                    float bottom = FixedToWorld(HeightfieldKernels.SlotYAt(payload, col, 0, stride));
                    float top = FixedToWorld(HeightfieldKernels.SlotYAt(payload, col, count - 1, stride));
                    Gizmos.DrawLine(new Vector3(xz.x, bottom, xz.y), new Vector3(xz.x, top, xz.y));
                }
            }
        }

    Done:
        DrawLegend(new Vector3(originX, heightOriginY + 1f, originZ), drawn, skipped, voidInRange, multiLayer, firstBadY);
    }

    /// <summary>画六边形（尖顶：顶点从 90° 起每 60° 一个，与烘焙工具一致）。</summary>
    private static void DrawHex(Vector3 center, float circumRadius)
    {
        Vector3 previous = Vector3.zero;
        for (int i = 0; i <= 6; i++)
        {
            float angle = Mathf.Deg2Rad * (90f + 60f * i);
            Vector3 point = center + new Vector3(Mathf.Cos(angle) * circumRadius, 0f, Mathf.Sin(angle) * circumRadius);
            if (i > 0) Gizmos.DrawLine(previous, point);
            previous = point;
        }
    }

    /// <summary>图例（<c>Gizmos</c> 画不了文字，编辑器里借 <c>Handles</c>；打包后这段不存在）。</summary>
    private void DrawLegend(Vector3 at, int drawn, int skipped, int voidInRange, int multiLayer, float firstBadY)
    {
#if UNITY_EDITOR
        Handles.Label(at, string.Format(
            " 高度场（运行时）：{0} 列 × {1} 行，K={2}｜绿=单面，青=多层，灰=空洞｜抽稀 1/{3}，画了 {4} 个六边形（每列每个面各一个）",
            geometry.playableColumns, geometry.playableRows, geometry.slotCapacity, Mathf.Max(1, gizmoStep), drawn));
        Handles.Label(at + Vector3.up * 0.6f, string.Format(
            " （空洞 {0} 个{1}；多层（画了层间竖线）{2} 个{3}）", voidInRange,
            showVoidColumns ? "" : "（未画，所以看着有洞——不是格子变小）", multiLayer,
            skipped > 0 ? string.Format("；⚠ 跳过 {0} 个坏面（首个 y={1:F3}）", skipped, firstBadY) : ""));
#endif
    }

    /// <summary>量级检查：只查 NaN 挡不住天文数字（烘焙工具踩过这个坑）。</summary>
    private static bool IsDrawable(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value) && Mathf.Abs(value) < 1e5f;
    }

    #endregion
}
