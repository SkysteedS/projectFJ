using System;
using UnityEngine;

/// <summary>
/// 固定中继器的能源业务状态。交互相位仍由 <see cref="InteractablePhase"/> 独立维护；
/// 本枚举只描述中继器当前持有哪种能量。
/// </summary>
public enum EnergyRepeaterState
{
    /// <summary>没有真实能源，也没有临时能量。</summary>
    Empty = 0,

    /// <summary>持有场上唯一的真实能源。</summary>
    Energy = 1,

    /// <summary>真实能源已交给玩家，中继器仅剩正在流失的临时能量。</summary>
    Temporary = 2,
}

/// <summary>
/// 固定中继器：交互流程与能源权威状态。
///
/// - `Empty*Waiting`：玩家携带真实能源时存入，进入 `Energy*Working`；
/// - `Energy*Working`：分发 `GetEnergyEventID`，等待配置时长后进入 `Energy*Waiting`；
/// - `Energy*Waiting`：稳定持有真实能源；玩家空手取走时进入 `Temporary*Waiting`；
/// - `Temporary*Waiting`：临时能量按秒流失到 0 后回到 `Empty`。
///
/// 玩家真实能源通过 <see cref="IEnergyCarrier"/> 转移；临时能量不属于真实能源。
/// 表现、怪物 Target 与射击交互均由外部脚本单向依赖本组件，本组件不反向引用它们。
/// 数值参数直接配置在本组件的 Inspector。
/// </summary>
[DisallowMultipleComponent]
public sealed class EnergyRepeaterWork : FixedInteractableWork
{
    #region Inspector 与运行时状态

    [Header("关卡流程")]
    [Tooltip("关卡流程事件分发器；未指派时状态照常推进，但不会分发事件")]
    [SerializeField] private LevelFlowController levelFlowController;

    [Tooltip("Empty / Temporary 存入真实能源、进入 EnergyWorking 时调用的关卡流程事件 ID")]
    [SerializeField] private string GetEnergyEventID;

    [Tooltip("EnergyWorking 结束、进入 EnergyWaiting 时调用的关卡流程事件 ID")]
    [SerializeField] private string EnergySettleEventID;

    [Tooltip("EnergyWaiting 取走真实能源、进入 TemporaryWaiting 时调用的关卡流程事件 ID")]
    [SerializeField] private string EnergyLostEventID;

    [Header("交互限制")]
    [SerializeField, Tooltip("关闭后仍保留真实能源，但玩家不能进入取能交互。")]
    private bool allowRealEnergyWithdrawal = true;

    [Header("中继器数值")]
    [Tooltip("该中继器每次可提供的独立真实能源数量")]
    [Min(0f)] [SerializeField] private float realEnergyAmount = 10f;

    [Tooltip("Empty → Energy 的 Working 阶段持续时间（s）")]
    [Min(0f)] [SerializeField] private float energyWorkingDuration = 3f;

    [Tooltip("进入 Temporary 时设置的初始临时能量")]
    [Min(0f)] [SerializeField] private float temporaryEnergyInitialValue = 5f;

    [Tooltip("Temporary 每秒流失的临时能量")]
    [Min(0.0001f)] [SerializeField] private float temporaryEnergyDrainPerSecond = 1f;

    [Header("日志细分（总开关使用上方 enableLogs）")]
    [SerializeField] private bool logLifecycle = true;
    [SerializeField] private bool logStateChanges = true;
    [SerializeField] private bool logInteractionRequests = true;
    [SerializeField] private bool logEnergyTransfers = true;
    [SerializeField] private bool logEnergyWorkingProgress = true;
    [SerializeField] private bool logTemporaryEnergy = true;
    [SerializeField] private bool logFlowEvents = true;
    [Min(0.1f)] [SerializeField] private float temporaryEnergyLogInterval = 1f;

    private EnergyRepeaterState energyState = EnergyRepeaterState.Empty;
    private float storedRealEnergy;
    private float energyWorkingRemaining;
    private float temporaryEnergy;
    private int temporaryEnergyResetVersion;

