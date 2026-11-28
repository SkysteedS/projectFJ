using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 玩家能量条 HUD：屏幕中下方固定宽度进度条，白色边框、透明背景、淡蓝色填充。
/// 只读 PlayerData.Energy / TotalEnergy；TotalEnergy 为 0 时淡出。
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerEnergyHud : MonoBehaviour
{
    private const int UiLayer = 5;
    private const int SortingOrder = 91;

    [Header("数据来源")]
    [SerializeField] private PlayerData playerData;

    [Header("位置与尺寸")]
    [SerializeField] private Vector2 anchoredPosition = new Vector2(0f, 96f);
    [Min(1f)] [SerializeField] private float barWidth = 340f;
    [Min(1f)] [SerializeField] private float barHeight = 14f;
    [Min(0f)] [SerializeField] private float borderThickness = 2f;

    [Header("样式")]
    [SerializeField] private Color borderColor = Color.white;
    [SerializeField] private Color fillColor = new Color(0.55f, 0.78f, 1f, 0.9f);

    [Header("淡入淡出")]
    [Min(0.01f)] [SerializeField] private float fadeDuration = 0.18f;
    [SerializeField] private Vector2 referenceResolution = new Vector2(1920f, 1080f);

    private Canvas hudCanvas;
    private CanvasGroup canvasGroup;
    private RectTransform fillRect;
    private float shownFill = -1f;
    private bool warnedMissingPlayerData;

    private void Awake()
    {
        BuildUi();
    }

    private void LateUpdate()
    {
        if (playerData == null)
        {
            WarnMissingPlayerData();
            HideImmediately();
            return;
        }

        float total = playerData.TotalEnergy;
        bool hasEnergy = total > 0f;

        if (hasEnergy && !hudCanvas.gameObject.activeSelf)
            hudCanvas.gameObject.SetActive(true);

        float targetAlpha = hasEnergy ? 1f : 0f;
        canvasGroup.alpha = Mathf.MoveTowards(
            canvasGroup.alpha,
            targetAlpha,
            Time.unscaledDeltaTime / Mathf.Max(0.01f, fadeDuration));

        float fill = hasEnergy
            ? Mathf.Clamp01(playerData.Energy / total)
            : 0f;
        if (!Mathf.Approximately(fill, shownFill))
        {
            shownFill = fill;
            fillRect.anchorMax = new Vector2(fill, 1f);
        }

        if (!hasEnergy && canvasGroup.alpha <= 0f)
            hudCanvas.gameObject.SetActive(false);
    }

    private void OnDisable()
    {
        HideImmediately();
    }

    private void OnDestroy()
    {
        if (hudCanvas != null)
            Destroy(hudCanvas.gameObject);
    }

    private void BuildUi()
    {
        var canvasObject = new GameObject(
            "Player Energy Canvas",
            typeof(RectTransform),
            typeof(Canvas),
            typeof(CanvasScaler));
        canvasObject.layer = UiLayer;

        hudCanvas = canvasObject.GetComponent<Canvas>();
        hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        hudCanvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = referenceResolution;
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var barObject = new GameObject(
            "Player Energy Bar",
            typeof(RectTransform),
            typeof(CanvasGroup));
        barObject.layer = UiLayer;
        barObject.transform.SetParent(canvasObject.transform, false);

        RectTransform barRect = barObject.GetComponent<RectTransform>();
        barRect.anchorMin = new Vector2(0.5f, 0f);
        barRect.anchorMax = new Vector2(0.5f, 0f);
        barRect.pivot = new Vector2(0.5f, 0f);
        barRect.anchoredPosition = anchoredPosition;
        barRect.sizeDelta = new Vector2(barWidth, barHeight);

        canvasGroup = barObject.GetComponent<CanvasGroup>();
        canvasGroup.alpha = 0f;
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;

        CreateBorder(barRect);

        var fillAreaObject = new GameObject("Fill Area", typeof(RectTransform));
        fillAreaObject.layer = UiLayer;
        fillAreaObject.transform.SetParent(barRect, false);
        RectTransform fillArea = fillAreaObject.GetComponent<RectTransform>();
        fillArea.anchorMin = Vector2.zero;
        fillArea.anchorMax = Vector2.one;
        fillArea.offsetMin = new Vector2(borderThickness, borderThickness);
        fillArea.offsetMax = new Vector2(-borderThickness, -borderThickness);

        var fillObject = new GameObject(
            "Fill",
            typeof(RectTransform),
            typeof(Image));
        fillObject.layer = UiLayer;
        fillObject.transform.SetParent(fillArea, false);
        fillRect = fillObject.GetComponent<RectTransform>();
        fillRect.anchorMin = Vector2.zero;
        fillRect.anchorMax = Vector2.one;
        fillRect.offsetMin = Vector2.zero;
        fillRect.offsetMax = Vector2.zero;

        Image fillImage = fillObject.GetComponent<Image>();
        fillImage.color = fillColor;
        fillImage.raycastTarget = false;

        hudCanvas.gameObject.SetActive(false);
    }

    private void CreateBorder(RectTransform parent)
    {
        CreateBorderStrip(parent, "Border Top",
            new Vector2(0f, 1f), new Vector2(1f, 1f),
            new Vector2(0.5f, 1f), new Vector2(0f, borderThickness));
        CreateBorderStrip(parent, "Border Bottom",
            new Vector2(0f, 0f), new Vector2(1f, 0f),
            new Vector2(0.5f, 0f), new Vector2(0f, borderThickness));
        CreateBorderStrip(parent, "Border Left",
            new Vector2(0f, 0f), new Vector2(0f, 1f),
            new Vector2(0f, 0.5f), new Vector2(borderThickness, 0f));
        CreateBorderStrip(parent, "Border Right",
            new Vector2(1f, 0f), new Vector2(1f, 1f),
            new Vector2(1f, 0.5f), new Vector2(borderThickness, 0f));
    }

    private void CreateBorderStrip(
        RectTransform parent,
        string name,
        Vector2 anchorMin,
        Vector2 anchorMax,
        Vector2 pivot,
        Vector2 sizeDelta)
    {
        var strip = new GameObject(name, typeof(RectTransform), typeof(Image));
        strip.layer = UiLayer;
        strip.transform.SetParent(parent, false);

        RectTransform rect = strip.GetComponent<RectTransform>();
        rect.anchorMin = anchorMin;
        rect.anchorMax = anchorMax;
        rect.pivot = pivot;
        rect.anchoredPosition = Vector2.zero;
        rect.sizeDelta = sizeDelta;

        Image image = strip.GetComponent<Image>();
        image.color = borderColor;
        image.raycastTarget = false;
    }

    private void HideImmediately()
    {
        if (canvasGroup != null)
            canvasGroup.alpha = 0f;
        if (hudCanvas != null && hudCanvas.gameObject.activeSelf)
            hudCanvas.gameObject.SetActive(false);
    }

    private void WarnMissingPlayerData()
    {
        if (warnedMissingPlayerData) return;
        warnedMissingPlayerData = true;
        Debug.LogWarning(
            $"[{nameof(PlayerEnergyHud)}]「{name}」未指派 PlayerData，能量条不显示。",
            this);
    }

    private void OnValidate()
    {
        barWidth = Mathf.Max(1f, barWidth);
        barHeight = Mathf.Max(1f, barHeight);
        borderThickness = Mathf.Clamp(borderThickness, 0f, Mathf.Min(barWidth, barHeight) * 0.5f);
        fadeDuration = Mathf.Max(0.01f, fadeDuration);
    }
}
