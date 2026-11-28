using UnityEngine;
using UnityEngine.Animations.Rigging;

/// <summary>
/// HandPosture 层 · 地面 × 投掷手雷（ThrowingGrenade）走廊族：一次性投掷动作的状态宿主。
/// - **移动 / 转向沿用瞄准族**：继承 `AimingGroundStateBase`，相机相对移动、走档速度、朝向相机、
///   动画速度参数全部与瞄准同源（不是复制一份），所以投掷期间移动行为与瞄准一致。
/// - **不执行瞄准接管**（`TakesOverAimRig = false`）：枪根 / 双手 ChainIK / 头胸瞄准 / 轴点旋转全部让给动画。
///   例外是**右臂 ChainIK 的 target**：走廊每帧把它写到"瞄准位"（`UpdateAimWristTarget`）——
///   回收段的 ik 层覆盖 clip（`reget grenade ik`）会在末段把 `right arm chain ik weight` 拉到 1，
///   若 target 还停在上一次瞄准留下的旧世界值（走廊期间没人写它），手会被 IK 拉走（reget→aim 手跳）。
/// - **两段走廊**（与动画状态机同步，每段一个状态）：
///   ① 投掷走廊（`ThrowingGrenade`）盯 arms 层的 `Throw Grenade`；
///   ② 回收走廊（`RegettingGrenade`）盯 `Reget Grenade`（把下一颗掏出来并挂回手上）。
///   每段的收尾时刻 = 它盯的那个状态**切向不带本段 Tag 的状态那一帧**（Tag 见 `PlayerMotionValuesSO`
///   的 `grenadeThrowAnimTag` / `grenadeRegetAnimTag`；判据按 Tag 而非状态名 —— Tag 逐状态，
///   别的层即使播同一 clip / 同名状态也不会误命中）。
///   分两段的原因：武器父级要"走廊内先挂回手上、回瞄准再交给瞄准接管"，同时身体层（body layer）
///   的投掷状态以 `hand posture == 2` 为门 —— 投掷段一结束门就关，身体按自己的 Exit Time 混合回正，
///   不会因为门还开着被重新进入（重播投掷）。
///   为什么必须等回收段也播完才回瞄准（而不是投掷段一结束就回）：瞄准接管在 Enter 当帧就把枪根挂到
///   轴点下并捕获握位，若此时手臂还在掏雷动作里，接管基准与手臂姿势会错位，挂点事件也会落进瞄准期抢父级。
/// - 兜底：Tag 未命中（未配置 / 改名）时按武器数据时长（`ShootInterval`）收尾并告警一次；
///   序列久不结束（动画异常）时强制收尾，避免状态卡死。
/// - 走廊期间没有开火边 / 切枪边 / 退出瞄准边：这些时机由"边是否存在"天然排除（player-controller-design §6.4）。
/// 数值：两段的序列 Tag 名在 `PlayerMotionValuesSO.grenadeThrowAnimTag` / `grenadeRegetAnimTag`
/// （必须与控制器里 `Throw Grenade` / `Reget Grenade` 两个状态的 Tag 一致）。
/// </summary>
public abstract class ThrowingGrenadeGroundStateBase : AimingGroundStateBase
{
    #region 状态内结构常量（语义见注释；可调参数见 PlayerMotionValuesSO）
    /// <summary>
    /// 序列持续时长的异常上限倍数：单段序列（投掷段的 `Throw Grenade` / 回收段的 `Reget Grenade`）
    /// 正常不会超过武器数据时长的 3 倍，超过即视为动画异常（暂停 / 卡在序列状态），强制收尾避免走廊卡死。
    /// </summary>
    const float SequenceOverrunMultiplier = 3f;
    #endregion

    GrenadeShoot throwShoot; // 手雷射击组件（库存 / 节奏 / 延迟发射均由其负责）
    WeaponSwitch weaponSwitch;        // 武器挂点切换（收纳 / 挂回手上用；走廊是这两个操作的权威调用点）
    float throwRemaining;    // 本段动作时长兜底（s）：进入时取武器射击间隔（= 序列 Tag 未被识别时的兜底时长）
    bool warnedMissingWeaponSwitch;   // 未找到 WeaponSwitch（收纳 / 挂回手上）只告警一次
    bool warnedSequenceMissing;       // 本段序列 Tag 未命中只告警一次
    bool warnedSequenceOverrun;       // 本段序列久不结束只告警一次
    bool throwReleased;               // 本次投掷是否已处理过"出手事件"（OnThrowGrenade；同段动作重复触发只执行一次）
    bool warnedThrowLaunch;           // 出手时投掷物发射失败（缺管理器 / 缺弹药资产）只告警一次

