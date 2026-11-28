using UnityEngine;

/// <summary>
/// 飞行交互物（生成交互物的基类叶子）：**脚本飞行 → 首次接触交刚体 → 停稳转 kinematic → 就绪 → 立即结算**
/// （见 [InteractableDesign.md](../../Docs/InteractableDesign.md) §9 / §5.3 的立即型短路径）。掉落补给、强化走这一类；
/// 场景里摆好的固定交互物（炮塔）另起一个叶子，不走本条链路。
///
/// 一条命的完整链路：
/// 1. **出生**：`Init` 写入请求（编号 / 起点 / 初速）→ 进 `Flying`，物理上先静默
///    （`isKinematic = true` + 碰撞体关闭），位姿由脚本写（§9.1）
/// 2. **飞行段**：恒定加速度精确步（口径与 `BulletWork.MoveByGravity` 一致）+ 本帧位移的球扫掠（§9.1）
/// 3. **首次接触**：球扫掠命中 → 沿法线贴面外推 → 打开碰撞体、`isKinematic = false`、把脚本段速度交给刚体（§9.2）
/// 4. **物理段**：位姿由 PhysX 写（`useGravity = true`）；本类只等它停稳，不再写位姿（位姿唯一写入者，§5.2）
/// 5. **停稳**：线速度低于阈值并持续 `stopHoldSeconds` → 清速度 + `isKinematic = true`（**保留碰撞体**）→
///    运动侧 `Rested`、交互侧 `Unready → Ready`（§9.4）
/// 6. **就绪后**：基类的检测接管（距离 + 射线，§7）；本类**没有 `Waiting` 这一跳**——
///    检测确认可交互就立刻进 `Working`（§5.3 的立即型）
///
/// 本类不做：不碰池、不自行归池、不认识玩家状态机；检测口径在基类（所有交互物共用一份）。
/// </summary>
public class FlyingInteractableWork : InteractableWork
{
    #region 可调参数（Inspector）

    [Header("脚本飞行段")]
    [Tooltip("球扫掠半径（m，**世界空间的绝对值**）：留 0 = 自动取碰撞体的世界半径（球 / 胶囊）。\n" +
             "它就是「球心离表面多远算接触」的那个距离：配成碰撞体半径时，判定点与交接摆位点重合，" +
             "交接既不瞬移也不悬空（§9.2）。非球 / 胶囊的碰撞体推导不出半径，必须手填")]
    [SerializeField] private float sweepRadius;

    [Tooltip("飞行段球扫掠检测的层：只放静态世界几何（地形、建筑）。" +
             "飞行段碰撞体是关的，掉落物之间本来就不互相检测")]
    [SerializeField] private LayerMask collisionMask;

    [Tooltip("交接安全余量（m）：把刚体摆在「碰撞体刚好贴面」的位置，避免带着穿透进入物理（§9.2）")]
    [SerializeField] private float handoffSkin = 0.005f;

    [Header("物理段停稳判定")]
    [Tooltip("停稳速度阈值（m/s）：刚体线速度低于它、并持续 stopHoldSeconds 后判为停稳（§9.4）")]
    [SerializeField] private float stopSpeed = 0.1f;

    [Tooltip("停稳持续时长（s）：只看瞬时速度会误判——抛物线 / 弹跳的最高点速度也接近 0")]
    [SerializeField] private float stopHoldSeconds = 0.15f;

    [Header("物理引用（留空 = Awake 自动取同物体上的）")]
    [Tooltip("接触后接管反弹 / 滚动的刚体（同物体上）。本类会管它的 isKinematic / useGravity / velocity")]
    [SerializeField] private Rigidbody body;

    [Tooltip("飞行段关闭、接触瞬间开启的碰撞体（同物体上）")]
    [SerializeField] private Collider hitCollider;

    [Header("调试")]
    [Tooltip("开：打印交接、停稳、进入 Working。字符串插值每次都会分配，压测时关")]
    [SerializeField] private bool logDebug = true;

