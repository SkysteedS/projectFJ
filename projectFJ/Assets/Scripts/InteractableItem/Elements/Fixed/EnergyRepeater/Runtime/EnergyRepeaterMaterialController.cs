using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// 固定中继器的材质表现控制器。
///
/// - 引用式装配：显式持有 <see cref="EnergyRepeaterWork"/>、模板 Material 和 Renderer 数组；
/// - 独立副本：运行时从模板创建一个属于本中继器的 Material，并直接赋给全部目标 Renderer；
/// - 无运行时查找：不调用 GetComponent、Shader.Find 或通过名称查找材质属性；
/// - 连续过渡：状态切换从当前显示颜色混合，不在白、黑、杂色之间硬跳。
/// </summary>
[DisallowMultipleComponent]
public sealed class EnergyRepeaterMaterialController : MonoBehaviour
{
    #region 材质属性 ID

    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
    private static readonly int UseEmissionId = Shader.PropertyToID("_UseEmission");

    #endregion

    #region Inspector 引用与配置

    [Header("显式引用")]
    [SerializeField] private EnergyRepeaterWork energyRepeater;

    [Tooltip("作为副本模板的材质资产；运行时不会直接修改这个共享资产")]
    [SerializeField] private Material sourceMaterial;

    [Tooltip("需要写入本中继器独立材质副本的 Renderer；按引用直接写入，不做层级查找")]
    [SerializeField] private Renderer[] targetRenderers;

    [Header("表现参数")]
    [SerializeField] private EnergyRepeaterVisualSettings visualSettings;

    [Header("日志")]
    [Tooltip("日志总开关；关闭后所有状态切换和状态明细日志都不输出")]
    [SerializeField] private bool logAll = true;

    [Tooltip("输出 Empty / EnergyWorking / EnergyWaiting / Temporary 之间的切换")]
    [SerializeField] private bool logStateChanges = true;

    [SerializeField] private bool logEmptyState = true;
    [SerializeField] private bool logEnergyWorkingState = true;
    [SerializeField] private bool logEnergyWaitingState = true;

    [FormerlySerializedAs("logTemporaryEnergyDetails")]
    [SerializeField] private bool logTemporaryState = true;

    [Tooltip("持续状态明细的最小输出间隔（s）")]
    [Min(0.1f)] [SerializeField] private float logIntervalSeconds = 1f;

    #endregion

    #region 运行时状态

    private enum VisualState
    {
        EmptyWaiting,
        EnergyWorking,
        EnergyWaiting,
        TemporaryWaiting,
    }

    private readonly struct ColorSample
    {
        public readonly Color BaseColor;
        public readonly Color EmissionColor;

        public ColorSample(Color baseColor, Color emissionColor)
        {
            BaseColor = baseColor;
            EmissionColor = emissionColor;
        }

        public static ColorSample Lerp(in ColorSample from, in ColorSample to, float t)
        {
            t = Mathf.Clamp01(t);
            return new ColorSample(
                Color.LerpUnclamped(from.BaseColor, to.BaseColor, t),
                Color.LerpUnclamped(from.EmissionColor, to.EmissionColor, t));
        }
    }

    private Material runtimeMaterial;
    private ColorSample currentSample;
    private ColorSample transitionFrom;
    private ColorSample transitionTo;

    private VisualState visualState;
    private bool transitionActive;
    private float transitionElapsed;
    private float transitionDuration;

    private float energyWorkingPulsePhase;
    private float nextLogTime;
    private ColorSample temporaryEntrySample;
    private float temporaryEntryElapsed;
    private int observedTemporaryResetVersion;

    private float lastEnergyWorkingWave;
    private float lastTransitionProgress;
    private float lastTemporaryNormalized;
    private float lastWhiteWeight;
    private float lastBlackWeight;
    private float lastBaseColorWeight;

    private bool hasBaseColor;
    private bool hasColor;
    private bool hasEmissionColor;
    private bool hasUseEmission;

    #endregion

    #region Unity 生命周期

    private void Awake()
    {
        if (!TryInitialize())
        {
            enabled = false;
            return;
        }

        visualState = ResolveVisualState();
        currentSample = EmptySample();
        observedTemporaryResetVersion = energyRepeater.TemporaryEnergyResetVersion;
        EnterVisualState(visualState, true);
        ApplySample();
    }

