using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// 池的运行状态（见 [PoolDesign.md](PoolDesign.md) §4.8）。
/// </summary>
public enum PoolRuntimeState
{
    /// <summary>正常服务：Rent / Release / ApplyCapacityStep 都工作。</summary>
    Active,

    /// <summary>
    /// 已清池：不再持有闲置实例、不再创建；在外实例归还时不再回收，直接走销毁出口销毁。
    /// 单向状态——进入后不回到 Active。要让池重新工作应显式换一个池，而不是让 Rent 顺手复活它。
    /// </summary>
    Cleared,
}

/// <summary>
/// 对象池基类（外层池）：实现 IPool 并包裹 Unity 内置的 ObjectPool&lt;T&gt;，由各具体池继承
/// （如 BulletPool）。完整设计（职责边界、容量策略、底层限制、实例失联处置）见
/// [PoolDesign.md](PoolDesign.md)。
///
/// 关键约定：
/// - 元素是**组件引用**（`T : Component, IPooledElement`）：取出即得组件，宿主经元素的缓存引用取
/// - 本组件所在节点同时是实例容器；预制体由派生类在 Inspector 指定，泛型类型保证拖不错
/// - `Rent` 只做"校验 + 激活"，**不负责摆放**——位置、朝向与这一发的参数由调用方自己设置
/// - 容量计数（Capacity / CountActive / CountInactive）自维护，不读内置池计数
/// - 底层 ObjectPool&lt;T&gt; 只提供创建 / 取出 / 归还 / 销毁四个基础钩子（`maxSize` 恒为
///   不可触碰值），不参与任何容量决策；复杂语义（容量策略、统计与告警）写在外层
/// - **不碰业务状态**：元素的复位与复用表现（清轨迹 / 清引用 / 复原变换）由持有它的业务负责，
///   池不在取还路径上调用任何元素复位方法（见 PoolDesign.md §4.5）
/// - 契约破坏（误删实例、取用剔除、违规归还）只告警 + 计数；清池后取用与未配预制体只有开发期
///   告警、不计数（见 §8）；一律不抛异常
///
/// 派生约定：
/// - 派生类只做"类型绑定 + 该资源特有的容量诉求"，通用逻辑一律继承
/// - 四个钩子（CreateInstance / OnGetInstance / OnReleaseInstance / OnDestroyInstance）为
///   protected virtual，仅在确有必要时重写，且必须调用 base 以保持基础语义
/// </summary>
public abstract class PoolBase<T> : MonoBehaviour, IPool where T : Component, IPooledElement
{
    [Header("日志")]
    [SerializeField, Tooltip("启用该池及其派生池的全部日志（含警告与错误）；默认关闭。")]
    protected bool enableLogs = false;

    /// <summary>内置池 maxSize 的恒定值：外层接管容量后，底层不再承担任何容量决策。</summary>
    private const int InnerMaxSize = int.MaxValue;   // 构造入参必须 > 0，没有 0 / -1 这类"无限"哨兵值

    /// <summary>一秒的毫秒数：把 Stopwatch 的 tick 换算成毫秒时的分子（1000 tick = 1 秒）。</summary>
    private const double MillisecondsPerSecond = 1000.0;

    /// <summary>池状态：Active 正常服务，Cleared 已清池（不再创建，归还即销毁）。</summary>
    private PoolRuntimeState state = PoolRuntimeState.Active;

    [Header("预制体")]
    [Tooltip("池化预制体：根节点须挂有该元素类型的组件；池的管理对象是该组件引用")]
    [SerializeField] private T prefab;

    [Header("配置")]
    [Tooltip("池参数资产（预热数量 / 容量上限 / 水位线参数）。留空则用内置默认值，并在开发期提示一次")]
    [SerializeField] private PoolSettings settings;

    private PoolWatermark watermark;         // 水位线：每池一份；资产被换或 K 变化时重建

    // 所有"没配资产"的池共用一个默认值实例：它是只读的，不落盘、不进 Hierarchy，也不需要回收
    private static PoolSettings sharedDefaultSettings;
    private ObjectPool<T> inner;   // 内置池：只提供创建/取出/归还/销毁四个钩子，maxSize 恒为不可触碰值
    private bool built;            // 内置池是否已构建（惰性构建，不依赖 Awake 顺序）
    private Transform container;   // 本组件所在节点的 Transform 缓存（实例容器），构建时写入
    private bool tearingDown;      // 整体拆除标记（退出播放 / 应用退出）：见 OnApplicationQuit

