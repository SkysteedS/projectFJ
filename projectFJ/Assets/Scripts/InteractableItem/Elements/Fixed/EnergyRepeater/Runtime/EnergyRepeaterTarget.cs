using UnityEngine;

/// <summary>
/// 固定中继器的怪物导航目标适配器。
///
/// - 目标身份由 <see cref="FlowFieldTargetProvider"/> 提供；
/// - 只有 TemporaryWaiting 对外表现为可导航、可受伤目标；
/// - 怪物伤害通过 <see cref="EnergyRepeaterWork.TryApplyTemporaryDamage"/> 扣减临时能量；
/// - 仅当怪物伤害使临时能量归零时，分发本组件自己的关卡流程事件。
/// </summary>
[DisallowMultipleComponent]
[AddComponentMenu("Scene/Flow Field/Energy Repeater Enemy Target")]
public sealed class EnergyRepeaterTarget : FlowFieldTargetProvider, ITarget
{
    [Header("引用")]
    [Tooltip("接收怪物伤害并维护临时能量的中继器 Work")]
    [SerializeField] private EnergyRepeaterWork energyRepeater;

    [Header("关卡流程")]
    [Tooltip("怪物伤害使临时能量归零后，由本目标分发自己的事件 ID")]
    [SerializeField] private LevelFlowController levelFlowController;

    [Tooltip("怪物伤害将 TemporaryWaiting 打到 EmptyWaiting 时调用的事件 ID")]
    [SerializeField] private string TemporaryEnergyDepletedEventID;

    [Header("日志细分（总开关使用上方日志 enableLogs）")]
    [SerializeField] private bool logDamage = true;
    [SerializeField] private bool logUnavailableHits = true;

    private bool warnedMissingWork;
    private bool warnedMissingLevelFlow;
    private bool warnedMissingEventId;

    private void Awake()
    {
        if (energyRepeater == null)
            energyRepeater = GetComponent<EnergyRepeaterWork>();
    }

    /// <summary>
    /// 中继器可以读取时返回 Valid；只有 TemporaryWaiting 且仍有血量时 Attackable=true。
    /// 非 TemporaryWaiting 返回零血量且不可攻击，但流场注册与 AI 目标身份保持不变。
    /// </summary>
    public EnemyTargetStatus GetEnemyTargetStatus()
    {
        ResolveWorkReference();
        if (energyRepeater == null)
            return ApplyTargetQueryGate(
                new EnemyTargetStatus(false, false, 0f, 0f));

        if (!energyRepeater.IsTemporaryWaiting)
            return ApplyTargetQueryGate(
                new EnemyTargetStatus(true, false, 0f, 0f));

        float health = energyRepeater.TemporaryEnergy;
        float maxHealth = energyRepeater.TemporaryEnergyMax;
        return ApplyTargetQueryGate(
            new EnemyTargetStatus(
                true,
                health > 0f && maxHealth > 0f,
                health,
                maxHealth));
    }

    /// <summary>怪物骨骼近战命中入口；非 TemporaryWaiting 的命中直接忽略。</summary>
    public void ReceiveDamage(GameObject source, float damage)
    {
        ResolveWorkReference();
        if (energyRepeater == null)
        {
            WarnMissingWork();
            return;
        }

        if (!energyRepeater.IsTemporaryWaiting)
        {
            if (enableLogs && logUnavailableHits)
            {
                Debug.Log(
                    $"[{nameof(EnergyRepeaterTarget)}]「{name}」忽略怪物命中：" +
                    $"State {energyRepeater.EnergyState}，Phase {energyRepeater.Phase}，" +
                    $"Damage {damage:F2}，Source {SourceName(source)}",
                    this);
            }
            return;
        }

        float before = energyRepeater.TemporaryEnergy;
        if (!energyRepeater.TryApplyTemporaryDamage(damage, out bool depleted))
            return;

        if (enableLogs && logDamage)
        {
            Debug.Log(
                $"[{nameof(EnergyRepeaterTarget)}]「{name}」怪物命中：" +
                $"Damage {damage:F2}，Temp {before:F2} → " +
                $"{energyRepeater.TemporaryEnergy:F2}，Depleted {depleted}，" +
                $"Source {SourceName(source)}",
                this);
        }

        if (depleted)
            DispatchDepletedEvent();
    }

    private void DispatchDepletedEvent()
    {
        if (string.IsNullOrWhiteSpace(TemporaryEnergyDepletedEventID))
        {
            WarnMissingEventId();
            return;
        }

        if (levelFlowController == null)
        {
            WarnMissingLevelFlow();
            return;
        }

        levelFlowController.Invoke(TemporaryEnergyDepletedEventID);

        if (enableLogs)
        {
            Debug.Log(
                $"[{nameof(EnergyRepeaterTarget)}]「{name}」临时能量被怪物打空：" +
                $"分发「{TemporaryEnergyDepletedEventID}」",
                this);
        }
    }

    private void ResolveWorkReference()
    {
        if (energyRepeater == null)
            energyRepeater = GetComponent<EnergyRepeaterWork>();
    }

    private void WarnMissingWork()
    {
        if (warnedMissingWork) return;
        warnedMissingWork = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnergyRepeaterTarget)}]「{name}」未指派 EnergyRepeaterWork：" +
                "怪物伤害被忽略。",
                this);
        }
    }

    private void WarnMissingLevelFlow()
    {
        if (warnedMissingLevelFlow) return;
        warnedMissingLevelFlow = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnergyRepeaterTarget)}]「{name}」未指派 LevelFlowController：" +
                $"事件「{TemporaryEnergyDepletedEventID}」不会分发。",
                this);
        }
    }

    private void WarnMissingEventId()
    {
        if (warnedMissingEventId) return;
        warnedMissingEventId = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnergyRepeaterTarget)}]「{name}」" +
                "未配置 TemporaryEnergyDepletedEventID。",
                this);
        }
    }

    private static string SourceName(GameObject source)
    {
        return source != null ? source.name : "null";
    }
}
