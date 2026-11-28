using System;
using UnityEngine;

/// <summary>怪物档位：A = 近处实体化（真 Animator + 真布娃娃），B = GPU 池（无 GameObject）。</summary>
public enum EnemyTier
{
    /// <summary>GPU 池：没有 GameObject，姿态由 GPU 从两张表合成。</summary>
    B = 0,

    /// <summary>近处实体：真 Animator + 真布娃娃（占一个槽位）。</summary>
    A = 1,
}

/// <summary>
/// 本帧的档位意图：**代理自决、管理器仲裁**（与交互物"元素检测、管理器裁决"同构）。
/// </summary>
public enum EnemyTierIntent
{
    /// <summary>没有意见：保持当前档位（在迟滞区间内；或受击窗口 / 攻击期被门控，必须留在原地）。</summary>
    Hold = 0,

    /// <summary>希望进档 A（近处、够大、且不在窗口 / 攻击期）。</summary>
    WantA = 1,

    /// <summary>希望回档 B（走远或变小）。</summary>
    WantB = 2,
}

/// <summary>
/// 代理的运动控制权：与 <see cref="EnemyState"/> 正交。
/// 击飞期间寻路的 <see cref="EnemyProxy.DesiredVelocity"/> 仍可更新，但不参与本帧积分。
/// </summary>
public enum EnemyMovementState
{
    /// <summary>可移动：速度 = 期望速度，正常参与导航积分。</summary>
    Movable = 0,

    /// <summary>击飞锁定：保留期望速度供解锁后恢复，但导航位移暂停，只执行脚本击飞。</summary>
    KnockbackLocked = 1,
}

/// <summary>怪物状态机：承载计时、门控、移动/攻击状态与终端位姿；AI 由外部控制器驱动。</summary>
public enum EnemyState
{
    /// <summary>待机：没有期望速度。</summary>
    Idle = 0,

    /// <summary>移动：有期望速度。</summary>
    Move = 1,

    /// <summary>攻击期：门控档位切换（见 [EnemyTierIntent]）。</summary>
    Attack = 2,

    /// <summary>
    /// 已死亡：**交割前的瞬态**。死亡时管理器先置这一格，紧接着把尸体交割给尸体侧（[IEnemyCorpseSink]）
    /// 并在下一帧统一交割后回收活体格位（见 [EnemyManager.Kill]）—— 活体代理不会在这一格上停留。
    /// </summary>
    Dead = 3,

    /// <summary>
    /// 等待回收（**口径保留**）：现在归**尸体侧** —— 尸体侧自己判断"表现结束、可以销毁"。
    /// 怪物侧不再产生这一格（交割在 Dead 时立刻完成），保留这个枚举值只为两侧状态语义有个对齐点。
    /// </summary>
    WaitingRecycle = 4,
}

/// <summary>
/// 代理自身的状态：**与怪物状态正交** —— 代理只是一格容器，怪物数量少的时候有大量代理是空着的。
/// </summary>
public enum EnemyProxyState
{
    /// <summary>休眠：未承载任何怪物，位于空闲区，不参与任何遍历、不产生任何每帧开销。</summary>
    Dormant = 0,

    /// <summary>承载中：正代表一个怪物，位于活跃区（怪物可能已死，见 <see cref="EnemyState.Dead"/>）。</summary>
    Active = 1,
}

/// <summary>
/// 一帧的"环境参数"：由管理器每帧组装一次、逐代理传下去 —— 代理**不持有任何资产引用**，
/// 需要什么（档 A 关注目标位置快照、两条距离阈值、受击窗口参数）都由这里传进来。
/// 关注目标数组由管理器复用，代理只读当前帧前 N 条，不保存、不分配。
/// </summary>
public struct EnemyFrame
{
    /// <summary>本帧时长（秒）。</summary>
    public float DeltaTime;

    /// <summary>
    /// 档 A 关注目标的实时 Transform 世界位置快照；只读前 <see cref="TierATargetCount"/> 条。
    /// 与流场提交锚点无关，档位切换不做位置模糊化。
    /// </summary>
    public Vector3[] TierATargetPositions;

    /// <summary>本帧有效关注目标数；0 时最近距离为无穷，一律留档 B。</summary>
    public int TierATargetCount;

    /// <summary>档 A 进入半径（米）。</summary>
    public float TierAEnterDistance;

    /// <summary>档 A 退出半径（米，带迟滞）。</summary>
    public float TierAExitDistance;

    /// <summary>导航/转向后处理未给代理写每单位覆盖值时使用的默认最大转向速度（度 / 秒）。</summary>
    public float DefaultTurnSpeedDegreesPerSecond;

    /// <summary>受击窗口时长（秒），来自受击表。</summary>
    public float HitWindowSeconds;

    /// <summary>受击窗口前半的上升占比，来自受击表。</summary>
    public float HitWindowRiseFraction;

    /// <summary>受击窗口峰值权重，来自受击表。</summary>
    public float HitWindowPeakW;

    /// <summary>连续受击的**保持时长**（秒）：末次受击后再撑多久开始回正（来自 [EnemySettings]）。</summary>
    public float HitHoldSeconds;

    /// <summary>连续受击的**回正时长**（秒）：从保持值衰减到 0（来自 [EnemySettings]）。</summary>
    public float HitReleaseSeconds;

    /// <summary>是否接了受击表：没有时受击窗口直接关（退化回纯动画）。</summary>
    public bool HasHitTable;
}

/// <summary>
/// 怪物代理：**纯 C# 类**，一个单位一个，不挂 GameObject、不继承 MonoBehaviour、不订阅任何事件。
/// - 数组重排只改 <see cref="SlotIndex"/>，对象本身不换；AI 可在当前 Tick 内按视图下标访问，
///   跨帧引用仍必须使用对象引用或稳定 <see cref="UnitId"/>
/// - 生命周期完全由 [EnemyManager] 的数组槽位表达：生成 = 复用空闲槽，销毁 = swap-remove
/// - **责任边界（与管理器）**：
///   **代理自己的活** = 计时 / 积分 / 状态机 / 相位 / 受击窗口 / 档位意图（[Tick]），
///   以及自己那点状态变化（[MarkDead] / [MarkTierA] / [MarkTierB] / [SyncPhaseFromBody] / [ApplyToBody]）；
///   **窗口 / 权重 / 移速的权威也在代理**（曲线实现见 [EnemyWindowCurve]）：A 档逐帧喂给实体
///   （[ApplyTierAFrame] / [AdvanceTierAWindow]），B 档直接进提交记录；
///   **管理器的活** = 数组与容量、池的借还、档位裁决与交接编排、提交缓冲、AI 时序、统计与告警。
///   代理不持资产：需要什么由 [EnemyFrame] 传进来。
/// - 不做：不持池引用、不认识 GPU、不碰渲染、不保存 Utility 候选 / 权重 / 分数。
///   AI 每帧直接读写代理的终端状态（目标、路线、期望速度、攻击与位姿）。
/// 设计见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §3。
/// </summary>
public class EnemyProxy
{
    #region 身份与归属

    /// <summary>稳定标识：生成时分配、终生不变；槽位归属校验也用它。</summary>
    public int UnitId;

    /// <summary>当前数组下标。**会变**（swap-remove 与生成时复用空闲槽），不要当身份用。</summary>
    public int SlotIndex;