    // —— 与动画状态机同步（每段走廊的收尾时刻由动画决定，不由武器数据决定）——
    int throwSequenceTagHash;        // 本段序列 Tag 哈希（首次使用时从玩家数值资产取并缓存；0 = 未配置）
    bool throwSequenceTagResolved;   // Tag 是否已解析过（未配置也要记住，避免每帧重复读资产）
    bool sequenceSeen;               // 是否观察到本段序列状态（区分"还没进序列"与"已离开序列"）
    float fallbackWaited;            // 未观察到序列时的等待时长（s）
    float sequenceWaited;            // 已观察到的序列持续时长（s）：异常兜底
    bool landingCompared;            // 本次投掷是否已打印过"预测落点 vs 实际落点"（每次进入走廊复位）

    #region Handing 层差异缝（叶子声明序列 Tag 与收尾去向，基类只管时机与流程）
    /// <summary>投掷走廊不接管枪根 / 双手 / 轴点：手臂交给投掷动画（移动仍走瞄准族）。</summary>
    protected override bool TakesOverAimRig => false;

    /// <summary>
    /// 枪根作为轴点子级时的 localRotation：本走廊族全部是手雷（横握手雷相对肘部轴点的旋转标定，
    /// 与 `Grenade_Aiming_Ground_State` 同值）。走廊内的"瞄准位"推算（`UpdateAimWristTarget`）要用它 ——
    /// 不覆写会退化成 identity，算出的枪根瞄准位会少这 45° 滚转。
    /// </summary>
    protected override Quaternion AimLocalRotation(PlayerContext ctx) => ctx.GrenadeAxisLocalRotation;

    /// <summary>
    /// 本段结束的去向（Handing 叶子声明，基类只管时机）：
    /// 投掷走廊 → 回收走廊（还有库存）/ 空手；回收走廊 → 回瞄准。
    /// 返回值 = 是否命中请求边（false 由基类告警，见 Tick）。
    /// </summary>
    protected abstract bool RequestAfterThrow(PlayerContext ctx, bool hasRemaining);

    /// <summary>
    /// **本段盯的序列 Tag 名**（Handing 叶子声明，名字取自玩家数值资产）：
    /// 投掷走廊 = `grenadeThrowAnimTag`（`Throw Grenade`），回收走廊 = `grenadeRegetAnimTag`（`Reget Grenade`）。
    /// 走廊靠它判断"本段还在播"与"本段该收尾了"。
    /// </summary>
    protected abstract string SequenceTagName(PlayerContext ctx);
    #endregion

    #region 挂点与武器操作（走廊是收纳 / 挂回手上的权威调用点）
    /// <summary>
    /// 把本武器经 WeaponSwitch 收纳（切到未使用挂点 + SetActive(false)）。
    /// 为什么需要显式收纳：平时收纳由动画事件（`PutRifle` / `PutGrenade`）驱动，但"投出最后一颗手雷"
    /// 这条路径不播 `Put Greande` 状态（动画直接走 `DoNothing`），其 clip 里的 `PutGrenade` 事件不会触发，
    /// 所以由投掷走廊在切回空手时收纳。
    /// </summary>
    protected void StoreWeapon(PlayerContext ctx)
    {
        WeaponSwitch ws = ResolveWeaponSwitch(ctx, "收纳武器");
        if (ws == null) return;
        ws.SwitchToStored();
    }

    /// <summary>
    /// 把本武器经 WeaponSwitch 挂回**使用中挂点**（父级 = 手腕 / 手部挂点 + 挂点基准 local + SetActive(true)）。
    /// 与 `StoreWeapon` 对称：走廊是"武器挂点"在动作期间的权威调用点 —— 回收走廊进入时显式挂回手上，
    /// 于是整条链的父级写序为「投掷（枪根挂在手腕）→ 回收：走廊挂回手腕 → 回瞄准：瞄准接管挂到轴点下」，
    /// 不会出现"挂点事件落进瞄准期把父级抢走"。
    /// clip 内的 `GrabGrenade` 动画事件做的是同一件事（`SwitchToInUse`），两者幂等，重复调用无副作用。
    /// </summary>
    protected void GrabWeaponToHand(PlayerContext ctx)
    {
        WeaponSwitch ws = ResolveWeaponSwitch(ctx, "把武器挂回手上");
        if (ws == null) return;
        ws.SwitchToInUse();
    }

