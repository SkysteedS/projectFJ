using UnityEngine;

/// <summary>
/// 子弹相位（子弹自己的生命周期，只由子弹改写；与池写入的 <see cref="PooledState"/> 是两件事）。
/// - <see cref="Idle"/>：未发射 / 刚归还 —— **表示"不做工作"**，因此没有对应的 Enter 回调；子弹自己也
///   **无法离开 Idle**（只能由管理器在发射时经 <see cref="BulletWork.Init"/> 带出去）。它出现在在飞列表
///   里即为状态流出错。
/// - <see cref="Live"/>：飞行中。
/// - <see cref="Work"/>：命中之后（引信 / 停驻 / 结算等后续工作）。
/// - <see cref="Death"/>：终态，管理器下一帧复位并归还池（BulletDesign.md §5.1）。
/// </summary>
public enum BulletPhase
{
    Idle,
    Live,
    Work,
    Death,
}

/// <summary>
/// 子弹元素**基类**：被 <see cref="BulletPool"/> 池化的元素，实现 [IPooledElement](../../Pool/IPooledElement.cs) 契约。
/// **本类只提供"工具"与"空壳"，不含任何调度、不含任何策略**（BulletDesign.md §5.5）：
///
/// - **工具**（非虚）：写状态（<see cref="SetPosition"/> / <see cref="SetPreviousPosition"/> /
///   <see cref="SetHit"/> / <see cref="AddAge"/> / <see cref="AddDistance"/> / <see cref="ClearShotState"/>）、
///   运动（<see cref="AddVelocity"/> / <see cref="Move"/> / <see cref="MoveByVelocity"/> /
///   <see cref="MoveByGravity"/>）、
///   迁相位（<see cref="MarkLive"/> / <see cref="MarkWork"/> / <see cref="MarkDeath"/>）、
///   做查询（<see cref="StepDistance"/> / <see cref="StepDirection"/> / <see cref="Sweep"/> /
///   <see cref="IsPreviousHit"/>）。
///   每个只做一件事、只认入参，**不含任何流程与业务判断**。
/// - **空壳**（虚）：<see cref="EnterLive"/> / <see cref="EnterWork"/> / <see cref="EnterDeath"/> /
///   <see cref="Tick"/> / <see cref="TickLive"/> / <see cref="TickWork"/> / <see cref="ResetForPool"/>
///   **全是空方法体** —— 调度与行为由子类自己写（谁在什么相位调什么、何时迁相位、何时结束）。
/// - **唯一的非虚流程**：<see cref="Init"/>（管理器 `Rent` 之后的固定入口），它只写基类状态并
///   <see cref="MarkLive"/>（进 `Live`，顺带触发 `EnterLive`）。
///
/// 相位只能经 <see cref="MarkLive"/> / <see cref="MarkWork"/> / <see cref="MarkDeath"/> 迁移（`Phase` 是
/// 私有 setter），迁移的同时触发对应的空壳 `Enter`；`Idle` 由 <see cref="ClearShotState"/> 回到，没有 Enter 回调。
///
/// 本类不做：不碰池、不自行归池、不实现 `Update`、不认识武器与输入。
/// 池契约部分（宿主缓存 / `OwnPool` / `State` / 报丧）与仿真部分互不干涉：
/// - 宿主引用缓存：实例创建后由池调用 <see cref="CacheHostReferences"/> 写入
/// - 生命周期归属：`OwnPool` / `State` 由池写入、本类只存；本类负责在 `OnDestroy` 里向池报丧
/// </summary>
public class BulletWork : MonoBehaviour, IPooledElement
{
    [Header("日志")]
    [SerializeField, Tooltip("启用该子弹组件及其派生类的全部日志（含警告与错误）；默认关闭。")]
    protected bool enableLogs = false;

    protected enum ProjectileHitSource
    {
        None,
        Environment,
        Enemy,
    }

    /// <summary>本段扫掠的已选命中；只表达裁决结果，不施加任何副作用。</summary>
    protected struct ProjectileHitCandidate
    {
        public ProjectileHitSource Source;
        public RaycastHit EnvironmentHit;
        public EnemyBoneHit EnemyHit;
    }