    /// <summary>当前档位。外部只读，切换由管理器的档位仲裁调用代理的档位方法完成。</summary>
    public EnemyTier Tier { get; private set; }

    /// <summary>代理自身的状态（休眠 / 承载中）。生成时置承载中，回收后回休眠。</summary>
    public EnemyProxyState ProxyState;

    /// <summary>
    /// 怪物是否还活着：**由 <see cref="State"/> 推出、不单独存**（存两份必然漂移）。
    /// <see cref="EnemyState.Dead"/> 是**交割前的瞬态**：<see cref="EnemyManager.Kill"/> 只打标记，
    /// 下一帧统一交割后回收格位 ⇒ 代理不会停在死亡状态上。两个"不算活着"的格只用于语义对齐
    /// （<see cref="EnemyState.WaitingRecycle"/> 归尸体侧，本层不产生）。
    /// </summary>
    public bool Alive => State != EnemyState.Dead && State != EnemyState.WaitingRecycle;

    /// <summary>死亡标记：由 Kill 置位，管理器下一帧 Update 开头统一交割。</summary>
    public bool KillPending;

    #endregion

    #region 运动与状态

    /// <summary>世界位置（米）。CPU 权威；外部通过 <see cref="SetWorldPose"/> 显式写入。</summary>
    public Vector3 Position { get; private set; }

    /// <summary>朝向（偏航角，度）。只存偏航、不存四元数；外部通过 <see cref="SetWorldPose"/> 写入。</summary>
    public float Yaw { get; private set; }

    /// <summary>
    /// 导航/转向后处理写入的每单位最大转向速度覆盖值；≤ 0 表示使用 EnemySettings 默认值。
    /// AI 只选择高层 Path，不直接写本字段。
    /// </summary>
    public float TurnSpeedDegreesPerSecond { get; private set; }

    public bool HasTurnSpeedOverride => TurnSpeedDegreesPerSecond > 0f;

    /// <summary>
    /// 体型 id（下标）：指向场景导航侧的体型表（`HeightfieldBodyTypesSO`），供寻路继续使用。
    /// 生成时会把体型表里的身高 / 半径快照到本代理；空间哈希只消费代理身上的快照，
    /// 不再每帧查体型表。BodyType 仍保留给寻路 / 尸体的体型语义。
    /// </summary>
    public int BodyType;

    /// <summary>生成时从体型表快照的身高（米）。空间哈希与高度区间避障使用。</summary>
    public float BodyHeight;

    /// <summary>生成时从体型表快照的半径（米）。空间哈希覆盖半径由它乘以覆盖比例得到。</summary>
    public float BodyRadius;

    /// <summary>
    /// 导航后处理私有运行态。由场景级 <see cref="EnemyNavigationController"/> 每帧读写；
    /// Utility AI 和渲染层不依赖它。
    /// </summary>
    public EnemyNavigationState NavigationState;

    /// <summary>当前速度（米 / 秒）。本帧由 <see cref="DesiredVelocity"/> 直接采用；朝向独立平滑转向。</summary>
    public Vector3 Velocity { get; private set; }

    /// <summary>
    /// 最终期望速度（米 / 秒）。只有 <see cref="EnemyVelocityComposer"/> 负责合成并写入；
    /// 流场消费、追踪和避障各自只维护自己的输入。
    /// </summary>
    public Vector3 DesiredVelocity { get; private set; }

    /// <summary>
    /// 当前运动控制权。导航输入仍可继续计算，但锁定期间不得覆写最终速度；
    /// <see cref="EnemyMovementState.KnockbackLocked"/> 或攻击期暂停导航积分。
    /// </summary>
    public EnemyMovementState MovementState { get; private set; }

    /// <summary>当前是否允许执行导航移动。攻击期与击飞期都不允许。</summary>
    public bool CanMove =>
        Alive && !KillPending &&
        MovementState == EnemyMovementState.Movable &&
        State != EnemyState.Attack;

    /// <summary>状态机当前状态。外部只读，转换由代理内部的计时与受控攻击入口完成。</summary>
    public EnemyState State { get; private set; }

    /// <summary>当前状态已持续的时间（秒）。</summary>
    public float StateTimer { get; private set; }

    /// <summary>攻击冷却剩余（秒）；≤ 0 表示可攻击。</summary>
    public float AttackCooldown { get; private set; }

    /// <summary>攻击动作时长（秒）：状态为 Attack 时，到时自动退出攻击期。由 [EnemyManager.BeginAttack] 写入。</summary>
    public float AttackDuration { get; private set; }

    /// <summary>当前攻击动画分支：0=Hit，1=Kick。</summary>
    public int AttackMethod { get; private set; }

    /// <summary>本次存活周期内成功开始的攻击次数，用于交替两种攻击动画。</summary>
    public int AttackSequence { get; private set; }

    /// <summary>是否处于攻击动作期。只有档 A 能进入。</summary>
    public bool IsAttacking => State == EnemyState.Attack;

    /// <summary>是否满足开始攻击的全部门控。</summary>
    public bool CanStartAttack =>
        Alive && !KillPending && Tier == EnemyTier.A &&
        MovementState == EnemyMovementState.Movable &&
        !HitWindowOpen && State != EnemyState.Attack &&
        AttackCooldown <= 0f;

    /// <summary>生命值。</summary>
    public float Hp;

    /// <summary>本次生成时的最大生命值（生成参数快照）。</summary>
    public float MaxHp;

    /// <summary>读取当前世界位置。</summary>
    public Vector3 WorldPosition => Position;

    /// <summary>读取当前实际速度（米 / 秒）。</summary>
    public Vector3 CurrentVelocity => Velocity;

    /// <summary>
    /// 写入本帧导航积分采用的最终期望速度；正常路径只由
    /// <see cref="EnemyVelocityComposer"/> 调用。
    /// </summary>
    public void SetDesiredVelocity(Vector3 value)
    {
        DesiredVelocity = value;
    }

    /// <summary>
    /// 导航层写入追踪朝向意图。代理仍负责最终 Yaw 平滑；blend=0 完全跟速度方向，
    /// blend=1 完全跟追踪方向。
    /// </summary>
    public void SetFacingIntent(
        bool hasIntent,
        Vector3 direction,
        float blend)
    {
        Vector3 planar = new Vector3(direction.x, 0f, direction.z);
        if (!hasIntent || planar.sqrMagnitude <= 1e-8f)
        {
            ClearFacingIntent();
            return;
        }

        hasFacingIntent = true;
        facingDirection = planar.normalized;
        facingBlend = Mathf.Clamp01(blend);
    }

    /// <summary>清除朝向意图；Yaw 恢复由实际移动方向决定。</summary>
    public void ClearFacingIntent()
    {
        hasFacingIntent = false;
        facingDirection = Vector3.zero;
        facingBlend = 0f;
    }

    /// <summary>写入终端世界位姿。正常运行应由积分推进；此入口留给传送 / 调试等显式状态写入。</summary>
    public void SetWorldPose(Vector3 position, float yaw)
    {
        Position = position;
        Yaw = yaw;
    }

