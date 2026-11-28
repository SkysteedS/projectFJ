using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 玩家简易状态 HUD：在屏幕右下角显示百分比生命格、当前手持武器图标与对应弹药。
/// - 只读 <see cref="PlayerData"/> 与 <see cref="PlayerControllerScript.CurrentHanding"/>
/// - 运行时创建独立屏幕空间 Canvas，不依赖场景内 UI 层级
/// - 只有显示值变化时才重写文本与更新生命格
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerStatusHud : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [SerializeField, Tooltip("没有 GameFlow 接管时，HUD 是否在启用后立即显示。")]
    bool visibleOnStart = true;

    #region 结构常量
    const int UiLayer = 5;
    const int SortingOrder = 80;
    #endregion

    #region Inspector
    [Header("数据来源")]
    [SerializeField] PlayerControllerScript playerController;
    [SerializeField] PlayerData playerData;

    [Header("武器图标")]
    [SerializeField] Sprite rifleIcon;
    [SerializeField] Sprite pistolIcon;
    [SerializeField] Sprite grenadeIcon;

    [Header("位置")]
    [Tooltip("相对屏幕右下角的偏移（Canvas 参考像素）")]
    [SerializeField] Vector2 anchoredPosition = new Vector2(-36f, 32f);

    [Tooltip("状态面板尺寸（Canvas 参考像素）")]
    [SerializeField] Vector2 panelSize = new Vector2(340f, 116f);

    [Tooltip("生命条格数")]
    [Range(5, 20)] [SerializeField] int healthSegmentCount = 10;

    [Tooltip("生命格之间的间距（Canvas 参考像素）")]
    [Min(0f)] [SerializeField] float healthSegmentGap = 3f;

    [Header("样式")]
    [Min(1f)] [SerializeField] float healthFontSize = 20f;
    [Min(1f)] [SerializeField] float weaponFontSize = 22f;
    [SerializeField] Color panelColor = new Color(0.03f, 0.04f, 0.05f, 0.68f);
    [SerializeField] Color textColor = new Color(1f, 0.97f, 0.88f, 1f);
    [SerializeField] Color emptyAmmoColor = new Color(1f, 0.38f, 0.28f, 1f);
    [SerializeField] Color healthHighColor = new Color(0.35f, 0.9f, 0.45f, 1f);
    [SerializeField] Color healthMidColor = new Color(1f, 0.68f, 0.22f, 1f);
    [SerializeField] Color healthLowColor = new Color(1f, 0.24f, 0.16f, 1f);
    [SerializeField] Color healthEmptyColor = new Color(0.16f, 0.18f, 0.2f, 0.95f);
    [SerializeField] Vector2 referenceResolution = new Vector2(1920f, 1080f);
    #endregion

    #region 运行期
    static Font cachedFont;

    Canvas hudCanvas;
    Text healthText;
    Text weaponText;
    RectTransform[] healthFills;
    Image[] healthFillImages;
    Image weaponIcon;

    int shownHealth = int.MinValue;
    int shownMaxHealth = int.MinValue;
    int shownAmmo = int.MinValue;
    PlayerHanding shownHanding = (PlayerHanding)(-1);
    bool warnedMissingSource;
    bool visibilityRequested;
    bool visibilityRequestedExplicitly;
    #endregion

    void Awake()
    {
        if (!visibilityRequestedExplicitly)
            visibilityRequested = visibleOnStart;
        BuildUi();
        ApplyVisibility();
        Refresh(true);
    }

    void LateUpdate()
    {
        Refresh(false);
    }

    void OnEnable()
    {
        ApplyVisibility();
    }

    void OnDisable()
    {
        if (hudCanvas != null) hudCanvas.enabled = false;
    }

    void OnDestroy()
    {
        if (hudCanvas != null) Destroy(hudCanvas.gameObject);
    }

    /// <summary>由 GameFlow 控制状态 HUD 的显示时机；不改变 HUD 自身的数据刷新。</summary>
    public void SetVisible(bool visible)
    {
        visibilityRequested = visible;
        visibilityRequestedExplicitly = true;
        ApplyVisibility();
    }

    void ApplyVisibility()
    {
        if (hudCanvas != null)
            hudCanvas.enabled = visibilityRequested && isActiveAndEnabled;
    }

    void Refresh(bool force)
    {
        if (playerController == null || playerData == null)
        {
            if (!warnedMissingSource)
            {
                warnedMissingSource = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(PlayerStatusHud)}] 未指派 PlayerControllerScript / PlayerData，HUD 不工作。", this);
            }
            return;
        }

        PlayerHanding handing = playerController.CurrentHanding;
        int health = Mathf.CeilToInt(playerData.Health);
        int maxHealth = Mathf.RoundToInt(playerData.MaxHealth);
        int ammo = playerData.GetAmmo(handing);

        if (!force &&
            health == shownHealth &&
            maxHealth == shownMaxHealth &&
            ammo == shownAmmo &&
            handing == shownHanding)
        {
            return;
        }

        shownHealth = health;
        shownMaxHealth = maxHealth;
        shownAmmo = ammo;
        shownHanding = handing;

        float healthRatio = maxHealth > 0 ? Mathf.Clamp01((float)health / maxHealth) : 0f;
        int healthPercent = Mathf.RoundToInt(healthRatio * 100f);
        Color healthColor = healthPercent > 60
            ? healthHighColor
            : healthPercent > 30 ? healthMidColor : healthLowColor;

        healthText.text = $"HP  {healthPercent}%";
        for (int i = 0; i < healthFills.Length; i++)
        {
            float fill = Mathf.Clamp01(healthRatio * healthFills.Length - i);
            healthFills[i].anchorMax = new Vector2(fill, 1f);
            healthFillImages[i].color = fill > 0f ? healthColor : healthEmptyColor;
        }

        string ammoText = handing == PlayerHanding.Unarmed ? "—" : ammo.ToString();
        weaponText.text = $"{HandingName(handing)}  {ammoText}";
        weaponText.color = ammo > 0 || handing == PlayerHanding.Unarmed ? textColor : emptyAmmoColor;

        Sprite icon = IconFor(handing);
        weaponIcon.sprite = icon;
        weaponIcon.enabled = icon != null;
        weaponIcon.color = weaponText.color;
    }

    void BuildUi()
    {
        var canvasObject = new GameObject("Player Status Canvas",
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

        var panelObject = new GameObject("Status Panel",
            typeof(RectTransform), typeof(Image));
        panelObject.layer = UiLayer;
        panelObject.transform.SetParent(canvasObject.transform, false);

        RectTransform panelRect = panelObject.GetComponent<RectTransform>();
        panelRect.anchorMin = new Vector2(1f, 0f);
        panelRect.anchorMax = new Vector2(1f, 0f);
        panelRect.pivot = new Vector2(1f, 0f);
        panelRect.anchoredPosition = anchoredPosition;
        panelRect.sizeDelta = panelSize;

        Image background = panelObject.GetComponent<Image>();
        background.color = panelColor;
        background.raycastTarget = false;

        healthText = CreateText(panelObject.transform, "Health Text", healthFontSize);
        RectTransform healthTextRect = healthText.rectTransform;
        healthTextRect.anchorMin = new Vector2(0f, 1f);
        healthTextRect.anchorMax = new Vector2(1f, 1f);
        healthTextRect.pivot = new Vector2(0.5f, 1f);
        healthTextRect.anchoredPosition = new Vector2(0f, -8f);
        healthTextRect.sizeDelta = new Vector2(-32f, 24f);

        BuildHealthSegments(panelObject.transform);

        var iconObject = new GameObject("Weapon Icon",
            typeof(RectTransform), typeof(Image));
        iconObject.layer = UiLayer;
        iconObject.transform.SetParent(panelObject.transform, false);

        RectTransform iconRect = iconObject.GetComponent<RectTransform>();
        iconRect.anchorMin = Vector2.zero;
        iconRect.anchorMax = Vector2.zero;
        iconRect.pivot = Vector2.zero;
        iconRect.anchoredPosition = new Vector2(14f, 10f);
        iconRect.sizeDelta = new Vector2(70f, 40f);

        weaponIcon = iconObject.GetComponent<Image>();
        weaponIcon.preserveAspect = true;
        weaponIcon.raycastTarget = false;

        weaponText = CreateText(panelObject.transform, "Weapon Text", weaponFontSize);
        RectTransform weaponTextRect = weaponText.rectTransform;
        weaponTextRect.anchorMin = Vector2.zero;
        weaponTextRect.anchorMax = new Vector2(1f, 0f);
        weaponTextRect.pivot = new Vector2(0f, 0f);
        weaponTextRect.offsetMin = new Vector2(94f, 12f);
        weaponTextRect.offsetMax = new Vector2(-16f, 50f);
    }

    void BuildHealthSegments(Transform parent)
    {
        int count = Mathf.Max(1, healthSegmentCount);
        healthFills = new RectTransform[count];
        healthFillImages = new Image[count];

        var barObject = new GameObject("Health Bar", typeof(RectTransform));
        barObject.layer = UiLayer;
        barObject.transform.SetParent(parent, false);

        RectTransform barRect = barObject.GetComponent<RectTransform>();
        barRect.anchorMin = new Vector2(0f, 1f);
        barRect.anchorMax = new Vector2(1f, 1f);
        barRect.pivot = new Vector2(0.5f, 1f);
        barRect.anchoredPosition = new Vector2(0f, -38f);
        barRect.sizeDelta = new Vector2(-32f, 16f);

        for (int i = 0; i < count; i++)
        {
            var segmentObject = new GameObject($"Health Segment {i}",
                typeof(RectTransform), typeof(Image));
            segmentObject.layer = UiLayer;
            segmentObject.transform.SetParent(barRect, false);

            RectTransform segmentRect = segmentObject.GetComponent<RectTransform>();
            segmentRect.anchorMin = new Vector2((float)i / count, 0f);
            segmentRect.anchorMax = new Vector2((float)(i + 1) / count, 1f);
            segmentRect.offsetMin = new Vector2(i == 0 ? 0f : healthSegmentGap * 0.5f, 0f);
            segmentRect.offsetMax = new Vector2(i == count - 1 ? 0f : -healthSegmentGap * 0.5f, 0f);

            Image background = segmentObject.GetComponent<Image>();
            background.color = healthEmptyColor;
            background.raycastTarget = false;

            var fillObject = new GameObject("Fill", typeof(RectTransform), typeof(Image));
            fillObject.layer = UiLayer;
            fillObject.transform.SetParent(segmentRect, false);

            RectTransform fillRect = fillObject.GetComponent<RectTransform>();
            fillRect.anchorMin = Vector2.zero;
            fillRect.anchorMax = Vector2.one;
            fillRect.offsetMin = Vector2.zero;
            fillRect.offsetMax = Vector2.zero;

            Image fillImage = fillObject.GetComponent<Image>();
            fillImage.raycastTarget = false;

            healthFills[i] = fillRect;
            healthFillImages[i] = fillImage;
        }
    }

    Text CreateText(Transform parent, string objectName, float size)
    {
        var textObject = new GameObject(objectName, typeof(RectTransform), typeof(Text));
        textObject.layer = UiLayer;
        textObject.transform.SetParent(parent, false);

        Text text = textObject.GetComponent<Text>();
        text.font = ResolveFont();
        text.fontSize = Mathf.RoundToInt(size);
        text.fontStyle = FontStyle.Bold;
        text.alignment = TextAnchor.MiddleLeft;
        text.color = textColor;
        text.horizontalOverflow = HorizontalWrapMode.Overflow;
        text.verticalOverflow = VerticalWrapMode.Overflow;
        text.raycastTarget = false;

        Outline outline = textObject.AddComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = new Vector2(1f, -1f);
        return text;
    }

    Sprite IconFor(PlayerHanding handing)
    {
        switch (handing)
        {
            case PlayerHanding.Rifle: return rifleIcon;
            case PlayerHanding.Pistol: return pistolIcon;
            case PlayerHanding.Grenade: return grenadeIcon;
            default: return null;
        }
    }

    static string HandingName(PlayerHanding handing)
    {
        switch (handing)
        {
            case PlayerHanding.Rifle: return "RIFLE";
            case PlayerHanding.Pistol: return "PISTOL";
            case PlayerHanding.Grenade: return "GRENADE";
            default: return "UNARMED";
        }
    }

    static Font ResolveFont()
    {
        if (cachedFont != null) return cachedFont;

        cachedFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (cachedFont == null)
            cachedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return cachedFont;
    }
}