    private void Update()
    {
        if (runtimeMaterial == null || energyRepeater == null)
            return;

        VisualState next = ResolveVisualState();
        int temporaryResetVersion = energyRepeater.TemporaryEnergyResetVersion;
        bool temporaryWasReset =
            temporaryResetVersion != observedTemporaryResetVersion;
        observedTemporaryResetVersion = temporaryResetVersion;

        if (next != visualState)
        {
            VisualState previous = visualState;
            EnterVisualState(next, false);
            LogStateChange(previous, next);
            nextLogTime = 0f;
        }
        else if (next == VisualState.TemporaryWaiting && temporaryWasReset)
        {
            BeginTemporaryEntry();
        }

        TickVisual(Time.deltaTime);
        ApplySample();
        TickStateLog();
    }

    private void OnDestroy()
    {
        if (runtimeMaterial == null)
            return;

        Destroy(runtimeMaterial);
        runtimeMaterial = null;
    }

    #endregion

    #region 初始化与引用式材质副本

    private bool TryInitialize()
    {
        if (energyRepeater == null)
        {
            Debug.LogError(
                $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」未指派 EnergyRepeaterWork。",
                this);
            return false;
        }

        if (sourceMaterial == null)
        {
            Debug.LogError(
                $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」未指派模板 Material。",
                this);
            return false;
        }

        if (visualSettings == null)
        {
            Debug.LogError(
                $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」未指派 EnergyRepeaterVisualSettings。",
                this);
            return false;
        }

        if (targetRenderers == null || targetRenderers.Length == 0)
        {
            Debug.LogError(
                $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」没有配置目标 Renderer。",
                this);
            return false;
        }

        runtimeMaterial = new Material(sourceMaterial)
        {
            name = $"{sourceMaterial.name} ({name} Runtime)",
        };

        hasBaseColor = runtimeMaterial.HasProperty(BaseColorId);
        hasColor = runtimeMaterial.HasProperty(ColorId);
        hasEmissionColor = runtimeMaterial.HasProperty(EmissionColorId);
        hasUseEmission = runtimeMaterial.HasProperty(UseEmissionId);

        for (int i = 0; i < targetRenderers.Length; i++)
        {
            Renderer renderer = targetRenderers[i];
            if (renderer == null)
                continue;

            // 只写 sharedMaterial：这里的材质已经是本中继器独占的运行时副本，
            // 不会通过 renderer.material 再产生额外副本。
            renderer.sharedMaterial = runtimeMaterial;
        }

        return true;
    }

    #endregion

    #region 状态分派与四种表现

    private VisualState ResolveVisualState()
    {
        switch (energyRepeater.EnergyState)
        {
            case EnergyRepeaterState.Energy:
                return energyRepeater.Phase == InteractablePhase.Working
                    ? VisualState.EnergyWorking
                    : VisualState.EnergyWaiting;

            case EnergyRepeaterState.Temporary:
                return VisualState.TemporaryWaiting;

            default:
                return VisualState.EmptyWaiting;
        }
    }

    private void EnterVisualState(VisualState next, bool immediate)
    {
        visualState = next;

        switch (next)
        {
            case VisualState.EmptyWaiting:
                BeginTransition(
                    EmptySample(),
                    immediate ? 0f : visualSettings.emptyBlendDuration);
                break;

            case VisualState.EnergyWorking:
                transitionActive = false;
                // 相位 0.5 对应 PulseFromDark 的白色峰值：
                // 进入 Working 后立即显示白色，再经过一个单程耗时转暗。
                energyWorkingPulsePhase = 0.5f;
                break;

            case VisualState.EnergyWaiting:
                BeginTransition(
                    EnergyWaitingSample(),
                    immediate ? 0f : visualSettings.energySettleBlendDuration);
                break;

            case VisualState.TemporaryWaiting:
                transitionActive = false;
                BeginTemporaryEntry();
                break;
        }
    }

    private void TickVisual(float deltaTime)
    {
        switch (visualState)
        {
            case VisualState.EmptyWaiting:
            case VisualState.EnergyWaiting:
                TickTransition(deltaTime);
                break;

            case VisualState.EnergyWorking:
                TickEnergyWorking(deltaTime);
                break;

            case VisualState.TemporaryWaiting:
                TickTemporary(deltaTime);
                break;
        }
    }