    [System.Serializable]
    public sealed class TrailMaterialVariant
    {
        [SerializeField] private TrailRenderer targetRenderer;
        [SerializeField] private Material normalMaterial;
        [SerializeField] private Material powerMaterial;

        public TrailRenderer TargetRenderer => targetRenderer;
        public Material NormalMaterial => normalMaterial;
        public Material PowerMaterial => powerMaterial;
    }

    [System.Serializable]
    public sealed class ParticleMaterialVariant
    {
        [SerializeField] private ParticleSystem targetParticleSystem;
        [SerializeField] private Material normalMaterial;
        [SerializeField] private Material powerMaterial;

        public ParticleSystem TargetParticleSystem => targetParticleSystem;
        public Material NormalMaterial => normalMaterial;
        public Material PowerMaterial => powerMaterial;
    }

    private sealed class TrailMaterialCache
    {
        public TrailRenderer Renderer;
        public Material Original;
        public Material Normal;
        public Material Power;
    }

    private sealed class ParticleMaterialCache
    {
        public ParticleSystemRenderer Renderer;
        public Material Original;
        public Material Normal;
        public Material Power;
    }

    #region 池契约（宿主缓存 / OwnPool / State / 报丧）
    private Transform cachedTransform;    // 宿主 Transform 缓存（创建后写入，销毁前一直有效）
    private GameObject cachedGameObject;  // 宿主 GameObject 缓存（同上）

    /// <summary>自缓存的宿主 Transform；在 CacheHostReferences 之后有效。</summary>
    public Transform CachedTransform => cachedTransform;

    /// <summary>自缓存的宿主 GameObject；在 CacheHostReferences 之后有效。</summary>
    public GameObject CachedGameObject => cachedGameObject;

    /// <summary>
    /// 所属池（记的是"发牌的池"，不是借用方）：创建时由池写入一次，池的唯一销毁出口会置回 null
    /// 表示脱钩。只由池写入，业务不得修改——池靠它判定归属与收报丧。
    /// </summary>
    public IPool OwnPool { get; set; }

    /// <summary>借用状态：借出时由池置 Active、归还后置 Idle。只由池写入，业务不得修改。</summary>
    public PooledState State { get; set; }

    /// <summary>缓存宿主引用：由池在实例创建后调用，重复调用无副作用。</summary>
    public void CacheHostReferences()
    {
        cachedTransform = transform;
        cachedGameObject = gameObject;
        CacheMaterialVariantTargets();
    }

    private void Awake()
    {
        CacheHostReferences();   // 兜底：非池化摆放（直接拖进场景）时也能保证缓存有效
    }

    /// <summary>
    /// Unity 的销毁消息：把销毁这件事转告给池。
    /// - DestroyClaim 是接口的默认实现（校验与限制都在里面），这里不要自己再写判断
    /// - 必须转成接口类型调用：默认接口成员不是实现类的成员（见 IPooledElement 契约）
    /// - 只做一次托管方法调用，不访问任何原生成员（此刻 transform / gameObject 可能已失效，
    ///   而且这可能发生在场景卸载或退出播放的中途，见 PoolDesign.md §4.7）
    /// - **退出播放 / 应用退出时直接跳过**：那一刻全场一起拆除、池也一起消亡（池的 OnDestroy 与子物体
    ///   的销毁顺序并不确定，池没法可靠地先脱钩），属于"整体拆除"而不是"绕过 Release 销毁在外实例"，
    ///   报丧与告警都没有意义 —— 不跳过就会在"手雷还在飞时按停止"这种情况下刷一条假告警。
    ///   游玩中的销毁（`Application.isPlaying` 为 true，含场景卸载）照旧报丧，契约校验不受影响。
    /// </summary>
    private void OnDestroy()
    {
        if (!Application.isPlaying) return;
        ((IPooledElement)this).DestroyClaim();
    }
    #endregion

