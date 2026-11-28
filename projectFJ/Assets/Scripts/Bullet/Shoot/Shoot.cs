using UnityEngine;

/// <summary>
/// 射击组件基类（抽象）：所有武器共有的"输入上报 → 节奏裁决 → 执行 → 表现输出"骨架。
/// - 输入：只由角色状态机上报（SubmitFireInput），本类不读输入系统（ShootDesign.md §4）
/// - 节奏：射击间隔 CD、单发 / 连发裁决（数值见 ShootData）。**弹药不在武器上**——
///   剩余量从 `PlayerData`（背包）读，发射成功由本骨架扣它（ShootDesign.md §5.6）
/// - 执行：交子类实现（ExecuteShot）—— 枪械解算落点并提交子弹管理器；手雷投掷（投掷物在出手事件里
///   由投掷走廊发射，见 ShootDesign.md §7.6）
/// - 表现：CD 与冲击曲线共用同一时长，曲线回落到 0 才允许下一发（连发不叠加，ShootDesign.md §7.2）
/// - 禁止：借池（属于 BulletManager）、推进 / 检测（属于子弹元素 BulletWork）、写枪根位姿（瞄准状态类写）、操作相机
/// 层级：Shoot → GunShoot（RifleShoot / PistolShoot）与 GrenadeShoot（ShootDesign.md §5）。
/// 数值资产：本类持 ShootData（节奏 / 散布 / 后坐 / 晃动）与 BulletData（初速 / 重力 / 重量 /
/// 归池寿命与最大射程 / 扫掠半径 / 命中层）—— 发射时随请求交给子弹，子弹按引用读。
/// </summary>
public abstract class Shoot : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用该射击组件及其派生类的全部日志（含警告与错误）；默认关闭。")]
    protected bool enableLogs = false;

    #region 数值资产
    [Header("数值资产")]
    [Tooltip("射击数值资产（节奏 / 散布 / 后坐 / 晃动），同路径 ShootData")]
    public ShootData shootData;

    [Tooltip("子弹数值资产（初速 / 重力 / 重量 / 归池寿命与最大射程 / 扫掠半径 / 命中层），同路径 BulletData")]
    public BulletData bulletData;
    #endregion

    #region 引用（外部依赖）
    [Header("引用")]
    [Tooltip("子弹管理器：本武器打出的子弹由它创建与管理；发射时把请求交给它（管理器与弹种 1:1，池在管理器一侧）")]
    public BulletManager bulletManager;

    [Tooltip("玩家数据（背包）：本武器的弹药总数在这里读、在这里扣。武器自己不持弹药，也不做换弹")]
    public PlayerData playerData;
    #endregion

    #region 运行期状态（CD 计时 / 一次性告警标记）
    float cooldownRemaining;         // 射击间隔剩余（s）：表现曲线进度由它推算，二者共用同一时长
    bool warnedMissingData;          // 未指派 ShootData 只告警一次
    bool warnedMissingPlayerData;    // 未指派 PlayerData（背包）只告警一次
    bool warnedAmmoOutOfSync;        // 扣弹失败（同帧被别人抢先扣）只告警一次
    int lastTickFrame = -1;          // 最近推进过的帧号：同一帧只推进一次（多个驱动方不叠加，见 Tick）
    #endregion

    #region 对外只读 API（public 节奏查询与表现偏移 · 子类只读的本帧射击环境与曲线进度）
    /// <summary>
    /// 剩余射击次数：**从 `PlayerData`（背包）读**，武器自己不持有弹药。
    /// 未指派 PlayerData、或槽位是 Unarmed 时返回 0（那种装配下武器打不出去，只会告警一次）。
    /// </summary>
    public int RemainingCount => playerData != null ? playerData.GetAmmo(WeaponSlot) : 0;

    /// <summary>本帧是否具备开火条件（CD 已结束且背包里还有这种弹）；不含输入与姿态门控。</summary>
    public bool IsReady => cooldownRemaining <= 0f && RemainingCount > 0;

    /// <summary>射击间隔剩余（s）：0 = 本轮 CD 已结束（表现曲线进度也由它推算）。</summary>
    public float CooldownRemaining => cooldownRemaining;

    /// <summary>
    /// 射击间隔（s）= `ShootData.shootInterval`：既是 CD 与冲击曲线总时长，也是相机上抬时长与
    /// roll 回落时长（相机侧据"每发角度 ÷ 该值"得到上抬速度，见 ShootDesign.md §7.4 / §7.5）。
    /// </summary>
    public float ShotInterval => shootData != null ? shootData.shootInterval : 0f;

    /// <summary>最近一次上报的射击环境是否有效：准星 HUD 据此判断当前枪械是否处于瞄准目标环境。</summary>
    public bool HasAimTarget => HasTarget;

    /// <summary>本帧枪械 offset：枪根局部位置偏移（m）。步枪抵肩 = 沿枪管轴前后；手枪恒 0。</summary>
    public Vector3 ShakeLocalPosition { get; protected set; }

    /// <summary>本帧枪械 offset：枪根局部旋转偏移（欧拉角，度）。手枪不抵肩 = 绕横轴上扬；步枪恒 0。</summary>
    public Vector3 ShakeLocalEuler { get; protected set; }

    /// <summary>最近一次开火是否带能量 Buff；由基类在提交这一发前写入。</summary>
    public bool CurrentShotPower { get; private set; }

    /// <summary>最近一次上报的射击环境（瞄点 / 视线方向）：瞄准态每帧上报，供子类推进表现与调试绘制。</summary>
    protected ShootTarget LastTarget { get; private set; }

    /// <summary>最近一次上报的射击环境是否有效（瞄准态每帧有效，退出瞄准 / 复位时失效）。</summary>
    protected bool HasTarget { get; private set; }

    /// <summary>
    /// 表现曲线进度 0..1：0 = 刚开火（曲线起点），1 = 射击间隔结束（曲线已回落到 0）。
    /// CD 与曲线共用同一时长，所以"回落到 0"与"CD 结束"必然同时发生（ShootDesign.md §7.2）。
    /// </summary>
    protected float EffectProgress01
        => shootData == null || shootData.shootInterval <= 0f
            ? 0f
            : Mathf.Clamp01(1f - cooldownRemaining / shootData.shootInterval);

    #endregion

    #region 主流程（Awake / ResetShoot / SubmitFireInput / Tick / AbortShotCycle）
    protected virtual void Awake() => ResetShoot();

    /// <summary>
    /// 复位运行期状态：CD 与表现偏移清零。**不含弹药**——弹药在 `PlayerData` 背包里，武器无权改它
    /// （"回满"等于往背包加弹药，那是拾取补给该做的事）。
    /// </summary>
    public void ResetShoot()
    {
        cooldownRemaining = 0f;
        ShakeLocalPosition = Vector3.zero;
        ShakeLocalEuler = Vector3.zero;
        CurrentShotPower = false;
        HasTarget = false;
        OnResetShoot();
    }

    /// <summary>
    /// 状态机唯一入口：上报本帧开火输入。命中一次发射时返回 true，并给出本发结果
    /// （发射请求 + 相机侧后坐参数）；CD 未结束、次数耗尽或输入不满足时返回 false。
    /// </summary>
    /// <param name="held">连发输入（持续值）：连发武器读它。</param>
    /// <param name="pressedThisFrame">单发输入（本帧边沿）：单发武器读它。</param>
    /// <param name="target">本帧射击环境（瞄点，见 ShootTarget）。</param>
    /// <param name="shot">本发结果（仅在返回 true 时有效）。</param>
    public bool SubmitFireInput(bool held, bool pressedThisFrame, in ShootTarget target, out ShootShot shot)
    {
        shot = default;

        // 无论本帧是否开火都记下射击环境：表现推进与 Scene 视图调试（散布圆）都要用（ShootDesign.md §6）
        LastTarget = target;
        HasTarget = true;

        if (!CanFire(held, pressedThisFrame)) return false;
        return CommitShot(target, out shot);
    }

    /// <summary>
    /// 独立开火（调试自动开火专用，ShootDesign.md §5.5）：与 <see cref="SubmitFireInput"/> 走**同一套裁决**
    /// （CD / 余弹 / 单发连发口径照旧，节奏仍是 `shootInterval`，没有第二套计时）：区别只在输入 ——
    /// 不接输入参数，持续与边沿都视为满足，于是单发武器也能按间隔自连，不必伪造一个玩家。
    /// </summary>
    protected bool TryFireStandalone(in ShootTarget target)
    {
        LastTarget = target;
        HasTarget = true;

        if (!CanFire(true, true)) return false;
        return CommitShot(target, out _);
    }

    /// <summary>
    /// 把一发真正交出去：执行子类实现 → **从背包扣一发** → 起 CD（两个开火入口共用的收尾）。
    /// 扣弹放在发射成功之后：`ExecuteShot` 返回 false = 这一发没打出去，不该扣。
    /// `CanFire` 已经确认背包里有货，所以这里的扣弹正常必然成功；真失败说明同帧有别的消费者抢先扣了，
    /// 告警一次（子弹已经出去了，不能回滚）。
    /// </summary>
    bool CommitShot(in ShootTarget target, out ShootShot shot)
    {
        CurrentShotPower = playerData != null && playerData.HasPowerBuff();
        if (enableLogs)
        {
            Debug.Log(
                $"[{GetType().Name}] 本发 Power={CurrentShotPower}",
                this);
        }

        if (!ExecuteShot(target, out shot)) return false;

        if (playerData == null || !playerData.TryConsumeAmmo(WeaponSlot)) WarnAmmoOutOfSync();

        cooldownRemaining = shootData.shootInterval;
        return true;
    }

    /// <summary>
    /// 每帧推进：CD 倒计时与表现曲线相位。由状态类在 Tick 早段调用（先于枪根位姿写入，
    /// 保证本发 offset 与手部推算同帧生效，见 ShootDesign.md §8）。
    /// **同一帧只推进一次**：调试自动开火（§5.5）也会调它，帧号相同就直接返回，
    /// 免得 CD 与曲线一帧走两步、开火间隔被压成一半。
    /// </summary>
    /// <param name="deltaTime">本帧时长。</param>
    public void Tick(float deltaTime)
    {
        if (Time.frameCount == lastTickFrame) return;
        lastTickFrame = Time.frameCount;

        if (cooldownRemaining > 0f)
            cooldownRemaining = Mathf.Max(0f, cooldownRemaining - deltaTime);

        TickEffects(deltaTime);
    }

    /// <summary>
    /// 中止当前射击循环（状态类退出瞄准时调用）：清空表现偏移、CD 与累积量（散布回到起始半径）。
    /// 语义 = "这一轮射击作废"，**不改变背包弹药**，下次进入瞄准可立即开火。
    /// </summary>
    public void AbortShotCycle()
    {
        cooldownRemaining = 0f;
        ShakeLocalPosition = Vector3.zero;
        ShakeLocalEuler = Vector3.zero;
        CurrentShotPower = false;
        HasTarget = false;
        OnResetShoot();
    }
    #endregion

    #region 抽象缝（子类实现"真正发射"与表现推进；虚缝默认空）
    /// <summary>
    /// 本武器占用的弹药槽位（`PlayerHanding`）：从背包读 / 扣哪一路弹药就靠它。
    /// 做成**抽象属性**而不是 Inspector 字段，是为了让"忘了配"变成编译错误——每个武器叶各实现一个。
    /// </summary>
    protected abstract PlayerHanding WeaponSlot { get; }

    /// <summary>
    /// 真正执行一次发射 / 投掷（枪械：解算落点与方向并提交子弹管理器；手雷：只扣储备 + 起 CD ——
    /// 投掷物生成在出手帧的动画事件里由投掷走廊做，见 ShootDesign.md §7.6）。
    /// </summary>
    /// <param name="target">本帧射击环境（瞄点）。</param>
    /// <param name="shot">本发结果（发射请求 + 相机侧后坐参数）。</param>
    protected abstract bool ExecuteShot(in ShootTarget target, out ShootShot shot);

    /// <summary>每帧推进表现曲线（默认空；枪械据此产出枪械 offset，见 GunShoot.TickEffects）。</summary>
    protected virtual void TickEffects(float deltaTime) { }

    /// <summary>复位扩展缝（默认空；枪械据此把散布半径退回起始值）。</summary>
    protected virtual void OnResetShoot() { }
    #endregion

    #region 内部校验（开火条件裁决与一次性告警）
    /// <summary>是否满足开火条件：数值资产与背包就绪、CD 结束、背包里有这种弹、输入满足单发 / 连发口径。</summary>
    bool CanFire(bool held, bool pressedThisFrame)
    {
        if (shootData == null)
        {
            WarnMissingData();
            return false;
        }
        if (playerData == null)
        {
            WarnMissingPlayerData();
            return false;
        }
        if (cooldownRemaining > 0f) return false;              // CD 未结束：曲线也尚未回落到 0
        if (!playerData.HasAmmo(WeaponSlot)) return false;     // 背包里没这种弹：只做"不射"（补给靠拾取）
        return shootData.automatic ? held : pressedThisFrame;
    }

    void WarnMissingData()
    {
        if (warnedMissingData) return;
        warnedMissingData = true;
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] 未指派 ShootData，射击组件不工作。", this);
    }

    void WarnMissingPlayerData()
    {
        if (warnedMissingPlayerData) return;
        warnedMissingPlayerData = true;
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] 未指派 PlayerData（背包）：弹药无处可读，射击组件不工作。", this);
    }

    void WarnAmmoOutOfSync()
    {
        if (warnedAmmoOutOfSync) return;
        warnedAmmoOutOfSync = true;
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] 发射成功但背包里扣不出这一发（{WeaponSlot}）：" +
                         "同一帧有别的消费者抢先扣了弹药。本发已打出、不回滚；请保证单帧只有一个消费者。", this);
    }
    #endregion
}
