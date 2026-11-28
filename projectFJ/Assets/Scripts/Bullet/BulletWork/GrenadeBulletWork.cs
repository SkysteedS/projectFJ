using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 手雷投掷物（弹种叶）：**脚本段抛物线飞行 + 首次接触交给物理 + 引信等待**（BulletDesign.md §5.5 / §10.1）。
///
/// - 调度：<see cref="BulletWork"/> 基类不写分派，本类的 <see cref="Tick"/> 只读一次相位：
///   `Live` → <see cref="TickLive"/>、`Work` → <see cref="TickWork"/>（每帧至多一次相位迁移）
/// - `Live`：**脚本接管** —— 抄上一帧位置 → <see cref="BulletWork.MoveByGravity"/>（精确步，轨迹与解析
///   抛物线逐点重合，也就是与落点预测同口径）→ 对"上一帧 → 本帧"这段位移做球扫掠；
///   当前仅检测环境，命中即记录 + 退回接触点 + 进 `Work`。怪物解析查询暂时注释保留，见 `TryResolveContact`
/// - `Work`：**物理接管**（首次接触那一帧开始）—— 打开同物体的碰撞体、把脚本段的速度交给 Rigidbody，
///   之后的反弹 / 滚动 / 二次碰撞都由 PhysX 算（重力仍按 `Data.gravity` 每 <see cref="FixedUpdate"/> 施加）；
///   同时按 `fuseSeconds`（可调）倒计时，到点判死交管理器归池。
///   引信到点后先做一次空间哈希范围粗筛，再由怪物侧做爆炸球与骨骼形状的批量求交；
///   每个单位一次爆炸最多结算一条弹片，并叠加独立于导航速度的脚本击飞位移
/// - 判死出口两个：引信到点（`Work` → `Death`）与飞行超时 / 超射程（`Live` → `Death`）
///
/// 为什么"接触前脚本、接触后物理"：落点预测给的是**首次接触点**（不含弹性后续，这是期望语义），
/// 脚本段用同一口径的解析积分 + 球扫掠才能保证"第一段落点 == 预览落点"；反弹/滚动交给 PhysX 才有真实感。
///
/// 数值口径：初速 / 重力 / 寿命 / 射程 / 扫掠半径 / 命中层全部读 `BulletData`（手雷 = `GrenadeData`；
/// 落点预测也以同一份资产的重力为准）；引信时长是本类自己的表现参数，不属于弹药资产。
/// 起点 / 朝向由发射方在 `ShotRequest` 给出（手感口径见 `GrenadeThrowPath` 与投掷走廊）。
/// </summary>
public class GrenadeBulletWork : BulletWork
{
    #region 可调参数（Inspector）
    [Header("引信")]
    [Tooltip("接触后等待时长（s）：命中进 Work 相位后等这么久起爆并判死归池")]
    [Min(0f)]
    [SerializeField] private float fuseSeconds = 2f;

    [Header("爆炸")]
    [Tooltip("爆炸范围、衰减、伤害、冲量与击飞参数（ScriptableObject）")]
    [SerializeField] private GrenadeExplosionSettings explosionSettings;

    [Header("物理（首次接触后接管）")]
    [Tooltip("接触后接管反弹 / 滚动的刚体（同物体上）；留空 = Awake 自动取同物体上的 Rigidbody。" +
             "脚本会管它的 isKinematic / useGravity / velocity：飞行段禁用、接触瞬间交速度")]
    [SerializeField] private Rigidbody body;

    [Tooltip("飞行期间关闭、接触瞬间开启的碰撞体（同物体上）；留空 = Awake 自动取同物体上的 Collider。" +
             "弹性由它的 PhysicMaterial（bounciness）决定")]
    [SerializeField] private Collider hitCollider;

    [Header("调试")]
    [Tooltip("开关 Debug.Log（接触 / 引信到点）：字符串插值每次都会分配，观察时开、压测时关")]
    [SerializeField] private bool logDebug = true;

    [Tooltip("物理读数（调摩擦 / 弹性时开）：物理接管期间每 0.25s 打印 |速度| / |角速度|（判断是在滑还是在滚），" +
             "并在 Scene 视图画出速度（红）与角速度轴（青）两个矢量")]
    [SerializeField] private bool physicsDebug;
    #endregion