    /// <summary>取挂点切换组件（进入走廊时已解析）；缺失时告警一次并返回 null（走廊不因此中断）。</summary>
    WeaponSwitch ResolveWeaponSwitch(PlayerContext ctx, string action)
    {
        if (weaponSwitch != null) return weaponSwitch;
        if (warnedMissingWeaponSwitch) return null;
        warnedMissingWeaponSwitch = true;
        if (ctx != null && ctx.LogEnabled)
            Debug.LogWarning($"[ThrowGrenade] 武器根（含子物体）上未找到 WeaponSwitch：无法{action}，" +
                             "武器会停留在当前挂点。");
        return null;
    }
    #endregion

    #region 出手事件（OnThrowGrenade：申请投掷物 + 收纳手上那具）
    /// <summary>
    /// **出手事件**（`throw grenade.anim` 的 `OnThrowGrenade`，t = `GrenadeThrowPathData.ReleaseTime`）：
    /// 由 `PlayerControllerScript.OnThrowGrenade()` 转发进来，在"手雷离手"这一刻完成三件事 ——
    /// ① **起点 = 手持手雷此刻的世界坐标**（出手点由动画给出，不再另算模型）；
    /// ② 把出手点与朝向交给 `GrenadeShoot.LaunchProjectile()`；由 Shoot 构造 ShotRequest 并发射 ——
    ///    投出的是**子弹**（池里的 GrenadeBullet），手上那具是**武器**，两者不是同一具；
    /// ③ 把手上这具**收纳**（`StoreWeapon()` = `SwitchToStored`）：表现上"手雷离手"，回收段再挂回手上。
    /// 朝向 = 投掷方向（视线远点 − 手雷位置，与预览/落点预测同一口径）：`BulletWork.Init` 用
    /// `Rotation * forward` 定初速方向，所以这里传的是**方向**，不是手雷的视觉旋转。
    /// 同一段动作重复触发只执行一次；缺管理器 / 缺弹药资产时告警一次并跳过发射（收纳照常执行）。
    /// </summary>
    public void NotifyThrowReleased(PlayerContext ctx)
    {
        if (throwReleased) return;
        throwReleased = true;

        if (!TryLaunchProjectile(ctx) && !warnedThrowLaunch)
        {
            warnedThrowLaunch = true;
            if (ctx.LogEnabled) Debug.LogWarning("[ThrowGrenade] 出手事件未发射投掷物：检查手雷根上 Shoot 的 bulletData / " +
                             "bulletManager 指派（投掷表现照常，手上这具仍会收纳）。",
                             ctx != null ? ctx.Transform : null);
        }

        StoreWeapon(ctx);   // 手上那具是武器：投出即收纳；回收段由 GrabWeaponToHand() 挂回
    }

    /// <summary>
    /// 按"出手帧的手雷世界坐标 + 投掷方向"发射一具投掷物。返回 false = 缺件（Shoot / 弹药资产 / 管理器），
    /// 由调用方告警一次；本方法不抛异常、不阻断走廊节奏。
    /// </summary>
    bool TryLaunchProjectile(PlayerContext ctx)
    {
        Transform grenade = ctx != null ? ctx.GrenadeRoot : null;
        if (grenade == null || throwShoot == null) return false;

        Vector3 origin = grenade.position;
        Vector3 direction = GrenadeThrowPath.ResolveThrowDirection(ctx, origin, AimAxis(ctx));
        return throwShoot.LaunchProjectile(
            origin,
            Quaternion.LookRotation(direction, Vector3.up));
    }

    /// <summary>
    /// 本帧瞄准轴（投掷方向退化时的兜底，与预览同一算法：`aimAxisNegZ` → 轴点 -Z 指向瞄准点）。
    /// 走廊期间轴点旋转由动画驱动、状态类不再推进，读到的最后一次值仅作兜底。
    /// </summary>
    Vector3 AimAxis(PlayerContext ctx)
    {
        Quaternion rotation = ctx.AxisPointRotation;
        return ctx.Values.aimAxisNegZ ? -(rotation * Vector3.forward) : rotation * Vector3.forward;
    }
    #endregion