    #region 组件配置（Inspector 配置 / 外部可改写；与"每发状态"分开，池复用时不复位）
    /// <summary>
    /// 排除层（排除清单）：本弹扫掠时不命中的层。**组件级配置，不是每发状态**。
    /// Inspector 上按弹种配置，也可以由外部（发射方 / 管理器 / 防御物 / 敌人）在发射前后改写 ——
    /// 同一套弹数据服务不同发射者时，用它在外部补上"别打自己人"。
    /// 有效掩码 = 命中层 &amp; ~本值（见 <see cref="Sweep"/>）；0 = 不排除。
    /// 注意：池复用不会自动复位本值，外部若按发修改需自行负责复位（或每发都写一次）。
    /// </summary>
    [SerializeField, Tooltip("排除层：本弹扫掠时不命中的层。有效掩码 = 命中层 & ~本值；0 = 不排除。" +
                             "组件级配置，可在运行期由外部改写")]
    private LayerMask excludeLayers;

    [Header("Buff 弹道材质")]
    [Tooltip("子弹自身 TrailRenderer 的 Normal / Power 首材质映射")]
    [SerializeField] private TrailMaterialVariant[] trailMaterialVariants;

    [Tooltip("子弹自身 ParticleSystem 的 Normal / Power 首材质映射；Renderer 从粒子系统所在物体获取")]
    [SerializeField] private ParticleMaterialVariant[] particleMaterialVariants;

    private TrailMaterialCache[] trailMaterialCaches;
    private ParticleMaterialCache[] particleMaterialCaches;
    private bool materialVariantsCached;

    /// <summary>排除层（可读可写）：改写本弹的排除清单，语义见 <see cref="excludeLayers"/>。</summary>
    public LayerMask ExcludeLayers
    {
        get => excludeLayers;
        set => excludeLayers = value;
    }
    #endregion

    #region 本发数据（Init 写入、子类经访问器与工具读写）
    ShotRequest request;        // 本发发射请求（Init 时存成变量：起点 / 朝向 / 弹药资产）
    BulletData data;            // 本发弹药资产（= request.Bullet）
    Vector3 position;           // 当前位置（世界坐标）
    Vector3 previousPosition;   // 上一帧位置（子类自己维护：每帧推进前把 Position 抄进来）
    Vector3 velocity;           // 当前速度向量（m/s）
    float age;                  // 已飞行时长（s）
    float distance;             // 已飞行距离（m）
    RaycastHit previousHitInfo; // 上一次命中的结果（SetHit 时把旧的滚进来）：穿透类子弹靠它跳过刚打中的目标
    EnemyHitQueryService enemyHitQuery; // BulletManager 注入；未接怪物命中时保持 null
    BulletEffectManager bulletEffectManager; // BulletManager 每发注入；子弹 Prefab 不持有场景实例
    #endregion

    #region 相位与命中结果
    /// <summary>当前相位（只能经 <see cref="MarkLive"/> / <see cref="MarkWork"/> / <see cref="MarkDeath"/> /
    /// <see cref="ClearShotState"/> 改写）。管理器只关心它还能不能工作（Live / Work）。</summary>
    public BulletPhase Phase { get; private set; } = BulletPhase.Idle;

    /// <summary>本发是否带能量 Buff；由 ShotRequest 在 Init 时固定，飞行期间不再查询。</summary>
    public bool Power { get; private set; }

    /// <summary>本发是否已经命中（<see cref="SetHit"/> 写入）。</summary>
    public bool HasHit { get; private set; }

    /// <summary>本发的命中结果（<see cref="SetHit"/> 写入；未命中时为 default）。</summary>
    public RaycastHit HitInfo { get; private set; }

    /// <summary>本发是否命中了解析怪物单位。</summary>
    public bool HasEnemyHit { get; private set; }

    /// <summary>本发命中的解析怪物结果；未命中时为 default。</summary>
    public EnemyBoneHit EnemyHitInfo { get; private set; }

    /// <summary>上一次命中的结果（<see cref="SetHit"/> 记录新命中时把旧的滚进来；没命中过时为 default）。</summary>
    protected RaycastHit PreviousHitInfo => previousHitInfo;
    #endregion

    #region 访问器（纯读工具；子类写自己的调度时用它们取数据）
    /// <summary>本发发射请求（Init 时写入）。</summary>
    protected ShotRequest Request => request;

    /// <summary>本发弹药资产（= `Request.Bullet`，只读引用）。</summary>
    protected BulletData Data => data;

    /// <summary>当前位置（世界坐标，只读；写位置请用 <see cref="SetPosition"/>）。</summary>
    protected Vector3 Position => position;

