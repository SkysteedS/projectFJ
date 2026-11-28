using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Light Probe 批量布点（Editor 工具，位于 Editor 目录，不参与运行时构建）。
///
/// 口径：
/// - 以 origin（Transform）的位置作为矩形中心与底层高度；单层在水平面（世界 XZ）上按 spacing 网格铺点；
/// - 层数 layerCount × 层高 layerHeight 自底层向上叠加；各层采样点水平坐标完全一致（同一列共享 XZ）；
/// - 整列判定：底层采样点向上抬高 rayOriginOffset 后向下射线，命中 hitLayers 才保留该列（含其所有层），
///   未命中的列整体不写入；
/// - 写入即覆盖：每次生成都会把目标 Light Probe Group 的旧探针整体替换（不叠加、不重复堆积）；
/// - 坐标空间：工具的输入/预览/绘制一律用【世界坐标】；写入时会自动换算成
///   【目标组件 Transform 的局部坐标】——因为 LightProbeGroup.probePositions 存的就是局部坐标；
/// - Scene 视图 gizmo：各层矩形、理想网格点（灰）、实际保留点（黄）、底层射线（命中绿 / 未命中红）、中心统计。
///
/// 注意：本工具只写探针位置。探针数据需经 Lighting 窗口 → Generate Lighting 烘焙后才对动态物生效。
/// 菜单：Tools/场景/Light Probe 批量布点
/// </summary>
public class LightProbeGridGenerator : EditorWindow
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本窗口的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    // ── 硬性保护常量：防止极端参数把编辑器拖死（gizmo 与预览都必须有界） ──
    const float MinSpacing = 0.05f;        // 采样间距下限（m）：低于此值按此值算，避免除零/爆点
    const int MaxSamplesPerAxis = 1024;    // 单层单轴采样点上限
    const int MaxColumns = 200000;         // 网格列数上限：超过则拒绝预览/生成（gizmo 也不再画点）
    const int MaxPreviewProbes = 200000;   // 预览探针数上限（列数 × 层数的上界）

    // ── 目标与基准 ──
    [SerializeField] LightProbeGroup probeGroup;
    [SerializeField] Transform origin;
    [Tooltip("底层向下射线的命中层：只有命中这些层的列才会写入探针")]
    [SerializeField] LayerMask hitLayers = ~0;

    // ── 采样参数 ──
    [Tooltip("单层矩形宽度（世界 X，单位 m）")]
    [SerializeField] float sizeX = 100f;
    [Tooltip("单层矩形长度（世界 Z，单位 m）")]
    [SerializeField] float sizeZ = 100f;
    [Tooltip("采样点间距（水平，单位 m）")]
    [SerializeField] float spacing = 8f;
    [Tooltip("层数（含底层）")]
    [SerializeField] int layerCount = 2;
    [Tooltip("层高间距（单位 m，自底层向上叠加）")]
    [SerializeField] float layerHeight = 8f;

    // ── 射线参数 ──
    [Tooltip("射线起点相对底层采样点上抬的距离（单位 m）。贴地采样点直接起射容易打不中地面，故默认抬高 0.5m")]
    [SerializeField] float rayOriginOffset = 0.5f;
    [Tooltip("自射线起点向下的最大探测距离（单位 m）")]
    [SerializeField] float rayMaxDistance = 5f;

    // ── 可视化与保护 ──
    [SerializeField] bool showGizmos = true;
    [Tooltip("绘制参数理想网格（灰点）：它包含被射线剔除的列，只是“参数范围”，不代表实际探针（默认关闭以免误读）")]
    [SerializeField] bool showIdealGrid = false;
    [Tooltip("绘制组件里【实际存在】的探针（品红点）：这才是写进去的数据，应与 Unity 的探针/四面体网吻合")]
    [SerializeField] bool showExistingProbes = true;
    [Tooltip("探针数量上限：超过则拒绝生成（防止误参数一次写出几十万个点）")]
    [SerializeField] int maxProbeCount = 20000;
    [Tooltip("gizmo 最多绘制的点数（超出按步长抽稀，避免 Scene 视图卡顿）")]
    [SerializeField] int gizmoPointLimit = 3000;
    [Tooltip("写入时同步打开 Light Probe Group 的 Dering 开关")]
    [SerializeField] bool enableDering = true;
    [Tooltip("生成后自动重建四面体：否则 Scene 视图里显示的探针剖分网仍是上一次的旧数据，会与本次点云对不上")]
    [SerializeField] bool rebuildTetrahedralize = true;

    // ── 预览缓存（不序列化） ──
    readonly List<Vector3> columnBottoms = new List<Vector3>();   // 每列的底层采样点（世界坐标）
    readonly List<bool> columnHits = new List<bool>();            // 每列底层射线是否命中
    readonly List<Vector3> previewPoints = new List<Vector3>();    // 实际将写入的探针
    // 不序列化：脚本重编译（域重载）后缓存列表会被清空，故必须回到“过期”状态
    bool previewStale = true;                                      // 参数变更后为 true（提示重新预览）
    Vector3[] existingProbes = new Vector3[0];                     // 组件里【实际】的探针（真值）
    LightProbeGroup existingProbesSource;                          // 上面这份缓存的来源组件

    /// <summary>打开窗口。</summary>
    [MenuItem("CustomTool/Scene/Light Probe 批量布点", priority = 300)]
    static void Open()
    {
        LightProbeGridGenerator window = GetWindow<LightProbeGridGenerator>("Light Probe 布点");
        window.minSize = new Vector2(440f, 600f);
    }

    void OnEnable() { SceneView.duringSceneGui += OnSceneGui; }
    void OnDisable() { SceneView.duringSceneGui -= OnSceneGui; }

    // ────────────────────────────── 参数推导 ──────────────────────────────

    /// <summary>实际参与计算的间距（受 MinSpacing 下限保护，避免除零/爆炸）。</summary>
    float SpacingSafe { get { return Mathf.Max(spacing, MinSpacing); } }

    /// <summary>单层 X 方向采样点数（以间距铺满并以中心对齐；受单轴上限制约）。</summary>
    int CountX
    {
        get { return Mathf.Clamp(Mathf.FloorToInt(Mathf.Max(sizeX, 0f) / SpacingSafe) + 1, 1, MaxSamplesPerAxis); }
    }

    /// <summary>单层 Z 方向采样点数（以间距铺满并以中心对齐；受单轴上限制约）。</summary>
    int CountZ
    {
        get { return Mathf.Clamp(Mathf.FloorToInt(Mathf.Max(sizeZ, 0f) / SpacingSafe) + 1, 1, MaxSamplesPerAxis); }
    }

    /// <summary>实际外沿尺寸（按采样点数与间距折算，可能略小于设定长宽）。</summary>
    float EffectiveSizeX { get { return (CountX - 1) * SpacingSafe; } }
    /// <summary>实际外沿尺寸（按采样点数与间距折算，可能略小于设定长宽）。</summary>
    float EffectiveSizeZ { get { return (CountZ - 1) * SpacingSafe; } }

    // ── 层名缓存（MaskField 的显示名，数组下标 = 层号，故长度固定 32） ──
    static string[] layerNameCache;

    /// <summary>32 个层的显示名（下标即层号）。本版 EditorGUILayout 没有 LayerMaskField，用 MaskField + 层名表替代。</summary>
    static string[] LayerNames
    {
        get
        {
            if (layerNameCache == null)
            {
                layerNameCache = new string[32];
                for (int i = 0; i < layerNameCache.Length; i++)
                {
                    string name = LayerMask.LayerToName(i);
                    layerNameCache[i] = string.IsNullOrEmpty(name) ? "Layer " + i : name;
                }
            }
            return layerNameCache;
        }
    }

    /// <summary>参数校验：返回错误说明；通过时返回 null。</summary>
    string ValidateInputs()
    {
        if (probeGroup == null) return "请指定目标 Light Probe Group。";
        if (EditorUtility.IsPersistent(probeGroup)) return "目标必须是【场景中】的对象，不能是预制体/资产上的组件。";
        if (origin == null) return "请指定基准 Transform（矩形中心与底层高度）。";
        if (sizeX < 0f || sizeZ < 0f) return "单层长宽不能为负。";
        if (spacing < MinSpacing) return string.Format("采样点间距至少为 {0} m（当前 {1}）。", MinSpacing, spacing);
        if (layerCount < 1) return "层数至少为 1。";
        if (layerHeight < 0f) return "层高间距不能为负。";
        if (rayOriginOffset < 0f) return "射线起点上抬距离不能为负。";
        if (rayMaxDistance < 0f) return "向下探测距离不能为负。";
        long columns = (long)CountX * CountZ;
        if (columns > MaxColumns)
            return string.Format("网格列数 {0}×{1} = {2} 超过上限 {3}：请加大间距或缩小单层长宽。",
                CountX, CountZ, columns, MaxColumns);
        if (columns * layerCount > MaxPreviewProbes)
            return string.Format("预计探针上限 {0}（列 {1} × 层 {2}）超过上限 {3}：请加大间距、缩小范围或减少层数。",
                columns * layerCount, columns, layerCount, MaxPreviewProbes);
        return null;
    }

    // ────────────────────────────── 预览 ──────────────────────────────

    /// <summary>重建预览：铺网格列 → 逐列向下射线 → 生成实际探针列表。</summary>
    void RebuildPreview()
    {
        columnBottoms.Clear();
        columnHits.Clear();
        previewPoints.Clear();
        previewStale = false;

        if (ValidateInputs() != null) return;

        int countX = CountX;
        int countZ = CountZ;
        int total = countX * countZ;
        int processed = 0;
        Vector3 center = origin.position;
        int layersPerColumn = layerCount;
        bool cancelled = false;

        for (int ix = 0; ix < countX && !cancelled; ix++)
        {
            float x = center.x + (ix - (countX - 1) * 0.5f) * SpacingSafe;
            for (int iz = 0; iz < countZ; iz++)
            {
                float z = center.z + (iz - (countZ - 1) * 0.5f) * SpacingSafe;
                Vector3 bottom = new Vector3(x, center.y, z);
                Vector3 rayOrigin = bottom + Vector3.up * rayOriginOffset;

                bool hit = Physics.Raycast(rayOrigin, Vector3.down, rayOriginOffset + rayMaxDistance,
                    hitLayers, QueryTriggerInteraction.Ignore);

                columnBottoms.Add(bottom);
                columnHits.Add(hit);

                // 命中 → 整列（所有层）写入；未命中 → 整列丢弃
                if (hit)
                {
                    for (int iy = 0; iy < layersPerColumn; iy++)
                        previewPoints.Add(bottom + Vector3.up * (iy * layerHeight));
                }

                processed++;
                if (total >= 2048 && (processed & 0x1FF) == 0)
                {
                    bool cancel = EditorUtility.DisplayCancelableProgressBar(
                        "Light Probe 布点", "底层射线探测…", processed / (float)total);
                    if (cancel)
                    {
                        cancelled = true;
                        break;
                    }
                }
            }
        }

        if (total >= 2048)
            EditorUtility.ClearProgressBar();

        if (cancelled)
        {
            columnBottoms.Clear();
            columnHits.Clear();
            previewPoints.Clear();
            if (enableLogs) Debug.LogWarning("[LightProbeGridGenerator] 预览已取消，未改动任何探针。");
        }
    }

    // ────────────────────────────── 写入 ──────────────────────────────

    /// <summary>
    /// 读取目标组件里当前的探针（真值），并换算到【世界坐标】。
    /// 注意：LightProbeGroup.probePositions（序列化为 m_SourcePositions）存的是【相对该组件 Transform 的局部坐标】，
    /// 直接当世界坐标用会让整片探针偏移组件的位置（含旋转/缩放），这是本工具早期版本的错误。
    /// </summary>
    Vector3[] GetActualProbesWorld()
    {
        if (probeGroup == null || EditorUtility.IsPersistent(probeGroup)) return new Vector3[0];
        Vector3[] localPositions = probeGroup.probePositions;
        if (localPositions == null || localPositions.Length == 0) return new Vector3[0];

        Transform groupTransform = probeGroup.transform;
        Vector3[] worldPositions = new Vector3[localPositions.Length];
        for (int i = 0; i < localPositions.Length; i++)
            worldPositions[i] = groupTransform.TransformPoint(localPositions[i]);
        return worldPositions;
    }

    /// <summary>刷新“组件现有探针”缓存（换目标组件、生成、清空后调用）。</summary>
    void RefreshExistingProbes()
    {
        existingProbesSource = probeGroup;
        existingProbes = GetActualProbesWorld();
    }

    /// <summary>把世界坐标量化到 1cm 后打包成 key（顺序无关的点集比较用；支持 ±10485 m 范围）。</summary>
    static long PackKey(Vector3 p)
    {
        long qx = (long)Mathf.Round(p.x * 100f) + (1 << 20);
        long qy = (long)Mathf.Round(p.y * 100f) + (1 << 20);
        long qz = (long)Mathf.Round(p.z * 100f) + (1 << 20);
        return (qx << 42) | (qy << 21) | qz;
    }

    /// <summary>
    /// 对照“本次预览结果”与“组件里实际的探针”：数量 + 逐点差异（1cm 量化、顺序无关）。
    /// 用于回答“我看到的和生成出来的是不是同一批点”——不一致时打印前几处差异坐标。
    /// </summary>
    bool ComparePreviewWithActual(bool logResult)
    {
        Vector3[] actual = GetActualProbesWorld();

        HashSet<long> actualKeys = new HashSet<long>();
        for (int i = 0; i < actual.Length; i++) actualKeys.Add(PackKey(actual[i]));
        HashSet<long> previewKeys = new HashSet<long>();
        for (int i = 0; i < previewPoints.Count; i++) previewKeys.Add(PackKey(previewPoints[i]));

        int previewOnly = 0;   // 预览有、组件里没有
        int actualOnly = 0;    // 组件里有、预览没有
        List<Vector3> previewOnlySamples = new List<Vector3>();
        List<Vector3> actualOnlySamples = new List<Vector3>();

        for (int i = 0; i < previewPoints.Count; i++)
        {
            if (actualKeys.Contains(PackKey(previewPoints[i]))) continue;
            previewOnly++;
            if (previewOnlySamples.Count < 5) previewOnlySamples.Add(previewPoints[i]);
        }
        for (int i = 0; i < actual.Length; i++)
        {
            if (previewKeys.Contains(PackKey(actual[i]))) continue;
            actualOnly++;
            if (actualOnlySamples.Count < 5) actualOnlySamples.Add(actual[i]);
        }

        bool identical = previewOnly == 0 && actualOnly == 0 && previewPoints.Count == actual.Length;
        if (logResult)
        {
            string summary = string.Format(
                "[LightProbeGridGenerator] 对照（预览 vs 组件实际）：预览 {0} 个 / 实际 {1} 个；预览有而组件缺 {2} 个；组件有而预览无 {3} 个。{4}",
                previewPoints.Count, actual.Length, previewOnly, actualOnly,
                identical ? "→ 完全一致。" : "→ 不一致，见下方坐标。");
            if (identical) if (enableLogs) Debug.Log(summary);
            else if (enableLogs) Debug.LogWarning(summary);
            for (int i = 0; i < previewOnlySamples.Count; i++)
                if (enableLogs) Debug.LogWarning("  · 预览有、组件缺：" + previewOnlySamples[i].ToString("F3"));
            for (int i = 0; i < actualOnlySamples.Count; i++)
                if (enableLogs) Debug.LogWarning("  · 组件有、预览无：" + actualOnlySamples[i].ToString("F3"));
        }
        return identical;
    }

    /// <summary>按当前预览结果覆盖写入目标组件的探针（会先整体替换旧探针）。</summary>
    void Generate()
    {
        string error = ValidateInputs();
        if (error != null)
        {
            ShowNotification(new GUIContent(error));
            return;
        }

        RebuildPreview();   // 生成前强制重算，避免写入过期预览

        if (previewPoints.Count == 0)
        {
            ShowNotification(new GUIContent("没有可写入的探针（是否所有列都被剔除？）"));
            return;
        }

        if (previewPoints.Count > maxProbeCount)
        {
            EditorUtility.DisplayDialog("探针数量超限",
                string.Format("本次将写入 {0} 个探针，超过上限 {1}。\n请加大采样间距、减少层数，或提高上限。",
                    previewPoints.Count, maxProbeCount), "好");
            return;
        }

        int keptColumns = 0;
        for (int i = 0; i < columnHits.Count; i++)
            if (columnHits[i]) keptColumns++;

        Undo.RecordObject(probeGroup, "生成 Light Probe 网格");
        if (enableDering) probeGroup.dering = true;
        // 世界坐标 → 组件局部坐标（probePositions 是局部坐标！），再整体赋值 = 覆盖（旧探针一次性替换，不叠加）
        Transform groupTransform = probeGroup.transform;
        Vector3[] localPoints = new Vector3[previewPoints.Count];
        for (int i = 0; i < previewPoints.Count; i++)
            localPoints[i] = groupTransform.InverseTransformPoint(previewPoints[i]);
        probeGroup.probePositions = localPoints;
        EditorUtility.SetDirty(probeGroup);
        SceneView.RepaintAll();

        // 只改 probePositions 不会立即重算四面体：Scene 视图里的剖分网会停留在旧数据上
        if (rebuildTetrahedralize) Retetrahedralize();

        // 写回读一遍并逐点对照：确认“生成出来的”就是“预览里看到的”
        RefreshExistingProbes();
        ComparePreviewWithActual(true);

        if (enableLogs) Debug.Log(string.Format(
            "[LightProbeGridGenerator] 已覆盖写入 {0} 个探针：网格 {1}×{2} 列、层数 {3}、保留列 {4}、剔除列 {5}。\n" +
            "已按目标组件“{6}”（世界位置 {7}）做世界→局部换算；接下来需要烘焙（Lighting 窗口 → Generate Lighting）才会对动态物生效。",
            previewPoints.Count, CountX, CountZ, layerCount, keptColumns, columnBottoms.Count - keptColumns,
            groupTransform.name, groupTransform.position.ToString("F3")));
    }

    /// <summary>清空目标组件的全部探针（可撤销）。</summary>
    void ClearProbes()
    {
        if (probeGroup == null) return;
        if (EditorUtility.IsPersistent(probeGroup)) return;

        Undo.RecordObject(probeGroup, "清空 Light Probe");
        probeGroup.probePositions = new Vector3[0];
        EditorUtility.SetDirty(probeGroup);
        SceneView.RepaintAll();
        RefreshExistingProbes();
        previewPoints.Clear();
        columnBottoms.Clear();
        columnHits.Clear();
    }

    /// <summary>可选：手动重建四面体（让编辑器内的动态物立即用上新探针）。失败可忽略，烘焙时会自动重建。</summary>
    void Retetrahedralize()
    {
        try
        {
            LightProbes.Tetrahedralize();
            if (enableLogs) Debug.Log("[LightProbeGridGenerator] 已请求重建 Light Probe 四面体。");
        }
        catch (System.Exception e)
        {
            if (enableLogs) Debug.LogWarning("[LightProbeGridGenerator] 重建四面体失败（可忽略，烘焙时会自动重建）：" + e.Message);
        }
    }

    // ────────────────────────────── 窗口 UI ──────────────────────────────

    void OnGUI()
    {
        if (probeGroup != existingProbesSource) RefreshExistingProbes();   // 换了目标组件：重读真值

        EditorGUILayout.LabelField("Light Probe 批量布点（只写探针位置）", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "生成会用本次结果【覆盖】目标组件里的全部旧探针。\n" +
            "探针数据需烘焙（Lighting → Generate Lighting）后才会被动态物使用。",
            MessageType.Info);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("目标与基准", EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            probeGroup = (LightProbeGroup)EditorGUILayout.ObjectField(
                "Light Probe Group", probeGroup, typeof(LightProbeGroup), true);
            if (GUILayout.Button("取选中", GUILayout.Width(64f)))
                probeGroup = Selection.activeGameObject != null
                    ? Selection.activeGameObject.GetComponentInParent<LightProbeGroup>()
                    : null;
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            origin = (Transform)EditorGUILayout.ObjectField(
                "基准 Transform", origin, typeof(Transform), true);
            if (GUILayout.Button("取选中", GUILayout.Width(64f)))
                origin = Selection.activeTransform;
        }
        if (probeGroup != null && !EditorUtility.IsPersistent(probeGroup))
            EditorGUILayout.LabelField(string.Format("　目标组件世界位置：{0}（写入时自动做世界→局部换算）",
                probeGroup.transform.position.ToString("F3")));

        EditorGUI.BeginChangeCheck();

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("采样参数", EditorStyles.boldLabel);
        int hitLayerMask = EditorGUILayout.MaskField("命中层（Layers）", hitLayers.value, LayerNames);
        hitLayers = hitLayerMask;
        // 用 Delayed* 字段：输入过程中不再逐字符生效，避免"100 → 1 → 100"这类中间值瞬间把网格放大
        sizeX = Mathf.Max(0f, EditorGUILayout.DelayedFloatField("单层宽度 X（m）", sizeX));
        sizeZ = Mathf.Max(0f, EditorGUILayout.DelayedFloatField("单层长度 Z（m）", sizeZ));
        spacing = Mathf.Max(MinSpacing, EditorGUILayout.DelayedFloatField("采样点间距（m）", spacing));
        layerCount = EditorGUILayout.IntSlider("层数", layerCount, 1, 16);
        layerHeight = Mathf.Max(0f, EditorGUILayout.DelayedFloatField("层高间距（m）", layerHeight));

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("底层射线（列判定）", EditorStyles.boldLabel);
        rayOriginOffset = Mathf.Max(0f, EditorGUILayout.DelayedFloatField("起点上抬（m）", rayOriginOffset));
        rayMaxDistance = Mathf.Max(0f, EditorGUILayout.DelayedFloatField("向下探测距离（m）", rayMaxDistance));

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("可视化与保护", EditorStyles.boldLabel);
        showGizmos = EditorGUILayout.Toggle("Scene 视图 Gizmo", showGizmos);
        using (new EditorGUI.DisabledScope(!showGizmos))
        {
            showIdealGrid = EditorGUILayout.Toggle("　绘制参数理想网格（灰）", showIdealGrid);
            showExistingProbes = EditorGUILayout.Toggle("　绘制组件现有探针（品红）", showExistingProbes);
        }
        enableDering = EditorGUILayout.Toggle("写入时开启 Dering", enableDering);
        rebuildTetrahedralize = EditorGUILayout.Toggle("生成后重建四面体", rebuildTetrahedralize);
        maxProbeCount = Mathf.Clamp(EditorGUILayout.IntField("探针数量上限", maxProbeCount), 1, MaxPreviewProbes);
        gizmoPointLimit = Mathf.Clamp(EditorGUILayout.IntField("Gizmo 点数上限", gizmoPointLimit), 32, 20000);

        if (EditorGUI.EndChangeCheck())
            previewStale = true;

        // ── 统计 ──
        int kept = 0;
        for (int i = 0; i < columnHits.Count; i++)
            if (columnHits[i]) kept++;
        int idealProbes = CountX * CountZ * layerCount;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("统计", EditorStyles.boldLabel);
        EditorGUILayout.LabelField(string.Format(
            "网格：{0} × {1} 列（有效外沿 {2:F1} × {3:F1} m）", CountX, CountZ, EffectiveSizeX, EffectiveSizeZ));
        EditorGUILayout.LabelField(string.Format(
            "层：{0} 层，层高 {1:F1} m（最高层 y 偏移 {2:F1} m）", layerCount, layerHeight, (layerCount - 1) * layerHeight));
        EditorGUILayout.LabelField(string.Format(
            "列：保留 {0} / 剔除 {1}（共 {2}）", kept, columnBottoms.Count - kept, columnBottoms.Count));
        EditorGUILayout.LabelField(string.Format(
            "探针：预览 {0} 个（理想上限 {1} 个）{2}",
            previewPoints.Count, idealProbes, previewStale ? "  ← 参数已改，请刷新预览" : ""));
        EditorGUILayout.LabelField(string.Format(
            "组件现有探针（真值）：{0} 个 —— 品红点，应与 Unity 的探针/四面体网吻合", existingProbes.Length));

        // ── 按钮 ──
        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("刷新预览（射线探测）", GUILayout.Height(26f)))
                RebuildPreview();

            string error = ValidateInputs();
            using (new EditorGUI.DisabledScope(error != null))
                if (GUILayout.Button("生成（覆盖旧探针）", GUILayout.Height(26f)))
                    Generate();
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            using (new EditorGUI.DisabledScope(probeGroup == null || EditorUtility.IsPersistent(probeGroup)))
            {
                if (GUILayout.Button("清空该组探针"))
                    ClearProbes();
            }
            if (GUILayout.Button("重建四面体（可选）"))
                Retetrahedralize();
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("对照检查（预览 vs 组件，打印到 Console）"))
            {
                RefreshExistingProbes();
                ComparePreviewWithActual(true);
            }
            if (GUILayout.Button("读取组件探针（刷新真值）"))
                RefreshExistingProbes();
        }

        // ── 提示 ──
        string inputError = ValidateInputs();
        if (inputError != null)
            EditorGUILayout.HelpBox(inputError, MessageType.Warning);
        else if (previewPoints.Count > maxProbeCount)
            EditorGUILayout.HelpBox(string.Format(
                "探针数 {0} 超过上限 {1}：请加大间距、减少层数，或提高上限。",
                previewPoints.Count, maxProbeCount), MessageType.Error);

        EditorGUILayout.Space();
        EditorGUILayout.HelpBox(
            "列判定只看“底层采样点正下方有没有命中层”。\n" +
            "· 未命中的列【不会写入任何探针】，那块区域也不会有探针/四面体——这是正常的。\n" +
            "· 灰点 = 参数理想网格（含被剔除的列，默认关闭）；黄点 = 本次预览要写入的点；品红点 = 组件里真实的点。\n" +
            "· 坐标空间：输入与预览都是世界坐标；写入组件的会是其局部坐标（`probePositions` 的语义）——工具已自动换算。\n" +
            "· 若某处地面高于基准高度（平台没延伸到地面、场地有高差），该列会被整体剔除——" +
            "此时把基准 Transform 抬到对应高度，或另建一组探针分区铺。",
            MessageType.None);
    }

    // ────────────────────────────── Scene 视图 Gizmo ──────────────────────────────

    static readonly Color LayerRectColor = new Color(0.2f, 0.85f, 1f, 0.9f);
    static readonly Color IdealPointColor = new Color(0.75f, 0.75f, 0.75f, 0.35f);
    static readonly Color KeptPointColor = new Color(1f, 0.9f, 0.25f, 0.95f);
    static readonly Color ExistingProbeColor = new Color(1f, 0.35f, 0.95f, 1f);   // 组件里真实存在的探针（品红）
    static readonly Color RayHitColor = new Color(0.3f, 1f, 0.4f, 0.9f);
    static readonly Color RayMissColor = new Color(1f, 0.3f, 0.3f, 0.9f);

    /// <summary>Scene 视图绘制：层矩形（实线）→ 理想网格点（灰）→ 保留点（黄）→ 底层射线（绿/红）→ 中心统计。</summary>
    void OnSceneGui(SceneView sceneView)
    {
        if (!showGizmos || origin == null) return;
        // 只在真正绘制时干活：鼠标移动/布局事件里重复计算是"拖参数时卡顿"的另一半原因
        if (Event.current.type != EventType.Repaint) return;

        Vector3 center = origin.position;
        Vector3 planeSize = new Vector3(Mathf.Max(sizeX, 0f), 0f, Mathf.Max(sizeZ, 0f));

        // 1) 各层矩形
        Handles.color = LayerRectColor;
        for (int iy = 0; iy < Mathf.Max(layerCount, 1); iy++)
            Handles.DrawWireCube(center + Vector3.up * (iy * layerHeight), planeSize);

        // 2) 层间竖向连线（只看中心一列，示意层高）
        if (layerCount > 1)
        {
            Handles.color = new Color(LayerRectColor.r, LayerRectColor.g, LayerRectColor.b, 0.5f);
            Handles.DrawLine(center, center + Vector3.up * ((layerCount - 1) * layerHeight));
        }

        // 3) 理想网格点（默认关闭；它含被剔除的列，只是“参数范围”，不代表探针）
        int countX = CountX;
        int countZ = CountZ;
        long idealCount = (long)countX * countZ;
        if (showIdealGrid && idealCount <= MaxColumns)
        {
            int idealStride = Mathf.Max(1, Mathf.CeilToInt(idealCount / (float)Mathf.Max(gizmoPointLimit, 1)));
            Handles.color = IdealPointColor;
            for (long index = 0; index < idealCount; index += idealStride)
            {
                int ix = (int)(index / countZ);
                int iz = (int)(index % countZ);
                float x = center.x + (ix - (countX - 1) * 0.5f) * SpacingSafe;
                float z = center.z + (iz - (countZ - 1) * 0.5f) * SpacingSafe;
                Vector3 p = new Vector3(x, center.y, z);
                Handles.DrawSolidDisc(p, Vector3.up, HandleUtility.GetHandleSize(p) * 0.02f);
            }
        }
        else if (showIdealGrid)
        {
            Handles.color = RayMissColor;
            Handles.Label(center + Vector3.up * (HandleUtility.GetHandleSize(center) * 0.9f),
                string.Format("网格列数 {0}×{1} 超过上限 {2}：已跳过采样点绘制", countX, countZ, MaxColumns));
        }

        // 4) 组件里【实际存在】的探针（真值）：这才是写进去的数据，应与 Unity 的探针/四面体网吻合
        if (showExistingProbes && existingProbes.Length > 0)
        {
            int existingStride = Mathf.Max(1, Mathf.CeilToInt(existingProbes.Length / (float)Mathf.Max(gizmoPointLimit, 1)));
            Handles.color = ExistingProbeColor;
            for (int i = 0; i < existingProbes.Length; i += existingStride)
            {
                Vector3 p = existingProbes[i];
                Handles.SphereHandleCap(0, p, Quaternion.identity,
                    HandleUtility.GetHandleSize(p) * 0.06f, EventType.Repaint);
            }
        }

        // 5) 本次预览要写入的探针（黄点）
        int pointStride = Mathf.Max(1, Mathf.CeilToInt(previewPoints.Count / (float)Mathf.Max(gizmoPointLimit, 1)));
        Handles.color = KeptPointColor;
        for (int i = 0; i < previewPoints.Count; i += pointStride)
        {
            Vector3 p = previewPoints[i];
            Handles.SphereHandleCap(0, p, Quaternion.identity,
                HandleUtility.GetHandleSize(p) * 0.045f, EventType.Repaint);
        }

        // 6) 底层射线：命中=绿（保留该列），未命中=红（整列剔除）
        int rayStride = Mathf.Max(1, Mathf.CeilToInt(columnBottoms.Count / (float)Mathf.Max(gizmoPointLimit, 1)));
        for (int i = 0; i < columnBottoms.Count; i += rayStride)
        {
            Vector3 bottom = columnBottoms[i];
            Vector3 rayOrigin = bottom + Vector3.up * rayOriginOffset;
            if (columnHits[i])
            {
                Handles.color = RayHitColor;
                Handles.DrawLine(rayOrigin, bottom);
            }
            else
            {
                Handles.color = RayMissColor;
                Handles.DrawLine(rayOrigin, rayOrigin + Vector3.down * rayMaxDistance);
            }
        }

        // 7) 基准点与统计/图例文字
        float handleSize = HandleUtility.GetHandleSize(center);
        Handles.color = Color.white;
        Handles.SphereHandleCap(0, center, Quaternion.identity, handleSize * 0.12f, EventType.Repaint);

        int keptColumns = 0;
        for (int i = 0; i < columnHits.Count; i++)
            if (columnHits[i]) keptColumns++;
        Handles.Label(center + Vector3.up * (handleSize * 0.4f) + sceneView.camera.transform.right * (handleSize * 0.4f),
            string.Format("探针 {0} / 列 保留 {1} 剔除 {2}{3}",
                previewPoints.Count, keptColumns, columnBottoms.Count - keptColumns,
                previewStale ? "（预览已过期）" : ""));
        Handles.Label(center + Vector3.up * (handleSize * 1.15f),
            string.Format("图例：品红=组件现有探针({0})  黄=本次预览({1})  灰=参数理想网格(默认关)  绿/红=底层射线(命中/未命中)",
                existingProbes.Length, previewPoints.Count));
    }
}