    private int targetCapacity;      // 目标容量（意图），只由 SetTargetCapacity 写入
    private int unbudgetedCreates;   // 预算外创建次数：本次取用无闲置可用、只能当场新建的次数
    private int externalDestroys;    // 契约破坏：在外实例被销毁（元素报丧）的累计次数
    private int discardedInstances;  // 契约破坏：取用 / 收缩时剔除无效引用的累计次数
    private int invalidReleases;     // 契约破坏：违规归还（重复归还 / 跨池归还 / 归还未取出的实例）的次数
    private int capacityCapHits;     // 目标被"池的最大容量"夹住的次数（撞上限说明诉求或负载超预期）
    private int rents;               // 借出总次数
    private int created;             // 累计创建实例数（预创建 + 强制实例化）
    private int destroyed;           // 累计销毁实例数
    private int peakActive;          // 在外数峰值（负载高水位）
    private int peakCapacity;        // 保有量峰值（内存高水位）
    private int peakStepCreates;     // 单次容量步进里创建过的最大数量（帧尖峰探针）
    private float createMsPerInstance;   // 预热标定：单个实例的平均创建耗时（毫秒/实例）；0 = 还没有样本
    private int createCostSamples;       // 有效标定样本数（不含被丢弃的首具）

    // 开发期告警节流：同类问题只报第一次，之后只累加计数，避免一发子弹刷一条日志
    private bool warnedExternalDestroy;
    private bool warnedDiscardedInstance;
    private bool warnedInvalidRelease;
    private bool warnedRentOnCleared;
    private bool warnedCapacityCap;
    private bool reportedMissingPrefab;
    private bool warnedMissingSettings;

    /// <summary>
    /// 生效的池参数：优先用 Inspector 上配的资产（Play Mode 下换资产也立即生效）；留空时退回一份
    /// 运行期创建的默认值实例，并在开发期提示一次。
    /// </summary>
    private PoolSettings Settings
    {
        get
        {
            if (settings != null) return settings;

            if (sharedDefaultSettings == null)
            {
                if (ShouldWarn(ref warnedMissingSettings))
                    LogContractViolation($"未指定池参数资产（{nameof(PoolSettings)}），本池使用内置默认值。");
                sharedDefaultSettings = ScriptableObject.CreateInstance<PoolSettings>();
                sharedDefaultSettings.hideFlags = HideFlags.HideAndDontSave;
            }
            return sharedDefaultSettings;
        }
    }

    #region 状态查询

    /// <summary>池的运行状态：Active 正常服务，Cleared 已清池（不再创建，归还即销毁）。</summary>
    public PoolRuntimeState State => state;

    /// <summary>内置池是否已构建（预制体为空时保持未构建）。</summary>
    public bool IsBuilt => built;

    /// <summary>当前在外（已 Rent 未 Release）的实例数；容量状态只存这一份。</summary>
    public int CountActive { get; private set; }

    /// <summary>当前闲置（可立即取用）的实例数；恒等于内置池闲置栈长度。</summary>
    public int CountInactive { get; private set; }

    /// <summary>当前保有的实例总数 = 闲置 + 在外。</summary>
    public int Capacity => CountInactive + CountActive;

    /// <summary>目标容量（意图；不保证本帧达成，也不保证最终达成）。</summary>
    public int TargetCapacity => targetCapacity;

    /// <summary>
    /// 池的最大容量（来自池参数资产）：目标容量被夹取到它以内。它是一道安全阀，正常应该设得
    /// 足够大、不会被撞到——撞到说明有东西不对（目标诉求远超预期）。
    /// </summary>
    public int MaxTargetCapacity => Settings.MaxTargetCapacity;

    /// <summary>
    /// 池化预制体的**根 GameObject**：本池的资源身份，也是 PoolManager 建"预制体 → 池"查找表的键
    /// （见 [PoolDesign.md](PoolDesign.md) §3.4）。
    /// 返回根而不是 prefab 字段里的组件，是为了让查找不受"调用方手里拿的是组件还是预制体根"影响；
    /// 未配置预制体时为 <c>null</c>。预制体在运行期不会变，这里按需计算，走一次 transform.root。
    /// </summary>
    public GameObject PooledPrefabRoot => IsAlive(prefab) ? prefab.transform.root.gameObject : null;

    /// <summary>预算外创建次数：Rent 时无闲置可用、只能当场新建的累计次数（欠配信号，见 PoolDesign §5.6）。</summary>
    public int CountUnbudgetedCreates => unbudgetedCreates;

    /// <summary>在外实例被销毁（元素报丧）的累计次数。它不为 0 就说明业务里有人销毁了池化对象。</summary>
    public int CountExternalDestroys => externalDestroys;

    /// <summary>取用 / 收缩时剔除无效引用（尸体、状态或归属错乱）的累计次数。</summary>
    public int CountDiscardedInstances => discardedInstances;

    /// <summary>违规归还（重复归还 / 跨池归还 / 归还未取出的实例）的累计次数；违规归还一律丢弃、不改账目。</summary>
    public int CountInvalidReleases => invalidReleases;

    /// <summary>借出总次数（调试用分母）。</summary>
    public int CountRents => rents;

    /// <summary>累计创建实例数（预创建 + 强制实例化）；与 `CountRents` 一起算出复用率。</summary>
    public int CountCreated => created;