    private void TickEnergyWorking(float deltaTime)
    {
        energyWorkingPulsePhase = Mathf.Repeat(
            energyWorkingPulsePhase +
            deltaTime / (2f * visualSettings.energyWorkingHalfPulseDuration),
            1f);

        float wave = PulseFromDark(energyWorkingPulsePhase);
        lastEnergyWorkingWave = wave;
        currentSample = new ColorSample(
            Color.LerpUnclamped(
                visualSettings.energyWorkingLowBaseColor,
                visualSettings.energyWorkingHighBaseColor,
                wave),
            Color.LerpUnclamped(
                visualSettings.energyWorkingLowEmissionColor,
                visualSettings.energyWorkingHighEmissionColor,
                wave));
    }

    private void TickTemporary(float deltaTime)
    {
        float remaining = energyRepeater.TemporaryEnergyNormalized;
        float lifetimeProgress = 1f - remaining;
        float inverseDecay =
            remaining /
            Mathf.Max(
                0.0001f,
                1f + visualSettings.temporaryDecaySharpness * lifetimeProgress);
        float brightness = Mathf.Lerp(
            visualSettings.temporaryEmptyBrightnessScale,
            1f,
            inverseDecay);
        float overlayWeight = TemporaryBaseColorWeight(lifetimeProgress);

        // 白 / 黑先在线性亮度轴上混合成灰阶基底，再叠加底色。
        Color grayscaleBaseColor = Color.LerpUnclamped(
            visualSettings.temporaryBlackBaseColor,
            visualSettings.temporaryWhiteBaseColor,
            brightness);
        Color mixedBaseColor = Color.LerpUnclamped(
            grayscaleBaseColor,
            visualSettings.temporaryBaseColor,
            overlayWeight);

        currentSample = new ColorSample(
            mixedBaseColor,
            mixedBaseColor * visualSettings.temporaryEmissionIntensity);

        if (visualSettings.temporaryEntryBlendDuration > 0f &&
            temporaryEntryElapsed < visualSettings.temporaryEntryBlendDuration)
        {
            temporaryEntryElapsed += deltaTime;
            currentSample = ColorSample.Lerp(
                temporaryEntrySample,
                currentSample,
                Safe01(
                    temporaryEntryElapsed,
                    visualSettings.temporaryEntryBlendDuration));
        }

        lastTemporaryNormalized = remaining;
        float grayscaleWeight = 1f - overlayWeight;
        lastWhiteWeight = grayscaleWeight * brightness;
        lastBlackWeight = grayscaleWeight * (1f - brightness);
        lastBaseColorWeight = overlayWeight;
    }

    private void BeginTemporaryEntry()
    {
        temporaryEntrySample = currentSample;
        temporaryEntryElapsed = 0f;
    }

    private void BeginTransition(ColorSample target, float duration)
    {
        transitionFrom = currentSample;
        transitionTo = target;
        transitionElapsed = 0f;
        transitionDuration = Mathf.Max(0f, duration);
        transitionActive = true;

        if (transitionDuration <= 0f)
        {
            currentSample = target;
            transitionActive = false;
        }
    }

    private void TickTransition(float deltaTime)
    {
        if (!transitionActive)
            return;

        transitionElapsed += deltaTime;
        float t = Safe01(transitionElapsed, transitionDuration);
        lastTransitionProgress = t;
        currentSample = ColorSample.Lerp(transitionFrom, transitionTo, t);

        if (t >= 1f)
            transitionActive = false;
    }

    private ColorSample EmptySample()
    {
        return new ColorSample(
            visualSettings.emptyBaseColor,
            visualSettings.emptyEmissionColor);
    }

    private ColorSample EnergyWaitingSample()
    {
        return new ColorSample(
            visualSettings.energyWaitingBaseColor,
            visualSettings.energyWaitingEmissionColor);
    }

    private float TemporaryBaseColorWeight(float lifetimeProgress)
    {
        float peakProgress = visualSettings.temporaryBaseColorPeakProgress;

        float normalized = lifetimeProgress <= peakProgress
            ? Safe01(lifetimeProgress, peakProgress)
            : Safe01(1f - lifetimeProgress, 1f - peakProgress);

        return visualSettings.temporaryBaseColorMaxWeight * normalized;
    }

    private static float PulseFromDark(float phase)
    {
        return 1f - Mathf.Abs(phase * 2f - 1f);
    }