    private bool warnedMissingLevelFlow;
    private bool warnedMissingCarrier;
    private bool warnedMissingGetEnergyId;
    private bool warnedMissingEnergySettleId;
    private bool warnedMissingEnergyLostId;
    private float nextTemporaryEnergyLogTime;

    #endregion

    #region 对外只读与外部更新入口

    /// <summary>当前能源业务状态；只由本组件写入。</summary>
    public EnergyRepeaterState EnergyState => energyState;

    /// <summary>
    /// 业务语义上的 EnergyWaiting：能源轴为 Energy，且真实能源交接不在 Working。
    /// 底层交互相位可以是 Ready 或 Waiting；Ready 不是能源业务相位。
    /// </summary>
    public bool IsEnergyWaiting =>
        energyState == EnergyRepeaterState.Energy &&
        Phase != InteractablePhase.Working;

    /// <summary>中继器保存的真实能源值；仅在 Energy 状态下大于 0。</summary>
    public float StoredRealEnergy => storedRealEnergy;

    /// <summary>当前临时能量；仅在 Temporary 状态下大于 0。</summary>
    public float TemporaryEnergy => temporaryEnergy;

    /// <summary>临时能量的配置初始值，也作为怪物目标血量的 MaxHealth。</summary>
    public float TemporaryEnergyMax => temporaryEnergyInitialValue;

    /// <summary>
    /// 业务语义上的 TemporaryWaiting。Temporary 只会处于 Waiting，
    /// 但仍显式校验交互相位，避免未来新增 Working 子阶段时误进入目标候选。
    /// </summary>
    public bool IsTemporaryWaiting =>
        energyState == EnergyRepeaterState.Temporary &&
        Phase != InteractablePhase.Working;

    /// <summary>
    /// 临时能量被外部重置的次数。每次射击成功写入最大值都会递增，
    /// 供表现脚本检测“重新执行 Temporary 入场混合”，本组件本身不分发刷新事件。
    /// </summary>
    public int TemporaryEnergyResetVersion => temporaryEnergyResetVersion;

    /// <summary>临时能量相对于初始值的比例，范围 [0, 1]，供表现脚本只读使用。</summary>
    public float TemporaryEnergyNormalized =>
        temporaryEnergyInitialValue <= 0f
            ? 0f
            : Mathf.Clamp01(temporaryEnergy / temporaryEnergyInitialValue);

    public bool AllowRealEnergyWithdrawal =>
        allowRealEnergyWithdrawal;

    /// <summary>
    /// 由关卡流程控制真实能源取出。关闭时立即退出 Waiting，
    /// 后续检测也不会重新进入 Waiting/交互聚合列表。
    /// </summary>
    public void SetRealEnergyWithdrawalEnabled(bool enabled)
    {
        allowRealEnergyWithdrawal = enabled;
        if (!enabled &&
            energyState == EnergyRepeaterState.Energy &&
            Phase == InteractablePhase.Waiting)
        {
            MarkReady();
        }
    }

    public void EnableRealEnergyWithdrawal()
    {
        SetRealEnergyWithdrawalEnabled(true);
    }

    public void DisableRealEnergyWithdrawal()
    {
        SetRealEnergyWithdrawalEnabled(false);
    }

    /// <summary>能源业务状态变化后触发；同状态内刷新临时能量不重复触发。</summary>
    public event Action<EnergyRepeaterState> EnergyStateChanged;

    /// <summary>
    /// 玩家射击交互的临时能量入口：把临时能量重置到配置的固定初始值。
    ///
    /// 真实能源在中继器内时返回 false，避免临时能量覆盖唯一的真实能源。
    /// 本组件不判断子弹来源，也不接入子弹命中链；调用方负责完成来源检查。
    /// </summary>
    public bool TryApplyTemporaryEnergy()
    {
        if (energyState == EnergyRepeaterState.Energy)
        {
            LogEnergyTransfer(
                "临时充能被拒绝",
                "中继器持有真实能源");
            return false;
        }

        SetTemporaryEnergy(temporaryEnergyInitialValue);
        SetEnergyState(EnergyRepeaterState.Temporary);
        temporaryEnergyResetVersion++;
        LogEnergyTransfer(
            "临时充能写入",
            $"Max {temporaryEnergyInitialValue:F2}，" +
            $"ResetVersion {temporaryEnergyResetVersion}");
        return true;
    }