    #endregion

    #region 本具状态

    Vector3 velocity;          // 脚本段速度（m/s）；交接后由刚体接管，本字段不再使用
    Vector3 previousPosition;  // 上一帧位置（球扫掠的线段起点）
    bool physicsOwnsPose;      // 位姿唯一写入者：false = 脚本写，true = PhysX 写（同手雷的 physicsActive）
    float settleHold;          // 线速度低于阈值的持续时长（s）
    float resolvedSweepRadius; // 实际使用的扫掠半径（Awake 解析一次：手填值优先，否则按碰撞体推导）
    bool warnedGravityMismatch;  // 请求重力与 Physics.gravity 不一致只告警一次（不随归还复位：一具一辈子一次）
    bool warnedSweepHitInteractable;  // 飞行段扫掠撞到同伴只告警一次（配置诊断）
    bool warnedUnknownColliderRadius;  // 碰撞体不是球/胶囊只告警一次（配置诊断）
    bool warnedSweepRadiusMismatch;    // 扫掠半径与碰撞体半径不一致只告警一次（配置诊断）
    IInteractor pendingInteractor;     // 本帧检测确认的交互主体（进 Working 时投递用）；归还池时清掉

    /// <summary>扫掠半径与碰撞体半径的容差（m）：超过它就认为"两者没对齐"，交接位置会有位移。</summary>
    const float SweepRadiusTolerance = 0.02f;

    #endregion

    /// <summary>请求重力与 `Physics.gravity` 的容差（m/s²）平方：超过它才算"口径不一致"。</summary>
    const float GravityMismatchEpsilonSqr = 0.01f;

    #region Unity 生命周期

    /// <summary>
    /// 缓存宿主与物理引用，并把两条链与物理都摆回"池内静止态"。
    /// 注意：基类的 `Awake` 是 private，派生类声明同名方法后 Unity 只会调用本方法，
    /// 所以这里必须自己补一次 <see cref="InteractableWork.CacheHostReferences"/> 与 `EnterParkedState`。
    /// 另外 `isKinematic + 碰撞体关闭` 必须在**池 `Rent` 的激活瞬间**就已经成立，
    /// 否则这一具会在池容器原点实打实地参与一帧物理（§9.5）。
    /// </summary>
    private void Awake()
    {
        CacheHostReferences();
        if (body == null) body = GetComponent<Rigidbody>();
        if (hitCollider == null) hitCollider = GetComponent<Collider>();

        resolvedSweepRadius = ResolveSweepRadius();

        EnterParkedState();          // 两条链：Rested + Unready
        EnterParkedPhysicsState();   // 物理上静默
    }

    #endregion

    #region 调度（基类不写分派，本类自己按相位调）

    /// <summary>
    /// 每帧入口（由管理器对存活集合的每一具调用一次）：位姿 + 检测。
    /// 两条链各管各的——运动侧按 `MotionPhase` 走脚本 / 物理，交互侧由基类检测按 `Phase` 自判。
    /// </summary>
    public override void Tick(float deltaTime, IInteractor interactor)
    {
        TickMotion(deltaTime);                  // 位姿：脚本段推进 / 物理段只等停稳
        TickDetection(deltaTime, interactor);   // 检测：只在 Ready 相位做（基类内部自判）
    }

    /// <summary>位姿推进：`Flying` 时才动，且任一时刻只有一个写入者（脚本或 PhysX）。</summary>
    protected override void TickMotion(float deltaTime)
    {
        if (MotionPhase != InteractableMotionPhase.Flying) return;   // 已停稳：位姿不再变化

        if (physicsOwnsPose) TickPhysicsSettle(deltaTime);   // 物理段：位姿由 PhysX 写，这里只等停稳
        else TickScriptFlight(deltaTime);                    // 脚本段：位姿由脚本写
    }

    #endregion

    #region 脚本飞行段（§9.1）