    #region 状态生命周期（Enter/Exit/Tick）
    public override void Enter(PlayerContext ctx)
    {
        base.Enter(ctx);   // 速度基准 / 瞄准朝向初值（不接管枪根）

        // 动画同步状态复位（Exit 也会清，这里再保险一次：同一实例会被反复进出）
        sequenceSeen = false;
        fallbackWaited = 0f;
        sequenceWaited = 0f;
        landingCompared = false;
        throwReleased = false;

        Transform weaponRoot = AimWeaponRoot(ctx);
        throwShoot = weaponRoot != null
            ? weaponRoot.GetComponentInChildren<GrenadeShoot>(true)
            : null;
        weaponSwitch = weaponRoot != null ? weaponRoot.GetComponentInChildren<WeaponSwitch>(true) : null;
        throwRemaining = throwShoot != null ? throwShoot.ShotInterval : 0f;
        if (throwShoot == null)
        {
            if (ctx.LogEnabled) Debug.LogWarning("[ThrowGrenade] 未在武器根下找到 Shoot 组件：无法读取投掷时长与库存，" +
                             "本轮投掷直接结束。", ctx.Transform);
        }
    }

    public override void Exit(PlayerContext ctx)
    {
        throwShoot = null;
        weaponSwitch = null;
        throwSequenceTagResolved = false;
        throwSequenceTagHash = 0;
        sequenceSeen = false;
        fallbackWaited = 0f;
        sequenceWaited = 0f;
        throwReleased = false;
        base.Exit(ctx);
    }

    public override void Tick(PlayerContext ctx)
    {
        if (TickThrowSequence(ctx)) return;   // 动画序列播完（或兜底到点）：本帧不再跑移动写入（code-conventions §5）
        base.Tick(ctx);    // 移动 / 转向 / 动画参数（瞄准接管部分已被 TakesOverAimRig 关掉）
        UpdateAimWristTarget(ctx);   // 走廊内也把右臂 ChainIK target 顶到"瞄准位"（见方法注释）
    }
    #endregion

    #region Tick 的每帧写入口（序列同步收尾 / 走廊内瞄准位推算）
    /// <summary>
    /// 走廊内把**右臂 ChainIK 的 target 顶到"瞄准位"**（与瞄准态同一套算法）：
    ///   枪根瞄准位 = 轴点位姿 ×（`AimAxisOffset`、`AimLocalRotation`）；
    ///   手腕目标  = 枪根瞄准位 × 腕-枪偏移（在这里现捕获）。
    /// 偏移为什么现捕获也正确：走廊期间枪根是**手腕的子物体**，`枪根局部空间里的腕位`就是挂点标定关系的逆，
    /// 与瞄准态 `CaptureHandOffsets` 在 Enter 捕获到的是同一个常量（与手臂姿势无关）。
    ///
    /// 为什么走廊里必须写：
    /// - 回收段的 ik 层覆盖 clip（`reget grenade ik`）在末段把 `right arm chain ik weight` 拉到 1；
    ///   若 target 还停在上一次瞄准留下的**旧世界值**（走廊期间没人写它），手会被 IK 拉向旧位置 ——
    ///   表现就是"reget→aim 期间手跳一下"（先被拉到旧点，再在瞄准接管当帧被拉到正确点，跳两次）。
    /// - 写成瞄准位后，回收段末段的 IK 落点 = 瞄准态接管后的落点（两边同值）；并且枪根随手腕到位后，
    ///   其世界位姿已等于瞄准位 ⇒ 回瞄准时 `BeginAimRig` 的"保世界位姿切父级 + 0.4s 过渡"几乎无位移，
    ///   手与枪都不跳。
    ///
    /// 只写右臂：手雷左手不写程序化 IK（左臂由动画驱动）。武器/轴点/约束未装配时静默跳过。
    /// </summary>
    void UpdateAimWristTarget(PlayerContext ctx)
    {
        ChainIKConstraint chain = ctx.RightArmChainConstraint;
        if (chain == null) return;

        Transform target = chain.data.target;
        Transform tip = chain.data.tip;
        Transform root = AimWeaponRoot(ctx);
        Transform pivot = AimPivot(ctx);
        if (target == null || tip == null || root == null || pivot == null) return;

        // 腕-枪偏移（枪根局部空间；与 AimingGroundStateBase.CaptureHandOffsets 同算法）
        Vector3 wristLocalPosition = root.InverseTransformPoint(tip.position);
        Quaternion wristLocalRotation = Quaternion.Inverse(root.rotation) * tip.rotation;

        // 枪根瞄准位（轴点位姿 × offset / AimLocalRotation）——与瞄准态稳定期 TickAimRigTransition 写出的同源
        Vector3 rootPosition = pivot.position + pivot.rotation * AimAxisOffset(ctx);
        Quaternion rootRotation = pivot.rotation * AimLocalRotation(ctx);

        target.SetPositionAndRotation(rootPosition + rootRotation * wristLocalPosition,
                                      rootRotation * wristLocalRotation);
    }