    /// <summary>累计销毁实例数（收缩 + 清池 + 取用剔除 + 清池后归还）。</summary>
    public int CountDestroyed => destroyed;

    /// <summary>目标被"池的最大容量"夹住的累计次数。不为 0 说明诉求或负载超出了预期配置。</summary>
    public int CountCapacityCapHits => capacityCapHits;

    /// <summary>在外数峰值（负载高水位）。</summary>
    public int PeakActive => peakActive;

    /// <summary>保有量峰值（内存高水位）。</summary>
    public int PeakCapacity => peakCapacity;

    /// <summary>单次容量步进里创建过的最大数量（帧尖峰探针）。</summary>
    public int PeakStepCreates => peakStepCreates;

    /// <summary>
    /// 当前急迫度 (0,1]：由水位线按"预测净流出"与闲置量估算（见 [PoolDesign.md](PoolDesign.md) §5.11）；
    /// 水位线在池首次使用（构建内置池）时创建，在那之前返回 0。它是分配时**唯一的排序轴**，
    /// 已经进 `PoolCapacityState` 快照（`GetCapacityState`）。
    /// </summary>
    public float Urgency => watermark != null ? watermark.ComputeUrgency(CountInactive) : 0f;

    /// <summary>
    /// 单个实例的**创建**耗时估计（毫秒 / 实例）：由 `Prewarm` 在首帧逐具实测取均值（丢弃首具样本），
    /// 0 表示还没有样本。分配算法用它把"本帧总时间预算"换算成创建个数（见 §5.6）。
    /// 注意：这是创建口径，销毁成本落在帧末、要单独标定。
    /// </summary>
    public float EstimatedCreateMsPerInstance => createMsPerInstance;

    /// <summary>创建耗时标定的有效样本数（不含被丢弃的首具）；0 表示没有测过。</summary>
    public int CreateCostSampleCount => createCostSamples;

    #endregion

    #region 取用与归还

    /// <summary>
    /// 借出一个实例（激活后交给调用方）。
    /// - <b>池不负责摆放</b>：位置 / 朝向 / 缩放由调用方拿到实例后自己设置——池只知道借出与取回，
    ///   不该知道业务把它放在哪（见 [PoolDesign.md](PoolDesign.md) §4.6）
    /// - 池空时新建；池已清空（Cleared）、预制体未指定、或取用侧剔除了损坏引用时返回 <c>null</c>
    ///   ——null 就是"池这边出了问题"，由调用方决定后续
    /// - 取用路径带兜底校验：池里可能躺着已被销毁的实例（见 §4.7.3）
    /// </summary>
    public T Rent()
    {
        // 清池后不再服务，也不隐式重建（见 PoolDesign §4.8）：返回 null，由调用方决定后续
        if (state == PoolRuntimeState.Cleared)
        {
            if (ShouldWarn(ref warnedRentOnCleared))
                LogContractViolation("池已清空（Cleared），Rent 被拒绝并返回 null。清池后本池不再服务，需要时应使用新的池。");
            return null;
        }

        EnsureBuilt();
        if (inner == null) return null;

        // 逐具校验并剔除损坏引用；created = 本次取用只能当场新建（欠配信号，见 §5.6）
        T instance = PopUsableInstance(out bool created);
        if (instance == null) return null;   // 防御：栈空时 createFunc 会新建，正常到不了这里

        // 状态迁移放在校验通过之后：校验必须看到实例"入栈时"的状态（见 §4.7.3）
        instance.State = PooledState.Active;
        CountActive++;
        if (created) unbudgetedCreates++;   // 无闲置可用、只能当场新建
        else CountInactive--;               // 从闲置栈里取走一具

        rents++;                            // 调试观测：借出总次数
        if (CountActive > peakActive) peakActive = CountActive;
        TrackPeakCapacity();
        watermark?.OnRent();                // 借出计数交给水位线（它每周期结算一次，见 §5.8）
        return instance;
    }

    /// <summary>
    /// 归还实例：挂回容器并停用。
    /// - 已销毁的实例直接忽略：账目已由报丧修正（见 §4.7.2），不能再减一次
    /// - 违规归还（重复归还 / 跨池归还 / 归还未取出的实例）一律丢弃、不改账目，只告警计数（§11.1B）
    /// - 已清池（Cleared）时不再回收，直接走唯一销毁出口销毁（见 §4.8）
    /// </summary>
    public void Release(T instance)
    {
        // 判空统一走 IsAlive（显式转 UnityEngine.Object）——泛型上下文里的 `instance == null`
        // 是否命中 Unity 的 == 重载取决于约束怎么写，详见 IsAlive
        if (!IsAlive(instance)) return;

        // 归属与状态校验：不是本池的、或不是"在外"状态的，都是调用方用错了
        if (!ReferenceEquals(instance.OwnPool, this) || instance.State != PooledState.Active)
        {
            invalidReleases++;
            if (ShouldWarn(ref warnedInvalidRelease))
                LogContractViolation("违规归还被丢弃：实例不属于本池，或当前不处于在外状态（重复归还 / 跨池归还 / 归还未取出的实例），账目不动。");
            return;
        }

        if (state == PoolRuntimeState.Cleared || inner == null)
        {
            // 清池之后归还：不再放回池内，直接销毁。走唯一销毁出口 → 先脱钩再销毁
            CountActive--;
            OnDestroyInstance(instance);
            return;
        }

        inner.Release(instance);   // 经 OnReleaseInstance：挂回容器 + 停用 + State = Idle
        CountActive--;
        CountInactive++;
        TrackPeakCapacity();       // 调试观测：归还会把保有量顶到高水位
        watermark?.OnRelease();    // 归还计数交给水位线；被销毁（清池后归还）的不算归还
    }