    /// <summary>上一帧位置（只读）。基类不维护它 —— 子类在每帧推进前用 <see cref="SetPreviousPosition"/> 抄一次。</summary>
    protected Vector3 PreviousPosition => previousPosition;

    /// <summary>当前速度向量（m/s）；可写（追踪 / 减速 / 反弹直接改它）。</summary>
    protected Vector3 Velocity { get => velocity; set => velocity = value; }

    /// <summary>已飞行时长（s）。</summary>
    protected float Age => age;

    /// <summary>已飞行距离（m）。</summary>
    protected float TraveledDistance => distance;

    /// <summary>当前命中冲量大小（N·s）= 子弹重量 × 当前速度大小；速度已包含重力累积。</summary>
    protected float ImpactImpulseMagnitude => data != null ? data.bulletWeight * velocity.magnitude : 0f;

    /// <summary>本发最终伤害 = BulletData.damage × 能量 Buff 倍率。</summary>
    protected float CurrentDamage =>
        data != null ? ApplyPowerDamageMultiplier(data.damage) : 0f;

    /// <summary>把能量 Buff 伤害倍率应用到任意基础伤害；手雷爆炸等固定伤害也使用。</summary>
    protected float ApplyPowerDamageMultiplier(float baseDamage)
    {
        return Power && data != null
            ? baseDamage * Mathf.Max(0f, data.powerDamageMultiplier)
            : baseDamage;
    }
    #endregion

    #region 初始化流程（唯一的非虚流程；管理器在 Rent 之后调用）
    /// <summary>
    /// 初始化本发：请求存成变量 → 按请求摆好位姿与初速 → 清空命中结果 → <see cref="MarkLive"/>。
    /// 方向 = `request.Rotation * Vector3.forward`；初速从弹药资产读，所以请求里不重复携带。
    /// 子弹是自身位姿的唯一写入者（管理器只借出 / 归还 / 调度）。
    /// 每发初始化不在这里写（它属于子类），写在 `EnterLive` 里 —— 那是本流程的最后一步。
    /// </summary>
    public void Init(in ShotRequest shotRequest)
    {
        request = shotRequest;
        data = shotRequest.Bullet;
        Power = shotRequest.Power;
        ApplyPowerMaterialVariants();

        position = shotRequest.Origin;
        previousPosition = shotRequest.Origin;
        velocity = (shotRequest.Rotation * Vector3.forward) * (data != null ? data.bulletInitialSpeed : 0f);
        age = 0f;
        distance = 0f;

        HasHit = false;
        HitInfo = default;
        previousHitInfo = default;
        HasEnemyHit = false;
        EnemyHitInfo = default;

        CachedTransform.SetPositionAndRotation(shotRequest.Origin, shotRequest.Rotation);
        MarkLive();   // 进 Live（并触发 EnterLive）
    }
    #endregion

    #region 空壳（虚、空方法体；调度与行为全部由子类自己写）
    /// <summary>进入 `Live`（发射）时触发。数据已就绪：<see cref="Request"/> / <see cref="Data"/> / <see cref="Velocity"/>。</summary>
    protected virtual void EnterLive() { }

    /// <summary>进入 `Work`（命中）时触发。命中结果见 <see cref="HitInfo"/>（由 <see cref="SetHit"/> 记录）。</summary>
    protected virtual void EnterWork() { }

    /// <summary>进入 `Death`（结束）时触发。只会触发一次（见 <see cref="MarkDeath"/>）。</summary>
    protected virtual void EnterDeath() { }

    /// <summary>
    /// 每帧入口：由 <see cref="BulletManager"/> 在每个非终态调用一次。**基类不写任何分派** ——
    /// 子类自己按 <see cref="Phase"/> 决定调什么（想用下面的 <see cref="TickLive"/> / <see cref="TickWork"/>
    /// 就在重写里分派过去，也可以完全不使用它们）。
    /// </summary>
    public virtual void Tick(float deltaTime) { }

    /// <summary>惯例名：`Live` 相位的每帧逻辑（空壳，子类自己写）。</summary>
    protected virtual void TickLive(float deltaTime) { }