    /// <summary>
    /// 写入本单位的最大转向速度（度 / 秒）；≤ 0 或非法值恢复默认速度。
    /// 这是导航后处理入口，不参与 Utility 目标/路线评分。
    /// </summary>
    public void SetTurnSpeedDegreesPerSecond(float degreesPerSecond)
    {
        if (degreesPerSecond <= 0f ||
            float.IsNaN(degreesPerSecond) || float.IsInfinity(degreesPerSecond))
        {
            TurnSpeedDegreesPerSecond = 0f;
            return;
        }

        TurnSpeedDegreesPerSecond = degreesPerSecond;
    }

    /// <summary>清除每单位覆盖值，恢复 EnemySettings 默认转向速度。</summary>
    public void ClearTurnSpeedOverride()
    {
        TurnSpeedDegreesPerSecond = 0f;
    }

    /// <summary>
    /// 写入移动控制权。它只描述导航是否可积分；最终仍由 <see cref="CanMove"/> 合并状态机门控，
    /// 因此外部即使留下可移动状态，攻击/击飞期也不能产生导航位移。
    /// </summary>
    public void SetMovementState(EnemyMovementState movementState)
    {
        MovementState = movementState;
    }

    /// <summary>
    /// 尝试进入攻击期。攻击只在档 A 执行；B 档、受击、击飞、冷却中或已在攻击时返回 false。
    /// <paramref name="cooldownAfterAttackSeconds"/> 从本次攻击结束后开始生效。
    /// </summary>
    public bool TryBeginAttack(
        float durationSeconds,
        float cooldownAfterAttackSeconds = 0f)
    {
        if (!CanStartAttack) return false;
        if (float.IsNaN(durationSeconds) || float.IsInfinity(durationSeconds) ||
            float.IsNaN(cooldownAfterAttackSeconds) || float.IsInfinity(cooldownAfterAttackSeconds))
            return false;

        float safeDuration = Mathf.Max(0.01f, durationSeconds);
        State = EnemyState.Attack;
        StateTimer = 0f;
        AttackDuration = safeDuration;
        AttackMethod = (UnitId + AttackSequence) & 1;
        AttackSequence++;
        // 冷却随计时器推进；把动作时长先加进去，退出攻击时正好只剩动作后的冷却。
        AttackCooldown = safeDuration + Mathf.Max(0f, cooldownAfterAttackSeconds);
        if (Body != null)
            Body.SetAttacking(true, AttackMethod);
        return true;
    }

    #endregion

    #region 动画标量（提交记录的来源；CPU 权威）

    /// <summary>移动动画的归一化时间 [0,1)：档 B 由 CPU 积分，档 A 由管理器从 Animator 抄回。</summary>
    public float Phase;

    /// <summary>供动画与表使用的速度值（水平速度，米 / 秒）；决定落在哪两档之间。</summary>
    public float AnimSpeed;

    /// <summary>受击窗口是否开启。</summary>
    public bool HitWindowOpen;

    /// <summary>本记受击的受击骨（触发瞬间锁定）。</summary>
    public HumanBodyBones HitBone;

    /// <summary>
    /// 本记受击**档 B 用的那根骨**（触发瞬间锁定）：由**命中骨经映射表解析**得到
    /// （[EnemyHitBoneMap]），取值 ⊆ 受击表烘过的那 4 根 ⇒ 提交记录里带的是它、GPU 直接拿去查表。
    /// 档 A 用不到它（档 A 用 <see cref="HitBone"/>）。
    /// </summary>
    public HumanBodyBones HitBoneB;

    /// <summary>本记受击的方位角（模型本地系，度；触发瞬间锁定）。**仰角不需要**——它已固化在表里。</summary>
    public float HitAzimuthDeg;

    /// <summary>触发瞬间锁定的归一化相位 [0,1)。</summary>
    public float HitPhase;

    /// <summary>窗口内时间（秒），从 0 起。</summary>
    public float HitTau;

    /// <summary>窗口权重（CPU 计算，本帧随提交记录下发）。</summary>
    public float HitW;

    /// <summary>
    /// 是否处于**保持段**（窗口内再次受击进入）：形变被保持住 —— 不重置、不重新施力、不换格，
    /// 只跟着动画继续走。距末次受击超过保持时长后进入释放段。A / B 两档共用这一套语义。
    /// </summary>
    public bool HitHolding;

    /// <summary>保持段冻结下来的权重（释放段从它开始衰减）；保持段里只升不降。</summary>
    public float HitHoldW;

    /// <summary>距最近一次受击的秒数：≥ 保持时长 ⇒ 进入释放段（回正）。</summary>
    public float NoHitSeconds;

    /// <summary>释放段已进行的秒数。</summary>
    public float ReleaseElapsed;

    /// <summary>
    /// 本帧喂给档 A 实体的**驱动权重**（诊断用）：1 = 满驱动；0 = 连续受击的保持段（无驱动）。
    /// 只有档 A 会更新它，其余时候恒为 1。
    /// </summary>
    public float LastDriveWeight = 1f;

    /// <summary>本记受击的世界方向（单位向量）：只在档 A 用（转成世界冲量交给真布娃娃）。</summary>
    public Vector3 HitWorldDirection;

    /// <summary>本记受击的世界系冲量（N·s）：档 A 开窗时交给实体（由管理器按资产口径打包）。</summary>
    public Vector3 HitWorldImpulse;

    /// <summary>
    /// 施力点沿实际 A 档布娃娃骨段的位置（0 = 关节，1 = 骨段末端）：
    /// 同一物理骨用查询真实值，层级映射时取固定 0 / 1。
    /// </summary>
    public float HitAlongBone;

    /// <summary>本帧登记的一击还没交给实体开窗（档 A 专用：等 LateUpdate 段，动画求值之后）。</summary>
    public bool PendingHit;

    /// <summary>本帧的窗口时长（秒）：每帧从 [EnemyFrame] 缓存一份，供外部调试读取。</summary>
    public float WindowSeconds;

    /// <summary>窗口上升段占比（同 <see cref="WindowSeconds"/> 的口径）。</summary>
    public float WindowRiseFraction;

    /// <summary>窗口峰值权重（同 <see cref="WindowSeconds"/> 的口径）。</summary>
    public float WindowPeakW;

    #endregion

    #region 引用与簿记

    /// <summary>档 A 实体；档 B 时为 null。</summary>
    public EnemyBody Body;

    /// <summary>槽位归属校验：租用当前槽位的 UnitId。归还 / 复用后旧代理不得再写该实体。</summary>
    public int SlotOwnerId;

    /// <summary>本帧在提交缓冲里的位置；-1 = 本帧不在缓冲里（档 A 或未参与绘制）。</summary>
    public int RecordIndex = -1;

    #endregion

    #region AI 终端状态

    // 本区域是 AI 唯一允许写入的代理状态：高层 Path 与决策调度字段。
    // 不包含 DesiredVelocity、Yaw、TurnSpeed、MovementState 或攻击状态；这些分别归导航后处理、
    // 战斗状态机和代理自身积分逻辑所有。

    /// <summary>
    /// 当前 AI 最终选择的高层路径；只保存最终目标和可选 EdgeIngress，不保存候选、权重或评分。
    /// 导航后处理负责把 Path 展开成流场方向与速度，战斗阶段负责判断是否攻击。
    /// </summary>
    public EnemyAIPath CurrentPath { get; private set; }

    /// <summary>最近一次 CurrentPath 实际发生变化的 Time.time；无 Path 时为 0。</summary>
    public float PathSelectedAtTime { get; private set; }