    /// <summary>
    /// 恒定加速度**精确步**（口径与 `BulletWork.MoveByGravity` 一致：`p += v·dt + ½a·dt²`、`v += a·dt`），
    /// 再拿"上一帧 → 本帧"这段位移做球扫掠。
    /// 重力取**生成请求里的值**（发射器默认填 `Physics.gravity`，于是与物理段同源、交接不跳变）。
    /// </summary>
    void TickScriptFlight(float deltaTime)
    {
        previousPosition = CachedTransform.position;

        Vector3 gravity = Spawn.Gravity;
        Vector3 nextPosition = previousPosition
                             + velocity * deltaTime
                             + gravity * (HalfStepSquareCoefficient * deltaTime * deltaTime);
        velocity += gravity * deltaTime;

        Vector3 delta = nextPosition - previousPosition;
        float stepDistance = delta.magnitude;

        // 飞行段碰撞体是关的（EnterParkedPhysicsState），所以这一段不会与任何东西产生接触；
        // 接触完全由这次球扫掠判定（与手雷 Live 相位同一口径）。
        if (stepDistance > 0f
            && Physics.SphereCast(previousPosition, resolvedSweepRadius, delta / stepDistance, out RaycastHit hit,
                                  stepDistance, collisionMask, QueryTriggerInteraction.Ignore))
        {
            EnterPhysicsOnContact(hit);
            return;   // 交接后本帧不再写位姿，接下来由 PhysX 接手
        }

        CachedTransform.position = nextPosition;
    }

    /// <summary>精确步里 ½ 那个系数（与 `BulletWork` 同名常量同源）。</summary>
    const float HalfStepSquareCoefficient = 0.5f;

    #endregion

    #region 接触交接（§9.2）