    /// <summary>惯例名：`Work` 相位的每帧逻辑（空壳，子类自己写）。</summary>
    protected virtual void TickWork(float deltaTime) { }

    /// <summary>
    /// 归还前的复位钩子（由 <see cref="BulletManager"/> 在归还前调用）：空壳，子类按需重写
    /// —— 清自己的每发状态 / 清轨迹等复用表现时，调用 <see cref="ClearShotState"/> 顺带把基类状态也清掉。
    /// （不重写也不会脏：下次 <see cref="Init"/> 会把基类状态整体覆写。）
    /// </summary>
    public virtual void ResetForPool() { }
    #endregion

    #region 本发 Buff 材质

    private void CacheMaterialVariantTargets()
    {
        if (materialVariantsCached)
            return;

        materialVariantsCached = true;

        int trailCount = trailMaterialVariants != null ? trailMaterialVariants.Length : 0;
        trailMaterialCaches = new TrailMaterialCache[trailCount];
        int validTrailCount = 0;
        for (int i = 0; i < trailCount; i++)
        {
            TrailMaterialVariant variant = trailMaterialVariants[i];
            TrailRenderer renderer = variant != null ? variant.TargetRenderer : null;
            if (renderer == null || ContainsTrail(trailMaterialCaches, validTrailCount, renderer))
                continue;

            trailMaterialCaches[validTrailCount++] = new TrailMaterialCache
            {
                Renderer = renderer,
                Original = renderer.sharedMaterial,
                Normal = variant.NormalMaterial,
                Power = variant.PowerMaterial,
            };
        }

        if (validTrailCount != trailMaterialCaches.Length)
            System.Array.Resize(ref trailMaterialCaches, validTrailCount);

        int particleCount =
            particleMaterialVariants != null ? particleMaterialVariants.Length : 0;
        particleMaterialCaches = new ParticleMaterialCache[particleCount];
        int validParticleCount = 0;
        for (int i = 0; i < particleCount; i++)
        {
            ParticleMaterialVariant variant = particleMaterialVariants[i];
            ParticleSystem particles =
                variant != null ? variant.TargetParticleSystem : null;
            ParticleSystemRenderer renderer = particles != null
                ? particles.GetComponent<ParticleSystemRenderer>()
                : null;
            if (renderer == null ||
                ContainsParticle(particleMaterialCaches, validParticleCount, renderer))
                continue;

            particleMaterialCaches[validParticleCount++] = new ParticleMaterialCache
            {
                Renderer = renderer,
                Original = renderer.sharedMaterial,
                Normal = variant.NormalMaterial,
                Power = variant.PowerMaterial,
            };
        }

        if (validParticleCount != particleMaterialCaches.Length)
            System.Array.Resize(ref particleMaterialCaches, validParticleCount);
    }

    private void ApplyPowerMaterialVariants()
    {
        if (trailMaterialCaches != null)
        {
            for (int i = 0; i < trailMaterialCaches.Length; i++)
            {
                TrailMaterialCache cache = trailMaterialCaches[i];
                cache.Renderer.sharedMaterial = SelectVariantMaterial(
                    Power,
                    cache.Normal,
                    cache.Power,
                    cache.Original);
            }
        }

        if (particleMaterialCaches != null)
        {
            for (int i = 0; i < particleMaterialCaches.Length; i++)
            {
                ParticleMaterialCache cache = particleMaterialCaches[i];
                cache.Renderer.sharedMaterial = SelectVariantMaterial(
                    Power,
                    cache.Normal,
                    cache.Power,
                    cache.Original);
            }
        }
    }

    private void RestoreOriginalMaterialVariants()
    {
        if (trailMaterialCaches != null)
        {
            for (int i = 0; i < trailMaterialCaches.Length; i++)
            {
                TrailMaterialCache cache = trailMaterialCaches[i];
                cache.Renderer.sharedMaterial = cache.Original;
            }
        }

        if (particleMaterialCaches != null)
        {
            for (int i = 0; i < particleMaterialCaches.Length; i++)
            {
                ParticleMaterialCache cache = particleMaterialCaches[i];
                cache.Renderer.sharedMaterial = cache.Original;
            }
        }
    }