    #endregion

    #region 容量目标与步进

    /// <summary>读取容量快照（现有容量 / 目标容量 / 急迫度）；管理器每帧的分配输入。</summary>
    public PoolCapacityState GetCapacityState()
    {
        return new PoolCapacityState(Capacity, targetCapacity, Urgency);
    }

    /// <summary>
    /// 设定目标容量（**唯一**容量入口）：一切扩容诉求都只表达为"意图"，入参被夹取到
    /// [CountActive, 池的最大容量]，再与当前目标**取 max**——目前有两条路径会写目标（预热、
    /// 水位线预测），都是"抬目标"语义，后写入的低值不该压掉先前的高诉求（见 §5.3）。
    /// 实际创建 / 销毁只由 PoolManager 每帧分配后经 ApplyCapacityStep 执行，本类不自行创建。
    /// 诉求只表达"要多少"，不表达"多急"：分配时的排序轴是池自己算的 `Urgency`（见 §5.11）。
    /// 注意：因此目标只升不降，**降低目标需要单独的入口**（收缩由外部主动提出，见 §5.7）。
    /// </summary>
    public void SetTargetCapacity(int target)
    {
        targetCapacity = Mathf.Max(targetCapacity, ClampTarget(target));
    }

    /// <summary>
    /// 执行本帧的容量步进：只由 PoolManager 调用，业务侧不得调用（预创建也走这里）。
    /// - 创建：不超过本帧分配量，也不超过目标缺口
    /// - 销毁：只销毁闲置实例，且不让 Capacity 低于 max(CountActive, TargetCapacity)
    /// - 已清池（Cleared）时空转：清池后不再创建任何实例（见 [PoolDesign.md](PoolDesign.md) §4.8）
    /// </summary>
    public void ApplyCapacityStep(int createCount, int destroyCount)
    {
        if (state == PoolRuntimeState.Cleared) return;
        EnsureBuilt();
        if (inner == null) return;

        int createdNow = CreateInstances(Mathf.Max(0, createCount));
        if (createdNow > peakStepCreates) peakStepCreates = createdNow;   // 帧尖峰探针
        DestroyIdleInstances(Mathf.Max(0, destroyCount));
        TrackPeakCapacity();
    }

    /// <summary>预创建闲置实例：直接调创建钩子，再归还入池。返回实际创建的数量。</summary>
    private int CreateInstances(int createCount)
    {
        // 缺口 = 目标 − 现有保有量；Capacity > targetCapacity 时缺口为负，夹成 0（返回值是"实际创建数"）
        int count = Mathf.Max(0, Mathf.Min(createCount, targetCapacity - Capacity));
        for (int i = 0; i < count; i++)
        {
            // 内置池没有"只创建不取出"的入口，而 Get() 在池非空时只会取出已有闲置实例、
            // 增加不了保有量，所以这里直接调创建钩子，再把实例归还入池。
            T instance = CreateInstance();
            inner.Release(instance);
            CountInactive++;
        }
        return count;
    }

    /// <summary>
    /// 收缩闲置实例：内置池没有"部分销毁闲置实例"的入口，只能取出后走统一销毁出口。
    /// 循环边界用底层闲置栈长（恒准），不用外层计数——两者不一致时会把空栈弹穿，
    /// 让 Get 现场造一个又立刻销毁（见 [PoolDesign.md](PoolDesign.md) §4.7.3）。
    /// </summary>
    private void DestroyIdleInstances(int destroyCount)
    {
        int surplus = Capacity - Mathf.Max(CountActive, targetCapacity);   // 高于目标的保有量才可回收
        int count = Mathf.Min(Mathf.Min(destroyCount, surplus), CountInactive);

        while (count > 0 && inner.CountInactive > 0)
        {
            T instance = inner.Get();                    // 取出会经 OnGetInstance 激活宿主

            if (!IsUsable(instance))
            {
                // 尸体或状态错乱：剔除即可，不占本次销毁名额
                DiscardUnusable(instance);
                continue;
            }

            instance.CachedGameObject.SetActive(false);  // 先停用，避免在池节点位置显形一帧
            CountInactive--;
            OnDestroyInstance(instance);
            count--;
        }
    }