    /// <summary>
    /// 怪物攻击入口：仅在 TemporaryWaiting 接受伤害，并按伤害量扣减临时能量。
    /// 本方法不向关卡流程分发事件；调用方通过 depleted 判断本次伤害是否造成归零，
    /// 再由对应外部组件分发它自己的事件。
    /// </summary>
    public bool TryApplyTemporaryDamage(float damage, out bool depleted)
    {
        depleted = false;
        if (!IsTemporaryWaiting || !(damage > 0f) || !(temporaryEnergy > 0f))
            return false;

        float before = temporaryEnergy;
        SetTemporaryEnergy(Mathf.Max(0f, temporaryEnergy - damage));
        depleted = temporaryEnergy <= 0f;
        if (depleted)
            SetEnergyState(EnergyRepeaterState.Empty);

        LogEnergyTransfer(
            "怪物伤害",
            $"Temp {before:F2} → {temporaryEnergy:F2}，Damage {damage:F2}，" +
            $"Depleted {depleted}");
        return true;
    }

    /// <summary>
    /// 正式业务入口：直接强制进入 EnergyWaiting，并把真实能源恢复为配置量。
    ///
    /// 该入口用于关卡流程主动重置某个固定中继器，不模拟玩家存入流程，因此：
    /// - 不进入 EnergyWorking；
    /// - 不分发 GetEnergyEventID / EnergySettleEventID；
    /// - 清空 Temporary 能量与所有 Working 计时。
    /// </summary>
    public void ForceEnergyWaiting()
    {
        TryForceEnergyWaiting();
    }

    /// <summary>
    /// 带成功结果的程序化入口。UnityEvent 不显示返回 bool 的方法，
    /// Inspector 接线请使用无参无返回值的 <see cref="ForceEnergyWaiting"/>。
    /// </summary>
    public bool TryForceEnergyWaiting()
    {
        if (!(realEnergyAmount > 0f))
        {
            LogEnergyTransfer(
                "强制 EnergyWaiting 被拒绝",
                $"realEnergyAmount 无效 {realEnergyAmount:F2}");
            return false;
        }

        storedRealEnergy = realEnergyAmount;
        energyWorkingRemaining = 0f;
        SetTemporaryEnergy(0f);
        MarkReady();
        SetEnergyState(EnergyRepeaterState.Energy);

        LogEnergyTransfer(
            "强制 EnergyWaiting",
            $"Real {storedRealEnergy:F2}，Temp 0.00，Phase {Phase}");
        return true;
    }

    #endregion

    #region Unity 生命周期与 Tick

    /// <summary>初始化空能源状态；数值资产有效时开放交互检测。</summary>
    protected override void Awake()
    {
        base.Awake();

        storedRealEnergy = 0f;
        energyWorkingRemaining = 0f;
        temporaryEnergy = 0f;
        energyState = EnergyRepeaterState.Empty;

        LogLifecycle(
            $"初始化：State {energyState}，Phase {Phase}，" +
            $"RealAmount {realEnergyAmount:F2}，" +
            $"Temp {temporaryEnergyInitialValue:F2}/" +
            $"{temporaryEnergyDrainPerSecond:F2}每秒");
        MarkReady();
    }

    /// <summary>
    /// 业务 Tick：EnergyWorking 计时并完成真实能源交接；Temporary 按固定速率流失临时能量。
    /// 通用交互检测已由 <see cref="FixedInteractableWork"/> 在调用本方法前完成。
    /// </summary>
    protected override void TickFixed(float deltaTime, IInteractor interactor)
    {
        switch (energyState)
        {
            case EnergyRepeaterState.Energy:
                TickEnergyWorking(deltaTime);
                break;

            case EnergyRepeaterState.Temporary:
                TickTemporaryEnergy(deltaTime);
                break;
        }
    }

