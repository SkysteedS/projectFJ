using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 玩家获得交互物后的左侧提示列表。
/// 相同编号在存活期间合并数量；每个条目独立计时并在超时后淡出。
/// 本组件只监听 <see cref="Interacter.ResourceGained"/>，不读取或修改交互物状态。
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(Interacter))]
public sealed class InteractablePickupHud : MonoBehaviour
{
    const int UiLayer = 5;
    const int SortingOrder = 85;

    [Header("位置（屏幕左侧）")]
    [SerializeField] private Vector2 anchoredPosition = new Vector2(40f, 0f);
    [Min(1f)] [SerializeField] private float listWidth = 300f;

    [Header("列表样式")]
    [Min(1f)] [SerializeField] private float rowHeight = 30f;
    [Min(0f)] [SerializeField] private float rowSpacing = 4f;
    [Min(1f)] [SerializeField] private float nameFontSize = 19f;
    [Min(1f)] [SerializeField] private float amountFontSize = 20f;
    [SerializeField] private Color rowColor =
        new Color(0.04f, 0.05f, 0.06f, 0.58f);
    [SerializeField] private Color nameColor =
        new Color(1f, 1f, 1f, 0.96f);
    [SerializeField] private Color amountColor =
        new Color(0.55f, 1f, 0.58f, 1f);

    [Header("显示时长")]
    [Min(0.1f)] [SerializeField] private float holdDuration = 2.5f;
    [Min(0.01f)] [SerializeField] private float fadeDuration = 0.45f;
    [Min(1)] [SerializeField] private int maxVisibleEntries = 8;

    [Tooltip("Canvas 参考分辨率：UI 尺寸随屏幕等比缩放")]
    [SerializeField] private Vector2 referenceResolution =
        new Vector2(1920f, 1080f);

    private sealed class GainRow
    {
        public string Id;
        public GameObject Root;
        public CanvasGroup Group;
        public Text AmountLabel;
        public float Amount;
        public float RemainingHold;
    }

    private static Font cachedFont;
    private Interacter interacter;
    private Canvas hudCanvas;
    private RectTransform listRect;
    private readonly List<GainRow> rows = new List<GainRow>(8);
    private readonly Dictionary<string, GainRow> rowById =
        new Dictionary<string, GainRow>(8);
    private bool subscribed;

    private void Awake()
    {
        interacter = GetComponent<Interacter>();
        BuildUi();
    }

    private void OnEnable()
    {
        if (subscribed || interacter == null) return;
        interacter.ResourceGained += OnResourceGained;
        subscribed = true;
    }

    private void OnDisable()
    {
        if (!subscribed || interacter == null) return;
        interacter.ResourceGained -= OnResourceGained;
        subscribed = false;
    }

    private void OnDestroy()
    {
        OnDisable();
        if (hudCanvas != null)
            Destroy(hudCanvas.gameObject);
    }

