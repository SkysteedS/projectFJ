using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

/// <summary>固定文本提示物的业务状态；交互系统内部的 Waiting 不构成第三种业务状态。</summary>
public enum FixedTextPromptState
{
    /// <summary>可交互，等待玩家按键。</summary>
    Ready = 0,

    /// <summary>提示页已打开，游戏与玩家输入暂停。</summary>
    Working = 1,
}

/// <summary>
/// 固定文本提示物：玩家处于可交互状态并按下交互键后，进入 Working、暂停游戏并显示文本提示页。
///
/// 页面、半透明灰色背景、文本框和右上角退出按钮均在运行时创建，场景侧只需挂载本组件并填写文本。
/// 页内使用自动换行；退出按钮会把业务状态恢复为 Ready，同时恢复打开提示页前的
/// Time.timeScale、鼠标与玩家输入状态。
/// </summary>
[DisallowMultipleComponent]
public sealed class FixedTextPromptWork : FixedInteractableWork
{
    const int UiLayer = 5;
    const int CanvasSortingOrder = 300;
    const float PageWidthRatio = 0.72f;
    const float PageHeightRatio = 0.76f;
    const float ScrollSensitivity = 48f;
    const int PromptFontSize = 30;
    const int ExitButtonFontSize = 24;

    [Header("提示内容")]
    [SerializeField, TextArea(6, 16)]
    [Tooltip("交互后显示在提示页中的文本；支持自动换行。")]
    private string textContent =
        "在此填写提示内容。\n\n文本会在固定比例的文本框内自动换行。";

    static Font cachedPromptFont;

    private CanvasGroup promptCanvasGroup;
    private GameObject promptCanvasObject;
    private Text contentLabel;
    private ScrollRect textScrollRect;
    private RectTransform textContentRect;
    private Button exitButton;
    private GameFlowController gameFlowController;

    private bool promptVisible;
    private bool pauseInputBlockHeld;
    private bool pauseStateCaptured;
    private float previousTimeScale;
    private bool previousCursorVisible;
    private CursorLockMode previousCursorLockState;
    private PlayerInput[] pausedPlayerInputs;
    private bool[] pausedPlayerInputEnabled;

    /// <summary>当前业务状态；只在本组件内写入。</summary>
    public FixedTextPromptState PromptState { get; private set; } =
        FixedTextPromptState.Ready;

    /// <summary>初始化固定物基础状态、预建隐藏的提示 UI，并立即开放交互。</summary>
    protected override void Awake()
    {
        base.Awake();
        gameFlowController = FindObjectOfType<GameFlowController>(true);
        BuildPromptUi();
        MarkReady();
    }

    private void Update()
    {
        if (!promptVisible ||
            Keyboard.current == null ||
            !Keyboard.current.escapeKey.wasPressedThisFrame)
            return;

        DismissPrompt();
    }

    /// <summary>本组件没有持续业务逻辑；计时与检测由固定交互物基类统一处理。</summary>
    protected override void TickFixed(float deltaTime, IInteractor interactor)
    {
    }

    /// <summary>
    /// 玩家按键入口：仅从 Ready 接受一次，随后进入 Working 并打开提示页。
    /// 基类相位可能是 Ready（直接调用）或 Waiting（管理器完成选中后），两者都属于可交互阶段。
    /// </summary>
    public override bool RequestInteract(IInteractor interactor)
    {
        if (PromptState != FixedTextPromptState.Ready)
            return false;
        if (Phase != InteractablePhase.Ready &&
            Phase != InteractablePhase.Waiting)
            return false;

        PromptState = FixedTextPromptState.Working;
        MarkWorking();
        ShowPrompt();
        return true;
    }

    /// <summary>关闭提示页，并把业务状态恢复为 Ready。</summary>
    public void DismissPrompt()
    {
        if (PromptState != FixedTextPromptState.Working)
            return;

        HidePrompt();
        PromptState = FixedTextPromptState.Ready;
        MarkReady();
    }

    private void OnDisable()
    {
        if (!Application.isPlaying)
            return;

        // 组件被禁用或宿主被停用时不能把游戏永久留在暂停态。
        if (PromptState == FixedTextPromptState.Working)
        {
            HidePrompt();
            PromptState = FixedTextPromptState.Ready;
            MarkReady();
        }
    }

    private void OnDestroy()
    {
        if (exitButton != null)
            exitButton.onClick.RemoveListener(DismissPrompt);

        HidePrompt();

        if (promptCanvasObject != null)
            Destroy(promptCanvasObject);
    }