    /// <summary>
    /// 与动画状态机同步：判断投掷序列是否还在播，返回 true = 已收尾并提议切换。
    /// - 序列仍在（任一层"当前或正在切入"带投掷序列 Tag 的状态）：保持走廊；
    /// - **序列状态切向不带该 Tag 的状态**（`IsInTransition` 且下一状态无该 Tag）：**当帧即收尾**，
    ///   不等 0.25s 混合结束 —— 晚收尾的代价就是手臂穿回 base layer 的持枪位；
    /// - 尚未进入序列：等（进入走廊到动画切进 `Throw Grenade` 之间有 1~2 帧 + 混合）；
    /// - 兜底见类注释（Tag 未命中 / 序列久不结束）。
    /// 判据按 Tag 而非状态名：Tag 逐状态，别的层即使播同一 clip / 同名状态（body layer 的 `Body Throw Grenade`）
    /// 只要没打这个 Tag 就不参与判据。
    /// </summary>
    bool TickThrowSequence(PlayerContext ctx)
    {
        float dt = Time.deltaTime;
        bool inSequence = false;     // 有层正在投掷序列里，或正在切入序列
        bool leftSequence = false;   // 有层的序列状态正切向非序列状态（= 收尾时刻，早于混合结束）
        float sequenceClipTime = -1f;   // 本帧序列状态的动画时间（s）：出手帧判定与落点比对调试用

        Animator animator = ctx.Animator;
        if (animator != null)
        {
            EnsureSequenceTag(ctx);
            if (throwSequenceTagHash != 0)
            {
                for (int layer = 0; layer < animator.layerCount; ++layer)
                {
                    AnimatorStateInfo current = animator.GetCurrentAnimatorStateInfo(layer);
                    bool currentInSequence = current.tagHash == throwSequenceTagHash;
                    if (animator.IsInTransition(layer))
                    {
                        AnimatorStateInfo next = animator.GetNextAnimatorStateInfo(layer);
                        bool nextInSequence = next.tagHash == throwSequenceTagHash;
                        if (nextInSequence)
                        {
                            inSequence = true;                              // 正在切入序列
                            sequenceClipTime = Mathf.Max(sequenceClipTime,
                                                         Mathf.Clamp(next.normalizedTime, 0f, 1f) * next.length);
                        }
                        else if (currentInSequence) leftSequence = true;    // 序列 → 非序列 = 收尾
                    }
                    else if (currentInSequence)
                    {
                        inSequence = true;
                        sequenceClipTime = Mathf.Max(sequenceClipTime,
                                                     Mathf.Clamp(current.normalizedTime, 0f, 1f) * current.length);
                    }
                }
            }
        }

        // 切出优先于"仍在序列"：transition 期间 current 仍是序列状态，若不优先判切出，
        // 收尾会被拖到 0.25s 混合结束之后（= 手臂穿回持枪位的那段）。
        if (leftSequence)
        {
            sequenceSeen = true;
            return FinishThrow(ctx);
        }

        if (inSequence)
        {
            sequenceSeen = true;
            sequenceWaited += dt;
            // 只在**投掷段**做落点比对：回收段（RegetGrenade）的手雷位置是"重新抓回手上"的动作，
            // 既不是出手位置也没有投掷语义，拿它算落点只会产生误导数据。
            if (ctx.Values.grenadeLandingCompareDebug && IsThrowSegment(ctx))
            {
                LogLandingComparison(ctx, sequenceClipTime);
            }
            if (sequenceWaited >= throwRemaining * SequenceOverrunMultiplier)
            {
                // 先判标志再插值：条件持续成立时不每帧拼字符串（Tick 内零分配）
                if (!warnedSequenceOverrun)
                {
                    warnedSequenceOverrun = true;
                    if (ctx.LogEnabled) Debug.LogWarning($"[ThrowGrenade] 投掷序列已持续 {sequenceWaited:F2}s（武器时长 {throwRemaining:F2}s）：" +
                                     "疑似动画卡在投掷序列状态，强制收尾。");
                }
                return FinishThrow(ctx);
            }
            return false;
        }

        // 已经不在序列里（无过渡直接跳走 / 过渡已结束）
        if (sequenceSeen) return FinishThrow(ctx);

        // 兜底：Tag 未命中（未配置 / 改名 / 换控制器）→ 按武器数据时长收尾（旧行为）
        fallbackWaited += dt;
        if (fallbackWaited >= throwRemaining)
        {
            // 先判标志再插值（同上：条件持续成立时不每帧拼字符串）
            if (!warnedSequenceMissing)
            {
                warnedSequenceMissing = true;
                if (ctx.LogEnabled) Debug.LogWarning($"[ThrowGrenade] 未在动画里观察到本段投掷序列状态（tag {SequenceTagLabel(ctx)}）：" +
                                 $"按武器数据时长 {throwRemaining:F2}s 收尾。" +
                                 "请确认 PlayerMotionValuesSO 的 grenadeThrowAnimTag / grenadeRegetAnimTag " +
                                 "与控制器里 Throw Grenade / Reget Grenade 两个状态的 Tag 一致。");
            }
            return FinishThrow(ctx);
        }
        return false;
    }