    /// <summary>距上一次 AI 决策完成的秒数；由 AI 推进并用于该代理自己的决策冷却。</summary>
    public float AIDecisionElapsedSeconds { get; private set; }

    /// <summary>
    /// 是否有必须绕过普通冷却、在本次 Tick 立即执行决策的请求。
    /// 当前来源：CurrentPath 的最终目标失效，或单位首次进入边缘带格。
    /// </summary>
    public bool AIDecisionRequested { get; private set; }

    /// <summary>AI 上一次成功观测到的当前格；-1 表示尚未观测。</summary>
    public int AILastObservedCellId { get; private set; } = -1;

    /// <summary>AI 上一次观测时，当前格是否属于任一边缘带。</summary>
    public bool AILastObservedEdgeBandCell { get; private set; }

    /// <summary>
    /// 原子写入一条完整高层路径，避免目标与 Edge 分两次写入时出现一帧不一致。
    /// 无效 Path 会归一化为 default；EdgeBandId 为空即 Direct。
    /// </summary>
    public void SetPath(in EnemyAIPath path)
    {
        EnemyAIPath next = path.HasValue ? path : default;
        bool changed =
            CurrentPath.HasValue != next.HasValue ||
            CurrentPath.TargetIndex != next.TargetIndex ||
            !string.Equals(
                CurrentPath.EdgeBandId,
                next.EdgeBandId,
                StringComparison.Ordinal);
        CurrentPath = next;
        if (changed)
            PathSelectedAtTime = next.HasValue ? Time.time : 0f;
    }

    /// <summary>清空 AI 路径；这不会清除代理的位置、速度、朝向或攻击状态。</summary>
    public void ClearPath()
    {
        CurrentPath = default;
        PathSelectedAtTime = 0f;
    }

    /// <summary>由 AI 每帧推进该代理的决策冷却；非正 deltaTime 不推进。</summary>
    public void AdvanceAIDecisionClock(float deltaTime)
    {
        if (deltaTime <= 0f) return;
        AIDecisionElapsedSeconds += deltaTime;
    }

    /// <summary>
    /// 请求下一次 AI Tick 绕过冷却执行决策。请求保存在代理上，不依赖 activeProxies 下标。
    /// </summary>
    public void RequestAIDecision()
    {
        AIDecisionRequested = true;
    }

    /// <summary>
    /// AI 完成一次决策后清零冷却并消费强制请求。即使本次决策最终没有可选 Path，
    /// 也代表“已经求值过”，下一帧不会仅因同一强制条件无限重复。
    /// </summary>
    public void MarkAIDecisionEvaluated()
    {
        AIDecisionElapsedSeconds = 0f;
        AIDecisionRequested = false;
    }

    /// <summary>
    /// 记录 AI 对当前格的观测。返回 true 表示本帧首次从非边缘格进入边缘格，
    /// 调用方应请求绕过普通冷却立即重决策。
    /// </summary>
    public bool ObserveAICellIdentity(int cellId, bool isEdgeBandCell)
    {
        bool enteredEdge =
            isEdgeBandCell && !AILastObservedEdgeBandCell;

        AILastObservedCellId = cellId;
        AILastObservedEdgeBandCell = isEdgeBandCell;
        return enteredEdge;
    }

    #endregion

    #region 每帧意图（由管理器在本帧扫描时写入）

    /// <summary>本帧的档位意图（代理自决）。</summary>
    public EnemyTierIntent Intent;

    /// <summary>本帧到最近档 A 关注目标的距离（米）：判定与观测用；无目标时为无穷。</summary>
    public float NearestTierATargetDistance;

    #endregion

    #region 脚本击飞（独立于导航速度）

    // 只保存位移曲线，不保存或修改单位导航速度。首尾用位移量的差分写入 Position，
    // 因此不会把击飞速度泄漏到 Velocity / DesiredVelocity / AnimSpeed。
    bool knockbackActive;
    float knockbackElapsed;
    float knockbackDuration;
    float knockbackBaseY;
    Vector3 knockbackStartOffset;
    Vector3 knockbackEndOffset;
    Vector3 knockbackAppliedOffset;
    float knockbackInitialLift;
    float knockbackLift;

    #endregion

    #region 朝向意图（与移动速度分离）

    private bool hasFacingIntent;
    private Vector3 facingDirection;
    private float facingBlend;

    #endregion

    #region 生命周期与推进

    /// <summary>
    /// 复用一个空闲代理（**不 new**）：重写全部字段。生成时由管理器调用。
    /// </summary>
    /// <param name="unitId">稳定标识。</param>
    /// <param name="slotIndex">所在数组下标。</param>
    /// <param name="position">出生位置（米）。</param>
    /// <param name="yaw">出生朝向（度）。</param>
    /// <param name="bodyType">体型下标（寻路语义）。</param>
    /// <param name="hp">初始生命值。</param>
    /// <param name="bodyHeight">生成时快照的体型身高（米）。</param>
    /// <param name="bodyRadius">生成时快照的体型半径（米）。</param>
    public void Reset(int unitId, int slotIndex, Vector3 position, float yaw, int bodyType,
                      float hp, float bodyHeight, float bodyRadius)
    {
        UnitId = unitId;
        SlotIndex = slotIndex;
        Tier = EnemyTier.B;          // 一律从档 B 进场：实体化要经池与交接，不给"出生即占槽"
        ProxyState = EnemyProxyState.Active;

        Position = position;
        Yaw = yaw;
        TurnSpeedDegreesPerSecond = 0f;
        BodyType = bodyType;
        BodyHeight = bodyHeight;
        BodyRadius = bodyRadius;
        Velocity = Vector3.zero;
        DesiredVelocity = Vector3.zero;
        MovementState = EnemyMovementState.Movable;
        State = EnemyState.Idle;
        StateTimer = 0f;
        AttackCooldown = 0f;
        AttackDuration = 0f;
        AttackMethod = 0;
        AttackSequence = 0;
        Hp = hp;
        MaxHp = hp;

        Phase = 0f;
        AnimSpeed = 0f;
        ClearKnockback();
        ClearHitWindow();

        Body = null;
        SlotOwnerId = 0;
        RecordIndex = -1;
        KillPending = false;
        hasFacingIntent = false;
        facingDirection = Vector3.zero;
        facingBlend = 0f;

        ClearPath();
        PathSelectedAtTime = 0f;
        AIDecisionElapsedSeconds = 0f;
        AIDecisionRequested = false;
        AILastObservedCellId = -1;
        AILastObservedEdgeBandCell = false;
        Intent = EnemyTierIntent.Hold;
        NearestTierATargetDistance = 0f;
        NavigationState.Reset();
    }

