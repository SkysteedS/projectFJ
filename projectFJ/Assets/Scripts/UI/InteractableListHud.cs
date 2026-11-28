using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 待交互物列表 HUD：读取 <see cref="InteractableAggregator"/> 的稳定聚合视图。
/// - 顺序：与聚合视图完全一致，第一行就是按 F 会交互的目标；
/// - 内容：逐行显示交互物宿主对象的名称；
/// - 按键：仅第一行左侧显示固定的 F 键图标；
/// - 显隐：列表为空时淡出，完全透明后隐藏；出现条目时淡入；
/// - 刷新：只在聚合器 <see cref="InteractableAggregator.Version"/> 变化时重建文本行。
/// 视觉参数在挂载本组件时由 Inspector 配置；本组件不修改聚合器或交互物状态。
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(InteractableAggregator))]
public sealed class InteractableListHud : MonoBehaviour
{
    #region 结构常量
    /// <summary>UI 层：运行时创建的 Canvas / Text / Image 统一放入该层。</summary>
    const int UiLayer = 5;

    /// <summary>列表 Canvas 的排序值：低于准星 HUD（100），避免遮挡瞄准中心。</summary>
    const int SortingOrder = 90;
    #endregion

    #region Inspector（位置 / 样式 / 淡入淡出）
    [Header("位置（屏幕右侧）")]
    [Tooltip("列表锚定在屏幕右侧垂直居中处；该值控制离右边界的像素距离与垂直偏移")]
    [SerializeField] Vector2 anchoredPosition = new Vector2(-48f, 0f);

    [Tooltip("列表宽度（Canvas 参考像素）")]
    [Min(1f)] [SerializeField] float listWidth = 320f;

    [Header("列表样式")]
    [Tooltip("单行高度（Canvas 参考像素）")]
    [Min(1f)] [SerializeField] float rowHeight = 30f;

    [Tooltip("行间距（Canvas 参考像素）")]
    [Min(0f)] [SerializeField] float rowSpacing = 4f;

    [Tooltip("交互物名称字号")]
    [Min(1f)] [SerializeField] float nameFontSize = 20f;

    [Tooltip("固定按键 F 的字号")]
    [Min(1f)] [SerializeField] float keyFontSize = 18f;

    [Tooltip("每行背景色")]
    [SerializeField] Color rowColor = new Color(0.04f, 0.05f, 0.06f, 0.58f);

    [Tooltip("交互物名称颜色")]
    [SerializeField] Color nameColor = new Color(1f, 1f, 1f, 0.96f);

    [Tooltip("F 键图标背景色")]
    [SerializeField] Color keyColor = new Color(0.92f, 0.92f, 0.92f, 0.96f);

    [Tooltip("F 键文字颜色")]
    [SerializeField] Color keyTextColor = new Color(0.05f, 0.05f, 0.05f, 1f);

    [Header("淡入淡出")]
    [Tooltip("从完全透明到完全显示所需时长（秒）")]
    [Min(0.01f)] [SerializeField] float fadeDuration = 0.18f;

    [Tooltip("Canvas 参考分辨率：UI 尺寸随屏幕等比缩放")]
    [SerializeField] Vector2 referenceResolution = new Vector2(1920f, 1080f);
    #endregion

    #region 运行期引用
    static Font cachedFont;                    // 内置字体缓存：所有运行时 Text 共用
    InteractableAggregator aggregator;         // 同对象上的聚合视图
    Canvas hudCanvas;                          // 独立 Overlay Canvas：不继承玩家 / 相机变换
    CanvasGroup canvasGroup;                   // 整组淡入淡出
    RectTransform listRect;                    // 纵向列表根
    readonly List<GameObject> rows = new List<GameObject>(8);
    int renderedVersion = int.MinValue;        // 当前行内容对应的聚合版本
    #endregion

    void Awake()
    {
        aggregator = GetComponent<InteractableAggregator>();
        BuildUi();
        canvasGroup.alpha = 0f;
    }

