using UnityEngine;

/// <summary>
/// 固定中继器的玩家线弹受击适配器。
///
/// - 显式引用 <see cref="EnergyRepeaterWork"/> 与关卡流程控制器；
/// - 只在 Work 接受临时能量写入后分发本组件自己的 <see cref="HitRepeaterEventID"/>；
/// - 不触发 Work 的 GetEnergy / EnergySettle / EnergyLost 关卡事件；
/// - 不判断材质，材质控制器通过 Work 的重置版本自行重播 Temporary 入场混合。
/// </summary>
[DisallowMultipleComponent]
public sealed class EnergyRepeaterBulletReceiver : MonoBehaviour, IBulletHitReceiver
{
    [Header("交互引用")]
    [Tooltip("受击后写入临时能量的中继器 Work")]
    [SerializeField] private EnergyRepeaterWork energyRepeater;

    [Header("关卡流程")]
    [Tooltip("射击成功重置 / 进入 Temporary 后，由本接收器分发自己的事件 ID")]
    [SerializeField] private LevelFlowController levelFlowController;

    [SerializeField] private string HitRepeaterEventID;

    [Header("关卡流程")]
    [InspectorName("Enable Receiver")]
    [Tooltip("关卡流程开关：关闭时即使子弹带 Power，也不会写入中继器或分发命中事件；可按关卡或阶段实例化配置")]
    [SerializeField] private bool enableReceiver = true;

    [Header("日志")]
    [SerializeField] private bool enableLogs = false;

    private bool warnedMissingRepeater;
    private bool warnedMissingLevelFlow;
    private bool warnedMissingEventId;

    /// <summary>
    /// 玩家线弹命中中继器碰撞体。只有 Work 接受临时能量写入后才分发命中事件；
    /// Energy 状态（已有真实能源）会被 Work 拒绝，不产生任何事件。
    /// </summary>
    public void OnBulletHit(in RaycastHit hit, float damage, bool power)
    {
        if (!enableReceiver || !power)
            return;

        if (energyRepeater == null)
        {
            WarnMissingRepeater();
            return;
        }

        if (!energyRepeater.TryApplyTemporaryEnergy())
            return;

        DispatchHitEvent();
    }

    private void DispatchHitEvent()
    {
        if (string.IsNullOrWhiteSpace(HitRepeaterEventID))
        {
            WarnMissingEventId();
            return;
        }

        if (levelFlowController == null)
        {
            WarnMissingLevelFlow();
            return;
        }

        levelFlowController.Invoke(HitRepeaterEventID);

        if (enableLogs)
        {
            Debug.Log(
                $"[{nameof(EnergyRepeaterBulletReceiver)}]「{name}」玩家线弹命中：" +
                $"临时能量已重置，分发「{HitRepeaterEventID}」",
                this);
        }
    }

    private void WarnMissingRepeater()
    {
        if (warnedMissingRepeater) return;
        warnedMissingRepeater = true;
        Debug.LogWarning(
            $"[{nameof(EnergyRepeaterBulletReceiver)}]「{name}」未指派 EnergyRepeaterWork。",
            this);
    }

    private void WarnMissingLevelFlow()
    {
        if (warnedMissingLevelFlow) return;
        warnedMissingLevelFlow = true;
        Debug.LogWarning(
            $"[{nameof(EnergyRepeaterBulletReceiver)}]「{name}」未指派 LevelFlowController：" +
            $"事件「{HitRepeaterEventID}」不会分发。",
            this);
    }

    private void WarnMissingEventId()
    {
        if (warnedMissingEventId) return;
        warnedMissingEventId = true;
        Debug.LogWarning(
            $"[{nameof(EnergyRepeaterBulletReceiver)}]「{name}」未配置 HitRepeaterEventID。",
            this);
    }
}
