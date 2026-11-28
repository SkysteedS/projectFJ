using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 玩家作为敌方目标的独立入口。
/// 当前负责受伤转发与受击方向提示；相机后坐只保留给武器射击链，玩家受击不再改相机。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(240)]
public sealed class PlayerEnemyTarget : FlowFieldMovingTarget, ITarget
{
    const int UiLayer = 5;
    const int DamageArcSortingOrder = 95;

    [Header("数据")]
    [SerializeField] private PlayerData playerData;

    [Header("方向弧")]
    [SerializeField, Min(0f)] private float arcInnerRadius = 70f;
    [SerializeField, Min(0.1f)] private float arcOuterRadius = 72f;
    [SerializeField, Min(0.1f)] private float indicatorDurationSeconds = 2f;
    [SerializeField, Min(0f)] private float fadeOutSeconds = 0.3f;
    [SerializeField] private Color arcColor = new Color(1f, 0.22f, 0.14f, 0.9f);
    [SerializeField] private Vector2 referenceResolution = new Vector2(1920f, 1080f);

    private Canvas overlayCanvas;
    private PlayerDamageDirectionArc directionArc;
    private Transform damageSource;
    private float indicatorRemaining;
    private bool warnedMissingPlayerData;

    private void Awake()
    {
        if (playerData == null) playerData = GetComponent<PlayerData>();
        BuildDirectionUi();
    }

    protected override void Start()
    {
        base.Start();
        if (playerData == null) playerData = GetComponent<PlayerData>();
    }

    protected override void LateUpdate()
    {
        base.LateUpdate();
        if (directionArc == null) return;

        if (indicatorRemaining <= 0f || damageSource == null)
        {
            directionArc.enabled = false;
            return;
        }

        indicatorRemaining = Mathf.Max(0f, indicatorRemaining - Time.deltaTime);
        Vector3 planarOffset = damageSource.position - transform.position;
        planarOffset.y = 0f;
        if (planarOffset.sqrMagnitude <= 1e-6f)
        {
            directionArc.enabled = false;
            return;
        }

        float signedAngle = Vector3.SignedAngle(transform.forward, planarOffset, Vector3.up);
        float clampedAngle = Mathf.Clamp(signedAngle, -90f, 90f);
        float centerAngle = 90f - clampedAngle;
        const float quarterSweep = 90f;
        float fade = fadeOutSeconds > 0f
            ? Mathf.Clamp01(indicatorRemaining / fadeOutSeconds)
            : 1f;
        Color color = arcColor;
        color.a *= fade;

        directionArc.color = color;
        directionArc.SetArc(arcInnerRadius, arcOuterRadius,
                            centerAngle - quarterSweep * 0.5f, quarterSweep);
        directionArc.enabled = indicatorRemaining > 0f;
    }

    private void OnDestroy()
    {
        if (overlayCanvas != null) Destroy(overlayCanvas.gameObject);
    }

    /// <summary>敌方攻击命中玩家时由怪物攻击组件调用。</summary>
    public void ReceiveDamage(GameObject source, float damage)
    {
        if (playerData == null)
        {
            if (!warnedMissingPlayerData)
            {
                warnedMissingPlayerData = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(PlayerEnemyTarget)}] 未找到 PlayerData：玩家受伤被忽略。", this);
            }
            return;
        }

        float before = playerData.Health;
        playerData.ApplyDamage(damage);
        if (playerData.Health >= before) return;

        damageSource = source != null ? source.transform : null;
        indicatorRemaining = indicatorDurationSeconds;
    }

    /// <summary>玩家数据存在时 Valid=true；血量归零后明确切换为不可攻击。</summary>
    public EnemyTargetStatus GetEnemyTargetStatus()
    {
        if (playerData == null) playerData = GetComponent<PlayerData>();
        if (playerData == null)
            return ApplyTargetQueryGate(
                new EnemyTargetStatus(false, false, 0f, 0f));

        bool attackable = playerData.Health > 0f;
        return ApplyTargetQueryGate(
            new EnemyTargetStatus(
                true,
                attackable,
                playerData.Health,
                playerData.MaxHealth));
    }

    private void BuildDirectionUi()
    {
        var canvasObject = new GameObject("Player Damage Canvas",
            typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        canvasObject.layer = UiLayer;
        canvasObject.transform.SetParent(null, false);

        overlayCanvas = canvasObject.GetComponent<Canvas>();
        overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        overlayCanvas.sortingOrder = DamageArcSortingOrder;

        CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = referenceResolution;
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var arcObject = new GameObject("Damage Direction Arc",
            typeof(RectTransform), typeof(CanvasRenderer), typeof(PlayerDamageDirectionArc));
        arcObject.layer = UiLayer;

        RectTransform arcRect = arcObject.GetComponent<RectTransform>();
        arcRect.SetParent(canvasObject.transform, false);
        arcRect.anchorMin = new Vector2(0.5f, 0.5f);
        arcRect.anchorMax = new Vector2(0.5f, 0.5f);
        arcRect.pivot = new Vector2(0.5f, 0.5f);
        arcRect.anchoredPosition = Vector2.zero;
        float diameter = (Mathf.Max(arcInnerRadius, arcOuterRadius) + 8f) * 2f;
        arcRect.sizeDelta = new Vector2(diameter, diameter);

        directionArc = arcObject.GetComponent<PlayerDamageDirectionArc>();
        directionArc.raycastTarget = false;
        directionArc.enabled = false;
    }
}