    /// <summary>
    /// **本帧推进**（代理自己的活：计时 / 积分 / 状态机 / 相位 / 受击窗口 / 档位意图）。
    /// 管理器只做三件事：组装 <paramref name="frame"/>、按档位把 <paramref name="trackLength"/> 算好传进来、
    /// 然后读 <see cref="Intent"/> 去裁决 —— 它不实现这里的任何一条规则。
    /// </summary>
    /// <param name="frame">本帧环境参数（关注目标位置快照、两条距离阈值、受击窗口参数）。</param>
    /// <param name="trackLength">
    /// 当前速度档的周期长度（秒），由管理器按烘焙表元数据插值给出；档 A 用不到（相位由 Animator 驱动）。
    /// </param>
    public void Tick(in EnemyFrame frame, float trackLength)
    {
        if (!Alive) return;      // 防御：正常路径下管理器已在 Kill 里把死亡单位交割 + 回收

        AdvanceTimers(frame.DeltaTime);
        IntegrateMotion(in frame);
        TickState();
        if (Tier == EnemyTier.B) AdvancePhase(frame.DeltaTime, trackLength);

        // 窗口参数每帧缓存一份（供外部读；也保证两段时序读到的是同一份）
        WindowSeconds = frame.HitWindowSeconds;
        WindowRiseFraction = frame.HitWindowRiseFraction;
        WindowPeakW = frame.HitWindowPeakW;

        // 窗口推进分相位：档 B 在这里（τ/w 要进本帧的提交记录）；
        // 档 A 在 LateUpdate 段（与实例的混合同一相位，见 [AdvanceTierAWindow]）
        if (Tier == EnemyTier.B) TickWindowB(in frame);

        Intent = ComputeIntent(in frame);
    }

    /// <summary>推进计时器（秒）。</summary>
    /// <param name="deltaTime">本帧时长。</param>
    private void AdvanceTimers(float deltaTime)
    {
        StateTimer += deltaTime;
        if (AttackCooldown > 0f) AttackCooldown = Mathf.Max(0f, AttackCooldown - deltaTime);
    }

    /// <summary>
    /// 积分移动：可移动时采用期望速度；击飞锁定或攻击期时暂停导航积分。
    /// 两条路径之后都叠加独立的脚本击飞位移。
    /// </summary>
    /// <param name="frame">本帧环境参数。</param>
    private void IntegrateMotion(in EnemyFrame frame)
    {
        float deltaTime = frame.DeltaTime;
        if (CanMove)
        {
            Velocity = DesiredVelocity;
            Position += Velocity * deltaTime;
        }
        else
        {
            // 攻击/击飞采用“阻断位移作用”的终端守卫，而不是让上游直接写零速度：
            // 后处理仍可计算并保留 DesiredVelocity，但本帧不把它积分进 Position。
            // Velocity 表示实际位移速度，所以清零；解锁后下一帧可直接恢复导航输入。
            Velocity = Vector3.zero;
        }

        ApplyKnockbackDisplacement(deltaTime);

        Vector3 planar = new Vector3(Velocity.x, 0f, Velocity.z);
        float animationSpeedScale =
            NavigationState.AnimationSpeedScale;
        if (animationSpeedScale <= 0f ||
            float.IsNaN(animationSpeedScale) ||
            float.IsInfinity(animationSpeedScale))
            animationSpeedScale = 1f;
        // 避障允许物理速度短暂超速，但移动动画仍按基础移速上限播放。
        AnimSpeed = planar.magnitude * animationSpeedScale;
        bool hasMovementDirection = AnimSpeed > 0.01f;
        bool canApplyFacingIntent =
            hasFacingIntent &&
            facingBlend > 1e-5f &&
            MovementState == EnemyMovementState.Movable &&
            !HitWindowOpen;

        if (hasMovementDirection || canApplyFacingIntent)
        {
            float desiredYaw = hasMovementDirection
                ? Mathf.Atan2(planar.x, planar.z) * Mathf.Rad2Deg
                : Yaw;
            if (canApplyFacingIntent)
            {
                float facingYaw =
                    Mathf.Atan2(
                        facingDirection.x,
                        facingDirection.z) *
                    Mathf.Rad2Deg;
                desiredYaw = Mathf.LerpAngle(
                    desiredYaw, facingYaw, facingBlend);
            }

            float turnSpeed = HasTurnSpeedOverride
                ? TurnSpeedDegreesPerSecond
                : frame.DefaultTurnSpeedDegreesPerSecond;
            Yaw = Mathf.MoveTowardsAngle(
                Yaw, desiredYaw, Mathf.Max(0f, turnSpeed) * deltaTime);
        }
    }

    /// <summary>状态机骨架：Idle / Move 由速度推导；Attack 由业务置入、到时自动退出。</summary>
    private void TickState()
    {
        if (State == EnemyState.Attack)
        {
            if (StateTimer >= AttackDuration)
            {
                if (Body != null)
                    Body.SetAttacking(false, AttackMethod);
                State = AnimSpeed > 0.01f ? EnemyState.Move : EnemyState.Idle;
                StateTimer = 0f;
            }
            return;      // 攻击期不改写状态
        }

        State = AnimSpeed > 0.01f ? EnemyState.Move : EnemyState.Idle;
    }

    /// <summary>
    /// 推进移动动画相位（**只有档 B**：档 A 的相位由 Animator 驱动、由 [SyncFromBody] 抄回）。
    /// </summary>
    /// <param name="deltaTime">本帧时长（秒）。</param>
    /// <param name="trackLength">当前速度档的一个完整周期长度（秒）。</param>
    private void AdvancePhase(float deltaTime, float trackLength)
    {
        float step = deltaTime / Mathf.Max(1e-4f, trackLength);
        Phase = Mathf.Repeat(Phase + step, 1f);
    }

    /// <summary>
    /// **档 B** 的窗口推进：只维护"读表要用的 τ 与 w"。规则与档 A 共用 [StepHitWindow]。
    /// 没接受击表时窗口直接关（退化回纯动画）。档 A 的同名逻辑在 LateUpdate 段（[AdvanceTierAWindow]）。
    /// </summary>
    /// <param name="frame">本帧环境参数（窗口时长 / 上升占比 / 峰值 / 保持与释放时长 / 是否接了受击表）。</param>
    private void TickWindowB(in EnemyFrame frame)
    {
        PendingHit = false;      // 档 B 没有实体可开窗（B 的表现由受击表 + GPU 负责）

        if (!HitWindowOpen)
        {
            HitW = 0f;
            return;
        }

        if (!frame.HasHitTable)
        {
            ClearHitWindow();
            return;
        }

        StepHitWindow(in frame);      // 窗口结束的清理在方法内部完成（档 B 没有实体要收尾）
    }

