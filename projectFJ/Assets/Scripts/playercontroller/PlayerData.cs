using UnityEngine;

/// <summary>
/// 可被补给加成的项目：`PlayerData.AddResource` 的目标键（见 [InteractableDesign.md](../InteractableItem/Docs/InteractableDesign.md) §10）。
/// "资源编号 → 项目"的表在投递方（`Interacter`）一侧，本枚举只描述"数据里有哪些项可加"。
/// </summary>
public enum PlayerResource
{
    /// <summary>血量：走 <see cref="PlayerData.Heal"/>（封顶到上限）。</summary>
    Health = 0,

    /// <summary>步枪弹药。</summary>
    RifleAmmo = 1,

    /// <summary>手枪弹药。</summary>
    PistolAmmo = 2,

    /// <summary>手雷储备。</summary>
    GrenadeAmmo = 3,
}

/// <summary>
/// 玩家数据（背包）：**血量（含上限）+ 三种武器的弹药总数 + 真实能源**。
///
/// 口径（本轮定死）：
/// - **不区分弹匣与备弹**：一个数就是这种弹的全部。没有换弹动画，也就不做换弹；
///   武器侧的开火条件从"弹匣里还有几发"变成"背包里还有几发"。
/// - 武器**只读与扣**，拾取补给**只加**，血量只被伤害/治疗改写。
/// - 生命首次从正数降到 0 时，通过 LevelFlow 分发 `PlayerDeath`。
/// - 弹药键复用 <see cref="PlayerHanding"/>（步枪 / 手枪 / 手雷三个槽位；`Unarmed` 没有弹药概念）。
///
/// 为什么是 MonoBehaviour 而不是 ScriptableObject：这是**运行时状态**（一局游戏里会不断变化、
/// 将来存档存的就是它），不是可调参数或配置数据；那些初值只是它的起点。
/// 真正该走资产的是"每种补给加多少"这类数值（见根 `AGENTS.md`）。
/// </summary>
public class PlayerData : MonoBehaviour, IEnergyCarrier
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [SerializeField] private bool logEnergyInitialization = true;
    [SerializeField] private bool logEnergyReceive = true;
    [SerializeField] private bool logEnergyRemove = true;
    [SerializeField] private bool logEnergyDecay = true;
    [SerializeField] private bool logPowerBuffQuery = true;
    [Min(0.1f)] [SerializeField] private float energyLogInterval = 1f;

    #region 可调参数（Inspector：初值，运行期会被改写）

    [Header("初值（运行期会被改写）")]
    [Tooltip("血量上限：回血封顶到这里；Inspector 里的当前血量也会被钳到它以内")]
    [SerializeField] private float maxHealth = 100f;

    [Tooltip("当前血量：恒在 [0, 血量上限]")]
    [SerializeField] private float health = 100f;

    [Tooltip("步枪弹药总数")]
    [SerializeField] private int rifleAmmo = 120;

    [Tooltip("手枪弹药总数")]
    [SerializeField] private int pistolAmmo = 60;

    [Tooltip("手雷储备总数")]
    [SerializeField] private int grenadeAmmo = 3;

    [Header("真实能源")]
    [Tooltip("玩家持有真实能源时的自动流失速率")]
    [SerializeField] private PlayerEnergySettings energySettings;

    [Header("关卡流程事件")]
    [Tooltip("统一分发玩家死亡与能源流失事件；留空时在 Awake 自动查找")]
    [SerializeField] private LevelFlowController levelFlowController;

    [Tooltip("玩家生命首次从正数降到 0 时分发的事件 ID")]
    [SerializeField] private string PlayerDeathEventID = "PlayerDeath";

    [Tooltip("Energy 因时间流逝从正数变为 0 时分发的事件 ID")]
    [SerializeField] private string PlayerLostEnergyEventID;

    [Header("能量 Buff 查询")]
    [Tooltip("发射时搜索 EnergyWaiting 中继器的固定半径（m）")]
    [Min(0f)] [SerializeField] private float powerBuffSearchRadius = 5f;

    [Tooltip("搜索层：需要覆盖 FixedInteractable 层")]
    [SerializeField] private LayerMask powerBuffRepeaterLayers = 1 << 15;

    [Min(1)] [SerializeField] private int powerBuffOverlapCapacity = 32;

    private float energy;
    private float totalEnergy;
    private bool warnedMissingEnergySettings;
    private bool warnedMissingDeathEventId;
    private bool warnedMissingDeathFlow;
    private bool warnedMissingLostEnergyFlow;
    private bool warnedMissingLostEnergyId;
    private bool deathEventDispatched;
    private float nextEnergyLogTime;
    private float lastLoggedEnergy;
    private Collider[] powerBuffOverlaps;

    #endregion

    #region 只读访问（HUD / 调试 / 武器侧取数）

    /// <summary>当前血量（恒在 [0, <see cref="MaxHealth"/>]）。</summary>
    public float Health => health;

    /// <summary>血量上限。</summary>
    public float MaxHealth => maxHealth;

    /// <summary>步枪弹药总数。</summary>
    public int RifleAmmo => rifleAmmo;

    /// <summary>手枪弹药总数。</summary>
    public int PistolAmmo => pistolAmmo;

    /// <summary>手雷储备总数。</summary>
    public int GrenadeAmmo => grenadeAmmo;

    /// <summary>当前实际携带的真实能源；会随时间流失，最低为 0。</summary>
    public float Energy => energy;

    /// <summary>本次获得能源时的初始总量；持有期间不随流失改变，交出全部能源后归零。</summary>
    public float TotalEnergy => totalEnergy;

    #endregion

    #region 真实能源（IEnergyCarrier）

    private void Awake()
    {
        EnsurePowerBuffBuffer();
        if (levelFlowController == null)
            levelFlowController = FindObjectOfType<LevelFlowController>(true);

        if (energySettings == null)
        {
            energy = 0f;
            totalEnergy = 0f;
            LogEnergy("初始化", "未指派 PlayerEnergySettings");
            return;
        }

        energy = Mathf.Max(0f, energySettings.initialEnergy);
        totalEnergy = Mathf.Max(0f, energySettings.initialTotalEnergy);
        lastLoggedEnergy = energy;
        LogEnergy("初始化", $"Rate {energySettings.energyDecayPerSecond:F2}/s");
    }

    /// <summary>是否携带真实能源。</summary>
    public bool HasRealEnergy => energy > 0f;

    /// <summary>
    /// 发射时 Buff 查询：玩家仍有真实能源，或固定半径内存在稳定的 EnergyWaiting 中继器。
    /// 每发只查询一次，结果由 Shoot 缓存到本发 ShotRequest。
    /// </summary>
    public bool HasPowerBuff()
    {
        if (energy > 0f)
        {
            LogPowerBuff($"True：Energy {energy:F2} > 0");
            return true;
        }

        if (powerBuffSearchRadius <= 0f ||
            powerBuffRepeaterLayers.value == 0)
        {
            LogPowerBuff(
                $"False：Energy=0，Radius={powerBuffSearchRadius:F2}，" +
                $"LayerMask={powerBuffRepeaterLayers.value}");
            return false;
        }

        EnsurePowerBuffBuffer();
        int count = Physics.OverlapSphereNonAlloc(
            transform.position,
            powerBuffSearchRadius,
            powerBuffOverlaps,
            powerBuffRepeaterLayers,
            QueryTriggerInteraction.Ignore);

        for (int i = 0; i < count; i++)
        {
            EnergyRepeaterWork repeater =
                powerBuffOverlaps[i] != null
                    ? powerBuffOverlaps[i].GetComponentInParent<EnergyRepeaterWork>()
                    : null;

            if (repeater != null)
            {
                LogPowerBuff(
                    $"候选「{repeater.name}」：State={repeater.EnergyState}，" +
                    $"Phase={repeater.Phase}");
            }

            if (repeater != null && repeater.IsEnergyWaiting)
            {
                LogPowerBuff(
                    $"True：附近「{repeater.name}」为 EnergyWaiting");
                return true;
            }
        }

        LogPowerBuff(
            $"False：Energy=0，Radius={powerBuffSearchRadius:F2}，" +
            $"Overlap={count}，未找到 EnergyWaiting");
        return false;
    }

    private void EnsurePowerBuffBuffer()
    {
        int capacity = Mathf.Max(1, powerBuffOverlapCapacity);
        if (powerBuffOverlaps == null || powerBuffOverlaps.Length != capacity)
            powerBuffOverlaps = new Collider[capacity];
    }

    /// <summary>
    /// 接收一份真实能源。已有能源时拒绝，避免场上出现两个真实能源源。
    /// 本方法同时把 Energy 和 TotalEnergy 设为本次接收数量。
    /// </summary>
    public bool TryAcceptRealEnergy(float amount)
    {
        if (!(amount > 0f) || energy > 0f)
        {
            LogEnergy(
                "接收失败",
                amount <= 0f
                    ? $"数量无效 {amount:F2}"
                    : $"已持有能源 {energy:F2}");
            return false;
        }

        energy = amount;
        totalEnergy = amount;
        lastLoggedEnergy = energy;
        LogEnergy("接收成功", $"Received {amount:F2}");
        return true;
    }

    /// <summary>
    /// 移出当前携带的全部能源并清空 Energy。
    /// 交出后 TotalEnergy 一并归零。
    /// </summary>
    public bool TryRemoveRealEnergy(out float amount)
    {
        amount = 0f;
        if (!(energy > 0f))
        {
            LogEnergy("给出失败", "当前没有能源");
            return false;
        }

        amount = energy;
        energy = 0f;
        totalEnergy = 0f;
        lastLoggedEnergy = 0f;
        LogEnergy("给出成功", $"Out {amount:F2}");
        return true;
    }

    private void Update()
    {
        if (!(energy > 0f))
            return;

        if (energySettings == null)
        {
            WarnMissingEnergySettings();
            return;
        }

        float drain = energySettings.energyDecayPerSecond * Time.deltaTime;
        float before = energy;
        energy = Mathf.Max(0f, energy - drain);

        if (energy > 0f &&
            enableLogs &&
            logEnergyDecay &&
            Time.unscaledTime >= nextEnergyLogTime)
        {
            nextEnergyLogTime = Time.unscaledTime + Mathf.Max(0.1f, energyLogInterval);
            float intervalDelta = lastLoggedEnergy - energy;
            lastLoggedEnergy = energy;
            LogEnergy("衰减", $"Δ {intervalDelta:F3}" + $"（本帧 {before - energy:F3}）");
        }
        else if (before > 0f && energy <= 0f)
        {
            lastLoggedEnergy = 0f;
            totalEnergy = 0f;
            LogEnergy("衰减归零", string.Empty);
            DispatchPlayerLostEnergyEvent();
        }
    }

    private void DispatchPlayerLostEnergyEvent()
    {
        if (string.IsNullOrWhiteSpace(PlayerLostEnergyEventID))
        {
            if (!warnedMissingLostEnergyId)
            {
                warnedMissingLostEnergyId = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(PlayerData)}] 未配置 PlayerLostEnergyEventID。",
                        this);
                }
            }
            return;
        }

        if (levelFlowController == null)
        {
            if (!warnedMissingLostEnergyFlow)
            {
                warnedMissingLostEnergyFlow = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(PlayerData)}] 未指派 LevelFlowController：" +
                        $"事件「{PlayerLostEnergyEventID}」不会分发。",
                        this);
                }
            }
            return;
        }

        levelFlowController.Invoke(PlayerLostEnergyEventID);
        if (enableLogs)
        {
            Debug.Log(
                $"[{nameof(PlayerData)}] 时间衰减归零，分发「{PlayerLostEnergyEventID}」",
                this);
        }
    }

    [ContextMenu("输出当前真实能源")]
    private void LogCurrentEnergy()
    {
        LogEnergy("当前值", string.Empty);
    }

    private void LogEnergy(string action, string detail)
    {
        if (!enableLogs)
            return;

        bool categoryEnabled = action switch
        {
            "初始化" => logEnergyInitialization,
            "接收成功" or "接收失败" => logEnergyReceive,
            "给出成功" or "给出失败" => logEnergyRemove,
            "衰减" or "衰减归零" or "当前值" => logEnergyDecay,
            _ => true,
        };
        if (!categoryEnabled)
            return;

        string suffix = string.IsNullOrEmpty(detail) ? string.Empty : $"｜{detail}";
        Debug.Log(
            $"[{nameof(PlayerData)}] 能源 {action}｜" +
            $"Energy {energy:F2}/{totalEnergy:F2}{suffix}",
            this);
    }

    private void LogPowerBuff(string detail)
    {
        if (!enableLogs || !logPowerBuffQuery)
            return;

        Debug.Log(
            $"[{nameof(PlayerData)}] Buff 查询｜{detail}",
            this);
    }

    #endregion

    #region 弹药（按武器槽位读写；键复用 PlayerHanding）

    /// <summary>读某个武器槽位的弹药总数；`Unarmed` 或未定义的槽位返回 0。</summary>
    public int GetAmmo(PlayerHanding weapon)
    {
        switch (weapon)
        {
            case PlayerHanding.Rifle: return rifleAmmo;
            case PlayerHanding.Pistol: return pistolAmmo;
            case PlayerHanding.Grenade: return grenadeAmmo;
            default: return 0;                 // Unarmed：没有弹药概念
        }
    }

    /// <summary>该槽位现在能不能打出至少一发（武器侧的开火条件之一）。只读，不改状态。</summary>
    public bool HasAmmo(PlayerHanding weapon) => GetAmmo(weapon) > 0;

    /// <summary>
    /// 消耗该槽位一发：**够才扣**，扣成功返回 true。
    /// 武器侧把它当作"这一发能不能打出去"的裁决；扣失败表示弹药已空。
    /// </summary>
    public bool TryConsumeAmmo(PlayerHanding weapon)
    {
        switch (weapon)
        {
            case PlayerHanding.Rifle:
                if (rifleAmmo <= 0) return false;
                rifleAmmo--;
                return true;

            case PlayerHanding.Pistol:
                if (pistolAmmo <= 0) return false;
                pistolAmmo--;
                return true;

            case PlayerHanding.Grenade:
                if (grenadeAmmo <= 0) return false;
                grenadeAmmo--;
                return true;

            default:
                return false;                  // Unarmed / 未定义槽位：没有弹药可扣
        }
    }

    /// <summary>加弹药（拾取补给调用）。数量 ≤ 0 视为无效，直接忽略。</summary>
    public void AddAmmo(PlayerHanding weapon, int amount)
    {
        if (amount <= 0) return;

        switch (weapon)
        {
            case PlayerHanding.Rifle: rifleAmmo += amount; break;
            case PlayerHanding.Pistol: pistolAmmo += amount; break;
            case PlayerHanding.Grenade: grenadeAmmo += amount; break;
            default: WarnUnarmedAmmo(); break;
        }
    }

    #endregion

    #region 血量

    /// <summary>扣血：数量 ≤ 0 视为无效；结果钳在 [0, 上限]。</summary>
    public void ApplyDamage(float amount)
    {
        if (!(amount > 0f) || float.IsInfinity(amount)) return;
        float healthBefore = health;
        health = Mathf.Clamp(health - amount, 0f, maxHealth);
        if (healthBefore > 0f && health <= 0f)
            DispatchPlayerDeathEvent();
    }

    /// <summary>回血：数量 ≤ 0 视为无效；封顶到血量上限。</summary>
    public void Heal(float amount)
    {
        if (amount <= 0f) return;
        health = Mathf.Clamp(health + amount, 0f, maxHealth);
    }

    /// <summary>
    /// Inspector 改数值时顺手钳一次（编辑器专用）：防"血量 &gt; 上限"和负上限这类配置。
    /// 运行期写入一律走 ApplyDamage / Heal，它们自己会钳。
    /// </summary>
    private void OnValidate()
    {
        maxHealth = Mathf.Max(0f, maxHealth);
        health = Mathf.Clamp(health, 0f, maxHealth);
        energyLogInterval = Mathf.Max(0.1f, energyLogInterval);
        powerBuffSearchRadius = Mathf.Max(0f, powerBuffSearchRadius);
        powerBuffOverlapCapacity = Mathf.Max(1, powerBuffOverlapCapacity);
    }

    #endregion

    #region 死亡流程事件

    private void DispatchPlayerDeathEvent()
    {
        if (deathEventDispatched) return;
        deathEventDispatched = true;

        if (string.IsNullOrWhiteSpace(PlayerDeathEventID))
        {
            if (!warnedMissingDeathEventId)
            {
                warnedMissingDeathEventId = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(PlayerData)}] 未配置 PlayerDeathEventID。",
                        this);
                }
            }
            return;
        }

        if (levelFlowController == null)
        {
            if (!warnedMissingDeathFlow)
            {
                warnedMissingDeathFlow = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(PlayerData)}] 未找到 LevelFlowController：" +
                        $"死亡事件「{PlayerDeathEventID}」不会分发。",
                        this);
                }
            }
            return;
        }

        levelFlowController.Invoke(PlayerDeathEventID);
        if (enableLogs)
        {
            Debug.Log(
                $"[{nameof(PlayerData)}] 玩家生命归零，分发「{PlayerDeathEventID}」",
                this);
        }
    }

    #endregion

    #region 补给投递（按项目加数值）

    /// <summary>
    /// 按项目加数值：血量走 <see cref="Heal"/>，弹药走 <see cref="AddAmmo"/>（浮点数量四舍五入到"发"）。
    /// 这是补给投递的统一入口——投递方只需要给"哪一项 + 多少"，不需要知道具体字段名。
    /// </summary>
    /// <param name="target">要加的项目。</param>
    /// <param name="amount">数量：血量按点、弹药按发；≤ 0 视为无效。</param>
    /// <returns>是否真的加上了（项目非法、数量无效、或弹药凑不满一发时为 false）。</returns>
    public bool AddResource(PlayerResource target, float amount)
    {
        if (amount <= 0f) return false;

        switch (target)
        {
            case PlayerResource.Health:
                Heal(amount);
                return true;

            case PlayerResource.RifleAmmo: return AddAmmoRounded(PlayerHanding.Rifle, amount);
            case PlayerResource.PistolAmmo: return AddAmmoRounded(PlayerHanding.Pistol, amount);
            case PlayerResource.GrenadeAmmo: return AddAmmoRounded(PlayerHanding.Grenade, amount);

            default: return false;
        }
    }

    /// <summary>弹药按"发"加：浮点数量四舍五入，凑不满一发就当作没加（不产生 0 发或负发）。</summary>
    private bool AddAmmoRounded(PlayerHanding weapon, float amount)
    {
        int rounds = Mathf.RoundToInt(amount);
        if (rounds <= 0) return false;

        AddAmmo(weapon, rounds);
        return true;
    }

    #endregion

    #region 开发期告警（同类问题只报第一次）

    private bool warnedUnarmedAmmo;

    private void WarnUnarmedAmmo()
    {
        if (warnedUnarmedAmmo) return;
        warnedUnarmedAmmo = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(PlayerData)}] 往 Unarmed（或未定义的槽位）加弹药：已忽略。" +
                         "弹药键只支持 Rifle / Pistol / Grenade。", this);
    }

    private void WarnMissingEnergySettings()
    {
        if (warnedMissingEnergySettings) return;
        warnedMissingEnergySettings = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(PlayerData)}] 未指派 PlayerEnergySettings：" +
                "真实能源不会自动流失，能源条总量为 0。",
                this);
        }
    }

    #endregion
}
