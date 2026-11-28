using UnityEngine;

/// <summary>
/// Fixed-defense navigation target. It owns the flow-field identity and forwards hostile hits
/// to the referenced <see cref="FixedDefenseWork"/> business state.
/// </summary>
[DisallowMultipleComponent]
[AddComponentMenu("Scene/Flow Field/Fixed Defense Enemy Target")]
public sealed class FixedDefenseEnemyTarget : FlowFieldTargetProvider, ITarget
{
    [Header("引用")]
    [SerializeField] private FixedDefenseWork defenseWork;
    private bool warnedMissingWork;

    public FixedDefenseWork DefenseWork
    {
        get { return defenseWork; }
    }

    private void Awake()
    {
        if (defenseWork == null) defenseWork = GetComponent<FixedDefenseWork>();
    }

    public void ReceiveDamage(GameObject source, float damage)
    {
        if (defenseWork == null) defenseWork = GetComponent<FixedDefenseWork>();
        if (defenseWork != null)
        {
            defenseWork.ApplyDamage(damage);
            return;
        }
        if (warnedMissingWork) return;
        warnedMissingWork = true;
        if (enableLogs) FlowLog.Warning(enableLogs,
            "Flow.Warning",
            "FixedDefenseEnemyTarget is missing FixedDefenseWork; damage ignored.", this);
    }

    /// <summary>
    /// 机枪塔数据存在时 Valid=true；Attackable 直接映射
    /// <see cref="FixedDefenseWork.CanBeDamaged"/>。因此通常只有 Working 可被选择，
    /// Ready/Unready 或已失效设施不会被 AI 用零分继续参与候选。
    /// </summary>
    public EnemyTargetStatus GetEnemyTargetStatus()
    {
        if (defenseWork == null) defenseWork = GetComponent<FixedDefenseWork>();
        if (defenseWork == null)
            return ApplyTargetQueryGate(
                new EnemyTargetStatus(false, false, 0f, 0f));

        return ApplyTargetQueryGate(
            new EnemyTargetStatus(
                true,
                defenseWork.CanBeDamaged,
                defenseWork.CurrentHealth,
                defenseWork.MaxHealth));
    }
}
