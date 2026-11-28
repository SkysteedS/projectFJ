using System;
using UnityEngine;

/// <summary>
/// 固定防御设施的业务状态。`Waiting` 不属于防御状态机：
/// 交互系统内部的 Waiting 只表示“当前正被玩家选中”，不会驱动防御 AI 切换状态。
/// </summary>
public enum FixedDefenseState
{
    /// <summary>不可交互、不可受伤，正在恢复耐久。</summary>
    Unready = 0,

    /// <summary>可交互、不可受伤；不执行防御任务。</summary>
    Ready = 1,

    /// <summary>不可交互、可受伤；防御 AI 只在此时运行。无目标时 AI 停滞，不切状态。</summary>
    Working = 2,
}

/// <summary>
/// 固定防御设施的外层有限状态机。
///
/// 业务状态只有 <see cref="FixedDefenseState"/> 的三个值：
/// - `Ready`：可交互，不执行防御任务，不可受伤；
/// - `Working`：已启动，可受伤，每帧执行 <see cref="TickDefenseTask"/>，不可交互；
/// - `Unready`：不可交互、不可受伤，每帧恢复生命值；满血且满足可选的能源连接条件后回 `Ready`。
///
/// 能源连接是可选分支：
/// - 未配置中继器时保持原有独立状态机；
/// - 配置中继器后，`Unready → Ready` 还要求中继器为 `EnergyWaiting`；
/// - `Working` 可由真实能源或临时能量维持，只有能源完全为空时才强制回到 `Unready`。
///
/// 基类 <see cref="InteractablePhase.Waiting"/> 仍可能由交互系统内部产生，但它不改变本类的
/// <see cref="DefenseState"/>，也不构成独立的防御状态。
///
/// `Ready` 仍会调用固定交互物基类的 <see cref="FixedInteractableWork.TickDetection"/>：
/// 它是“可被玩家选中交互”的检测，不属于防御任务。真正的防御任务只放在 `Working`。
/// </summary>
public class FixedDefenseWork : FixedInteractableWork
{
    #region 数值资产与运行时状态

    [Header("数值资产")]
    [SerializeField] private FixedDefenseSettings settings;

    [Header("能源连接（可选）")]
    [Tooltip("留空时保持原有独立机枪塔流程；配置后，启动需要中继器 EnergyWaiting，运行可由 Energy / Temporary 维持")]
    [SerializeField] private EnergyRepeaterWork energyRepeater;

    [Header("日志")]
    [SerializeField] private bool logStateWarnings = true;
    [Tooltip("开：玩家交互使防御设施进入 Working 时输出一条日志")]
    [SerializeField] private bool logInteractionToWorking = true;
    [Tooltip("开：能源门槛导致状态变化时输出一条日志")]
    [SerializeField] private bool logEnergyGateChanges = true;

    private float currentHealth;
    private bool warnedMissingSettings;
    private bool hasConfiguredEnergyConnection;

    /// <summary>当前防御业务状态；刻意不与池契约的 <see cref="InteractableWork.State"/> 同名。</summary>
    public FixedDefenseState DefenseState { get; private set; } = FixedDefenseState.Unready;

    /// <summary>当前数值资产；Prefab 上统一引用同一个 ScriptableObject。</summary>
    public FixedDefenseSettings Settings => settings;

    /// <summary>当前生命值（运行时状态；只在本组件内修改）。</summary>
    public float CurrentHealth => currentHealth;

    /// <summary>最大生命值；未配资产时为 0。</summary>
    public float MaxHealth => settings != null ? settings.maxHealth : 0f;

    /// <summary>只有业务状态为 Working 时可以受伤。</summary>
    public bool CanBeDamaged => DefenseState == FixedDefenseState.Working && currentHealth > 0f;

    /// <summary>固定防御设施开火一次造成的耐久损耗。</summary>
    public float DurabilityCostPerShot => settings != null ? settings.durabilityCostPerShot : 0f;

    /// <summary>当前连接的中继器；未配置时为空。</summary>
    public EnergyRepeaterWork EnergyRepeater => energyRepeater;