    /// <summary>目标容量夹取：不低于在外数量（Capacity 永不低于 CountActive），不高于池的最大容量。</summary>
    private int ClampTarget(int target)
    {
        int max = MaxTargetCapacity;

        // 撞上限要出声：说明目标诉求（业务主动扩容 / 水位线预测）或负载远超预期配置，
        // 多半是业务逻辑哪里不对，或者"池的最大容量"该调大了（见 §5.5）
        if (target > max)
        {
            capacityCapHits++;
            if (ShouldWarn(ref warnedCapacityCap))
                LogContractViolation(
                    $"目标容量被池的最大容量夹住：诉求 {target} > 上限 {max}。这可能让常备线失效、" +
                    "把差额推到预算外创建上——请检查业务诉求与实际负载，或调大池的最大容量。");
        }

        // 先 Min 后 Max：CountActive 超过 maxSize 时以 CountActive 为准，避免 min > max 的夹取歧义
        return Mathf.Max(CountActive, Mathf.Min(target, max));
    }

    /// <summary>记录保有量高水位（内存峰值探针）。只在保有量可能上升的路径上调用。</summary>
    private void TrackPeakCapacity()
    {
        if (Capacity > peakCapacity) peakCapacity = Capacity;
    }

    #endregion

    #region 构建、预热与清空

    /// <summary>
    /// 预热：**当场**创建 prewarmCount 个闲置实例，并顺便标定"单个实例的创建耗时"。
    ///
    /// 这是**唯一允许当场创建容量**的路径（其余容量变化都要经管理器按帧分配，见 §5.1）：
    /// 它只在首帧由 PoolManager 调用一次，量级 = prewarmCount 个实例，属于加载期可接受的一次性开销，
    /// 而且正好给分配算法提供 ms/实例的实测样本（见 §5.6）。
    ///
    /// 标定口径：逐具计时，**丢弃首具样本**——首次实例化夹带资源加载 / shader 变体 / mesh cooking
    /// 这类一次性成本，混进均值会把结果抬高一个量级；只有一具时没有可丢弃的样本，就用它自己。
    /// 结果写入 `EstimatedCreateMsPerInstance`（样本数见 `CreateCostSampleCount`）。
    ///
    /// 重复调用安全：容量已达目标（缺口为 0）时直接返回，不会重复创建，也不会覆盖已有标定值。
    /// </summary>
    public void Prewarm()
    {
        // 清池后不再重建（见 PoolDesign §4.8）：预热在这里也没有意义
        if (state == PoolRuntimeState.Cleared) return;

        EnsureBuilt();
        if (inner == null) return;

        SetTargetCapacity(Settings.PrewarmCount);

        int wanted = targetCapacity - Capacity;   // 缺口：不超过预热目标，也不超过池的最大容量
        if (wanted <= 0) return;

        double ticksToMs = MillisecondsPerSecond / System.Diagnostics.Stopwatch.Frequency;
        double measuredTotalMs = 0.0;
        double firstInstanceMs = 0.0;
        int measured = 0;

        for (int i = 0; i < wanted; i++)
        {
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            T instance = CreateInstance();
            inner.Release(instance);       // 与 ApplyCapacityStep 的预创建同一条路径：不经过 Get
            CountInactive++;
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * ticksToMs;

            if (measured == 0) firstInstanceMs = elapsedMs;   // 首具：单独留着，不参与均值
            else measuredTotalMs += elapsedMs;
            measured++;
        }

        createMsPerInstance = measured > 1
            ? (float)(measuredTotalMs / (measured - 1))
            : (float)firstInstanceMs;
        createCostSamples = measured > 1 ? measured - 1 : measured;

        TrackPeakCapacity();   // 预热不经过 ApplyCapacityStep，这条路径自己补记保有量峰值
    }

    /// <summary>
    /// 清空池并置为 Cleared：销毁全部闲置实例、释放内置池（见 [PoolDesign.md](PoolDesign.md) §4.8）。
    /// - 在外实例不主动处理：它们归还时不再回收，直接走销毁出口销毁
    /// - 幂等，且单向：进入 Cleared 后不回到 Active（要让池重新工作应显式换一个池）
    /// </summary>
    public void Clear()
    {
        if (state == PoolRuntimeState.Cleared) return;

        state = PoolRuntimeState.Cleared;

        if (built)
        {
            inner.Dispose();   // Dispose 等价于 Clear：对每个闲置实例执行销毁钩子（先脱钩再销毁）
            inner = null;
            built = false;
        }

        CountInactive = 0;                              // 闲置实例已全部销毁；在外实例保留计数
        targetCapacity = ClampTarget(targetCapacity);   // 目标容量重新夹取到 [CountActive, 池的最大容量]
        watermark?.Reset();                             // 水位线状态清零（见 §5.8 冷启动与重置）
    }

    private void OnDestroy()
    {
        Clear();
    }