    void LateUpdate()
    {
        bool hasItems = aggregator != null && aggregator.isActiveAndEnabled && aggregator.Count > 0;

        // 空列表时保留最后一批行做淡出，不立即清空；等透明度归零后再回收。
        if (hasItems &&
            (renderedVersion != aggregator.Version || rows.Count != aggregator.Count))
        {
            RebuildRows();
        }

        float targetAlpha = hasItems ? 1f : 0f;
        canvasGroup.alpha = Mathf.MoveTowards(
            canvasGroup.alpha,
            targetAlpha,
            Time.unscaledDeltaTime / Mathf.Max(0.01f, fadeDuration));

        if (!hasItems && canvasGroup.alpha <= 0f && rows.Count > 0)
        {
            ClearRows();
            renderedVersion = int.MinValue;
        }
    }

    void OnDisable()
    {
        if (canvasGroup != null) canvasGroup.alpha = 0f;
        ClearRows();
        renderedVersion = int.MinValue;
    }

    void OnDestroy()
    {
        if (hudCanvas != null) Destroy(hudCanvas.gameObject);
    }

    /// <summary>创建全屏 Overlay Canvas、右侧列表根与布局组件。</summary>
    void BuildUi()
    {
        var canvasObject = new GameObject("Interactable List Canvas",
            typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        canvasObject.layer = UiLayer;
        canvasObject.transform.SetParent(null, false);

        hudCanvas = canvasObject.GetComponent<Canvas>();
        hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        hudCanvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = referenceResolution;
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var listObject = new GameObject("Interactable List",
            typeof(RectTransform), typeof(CanvasGroup), typeof(VerticalLayoutGroup),
            typeof(ContentSizeFitter));
        listObject.layer = UiLayer;

        listRect = listObject.GetComponent<RectTransform>();
        listRect.SetParent(canvasObject.transform, false);
        listRect.anchorMin = new Vector2(1f, 0.5f);
        listRect.anchorMax = new Vector2(1f, 0.5f);
        listRect.pivot = new Vector2(1f, 0.5f);
        listRect.anchoredPosition = anchoredPosition;
        listRect.sizeDelta = new Vector2(listWidth, 0f);

        canvasGroup = listObject.GetComponent<CanvasGroup>();
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;

        VerticalLayoutGroup layout = listObject.GetComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(0, 0, 0, 0);
        layout.spacing = rowSpacing;
        layout.childAlignment = TextAnchor.UpperRight;
        layout.childControlWidth = true;
        layout.childControlHeight = true;
        layout.childForceExpandWidth = true;
        layout.childForceExpandHeight = false;

        ContentSizeFitter fitter = listObject.GetComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    /// <summary>按聚合视图当前顺序重建全部行；只有 Version 变化时才调用。</summary>
    void RebuildRows()
    {
        ClearRows();

        IReadOnlyList<IInteractable> items = aggregator.Items;
        for (int i = 0; i < items.Count; i++)
            rows.Add(CreateRow(i, DisplayNameOf(items[i])));

        renderedVersion = aggregator.Version;
    }

    /// <summary>创建一行：所有行对齐；仅第一行左侧生成 F 键图标。</summary>
    GameObject CreateRow(int index, string displayName)
    {
        var rowObject = new GameObject($"Interactable Row {index}",
            typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup),
            typeof(LayoutElement));
        rowObject.layer = UiLayer;
        rowObject.transform.SetParent(listRect, false);

        Image background = rowObject.GetComponent<Image>();
        background.color = rowColor;
        background.raycastTarget = false;

        LayoutElement rowLayout = rowObject.GetComponent<LayoutElement>();
        rowLayout.minHeight = rowHeight;
        rowLayout.preferredHeight = rowHeight;
        rowLayout.flexibleWidth = 1f;

        HorizontalLayoutGroup horizontal = rowObject.GetComponent<HorizontalLayoutGroup>();
        horizontal.padding = new RectOffset(5, 10, 3, 3);
        horizontal.spacing = 8f;
        horizontal.childAlignment = TextAnchor.MiddleLeft;
        horizontal.childControlWidth = true;
        horizontal.childControlHeight = true;
        horizontal.childForceExpandWidth = false;
        horizontal.childForceExpandHeight = true;

        if (index == 0) CreateKeyIcon(rowObject.transform);
        else CreateLayoutSpacer(rowObject.transform);

        CreateNameLabel(rowObject.transform, displayName);
        return rowObject;
    }

    /// <summary>第一行左侧的固定 F 键图标。</summary>
    void CreateKeyIcon(Transform parent)
    {
        var iconObject = new GameObject("Key F",
            typeof(RectTransform), typeof(Image), typeof(LayoutElement));
        iconObject.layer = UiLayer;
        iconObject.transform.SetParent(parent, false);

        Image icon = iconObject.GetComponent<Image>();
        icon.color = keyColor;
        icon.raycastTarget = false;

        LayoutElement iconLayout = iconObject.GetComponent<LayoutElement>();
        iconLayout.minWidth = rowHeight;
        iconLayout.preferredWidth = rowHeight;
        iconLayout.flexibleWidth = 0f;

        var labelObject = new GameObject("F",
            typeof(RectTransform), typeof(Text));
        labelObject.layer = UiLayer;
        RectTransform labelRect = labelObject.GetComponent<RectTransform>();
        labelRect.SetParent(iconObject.transform, false);
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = Vector2.zero;
        labelRect.offsetMax = Vector2.zero;

        Text label = labelObject.GetComponent<Text>();
        label.font = ResolveFont();
        label.fontSize = Mathf.RoundToInt(keyFontSize);
        label.fontStyle = FontStyle.Bold;
        label.alignment = TextAnchor.MiddleCenter;
        label.color = keyTextColor;
        label.raycastTarget = false;
        label.text = "F";
    }

    /// <summary>非首行用空白占位保持名称列对齐。</summary>
    void CreateLayoutSpacer(Transform parent)
    {
        var spacerObject = new GameObject("Key Spacer",
            typeof(RectTransform), typeof(LayoutElement));
        spacerObject.layer = UiLayer;
        spacerObject.transform.SetParent(parent, false);

        LayoutElement spacer = spacerObject.GetComponent<LayoutElement>();
        spacer.minWidth = rowHeight;
        spacer.preferredWidth = rowHeight;
        spacer.flexibleWidth = 0f;
    }

    /// <summary>创建一行的名称文本，并保证占满图标右侧剩余宽度。</summary>
    void CreateNameLabel(Transform parent, string displayName)
    {
        var labelObject = new GameObject("Name",
            typeof(RectTransform), typeof(Text), typeof(LayoutElement), typeof(Outline));
        labelObject.layer = UiLayer;
        labelObject.transform.SetParent(parent, false);

        Text label = labelObject.GetComponent<Text>();
        label.font = ResolveFont();
        label.fontSize = Mathf.RoundToInt(nameFontSize);
        label.fontStyle = FontStyle.Normal;
        label.alignment = TextAnchor.MiddleLeft;
        label.color = nameColor;
        label.raycastTarget = false;
        label.horizontalOverflow = HorizontalWrapMode.Wrap;
        label.verticalOverflow = VerticalWrapMode.Truncate;
        label.text = displayName;

        Outline outline = labelObject.GetComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = new Vector2(1f, -1f);

        LayoutElement labelLayout = labelObject.GetComponent<LayoutElement>();
        labelLayout.minWidth = 0f;
        labelLayout.flexibleWidth = 1f;
    }

    static string DisplayNameOf(IInteractable item)
    {
        Transform itemTransform = item != null ? item.CachedTransform : null;
        return itemTransform != null ? itemTransform.name : "(已失效)";
    }

    static Font ResolveFont()
    {
        if (cachedFont != null) return cachedFont;

        cachedFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (cachedFont == null)
            cachedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return cachedFont;
    }

    void ClearRows()
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] == null) continue;
            rows[i].SetActive(false);   // Destroy 延迟到帧末：先停用避免重建时出现一帧旧行残留
            Destroy(rows[i]);
        }
        rows.Clear();
    }
}
