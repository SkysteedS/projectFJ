using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 分层高度场烘焙工具（Editor 工具，位于 Editor 目录，不参与运行时构建）。
///
/// 口径（详见 ../SceneLayeredHeightfieldDesign.md §13）：
/// - **XZ 范围自动**：按烘焙层遍历场景 Collider 求并集；**垂直探针带手工给**（基准Y + 带高）。
///   地面是平面，其 bounds 高度为 0，自动推不出有意义的带。
/// - **每列 7 条竖线**：格心 1 条 + 格心到六边形 6 个顶点连线的中点 6 条（环半径 s/2，s = d/√3）。
///   footprint 完全落在格内 ⇒ 相邻列采样不重叠；保证检出厚度 ≥ s 的墙（d=0.5m ⇒ ≈0.29m）。
/// - **穿透采集（向下）保持默认设置：不命中背面** ⇒ 命中必然是正面，"法线朝上 = 顶面"无歧义。
///   命中阻塞层即停止下探（已经采到的命中照常保留）。
/// - **天花板用独立的向上射线**：从下往上看，物体底面是正面 ⇒ 拿到的正是底面，不差一个板厚。
///   （不用"开背面命中一次拿两个量"：Unity 没规定背面命中的法线朝哪边，赌它会凭空多出层。）
/// - **面分类只看法线朝向**：normal.y &gt; 0 是面候选，其余是天花板候选。**没有坡度阈值**
///   —— 格是平面，跨格起伏由台阶高度表达。
/// - **聚类**：面候选按台阶高度容差聚类，取最大簇（并列时取与已烘邻列高差最小者），簇内取中位数。
/// - **天花板**：该槽之上最近的任意命中（7 条竖线取最小高度）；没有 ⇒ 写哨兵。
///
/// 数值约定：参数在烘焙开始前由本窗口传入；其中 K / d / 基准Y / 高度步长 / 台阶高度 / 下落阈值
/// 会一并写进资产（运行时要用），探针带高与烘焙层掩码是纯烘焙输入、不进资产。
/// 菜单：Tools/场景/高度场烘焙
/// </summary>
public class ArenaHeightfieldBakerWindow : EditorWindow
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本窗口的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 保护常量

    const float MinCellSpacing = 0.05f;      // 格心间距下限（m）：低于此值拒绝，避免列数爆炸
    const int MaxColumns = 800000;           // 列数上限（含 halo）：超过则拒绝
    const float MinBandHeight = 0.5f;        // 探针带高下限（m）
    const float RayEpsilon = 0.001f;         // 两次 raycast 之间把起点下移的量（m），避免自相交
    const float CeilEpsilon = 0.0005f;       // 判定"命中在某面之上"的容差（m）
    const int MaxHitsPerColumn = 512;        // 单列命中数上限（异常几何保护）
    const int MaxGizmoHexes = 20000;         // gizmo 最多绘制的六边形数
    const int ProgressStep = 256;            // 每多少列刷新一次进度条
    /// <summary>纯装饰层（§5.2）：默认不参与烘焙，也不作阻塞。</summary>
    const int DecorationLayer = 12;

    // 内外跟踪的判据：法线 +Y = 进实体，−Y = 出实体。
    // ⚠ 不要写成"normal.y > 0.5 才算朝上"这种门槛——那会把坡度大于 60° 的面整个判死（踩过）。

    // 校准用的临时闭合方块：放在远离场地的位置，测完立刻销毁
    const float CalibrationCenterY = -50000f;
    const float CalibrationRayTopY = -49998f;
    const float CalibrationRayLength = 5f;
    const int CalibrationMaxHits = 4;

    // gizmo 配色
    static readonly Color BandColor = new Color(1f, 1f, 1f, 0.35f);
    static readonly Color SingleLayerColor = new Color(0.35f, 0.9f, 0.4f, 0.9f);
    static readonly Color MultiLayerColor = new Color(1f, 0.6f, 0.1f, 1f);
    static readonly Color RealTierColor = new Color(0.2f, 0.85f, 0.95f, 1f);   // 多层，但每层都站得住（真台阶）
    static readonly Color VoidColor = new Color(0.6f, 0.6f, 0.6f, 0.6f);
    static readonly Color LayerLineColor = new Color(1f, 0.8f, 0.2f, 0.8f);
    static readonly Color ParameterHexColor = new Color(0.4f, 0.7f, 1f, 0.7f);   // 未烘焙时的参数网格
    static readonly Color StaleColor = new Color(1f, 0.45f, 0.1f, 1f);           // "参数改了没重烘"的提示色
    static readonly Color ProbeTakeColor = new Color(0.2f, 1f, 0.3f, 1f);        // 探测：记成面的命中
    static readonly Color ProbeRejectColor = new Color(1f, 0.25f, 0.25f, 1f);    // 探测：被否掉的命中
    static readonly Color ProbeSlotColor = new Color(0.3f, 0.7f, 1f, 1f);        // 探测：最终槽位

    #endregion

    #region 烘焙参数（窗口序列化字段；参数在烘焙开始前传入）

    [Tooltip("输出资产；自动绑定当前活动场景同名目录下的 SceneNavData.asset，避免跨场景复用")]
    [SerializeField] SceneNavData output;

    [Tooltip("可穿透记录层：命中 ⇒ **记一格，然后继续往下**。薄路面 / 装饰 / 平台面 / 桥面都放这里。" +
             "（原名“选中层”，语义不变）")]
    [SerializeField] LayerMask passThroughRecordLayers = ~(1 << DecorationLayer);

    [Tooltip("不可穿透记录层：命中 ⇒ **记一格，然后停止下探**。" +
             "厚实心地面 / 山体放这里（等于旧的“选中层 + 阻塞层”那个配法）")]
    [SerializeField] LayerMask stopRecordLayers;

    [Tooltip("阻塞不记录层：命中 ⇒ **只停止下探，不记面**。用来挡住射线但不想让它成为一层的东西。" +
             "（原名“阻塞层”）")]
    [SerializeField] LayerMask blockNoRecordLayers;

    [Tooltip("基准 Y（m）：探针带底，同时是资产里定点高度的 0 点")]
    [SerializeField] float baseY;

    [Tooltip("探针带高（m）：射线自「基准Y + 本值」向下打")]
    [SerializeField] float bandHeight = 20f;

    [Tooltip("格心间距 d（m）")]
    [SerializeField] float cellSpacing = 0.5f;

    [Tooltip("高度定点步长（米/单位），建议 1/256")]
    [SerializeField] float heightStep = 1f / 256f;

    [Tooltip("台阶高度（m）：面聚类容差 + 邻接掩码谓词上界")]
    [SerializeField] float climbHeight = 0.5f;

    [Tooltip("下落阈值（m）：邻接掩码谓词下界；首版与台阶高度相同")]
    [SerializeField] float dropHeight = 0.5f;

    [Tooltip("每列槽上限 K（1~8）")]
    [SerializeField] int slotCapacity = 4;

    #endregion

    #region 可视化开关

    [SerializeField] bool showGizmos = true;

    [Tooltip("绘制资产里的烘焙结果（六边形按面数着色）")]
    [SerializeField] bool showResult = true;

    [Tooltip("绘制空洞列（灰）")]
    [SerializeField] bool showVoidColumns;

    [Tooltip("多层列画一条竖线连接最上/最下面")]
    [SerializeField] bool showLayerLines = true;

    [Tooltip("把六边形画在基准Y平面上（不贴各自的真实面高）——俯视可直接核对六边形是否严丝合缝")]
    [SerializeField] bool drawGridFlat;

    [Tooltip("绘制抽稀步长：每隔这么多格画一个六边形（1 = 全画；越大越稀、看全局越方便）")]
    [SerializeField] int gizmoStep = 4;

    [Tooltip("可选的额外过滤：只在绘制中心附近 gizmoRadius 米内绘制")]
    [SerializeField] bool limitToViewRadius;

    [Tooltip("焦点绘制半径（m，仅在上面勾选时生效）")]
    [SerializeField] float gizmoRadius = 20f;

    [Tooltip("沿射线跟踪内外（默认开）：只有\"在空气中\"打到的朝上面才算一个面")]
    [SerializeField] bool trackInsideSolid = true;

    [Tooltip("判定\"这一层站得住\"用的体高（m）：上方净空小于它的层算被压住。0 = 不做这个区分")]
    [SerializeField] float probeBodyHeight = 1.7f;

    [Tooltip("探测单元用 Scene 视图中心作为列位置（否则用手填的 XZ）")]
    [SerializeField] bool probeAtScenePivot = true;

    [Tooltip("探测单元的列位置（世界 XZ）")]
    [SerializeField] Vector2 probeXZ;

    #endregion

    #region 预览缓存（不序列化）

    bool gridStale = true;                   // 参数变更后为 true，提示需要重新计算网格
    bool bakeStale;                          // 烘焙参数变更后为 true：gizmo 显示的仍是上次的结果
    bool vizDirty;                           // 可视化参数变了：这一帧结束必须重绘 Scene 视图
    bool reportedBadAsset;                   // "绘制被拦下"只打一条日志，别每个 repaint 都刷
    int lastGizmoStep = -1;                  // 上一帧的抽稀步长，用来显式发现"用户改了它"
    bool wasTrackInside;                     // 上一帧的过滤开关快照（用来置 bakeStale）
    Vector2 scroll;                           // 窗口滚动位置（内容长，必须能滚）
    bool foldHelp;                            // 折叠：使用说明
    bool foldMaskHelp;                        // 折叠：两个掩码怎么填
    bool foldGapHelp;                         // 折叠：假层是怎么被判掉的
    int multiLayerColumns;                    // 本次烘焙的多层列数（诊断）
    int multiLayerWithBuried;                 // 其中"有层被上方压住（净空 < 体高）"的列数（诊断）
    Bounds computedBounds;                   // 自动包围盒（来自 Collider）
    int colliderCount;                       // 参与统计的 Collider 数
    int blockedRays;                          // 本次烘焙中因命中"会停下"的层而提前停止的竖线数（诊断）
    bool trackInside;                         // 本次烘焙是否走"沿射线跟踪内外"（= 用户勾了 且 校准通过）
    bool backfaceExitUsable;                  // 本次烘焙的校准结论：backfaces 下能不能看见出口命中
    string calibrationReport = string.Empty;  // 校准详情（进烘焙报告）
    StringBuilder trace;                      // 非 null 时把每个命中的判断过程记进去（只有"探测单元"用）
    readonly List<ProbeHit> probeHits = new List<ProbeHit>(256);   // 探测单元的命中点（用来在 Scene 里画）
    bool probeValid;                          // 探测结果是否可画
    Vector2 probeColumnXZ;                    // 被探测的那一列的中心
    int probeSlotCount;                       // 被探测列的最终槽数
    readonly float[] probeSlotY = new float[8];
    int gridColumns;                         // 可玩区列数 W
    int gridRows;                            // 可玩区行数 H
    Vector2 gridOriginXZ;                    // 可玩区 (0,0) 格中心世界 XZ
    string gridError;                        // 网格不可用时的原因
    string lastReport = string.Empty;        // 上一次烘焙报告
    string watchedScenePath;                 // 当前窗口绑定的场景路径；变化时重新定位对应资产

    // 采样期复用缓冲（避免逐列分配）
    readonly List<HitPoint> candidates = new List<HitPoint>(256);
    readonly List<int> clusterStart = new List<int>(16);
    readonly List<int> clusterSize = new List<int>(16);
    readonly List<float> clusterHeight = new List<float>(16);
    float[] sortKeys = new float[256];
    readonly short[] scratchSlotY = new short[8];
    readonly short[] scratchCeilY = new short[8];
    readonly byte[] scratchFlags = new byte[8];
    readonly int[] slotCluster = new int[8];         // 槽 → 簇 的映射（count ≤ 8，用定长数组代替字典）
    readonly Vector3[] hexPoints = new Vector3[7];   // 首尾重合的六边形折线

    struct HitPoint
    {
        public float y;         // 命中点世界 Y（m）
        public float normalY;   // 命中面法线的 +Y 分量
    }

    /// <summary>探测单元记下的一个命中点（只为了在 Scene 里画出来）。</summary>
    struct ProbeHit
    {
        public Vector3 pos;
        public bool recorded;
        public int ray;
    }

    #endregion

    #region 打开窗口

    /// <summary>打开烘焙窗口。</summary>
    [MenuItem("CustomTool/Scene/高度场烘焙", priority = 301)]
    static void Open()
    {
        ArenaHeightfieldBakerWindow window = GetWindow<ArenaHeightfieldBakerWindow>("高度场烘焙");
        window.minSize = new Vector2(460f, 620f);
    }

    void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGui;
        EditorApplication.update += WatchActiveScene;
        watchedScenePath = GetActiveScenePath();
        SyncOutputToActiveScene();
        RecomputeGrid();       // 打开窗口就先算一次，否则探针带框画不出来
        RepairOutputName();    // 顺手修掉历史上被拷空的资产名字（不修的话 Unity 把它导成空资产）
        wasTrackInside = trackInsideSolid;   // 快照，免得第一帧就被当成"用户改了参数"
        SceneView.RepaintAll();
    }

    void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGui;
        EditorApplication.update -= WatchActiveScene;
    }

    void WatchActiveScene()
    {
        string scenePath = GetActiveScenePath();
        if (scenePath == watchedScenePath) return;

        watchedScenePath = scenePath;
        SyncOutputToActiveScene();
        RecomputeGrid();
        SceneView.RepaintAll();
        Repaint();
    }

    #endregion

    #region 参数推导

    /// <summary>格外接圆半径 s = d/√3（m）。</summary>
    float CellCircumRadius { get { return cellSpacing / Mathf.Sqrt(3f); } }

    /// <summary>行间距 1.5s（m）。</summary>
    float RowPitch { get { return 1.5f * CellCircumRadius; } }

    /// <summary>
    /// 射线看得见哪些层 = 三个记录/阻塞掩码的并集（掩码只决定"看得见谁"，行为在下面两个谓词里）。
    /// <para>
    /// **三种行为，互不重叠**（2026-10-03 定稿）：
    /// </para>
    /// <list type="bullet">
    /// <item>**可穿透记录层**：记一格，**继续往下**（薄路面 / 装饰 / 平台面 / 桥面）</item>
    /// <item>**不可穿透记录层**：记一格，**然后停止**（厚实心地面 / 山体）</item>
    /// <item>**阻塞不记录层**：**只停止，不记面**</item>
    /// </list>
    /// 同一层同时勾进多个掩码时取"更严"的：只要命中会停下，就一定停下；记不记面看有没有勾进两个记录层。
    /// </summary>
    int QueryMask
    {
        get { return passThroughRecordLayers.value | stopRecordLayers.value | blockNoRecordLayers.value; }
    }

    /// <summary>命中之后要不要记成一个"面"。</summary>
    bool IsRecordLayer(int layer)
    {
        int bit = 1 << layer;
        return (passThroughRecordLayers.value & bit) != 0 || (stopRecordLayers.value & bit) != 0;
    }

    /// <summary>命中之后要不要停止下探。</summary>
    bool IsStopLayer(int layer)
    {
        int bit = 1 << layer;
        return (stopRecordLayers.value & bit) != 0 || (blockNoRecordLayers.value & bit) != 0;
    }

    /// <summary>
    /// 按**两个记录层**遍历 Collider 求包围盒（自动 XZ 范围）。
    /// 依据原设计"**只有会成为面的层才需要格子**" ⇒ 只有会产生格子的层参与范围；
    /// **阻塞不记录层不参与**（它不产面，避免外围大块把网格撑大）。
    /// </summary>
    bool TryComputeBounds(out Bounds bounds, out int count)
    {
        bounds = new Bounds();
        count = 0;
        int mask = passThroughRecordLayers.value | stopRecordLayers.value;
        Collider[] colliders = UnityEngine.Object.FindObjectsOfType<Collider>();
        for (int i = 0; i < colliders.Length; i++)
        {
            Collider collider = colliders[i];
            if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy) continue;
            if ((mask & (1 << collider.gameObject.layer)) == 0) continue;
            if (count == 0) bounds = collider.bounds;
            else bounds.Encapsulate(collider.bounds);
            count++;
        }
        return count > 0;
    }

    /// <summary>由包围盒与格心间距推出网格（点顶 + odd-r + 行主序）。</summary>
    void RecomputeGrid()
    {
        gridStale = false;
        gridError = null;
        if (!TryComputeBounds(out computedBounds, out colliderCount))
        {
            gridError = "烘焙层里没有任何启用的 Collider —— 没有可采样的几何。";
            return;
        }
        if (cellSpacing < MinCellSpacing)
        {
            gridError = string.Format("格心间距 {0:F3}m 小于下限 {1:F3}m。", cellSpacing, MinCellSpacing);
            return;
        }

        float pitch = RowPitch;
        float spanX = computedBounds.size.x;
        float spanZ = computedBounds.size.z;
        gridRows = Mathf.Max(1, Mathf.FloorToInt(spanZ / pitch) + 1);
        // 奇数行右移半格 ⇒ X 方向多留半格再取整
        gridColumns = Mathf.Max(1, Mathf.FloorToInt((spanX + cellSpacing * 0.5f) / cellSpacing) + 1);
        gridOriginXZ = new Vector2(computedBounds.min.x, computedBounds.min.z);

        int total = (gridColumns + 2 * SceneNavData.HaloWidth) * (gridRows + 2 * SceneNavData.HaloWidth);
        if (total > MaxColumns)
        {
            gridError = string.Format("列数 {0} 超过上限 {1}（含 halo）——缩小范围或加大格心间距。", total, MaxColumns);
        }
    }

    /// <summary>由网格推出每列 7 个采样点的水平偏移（格心 + 到 6 个顶点的连线中点）。</summary>
    Vector2[] BuildSampleOffsets()
    {
        float ring = CellCircumRadius * 0.5f;
        Vector2[] offsets = new Vector2[7];
        offsets[0] = Vector2.zero;
        for (int i = 0; i < 6; i++)
        {
            float angle = Mathf.Deg2Rad * (90f + 60f * i);   // 点顶：顶点方向 90° + k·60°
            offsets[i + 1] = new Vector2(Mathf.Cos(angle) * ring, Mathf.Sin(angle) * ring);
        }
        return offsets;
    }

    #endregion

    #region 烘焙

    void Bake()
    {
        if (Application.isPlaying)
        {
            EditorUtility.DisplayDialog("高度场烘焙", "Play Mode 下禁止烘焙（会写资产）。", "好");
            return;
        }

        // 每次烘焙前再校验一次，防止窗口开了很久或脚本直接调起烘焙时沿用旧场景资产。
        SyncOutputToActiveScene();
        if (output == null)
        {
            EditorUtility.DisplayDialog("高度场烘焙", "当前场景还没有对应的 SceneNavData，请先点“新建当前场景资产”。", "好");
            return;
        }
        if (gridStale) RecomputeGrid();
        if (gridError != null)
        {
            EditorUtility.DisplayDialog("高度场烘焙", gridError, "好");
            return;
        }
        if (slotCapacity < 1 || slotCapacity > 8)
        {
            EditorUtility.DisplayDialog("高度场烘焙", "K 必须在 1~8 之间。", "好");
            return;
        }

        int halo = SceneNavData.HaloWidth;
        int columnsPerRow = gridColumns + 2 * halo;
        int rowCount = gridRows + 2 * halo;
        int stride = SceneNavData.HeaderStride(slotCapacity);
        byte[] payload = new byte[SceneNavData.PayloadLength(columnsPerRow, rowCount, slotCapacity)];

        Vector2[] offsets = BuildSampleOffsets();
        float topY = baseY + Mathf.Max(bandHeight, MinBandHeight);

        // 统计
        int voidColumns = 0, usedColumns = 0, totalSlots = 0, ceilSentinels = 0, overCapacity = 0, clampedHeights = 0;
        int[] histogram = new int[slotCapacity + 1];
        var overCapSample = new StringBuilder();
        blockedRays = 0;
        multiLayerColumns = 0;
        multiLayerWithBuried = 0;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        bool cancelled = false;
        int progressRowStep = Mathf.Max(1, ProgressStep / Mathf.Max(1, gridColumns));

        // 开烘前先校准一次"内外跟踪"能不能用（要临时改全局 Physics.queriesHitBackfaces，用完还原）
        bool previousBackfaces = Physics.queriesHitBackfaces;
        trackInside = false;
        backfaceExitUsable = false;
        calibrationReport = string.Empty;
        if (trackInsideSolid)
        {
            try
            {
                Physics.queriesHitBackfaces = true;
                backfaceExitUsable = CalibrateBackfaceExit(out calibrationReport);
                trackInside = backfaceExitUsable;
            }
            catch (System.Exception e)
            {
                calibrationReport = "　校准抛异常：" + e.Message;
                trackInside = false;
            }
        }
        else
        {
            calibrationReport = "　（未启用「沿射线跟踪内外」，跳过校准）";
        }
        if (!trackInside) Physics.queriesHitBackfaces = previousBackfaces;   // 不走主力路径就别改全局设置

        try
        {
            for (int r = 0; r < gridRows && !cancelled; r++)
            {
                float centerZ = gridOriginXZ.y + r * RowPitch;
                float rowShift = ((r & 1) != 0) ? cellSpacing * 0.5f : 0f;
                float referenceTop = float.NaN;   // 已烘邻列（同行左侧）的最高面，用于并列簇的取舍

                for (int c = 0; c < gridColumns; c++)
                {
                    float centerX = gridOriginXZ.x + c * cellSpacing + rowShift;
                    int count = SampleColumn(centerX, centerZ, topY, offsets, referenceTop,
                                             out int columnClamp);
                    clampedHeights += columnClamp;

                    if (count == 0)
                    {
                        voidColumns++;
                    }
                    else
                    {
                        usedColumns++;
                        totalSlots += count;
                        if (count > slotCapacity)
                        {
                            overCapacity++;
                            if (overCapSample.Length < 240)
                            {
                                overCapSample.AppendFormat("(r={0},c={1}:{2}) ", r, c, count);
                            }
                        }
                        histogram[Mathf.Min(count, slotCapacity)]++;

                        for (int s = 0; s < Mathf.Min(count, slotCapacity); s++)
                        {
                            if (scratchCeilY[s] >= SceneNavData.CeilSentinel) ceilSentinels++;
                        }
                        // 多层列再分两种：每层都站得住（真台阶）⇔ 有层被上方压住（净空 < 体高）
                        if (count >= 2)
                        {
                            bool buried = false;
                            for (int s = 0; s < Mathf.Min(count, slotCapacity); s++)
                            {
                                if (scratchCeilY[s] >= SceneNavData.CeilSentinel) continue;
                                if ((scratchCeilY[s] - scratchSlotY[s]) * heightStep < probeBodyHeight) { buried = true; break; }
                            }
                            if (buried) multiLayerWithBuried++;
                        }
                        referenceTop = SceneNavDataFixedToWorld(scratchSlotY[Mathf.Min(count, slotCapacity) - 1]);
                    }

                    int recordIndex = (r + halo) * columnsPerRow + (c + halo);
                    SceneNavData.WriteRecord(payload, recordIndex, slotCapacity,
                                             Mathf.Min(count, slotCapacity), scratchSlotY, scratchCeilY, scratchFlags);
                }

                if (r % progressRowStep == 0)
                {
                    float progress = (float)r / Mathf.Max(1, gridRows);
                    cancelled = EditorUtility.DisplayCancelableProgressBar(
                        "高度场烘焙",
                        string.Format("第 {0}/{1} 行（每行 {2} 列，格心间距 {3:F2}m）", r + 1, gridRows, gridColumns, cellSpacing),
                        progress);
                }
            }
        }
        finally
        {
            Physics.queriesHitBackfaces = previousBackfaces;   // 全局物理设置必须还原（取消/异常也要还）
            EditorUtility.ClearProgressBar();
        }

        stopwatch.Stop();
        if (cancelled)
        {
            lastReport = string.Format("已取消（耗时 {0:F1}s），资产未写入。", stopwatch.Elapsed.TotalSeconds);
            Repaint();
            return;
        }

        // 写入资产：保留 GUID（CopySerialized 到已有资产），避免断场景引用。
        // ⚠ 名字必须与文件名一致：CreateInstance 造出来的对象 m_Name 是空的，而 CopySerialized 会
        //    **连 m_Name 一起拷过去** ⇒ 资产变成"主对象名字为空"，Unity 重导入时报
        //    "Main Object Name '' does not match filename 'SceneNavData'"，资产被导成空的。
        //    （与 .anim 的 m_Name 不一致是同一个坑：编辑器里看不出来，Unity 侧却是空资产。）
        string utc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        SceneNavData baked = CreateInstance<SceneNavData>();
        baked.EditorAssign(payload, slotCapacity, cellSpacing, gridOriginXZ, columnsPerRow, rowCount,
                           heightStep, baseY, climbHeight, dropHeight, ceilSentinels, histogram, utc);

        bool repairedName = EnsureAssetName(output);
        string wantedName = AssetNameOf(output);
        baked.name = wantedName;

        EditorUtility.CopySerialized(baked, output);
        DestroyImmediate(baked);
        output.name = wantedName;   // 再兜一次：无论拷贝带过来什么，落盘前都掰正
        EditorUtility.SetDirty(output);
        AssetDatabase.SaveAssets();
        if (repairedName)
        {
            if (enableLogs) Debug.LogWarning("[高度场烘焙] 资产的主对象名字与文件名不一致，已修正为「" + wantedName +
                             "」。此前 Unity 会把它导入成空资产，Scene 视图里因此什么都画不出来。");
        }

        var report = new StringBuilder();
        report.AppendFormat("烘焙完成：{0:F1}s\n", stopwatch.Elapsed.TotalSeconds);
        report.AppendFormat("范围 XZ：({0:F1}, {1:F1}) 尺寸 ({2:F1} × {3:F1})，Collider {4} 个\n",
            computedBounds.min.x, computedBounds.min.z, computedBounds.size.x, computedBounds.size.z, colliderCount);
        report.AppendFormat("网格：{0} 列 × {1} 行（含 halo 后 {2} × {3}），K = {4}，载荷 {5:F2}MB\n",
            gridColumns, gridRows, columnsPerRow, rowCount, slotCapacity, payload.Length / 1048576f);
        report.AppendFormat("列：有面 {0}，空洞 {1}\n", usedColumns, voidColumns);
        report.AppendFormat("槽：总计 {0}，无天花板 {1}\n", totalSlots, ceilSentinels);
        report.AppendFormat("命中会停下的层而提前停止的竖线：{0}\n", blockedRays);
        report.AppendFormat("内外跟踪：{0}\n", trackInside
            ? "已启用（沿射线跟踪内外：只有在空气中打到的朝上面才算面）"
            : (trackInsideSolid ? "未启用（校准没通过）" : "未启用（关掉了）"));
        if (!string.IsNullOrEmpty(calibrationReport))
        {
            report.Append("　backfaces 出口命中校准：\n").Append(calibrationReport).Append('\n');
        }
        report.AppendFormat("多层列（列内面数 ≥ 2）：{0}\n", multiLayerColumns);
        if (multiLayerColumns > 0)
        {
            report.AppendFormat("　其中“有层被上方压住”（净空 < 体高 {0:F2}m）的：{1} 列 ← 这些才是假的\n",
                probeBodyHeight, multiLayerWithBuried);
            report.AppendFormat("　其余 {0} 列每层都有足够净空 ⇒ 几何上真的是两个台阶（桥下、平台），不是 bug\n",
                multiLayerColumns - multiLayerWithBuried);
        }
        report.AppendFormat("面数分布：{0}\n", FormatHistogram(histogram));
        if (overCapacity > 0)
        {
            report.AppendFormat("⚠ 超 K 的列 {0} 个（每个只保留了主面 + 与主面最近的若干面）：{1}\n", overCapacity, overCapSample.ToString().Trim());
        }
        if (clampedHeights > 0)
        {
            report.AppendFormat("⚠ 高度被钳位 {0} 次（超出带范围）——检查基准Y与带高\n", clampedHeights);
        }
        if (ceilSentinels == totalSlots && totalSlots > 0)
        {
            report.Append("（全部面都没有天花板 ⇒ 关卡无悬挑结构，纵向判据恒真）\n");
        }
        lastReport = report.ToString();
        if (enableLogs) Debug.Log("[高度场烘焙]\n" + lastReport);
        bakeStale = false;       // 资产已是最新，撤掉"需重烘"警告
        SceneView.RepaintAll();  // 立刻把新结果显示出来，不用切窗口
        Repaint();
    }

    /// <summary>把定点高度还原成世界 Y（烘焙期用，与资产同一公式）。</summary>
    float SceneNavDataFixedToWorld(int fixedValue) { return baseY + fixedValue * heightStep; }

    static string FormatHistogram(int[] histogram)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < histogram.Length; i++)
        {
            if (histogram[i] == 0) continue;
            if (sb.Length > 0) sb.Append("，");
            sb.AppendFormat("{0}面 {1} 列", i, histogram[i]);
        }
        return sb.Length > 0 ? sb.ToString() : "（无）";
    }

    /// <summary>
    /// 采一列：7 条竖线穿透收集 → 面候选按台阶容差聚类 → 每簇一个槽（最多 K 个）→ 逐槽找天花板。
    /// 结果写进 scratchSlotY / scratchCeilY / scratchFlags，返回聚出的面数（未截断）。
    /// </summary>
    int SampleColumn(float centerX, float centerZ, float topY, Vector2[] offsets, float referenceTop,
                     out int clampedCount)
    {
        clampedCount = 0;
        candidates.Clear();

        // ① 向下穿透采集：**沿射线跟踪"当前在空气中还是在实体内部"**。
        //
        //    规则：
        //      · 法线 +Y = 从上面扎进一个实体 ⇒ 内层 +1
        //      · 法线 −Y = 从实体里穿出去   ⇒ 内层 −1（下限 0，穿出去才能重新记）
        //      · **只有在空气中（内层 == 0）打到的朝上面才算一个"面"**
        //      · **保险**：每条射线遇到的**第一个**朝上面无条件记录 —— 射线是从带顶的空气里出发的，
        //        按定义它就是"站在上面"的那个面。这样内外判断再怎么错，也绝不会丢掉顶面。
        //      · 撞上阻塞层 ⇒ 这条射线停；整列记下最高阻塞高度，回头把比它低的一切砍掉。
        //
        //    ⚠ 这条判据的能力边界（4 类它判不了的情况）见设计文档 §13.2.1；
        //      "空间占据检测"是它的候选替代方案，已按要求**回退**，方案见 §13.2.3。
        //    ⚠ 不要在这里塞"净空阈值"式的有损启发式（已经踩过两次：会把正确的面一起误杀）。
        int hitTotal = 0;
        float columnBlockY = float.NegativeInfinity;   // 本列命中的最高"会停下"的层的高度（用来砍掉它底下的一切）
        for (int s = 0; s < offsets.Length; s++)
        {
            float x = centerX + offsets[s].x;
            float z = centerZ + offsets[s].y;
            float y = topY;
            int insideDepth = 0;      // 只有"数面"那条路径（默认关）才用
            bool firstUp = true;      // 本条射线的第一个朝上面（无条件成为候选）

            while (y > baseY && hitTotal < MaxHitsPerColumn)
            {
                float maxDistance = y - baseY;
                if (maxDistance <= 0f) break;
                if (!Physics.Raycast(new Vector3(x, y, z), Vector3.down, out RaycastHit hit,
                                     maxDistance, QueryMask, QueryTriggerInteraction.Ignore))
                {
                    break;
                }

                int layer = hit.collider.gameObject.layer;
                bool isRecord = IsRecordLayer(layer);   // 可穿透记录层 ∪ 不可穿透记录层
                bool isStop = IsStopLayer(layer);       // 不可穿透记录层 ∪ 阻塞不记录层

                bool facingUp = hit.normal.y > 0f;      // 朝上 = 可站的面
                bool facingDown = hit.normal.y < 0f;    // 朝下 = 穿出实体（只有"数面"路径关心）

                int depthAtHit = insideDepth;
                if (trackInside && facingDown) insideDepth = Mathf.Max(0, insideDepth - 1);

                // 记一格 ⇔ 这一层是记录层 ∧ 命中是朝上的面
                bool take = facingUp && isRecord && (firstUp || !trackInside || depthAtHit == 0);
                if (take)
                {
                    candidates.Add(new HitPoint { y = hit.point.y, normalY = hit.normal.y });
                }
                if (facingUp) firstUp = false;

                if (trackInside && facingUp) insideDepth++;
                hitTotal++;

                if (trace != null)
                {
                    // 探测单元：把这一步的判断依据全写出来（哪一层、什么碰撞体、法线朝哪）
                    trace.AppendFormat(
                        "    #{0,-2} y={1,8:F3} n.y={2,6:F2} {3}[L{4}] 记{5} 停{6} in={7} ⇒ {8}\n",
                        hitTotal, hit.point.y, hit.normal.y,
                        string.IsNullOrEmpty(hit.collider.name) ? "(无名)" : hit.collider.name, layer,
                        isRecord ? "✓" : "·", isStop ? "✓" : "·", depthAtHit,
                        take ? "**记一格**"
                             : (facingUp ? (isRecord ? "不记" : "不记(该层不是记录层)")
                                         : (facingDown ? "不记(朝下的面)" : "不记(竖直面)")));
                    probeHits.Add(new ProbeHit
                    {
                        pos = new Vector3(x, hit.point.y, z),
                        recorded = take,
                        ray = s
                    });
                }

                if (isStop)
                {
                    // 命中"会停下"的层（不可穿透记录层 / 阻塞不记录层）：这条射线到此为止。
                    // **整列**记下这个高度，回头把比它低的一切都砍掉 ——
                    // 否则某条射线从旁边（7 条线只差 s/2 ≈14cm）绕过阻塞、把地底下的东西采上来。
                    blockedRays++;
                    if (hit.point.y > columnBlockY) columnBlockY = hit.point.y;
                    break;
                }
                y = hit.point.y - RayEpsilon;
            }
        }

        // 阻塞层是"不可穿越的底"：比它低的面一律作废（**只在它下面的作废，上面的照留** ——
        // 用 blockedColumn 那种"整列停手"会连高空的面一起丢掉，那是上一轮的回归教训）。
        if (columnBlockY > float.NegativeInfinity)
        {
            float floorY = columnBlockY - RayEpsilon;
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                if (candidates[i].y < floorY) candidates.RemoveAt(i);
            }
        }

        // ② 空间占据检测：已按用户要求**回退**（2026-10-03）。方案见设计文档 §13.2.3，
        //    待拍板后再实现 —— 当前行为 = 只靠 ① 的"沿射线跟踪内外" + 阻塞层砍底 + 首个朝上面保险。

        if (candidates.Count == 0) return 0;

        // ② 按高度排序
        int n = candidates.Count;
        if (sortKeys.Length < n) sortKeys = new float[Mathf.NextPowerOfTwo(n)];
        for (int i = 0; i < n; i++) sortKeys[i] = candidates[i].y;
        Array.Sort(sortKeys, 0, n);

        // ③ 单链聚类：与前一元素的落差 > 台阶高度就断开
        clusterStart.Clear(); clusterSize.Clear(); clusterHeight.Clear();
        int start = 0;
        for (int i = 1; i <= n; i++)
        {
            bool split = (i == n) || (sortKeys[i] - sortKeys[i - 1] > climbHeight);
            if (!split) continue;
            clusterStart.Add(start);
            clusterSize.Add(i - start);
            clusterHeight.Add(sortKeys[start + (i - start) / 2]);   // 中位数（已排序）
            start = i;
        }

        // ④ 取最大簇作为主面；并列时取与已烘邻列高差最小者（无参考则取较低者）
        int primary = 0;
        for (int i = 1; i < clusterSize.Count; i++)
        {
            if (clusterSize[i] > clusterSize[primary]) primary = i;
            else if (clusterSize[i] == clusterSize[primary] && !float.IsNaN(referenceTop))
            {
                float dCurrent = Mathf.Abs(clusterHeight[i] - referenceTop);
                float dBest = Mathf.Abs(clusterHeight[primary] - referenceTop);
                if (dCurrent < dBest) primary = i;
            }
        }

        // ⑤ 组槽：主面必留，其余按与主面的高度差从小到大补齐（上限 K）
        //    只有"簇数 > K"时才体现取舍——那种情况本身就是要报错的关卡问题
        int count = 0;
        AppendSlot(primary, ref count, ref clampedCount);
        while (count < Mathf.Min(clusterSize.Count, slotCapacity))
        {
            int best = -1;
            float bestDelta = float.MaxValue;
            for (int i = 0; i < clusterSize.Count; i++)
            {
                if (IsSlotTaken(i, count)) continue;
                float delta = Mathf.Abs(clusterHeight[i] - clusterHeight[primary]);
                if (best < 0 || delta < bestDelta)
                {
                    bestDelta = delta;
                    best = i;
                }
            }
            if (best < 0) break;
            AppendSlot(best, ref count, ref clampedCount);
        }

        // 按高度升序整理槽（slot 0 = 最低面）
        SortSlots(count);

        // ⑥ 逐槽找天花板：从该簇最高点【向上】打一条射线，第一个命中就是天花板。
        //    从下往上看，物体底面是正面 ⇒ 拿到的正是底面，不差一个板厚。
        //    （已知简化：只从格心打一条，不由 footprint 取最低；等真有横梁/悬挑再说。）
        for (int s = 0; s < count; s++)
        {
            float startY = SurfaceTopOfSlot(s) + CeilEpsilon;
            scratchCeilY[s] = SceneNavData.CeilSentinel;
            if (startY >= topY) continue;
            if (Physics.Raycast(new Vector3(centerX, startY, centerZ), Vector3.up,
                                out RaycastHit ceilHit, topY - startY, QueryMask, QueryTriggerInteraction.Ignore))
            {
                scratchCeilY[s] = (short)Mathf.Clamp(
                    Mathf.RoundToInt((ceilHit.point.y - baseY) / heightStep), 0, SceneNavData.MaxFixedHeight);
            }
        }

        // ⑦ 到此为止 —— **不再做任何"净空阈值 / 探测球"式的额外过滤**（2026-10-03 移除）。
        //    实测教训：这类有损启发式会把**正确的面**一起误杀 ——
        //      · 探测球拿"簇中位数"当表面高度，带折角的大面上它会直接陷进地面里 ⇒ 正确面被丢；
        //      · 净空阈值则要靠用户猜一个数，且假层边缘会留下超过台阶高度的断崖。
        //    假层这件事已经在 ① 里从根上解决了（实体内部不记、阻塞层下方不记），不需要事后打补丁。
        if (count >= 2) multiLayerColumns++;
        return count;
    }

    /// <summary>
    /// 校准"打开 backfaces 之后到底能不能看见出口命中"——**实测，不赌文档**。
    /// <para>
    /// 做法：在远离场地的地方临时造一个闭合小方块，从正上方打一条向下的穿射线，
    /// 看命中序列里有没有"法线朝下的出口命中"。先用 BoxCollider 测，再换成**非凸 MeshCollider** 测
    /// （后者是最难的一种，也是地形/路面最常用的），两个都要能看见才启用。
    /// </para>
    /// <para>
    /// 为什么必须校准：Unity 只写了 <c>queriesHitBackfaces</c> 决定"要不要命中背面三角形"，
    /// **完全没规定背面命中的 <c>hit.normal</c> 朝哪边**。若它被翻成迎着射线的方向，那么"朝下"这个
    /// 信号就永远拿不到 ⇒ 射线进了实体就出不来 ⇒ 下面的层会被全部误杀。测不过就不启用内外跟踪，
    /// 退回"只看单次命中法线"的老行为（报告里会写明）。
    /// </para>
    /// </summary>
    static bool CalibrateBackfaceExit(out string detail)
    {
        var sb = new StringBuilder();
        RaycastHit[] hits = new RaycastHit[CalibrationMaxHits];
        bool boxOk = ProbeClosedSolid(hits, asMesh: false, sb: sb);
        bool meshOk = ProbeClosedSolid(hits, asMesh: true, sb: sb);
        detail = sb.ToString().TrimEnd();
        return boxOk && meshOk;   // 两种都要能看见出口才用主力路径
    }

    /// <summary>造一个临时闭合方块打一条穿射线，报出命中数与出口法线的 +Y。用完立刻销毁。</summary>
    static bool ProbeClosedSolid(RaycastHit[] hits, bool asMesh, StringBuilder sb)
    {
        GameObject go = null;
        try
        {
            go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.hideFlags = HideFlags.HideAndDontSave;   // 不进场景、不进撤销、立刻销毁
            go.transform.position = new Vector3(0f, CalibrationCenterY, 0f);   // 远离场地，不会干扰烘焙
            go.transform.localScale = Vector3.one;

            // 换成非凸 MeshCollider（CreatePrimitive 默认给的是 BoxCollider）
            if (asMesh)
            {
                Mesh mesh = go.GetComponent<MeshFilter>().sharedMesh;
                UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
                MeshCollider mc = go.AddComponent<MeshCollider>();
                mc.sharedMesh = mesh;
                mc.convex = false;
            }

            Vector3 origin = new Vector3(0f, CalibrationRayTopY, 0f);
            int count = 0;
            float exitNormalY = float.NaN;
            while (count < hits.Length)
            {
                if (!Physics.Raycast(origin, Vector3.down, out RaycastHit hit, CalibrationRayLength,
                                     ~0, QueryTriggerInteraction.Ignore))
                {
                    break;
                }
                if (count == 1) exitNormalY = hit.normal.y;   // 第 2 个命中 = 底面（出口）
                count++;
                origin = new Vector3(0f, hit.point.y - RayEpsilon, 0f);
            }

            bool ok = count >= 2 && exitNormalY < 0f;
            sb.AppendFormat("　{0}：命中 {1} 次{2} ⇒ {3}\n",
                asMesh ? "非凸 MeshCollider" : "BoxCollider", count,
                count >= 2 ? string.Format("，出口法线 +Y = {0:F2}", exitNormalY) : "（看不到出口）",
                ok ? "出口可辨 ✔" : "出口不可辨 ✘");
            return ok;
        }
        catch (System.Exception e)
        {
            sb.AppendFormat("　{0}：校准异常（{1}）⇒ 视为不可辨\n", asMesh ? "非凸 MeshCollider" : "BoxCollider", e.Message);
            return false;
        }
        finally
        {
            if (go != null) UnityEngine.Object.DestroyImmediate(go);
        }
    }

    #endregion

    #region 槽与簇的整理

    void AppendSlot(int cluster, ref int count, ref int clampedCount)
    {
        int q = Mathf.RoundToInt((clusterHeight[cluster] - baseY) / heightStep);
        if (q < 0 || q > SceneNavData.MaxFixedHeight) clampedCount++;
        scratchSlotY[count] = (short)Mathf.Clamp(q, 0, SceneNavData.MaxFixedHeight);
        scratchFlags[count] = 0;                 // 逐槽标志位分配待定
        slotCluster[count] = cluster;
        count++;
    }

    bool IsSlotTaken(int cluster, int count)
    {
        for (int i = 0; i < count; i++) if (slotCluster[i] == cluster) return true;
        return false;
    }

    /// <summary>该槽所属簇内的最高命中（用于排除同簇命中当天花板）。</summary>
    float SurfaceTopOfSlot(int slot)
    {
        int cluster = slotCluster[slot];
        int start = clusterStart[cluster];
        int size = clusterSize[cluster];
        return sortKeys[start + size - 1];
    }

    /// <summary>把 count 个槽按高度升序重排（含簇映射）。</summary>
    void SortSlots(int count)
    {
        for (int i = 1; i < count; i++)
        {
            short keyY = scratchSlotY[i];
            byte keyFlags = scratchFlags[i];
            int keyCluster = slotCluster[i];
            int j = i - 1;
            while (j >= 0 && scratchSlotY[j] > keyY)
            {
                scratchSlotY[j + 1] = scratchSlotY[j];
                scratchFlags[j + 1] = scratchFlags[j];
                slotCluster[j + 1] = slotCluster[j];
                j--;
            }
            scratchSlotY[j + 1] = keyY;
            scratchFlags[j + 1] = keyFlags;
            slotCluster[j + 1] = keyCluster;
        }
    }

    #endregion

    #region 界面

    void OnGUI()
    {
        if (gridStale) RecomputeGrid();   // 参数一改就自动重算，不用手点按钮
        vizDirty = false;

        // 内容比窗口高，必须套滚动视图 —— EditorWindow 自己不会滚，不套就只能看到上半截。
        // 关掉横向滚动条：宽度不够时让它自动折行，不要多出一根横条抢高度。
        using (var scrollScope = new EditorGUILayout.ScrollViewScope(scroll, false, true))
        {
            scroll = scrollScope.scrollPosition;
            DrawContents();
        }

        // 任何控件（含纯可视化开关）改了就立刻重绘 Scene 视图，不用手点、不用切窗口。
        // 除了 GUI.changed，再显式看一眼抽稀步长：它改了却看不到画面变化是最容易被当成"没刷新"的。
        if (GUI.changed || vizDirty) SceneView.RepaintAll();
    }

    void DrawContents()
    {
        SyncOutputToActiveScene();
        EditorGUILayout.LabelField("分层高度场烘焙", EditorStyles.boldLabel);
        foldHelp = EditorGUILayout.Foldout(foldHelp, "使用说明", true);
        if (foldHelp)
        {
            EditorGUILayout.HelpBox(
                "XZ 范围自动（烘焙层 Collider 并集），垂直探针带手工给。\n" +
                "每列 7 条竖线：格心 + 格心到 6 个顶点连线的中点（环半径 s/2）。\n" +
                "参数在烘焙开始前传入；其中 K / d / 基准Y / 高度步长 / 台阶高度 / 下落阈值会写进资产。",
                MessageType.None);
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("输出与范围", EditorStyles.boldLabel);
        string expectedPath = GetSceneAssetPath();
        EditorGUILayout.LabelField(
            "当前场景默认资产",
            string.IsNullOrEmpty(expectedPath) ? "当前场景未保存，无法确定路径" : expectedPath);
        output = (SceneNavData)EditorGUILayout.ObjectField("输出资产", output, typeof(SceneNavData), false);
        RepairOutputName();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("新建/定位当前场景资产"))
            {
                output = CreateOrLoadDefaultAsset(enableLogs);
            }
            using (new EditorGUI.DisabledScope(output == null))
            {
                if (GUILayout.Button("选中资产"))
                {
                    Selection.activeObject = output;
                    EditorGUIUtility.PingObject(output);
                }
            }
        }
        int passRecMask = EditorGUILayout.MaskField("可穿透记录层（记一格，继续往下）", passThroughRecordLayers.value, LayerNames);
        if (passRecMask != passThroughRecordLayers.value) { passThroughRecordLayers = passRecMask; gridStale = true; bakeStale = true; }
        int stopRecMask = EditorGUILayout.MaskField("不可穿透记录层（记一格，然后停止）", stopRecordLayers.value, LayerNames);
        if (stopRecMask != stopRecordLayers.value) { stopRecordLayers = stopRecMask; gridStale = true; bakeStale = true; }
        int blockMask = EditorGUILayout.MaskField("阻塞不记录层（只阻塞，不记面）", blockNoRecordLayers.value, LayerNames);
        if (blockMask != blockNoRecordLayers.value) { blockNoRecordLayers = blockMask; bakeStale = true; }

        if (QueryMask == 0)
        {
            EditorGUILayout.HelpBox("三个掩码都是空的 —— 射线什么都打不到。", MessageType.Error);
        }
        else
        {
            foldMaskHelp = EditorGUILayout.Foldout(foldMaskHelp, "三个掩码：命中之后干什么", true);
            if (foldMaskHelp)
            {
                EditorGUILayout.HelpBox(
                    "**只有一件事不同：命中之后干什么。**\n" +
                    "\n" +
                    "　可穿透记录层　　命中 → **记一格，继续往下**\n" +
                    "　不可穿透记录层　命中 → **记一格，然后停止下探**\n" +
                    "　阻塞不记录层　　命中 → **只停止下探，不记面**\n" +
                    "\n" +
                    "常见配法：\n" +
                    "　薄路面 / 装饰 / 平台面 / **桥面**　→ 可穿透记录层\n" +
                    "　厚实心地面 / 山体　　　　　　　　→ 不可穿透记录层\n" +
                    "　挡住射线但不该成为一层的东西　　→ 阻塞不记录层\n" +
                    "　不想被烘的东西　　　　　　　　　→ 三个都不勾（射线看不见它）\n" +
                    "\n" +
                    "自动 XZ 范围只看**两个记录层**（只有会产生格子的层才需要范围）；阻塞不记录层不参与。\n" +
                    "同一层同时落在多个掩码里时取「更严」的：只要会停下就一定停下。",
                    MessageType.None);
            }
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("探针带（垂直）", EditorStyles.boldLabel);
        float newBaseY = EditorGUILayout.DelayedFloatField("基准 Y（m，带底 + 定点0）", baseY);
        if (!Mathf.Approximately(newBaseY, baseY)) { baseY = newBaseY; gridStale = true; bakeStale = true; }
        float newBand = EditorGUILayout.DelayedFloatField("带高（m）", bandHeight);
        if (!Mathf.Approximately(newBand, bandHeight)) { bandHeight = Mathf.Max(MinBandHeight, newBand); gridStale = true; bakeStale = true; }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("网格与判据", EditorStyles.boldLabel);
        float newSpacing = EditorGUILayout.DelayedFloatField("格心间距 d（m）", cellSpacing);
        if (!Mathf.Approximately(newSpacing, cellSpacing))
        {
            // 上限也要夹住：d 被填成个大数 ⇒ 六边形半径跟着爆炸 ⇒ gizmo 把天文数字的屏幕坐标喂给光栅化
            cellSpacing = Mathf.Clamp(newSpacing, MinCellSpacing, 20f);
            gridStale = true;
            bakeStale = true;
        }
        int newK = EditorGUILayout.IntSlider("每列槽上限 K", slotCapacity, 1, 8);
        if (newK != slotCapacity) { slotCapacity = newK; bakeStale = true; }
        float newStep = EditorGUILayout.DelayedFloatField("高度步长（m）", heightStep);
        if (!Mathf.Approximately(newStep, heightStep)) { heightStep = Mathf.Max(1e-5f, newStep); bakeStale = true; }
        float newClimb = EditorGUILayout.DelayedFloatField("台阶高度（m）", climbHeight);
        if (!Mathf.Approximately(newClimb, climbHeight)) { climbHeight = Mathf.Max(0.01f, newClimb); bakeStale = true; }
        float newDrop = EditorGUILayout.DelayedFloatField("下落阈值（m）", dropHeight);
        if (!Mathf.Approximately(newDrop, dropHeight)) { dropHeight = Mathf.Max(0.01f, newDrop); bakeStale = true; }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("假层过滤（改完必须重烘才生效）", EditorStyles.boldLabel);
        trackInsideSolid = EditorGUILayout.Toggle("沿射线跟踪内外（免调参）", trackInsideSolid);
        if (trackInsideSolid != wasTrackInside)
        {
            bakeStale = true;
            wasTrackInside = trackInsideSolid;
        }
        EditorGUILayout.LabelField("　只有【在空气中】打到的朝上面才算一个面；在实体内打到的全部不记");
        probeBodyHeight = Mathf.Max(0f, EditorGUILayout.FloatField("判定“站得住”的体高（m，0=不判定）", probeBodyHeight));
        EditorGUILayout.LabelField("　多层列里，上方净空小于体高的层会被算作“被压住”（gizmo 画橙色）");
        foldGapHelp = EditorGUILayout.Foldout(foldGapHelp, "假层是怎么被判掉的", true);
        if (foldGapHelp)
        {
            EditorGUILayout.HelpBox(
                "射线往下走时记住自己在空气中还是在实体内部：\n" +
                "　法线朝上 = 从上面扎进一个实体；法线朝下 = 从实体里穿出去。\n" +
                "**只有在空气中打到的朝上的面才算一个面。** 多个物体在交界处叠压时，射线会一连串打到\n" +
                "好几个朝上的面 —— 除了第一个，后面那些都发生在**已经进入实体之后**，本来就看不见，\n" +
                "一律不记。所以界面上的“橙 = 多层”才是真的多层。\n" +
                "\n" +
                "· 保险：每条射线遇到的**第一个**朝上面无条件记下 ⇒ 绝不会因为内外判断而丢掉顶面。\n" +
                "· 撞上**阻塞层** ⇒ 记下这个高度，整列里比它低的候选面全部作废（上面的照留）。\n" +
                "· 需要打开 backfaces 才能看见“穿出去”那一下；烘焙前会实测校准能不能看见，\n" +
                "　校准不过就退回“只看单次命中法线”，报告里写明。\n" +
                "\n" +
                "⚠ “层间净空阈值 / 探测球”已彻底移除，不要再加（见设计文档 §13.2 的「血的教训」）。\n" +
                "⚠ 这条判据的**能力边界**（4 类它判不了的情况）见设计文档 §13.2.1。",
                MessageType.None);
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("可视化", EditorStyles.boldLabel);
        showGizmos = EditorGUILayout.Toggle("Scene 视图 Gizmo", showGizmos);
        using (new EditorGUI.DisabledScope(!showGizmos))
        {
            showResult = EditorGUILayout.Toggle("　绘制烘焙结果（按面数着色）", showResult);
            showVoidColumns = EditorGUILayout.Toggle("　绘制空洞列（灰）", showVoidColumns);
            showLayerLines = EditorGUILayout.Toggle("　多层列画层间竖线", showLayerLines);
            drawGridFlat = EditorGUILayout.Toggle("　网格画在基准Y平面（便于俯视核对）", drawGridFlat);
            gizmoStep = Mathf.Clamp(EditorGUILayout.IntField("　抽稀步长（每 N 格画一个）", gizmoStep), 1, 64);
            if (gizmoStep != lastGizmoStep) { lastGizmoStep = gizmoStep; vizDirty = true; }
            limitToViewRadius = EditorGUILayout.Toggle("　额外限制在绘制中心附近", limitToViewRadius);
            using (new EditorGUI.DisabledScope(!limitToViewRadius))
            {
                gizmoRadius = Mathf.Max(1f, EditorGUILayout.FloatField("　　半径（m）", gizmoRadius));
            }
        }
        EditorGUILayout.LabelField(string.Format(
            "　绿 = 单面，橙 = 多层，灰 = 空洞（s = {0:F3}m）｜每 {1} 格画一个，全画约 {2} 个",
            CellCircumRadius, Mathf.Max(1, gizmoStep),
            Mathf.CeilToInt((long)gridRows * gridColumns / (float)Mathf.Max(1, gizmoStep))));

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("探测单元（诊断：某处为什么分层）", EditorStyles.boldLabel);
        probeAtScenePivot = EditorGUILayout.Toggle("　用 Scene 视图中心那一格", probeAtScenePivot);
        using (new EditorGUI.DisabledScope(probeAtScenePivot))
        {
            probeXZ = EditorGUILayout.Vector2Field("　　列 XZ（世界）", probeXZ);
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("探测这一列（写日志 + 画出来）"))
            {
                ProbeColumn(SceneView.lastActiveSceneView);
            }
            using (new EditorGUI.DisabledScope(!probeValid))
            {
                if (GUILayout.Button("清除探测标记")) { probeValid = false; probeHits.Clear(); SceneView.RepaintAll(); }
            }
        }
        EditorGUILayout.LabelField("　对一列跑一遍和烘焙**完全相同**的采集，把每个命中打到什么、法线朝哪、");
        EditorGUILayout.LabelField("　当时算在实体内还是外，逐条打进 Console；绿点=记成面，红点=被否。");

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("网格预算", EditorStyles.boldLabel);
        if (gridStale)
        {
            EditorGUILayout.HelpBox("参数已变更，点“重算范围与网格”刷新。", MessageType.Info);
        }
        else if (gridError != null)
        {
            EditorGUILayout.HelpBox(gridError, MessageType.Error);
        }
        else
        {
            EditorGUILayout.LabelField(string.Format(
                "　范围 XZ：({0:F1}, {1:F1}) 尺寸 ({2:F1} × {3:F1})，Collider {4} 个",
                computedBounds.min.x, computedBounds.min.z, computedBounds.size.x, computedBounds.size.z, colliderCount));
            EditorGUILayout.LabelField(string.Format("　可玩区：{0} 列 × {1} 行", gridColumns, gridRows));
            EditorGUILayout.LabelField(string.Format("　含 halo：{0} × {1} = {2} 列，载荷 {3:F2}MB",
                gridColumns + 2, gridRows + 2, (gridColumns + 2) * (gridRows + 2),
                SceneNavData.PayloadLength(gridColumns + 2, gridRows + 2, slotCapacity) / 1048576f));
        }

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("重算范围与网格", GUILayout.Height(24f))) RecomputeGrid();
            using (new EditorGUI.DisabledScope(Application.isPlaying || output == null || gridError != null))
            {
                if (GUILayout.Button("烘焙并写入资产", GUILayout.Height(24f))) Bake();
            }
        }
        if (bakeStale)
        {
            EditorGUILayout.HelpBox(
                "⚠ 参数已改 —— Scene 视图里的六边形画的仍是【上次烘焙】的结果，不会跟着参数变。\n" +
                "要看新结果，点上面的“烘焙并写入资产”重烘一次。",
                MessageType.Warning);
        }
        if (Application.isPlaying)
        {
            EditorGUILayout.HelpBox("Play Mode 下禁止烘焙（运行时会写资产，见设计文档 §12.3）。", MessageType.Warning);
        }

        if (!string.IsNullOrEmpty(lastReport))
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("上次烘焙报告", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(lastReport, MessageType.None);
        }
    }

    /// <summary>
    /// 探测单元（诊断）：对**一列**跑一遍和烘焙完全相同的采集流程，把每个命中的判断依据打进 Console，
    /// 并在 Scene 视图里画出来。目的很单纯 —— 当"某处不该有分层却有分层"时，不要再靠猜：
    /// 直接看那 7 条射线到底打到了什么、法线朝哪、当时算是在实体内还是外。
    /// </summary>
    void ProbeColumn(SceneView view)
    {
        if (gridStale) RecomputeGrid();
        if (gridError != null)
        {
            if (enableLogs) Debug.LogWarning("[高度场探测] 网格不可用：" + gridError);
            return;
        }

        // ① 把探测点吸附到最近的真实格心（同行奇偶决定半格错位）
        Vector2 want = probeAtScenePivot && view != null ? new Vector2(view.pivot.x, view.pivot.z) : probeXZ;
        int r = Mathf.Clamp(Mathf.RoundToInt((want.y - gridOriginXZ.y) / RowPitch), 0, Mathf.Max(0, gridRows - 1));
        float rowShift = ((r & 1) != 0) ? cellSpacing * 0.5f : 0f;
        int c = Mathf.Clamp(Mathf.RoundToInt((want.x - gridOriginXZ.x - rowShift) / cellSpacing), 0, Mathf.Max(0, gridColumns - 1));
        float centerX = gridOriginXZ.x + c * cellSpacing + rowShift;
        float centerZ = gridOriginXZ.y + r * RowPitch;
        probeColumnXZ = new Vector2(centerX, centerZ);
        probeXZ = probeColumnXZ;

        // ② 探测也要和烘焙用同一套设置（否则看到的行为不是烘焙的行为）
        bool previousBackfaces = Physics.queriesHitBackfaces;
        trackInside = false;
        backfaceExitUsable = false;
        calibrationReport = string.Empty;
        float topY = baseY + Mathf.Max(bandHeight, MinBandHeight);
        int count;
        var log = new StringBuilder();
        trace = log;                      // SampleColumn 见到非 null 就把每个命中的判断写进来
        probeHits.Clear();
        try
        {
            if (trackInsideSolid)
            {
                Physics.queriesHitBackfaces = true;
                backfaceExitUsable = CalibrateBackfaceExit(out calibrationReport);
                trackInside = backfaceExitUsable;
                if (!trackInside) Physics.queriesHitBackfaces = previousBackfaces;
            }

            trace.AppendFormat("[高度场探测] 列 行={0} 列={1}  格心 XZ=({2:F3}, {3:F3})\n", r, c, centerX, centerZ);
            trace.AppendFormat("  探针带 底Y={0:F2} 带高={1:F2} d={2:F3} s={3:F3} 台阶={4:F2} 回溯={5:F2} K={6}\n",
                baseY, bandHeight, cellSpacing, CellCircumRadius, climbHeight, dropHeight, slotCapacity);
            trace.AppendFormat("  掩码：可穿透记录=0x{0:X}  不可穿透记录=0x{1:X}  阻塞不记录=0x{2:X}  内外跟踪={3}\n",
                passThroughRecordLayers.value, stopRecordLayers.value, blockNoRecordLayers.value,
                trackInside ? "开" : "关");
            if (calibrationReport.Length > 0)
            {
                trace.Append("  校准：\n").Append(calibrationReport).Append('\n');
            }

            count = SampleColumn(centerX, centerZ, topY, BuildSampleOffsets(), float.NaN, out int clamped);
            trace.AppendFormat("  ⇒ 采到 {0} 个面（K 截断后），高度被钳位 {1} 次\n", count, clamped);
            for (int s = 0; s < count; s++)
            {
                trace.AppendFormat("     slot{0}  y={1:F3}  天花板={2}\n", s, SceneNavDataFixedToWorld(scratchSlotY[s]),
                    scratchCeilY[s] >= SceneNavData.CeilSentinel ? "无" : SceneNavDataFixedToWorld(scratchCeilY[s]).ToString("F3"));
            }

            // 再用全集掩码走一遍：把"烘焙看不见的命中"揪出来（没勾的层 / 没碰撞体的网格）
            trace.Append("  ── 掩码外诊断（全集掩码重走一遍）──\n");
            TraceMaskedOutHits(trace, centerX, centerZ, BuildSampleOffsets(), topY);

            // （步进占据扫描已按用户要求回退；新方案见设计文档 §13.2.3）

            probeSlotCount = Mathf.Min(count, probeSlotY.Length);
            for (int s = 0; s < probeSlotCount; s++) probeSlotY[s] = SceneNavDataFixedToWorld(scratchSlotY[s]);
            probeValid = true;
        }
        finally
        {
            Physics.queriesHitBackfaces = previousBackfaces;
            trace = null;
        }
        if (enableLogs) Debug.Log(log.ToString());
        SceneView.RepaintAll();
    }

    /// <summary>
    /// **诊断专用**：用全集掩码（<c>~0</c>）把同样的 7 条射线再走一遍，把"烘焙根本看不见的命中"揪出来。
    /// <para>
    /// 这是"内外判断为什么失效"的第一号证据来源：射线靠"穿过了哪些面"推内外，**看不见的实体等于不存在**。
    /// 而看不见有两种原因 —— 该层不在任何掩码里，或者**那个网格压根没有碰撞体**。
    /// 两者都会让上层实体凭空消失，于是下层被当成露天、记成一个假层。
    /// </para>
    /// </summary>
    void TraceMaskedOutHits(StringBuilder log, float centerX, float centerZ, Vector2[] offsets, float topY)
    {
        int ignored = 0, listed = 0;
        for (int s = 0; s < offsets.Length; s++)
        {
            float x = centerX + offsets[s].x;
            float z = centerZ + offsets[s].y;
            float y = topY;
            int guard = 0;
            while (y > baseY && guard++ < MaxHitsPerColumn)
            {
                if (!Physics.Raycast(new Vector3(x, y, z), Vector3.down, out RaycastHit hit,
                                     y - baseY, ~0, QueryTriggerInteraction.Ignore))
                {
                    break;
                }
                int layer = hit.collider.gameObject.layer;
                if ((QueryMask & (1 << layer)) == 0)
                {
                    ignored++;
                    if (listed++ < 12)
                    {
                        log.AppendFormat(
                            "  ⚠ 射线{0} y={1,8:F3} 打到「{2}」[L{3}:{4}] n.y={5:F2} —— 这一层不在任何掩码里，**烘焙看不见它**\n",
                            s, hit.point.y, string.IsNullOrEmpty(hit.collider.name) ? "(无名)" : hit.collider.name,
                            layer, LayerMask.LayerToName(layer), hit.normal.y);
                    }
                }
                y = hit.point.y - RayEpsilon;
            }
        }
        if (ignored == 0)
        {
            log.Append("  ✓ 掩码外没有任何命中：所有够得着的碰撞体都在采样范围内\n");
        }
        else
        {
            log.AppendFormat("  ⇒ 掩码外的命中共 {0} 个（上面列出的就是）。这些实体对射线等于不存在，\n" +
                             "     它们上层一旦缺失，下层就会被误判成露天 ⇒ 假层。检查：层勾了没 / 那个 mesh 有碰撞体吗\n", ignored);
        }
    }

    /// <summary>修输出资产的名字（只在真的不一致时才写盘），并打印一次提示。</summary>
    void RepairOutputName()
    {
        if (!EnsureAssetName(output)) return;
        AssetDatabase.SaveAssets();
        if (enableLogs) Debug.LogWarning("[高度场烘焙] 输出资产的 m_Name 是空的（历史上被 CopySerialized 拷空）—— 已改回「" +
                         AssetNameOf(output) + "」并保存。此前 Unity 会把它导入成空资产。");
    }

    /// <summary>资产的主对象名字（应与文件名一致）。名字为空/不一致时 Unity 会把它导成空资产。</summary>
    static string AssetNameOf(SceneNavData asset)
    {
        if (asset == null) return "SceneNavData";
        string path = AssetDatabase.GetAssetPath(asset);
        string wanted = string.IsNullOrEmpty(path) ? null : System.IO.Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrEmpty(wanted) ? "SceneNavData" : wanted;
    }

    /// <summary>
    /// 把资产主对象的名字掰回与文件名一致；返回是否真的修过。
    /// 为什么需要：写入路径里的 <c>EditorUtility.CopySerialized</c> 会把临时实例的空 m_Name 一起拷过去，
    /// 于是资产在磁盘上留成"主对象名字为空"，Unity 重导入报
    /// <c>Main Object Name '' does not match filename</c> 并把它导成空资产 —— 表现就是 gizmo 什么都画不出来。
    /// </summary>
    static bool EnsureAssetName(SceneNavData asset)
    {
        if (asset == null) return false;
        string wanted = AssetNameOf(asset);
        if (asset.name == wanted) return false;
        asset.name = wanted;
        EditorUtility.SetDirty(asset);
        return true;
    }

    void SyncOutputToActiveScene()
    {
        string assetPath = GetSceneAssetPath();
        SceneNavData sceneAsset = string.IsNullOrEmpty(assetPath)
            ? null
            : AssetDatabase.LoadAssetAtPath<SceneNavData>(assetPath);

        if (ReferenceEquals(output, sceneAsset)) return;
        output = sceneAsset;
        bakeStale = true;
        Repaint();
    }

    static string GetActiveScenePath()
    {
        Scene scene = SceneManager.GetActiveScene();
        return scene.IsValid() ? scene.path : string.Empty;
    }

    /// <summary>
    /// 每个场景的资产固定放在场景同名目录中：
    /// <c>Assets/Scenes/GameScene.unity</c> → <c>Assets/Scenes/GameScene/SceneNavData.asset</c>。
    /// 场景未保存时返回空，绝不回落到其它场景。
    /// </summary>
    static string GetSceneAssetPath()
    {
        string scenePath = GetActiveScenePath();
        if (string.IsNullOrEmpty(scenePath)) return string.Empty;

        string sceneDirectory = System.IO.Path.GetDirectoryName(scenePath)?.Replace('\\', '/');
        string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
        if (string.IsNullOrEmpty(sceneDirectory) || string.IsNullOrEmpty(sceneName)) return string.Empty;

        string leafDirectory = System.IO.Path.GetFileName(sceneDirectory);
        string assetDirectory = string.Equals(leafDirectory, sceneName, StringComparison.OrdinalIgnoreCase)
            ? sceneDirectory
            : sceneDirectory + "/" + sceneName;
        return assetDirectory + "/SceneNavData.asset";
    }

    static SceneNavData CreateOrLoadDefaultAsset(bool enableLogs)
    {
        string assetPath = GetSceneAssetPath();
        if (string.IsNullOrEmpty(assetPath))
        {
            if (enableLogs) Debug.LogError("[高度场烘焙] 当前场景尚未保存，无法确定 SceneNavData 的输出路径。");
            return null;
        }

        SceneNavData asset = AssetDatabase.LoadAssetAtPath<SceneNavData>(assetPath);
        if (asset != null)
        {
            EnsureAssetName(asset);   // 顺手修掉历史上被拷空的 m_Name
            return asset;
        }

        string folder = System.IO.Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
        if (string.IsNullOrEmpty(folder) || !EnsureAssetFolder(folder))
        {
            if (enableLogs) Debug.LogError("[高度场烘焙] 无法创建目录：" + folder);
            return null;
        }
        asset = CreateInstance<SceneNavData>();
        asset.name = System.IO.Path.GetFileNameWithoutExtension(assetPath);   // 名字必须与文件名一致
        AssetDatabase.CreateAsset(asset, assetPath);
        AssetDatabase.SaveAssets();
        if (enableLogs) Debug.Log("[高度场烘焙] 已新建资产：" + assetPath);
        return asset;
    }

    static bool EnsureAssetFolder(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder)) return true;

        string parent = System.IO.Path.GetDirectoryName(folder)?.Replace('\\', '/');
        string leaf = System.IO.Path.GetFileName(folder);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(leaf) || !EnsureAssetFolder(parent))
            return false;

        return !string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, leaf));
    }

    static string[] layerNames;
    static string[] LayerNames
    {
        get
        {
            if (layerNames == null)
            {
                layerNames = new string[32];
                for (int i = 0; i < 32; i++)
                {
                    string name = LayerMask.LayerToName(i);
                    layerNames[i] = string.IsNullOrEmpty(name) ? i.ToString() : name;
                }
            }
            return layerNames;
        }
    }

    #endregion

    #region Scene 视图 Gizmo

    void OnSceneGui(SceneView sceneView)
    {
        if (!showGizmos) return;
        if (gridStale) RecomputeGrid();   // 保险：哪怕没人碰窗口，也保证框画得出来

        // ① 探针带：以网格范围为底、向上 bandHeight
        if (gridError == null)
        {
            Vector3 center = new Vector3(computedBounds.center.x, baseY + bandHeight * 0.5f, computedBounds.center.z);
            Vector3 size = new Vector3(Mathf.Max(0.1f, computedBounds.size.x), Mathf.Max(0.1f, bandHeight),
                                       Mathf.Max(0.1f, computedBounds.size.z));
            Handles.color = BandColor;
            Handles.DrawWireCube(center, size);
            Handles.Label(new Vector3(computedBounds.min.x, baseY + bandHeight, computedBounds.min.z),
                          string.Format(" 探针带 底Y={0:F1} 高={1:F1}（s={2:F3}m）", baseY, bandHeight, CellCircumRadius));
            if (bakeStale)
            {
                // 窗口里参数改了但还没重烘：明确说清画的是旧结果，否则会被当成"参数没生效"
                Handles.color = StaleColor;
                Handles.Label(new Vector3(computedBounds.min.x, baseY + bandHeight + 0.6f, computedBounds.min.z),
                              " ⚠ 参数已改，下面是上次烘焙的旧结果 —— 点“烘焙并写入资产”才更新");
            }
        }
        else
        {
            Handles.Label(new Vector3(0f, baseY + 1f, 0f), " 高度场烘焙：" + gridError);
            return;
        }

        // ② 探测单元的标记先画：它画的是"射线打到了什么"，和资产有没有烘焙无关
        DrawProbe();

        // ③ 结果 or 参数网格（未烘焙时也要看得见东西）
        if (!showResult) return;

        bool hasResult = output != null && output.Validate(out _);
        if (!hasResult)
        {
            Handles.Label(new Vector3(computedBounds.min.x, baseY + 1f, computedBounds.min.z),
                          output == null ? " 尚未指定输出资产" : " 资产还没有烘焙数据（点“烘焙并写入资产”）");
            DrawParameterGrid(sceneView);
            return;
        }

        DrawResult(sceneView);
    }

    /// <summary>
    /// 把"探测单元"的结果画出来：命中点（绿=记成面，红=被否）+ 最终槽位（蓝横线）。
    /// 位置就画在每个命中点自己的 XZ 上（7 条射线在格内是错开的），高度取真实命中高度。
    /// </summary>
    void DrawProbe()
    {
        if (!probeValid) return;

        for (int i = 0; i < probeHits.Count; i++)
        {
            ProbeHit h = probeHits[i];
            if (!IsFinite(h.pos.x) || !IsFinite(h.pos.y) || !IsFinite(h.pos.z)) continue;
            Handles.color = h.recorded ? ProbeTakeColor : ProbeRejectColor;
            Handles.DrawSolidDisc(h.pos, Vector3.up, 0.06f);
            Handles.DrawLine(h.pos - Vector3.up * 0.15f, h.pos + Vector3.up * 0.15f);
        }

        Handles.color = ProbeSlotColor;
        Vector3 colTop = new Vector3(probeColumnXZ.x, baseY + Mathf.Max(bandHeight, MinBandHeight), probeColumnXZ.y);
        Vector3 colBottom = new Vector3(probeColumnXZ.x, baseY, probeColumnXZ.y);
        Handles.DrawDottedLine(colBottom, colTop, 4f);

        for (int s = 0; s < probeSlotCount; s++)
        {
            float y = probeSlotY[s];
            if (!IsFinite(y)) continue;
            Vector3 p = new Vector3(probeColumnXZ.x, y, probeColumnXZ.y);
            Handles.color = ProbeSlotColor;
            Handles.DrawLine(p - Vector3.right * 0.35f, p + Vector3.right * 0.35f);
            Handles.DrawLine(p - Vector3.forward * 0.35f, p + Vector3.forward * 0.35f);
        }

        Handles.Label(colTop + Vector3.up * 0.4f, string.Format(
            " 探测单元：命中 {0} 个，{1} 个记成面（绿=候选，红=否，蓝十字=最终槽，橙框=实心，紫框=壳内）",
            probeHits.Count, probeSlotCount));
    }

    /// <summary>
    /// 绘制中心（世界 XZ）：优先用 Scene 视图的 pivot；但它落在网格范围外（相机飞远/视图不是最后激活）
    /// 时退回网格中心 —— 否则会出现"一格都画不出来"。
    /// </summary>
    Vector2 DrawCenterXZ(SceneView view)
    {
        Vector2 center = new Vector2(
            gridOriginXZ.x + (gridColumns - 1) * cellSpacing * 0.5f,
            gridOriginXZ.y + (gridRows - 1) * RowPitch * 0.5f);
        if (view == null) return center;

        Vector3 pivot = view.pivot;
        float halfX = gridColumns * cellSpacing * 0.5f + 1f;
        float halfZ = gridRows * RowPitch * 0.5f + 1f;
        if (Mathf.Abs(pivot.x - center.x) <= halfX && Mathf.Abs(pivot.z - center.y) <= halfZ)
        {
            return new Vector2(pivot.x, pivot.z);
        }
        return center;
    }

    /// <summary>未烘焙时画参数网格：按 gizmoStep 抽稀铺六边形。</summary>
    void DrawParameterGrid(SceneView view)
    {
        Vector2 center = DrawCenterXZ(view);
        float radius = Mathf.Max(gizmoRadius, cellSpacing * 3f);   // 至少覆盖中心周围几格
        float radiusSq = radius * radius;
        int cap = MaxGizmoHexes;   // 硬上限只保命；抽稀步长完全由用户定，不许被它悄悄顶掉

        float circum = CellCircumRadius;
        float rowPitch = RowPitch;
        int step = Mathf.Max(1, gizmoStep);

        int drawn = 0, index = 0;
        bool full = false;

        Handles.color = ParameterHexColor;
        for (int r = 0; r < gridRows && !full; r++)
        {
            float z = gridOriginXZ.y + r * rowPitch;
            float rowShift = ((r & 1) != 0) ? cellSpacing * 0.5f : 0f;
            for (int c = 0; c < gridColumns; c++, index++)
            {
                if (index % step != 0) continue;
                float x = gridOriginXZ.x + c * cellSpacing + rowShift;
                if (limitToViewRadius)
                {
                    float dx = x - center.x, dz = z - center.y;
                    if (dx * dx + dz * dz > radiusSq) continue;
                }
                BuildHex(new Vector3(x, baseY, z), circum);
                Handles.DrawAAPolyLine(2f, hexPoints);
                drawn++;
                if (drawn >= cap) { full = true; break; }
            }
        }

        Handles.Label(new Vector3(center.x, baseY + 1f, center.y),
                      string.Format(" 参数网格：{0} 列 × {1} 行，s={2:F3}m｜抽稀 1/{3}，画了 {4} 格{5}",
                                    gridColumns, gridRows, circum, step, drawn, full ? "（已达上限）" : ""));
    }

    /// <summary>画资产里的烘焙结果（六边形按面数着色）。按 gizmoStep 抽稀，步长由用户定。</summary>
    void DrawResult(SceneView view)
    {
        // ① 形状字段先过一遍：任何一项荒谬就整块不画（硬画只会刷屏，把有用的报错冲掉）
        if (!AssetShapeDrawable(out string shapeWhy))
        {
            Handles.Label(new Vector3(computedBounds.min.x, baseY + 1f, computedBounds.min.z),
                          " 资产形状字段异常，不绘制：" + shapeWhy + " —— 请重新烘焙");
            ReportBadAssetOnce("形状字段异常：" + shapeWhy);
            return;
        }

        Vector2 center = DrawCenterXZ(view);
        float radius = Mathf.Max(gizmoRadius, output.CellSpacing * 3f);
        float radiusSq = radius * radius;
        int cap = MaxGizmoHexes;   // 硬上限只保命；抽稀步长完全由用户定

        int rows = output.PlayableRows;
        int columns = output.PlayableColumns;
        int step = Mathf.Max(1, gizmoStep);
        float hexRadius = output.CellCircumRadius;

        // 面高的合理区间由资产自己推出来：定点高度的取值范围就是 [0, MaxFixedHeight]
        float yLo = output.HeightOriginY - 1f;
        float yHi = output.HeightOriginY + SceneNavData.MaxFixedHeight * output.HeightStep + 1f;

        int drawn = 0, voidInRange = 0, index = 0, badCells = 0, buriedTiers = 0;
        float badY = 0f;
        int badR = -1, badC = -1, badCount = 0;
        bool full = false;

        for (int r = 0; r < rows && !full; r++)
        {
            for (int c = 0; c < columns; c++, index++)
            {
                if (index % step != 0) continue;

                Vector2 xz = output.CellCenterXZ(r, c);
                if (!IsDrawableValue(xz.x, 1e5f) || !IsDrawableValue(xz.y, 1e5f)) { badCells++; continue; }
                if (limitToViewRadius)
                {
                    float dx = xz.x - center.x, dz = xz.y - center.y;
                    if (dx * dx + dz * dz > radiusSq) continue;
                }

                int count = output.GetCount(r, c);
                if (count == 0)
                {
                    voidInRange++;
                    if (!showVoidColumns) continue;
                }

                // 多层要分两种：**每一层都站得住**（上方净空 ≥ 体高）⇔ 几何上真的是两个台阶；
                // **有层被压住**（净空不够）⇔ 那才是拼接叠出来的假层，值得报警。
                bool anyBuried = false;
                if (count >= 2 && !drawGridFlat && probeBodyHeight > 0f)
                {
                    for (int s = 0; s < count; s++)
                    {
                        if (!IsStandable(r, c, s)) { anyBuried = true; break; }
                    }
                    if (anyBuried) buriedTiers++;
                }

                Handles.color = count == 0 ? VoidColor
                    : count == 1 ? SingleLayerColor
                    : (anyBuried ? MultiLayerColor : RealTierColor);

                // **每个面各画一个六边形**：几层就叠几个，层间距直接看得见（旧版只画最高面，
                // 中间层只能靠竖线猜）。平面模式（网格画在基准Y平面）下所有面会重合成一个，那里只画一个。
                int faceCount = drawGridFlat ? 1 : Mathf.Max(1, count);
                for (int s = 0; s < faceCount; s++)
                {
                    float faceY = (drawGridFlat || count == 0) ? baseY : output.GetSlotWorldY(r, c, s);
                    // **量级检查**：只查 NaN 是挡不住的（上一版就是栽在这里）
                    if (!IsDrawableValue(faceY, 1e5f) || (count > 0 && (faceY < yLo || faceY > yHi)))
                    {
                        if (badCells == 0) { badY = faceY; badR = r; badC = c; badCount = count; }
                        badCells++;
                        continue;
                    }

                    BuildHex(new Vector3(xz.x, faceY, xz.y), hexRadius);
                    Handles.DrawAAPolyLine(2f, hexPoints);

                    drawn++;
                    if (drawn >= cap) { full = true; break; }
                }
                if (full) break;

                // 层间竖线始终按真实面高画：平面模式下它就承担"这列有几层、跨多高"的信息
                if (showLayerLines && count >= 2)
                {
                    Handles.color = LayerLineColor;
                    Vector3 bottom = new Vector3(xz.x, output.GetSlotWorldY(r, c, 0), xz.y);
                    Vector3 top = new Vector3(xz.x, output.GetSlotWorldY(r, c, count - 1), xz.y);
                    Handles.DrawLine(bottom, top);
                }
            }
        }

        Vector3 labelAt = new Vector3(center.x, baseY + 1f, center.y);
        Handles.Label(labelAt, string.Format(
            " 烘焙结果：{0} 列 × {1} 行，K={2}｜绿=单面，橙=多层且有层被压住，青=多层但都站得住，灰=空洞｜抽稀 1/{3}，画了 {4} 个六边形（每列每个面各一个）",
            columns, rows, output.SlotCapacity, step, drawn));
        Handles.Label(labelAt + Vector3.up * 0.6f, string.Format(
            " （范围内空洞 {0} 个；多层里“有层被压住”的 {1} 个{2}{3}）", voidInRange, buriedTiers,
            showVoidColumns ? "" : "（空洞未画，所以看着有洞——不是格子变小）",
            full ? "；已达 gizmo 上限，把步长调大" : ""));
        if (badCells > 0)
        {
            Handles.Label(labelAt + Vector3.up * 1.2f, string.Format(
                " ⚠ 跳过 {0} 个坏面（首个：行={1} 列={2} 面数={3} 面 y={4}）—— 资产可能是坏的，请重烘",
                badCells, badR, badC, badCount, badY));
            ReportBadAssetOnce(string.Format(
                "{0} 个格的面高越界。首个坏格：行={1} 列={2} 面数={3} 最高面 y={4}（合理区间 [{5:F2}, {6:F2}]）\n  资产：{7}",
                badCells, badR, badC, badCount, badY, yLo, yHi, AssetShapeReport()));
        }
        else
        {
            reportedBadAsset = false;   // 恢复正常，下次坏了再报
        }
    }

    /// <summary>同一次"坏资产"只打一条日志，免得每个 repaint 都刷。</summary>
    void ReportBadAssetOnce(string message)
    {
        if (reportedBadAsset) return;
        reportedBadAsset = true;
        if (enableLogs) Debug.LogWarning("[高度场烘焙] 绘制被拦下（gizmo 不会刷屏了，原因在这里）：\n  " + message);
    }

    /// <summary>
    /// 喂给 <c>Handles</c> 之前的值检查。**只查 NaN/Infinity 是不够的** ——
    /// 上一版就是这么写的，结果 <c>-15388176384</c> 这种"有限但荒谬"的值照样穿过去，
    /// 继续刷 "Screen position out of view frustum"。所以必须带上量级上限。
    /// </summary>
    static bool IsDrawableValue(float v, float limit)
    {
        return !float.IsNaN(v) && !float.IsInfinity(v) && Mathf.Abs(v) <= limit;
    }

    /// <summary>资产的形状字段一行摘要（坏值时打日志用，一眼看出是哪个字段烂了）。</summary>
    string AssetShapeReport()
    {
        if (output == null) return "（无资产）";
        return string.Format(
            "slotCapacity={0} cellSpacing={1} origin=({2}, {3}) columnsPerRow={4} rowCount={5} " +
            "heightStep={6} heightOriginY={7} payload={8}B 期望={9}B bakedAt={10}",
            output.SlotCapacity, output.CellSpacing, output.PlayableOriginXZ.x, output.PlayableOriginXZ.y,
            output.ColumnsPerRow, output.RowCount, output.HeightStep, output.HeightOriginY,
            output.Payload.Length, SceneNavData.PayloadLength(output.ColumnsPerRow, output.RowCount, output.SlotCapacity),
            output.BakedAtUtc);
    }

    /// <summary>
    /// 资产的形状字段是否"像样"。任何一项荒谬（含量级）就不画 —— 硬画只会刷屏，
    /// 而刷屏的日志会把真正有用的报错冲掉。
    /// </summary>
    bool AssetShapeDrawable(out string why)
    {
        if (output == null) { why = "未指定输出资产"; return false; }
        if (!IsDrawableValue(output.CellSpacing, 1000f) || output.CellSpacing <= 0f)
        { why = "cellSpacing = " + output.CellSpacing; return false; }
        if (!IsDrawableValue(output.CellCircumRadius, 1000f) || output.CellCircumRadius <= 0f)
        { why = "CellCircumRadius = " + output.CellCircumRadius; return false; }
        if (!IsDrawableValue(output.PlayableOriginXZ.x, 1e5f) || !IsDrawableValue(output.PlayableOriginXZ.y, 1e5f))
        { why = "origin = (" + output.PlayableOriginXZ.x + ", " + output.PlayableOriginXZ.y + ")"; return false; }
        if (!IsDrawableValue(output.HeightStep, 10f) || output.HeightStep <= 0f)
        { why = "heightStep = " + output.HeightStep; return false; }
        if (!IsDrawableValue(output.HeightOriginY, 1e5f))
        { why = "heightOriginY = " + output.HeightOriginY; return false; }
        if (output.PlayableRows <= 0 || output.PlayableColumns <= 0)
        { why = string.Format("网格为空（{0} 列 × {1} 行）", output.PlayableColumns, output.PlayableRows); return false; }
        why = null;
        return true;
    }
    bool IsStandable(int row, int column, int slot)
    {
        int ceil = output.GetCeilYFixed(row, column, slot);
        if (ceil >= SceneNavData.CeilSentinel) return true;
        return output.FixedToWorldY(ceil) - output.GetSlotWorldY(row, column, slot) >= probeBodyHeight;
    }

    static bool IsFinite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }

    /// <summary>把六边形 6 个角点写进复用数组（首尾重合，便于一次画折线）。</summary>
    void BuildHex(Vector3 center, float circumRadius)
    {
        for (int i = 0; i < 6; i++)
        {
            float angle = Mathf.Deg2Rad * (90f + 60f * i);
            hexPoints[i] = center + new Vector3(Mathf.Cos(angle) * circumRadius, 0f, Mathf.Sin(angle) * circumRadius);
        }
        hexPoints[6] = hexPoints[0];
    }

    #endregion
}