    /// <summary>
    /// 首次接触的交接：把脚本段的结果交给物理 ——
    /// ① 位置：从球扫掠的接触点沿法线外推到"碰撞体刚好贴面"
    ///    （`碰撞体半径 − 扫掠半径 + 安全余量`），免得刚体一开场就带着穿透 →
    ///    PhysX 的穿透恢复会把能量灌进来（表现为莫名其妙弹一下）；
    /// ② 打开碰撞体（飞行段是关着的：既不参与物理，也不会推开路上的其它刚体）；
    /// ③ 把接触瞬间的速度交给刚体，角速度清零、唤醒刚体。
    /// 未配刚体时退化成"接触即停"，并告警一次。
    /// </summary>
    void EnterPhysicsOnContact(in RaycastHit hit)
    {
        if (body == null)
        {
            if (logDebug)
            {
                if (enableLogs) Debug.LogWarning($"[{nameof(FlyingInteractableWork)}] 同物体上没有 Rigidbody：接触后无法交给物理，" +
                                 "退化为止损即停。", this);
            }
            EnterRest();
            return;
        }

        // 摆位：把位姿摆在「碰撞体刚好贴面」的地方。
        // hit.point 是障碍**表面**上的接触点，所以球心应放在它沿法线一个「摆位半径」之外：
        // - 球 / 胶囊：摆位半径 = 它的等效半径 R ⇒ 碰撞体的最低点正好落在表面上
        // - 其它形状（凸网格等）：R 无从推导，退回 sweepRadius ⇒ 摆位等于"球心停在原地"，
        //   只会让网格略微嵌进或悬离表面，但**不会瞬移**（瞬移正是改动前那个公式的毛病：
        //   `Max(0, R − r)` 在 R 未知时恒为 0，位姿被拉到"接触点上方 5mm"，等于往下跳了一整个 sweepRadius）
        float colliderRadius = ResolveColliderRadius(hitCollider);
        float placeRadius = colliderRadius > 0f ? colliderRadius : resolvedSweepRadius;
        CachedTransform.position = hit.point + hit.normal * (placeRadius + handoffSkin);

        WarnRadiusConfigIfSuspicious(colliderRadius);

        // 飞行段的扫掠**只该命中静态世界几何**。命中了另一个交互物，就是 collisionMask 里混进了交互物层——
        // 表现是"物品在半空莫名停住"（撞上了先前落下的同伴，或者被同伴的碰撞体接住）。
        if (!warnedSweepHitInteractable && hit.collider != null
            && hit.collider.GetComponentInParent<InteractableWork>() != null)
        {
            warnedSweepHitInteractable = true;
            if (enableLogs) Debug.LogWarning($"[{nameof(FlyingInteractableWork)}] 飞行段的球扫掠命中了另一个交互物「{hit.collider.name}」：" +
                             "collisionMask 里混进了交互物层。它只该放静态世界几何，否则掉落物会在半空被同伴挡住。", this);
        }

        // 飞行段用请求里的重力，交接之后刚体用的是 Physics.gravity。两者不一致时这一帧速度会有一次跳变——
        // 那是调试弧线的代价，开发期提醒一次就够。
        if (!warnedGravityMismatch
            && (Spawn.Gravity - Physics.gravity).sqrMagnitude > GravityMismatchEpsilonSqr)
        {
            warnedGravityMismatch = true;
            if (enableLogs) Debug.LogWarning($"[{nameof(FlyingInteractableWork)}] 生成请求的重力 {Spawn.Gravity} 与 " +
                             $"Physics.gravity {Physics.gravity} 不一致：交给刚体后重力口径换成 Physics.gravity，" +
                             "交接那一帧速度会跳变。仅供调试用，正式参数请保持一致。", this);
        }

        if (hitCollider != null) hitCollider.enabled = true;
        body.isKinematic = false;
        body.useGravity = true;
        body.velocity = velocity;              // 脚本段算出的真实速度 = 接触瞬间的速度
        body.angularVelocity = Vector3.zero;
        body.WakeUp();

        physicsOwnsPose = true;
        settleHold = 0f;

        if (logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(FlyingInteractableWork)}] 首次接触（{ColliderName(in hit)}，层 {LayerNameOf(hit.collider)}）：" +
                      $"本帧扫掠 {hit.distance:F3}m、接触速度 {velocity.magnitude:F1} m/s、" +
                      $"摆位距接触点 {placeRadius + handoffSkin:F3}m" +
                      $"（扫掠半径 {resolvedSweepRadius:F3}、碰撞体半径 {(colliderRadius > 0f ? colliderRadius.ToString("F3") : "未知")}）" +
                      " → 交刚体接管。", this);
        }
    }

    /// <summary>
    /// 碰撞体的等效半径（交接贴面外推用）：球 / 胶囊取 radius，其它形状返回 0
    /// （那时外推量只剩安全余量，所以 `sweepRadius` 必须按实际半径配好）。
    /// </summary>
    static float ResolveColliderRadius(Collider collider)
    {
        if (collider == null) return 0f;

        Vector3 scale = collider.transform.lossyScale;
        float scaleMax = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));

        switch (collider)
        {
            case SphereCollider sphere: return sphere.radius * scaleMax;
            case CapsuleCollider capsule: return capsule.radius * scaleMax;
            default: return 0f;
        }
    }

    /// <summary>
    /// 解析本具实际使用的扫掠半径：**手填值优先**；留空（≤ 0）时按碰撞体的世界半径自动推导。
    /// 自动推导的意义是让「判定半径」与「摆位半径」天然相等——球心离表面一个半径时判定接触，
    /// 交接又把它摆在离表面一个半径处，于是位姿原地不动、碰撞体刚好贴面（§9.2）。
    /// 非球 / 胶囊的碰撞体推导不出半径，只能用包围盒最大半长估算（略保守）并开发期提醒一次。
    /// </summary>
    float ResolveSweepRadius()
    {
        if (sweepRadius > 0f) return sweepRadius;

        float colliderRadius = ResolveColliderRadius(hitCollider);
        if (colliderRadius > 0f) return colliderRadius;

        if (hitCollider == null) return 0f;   // 没碰撞体：球扫掠退化成射线（半径 0）

        Vector3 extents = hitCollider.bounds.extents;
        float estimate = Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z));

        if (estimate > 0f && !warnedUnknownColliderRadius)
        {
            warnedUnknownColliderRadius = true;
            if (enableLogs) Debug.LogWarning($"[{nameof(FlyingInteractableWork)}] 碰撞体「{hitCollider.name}」不是球 / 胶囊，" +
                             "且未手填 sweepRadius：暂用包围盒最大半长估算。建议改用 SphereCollider，" +
                             "或按「原点到最远表面」的距离手填一个值。", this);
        }

        return estimate;
    }

    /// <summary>命中体名字（空碰撞体时给占位串，避免调试日志自己抛空引用）。</summary>
    static string ColliderName(in RaycastHit hit) => hit.collider != null ? hit.collider.name : "(无碰撞体)";

    /// <summary>命中体所在层的名字（没命名就给层号）——用来一眼看出撞的是地形还是别的什么东西。</summary>
    static string LayerNameOf(Collider collider)
    {
        if (collider == null) return "(无)";

        int layer = collider.gameObject.layer;
        string name = LayerMask.LayerToName(layer);
        return string.IsNullOrEmpty(name) ? $"Layer {layer}" : name;
    }

    /// <summary>
    /// 手填了扫掠半径、又和碰撞体半径明显不一致时提醒一次：接触判定点与交接摆位点会各偏一点，
    /// 表现是交接那一帧有位移（偏小则带穿透、偏大则悬空）。
    /// 留空自动推导时两者必然相等，所以这里只针对手填值。
    /// </summary>
    void WarnRadiusConfigIfSuspicious(float colliderRadius)
    {
        if (warnedSweepRadiusMismatch) return;
        if (sweepRadius <= 0f) return;      // 自动推导：两者必然相等
        if (colliderRadius <= 0f) return;   // 碰撞体半径未知，没什么可比的
        if (Mathf.Abs(colliderRadius - sweepRadius) <= SweepRadiusTolerance) return;

        warnedSweepRadiusMismatch = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(FlyingInteractableWork)}] sweepRadius {sweepRadius:F3} 与碰撞体半径 " +
                         $"{colliderRadius:F3} 差了 {Mathf.Abs(colliderRadius - sweepRadius):F3}m：" +
                         "接触判定点与交接摆位会各偏一点。建议把 sweepRadius 配成碰撞体的世界半径。", this);
    }

    #endregion

    #region 物理段停稳（§9.4）

    /// <summary>
    /// 停稳判定（"刚体无速度"的口径）：线速度低于阈值并**持续** `stopHoldSeconds` 才算停稳。
    /// 只看瞬时速度会把抛物线顶点和每次弹跳的最高点误判成停稳（那两处速度也接近 0）。
    /// 物理段的位姿一律由 PhysX 写，本方法一个字都不写位姿。
    /// </summary>
    void TickPhysicsSettle(float deltaTime)
    {
        if (body == null)
        {
            EnterRest();
            return;
        }

        if (body.velocity.sqrMagnitude > stopSpeed * stopSpeed)
        {
            settleHold = 0f;
            return;
        }

        settleHold += deltaTime;
        if (settleHold < stopHoldSeconds) return;

        EnterRest();
    }

    /// <summary>
    /// 停稳：清速度 → 转 kinematic 静止态 → 两条链同时推进
    /// （运动侧 `Rested`、交互侧 `Unready → Ready`）。
    ///
    /// **顺序不能反**：交互侧的"可被检测"以运动侧已落定为前提（§7.4）。
    /// **保留碰撞体**：静止态仍要能被子弹打到、被射线查到，但运动学体不参与求解、也不会被推动，
    /// 所以这具之后既不花物理开销，也不会被怪物踢走（§9.4）。
    /// </summary>
    void EnterRest()
    {
        if (body != null)
        {
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
            body.useGravity = false;
            body.isKinematic = true;
        }

        physicsOwnsPose = false;
        settleHold = 0f;

        MarkRested();   // 运动链
        MarkReady();    // 交互链：从 Unready 进 Ready，开始参与可交互检测

        if (logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(FlyingInteractableWork)}] 停稳：转 kinematic 静止态并进入 Ready（开始参与可交互检测）。", this);
        }
    }

    #endregion

    #region 结算（立即型：Ready → Working → Consumed 同帧走完）

    /// <summary>
    /// 本类是**立即型**：检测确认"此刻可交互"就直接进结算，没有 `Waiting` 这一跳（§5.3 的短路径）。
    /// 先记下这次交互的主体，`EnterWorking` 里要往它身上投递补给（投递面只有结算这一处用到）。
    /// 按键型子类只要不重写本方法，就会走基类默认的 `MarkWaiting()`。
    /// </summary>
    protected override void OnDetectionConfirmed(IInteractor interactor)
    {
        pendingInteractor = interactor;
        MarkWorking();
    }

    /// <summary>
    /// 进入结算：把补给投递给交互主体（`IInteractor.AddResource(编号, 数量)`，由对方查注册表落到具体数据），
    /// 然后**立刻进终态 `Consumed`**——这一具的使命到此结束，等管理器本帧第 3 步回收（§6.1）。
    ///
    /// 投递不成功（没记到主体 / 编号查不到 / 数量无效）也照样进终态：那一具已经被玩家"用掉"了，
    /// 留在场上等重试只会重复触发；配置问题由投递方自己告警。
    /// </summary>
    protected override void EnterWorking()
    {
        if (pendingInteractor != null)
        {
            pendingInteractor.AddResource(ResourceId, ResourceAmount);
        }

        if (logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(FlyingInteractableWork)}] 进入 Working：投递补给" +
                      $"（编号「{ResourceId}」、数量 {ResourceAmount}）→ 直接进终态等回收。", this);
        }

        MarkConsumed();   // Work → Death：终态，管理器本帧第 3 步复位并归还池
    }

    #endregion

    #region 出生与归还复位（§9.5）

    /// <summary>
    /// 进入飞行：取请求里的初速，并把物理摆成静默态（kinematic + 碰撞体关闭）。
    /// 这一条必须在激活瞬间成立——池的 `Rent` 会先 `SetActive(true)`，随后才调 `Init`。
    /// </summary>
    protected override void EnterFlying()
    {
        velocity = InitialVelocity;
        previousPosition = CachedTransform.position;
        physicsOwnsPose = false;
        settleHold = 0f;

        EnterParkedPhysicsState();
    }

    /// <summary>
    /// 归还前的复位（管理器在归还池之前调用）：物理侧摆回静默态，脚本段状态清零，
    /// 最后交回基类把两条链复位（基类还会补一次 `ExitWaiting`，防高亮泄漏）。
    /// </summary>
    public override void ResetForPool()
    {
        EnterParkedPhysicsState();

        velocity = Vector3.zero;
        previousPosition = Vector3.zero;
        physicsOwnsPose = false;
        settleHold = 0f;
        pendingInteractor = null;   // 别留着上一发的主体引用（它可能是池外的旧对象）

        base.ResetForPool();
    }

    /// <summary>
    /// 物理上静默：kinematic + 关重力 + 清速度 + **关碰撞体**。
    /// 出生、归还池、复位都走这里（与 `GrenadeBulletWork.EnterPoolPhysicsState` 同口径）。
    /// </summary>
    void EnterParkedPhysicsState()
    {
        if (body != null)
        {
            // 顺序要紧：**kinematic 刚体不支持写 angularVelocity**（Unity 会报错并忽略赋值），
            // 所以速度要在「动态」状态下清，清完再切 kinematic。
            // 已经在 kinematic 时不必清：运动学体不会累积速度，而重新交物理那一刻会显式写速度。
            if (!body.isKinematic)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }
            body.isKinematic = true;
            body.useGravity = false;
        }

        if (hitCollider != null) hitCollider.enabled = false;
    }

    #endregion
}