    /// <summary>
    /// 整体拆除（退出播放 / 应用退出）：Unity 在**销毁场景对象之前**回调本方法，
    /// 随后池里的闲置实例与"在外实例"会一起被销毁 —— 那属于"整体拆除"，不是"绕过 Release 销毁在外实例"。
    /// 所以这里立一个标记，让 <see cref="InstanceDestroyedOnActive"/> 的告警静音（账目照旧修正，反正整池也没了）。
    /// 游玩中的销毁（含场景卸载、手动删物体）不走这条 ⇒ 契约校验不受影响。
    /// 为什么不用 `Application.isPlaying` 判断：**退出播放期间它仍为 true**，兜不住这条路径。
    /// </summary>
    private void OnApplicationQuit() => tearingDown = true;

    // 第二条拆除信号：Application.quitting（平台/编辑器退出时同样会在销毁场景对象前派发）。
    // 两条都置同一个标记，谁先到都算数；退出播放时若某条不触发，另一条仍能兜住。
    private void OnEnable() => Application.quitting += MarkTearingDown;
    private void OnDisable() => Application.quitting -= MarkTearingDown;
    private void MarkTearingDown() => tearingDown = true;

    /// <summary>惰性构建内置池；预制体为空时保持未构建并报错。</summary>
    private void EnsureBuilt()
    {
        if (built) return;

        if (prefab == null)
        {
            // 配置错误：只报一次，避免每次 Rent 都刷一条（此时池不可用，Rent 返回 null）
            if (!reportedMissingPrefab)
            {
                reportedMissingPrefab = true;
                if (enableLogs) Debug.LogError($"[{GetType().Name}] 未指定池化预制体，池不可用（Rent 将返回 null）。", this);
            }
            return;
        }

        inner = new ObjectPool<T>(
            createFunc: CreateInstance,
            actionOnGet: OnGetInstance,
            actionOnRelease: OnReleaseInstance,
            actionOnDestroy: OnDestroyInstance,
            collectionCheck: true,
            defaultCapacity: Mathf.Max(1, Settings.PrewarmCount),   // 唯一参与内存分配的参数：闲置栈初始容量
            maxSize: InnerMaxSize);                        // 恒定不可触碰：底层不参与容量决策
        built = true;
        container = transform;                             // 实例容器：只在构建时取一次
        targetCapacity = ClampTarget(Settings.PrewarmCount);   // 初始意图：预热目标

        // 水位线：每池一份，参数来自池参数资产
        watermark = new PoolWatermark(Settings);
    }

    #endregion

    /// <summary>
    /// 推进本池的水位线采样时钟：由 PoolManager 每帧调用。跨过一个采样周期就结算一次，
    /// 结算出目标时经 SetTargetCapacity 落账（棘轮保证只升不降，见 [PoolDesign.md](PoolDesign.md) §5.10）。
    /// 参数资产在 Play Mode 下被换掉、或资产里的 K 变了，都会在这里重建水位线（学习窗口随之重置）。
    /// 调用方是 PoolManager.Update（每帧一次，顺序在容量分配之前，见 §3.3 第 0 步）。
    /// </summary>
    /// <param name="deltaTime">本帧时长。</param>
    public void TickWatermark(float deltaTime)
    {
        if (state == PoolRuntimeState.Cleared) return;

        // 资产被换掉、或 K 变了 → 重建（K 决定缓冲大小，没法在既有对象上改）
        PoolSettings current = Settings;
        if (watermark == null
            || !ReferenceEquals(watermark.Settings, current)
            || watermark.WindowLength != current.WindowLength)
        {
            watermark = new PoolWatermark(current);
        }

        if (watermark.Tick(deltaTime, CountActive, targetCapacity))
        {
            // 水位线只提"要多少"；"多急"由它同时算出的 Urgency 表达，分配算法据此排序（§5.11）
            SetTargetCapacity(watermark.Target);
        }
    }

    #region 取用校验与剔除

    /// <summary>
    /// 取出一个可用实例：逐具校验，剔除无效引用后重新取。
    /// 正常路径下只有一次 Get + 三次比较；池内全空时 Get 会新建，所以循环必然终止。
    /// </summary>
    /// <param name="created">本次取用是否走了创建钩子（用于预算外创建计数）。</param>
    private T PopUsableInstance(out bool created)
    {
        created = false;

        while (true)
        {
            // 栈长恒准：>0 说明这次 Get 是弹出已有实例，否则是 createFunc 新建
            bool poppedFromPool = inner.CountInactive > 0;
            T instance = inner.Get();

            if (IsUsable(instance))
            {
                created = !poppedFromPool;
                return instance;
            }

            DiscardUnusable(instance);

            // 新建出来的实例不该不可用（CreateInstance 会绑定归属与状态）。真出现这种情况就直接
            // 失败返回，绝不能继续循环——否则会陷入"新建 → 剔除 → 再新建"的死循环卡死主线程。
            if (!poppedFromPool) return null;
        }
    }