    /// <summary>是否在初始化时配置了能源连接。配置后引用失效按“无能源”处理。</summary>
    public bool HasEnergyConnection => hasConfiguredEnergyConnection;

    /// <summary>启动门槛：无连接，或连接中继器处于稳定 EnergyWaiting。</summary>
    public bool CanStartFromEnergy =>
        !hasConfiguredEnergyConnection ||
        (energyRepeater != null && energyRepeater.IsEnergyWaiting);

    /// <summary>运行维持门槛：无连接，或中继器仍有真实 / 临时能量。</summary>
    public bool CanMaintainFromEnergy =>
        !hasConfiguredEnergyConnection ||
        (energyRepeater != null &&
         energyRepeater.EnergyState != EnergyRepeaterState.Empty);

    /// <summary>生命值变化通知：参数为当前值、最大值。</summary>
    public event Action<float, float> HealthChanged;

    #endregion

    #region Unity 生命周期与状态机

    /// <summary>
    /// 缓存宿主引用并初始化生命值。无能源连接时保持原有的开局 Ready；配置连接后，
    /// 只有中继器已处于 EnergyWaiting 才能进入 Ready，否则停在不损失血量的 Unready。
    /// 若数值资产缺失则停在 Unready，禁止交互、受伤和恢复。
    /// </summary>
    protected override void Awake()
    {
        base.Awake();

        if (settings == null)
        {
            WarnMissingSettings();
            return;
        }

        hasConfiguredEnergyConnection = energyRepeater != null;
        currentHealth = MaxHealth;

        if (CanStartFromEnergy)
        {
            DefenseState = FixedDefenseState.Ready;
            MarkReady();
        }
        else
        {
            LogEnergyGateChange(
                $"初始化保持 Unready：连接中继器「{RepeaterName()}」" +
                $"尚未进入 EnergyWaiting（{DescribeRepeaterEnergy()}）");
        }
    }

    /// <summary>
    /// 防御业务状态分派。通用交互检测已由 <see cref="FixedInteractableWork.Tick"/> 统一处理：
    /// - Ready：检测后在业务侧保持待命；
    /// - Working：运行防御任务；
    /// - Unready：运行耐久恢复。
    /// </summary>
    protected override void TickFixed(float deltaTime, IInteractor interactor)
    {
        if (DefenseState == FixedDefenseState.Ready && !CanStartFromEnergy)
        {
            EnterUnreadyFromEnergyGate(
                $"Ready 失去稳定能源（{DescribeRepeaterEnergy()}）");
            return;
        }

        if (DefenseState == FixedDefenseState.Working && !CanMaintainFromEnergy)
        {
            EnterUnreadyFromEnergyGate(
                $"Working 能源耗尽（{DescribeRepeaterEnergy()}）");
            return;
        }

        switch (DefenseState)
        {
            case FixedDefenseState.Unready:
                TickRecovery(deltaTime);
                break;

            case FixedDefenseState.Ready:
                break;

            case FixedDefenseState.Working:
                TickDefenseTask(deltaTime);
                break;
        }
    }

    /// <summary>
    /// 玩家交互入口：只在业务 Ready 接受（此时基类交互相位可能是 Ready 或 Waiting），
    /// 并原子地进入 Working。
    /// Working 之后的再次请求会被拒绝；管理器本身也只会在 Waiting 列表里转发目标。
    /// </summary>
    public override bool RequestInteract(IInteractor interactor)
    {
        if (settings == null)
        {
            WarnMissingSettings();
            return false;
        }

        if (DefenseState != FixedDefenseState.Ready || !CanStartFromEnergy)
            return false;

        DefenseState = FixedDefenseState.Working;
        MarkWorking();

        if (logInteractionToWorking)
        {
            if (enableLogs) Debug.Log($"[{nameof(FixedDefenseWork)}]「{name}」交互触发：Ready → Working" +
                      $"（HP {currentHealth:F1}/{MaxHealth:F1}）", this);
        }

        return true;
    }