    #endregion

    #region 按键交互主循环

    /// <summary>
    /// 玩家按键交互入口。真实能源的检查与转移全部交给 <see cref="IEnergyCarrier"/>，
    /// 中继器只维护自己的能源状态。
    /// </summary>
    public override bool RequestInteract(IInteractor interactor)
    {
        LogInteractionRequest(
            $"收到按键：State {energyState}，Phase {Phase}，" +
            $"Interactor {(interactor != null ? interactor.GetType().Name : "null")}");

        if (interactor is not IEnergyCarrier carrier)
        {
            WarnMissingCarrier();
            LogInteractionRequest("拒绝：交互主体未实现 IEnergyCarrier");
            return false;
        }

        LogEnergyTransfer(
            "玩家能源快照",
            $"HasEnergy {carrier.HasRealEnergy}，Energy {carrier.Energy:F2}");

        switch (energyState)
        {
            case EnergyRepeaterState.Empty:
                return TryDepositRealEnergy(carrier);

            case EnergyRepeaterState.Energy:
                return TryWithdrawRealEnergy(carrier);

            case EnergyRepeaterState.Temporary:
                return TryDepositRealEnergy(carrier);

            default:
                LogInteractionRequest($"拒绝：未处理的能源状态 {energyState}");
                return false;
        }
    }

    protected override void OnDetectionConfirmed(IInteractor interactor)
    {
        if (energyState == EnergyRepeaterState.Energy &&
            !allowRealEnergyWithdrawal)
        {
            if (Phase == InteractablePhase.Waiting)
                OnDetectionLost(interactor);
            return;
        }

        base.OnDetectionConfirmed(interactor);
    }

    /// <summary>
    /// 玩家有真实能源时存入。先成功移出玩家能源，再提交中继器状态；
    /// 任意前置检查失败都不改变双方状态。
    /// </summary>
    private bool TryDepositRealEnergy(IEnergyCarrier carrier)
    {
        if (!(realEnergyAmount > 0f))
        {
            LogEnergyTransfer(
                "存入被拒绝",
                $"realEnergyAmount 无效 {realEnergyAmount:F2}");
            return false;
        }

        if (!carrier.HasRealEnergy)
        {
            LogEnergyTransfer("存入被拒绝", "玩家没有真实能源");
            return false;
        }

        if (!carrier.TryRemoveRealEnergy(out _))
        {
            LogEnergyTransfer("存入被拒绝", "PlayerData 移出能源失败");
            return false;
        }

        storedRealEnergy = realEnergyAmount;
        SetTemporaryEnergy(0f);
        SetEnergyState(EnergyRepeaterState.Energy);
        MarkWorking();

        energyWorkingRemaining = energyWorkingDuration;
        LogEnergyTransfer(
            "存入成功",
            $"玩家清空能源；中继器配置量 {storedRealEnergy:F2}；" +
            $"进入 EnergyWorking {energyWorkingRemaining:F2}s");
        DispatchFlowEvent(GetEnergyEventID, "GetEnergy", ref warnedMissingGetEnergyId);
        return true;
    }