    /// <summary>
    /// 受击窗口推进 —— <b>A / B 两档共用的唯一一份规则</b>（逐帧调一次）。三段：
    ///
    /// <list type="number">
    /// <item><b>首击</b>（未保持）：现行曲线 —— τ 前进、w 按 [EnemyWindowCurve] 上升（smoothstep）再线性衰减，
    /// τ 到窗口长度即关窗。<b>这一段与烘焙口径逐字一致，不许改。</b></item>
    /// <item><b>保持段</b>（窗口内再次受击进入）：<b>w 只升不降</b>、τ 最多推进到峰值点（<c>riseFraction × 窗口</c>）
    /// 之后冻结 —— 于是"形变停在被保持住的那个量上"，既不回正也不加深。
    /// 每次受击把 <see cref="NoHitSeconds"/> 归零 ⇒ 连击不断，保持就一直续着。</item>
    /// <item><b>释放段</b>（距末次受击超过保持时长）：w 从保持值<b>线性</b>衰减到 0，回到纯动画。
    /// 档 A 在这一段恢复关节驱动（物理自己回正），档 B 就是纯插值回正。</item>
    /// </list>
    /// </summary>
    /// <para><b>窗口结束时由本方法自己清状态</b>（[ClearHitWindow]）—— 调用方不要再去清，
    /// 否则会漏；档 A 只需在返回 true 时多做一步"收实体"（<c>Body.EndHitWindow()</c>）。</para>
    /// </summary>
    /// <param name="frame">本帧环境参数。</param>
    /// <returns>窗口是否已结束（档 A 据此收实体；状态已经清好了）。</returns>
    private bool StepHitWindow(in EnemyFrame frame)
    {
        float window = Mathf.Max(1e-4f, frame.HitWindowSeconds);
        NoHitSeconds += frame.DeltaTime;

        // ① 首击：现行窗口曲线
        if (!HitHolding)
        {
            HitTau += frame.DeltaTime;
            if (HitTau >= window)
            {
                HitTau = window;
                HitW = 0f;
                ClearHitWindow();
                return true;
            }

            HitW = frame.HitWindowPeakW * EnemyWindowCurve.Shape(HitTau / window, frame.HitWindowRiseFraction);
            return false;
        }

        // ② 保持段：形变冻结（w 只升不降 —— 连击落在上升段时也至少走到峰值）
        if (NoHitSeconds < frame.HitHoldSeconds)
        {
            float tauPeak = frame.HitWindowRiseFraction * window;
            if (HitTau < tauPeak)
            {
                HitTau = Mathf.Min(HitTau + frame.DeltaTime, tauPeak);
                HitHoldW = Mathf.Max(HitHoldW,
                    frame.HitWindowPeakW * EnemyWindowCurve.Shape(HitTau / window, frame.HitWindowRiseFraction));
            }

            HitW = HitHoldW;
            return false;
        }

        // ③ 释放段：从保持值线性回正
        ReleaseElapsed += frame.DeltaTime;
        float k = Mathf.Clamp01(ReleaseElapsed / Mathf.Max(1e-4f, frame.HitReleaseSeconds));
        HitW = HitHoldW * (1f - k);
        if (HitW <= 0f)
        {
            ClearHitWindow();
            return true;
        }

        return false;
    }

    /// <summary>
    /// 本帧的档位资格（**代理自决**）：两条距离 + 一个状态门。距离是唯一判据 ——
    /// 数量由两条阈值自己卡住，不做"谁更该占槽"的排序；门（受击窗口内 / 攻击期）在这里只表达一次。
    /// </summary>
    /// <param name="frame">本帧环境参数（关注目标位置快照与两条阈值）。</param>
    /// <returns>本帧意图；管理器只负责裁决它。</returns>
    private EnemyTierIntent ComputeIntent(in EnemyFrame frame)
    {
        float nearestSqrDistance = float.PositiveInfinity;
        if (frame.TierATargetPositions != null)
        {
            int count = Mathf.Min(frame.TierATargetCount, frame.TierATargetPositions.Length);
            for (int i = 0; i < count; i++)
            {
                float sqrDistance = (Position - frame.TierATargetPositions[i]).sqrMagnitude;
                if (sqrDistance < nearestSqrDistance)
                    nearestSqrDistance = sqrDistance;
            }
        }

        float distance = float.IsPositiveInfinity(nearestSqrDistance)
            ? float.PositiveInfinity
            : Mathf.Sqrt(nearestSqrDistance);
        NearestTierATargetDistance = distance;

        if (!Alive || IsTierSwitchLocked) return EnemyTierIntent.Hold;

        if (distance <= frame.TierAEnterDistance) return EnemyTierIntent.WantA;
        if (distance >= frame.TierAExitDistance) return EnemyTierIntent.WantB;

        return EnemyTierIntent.Hold;       // 迟滞区间内：保持现状
    }

    /// <summary>
    /// **受击**（业务侧唯一入口，由管理器按资产口径打包后调用）：锁定（受击骨 / 方位角 / 相位）并开窗。
    /// - 方向：管理器给世界方向 + **资产口径**（仰角 / 冲量 / 施力点）；方位角在这里按**模型本地系**算出
    ///   （表里的八向就是按本地系烘的），仰角已烧进那八格，不参与运行时的方位插值
    /// - **窗口内再次受击 = 只续期**（A / B 两档同一套语义）：形变**保持住** —— 不重置 τ / w、
    ///   不换格（骨 / 方位 / 相位一律不动，换了就会跳）、不重新施力（避免越打越夸张），
    ///   只刷新"末击时刻" ⇒ 保持段一直续着。见 [HitHolding] 与 [StepHitWindow]
    /// - 档 A 的开窗动作**不在本方法里做**：只登记 [PendingHit]，由 [AdvanceTierAWindow] 在 LateUpdate 段
    ///   （动画求值之后）交给实体 —— 在 Update 里复位会抄到上一帧的蒙皮姿态
    /// </summary>
    /// <param name="bone">受击骨（命中点 → 最近骨段，由伤害结算侧决定）。</param>
    /// <param name="hitBoneB">
    /// **档 B 用的那根骨**（命中骨经 [EnemyHitBoneMap] 解析后的结果，取值 ⊆ 受击表 4 根之一）。
    /// 档 A 不看它；档 B 会把它写进提交记录 ⇒ **下游（GPU）不再做第二份映射**。
    /// </param>
    /// <param name="worldDirection">受击方向（世界系）。</param>
    /// <param name="elevationDeg">烘焙仰角（度）：资产口径，档 A 的世界冲量要用。</param>
    /// <param name="impulseMagnitude">冲量大小（N·s）：资产口径。</param>
    /// <param name="alongBone">
    /// A 档施力点沿实际布娃娃骨段的位置：命中物理骨时来自查询结果；
    /// 发生层级映射时上级→下级为 0、下级→上级为 1。B 档不使用。
    /// </param>
    public void Hit(HumanBodyBones bone, HumanBodyBones hitBoneB, Vector3 worldDirection, float elevationDeg,
                    float impulseMagnitude, float alongBone)
    {
        if (!Alive) return;

        // ── 窗口内再次受击：只续期 ──
        // 不重置（形变保持）、不重新施力（不加深）、不换格（骨 / 方位 / 相位不动）。
        // 档 A 也**不重新开窗** —— 重新开窗 = 复位到动画姿态 + 再给一记冲量，正是要避开的那两件事。
        if (HitWindowOpen)
        {
            HitHolding = true;
            HitHoldW = Mathf.Max(HitHoldW, HitW);
            NoHitSeconds = 0f;
            ReleaseElapsed = 0f;
            PendingHit = false;
            return;
        }

        Vector3 dir = worldDirection.sqrMagnitude > 1e-8f ? worldDirection.normalized : Vector3.forward;

        // 方位角在**模型本地系**里取：表里的八个方位就是按模型本地系烘的
        Vector3 local = Quaternion.Euler(0f, -Yaw, 0f) * dir;
        float azimuth = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;

        HitBone = bone;
        HitBoneB = hitBoneB;
        HitAzimuthDeg = azimuth;
        HitPhase = Phase;                       // 触发瞬间锁定相位
        HitWorldDirection = dir;
        HitWorldImpulse = BuildWorldImpulse(azimuth, elevationDeg, impulseMagnitude);
        HitAlongBone = alongBone;
        PendingHit = Tier == EnemyTier.A;       // 档 A 等 LateUpdate 段开窗；档 B 不需要实体

        HitTau = 0f;                            // 新窗口：t = 0 ⇒ w = 0，入窗不跳
        HitW = 0f;
        HitHolding = false;
        HitHoldW = 0f;
        NoHitSeconds = 0f;
        ReleaseElapsed = 0f;
        HitWindowOpen = true;
    }

