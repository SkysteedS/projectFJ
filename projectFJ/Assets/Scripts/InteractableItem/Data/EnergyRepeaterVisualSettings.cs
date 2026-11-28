using UnityEngine;

/// <summary>
/// 固定中继器材质表现参数：四种状态的基础色、自发光、脉冲单程耗时与过渡时间。
/// 本资产只保存共享配置；每个中继器实际修改的材质副本由
/// <see cref="EnergyRepeaterMaterialController"/> 在运行时创建。
/// </summary>
[CreateAssetMenu(
    fileName = "EnergyRepeaterVisualSettings",
    menuName = "ProjectFJ/交互物/中继器表现参数")]
public sealed class EnergyRepeaterVisualSettings : ScriptableObject
{
    [Header("Empty Waiting")]
    [ColorUsage(false, false)]
    public Color emptyBaseColor = new Color(0.01f, 0.01f, 0.012f, 1f);

    [ColorUsage(false, true)]
    public Color emptyEmissionColor = Color.black;

    [Tooltip("进入 EmptyWaiting 时，从当前显示颜色混合到黑色的时长（s）")]
    [Min(0f)] public float emptyBlendDuration = 0.18f;

    [Header("Energy Working：白色 / 黑色闪烁")]
    [ColorUsage(false, false)]
    public Color energyWorkingLowBaseColor = Color.black;

    [ColorUsage(false, true)]
    public Color energyWorkingLowEmissionColor = Color.black;

    [ColorUsage(false, false)]
    public Color energyWorkingHighBaseColor = Color.white;

    [ColorUsage(false, true)]
    public Color energyWorkingHighEmissionColor = new Color(3f, 3f, 3f, 1f);

    [Tooltip("白色 / 黑色闪烁的单程耗时（s）：从黑到白或从白到黑的时间；完整周期是它的 2 倍")]
    [Min(0.01f)] public float energyWorkingHalfPulseDuration = 0.1f;

    [Header("Energy Waiting：稳定白色")]
    [ColorUsage(false, false)]
    public Color energyWaitingBaseColor = Color.white;

    [ColorUsage(false, true)]
    public Color energyWaitingEmissionColor = new Color(1.5f, 1.5f, 1.5f, 1f);

    [Tooltip("从 EnergyWorking 的当前闪烁颜色混合到稳定白色的时长（s）")]
    [Min(0f)] public float energySettleBlendDuration = 0.1f;

    [Header("Temporary Waiting：线性三色衰减")]
    [ColorUsage(false, false)]
    public Color temporaryWhiteBaseColor = Color.white;

    [ColorUsage(false, false)]
    public Color temporaryBlackBaseColor = Color.black;

    [ColorUsage(false, false)]
    public Color temporaryBaseColor = new Color(0.1f, 0.65f, 1f, 1f);

    [Tooltip("Temporary 最终混合颜色的 HDR 发光强度；0 = 完全不发光")]
    [Min(0f)] public float temporaryEmissionIntensity = 1f;

    [Tooltip("进入 Temporary 时，从当前颜色快速混合到亮色基底的时长（s）")]
    [Min(0f)] public float temporaryEntryBlendDuration = 0.08f;

    [Tooltip("临时能量接近 0 时，灰阶基底保留的白色比例；1 = 始终最高，0 = 耗尽时纯黑")]
    [Range(0f, 1f)] public float temporaryEmptyBrightnessScale = 0f;

    [Tooltip("Temporary 衰减曲线强度：越大，前段下降越陡、后段越平缓")]
    [Min(0f)] public float temporaryDecaySharpness = 3f;

    [Tooltip("临时底色权重达到最大值时的生命周期进度；0.2 = 进入 Temporary 后经过 20% 生命周期")]
    [Range(0.01f, 0.99f)] public float temporaryBaseColorPeakProgress = 0.2f;

    [Tooltip("临时底色在峰值处占最终颜色的最大权重；其余权重留给白色 / 黑色灰阶基底")]
    [Range(0f, 1f)] public float temporaryBaseColorMaxWeight = 0.6f;

    private void OnValidate()
    {
        emptyBlendDuration = Mathf.Max(0f, emptyBlendDuration);
        energyWorkingHalfPulseDuration = Mathf.Max(0.01f, energyWorkingHalfPulseDuration);
        energySettleBlendDuration = Mathf.Max(0f, energySettleBlendDuration);
        temporaryEmissionIntensity = Mathf.Max(0f, temporaryEmissionIntensity);
        temporaryEntryBlendDuration = Mathf.Max(0f, temporaryEntryBlendDuration);
        temporaryEmptyBrightnessScale = Mathf.Clamp01(temporaryEmptyBrightnessScale);
        temporaryDecaySharpness = Mathf.Max(0f, temporaryDecaySharpness);
        temporaryBaseColorPeakProgress = Mathf.Clamp(temporaryBaseColorPeakProgress, 0.01f, 0.99f);
        temporaryBaseColorMaxWeight = Mathf.Clamp01(temporaryBaseColorMaxWeight);
    }
}