    #region 本发状态
    float fuseRemaining;   // 引信剩余（s）：进 Work 时按 fuseSeconds 重置
    bool physicsActive;    // 物理是否已接管（接触那一帧起 true；归还池 / 重新借出时复位）
    bool warnedMissingBody;   // 未配刚体（退化成"接触即停"）只告警一次
    bool warnedMissingExplosionSettings;
    Vector3[] shrapnelDirections = Array.Empty<Vector3>();
    readonly HashSet<int> explodedUnits = new HashSet<int>();
    #endregion

    #region Unity 生命周期（缓存引用 / 物理接管期间的重力）
    /// <summary>
    /// 缓存宿主与物理引用并进入"池内静止态"。
    /// 注意：基类 `BulletWork.Awake` 是 private，派生类声明同名方法后 Unity 只会调用本方法
    /// （私有基类成员不会被继承查找），所以这里必须显式补一次 <see cref="BulletWork.CacheHostReferences"/>。
    /// </summary>
    void Awake()
    {
        CacheHostReferences();

        if (body == null) body = GetComponent<Rigidbody>();
        if (hitCollider == null) hitCollider = GetComponent<Collider>();

        EnterPoolPhysicsState();
    }

    /// <summary>
    /// 物理接管期间的重力：**逐 FixedUpdate 施加 `Data.gravity`**（PhysX 的 50Hz 步进），
    /// 不用 `Rigidbody.useGravity` 也不改全局 `Physics.gravity` —— 手雷的重力口径唯一出自 `GrenadeData`。
    /// 与 PhysX 自身的重力同一种积分方式（速度增量 + 位置增量），所以手感一致。
    /// </summary>
    void FixedUpdate()
    {
        if (!physicsActive || body == null || Data == null) return;
        body.velocity += Data.gravity * Time.fixedDeltaTime;
    }
    #endregion

    #region 调度（Tick 分派 / Live / Work）
    /// <summary>
    /// 每帧入口（由 <see cref="BulletManager"/> 在每个非终态调用一次）：按相位分派。
    /// 进入时只读一次相位 —— 迁移结果下一帧才被观察到，所以命中当帧不会再跑 `TickWork`。
    /// </summary>
    public override void Tick(float deltaTime)
    {
        switch (Phase)
        {
            case BulletPhase.Live: TickLive(deltaTime); break;
            case BulletPhase.Work: TickWork(deltaTime); break;
        }
    }

    /// <summary>
    /// `Live` 相位：抛物线位移 + 本帧线段球扫掠。
    /// 命中处理与枪弹同口径（记录命中 → 退回接触点 → 累计实际距离），差别只在出口是 `Work`（引信）
    /// 而不是直接判死；未命中时飞行超时 / 超射程直接判死（不经 `Work`）。
    /// </summary>
    protected override void TickLive(float deltaTime)
    {
        if (Data == null)
        {
            MarkDeath();   // 没有弹药资产无法推进（装配校验在武器侧 Shoot，这里只保证不空引用）
            return;
        }

        AddAge(deltaTime);

        SetPreviousPosition(Position);              // 基类不维护上一帧位置：不抄就没有扫掠线段
        MoveByGravity(Data.gravity, deltaTime);     // 手雷：重力来自 GrenadeData（抛物线）

        float stepDistance = StepDistance();
        Vector3 stepDirection = StepDirection();
        if (TryResolveContact(stepDirection, stepDistance, out ProjectileHitCandidate selected))
        {
            ApplySelectedContact(selected);
            return;
        }

        AddDistance(StepDistance());

        if (Age >= Data.bulletLifetime || TraveledDistance >= Data.maxRange)
            MarkDeath();   // 一直没碰到东西：按寿命 / 射程归池
    }