    /// <summary>
    /// 本段是否为**投掷段**（序列 Tag = `grenadeThrowAnimTag`）。回收段的序列是另一段动作，
    /// 落点比对、出手位置读数都只对投掷段有意义。
    /// </summary>
    bool IsThrowSegment(PlayerContext ctx) => SequenceTagName(ctx) == ctx.Values.grenadeThrowAnimTag;

    /// <summary>
    /// 出手帧调试（每次投掷只打一条）：比较
    /// ① **预测落点** = 瞄准时用"估计的出手点"算出来的落点（`GrenadeArcPreview` 留存）；
    /// ② **实际落点** = 出手帧取**手雷的真实世界位置** + 同一套方向规则（准星点 − 出手位置）重算的落点。
    /// 两者间距就是"出手点估计误差"对落点的影响量 —— 各种俯仰角各投几次，对比这些数字即可。
    /// 由 PlayerMotionValuesSO.grenadeLandingCompareDebug 控制（默认关：落点口径已验收，实测间距 0.03~0.2m）。
    /// </summary>
    void LogLandingComparison(PlayerContext ctx, float clipTime)
    {
        // 只在出手帧（clip 时间越过 OnThrowGrenade 事件时间）触发，且每次投掷只打一条
        if (landingCompared || clipTime < GrenadeThrowPathData.ReleaseTime) return;
        landingCompared = true;

        Transform grenade = ctx.GrenadeRoot;
        Shoot shoot = throwShoot;
        if (grenade == null || shoot == null || shoot.bulletData == null) return;

        float speed = shoot.bulletData.bulletInitialSpeed;
        // 重力幅度：**以手雷自己的 BulletData.gravity 为准**（与预览、投掷物飞行同一份资产）
        float g = GrenadeThrowPath.ResolveThrowGravityMagnitude(shoot.bulletData, ctx.Values);
        if (speed <= 0f || g <= 0f) return;

        Vector3 actualRelease = grenade.position;
        // 方向口径与预览同一处解析（视线远点 − 出手点，见 GrenadeThrowPath.TryGetThrowAimPoint）
        Vector3 aimPoint = ctx.LastAimPoint;
        GrenadeThrowPath.TryGetThrowAimPoint(ctx, out aimPoint);
        Vector3 dir = aimPoint - actualRelease;
        if (dir.sqrMagnitude < 1e-6f) return;
        dir.Normalize();
        float pitchDeg = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg;

        bool hasActual = GrenadeArcPreview.TryFindArcLanding(ctx, actualRelease, dir, speed, g,
                                                             out float _, out Vector3 actualLanding,
                                                             out Vector3 _);
        string actualInfo = hasActual ? FormatPoint(actualLanding) : "（弹道未碰到任何碰撞体）";

        // 模型估计的出手位置（同一时刻、同一方向）：和实际出手位置一比，就知道出手点模型当下偏了多少
        Vector3 estimatedRelease = actualRelease;
        Transform hips = GrenadeThrowPath.ResolveHips(ctx);
        GrenadeThrowPath.TryGetReleaseWorldPoint(hips, dir, out estimatedRelease);
        string releaseGap = $"  实际出手位置 {FormatPoint(actualRelease)}" +
                            $"  模型估计 {FormatPoint(estimatedRelease)}" +
                            $"  差 {Vector3.Distance(actualRelease, estimatedRelease):F2}m\n";

        if (!GrenadeArcPreview.HasLastPredictedLanding)
        {
            if (ctx.LogEnabled) Debug.Log($"[GrenadeLanding|{GrenadeArcPreview.DebugTag}] 俯仰 {pitchDeg:F1}°  预测落点（不可用）" +
                      $"  实际落点 {actualInfo}\n" + releaseGap, ctx.Transform);
            return;
        }

        Vector3 predicted = GrenadeArcPreview.LastPredictedLanding;
        string compare = hasActual
            ? $"间距 {Vector3.Distance(predicted, actualLanding):F2}m" +
              $"（水平 {HorizontalDistance(predicted, actualLanding):F2}m  高差 {Mathf.Abs(predicted.y - actualLanding.y):F2}m）"
            : "间距（无法比较：实际落点未命中地形）";

        string predictedSource = GrenadeArcPreview.LastPredictedFromTerrain ? "命中地形" : "解析兜底";
        if (ctx.LogEnabled) Debug.Log($"[GrenadeLanding|{GrenadeArcPreview.DebugTag}] 俯仰 {pitchDeg:F1}°（预测时 {GrenadeArcPreview.LastPredictedPitchDeg:F1}°）" +
                  "\n" + releaseGap +
                  $"  预测落点 {FormatPoint(predicted)}（{predictedSource}）\n" +
                  $"  实际落点 {actualInfo}    {compare}", ctx.Transform);
    }