    private static float Safe01(float value, float duration)
    {
        return duration <= 0f ? 1f : Mathf.Clamp01(value / duration);
    }

    #endregion

    #region 分级日志

    private void LogStateChange(VisualState previous, VisualState next)
    {
        if (!logAll || !logStateChanges)
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」" +
            $"状态切换：{previous} → {next}｜" +
            $"EnergyState {energyRepeater.EnergyState}，Phase {energyRepeater.Phase}，" +
            $"TemporaryEnergy {energyRepeater.TemporaryEnergy:F2}",
            this);
    }

    private void TickStateLog()
    {
        if (!logAll || Time.unscaledTime < nextLogTime)
            return;

        nextLogTime = Time.unscaledTime + Mathf.Max(0.1f, logIntervalSeconds);

        switch (visualState)
        {
            case VisualState.EmptyWaiting when logEmptyState:
                LogEmptyState();
                break;

            case VisualState.EnergyWorking when logEnergyWorkingState:
                LogEnergyWorkingState();
                break;

            case VisualState.EnergyWaiting when logEnergyWaitingState:
                LogEnergyWaitingState();
                break;

            case VisualState.TemporaryWaiting when logTemporaryState:
                LogTemporaryState();
                break;
        }
    }

    private void LogEmptyState()
    {
        Debug.Log(
            $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」EmptyWaiting｜" +
            $"Base {GetAppliedBaseColor()}，Emission {GetAppliedEmissionColor()}",
            this);
    }

    private void LogEnergyWorkingState()
    {
        Debug.Log(
            $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」EnergyWorking｜" +
            $"Phase {energyWorkingPulsePhase:F3}，Wave {lastEnergyWorkingWave:F3}，" +
            $"Base {GetAppliedBaseColor()}，Emission {GetAppliedEmissionColor()}",
            this);
    }

    private void LogEnergyWaitingState()
    {
        string transition = transitionActive
            ? $"Blend {lastTransitionProgress:F3}"
            : "Settled";

        Debug.Log(
            $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」EnergyWaiting｜" +
            $"{transition}，Base {GetAppliedBaseColor()}，" +
            $"Emission {GetAppliedEmissionColor()}",
            this);
    }

    private void LogTemporaryState()
    {
        float entryProgress = visualSettings.temporaryEntryBlendDuration <= 0f
            ? 1f
            : Safe01(temporaryEntryElapsed, visualSettings.temporaryEntryBlendDuration);

        Debug.Log(
            $"[{nameof(EnergyRepeaterMaterialController)}]「{name}」Temporary｜" +
            $"Energy {energyRepeater.TemporaryEnergy:F2}，" +
            $"Normalized {lastTemporaryNormalized:F3}，" +
            $"Entry {entryProgress:F3}，" +
            $"W/B/Base {lastWhiteWeight:F3}/{lastBlackWeight:F3}/{lastBaseColorWeight:F3}，" +
            $"Base {GetAppliedBaseColor()}，Emission {GetAppliedEmissionColor()}",
            this);
    }

    private Color GetAppliedBaseColor()
    {
        if (runtimeMaterial == null)
            return Color.black;

        if (hasBaseColor)
            return runtimeMaterial.GetColor(BaseColorId);
        if (hasColor)
            return runtimeMaterial.GetColor(ColorId);
        return Color.black;
    }

    private Color GetAppliedEmissionColor()
    {
        return runtimeMaterial != null && hasEmissionColor
            ? runtimeMaterial.GetColor(EmissionColorId)
            : Color.black;
    }

    private void OnValidate()
    {
        logIntervalSeconds = Mathf.Max(0.1f, logIntervalSeconds);
    }

    #endregion

    #region 材质写入（只操作本中继器独立副本）

    private void ApplySample()
    {
        if (runtimeMaterial == null)
            return;

        if (hasBaseColor)
            runtimeMaterial.SetColor(BaseColorId, currentSample.BaseColor);
        else if (hasColor)
            runtimeMaterial.SetColor(ColorId, currentSample.BaseColor);

        if (hasEmissionColor)
        {
            runtimeMaterial.SetColor(
                EmissionColorId,
                currentSample.EmissionColor);
        }

        if (hasUseEmission)
        {
            runtimeMaterial.SetFloat(
                UseEmissionId,
                currentSample.EmissionColor.maxColorComponent > 0.0001f ? 1f : 0f);
        }
    }

    #endregion
}