    /// <summary>
    /// 玩家没有真实能源时取走中继器能源。先让玩家成功接收，再进入 TemporaryWaiting；
    /// 随后立即分发 EnergyLost，并开始临时能量流失。
    /// </summary>
    private bool TryWithdrawRealEnergy(IEnergyCarrier carrier)
    {
        if (!allowRealEnergyWithdrawal)
        {
            LogEnergyTransfer(
                "取出被拒绝",
                "真实能源取出已被交互限制关闭");
            return false;
        }

        if (carrier.HasRealEnergy)
        {
            LogEnergyTransfer(
                "取出被拒绝",
                $"玩家已持有能源 {carrier.Energy:F2}");
            return false;
        }

        if (!(storedRealEnergy > 0f))
        {
            LogEnergyTransfer(
                "取出被拒绝",
                $"中继器真实能源无效 {storedRealEnergy:F2}");
            return false;
        }

        if (!carrier.TryAcceptRealEnergy(storedRealEnergy))
        {
            LogEnergyTransfer("取出被拒绝", "PlayerData 接收能源失败");
            return false;
        }

        storedRealEnergy = 0f;
        SetTemporaryEnergy(temporaryEnergyInitialValue);
        SetEnergyState(EnergyRepeaterState.Temporary);
        LogEnergyTransfer(
            "取出成功",
            $"玩家接收 {realEnergyAmount:F2}；" +
            $"进入 Temporary {temporaryEnergyInitialValue:F2}");
        DispatchFlowEvent(EnergyLostEventID, "EnergyLost", ref warnedMissingEnergyLostId);
        return true;
    }

    /// <summary>EnergyWorking 结束：进入 EnergyWaiting 并分发能量结算事件。</summary>
    private void TickEnergyWorking(float deltaTime)
    {
        if (Phase != InteractablePhase.Working)
            return;

        energyWorkingRemaining -= Mathf.Max(0f, deltaTime);

        if (ShouldLog(logEnergyWorkingProgress) &&
            Time.unscaledTime >= nextTemporaryEnergyLogTime)
        {
            nextTemporaryEnergyLogTime =
                Time.unscaledTime + Mathf.Max(0.1f, temporaryEnergyLogInterval);
            Debug.Log(
                $"[{nameof(EnergyRepeaterWork)}]「{name}」EnergyWorking 计时｜" +
                $"Remaining {energyWorkingRemaining:F2}s",
                this);
        }

        if (energyWorkingRemaining > 0f)
            return;

        energyWorkingRemaining = 0f;
        if (allowRealEnergyWithdrawal)
            MarkWaiting();
        else
            MarkReady();
        LogStateChange(
            "EnergyWorking 计时结束",
            $"State {energyState}，TruePhase {Phase}");
        DispatchFlowEvent(EnergySettleEventID, "EnergySettle", ref warnedMissingEnergySettleId);
    }

    /// <summary>临时能量按秒持续流失；归零后只改变能源轴，交互相位仍由通用检测维护。</summary>
    private void TickTemporaryEnergy(float deltaTime)
    {
        float drain = temporaryEnergyDrainPerSecond * Mathf.Max(0f, deltaTime);
        float before = temporaryEnergy;
        SetTemporaryEnergy(Mathf.Max(0f, temporaryEnergy - drain));

        if (ShouldLog(logTemporaryEnergy) &&
            Time.unscaledTime >= nextTemporaryEnergyLogTime)
        {
            nextTemporaryEnergyLogTime =
                Time.unscaledTime + Mathf.Max(0.1f, temporaryEnergyLogInterval);
            Debug.Log(
                $"[{nameof(EnergyRepeaterWork)}]「{name}」Temporary 流失｜" +
                $"{before:F2} → {temporaryEnergy:F2}，" +
                $"Normalized {TemporaryEnergyNormalized:F3}，" +
                $"Rate {temporaryEnergyDrainPerSecond:F2}/s",
                this);
        }

        if (temporaryEnergy <= 0f)
        {
            LogEnergyTransfer(
                "临时能量归零",
                $"Rate {temporaryEnergyDrainPerSecond:F2}/s");
            SetEnergyState(EnergyRepeaterState.Empty);
        }
    }

    #endregion

    #region 状态提交与关卡事件

    private void SetTemporaryEnergy(float value)
    {
        temporaryEnergy = Mathf.Clamp(
            value,
            0f,
            temporaryEnergyInitialValue);
    }

