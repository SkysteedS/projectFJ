using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 准星 HUD：创建运行时屏幕空间 Canvas，并让外圈跟随当前枪械的散布半径。
/// - 数据源：当前处于瞄准目标环境的 <see cref="GunShoot"/>，读取 `CurrentSpreadRadius`；
/// - 映射：把当前米制散布半径投影到瞄准平面所在的屏幕位置，外圈内半径直接使用该投影半径；
/// - 中心圆：半径与线宽固定，不随散布变化；
/// - 朝向状态：手雷或未瞄准时不显示枪械准星。
/// 线宽 / 颜色等视觉参数仍可在 Inspector 调整；散布数值与屏幕尺寸均以武器实时散布为准。
/// </summary>
[DisallowMultipleComponent]
public sealed class CrosshairHud : MonoBehaviour
{
    #region 结构常量
    /// <summary>UI 层：新增的 Canvas / Graphic 对象统一放入该层。</summary>
    const int UiLayer = 5;
    #endregion

    #region 同心圆视觉参数（Canvas 参考像素）
    [Header("准星同心圆")]
    [Tooltip("中心圆半径（Canvas 参考像素）：固定不随散布变化")]
    [SerializeField, Min(0f)] float centerRadius = 4f;

    [Tooltip("中心圆线宽（Canvas 参考像素）")]
    [SerializeField, Min(0f)] float centerThickness = 1.5f;

    [Tooltip("外圈线宽（Canvas 参考像素）：从实际散布内半径向外扩展")]
    [SerializeField, Min(0f)] float outerThickness = 2f;

    [Tooltip("准星颜色与透明度")]
    [SerializeField] Color reticleColor = new Color(1f, 1f, 1f, 0.9f);

    [Tooltip("仅显示处于瞄准目标环境的枪械准星；取消后也会显示当前启用的枪械")]
    [SerializeField] bool hideOutsideAiming = true;

    [Tooltip("Canvas 参考分辨率：UI 尺寸随屏幕等比缩放")]
    [SerializeField] Vector2 referenceResolution = new Vector2(1920f, 1080f);
    #endregion

    #region 运行期引用（只解析一次，之后只读）
    PlayerControllerScript player;       // 玩家控制器：武器组件的挂载根
    GunShoot rifleShoot;                 // 步枪射击组件（含收纳态，按当前手持选择）
    GunShoot pistolShoot;                // 手枪射击组件（含收纳态，按当前手持选择）
    Canvas hudCanvas;                    // 独立 Overlay Canvas：不继承相机的移动 / 缩放
    CrosshairReticle reticle;            // 同心圆绘制层
    RectTransform reticleRect;           // 绘制层矩形：居中锚定，覆盖最大圆
    #endregion

    void Awake()
    {
        BuildUi();
    }

    void Start()
    {
        ResolvePlayerAndWeapons();
    }

    void LateUpdate()
    {
        if (player == null) ResolvePlayerAndWeapons();

        GunShoot shoot = ResolveVisibleShoot();
        if (shoot == null || shoot.shootData == null
            || !TryResolveSpreadInnerRadius(shoot, out float innerRadius))
        {
            reticle.enabled = false;
            return;
        }

        float outerEdge = innerRadius + Mathf.Max(0f, outerThickness);
        EnsureReticleSize(Mathf.Max(centerRadius + centerThickness * 0.5f, outerEdge));

        reticle.color = reticleColor;
        reticle.SetRingDimensions(centerRadius, centerThickness, innerRadius, outerThickness);
        reticle.enabled = true;
    }

    void OnDisable()
    {
        if (reticle != null) reticle.enabled = false;
    }

    void OnDestroy()
    {
        if (hudCanvas != null) Destroy(hudCanvas.gameObject);
    }