    /// <summary>
    /// 可用性三判据：非空 / 属于本池 / 仍是闲置状态。
    /// 正常代码里后两条永远成立，它们兜的是 Release 侧校验被绕过的情况（见 §4.7.3）。
    /// </summary>
    private bool IsUsable(T instance)
    {
        return IsAlive(instance)                            // 判据 1：实例还在（尸体要剔除）
            && ReferenceEquals(instance.OwnPool, this)      // 判据 2：归属于本池
            && instance.State == PooledState.Idle;          // 判据 3：入栈时就是闲置状态
    }

    /// <summary>
    /// 实例是否还活着（能识别"已被销毁"）。
    /// 这里显式转成 UnityEngine.Object 再比较，是为了不依赖泛型上下文里的运算符解析：
    /// 只有当类型参数的约束链上能取到 UnityEngine.Object 时，<c>instance == null</c> 才会命中
    /// Unity 的 == 重载；若约束只剩接口或 class，它会退化成原生引用比较，已销毁的实例会被判成
    /// "非空"。显式转换把这条语义钉死，不受约束怎么写影响。
    /// </summary>
    private static bool IsAlive(T instance)
    {
        return (UnityEngine.Object)instance != null;
    }

    /// <summary>
    /// 剔除一个不可用实例。两类情形处理方式不同：
    /// - 尸体：实体已经不存在，不能再 Destroy 一次，只从账目里划掉
    /// - 活着但状态 / 归属不对：走唯一销毁出口彻底销毁（先脱钩再销毁）
    /// </summary>
    private void DiscardUnusable(T instance)
    {
        CountInactive = Mathf.Max(0, CountInactive - 1);   // 夹到 0：防御计数错乱
        discardedInstances++;

        if (!IsAlive(instance))
        {
            if (ShouldWarn(ref warnedDiscardedInstance))
                LogContractViolation("池内闲置实例已被销毁（业务误删，或预制体自带的延迟销毁到期）：尸体已剔除，后续取用不受影响。");
            return;
        }

        if (ShouldWarn(ref warnedDiscardedInstance))
            LogContractViolation("取到的实例不属于本池、或不是闲置状态（重复归还 / 跨池归还的后果）：已彻底销毁并继续取下一个。");

        // 它刚被 Get() 激活过（OnGetInstance），而 Destroy 要到帧末才执行——不先停用就会在池节点
        // 位置显形一帧（与收缩路径同一条约束，见 §4.5 约束 3）
        instance.CachedGameObject.SetActive(false);
        OnDestroyInstance(instance);
    }

    #endregion

    /// <summary>
    /// "借出中"（State == Active）的实例被销毁时由元素在 OnDestroy 里调用：只修账目 + 计数 + 告警。
    /// 调用时机可能在场景卸载或退出播放的中途，所以这里不碰任何原生成员——不 Instantiate、
    /// 不 Destroy、不访问 transform / gameObject / name，也不抛异常（见 §4.7）。
    /// 参数 element 只用于将来扩展与调试，当前刻意不读它的任何成员：它正在被销毁，
    /// 读 name / gameObject 这类原生成员可能抛 MissingReferenceException。
    /// </summary>
    /// <param name="element">被销毁的元素自身（池只读其托管字段，不访问原生成员）。</param>
    public void InstanceDestroyedOnActive(IPooledElement element)
    {
        // 账目修正：夹到 0 以上，防御重复上报导致计数变负
        if (CountActive > 0) CountActive--;
        externalDestroys++;

        // 整体拆除（退出播放 / 应用退出）时静音：那不是契约破坏，只是全场一起消亡（见 OnApplicationQuit）。
        // 静音不影响计数与账目修正，也不占用告警闸门 —— 真正违规的那一次仍会告警。
        if (!tearingDown && ShouldWarn(ref warnedExternalDestroy))
            LogContractViolation("在外实例被销毁：池化对象没有销毁操作，应改用 Release 归还（账目已按报丧修正）。");
    }

    #region 开发期告警（内部）

    /// <summary>
    /// 契约破坏告警。标记 [Conditional]：正式包里整条调用连同字符串拼接都会被编译器移除，
    /// 所以调用点不需要 #if，也不会为它付出运行时开销。
    /// </summary>
    [System.Diagnostics.Conditional("UNITY_EDITOR")]
    [System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    private void LogContractViolation(string detail)
    {
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] {detail}（同类问题后续只计数，不再重复输出）", this);
    }

    /// <summary>
    /// 告警闸门：每类问题只在第一次返回 true 并记下"已告警"，之后一律返回 false。
    /// 调用点写成 <c>if (ShouldWarn(ref warnedX)) LogContractViolation(...)</c>，
    /// 这样被节流掉的调用连日志字符串都不会拼。
    /// </summary>
    private static bool ShouldWarn(ref bool warned)
    {
        if (warned) return false;
        warned = true;
        return true;
    }

    #endregion

    #region 调试与观测