    /// <summary>
    /// 开始一次脚本击飞。只夺走导航位移权并叠加世界位置，不向单位速度写入冲量。
    /// 若击飞尚未结束又受到新击飞，则从当前已经产生的位置继续追加，不会瞬移回起点。
    /// </summary>
    /// <param name="worldDirection">水平击飞方向（世界系；Y 分量会被忽略）。</param>
    /// <param name="distance">本次追加的水平位移距离（米）。</param>
    /// <param name="lift">本次抛物线抬升高度（米）；结束时回到起跳基础高度。</param>
    /// <param name="duration">本次追加位移的持续时间（秒）。</param>
    public void ApplyKnockback(Vector3 worldDirection, float distance, float lift, float duration)
    {
        if (!Alive || KillPending) return;
        if (distance <= 0f && lift <= 0f) return;

        Vector3 planar = new Vector3(worldDirection.x, 0f, worldDirection.z);
        if (planar.sqrMagnitude <= 1e-8f)
            planar = Quaternion.Euler(0f, Yaw, 0f) * Vector3.forward;
        planar.Normalize();

        float currentT = knockbackActive && knockbackDuration > 0f
            ? Mathf.Clamp01(knockbackElapsed / knockbackDuration)
            : 0f;
        float currentEase = 1f - (1f - currentT) * (1f - currentT);
        Vector3 currentOffset = knockbackActive
            ? Vector3.LerpUnclamped(knockbackStartOffset, knockbackEndOffset, currentEase)
            : Vector3.zero;
        float currentLift = knockbackActive
            ? knockbackLift * 4f * currentT * (1f - currentT)
            : 0f;

        // 新曲线从当前总位移开始；垂直基准相应地扣掉当前抬升，避免二次爆炸跳高。
        knockbackBaseY = Position.y - currentLift;
        knockbackStartOffset = currentOffset;
        knockbackEndOffset = currentOffset + planar * Mathf.Max(0f, distance);
        knockbackAppliedOffset = currentOffset;
        knockbackInitialLift = currentLift;
        knockbackLift = Mathf.Max(0f, lift);
        knockbackDuration = Mathf.Max(1e-4f, duration);
        knockbackElapsed = 0f;
        knockbackActive = true;
        MovementState = EnemyMovementState.KnockbackLocked;
    }

    private void ApplyKnockbackDisplacement(float deltaTime)
    {
        if (!knockbackActive) return;

        knockbackElapsed += deltaTime;
        float t = Mathf.Clamp01(knockbackElapsed / knockbackDuration);
        float eased = 1f - (1f - t) * (1f - t);
        Vector3 offset = Vector3.LerpUnclamped(knockbackStartOffset, knockbackEndOffset, eased);
        float lift = Mathf.LerpUnclamped(
            knockbackInitialLift, 0f, eased) +
            knockbackLift * 4f * t * (1f - t);

        Vector3 nextPosition = Position + offset - knockbackAppliedOffset;
        nextPosition.y = knockbackBaseY + lift;
        Position = nextPosition;
        knockbackAppliedOffset = offset;

        if (t >= 1f) ClearKnockback();
    }

    private void ClearKnockback()
    {
        knockbackActive = false;
        knockbackElapsed = 0f;
        knockbackDuration = 0f;
        knockbackBaseY = 0f;
        knockbackStartOffset = Vector3.zero;
        knockbackEndOffset = Vector3.zero;
        knockbackAppliedOffset = Vector3.zero;
        knockbackInitialLift = 0f;
        knockbackLift = 0f;
        MovementState = EnemyMovementState.Movable;
    }

    /// <summary>关闭受击窗口（复位到纯动画，保持段 / 释放段的状态一并清掉）。</summary>
    private void ClearHitWindow()
    {
        HitWindowOpen = false;
        HitHolding = false;
        HitHoldW = 0f;
        NoHitSeconds = 0f;
        ReleaseElapsed = 0f;
        LastDriveWeight = 1f;
        HitBone = HumanBodyBones.Hips;
        HitBoneB = HumanBodyBones.Chest;
        HitAzimuthDeg = 0f;
        HitPhase = 0f;
        HitWorldDirection = Vector3.forward;
        HitWorldImpulse = Vector3.zero;
        HitAlongBone = 1f;
        PendingHit = false;
        HitTau = 0f;
        HitW = 0f;
    }

    /// <summary>
    /// <b>实体即将离开本代理时把窗口收干净</b>（格位回收 / 强制回收时由管理器调用）。
    ///
    /// <para><b>为什么必须收</b>：窗口开着时参与骨是 dynamic，而连续受击的保持段又是**无驱动**
    /// （关节不再把它拉回动画）⇒ 直接把实体还进池里，那个布娃娃会带着一个开着的窗口
    /// <b>继续自由模拟</b>（白烧物理，且下一具单位来租它时起点是个漂在半空的姿态）。</para>
    /// </summary>
    public void EndBodyWindow()
    {
        if (Tier == EnemyTier.A && Body != null && HitWindowOpen) Body.EndHitWindow();
        ClearHitWindow();
    }

    /// <summary>
    /// 本帧是否**禁止换档**：受击窗口内、攻击期或击飞中。这些门在这里表达一次，
    /// 管理器不需要第二份判定（窗口内换档会丢受击、攻击期换档会把攻击动作硬切回移动，
    /// 击飞中换档会把同一段脚本位移切到另一套表现实体上）。
    /// </summary>
    public bool IsTierSwitchLocked =>
        HitWindowOpen || State == EnemyState.Attack || !CanMove;

    /// <summary>
    /// 按**烘焙口径**算世界系冲量：方向 = 方位角 + 烘焙仰角，在模型本地系里合成后旋到世界系。
    /// 仰角 / 力度这些**资产口径由管理器打包传入**（本层不持资产）。
    /// </summary>
    /// <param name="azimuthDeg">按模型本地系算出的方位角（度）。</param>
    /// <param name="elevationDeg">烘焙仰角（度）。</param>
    /// <param name="magnitude">冲量大小（N·s）。</param>
    /// <returns>世界系冲量。</returns>
    private Vector3 BuildWorldImpulse(float azimuthDeg, float elevationDeg, float magnitude)
    {
        float azimuth = azimuthDeg * Mathf.Deg2Rad;
        float elevation = elevationDeg * Mathf.Deg2Rad;
        Vector3 local = new Vector3(
            Mathf.Sin(azimuth) * Mathf.Cos(elevation),
            Mathf.Sin(elevation),
            Mathf.Cos(azimuth) * Mathf.Cos(elevation));
        return Quaternion.Euler(0f, Yaw, 0f) * local * magnitude;
    }

    /// <summary>死亡：置 Dead、清意图。**交割的编排在管理器**（[EnemyManager.Kill]），本方法只管自己的状态。</summary>
    public void MarkDead()
    {
        State = EnemyState.Dead;
        Intent = EnemyTierIntent.Hold;
        ClearFacingIntent();
        ClearPath();
    }