    /// <summary>
    /// `Work` 相位：**物理已接管**（反弹 / 滚动由 PhysX 在 FixedUpdate 里推进，本方法不写位姿），
    /// 这里按引信倒计时；到点先结算爆炸，再判死交管理器回收。
    /// </summary>
    protected override void TickWork(float deltaTime)
    {
        TickPhysicsReadout(deltaTime);

        fuseRemaining -= deltaTime;
        if (fuseRemaining > 0f) return;

        Explode();
        MarkDeath();
    }
    #endregion

    #region 扩展缝与归还复位
    /// <summary>
    /// 只查环境接触，不执行停位或物理接管。
    /// ⚠ 怪物查询临时关闭但完整保留在方法体内，恢复标记见下方注释。
    /// </summary>
    protected virtual bool TryResolveContact(Vector3 stepDirection, float stepDistance,
                                             out ProjectileHitCandidate selected)
    {
        selected = default;

        bool hasEnvironmentHit = Sweep(
            PreviousPosition, stepDirection, stepDistance,
            Data.sweepRadius, Data.hitLayerMask.value, ExcludeLayers.value,
            out RaycastHit environmentHit);

        // ⚠ 临时关闭：手雷脚本飞行阶段不再查询怪物。
        // 原因：首次接触后进入 Work / PhysX 段，而 B 档没有物理条目、A 档 Enemy 层又被
        // GrenadeBulletWork.ExcludeLayers 排除，导致扫掠阶段命中与物理段行为不一致。
        // 这段实现暂时原样保留；后续要把 Work 阶段也接入解析怪物碰撞时，恢复下面整段。
        // bool hasEnemyCandidate = QueryEnemyHits(
        //     PreviousPosition, Position, Data.sweepRadius);
        // EnemyBoneHit enemyHit = default;
        // bool hasEnemyContact = hasEnemyCandidate &&
        //                        TryGetQueriedEnemyHit(0, out enemyHit);
        //
        // const float tieEpsilon = 1e-5f;
        // if (hasEnemyContact &&
        //     (!hasEnvironmentHit || enemyHit.Distance < environmentHit.distance - tieEpsilon))
        // {
        //     selected.Source = ProjectileHitSource.Enemy;
        //     selected.EnemyHit = enemyHit;
        //     return true;
        // }

        if (hasEnvironmentHit)
        {
            selected.Source = ProjectileHitSource.Environment;
            selected.EnvironmentHit = environmentHit;
            return true;
        }

        return false;
    }

    /// <summary>对已选接触执行停位、事件与物理交接；不再做第二次命中查询。</summary>
    protected virtual void ApplySelectedContact(in ProjectileHitCandidate selected)
    {
        if (selected.Source == ProjectileHitSource.Enemy)
        {
            EnemyBoneHit enemyHit = selected.EnemyHit;
            SetEnemyHit(enemyHit);
            SetPosition(enemyHit.Point);
            AddDistance(StepDistance());
            OnEnemyContact(enemyHit);
            EnterPhysicsOnContact(enemyHit.Point, enemyHit.Normal);
            MarkWork();
            return;
        }

        if (selected.Source != ProjectileHitSource.Environment) return;
        RaycastHit hit = selected.EnvironmentHit;
        SetHit(hit);
        SetPosition(hit.point);
        AddDistance(StepDistance());
        OnHit(hit);
        EnterPhysicsOnContact(hit.point, hit.normal);
        MarkWork();
    }

    /// <summary>交接用的安全余量（m）：把刚体摆在"碰撞体刚好贴住表面"的位置，避免带着穿透进入物理。</summary>
    const float PhysicsHandoffSkin = 0.005f;

    /// <summary>进 `Work` 相位时重置引信计时（命中那一刻开始等）。</summary>
    protected override void EnterWork() => fuseRemaining = Mathf.Max(0f, fuseSeconds);