    /// <summary>
    /// 取一份池的调试快照：负载 / 闲置 / 保有 / 目标、累计借出 / 强制实例化 / 创建 / 销毁、
    /// 峰值（在外数、保有量、单次步进创建量）、三类契约破坏计数与水位线中间量。
    /// 只读值类型、按值返回，不产生堆分配。
    /// </summary>
    public PoolStats GetStats()
    {
        return new PoolStats(
            state: state,
            countActive: CountActive,
            countInactive: CountInactive,
            capacity: Capacity,
            targetCapacity: targetCapacity,
            urgency: Urgency,
            countRents: rents,
            countUnbudgetedCreates: unbudgetedCreates,
            countCreated: created,
            countDestroyed: destroyed,
            countExternalDestroys: externalDestroys,
            countDiscardedInstances: discardedInstances,
            countInvalidReleases: invalidReleases,
            countCapacityCapHits: capacityCapHits,
            peakActive: peakActive,
            peakCapacity: peakCapacity,
            peakStepCreates: peakStepCreates,
            netOutflow: watermark != null ? watermark.NetOutflow : 0f,
            predictedOut: watermark != null ? watermark.PredictedOut : 0f,
            createMsPerInstance: createMsPerInstance,
            createCostSamples: createCostSamples);
    }

    /// <summary>
    /// 把当前统计打到 Console：Inspector 里右键池组件 →「输出池统计」。
    /// 不需要进游戏就能看某个池的负载、欠配率、复用率与契约破坏情况。
    /// </summary>
    [ContextMenu("输出池统计")]
    private void LogStats()
    {
        if (enableLogs) Debug.Log($"[{GetType().Name}] {GetStats()}", this);
    }

    #endregion

    #region 内置池钩子（基础语义，派生可按需重写）

    /// <summary>
    /// 创建钩子：实例化预制体、绑定归属、把局部变换归零并立即停用。
    /// 这里的"归零"只是给新实例一个确定的初始状态，不是摆放——摆放由调用方在 Rent 之后自己做。
    /// </summary>
    protected virtual T CreateInstance()
    {
        T instance = Instantiate(prefab, container);
        created++;                        // 调试观测：唯一创建出口，计数放这里最准
        instance.CacheHostReferences();   // 先写缓存，后续钩子与业务都不必再查宿主
        instance.OwnPool = this;          // 归属：创建时绑定一次，之后只由销毁出口脱钩
        instance.State = PooledState.Idle;
        instance.CachedTransform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        instance.CachedGameObject.SetActive(false);
        return instance;
    }

    /// <summary>
    /// 取出钩子：激活实例；这一次使用的业务初始化由调用方在 Rent 之后自行完成。
    /// 注意两件事：
    /// - 首行先判空：底层 Get 是"先弹栈、再回调"，池里可能躺着已被销毁的实例（§4.7.3），
    ///   而对尸体做 SetActive 会抛 MissingReferenceException
    /// - 状态迁移（Idle → Active）不在这里做：取用侧要先按"入栈时的状态"校验，
    ///   由 Rent 在通过校验后写入（§4.7.3）
    /// </summary>
    protected virtual void OnGetInstance(T instance)
    {
        if (!IsAlive(instance)) return;
        instance.CachedGameObject.SetActive(true);
    }

    /// <summary>
    /// 归还钩子：挂回容器、停用并回到闲置状态。池只做这三件"与业务无关"的事——
    /// 元素的复位（清轨迹 / 清引用 / 复原被改写过的变换）由持有它的业务在归还前后自行调用，
    /// 池不调用任何元素复位方法（见 PoolDesign.md §4.5）。
    /// </summary>
    protected virtual void OnReleaseInstance(T instance)
    {
        instance.CachedTransform.SetParent(container, false);
        instance.CachedGameObject.SetActive(false);
        instance.State = PooledState.Idle;
    }

    /// <summary>
    /// 统一销毁出口：收缩销毁、清池、清池后归还、取用剔除都走这里。
    /// **必须先脱钩再销毁**：Destroy 延迟到帧末执行，用标志位表达"我正在销毁它"在时序上不成立
    /// （标志位本帧就清了，而 OnDestroy 帧末才到）；唯一可靠的判据是销毁前写入的 OwnPool == null，
    /// 帧末到达的报丧据此静默（见 §4.7.2）。
    /// 销毁的是宿主 GameObject——只销毁组件会留下空壳节点。
    /// 已经销毁的实例（闲置期被外部销毁的尸体）也会走到这里：Clear → Dispose 会对池内**每个**元素
    /// 调用本出口（Unity 文档：Clear / Dispose 会对池中每个元素执行销毁回调），而这条路径不经过
    /// 取用侧的可用性校验，所以要在这里判空——对假空对象再 Destroy 一次没有意义。
    /// </summary>
    protected virtual void OnDestroyInstance(T instance)
    {
        destroyed++;                      // 调试观测：所有销毁都走这里
        instance.OwnPool = null;
        if (instance.CachedGameObject != null) Destroy(instance.CachedGameObject);
    }

    #endregion
}