    /// <summary>创建不接收射线的全屏 Canvas 与同心圆绘制对象。</summary>
    void BuildUi()
    {
        var canvasObject = new GameObject("Crosshair Canvas",
            typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        canvasObject.layer = UiLayer;
        canvasObject.transform.SetParent(null, false);

        hudCanvas = canvasObject.GetComponent<Canvas>();
        hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        hudCanvas.sortingOrder = 100;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = referenceResolution;
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var reticleObject = new GameObject("Crosshair",
            typeof(RectTransform), typeof(CanvasRenderer), typeof(CrosshairReticle));
        reticleObject.layer = UiLayer;

        reticleRect = reticleObject.GetComponent<RectTransform>();
        reticleRect.SetParent(canvasObject.transform, false);
        reticleRect.anchorMin = new Vector2(0.5f, 0.5f);
        reticleRect.anchorMax = new Vector2(0.5f, 0.5f);
        reticleRect.pivot = new Vector2(0.5f, 0.5f);
        reticleRect.anchoredPosition = Vector2.zero;
        reticleRect.localScale = Vector3.one;
        EnsureReticleSize(centerRadius + centerThickness * 0.5f);

        reticle = reticleObject.GetComponent<CrosshairReticle>();
        reticle.raycastTarget = false;
        reticle.color = reticleColor;
        reticle.enabled = false;
    }

    /// <summary>确保绘制矩形覆盖指定外圈边缘，避免 RectTransform 边界随散布截断。</summary>
    void EnsureReticleSize(float outerEdge)
    {
        float diameter = Mathf.Max(0f, outerEdge) * 2f + 8f;
        Vector2 expected = new Vector2(diameter, diameter);
        if (reticleRect.sizeDelta != expected) reticleRect.sizeDelta = expected;
    }

    /// <summary>解析玩家与其步枪 / 手枪射击组件；未找到玩家时保留空引用，下帧继续尝试。</summary>
    void ResolvePlayerAndWeapons()
    {
        player = FindAnyObjectByType<PlayerControllerScript>();
        rifleShoot = FindGunShoot(player != null ? player.Rifle : null);
        pistolShoot = FindGunShoot(player != null ? player.Pistol : null);
    }

    /// <summary>
    /// 按角色当前手持选择准星数据源：步枪 → Rifle 根，手枪 → Pistol 根。
    /// 枪械退出瞄准会 AbortShotCycle → HasAimTarget=false，因此切枪或收枪后准星立即隐藏。
    /// </summary>
    GunShoot ResolveVisibleShoot()
    {
        if (player == null) return null;

        GunShoot shoot;
        switch (player.CurrentHanding)
        {
            case PlayerHanding.Rifle:
                shoot = rifleShoot;
                break;
            case PlayerHanding.Pistol:
                shoot = pistolShoot;
                break;
            default:
                return null;
        }

        if (shoot == null || !shoot.gameObject.activeInHierarchy || !shoot.isActiveAndEnabled)
            return null;
        return hideOutsideAiming && !shoot.HasAimTarget ? null : shoot;
    }

    static GunShoot FindGunShoot(GameObject weaponRoot)
    {
        return weaponRoot != null ? weaponRoot.GetComponentInChildren<GunShoot>(true) : null;
    }

    /// <summary>
    /// 把武器当前的米制散布半径投影成 Canvas 内半径：
    /// 瞄准点位于垂直于视线的散布圆平面上，取圆心与屏幕右移一个世界半径的投影距离即可。
    /// </summary>
    bool TryResolveSpreadInnerRadius(GunShoot shoot, out float innerRadius)
    {
        innerRadius = 0f;

        PlayerContext context = player != null ? player.Context : null;
        Camera camera = context != null ? context.MainCamera : null;
        if (camera == null) return false;

        float spreadRadius = Mathf.Max(0f, shoot.CurrentSpreadRadius);
        if (spreadRadius <= 0f) return true;

        Vector3 aimPoint;
        if (context.LastAimValid)
        {
            aimPoint = context.LastAimPoint;
        }
        else
        {
            if (hideOutsideAiming) return false;
            float missDistance = context.Values != null ? context.Values.aimMissPointDistance : 0f;
            aimPoint = camera.transform.position + camera.transform.forward * Mathf.Max(0f, missDistance);
        }

        Vector3 centerScreen = camera.WorldToScreenPoint(aimPoint);
        Vector3 edgeScreen = camera.WorldToScreenPoint(
            aimPoint + camera.transform.right * spreadRadius);
        if (centerScreen.z <= 0f || edgeScreen.z <= 0f) return false;

        float screenRadius = Vector2.Distance(
            new Vector2(centerScreen.x, centerScreen.y),
            new Vector2(edgeScreen.x, edgeScreen.y));
        float canvasScale = Mathf.Max(1e-5f, hudCanvas.scaleFactor);
        innerRadius = screenRadius / canvasScale;
        return true;
    }
}