    private static Material SelectVariantMaterial(
        bool power,
        Material normal,
        Material powerMaterial,
        Material original)
    {
        if (power)
            return powerMaterial != null ? powerMaterial : normal != null ? normal : original;
        return normal != null ? normal : original;
    }

    private static bool ContainsTrail(
        TrailMaterialCache[] caches,
        int count,
        TrailRenderer renderer)
    {
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(caches[i].Renderer, renderer))
                return true;
        }
        return false;
    }

    private static bool ContainsParticle(
        ParticleMaterialCache[] caches,
        int count,
        ParticleSystemRenderer renderer)
    {
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(caches[i].Renderer, renderer))
                return true;
        }
        return false;
    }

    #endregion

    #region 工具（非虚；每个只做一件事、只认入参，不含流程与业务判断）
    /// <summary>恒定加速度"精确步"里的系数 ½：位置增量 = `v·dt + ½·a·dt²`（见 <see cref="MoveByGravity"/>）。</summary>
    const float HalfStepSquareCoefficient = 0.5f;

    /// <summary>写位置：同时更新内部位置与宿主 Transform，保持"内部位置是唯一真相、Transform 只是它的表现"。</summary>
    protected void SetPosition(Vector3 worldPosition)
    {
        position = worldPosition;
        CachedTransform.position = worldPosition;
    }

    /// <summary>写上一帧位置（纯记录，不做别的）。子类在每帧推进前调它，<see cref="StepDistance"/> 才有意义。</summary>
    protected void SetPreviousPosition(Vector3 worldPosition) => previousPosition = worldPosition;

    /// <summary>
    /// 记录命中结果：把当前 <see cref="HitInfo"/> 滚进 <see cref="PreviousHitInfo"/>，再写入新的命中。
    /// 只记录（不改相位、不改位置）。保留"上一次命中"是为了让穿透类子弹跳过刚打中的目标
    /// （见 <see cref="IsPreviousHit"/>）—— 否则停在目标表面后，下一帧的扫掠会又命中同一个对象。
    /// </summary>
    protected void SetHit(in RaycastHit hit)
    {
        previousHitInfo = HitInfo;
        HasHit = true;
        HitInfo = hit;
    }

    /// <summary>
    /// 通知命中 Collider 自身或父级上的子弹命中接收方。
    /// 这是环境命中的可选旁路，不参与怪物解析命中，也不读取或修改子弹相位。
    /// </summary>
    protected void NotifyBulletHitReceiver(in RaycastHit hit)
    {
        if (hit.collider == null) return;

        IBulletHitReceiver receiver =
            hit.collider.GetComponentInParent<IBulletHitReceiver>();
        if (receiver == null) return;

        receiver.OnBulletHit(in hit, CurrentDamage, Power);
    }

    /// <summary>记录一次解析怪物命中。</summary>
    protected void SetEnemyHit(in EnemyBoneHit hit)
    {
        HasHit = true;
        HasEnemyHit = true;
        EnemyHitInfo = hit;
    }

    /// <summary>由 BulletManager 在每次 Launch 时注入怪物命中查询上下文。</summary>
    public void SetEnemyHitQuery(EnemyHitQueryService query) => enemyHitQuery = query;

    /// <summary>由 BulletManager 在每次 Launch 时注入特效管理器；仅是运行时引用，不写入子弹 Prefab。</summary>
    public void SetBulletEffectManager(BulletEffectManager manager) => bulletEffectManager = manager;

    /// <summary>申请枪口特效；forward = 本发子弹的飞行方向。</summary>
    protected void RequestMuzzleEffect(Vector3 position, Vector3 forward)
    {
        bulletEffectManager?.PlayMuzzle(position, forward, Power);
    }

    /// <summary>申请命中特效；forward = 子弹方向的反方向。</summary>
    protected void RequestHitEffect(Vector3 position, Vector3 forward)
    {
        bulletEffectManager?.PlayHit(position, forward, Power);
    }

    /// <summary>申请手雷爆炸特效；forward = 起爆法线 / 投掷物朝向。</summary>
    protected void RequestExplosionEffect(Vector3 position, Vector3 forward)
    {
        bulletEffectManager?.PlayExplosion(position, forward, Power);
    }

    /// <summary>只查询本段解析怪物结果，不选择目标、不施加受击。</summary>
    protected bool QueryEnemyHits(Vector3 start, Vector3 end, float radius)
    {
        return enemyHitQuery != null && enemyHitQuery.Query(start, end, radius);
    }

    /// <summary>
    /// 爆炸专用查询：空间哈希范围粗筛一次，再由怪物侧对全部候选做一次“爆炸球 ↔ 骨骼”批量精测。
    /// 每个命中单位最多返回一条结果。
    /// </summary>
    protected bool QueryEnemyExplosion(Vector3 center, float range, float shrapnelRadius)
    {
        return enemyHitQuery != null &&
               enemyHitQuery.QueryExplosion(center, range, shrapnelRadius);
    }

    /// <summary>最近一次怪物查询的结果数量。</summary>
    protected int QueriedEnemyHitCount => enemyHitQuery?.HitCount ?? 0;

    /// <summary>读取最近一次怪物查询结果。</summary>
    protected bool TryGetQueriedEnemyHit(int index, out EnemyBoneHit hit)
    {
        if (enemyHitQuery == null || (uint)index >= (uint)enemyHitQuery.HitCount)
        {
            hit = default;
            return false;
        }

        hit = enemyHitQuery.GetHit(index);
        return true;
    }

    /// <summary>对解析怪物结果施加伤害与骨骼冲量。</summary>
    protected bool ApplyEnemyHit(in EnemyBoneHit hit, Vector3 worldDirection,
                                 float impulseMagnitude, float damage)
    {
        return enemyHitQuery != null &&
               enemyHitQuery.ApplyHit(hit, worldDirection, impulseMagnitude, damage);
    }

    /// <summary>施加解析怪物受击，并覆盖此次冲击的仰角（NaN = 沿用受击表）。</summary>
    protected bool ApplyEnemyHit(in EnemyBoneHit hit, Vector3 worldDirection,
                                 float impulseMagnitude, float damage,
                                 float directionElevationDeg)
    {
        return enemyHitQuery != null &&
               enemyHitQuery.ApplyHit(hit, worldDirection, impulseMagnitude, damage,
                                      directionElevationDeg);
    }

    /// <summary>把最近一次查询中的命中单位解析为当前活体代理；施加独立脚本击飞前使用。</summary>
    protected bool TryGetEnemyProxy(in EnemyBoneHit hit, out EnemyProxy proxy)
    {
        proxy = null;
        return enemyHitQuery != null && enemyHitQuery.TryGetProxy(hit, out proxy);
    }

    /// <summary>
    /// 给定碰撞体是否就是上一次命中的那一个（纯查询）。穿透类子弹在扫掠命中后用它过滤：
    /// 命中结果与上一次相同就跳过（继续飞、不重复结算）。
    /// </summary>
    protected bool IsPreviousHit(Collider collider) => collider != null && previousHitInfo.collider == collider;

    /// <summary>飞行时长累加（秒）。</summary>
    protected void AddAge(float seconds) => age += seconds;

    /// <summary>飞行距离累加（米）。</summary>
    protected void AddDistance(float meters) => distance += meters;

    /// <summary>速度累加：重力 / 风 / 推进力都由调用方算好增量传进来（本工具不读任何环境状态）。</summary>
    protected void AddVelocity(Vector3 deltaVelocity) => velocity += deltaVelocity;

    /// <summary>按给定位移量平移（纯写入，不做任何判断）。</summary>
    protected void Move(Vector3 deltaPosition) => SetPosition(position + deltaPosition);

    /// <summary>沿当前速度位移一步（= <see cref="Move"/> 传入 `Velocity * deltaTime`）。</summary>
    protected void MoveByVelocity(float deltaTime) => Move(velocity * deltaTime);

    /// <summary>
    /// 带加速度（重力）的位移一步：**恒定加速度下的精确步** —— 位置增量取 `v·dt + ½·a·dt²`、
    /// 速度增量取 `a·dt`。于是每一帧的采样点都**精确落在解析抛物线** `p(t) = p₀ + v₀·t + ½·a·t²` 上，
    /// 与落点预测（解析口径 + 逐段球扫掠）逐点重合。
    ///
    /// 为什么不用"先加 v 再位移"（半隐式欧拉）：那会累积出 `½·a·dt·t` 的**系统性偏差** ——
    /// dt = 1/60、飞行 1s 时下落量少 ≈ 12.5cm、dt = 1/50（PhysX）时 ≈ 15cm，
    /// 表现就是"投掷物总是比预览落点近一截"。
    /// 枪弹 gravity = 0 ⇒ 与旧实现逐点相同（行为不变）；加速度由调用方给，本工具不读任何环境状态。
    /// </summary>
    protected void MoveByGravity(Vector3 gravity, float deltaTime)
    {
        MoveByVelocity(deltaTime);   // p += v·dt
        Move(gravity * (HalfStepSquareCoefficient * deltaTime * deltaTime));   // p += ½·a·dt²
        AddVelocity(gravity * deltaTime);                                      // v += a·dt
    }

    /// <summary>本帧位移长度（米）= `|Position - PreviousPosition|`，纯查询。</summary>
    protected float StepDistance() => Vector3.Distance(previousPosition, position);

    /// <summary>
    /// 本帧位移方向（单位向量；无位移时为零向量）。配合 <see cref="StepDistance"/> 与
    /// <see cref="Sweep"/> 就能把"本帧这一段位移"直接拿去做扫掠，不必每个子类各写一遍归一化。
    /// </summary>
    protected Vector3 StepDirection() => (position - previousPosition).normalized;

    /// <summary>
    /// 球扫掠（纯查询，**参数全部来自入参**，不读任何环境状态）：从 origin 沿 direction（单位向量）
    /// 走 distance、半径 radius、命中层 hitLayers、**排除层 excludeLayers**，忽略触发器。
    ///
    /// 有效掩码 = `hitLayers &amp; ~excludeLayers` —— **命中层是允许清单、排除层在其上做减法**。
    /// 拆成两个入参的意义：要表达"除了某一层（射击者自己 / 盟友 / 触发器层）之外全打"时，
    /// 不必把允许清单枚举出来，也不必为每种发射者各写一份资产。
    ///
    /// 半径、命中层、排除层都由调用方给，所以同一种弹的宽/窄扫掠、不同弹种（玩家 / 敌人 / 防御物发射）
    /// 都能复用同一个工具；`excludeLayers` 传 0 表示不排除。
    /// </summary>
    protected bool Sweep(Vector3 origin, Vector3 direction, float distance,
                         float radius, int hitLayers, int excludeLayers, out RaycastHit hit)
    {
        hit = default;
        int mask = hitLayers & ~excludeLayers;
        if (radius <= 0f || mask == 0 || distance <= 0f) return false;

        return Physics.SphereCast(origin, radius, direction, out hit, distance, mask, QueryTriggerInteraction.Ignore);
    }

    /// <summary>进入 `Live`：迁移相位并触发 <see cref="EnterLive"/>（由 <see cref="Init"/> 调用）。</summary>
    protected void MarkLive()
    {
        Phase = BulletPhase.Live;
        EnterLive();
    }

    /// <summary>进入 `Work`：迁移相位并触发 <see cref="EnterWork"/>。</summary>
    protected void MarkWork()
    {
        Phase = BulletPhase.Work;
        EnterWork();
    }

    /// <summary>进入 `Death`：迁移相位并触发 <see cref="EnterDeath"/>。**幂等**：已在 `Death` 就直接返回。</summary>
    protected void MarkDeath()
    {
        if (Phase == BulletPhase.Death) return;
        Phase = BulletPhase.Death;
        EnterDeath();
    }

    /// <summary>清空基类的本发状态（请求 / 弹药 / 位置 / 速度 / 计时 / 命中结果）并把相位回 `Idle`。</summary>
    protected void ClearShotState()
    {
        RestoreOriginalMaterialVariants();
        request = default;
        data = null;
        Power = false;
        position = Vector3.zero;
        previousPosition = Vector3.zero;
        velocity = Vector3.zero;
        age = 0f;
        distance = 0f;
        HasHit = false;
        HitInfo = default;
        previousHitInfo = default;
        HasEnemyHit = false;
        EnemyHitInfo = default;
        bulletEffectManager = null;
        Phase = BulletPhase.Idle;
    }
    #endregion
}