    private void SetEnergyState(EnergyRepeaterState next)
    {
        if (energyState == next)
            return;

        EnergyRepeaterState previous = energyState;
        energyState = next;
        LogStateChange(
            "能源状态变化",
            $"{previous} → {next}，Phase {Phase}，" +
            $"Real {storedRealEnergy:F2}，Temp {temporaryEnergy:F2}");
        EnergyStateChanged?.Invoke(energyState);
    }

    /// <summary>
    /// 分发固定关卡流程 ID。事件 ID 或控制器缺失只记录一次告警，
    /// 不阻断中继器自身的能源状态推进。
    /// </summary>
    private void DispatchFlowEvent(string eventId, string eventName, ref bool warned)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            LogFlowEvent($"{eventName} 未分发：事件 ID 为空");
            if (!warned)
            {
                warned = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(EnergyRepeaterWork)}]「{name}」未配置 {eventName} 事件 ID。",
                        this);
                }
            }
            return;
        }

        if (levelFlowController == null)
        {
            LogFlowEvent($"{eventName}「{eventId}」未分发：LevelFlowController 为空");
            if (!warnedMissingLevelFlow)
            {
                warnedMissingLevelFlow = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(EnergyRepeaterWork)}]「{name}」未指派 LevelFlowController：" +
                        $"事件「{eventId}」不会分发。",
                        this);
                }
            }
            return;
        }

        levelFlowController.Invoke(eventId);

        LogFlowEvent(
            $"{eventName}「{eventId}」，Active {levelFlowController.IsActive}");
    }

    #endregion

    #region 日志

    private bool ShouldLog(bool categoryEnabled)
    {
        return enableLogs && categoryEnabled;
    }

    private void LogLifecycle(string detail)
    {
        if (!ShouldLog(logLifecycle))
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」生命周期｜{detail}",
            this);
    }

    private void LogStateChange(string action, string detail)
    {
        if (!ShouldLog(logStateChanges))
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」{action}｜{detail}",
            this);
    }

    private void LogInteractionRequest(string detail)
    {
        if (!ShouldLog(logInteractionRequests))
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」按键请求｜{detail}",
            this);
    }

    private void LogEnergyTransfer(string action, string detail)
    {
        if (!ShouldLog(logEnergyTransfers))
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」{action}｜" +
            $"{detail}｜State {energyState}，Phase {Phase}，" +
            $"Real {storedRealEnergy:F2}，Temp {temporaryEnergy:F2}",
            this);
    }

    private void LogFlowEvent(string detail)
    {
        if (!ShouldLog(logFlowEvents))
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」关卡事件｜{detail}",
            this);
    }

    [ContextMenu("输出当前中继器状态")]
    private void LogCurrentState()
    {
        if (!enableLogs)
            return;

        Debug.Log(
            $"[{nameof(EnergyRepeaterWork)}]「{name}」当前状态｜" +
            $"State {energyState}，Phase {Phase}，" +
            $"Real {storedRealEnergy:F2}，" +
            $"Temp {temporaryEnergy:F2} ({TemporaryEnergyNormalized:F3})，" +
            $"WorkingRemaining {energyWorkingRemaining:F2}，" +
            $"ResetVersion {temporaryEnergyResetVersion}",
            this);
    }

    private void OnValidate()
    {
        realEnergyAmount = Mathf.Max(0f, realEnergyAmount);
        energyWorkingDuration = Mathf.Max(0f, energyWorkingDuration);
        temporaryEnergyInitialValue = Mathf.Max(0f, temporaryEnergyInitialValue);
        temporaryEnergyDrainPerSecond = Mathf.Max(0.0001f, temporaryEnergyDrainPerSecond);
        temporaryEnergyLogInterval = Mathf.Max(0.1f, temporaryEnergyLogInterval);
    }

    #endregion

    #region 开发期告警（同类问题只报第一次）

    private void WarnMissingCarrier()
    {
        if (warnedMissingCarrier) return;
        warnedMissingCarrier = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnergyRepeaterWork)}]「{name}」的交互主体未实现 IEnergyCarrier：" +
                "真实能源无法转移。",
                this);
        }
    }

    #endregion
}