    /// <summary>只登记死亡，不改变 State / 不回收；真正交割由管理器下一帧统一处理。</summary>
    public void MarkKillPending()
    {
        if (Body != null)
            Body.SetAttacking(false, AttackMethod);
        KillPending = true;
        Intent = EnemyTierIntent.Hold;
        ClearFacingIntent();
        ClearPath();
    }

    /// <summary>把交割要用的共同字段与 record 打包（口径见 [EnemyCorpseHandover]）。</summary>
    /// <param name="deadTime">交割时刻（<c>Time.time</c>）。</param>
    /// <returns>交割包。</returns>
    public EnemyCorpseHandover BuildCorpseHandover(float deadTime)
    {
        return new EnemyCorpseHandover
        {
            UnitId = UnitId,
            BodyType = BodyType,
            Position = Position,
            Rotation = Quaternion.Euler(0f, Yaw, 0f),
            Velocity = Velocity,
            FreezePhase = Phase,
            DeadTime = deadTime,
            SourceTier = Tier,
            PoseSource = Tier == EnemyTier.A
                ? CorpsePoseSourceKind.BoneMatrices
                : CorpsePoseSourceKind.GpuTable,
            Record = BuildSubmitRecord(),
            BoneCount = 0,
            BoneMatrices = null,
            HipsWorld = Matrix4x4.TRS(Position, Quaternion.Euler(0f, Yaw, 0f), Vector3.one),
            SourceCellId = NavigationState.IsOnSourceCell
                ? NavigationState.SourceCellId
                : -1,
            SourceEdgeBandId = NavigationState.IsOnSourceCell
                ? NavigationState.SourceEdgeBandId
                : null,
        };
    }

    /// <summary>把当前代理字段打包成提交记录；A/B 共用，便于交割时保持同构。</summary>
    public EnemySubmitRecord BuildSubmitRecord()
    {
        return new EnemySubmitRecord
        {
            Position = Position,
            Rotation = Quaternion.Euler(0f, Yaw, 0f),
            Velocity = AnimSpeed,
            Phase = Phase,
            HitBone = (int)HitBoneB,
            HitAzimuthDeg = HitAzimuthDeg,
            HitPhase = HitPhase,
            HitTau = HitTau,
            HitW = HitW,
        };
    }

    /// <summary>档 B → 档 A：绑上实体（**借池与归属校验由管理器负责**）。</summary>
    /// <param name="body">租到的实体。</param>
    public void MarkTierA(EnemyBody body)
    {
        Body = body;
        SlotOwnerId = UnitId;
        Tier = EnemyTier.A;
    }

    /// <summary>档 A → 档 B：交回实体引用（**归还池由管理器负责**）。</summary>
    /// <returns>原来那个实体（可能为 null）。</returns>
    public EnemyBody MarkTierB()
    {
        EnemyBody body = Body;
        if (body != null)
            body.SetAttacking(false, AttackMethod);
        Tier = EnemyTier.B;
        Body = null;
        SlotOwnerId = 0;
        ClearFacingIntent();
        return body;
    }

    /// <summary>
    /// 把自己的位姿与相位写到实体上（**档 A 交接时调用，必须早于本帧动画求值**）。
    /// </summary>
    /// <param name="hasLocomotion">是否有可用的移动状态（资产未接时只写位姿、不摆相位）。</param>
    /// <param name="locomotionStateHash">移动状态的 Animator 状态哈希（由管理器从烘焙资产算出）。</param>
    /// <param name="evaluateNow">是否强制当场求值一次动画（可选保险丝，见 EnemySettings）。</param>
    public void ApplyToBody(bool hasLocomotion, int locomotionStateHash, bool evaluateNow)
    {
        if (Body == null) return;

        Body.SetWorldPose(Position, Yaw);
        if (hasLocomotion) Body.PlayLocomotionPhase(locomotionStateHash, Phase);
        if (evaluateNow) Body.EvaluatePoseNow();
    }

    /// <summary>
    /// **档 A 的每帧驱动**（管理器在 Update 段调，早于本帧动画求值）：
    /// 把自己的位姿写到实体上 + 驱动移动动画的混合参数（idle↔run 全靠它，不写模型永远播 idle）。
    /// 相位不重播 —— A 档的相位由 Animator 自己推进，只在 LateUpdate 段用 [SyncPhaseFromBody] 抄回。
    /// </summary>
    /// <param name="blendParameterHash">移动动画混合参数名哈希（由管理器从烘焙资产读出）。</param>
    /// <param name="hasLocomotion">是否有可用的移动资产（没有就只写位姿）。</param>
    public void ApplyTierAFrame(int blendParameterHash, bool hasLocomotion)
    {
        if (Body == null) return;

        Body.SetWorldPose(Position, Yaw);
        if (hasLocomotion) Body.DriveLocomotion(blendParameterHash, AnimSpeed);
    }

    /// <summary>
    /// **档 A 的每帧窗口编排**（管理器在 LateUpdate 段调，动画求值之后）：
    /// 首击开窗（本帧有新登记的那一击）→ 推进窗口（保持段 / 回正段见 [StepHitWindow]）→
    /// 算 w 与**驱动权重** → 让实体混合；到点关窗。
    /// 窗口时钟与曲线都在代理这里（[EnemyWindowCurve]），实体只负责物理执行 —— 这就是"CPU 侧权威"。
    /// </summary>
    /// <param name="frame">本帧环境参数（窗口时长 / 上升占比 / 峰值 / 保持与回正时长）。</param>
    public void AdvanceTierAWindow(in EnemyFrame frame)
    {
        if (Body == null) return;

        // 本帧登记的那一击：现在才交给实体（复位必须发生在动画求值之后）
        // ⚠ 只有**首击**会走到这里：窗口内再次受击在 [Hit] 里就把 PendingHit 清掉了（只续期、不开窗）
        if (PendingHit)
        {
            PendingHit = false;
            Body.BeginHitWindow(HitBone, HitWorldImpulse, HitAlongBone);
        }

        if (!HitWindowOpen) return;

        if (StepHitWindow(in frame))
        {
            Body.EndHitWindow();   // 代理侧的状态清理已在 StepHitWindow 内做完，这里只收实体
            return;
        }

        // 驱动权重：首击 = 1（与烘焙口径一致）；连续受击的**保持段 = 0**（关节不再把骨拉回动画
        // ⇒ 姿态被保持住，物理照旧自由演化、不钉住）；**回正段把 0 渐变回 1** ⇒ 弹簧平缓地
        // 把骨带回动画，而不是对着一个大误差猛拉一下。
        float drive = 1f;
        if (HitHolding)
        {
            drive = NoHitSeconds < frame.HitHoldSeconds
                ? 0f
                : Mathf.Clamp01(ReleaseElapsed / Mathf.Max(1e-4f, frame.HitReleaseSeconds));
        }

        LastDriveWeight = drive;
        Body.AdvanceHitWindow(HitTau, HitW, drive);
    }

    /// <summary>
    /// 档 A：把**相位**从实体抄回（CPU 侧 API、零回读），在 LateUpdate 段调用（动画求值之后）。
    /// 窗口状态（τ / w）**不抄** —— 它是代理自己的权威（§5.1），实体只是执行者。
    /// </summary>
    public void SyncPhaseFromBody()
    {
        if (Body == null || !Body.IsOwnedBy(UnitId)) return;   // 归属不符：不写（防上一具残留）

        Phase = Body.ReadPhase();
    }

    #endregion
}