    private void LateUpdate()
    {
        float deltaTime = Time.unscaledDeltaTime;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            GainRow row = rows[i];
            if (row == null || row.Group == null)
            {
                RemoveRowAt(i);
                continue;
            }

            if (row.RemainingHold > 0f)
            {
                row.RemainingHold = Mathf.Max(
                    0f, row.RemainingHold - deltaTime);
                row.Group.alpha = 1f;
                continue;
            }

            row.Group.alpha = Mathf.MoveTowards(
                row.Group.alpha,
                0f,
                deltaTime / Mathf.Max(0.01f, fadeDuration));
            if (row.Group.alpha <= 0f)
                RemoveRowAt(i);
        }
    }

    private void OnResourceGained(string id, float amount)
    {
        if (string.IsNullOrEmpty(id) || amount <= 0f)
            return;

        if (rowById.TryGetValue(id, out GainRow row) &&
            row != null &&
            row.Group != null)
        {
            row.Amount += amount;
            row.RemainingHold = holdDuration;
            row.Group.alpha = 1f;
            row.AmountLabel.text = FormatAmount(row.Amount);
            return;
        }

        while (rows.Count >= Mathf.Max(1, maxVisibleEntries))
            RemoveRowAt(0);

        CreateRow(id, amount);
    }

    private void CreateRow(string id, float amount)
    {
        var rowObject = new GameObject(
            "Pickup Row",
            typeof(RectTransform),
            typeof(Image),
            typeof(CanvasGroup),
            typeof(HorizontalLayoutGroup),
            typeof(LayoutElement));
        rowObject.layer = UiLayer;
        rowObject.transform.SetParent(listRect, false);

        Image background = rowObject.GetComponent<Image>();
        background.color = rowColor;
        background.raycastTarget = false;

        CanvasGroup group = rowObject.GetComponent<CanvasGroup>();
        group.interactable = false;
        group.blocksRaycasts = false;

        LayoutElement layout = rowObject.GetComponent<LayoutElement>();
        layout.minHeight = rowHeight;
        layout.preferredHeight = rowHeight;
        layout.flexibleWidth = 1f;

        HorizontalLayoutGroup horizontal =
            rowObject.GetComponent<HorizontalLayoutGroup>();
        horizontal.padding = new RectOffset(10, 10, 3, 3);
        horizontal.spacing = 10f;
        horizontal.childAlignment = TextAnchor.MiddleLeft;
        horizontal.childControlWidth = true;
        horizontal.childControlHeight = true;
        horizontal.childForceExpandWidth = false;
        horizontal.childForceExpandHeight = true;

        Text nameLabel = CreateLabel(
            rowObject.transform,
            "Name",
            DisplayNameOf(id),
            nameFontSize,
            nameColor,
            TextAnchor.MiddleLeft,
            0f);
        LayoutElement nameLayout = nameLabel.GetComponent<LayoutElement>();
        nameLayout.flexibleWidth = 1f;

        Text amountLabel = CreateLabel(
            rowObject.transform,
            "Amount",
            FormatAmount(amount),
            amountFontSize,
            amountColor,
            TextAnchor.MiddleRight,
            68f);
        amountLabel.fontStyle = FontStyle.Bold;

        var row = new GainRow
        {
            Id = id,
            Root = rowObject,
            Group = group,
            AmountLabel = amountLabel,
            Amount = amount,
            RemainingHold = holdDuration,
        };
        rows.Add(row);
        rowById[id] = row;
    }

    private void RemoveRowAt(int index)
    {
        GainRow row = rows[index];
        rows.RemoveAt(index);
        if (row == null) return;

        if (!string.IsNullOrEmpty(row.Id))
            rowById.Remove(row.Id);
        if (row.Root != null)
        {
            row.Root.SetActive(false);
            Destroy(row.Root);
        }
    }

    private string DisplayNameOf(string id)
    {
        if (interacter != null &&
            interacter.Registry != null &&
            interacter.Registry.TryGetEntry(
                id, out InteractableRegistry.Entry entry) &&
            !string.IsNullOrWhiteSpace(entry.displayName))
            return entry.displayName;
        return id;
    }

    private static string FormatAmount(float amount)
    {
        float rounded = Mathf.Round(amount);
        return Mathf.Abs(amount - rounded) <= 0.001f
            ? "×" + Mathf.RoundToInt(amount)
            : "×" + amount.ToString("0.#");
    }

    private void BuildUi()
    {
        var canvasObject = new GameObject(
            "Interactable Pickup Canvas",
            typeof(RectTransform),
            typeof(Canvas),
            typeof(CanvasScaler));
        canvasObject.layer = UiLayer;
        canvasObject.transform.SetParent(null, false);

        hudCanvas = canvasObject.GetComponent<Canvas>();
        hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        hudCanvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = referenceResolution;
        scaler.screenMatchMode =
            CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var listObject = new GameObject(
            "Pickup Notification List",
            typeof(RectTransform),
            typeof(VerticalLayoutGroup),
            typeof(ContentSizeFitter));
        listObject.layer = UiLayer;
        listRect = listObject.GetComponent<RectTransform>();
        listRect.SetParent(canvasObject.transform, false);
        listRect.anchorMin = new Vector2(0f, 0.5f);
        listRect.anchorMax = new Vector2(0f, 0.5f);
        listRect.pivot = new Vector2(0f, 0.5f);
        listRect.anchoredPosition = anchoredPosition;
        listRect.sizeDelta = new Vector2(listWidth, 0f);

        VerticalLayoutGroup layout =
            listObject.GetComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(0, 0, 0, 0);
        layout.spacing = rowSpacing;
        layout.childAlignment = TextAnchor.MiddleLeft;
        layout.childControlWidth = true;
        layout.childControlHeight = true;
        layout.childForceExpandWidth = true;
        layout.childForceExpandHeight = false;

        ContentSizeFitter fitter =
            listObject.GetComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    private static Text CreateLabel(
        Transform parent,
        string name,
        string value,
        float fontSize,
        Color color,
        TextAnchor alignment,
        float preferredWidth)
    {
        var labelObject = new GameObject(
            name,
            typeof(RectTransform),
            typeof(Text),
            typeof(LayoutElement),
            typeof(Outline));
        labelObject.layer = UiLayer;
        labelObject.transform.SetParent(parent, false);

        Text label = labelObject.GetComponent<Text>();
        label.font = ResolveFont();
        label.fontSize = Mathf.RoundToInt(fontSize);
        label.fontStyle = FontStyle.Normal;
        label.alignment = alignment;
        label.color = color;
        label.raycastTarget = false;
        label.horizontalOverflow = HorizontalWrapMode.Wrap;
        label.verticalOverflow = VerticalWrapMode.Truncate;
        label.text = value;

        Outline outline = labelObject.GetComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = new Vector2(1f, -1f);

        LayoutElement layout = labelObject.GetComponent<LayoutElement>();
        layout.minWidth = 0f;
        layout.preferredWidth = preferredWidth;
        layout.flexibleWidth = preferredWidth <= 0f ? 1f : 0f;
        return label;
    }

    private static Font ResolveFont()
    {
        if (cachedFont != null) return cachedFont;
        cachedFont =
            Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (cachedFont == null)
            cachedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return cachedFont;
    }
}