    /// <summary>水平距离（忽略 y）。</summary>
    static float HorizontalDistance(Vector3 a, Vector3 b)
        => new Vector2(a.x - b.x, a.z - b.z).magnitude;

    /// <summary>调试用坐标格式化（2 位小数）。</summary>
    static string FormatPoint(Vector3 v) => $"({v.x:F2}, {v.y:F2}, {v.z:F2})";

    /// <summary>本段收尾：去向由 Handing 叶子实现；请求边缺失时告警（漏配边 = 状态会卡在走廊里）。</summary>
    bool FinishThrow(PlayerContext ctx)
    {
        bool hasRemaining = throwShoot != null && throwShoot.RemainingCount > 0;
        if (!RequestAfterThrow(ctx, hasRemaining))
            if (ctx.LogEnabled) Debug.LogWarning($"[ThrowGrenade] 投掷走廊的出口请求边缺失（hasRemaining={hasRemaining}，" +
                             $"段 tag={SequenceTagLabel(ctx)}）：状态停在走廊里，检查 InitStateMachine 的走廊出口边。",
                             ctx.Transform);
        return true;
    }

    /// <summary>
    /// 本段序列 Tag 哈希：首次使用时从玩家数值资产取（空 / 未配置 = 判据恒不命中，走时长兜底）。
    /// 为什么用 Tag：Tag 打在状态上而不是靠状态名/Clip 辨认，别的层播同一 clip / 同名状态也不会误命中。
    /// </summary>
    void EnsureSequenceTag(PlayerContext ctx)
    {
        if (throwSequenceTagResolved) return;
        throwSequenceTagResolved = true;

        string tag = SequenceTagName(ctx);
        if (string.IsNullOrEmpty(tag)) return;
        throwSequenceTagHash = Animator.StringToHash(tag);
    }

    /// <summary>告警文案用的 Tag 名（未配置时给出可读占位）。</summary>
    string SequenceTagLabel(PlayerContext ctx)
    {
        string tag = SequenceTagName(ctx);
        return string.IsNullOrEmpty(tag) ? "(未配置)" : tag;
    }
    #endregion
}