    /// <summary>Working 扩展缝，当前留空；独立 AI 组件通过 DefenseState 观察工作状态。</summary>
    protected virtual void TickDefenseTask(float deltaTime) { }

    #endregion

    #region 耐久与恢复

    /// <summary>
    /// 施加伤害：只有 Working 接受。生命值归零时调用一次停用缝并进入 Unready。
    /// </summary>
    /// <returns>本次伤害是否被接受。</returns>
    public bool ApplyDamage(float damage)
    {
        if (!CanBeDamaged) return false;
        if (damage <= 0f || float.IsNaN(damage) || float.IsInfinity(damage)) return false;

        currentHealth = Mathf.Max(0f, currentHealth - damage);

        if (currentHealth <= 0f)
        {
            DefenseState = FixedDefenseState.Unready;
            MarkUnready();
            OnDefenseDisabled();
        }

        HealthChanged?.Invoke(currentHealth, MaxHealth);
        return true;
    }

    /// <summary>
    /// 防御设施主动损耗耐久（当前用于开火磨损）。语义与受伤一致：
    /// 只有 Working 接受；归零后进入 Unready 休眠。
    /// </summary>
    public bool ConsumeDurability(float amount) => ApplyDamage(amount);

    /// <summary>进入 Unready 后的恢复 Tick；满血且满足能源启动门槛后回到 Ready。</summary>
    private void TickRecovery(float deltaTime)
    {
        if (settings == null || deltaTime <= 0f) return;

        float maxHealth = Mathf.Max(0.01f, settings.maxHealth);
        if (currentHealth >= maxHealth)
        {
            currentHealth = maxHealth;
            TryEnterReadyFromRecovery();
            return;
        }

        float recoveryRate = Mathf.Max(0f, settings.healthRecoveryPerSecond);
        if (recoveryRate <= 0f) return;

        currentHealth = Mathf.Min(maxHealth, currentHealth + recoveryRate * deltaTime);
        HealthChanged?.Invoke(currentHealth, maxHealth);

        if (currentHealth >= maxHealth)
            TryEnterReadyFromRecovery();
    }

    private void TryEnterReadyFromRecovery()
    {
        if (!CanStartFromEnergy)
        {
            LogEnergyGateChange(
                $"血量已恢复但保持 Unready：连接中继器「{RepeaterName()}」" +
                $"尚未进入 EnergyWaiting（{DescribeRepeaterEnergy()}）");
            return;
        }

        DefenseState = FixedDefenseState.Ready;
        MarkReady();
        LogEnergyGateChange("恢复完成且能源稳定：Unready → Ready");
    }

    private void EnterUnreadyFromEnergyGate(string reason)
    {
        FixedDefenseState previous = DefenseState;
        DefenseState = FixedDefenseState.Unready;
        MarkUnready();
        if (previous == FixedDefenseState.Working)
            OnDefenseDisabled();

        LogEnergyGateChange($"{previous} → Unready，血量保持 {currentHealth:F1}/{MaxHealth:F1}；{reason}");
    }

    private string DescribeRepeaterEnergy()
    {
        if (energyRepeater == null)
            return "引用失效";

        return $"State={energyRepeater.EnergyState}, Phase={energyRepeater.Phase}";
    }

    private string RepeaterName()
    {
        return energyRepeater != null ? energyRepeater.name : "null";
    }

    private void LogEnergyGateChange(string detail)
    {
        if (!logEnergyGateChanges || !enableLogs)
            return;

        Debug.Log($"[{nameof(FixedDefenseWork)}]「{name}」能源门槛｜{detail}", this);
    }

    /// <summary>Working 因耐久归零或能源耗尽而中断时的扩展缝；表现层可在这里响应停用。</summary>
    protected virtual void OnDefenseDisabled() { }

    #endregion

    #region 开发期告警

    private void WarnMissingSettings()
    {
        if (!logStateWarnings || warnedMissingSettings) return;
        warnedMissingSettings = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(FixedDefenseWork)}]「{name}」未指派 FixedDefenseSettings：" +
                         "保持 Unready，不参与交互、受伤与恢复。", this);
    }

    #endregion
}