    private void ShowPrompt()
    {
        HoldPauseInputBlock();
        CapturePauseState();

        if (contentLabel != null)
            contentLabel.text = textContent ?? string.Empty;
        RefreshTextScroll();

        if (promptCanvasObject != null && !promptCanvasObject.activeSelf)
            promptCanvasObject.SetActive(true);

        if (promptCanvasGroup != null)
        {
            promptCanvasGroup.interactable = true;
            promptCanvasGroup.blocksRaycasts = true;
        }

        EnsureEventSystem();
        promptVisible = true;

        Time.timeScale = 0f;
        Cursor.visible = true;
        Cursor.lockState = CursorLockMode.None;

        if (EventSystem.current != null && exitButton != null)
            EventSystem.current.SetSelectedGameObject(exitButton.gameObject);
    }

    private void RefreshTextScroll()
    {
        if (textScrollRect == null || textContentRect == null)
            return;

        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(textContentRect);
        textScrollRect.StopMovement();
        textScrollRect.verticalNormalizedPosition = 1f;
    }

    private void HidePrompt()
    {
        if (!promptVisible && promptCanvasObject == null)
            return;

        promptVisible = false;

        if (promptCanvasGroup != null)
        {
            promptCanvasGroup.interactable = false;
            promptCanvasGroup.blocksRaycasts = false;
        }

        if (promptCanvasObject != null)
            promptCanvasObject.SetActive(false);

        RestorePauseState();
        ReleasePauseInputBlock();
    }

    private void HoldPauseInputBlock()
    {
        if (pauseInputBlockHeld)
            return;

        if (gameFlowController == null)
            gameFlowController = FindObjectOfType<GameFlowController>(true);
        if (gameFlowController == null)
            return;

        gameFlowController.PushPauseInputBlock();
        pauseInputBlockHeld = true;
    }

    private void ReleasePauseInputBlock()
    {
        if (!pauseInputBlockHeld)
            return;

        pauseInputBlockHeld = false;
        if (gameFlowController != null)
            gameFlowController.PopPauseInputBlock();
    }

    private void CapturePauseState()
    {
        if (pauseStateCaptured)
            return;

        pauseStateCaptured = true;
        previousTimeScale = Time.timeScale;
        previousCursorVisible = Cursor.visible;
        previousCursorLockState = Cursor.lockState;

        pausedPlayerInputs = FindObjectsOfType<PlayerInput>(true);
        pausedPlayerInputEnabled = new bool[pausedPlayerInputs.Length];
        for (int i = 0; i < pausedPlayerInputs.Length; i++)
        {
            PlayerInput playerInput = pausedPlayerInputs[i];
            if (playerInput == null)
                continue;

            pausedPlayerInputEnabled[i] = playerInput.enabled;
            playerInput.enabled = false;
        }
    }

    private void RestorePauseState()
    {
        if (!pauseStateCaptured)
            return;

        pauseStateCaptured = false;
        if (pausedPlayerInputs != null)
        {
            for (int i = 0; i < pausedPlayerInputs.Length; i++)
            {
                PlayerInput playerInput = pausedPlayerInputs[i];
                if (playerInput == null ||
                    pausedPlayerInputEnabled == null ||
                    i >= pausedPlayerInputEnabled.Length)
                    continue;

                playerInput.enabled = pausedPlayerInputEnabled[i];
            }
        }

        pausedPlayerInputs = null;
        pausedPlayerInputEnabled = null;

        Time.timeScale = previousTimeScale;
        Cursor.visible = previousCursorVisible;
        Cursor.lockState = previousCursorLockState;
    }

    private void BuildPromptUi()
    {
        promptCanvasObject = new GameObject(
            "Fixed Text Prompt Canvas",
            typeof(RectTransform),
            typeof(Canvas),
            typeof(CanvasScaler),
            typeof(GraphicRaycaster),
            typeof(CanvasGroup));
        promptCanvasObject.layer = UiLayer;
        promptCanvasObject.transform.SetParent(null, false);

        Canvas promptCanvas = promptCanvasObject.GetComponent<Canvas>();
        promptCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        promptCanvas.sortingOrder = CanvasSortingOrder;

        CanvasScaler scaler = promptCanvasObject.GetComponent<CanvasScaler>();
        // 固定像素缩放：页面尺寸仍按屏幕比例变化，但字号不随分辨率改变。
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
        scaler.scaleFactor = 1f;

        promptCanvasGroup = promptCanvasObject.GetComponent<CanvasGroup>();
        promptCanvasGroup.interactable = false;
        promptCanvasGroup.blocksRaycasts = false;

        var shadeObject = new GameObject(
            "Screen Shade",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image));
        shadeObject.layer = UiLayer;
        shadeObject.transform.SetParent(promptCanvasObject.transform, false);
        Stretch(shadeObject.GetComponent<RectTransform>());