    /// <summary>
    /// **首次接触的交接**：把脚本段的结果交给物理 ——
    /// ① 位置：从"球扫掠的接触点"沿法线外推到"碰撞体刚好贴面"（`碰撞体半径 − 扫掠半径 + 安全余量`），
    ///    免得刚体一开场就带着穿透 → PhysX 的穿透恢复会把能量灌进来（表现为莫名弹一下）；
    /// ② 打开碰撞体（飞行段是关着的：既不参与物理，也不会推开路上的其它刚体）；
    /// ③ 把接触瞬间的速度交给刚体（`Velocity` 是脚本段算出来的真实速度），角速度清零、唤醒刚体。
    /// 未配刚体时静默退化成"接触即停 + 引信"（并告警一次）。
    /// </summary>
    void EnterPhysicsOnContact(Vector3 contactPoint, Vector3 contactNormal)
    {
        if (body == null)
        {
            if (!warnedMissingBody)
            {
                warnedMissingBody = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(GrenadeBulletWork)}] 未找到 Rigidbody（同物体上）：接触后无法交给物理，" +
                                 "退化为「接触即停 + 引信」。", this);
            }
            return;
        }

        float colliderRadius = ResolveColliderRadius(hitCollider);
        float nudge = Mathf.Max(0f, colliderRadius - Data.sweepRadius) + PhysicsHandoffSkin;
        SetPosition(contactPoint + contactNormal * nudge);

        if (hitCollider != null) hitCollider.enabled = true;
        body.isKinematic = false;
        body.velocity = Velocity;             // 脚本段的速度 = 接触瞬间的真实速度
        body.angularVelocity = Vector3.zero;
        body.WakeUp();
        physicsActive = true;
    }

    /// <summary>
    /// 引信到点：一次空间哈希范围粗筛 + 一次怪物侧批量弹片精测。
    /// 查询结果已按 UnitId 保证唯一；这里再做一层防御性去重，随后每个单位只调用一次受击入口。
    /// </summary>
    void Explode()
    {
        Vector3 center = body != null ? body.position : CachedTransform.position;
        RequestExplosionEffect(center, CachedTransform.forward);

        if (explosionSettings == null || !explosionSettings.IsValid)
        {
            if (!warnedMissingExplosionSettings)
            {
                warnedMissingExplosionSettings = true;
                if (enableLogs) Debug.LogWarning(
                    $"[{nameof(GrenadeBulletWork)}] 未指派有效 GrenadeExplosionSettings：本次只结束投掷物，不结算爆炸。",
                    this);
            }
            return;
        }

        int directionCount = explosionSettings.drawShrapnelDebug
            ? EnsureShrapnelDirections(explosionSettings.shrapnelRayCount)
            : 0;
        explodedUnits.Clear();

        bool hasHits = QueryEnemyExplosion(
            center,
            explosionSettings.shrapnelRange,
            explosionSettings.shrapnelRadius);

        if (directionCount > 0)
        {
            for (int i = 0; i < directionCount; i++)
            {
                Debug.DrawRay(
                    center,
                    shrapnelDirections[i] * explosionSettings.shrapnelRange,
                    new Color(1f, 0.45f, 0.1f, 0.8f),
                    2f,
                    false);
            }
        }

        int resolvedHits = 0;
        if (hasHits)
        {
            int hitCount = QueriedEnemyHitCount;
            for (int i = 0; i < hitCount; i++)
            {
                if (!TryGetQueriedEnemyHit(i, out EnemyBoneHit hit)) continue;
                if (!explodedUnits.Add(hit.UnitId)) continue;
                if (!TryGetEnemyProxy(hit, out EnemyProxy proxy)) continue;

                float t = Mathf.Clamp01(hit.Distance /
                                        Mathf.Max(1e-4f, explosionSettings.shrapnelRange));
                float damage = Mathf.Lerp(
                    explosionSettings.damageAtCenter,
                    explosionSettings.damageAtEdge,
                    t);
                damage = ApplyPowerDamageMultiplier(damage);
                float impulse = Mathf.Lerp(
                    explosionSettings.impulseAtCenter,
                    explosionSettings.impulseAtEdge,
                    t);
                float knockbackDistance = Mathf.Lerp(
                    explosionSettings.knockbackDistanceAtCenter,
                    explosionSettings.knockbackDistanceAtEdge,
                    t);
                float knockbackLift = Mathf.Lerp(
                    explosionSettings.knockbackLiftAtCenter,
                    explosionSettings.knockbackLiftAtEdge,
                    t);

                Vector3 impactDirection = hit.Point - center;
                if (impactDirection.sqrMagnitude <= 1e-8f)
                    impactDirection = hit.Normal;
                impactDirection.Normalize();

                // 击飞直接改代理位移并锁住导航；它不进入 Velocity。
                proxy.ApplyKnockback(
                    impactDirection,
                    knockbackDistance,
                    knockbackLift,
                    explosionSettings.knockbackDuration);

                float elevationDeg = Mathf.Asin(
                    Mathf.Clamp(impactDirection.y, -1f, 1f)) * Mathf.Rad2Deg;

                // 爆炸统一打头部受击格：全身骨骼仍参与命中检测，但结算骨固定为 Head、施力固定骨段末端。
                // 方向保留中心 → 实际命中点的差异，因此每个单位的倒地方向仍然不同。
                EnemyBoneHit explosionHit = hit;
                explosionHit.Bone = HumanBodyBones.Head;
                explosionHit.AlongBone = 1f;
                ApplyEnemyHit(explosionHit, impactDirection, impulse, damage, elevationDeg);
                resolvedHits++;
            }
        }

        if (logDebug)
        {
            if (enableLogs) Debug.Log(
                $"[{nameof(GrenadeBulletWork)}] 引信到点（{fuseSeconds:F2}s）：爆炸中心 {center}，" +
                $"{directionCount} 条弹片、范围 {explosionSettings.shrapnelRange:F1}m，" +
                $"命中 {resolvedHits} 个单位，Power={Power}。",
                this);
        }
    }

    /// <summary>
    /// 复用 Fibonacci 球面方向数组；方向分布只由射线下标决定，同一手雷实例跨发稳定。
    /// </summary>
    int EnsureShrapnelDirections(int requestedCount)
    {
        int count = Mathf.Max(1, requestedCount);
        if (shrapnelDirections.Length == count) return count;

        shrapnelDirections = new Vector3[count];
        const float goldenAngle = 2.39996323f;
        for (int i = 0; i < count; i++)
        {
            float y = 1f - (i + 0.5f) * 2f / count;
            float radius = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
            float angle = i * goldenAngle;
            shrapnelDirections[i] = new Vector3(
                Mathf.Cos(angle) * radius,
                y,
                Mathf.Sin(angle) * radius);
        }
        return count;
    }

    /// <summary>
    /// 怪物作为手雷首次接触面时的原实现：不调用怪物受击，只让投掷物进入物理段。
    /// ⚠ 当前飞行阶段怪物查询已临时关闭，因此本方法保留但暂不进入。
    /// </summary>
    void OnEnemyContact(in EnemyBoneHit hit)
    {
        if (!logDebug) return;

        if (enableLogs) Debug.Log($"[{nameof(GrenadeBulletWork)}] 接触怪物 UnitId={hit.UnitId}，" +
                  $"Bone={hit.Bone}，距离 {hit.Distance:F2}m、接触点 {hit.Point}；转入物理段。" +
                  "（怪物侧不施加受击/伤害）", this);
    }

    /// <summary>
    /// 池内静止态 / 飞行段姿态：刚体设成运动学（位姿由脚本写，PhysX 不插手）、关掉自带重力
    /// （重力口径唯一出自 `GrenadeData`，见 <see cref="FixedUpdate"/>）、清速度、关碰撞体。
    /// 由 <see cref="Awake"/> 与 <see cref="ResetForPool"/> 调用 —— 池复用不会继承上一发的滚动 / 速度。
    /// </summary>
    void EnterPoolPhysicsState()
    {
        physicsActive = false;

        if (body != null)
        {
            // 顺序要紧：**kinematic 刚体不支持写 angularVelocity**（Unity 会报错 "Setting angular velocity of
            // a kinematic body is not supported." 并忽略这次赋值）。所以速度要在「动态」状态下清，清完再切 kinematic；
            // 已经在 kinematic 时不必清（运动学体不累积速度，而重新交物理那一刻会显式写速度）。
            // （与 FlyingInteractableWork.EnterParkedPhysicsState 同一口径。）
            if (!body.isKinematic)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }
            body.isKinematic = true;
            body.useGravity = false;
            body.Sleep();
        }
        if (hitCollider != null) hitCollider.enabled = false;
    }

    /// <summary>碰撞体的等效半径（用于交接时的贴面外推）：球 / 胶囊取 radius，其它形状返回 0（只留安全余量）。</summary>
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

    /// <summary>命中处置（当前只有 DEBUG）：不做相位迁移 —— 本发相位由 <see cref="TickLive"/> 统一推进。</summary>
    void OnHit(in RaycastHit hit)
    {
        if (!logDebug) return;

        if (enableLogs) Debug.Log($"[{nameof(GrenadeBulletWork)}] 接触 {ColliderName(in hit)}：距离 {hit.distance:F2}m、" +
                  $"接触点 {hit.point}、接触速度 {Velocity.magnitude:F1} m/s、引信 {fuseSeconds:F2}s 后归池" +
                  $"（{(body != null ? "已交物理接管" : "无刚体：接触即停")}）。", this);
    }

    /// <summary>
    /// 归还前的复位（由 <see cref="BulletManager"/> 在归还池之前调用）：清本类的引信计时，
    /// 再把基类本发状态（请求 / 弹药 / 位置 / 速度 / 计时 / 命中结果）整体清掉、相位回 `Idle`。
    /// </summary>
    public override void ResetForPool()
    {
        EnterPoolPhysicsState();
        fuseRemaining = 0f;
        explodedUnits.Clear();
        ClearShotState();
    }

    /// <summary>命中体名字（空碰撞体时给占位串，避免调试日志自己抛空引用）。</summary>
    static string ColliderName(in RaycastHit hit) => hit.collider != null ? hit.collider.name : "(无碰撞体)";
    #endregion

    #region 物理调试（调摩擦 / 弹性时开；默认关，不产生任何开销）
    /// <summary>物理读数打印间隔（s）。</summary>
    const float ReadoutInterval = 0.25f;
    /// <summary>速度矢量在 Scene 视图里的绘制比例（m / (m/s)）。</summary>
    const float GizmoVelocityScale = 0.1f;
    /// <summary>角速度轴在 Scene 视图里的绘制比例（m / (rad/s)）。</summary>
    const float GizmoAngularScale = 0.05f;

    float readoutTimer;   // 读数节流计时

    /// <summary>
    /// 物理接管期间的读数：间隔打印 `|速度|` / `|角速度|`，用来判断"太滑"到底是**在滑**还是**在滚** ——
    /// 角速度明显非 0 且同时位移 ⇒ 在滚（调 `Rigidbody.angularDrag`）；
    /// 角速度 ≈ 0 却还在位移 ⇒ 在滑（调 PhysicMaterial 的 `Dynamic Friction`）。
    /// 由 Inspector 的 `physicsDebug` 开关控制（默认关）。
    /// </summary>
    void TickPhysicsReadout(float deltaTime)
    {
        if (!physicsDebug || body == null) return;

        readoutTimer -= deltaTime;
        if (readoutTimer > 0f) return;
        readoutTimer = ReadoutInterval;

        if (enableLogs) Debug.Log($"[{nameof(GrenadeBulletWork)}] 物理读数：|速度| {body.velocity.magnitude:F2} m/s、" +
                  $"|角速度| {body.angularVelocity.magnitude:F2} rad/s" +
                  $"（角速度非 0 且位移 = 在滚 → 调 angularDrag；角速度≈0 仍位移 = 在滑 → 调 Dynamic Friction）", this);
    }

    /// <summary>
    /// Scene 视图矢量：速度（红，比例 <see cref="GizmoVelocityScale"/>）、角速度轴（青，比例
    /// <see cref="GizmoAngularScale"/>）。只在 `physicsDebug` 打开且物理已接管时画。
    /// </summary>
    void OnDrawGizmos()
    {
        if (!physicsDebug || body == null || !physicsActive) return;

        Vector3 origin = body.position;
        Gizmos.color = Color.red;
        Gizmos.DrawRay(origin, body.velocity * GizmoVelocityScale);
        Gizmos.color = Color.cyan;
        Gizmos.DrawRay(origin, body.angularVelocity * GizmoAngularScale);
    }
    #endregion
}