        Image shade = shadeObject.GetComponent<Image>();
        shade.color = new Color(0.025f, 0.03f, 0.035f, 0.58f);
        shade.raycastTarget = true;

        var pageObject = new GameObject(
            "Prompt Page",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image));
        pageObject.layer = UiLayer;
        pageObject.transform.SetParent(promptCanvasObject.transform, false);

        RectTransform pageRect = pageObject.GetComponent<RectTransform>();
        SetCenteredRatioRect(
            pageRect,
            PageWidthRatio,
            PageHeightRatio);

        Image page = pageObject.GetComponent<Image>();
        page.color = new Color(0.20f, 0.21f, 0.22f, 0.94f);
        page.raycastTarget = true;

        CreateTextBox(pageObject.transform);
        CreateExitButton(pageObject.transform);

        promptCanvasObject.SetActive(false);
    }

    private void CreateTextBox(Transform page)
    {
        var borderObject = new GameObject(
            "Text Box Border",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image));
        borderObject.layer = UiLayer;
        borderObject.transform.SetParent(page, false);

        RectTransform borderRect =
            borderObject.GetComponent<RectTransform>();
        borderRect.anchorMin = new Vector2(0.08f, 0.10f);
        borderRect.anchorMax = new Vector2(0.92f, 0.80f);
        borderRect.offsetMin = Vector2.zero;
        borderRect.offsetMax = Vector2.zero;

        Image border = borderObject.GetComponent<Image>();
        border.color = new Color(0.72f, 0.73f, 0.74f, 0.82f);
        border.raycastTarget = false;

        var boxObject = new GameObject(
            "Text Box",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image));
        boxObject.layer = UiLayer;
        boxObject.transform.SetParent(borderObject.transform, false);
        Inset(boxObject.GetComponent<RectTransform>(), 2f);

        Image box = boxObject.GetComponent<Image>();
        box.color = new Color(0.08f, 0.09f, 0.10f, 0.88f);
        box.raycastTarget = true;

        var viewportObject = new GameObject(
            "Text Viewport",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(RectMask2D));
        viewportObject.layer = UiLayer;
        viewportObject.transform.SetParent(boxObject.transform, false);
        RectTransform viewportRect =
            viewportObject.GetComponent<RectTransform>();
        Inset(viewportRect, 26f);

        var textObject = new GameObject(
            "Prompt Text",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Text),
            typeof(ContentSizeFitter));
        textObject.layer = UiLayer;
        textObject.transform.SetParent(viewportObject.transform, false);

        textContentRect = textObject.GetComponent<RectTransform>();
        textContentRect.anchorMin = new Vector2(0f, 1f);
        textContentRect.anchorMax = new Vector2(1f, 1f);
        textContentRect.pivot = new Vector2(0.5f, 1f);
        textContentRect.anchoredPosition = Vector2.zero;
        textContentRect.sizeDelta = Vector2.zero;

        contentLabel = textObject.GetComponent<Text>();
        contentLabel.font = ResolvePromptFont();
        contentLabel.fontSize = PromptFontSize;
        contentLabel.resizeTextForBestFit = false;
        contentLabel.fontStyle = FontStyle.Normal;
        contentLabel.alignment = TextAnchor.UpperLeft;
        contentLabel.color = new Color(0.96f, 0.96f, 0.94f, 1f);
        contentLabel.raycastTarget = false;
        contentLabel.horizontalOverflow = HorizontalWrapMode.Wrap;
        contentLabel.verticalOverflow = VerticalWrapMode.Overflow;
        contentLabel.supportRichText = true;
        contentLabel.lineSpacing = 1.12f;
        contentLabel.text = textContent ?? string.Empty;

        ContentSizeFitter fitter =
            textObject.GetComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        textScrollRect = boxObject.AddComponent<ScrollRect>();
        textScrollRect.viewport = viewportRect;
        textScrollRect.content = textContentRect;
        textScrollRect.horizontal = false;
        textScrollRect.vertical = true;
        textScrollRect.movementType = ScrollRect.MovementType.Clamped;
        textScrollRect.inertia = true;
        textScrollRect.decelerationRate = 0.135f;
        textScrollRect.scrollSensitivity = ScrollSensitivity;
    }

    private void CreateExitButton(Transform page)
    {
        var buttonObject = new GameObject(
            "Exit Button",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image),
            typeof(Button));
        buttonObject.layer = UiLayer;
        buttonObject.transform.SetParent(page, false);

        RectTransform buttonRect =
            buttonObject.GetComponent<RectTransform>();
        buttonRect.anchorMin = Vector2.one;
        buttonRect.anchorMax = Vector2.one;
        buttonRect.pivot = Vector2.one;
        buttonRect.sizeDelta = new Vector2(124f, 46f);
        buttonRect.anchoredPosition = new Vector2(-22f, -20f);

        Image buttonBackground = buttonObject.GetComponent<Image>();
        buttonBackground.color =
            new Color(0.78f, 0.76f, 0.70f, 0.98f);

        exitButton = buttonObject.GetComponent<Button>();
        ColorBlock colors = exitButton.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(1f, 0.97f, 0.87f, 1f);
        colors.pressedColor = new Color(0.66f, 0.64f, 0.59f, 1f);
        colors.selectedColor = Color.white;
        colors.fadeDuration = 0.08f;
        exitButton.colors = colors;
        exitButton.navigation = new Navigation
        {
            mode = Navigation.Mode.None,
        };
        exitButton.onClick.AddListener(DismissPrompt);

        var labelObject = new GameObject(
            "Label",
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Text));
        labelObject.layer = UiLayer;
        labelObject.transform.SetParent(buttonObject.transform, false);
        Stretch(labelObject.GetComponent<RectTransform>());

        Text label = labelObject.GetComponent<Text>();
        label.font = ResolvePromptFont();
        label.fontSize = ExitButtonFontSize;
        label.resizeTextForBestFit = false;
        label.fontStyle = FontStyle.Bold;
        label.alignment = TextAnchor.MiddleCenter;
        label.color = new Color(0.07f, 0.075f, 0.08f, 1f);
        label.raycastTarget = false;
        label.text = "退出";
    }

    private static void EnsureEventSystem()
    {
        EventSystem eventSystem = EventSystem.current;
        if (eventSystem == null)
            eventSystem = FindObjectOfType<EventSystem>(true);

        if (eventSystem == null)
        {
            var eventSystemObject = new GameObject(
                "Fixed Text Prompt EventSystem",
                typeof(EventSystem),
                typeof(InputSystemUIInputModule));
            eventSystem =
                eventSystemObject.GetComponent<EventSystem>();
            eventSystem
                .GetComponent<InputSystemUIInputModule>()
                .AssignDefaultActions();
        }

        eventSystem.enabled = true;
        BaseInputModule module =
            eventSystem.GetComponent<BaseInputModule>();
        if (module == null)
        {
            InputSystemUIInputModule inputModule =
                eventSystem.gameObject.AddComponent<InputSystemUIInputModule>();
            inputModule.AssignDefaultActions();
            module = inputModule;
        }
        module.enabled = true;
    }

    private static void SetCenteredRatioRect(
        RectTransform rect,
        float widthRatio,
        float heightRatio)
    {
        float halfWidth = Mathf.Clamp(widthRatio, 0f, 1f) * 0.5f;
        float halfHeight = Mathf.Clamp(heightRatio, 0f, 1f) * 0.5f;
        rect.anchorMin = new Vector2(0.5f - halfWidth, 0.5f - halfHeight);
        rect.anchorMax = new Vector2(0.5f + halfWidth, 0.5f + halfHeight);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private static void Inset(RectTransform rect, float inset)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.offsetMin = new Vector2(inset, inset);
        rect.offsetMax = new Vector2(-inset, -inset);
    }

    private static Font ResolvePromptFont()
    {
        if (cachedPromptFont != null)
            return cachedPromptFont;

        // 优先使用系统 CJK 字体，保证 Inspector 中填写中文时能够正常显示。
        cachedPromptFont = Font.CreateDynamicFontFromOSFont(
            new[]
            {
                "Microsoft YaHei UI",
                "Microsoft YaHei",
                "PingFang SC",
                "Noto Sans CJK SC",
                "SimHei",
                "Arial Unicode MS",
                "Arial",
            },
            PromptFontSize);

        if (cachedPromptFont == null)
        {
            cachedPromptFont =
                Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        }
        if (cachedPromptFont == null)
        {
            cachedPromptFont =
                Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        return cachedPromptFont;
    }
}
