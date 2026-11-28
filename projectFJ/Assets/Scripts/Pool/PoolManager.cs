using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 本帧分配给单个池的容量步进预算（创建数 / 销毁数）：分配算法的输出、池执行步进的输入，
/// 见 [PoolDesign.md](PoolDesign.md) §3.3。管理器每帧为每个池写一份，下发时原样交给 ApplyCapacityStep。
/// </summary>
public struct PoolCapacityBudget
{
    /// <summary>本帧允许该池创建的实例数（预创建闲置实例）。</summary>
    public int CreateCount;

    /// <summary>本帧允许该池销毁的闲置实例数。</summary>
    public int DestroyCount;
}

/// <summary>
/// 池管理器（场景级服务）：所有对象池的统一入口，也是容量变化的唯一调度点。
/// 完整设计（职责、每帧调度、登记与查找）见 [PoolDesign.md](PoolDesign.md) §3。
///
/// 五件事：
/// - **持有一切池**：只以 IPool 集合持有，不认识任何具体池类型；池自身的生命周期（构建 / 清空）
///   由池自己负责，管理器不插手
/// - **每帧调度**：水位线时钟 → 容量快照 → 分配预算 → 逐池下发步进。容量变化只在这里被"分配"、
///   由池"执行"——帧时间预算是全局资源，各池自行判断"我这帧还有余量"会在帧紧张时叠加成尖峰
/// - **启动预热**：在本管理器 `Awake` 中统一调用各池 Prewarm（当场创建预热实例，并标定单实例创建耗时），不让场景脚本各自去调
/// - **按资源查找**：业务只持本管理器 + 一个池化预制体引用，用 TryGetPool 换到池，不必认识池列表；
///   建表时对"同一预制体被两个池登记""池没配预制体"报错
/// - **不做跨池汇总**：观测与告警都在池内（PoolBase.GetStats 与各自的契约破坏告警）
///
/// 帧缓冲：states（分配算法的输入）/ budgets（算法的输出）两份数组与池集合同长同下标，只在首次
/// 初始化时分配、每帧复用，因此调度本身不产生堆分配。初始化（收集池 / 分配帧缓冲 / 建查找表）是
/// 惰性的，`Awake`、首个 `Start`、第一次 `TryGetPool` 谁先到都能触发，不依赖脚本执行顺序。
///
/// 现状：调度与分配均已落地。每帧按 **EDF（最早截止时间优先）** 分配额度——按 urgency 降序依次
/// 吃预算，额度按各池自己的实测 ms/实例换算（见 §3.3 / §5.6）；**分配结果以个数下发**，
/// 毫秒到个数的换算在管理器内部完成，`IPool.ApplyCapacityStep` 与池侧执行逻辑不变。
/// 选型依据与逐个算法的对比见 [PoolBudgetAllocationAlgorithms.md](PoolBudgetAllocationAlgorithms.md)。
/// 分配行为已用一次性离线复刻仿真验证（真实 PoolWatermark / PoolManager 源码编入宿主、同一序列
/// 逐帧对照，偏差为 0），验证结论与实测口径见 [PoolDesign.md](PoolDesign.md) §3.3。
/// </summary>
[DefaultExecutionOrder(-200)]
public class PoolManager : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Tooltip("场景中的全部对象池（挂有实现 IPool 的组件的对象）；同种资源只允许配置一个池")]
    [SerializeField] private MonoBehaviour[] pools;

    [Tooltip("每帧用于容量步进的总时间预算（毫秒）：本帧所有池的创建 / 销毁合计要落在这条预算内，" +
             "低端机上自然退化为分更多帧完成。分配算法按它换算各池额度（见 PoolDesign §5.6）")]
    [Min(0f)]
    [SerializeField] private float frameStepBudgetMilliseconds = 2f;

    [Tooltip("未标定成本的兜底值（毫秒 / 实例）：池没有预热样本（prewarmCount = 0）时用它顶替实测的" +
             "单实例创建耗时，避免 floor(预算 / 0) 溢出。宁可略高估（少发几个）也不要低估（超预算）")]
    [Min(0.001f)]
    [SerializeField] private float unmeasuredCreateCostMs = 0.1f;

    private readonly List<IPool> registered = new List<IPool>();   // 启动时校验并收集的池集合

    // 与 registered 同长、同下标的帧缓冲：快照 → 预算 → 下发；只在首次初始化时分配一次，每帧复用
    private PoolCapacityState[] states;      // 本帧各池的容量快照（分配算法的输入）
    private PoolCapacityBudget[] budgets;    // 本帧各池的步进额度（分配算法的输出，下发时读取）
    private int[] order;                     // EDF 排序结果：本帧按 urgency 降序排好的池下标，与 registered 同长

    // —— 预算分配（EDF）的私有状态：不对外，也不参与序列化 ——
    private float carryMs;                          // 上一帧没花完的工时，夹在 [0, FrameStepBudgetMilliseconds]
    private const float MinCreateCostMs = 0.001f;   // 成本下限（ms/实例）：防异常小的标定值让除法溢出

    // 按资源查找：键是池化预制体的根 GameObject（见 [PoolDesign.md](PoolDesign.md) §3.4）
    private readonly Dictionary<GameObject, IPool> poolsByPrefab = new Dictionary<GameObject, IPool>();

    private bool initialized;                // 收集池 + 帧缓冲 + 查找表是否已就绪（惰性，只做一次）
    private bool prewarmCompleted;
    private bool warnedLookupMiss;           // 开发期提示节流：同类问题只报第一次
    private bool warnedLookupStale;
    private bool warnedLookupTypeMismatch;

    /// <summary>已登记的池（只读）；所有池以 IPool 统一对待，不区分具体类型。</summary>
    public IReadOnlyList<IPool> Pools => registered;

    /// <summary>所有已登记池是否已完成首轮预热。</summary>
    public bool IsPrewarmed => prewarmCompleted;

    /// <summary>
    /// 每帧用于容量步进的**总**时间预算（毫秒），Inspector 可调：分配算法据此换算本帧能创建 /
    /// 销毁多少实例。它是全局唯一的预算——多池共用同一条，所以必须在这里分配，
    /// 让各池自己判断只会把补货叠加成尖峰（见 §3.3 / §5.6）。
    /// </summary>
    public float FrameStepBudgetMilliseconds => Mathf.Max(0f, frameStepBudgetMilliseconds);

    /// <summary>
    /// 没有预热样本的池所用的单实例创建耗时假定值（毫秒 / 实例）：`prewarmCount = 0` 时池的
    /// `EstimatedCreateMsPerInstance` 是 0，分配算法必须换个数才不会除零。正常配了预热数量的池
    /// 用实测值，不受它影响。
    /// </summary>
    public float UnmeasuredCreateCostMs => Mathf.Max(MinCreateCostMs, unmeasuredCreateCostMs);

    #region 生命周期

    private void Awake()
    {
        EnsureInitialized();
        PrewarmAll();
    }

    /// <summary>
    /// 启动统一预热（见 [PoolDesign.md](PoolDesign.md) §11.3C）：逐池 `Prewarm()` —— 各池**当场**创建
    /// 自己的预热实例，并借这段创建实测出"单实例创建耗时"。预热落在第一次调度之前，所以第一次调度时
    /// 各池已经有闲置实例、也有 ms/实例的估计值可用。这是全场唯一一次绕过每帧预算的创建（见 §5.1）。
    /// </summary>
    private void Start()
    {
        PrewarmAll();
    }

    /// <summary>
    /// 显式完成所有池的首轮预热。允许启动流程重复查询，实际只执行一次。
    /// </summary>
    public void PrewarmAll()
    {
        if (prewarmCompleted) return;
        EnsureInitialized();

        for (int i = 0; i < registered.Count; i++)
        {
            if (IsAlive(registered[i])) registered[i].Prewarm();
        }

        prewarmCompleted = true;
    }

    /// <summary>
    /// 每帧一次的统一调度，顺序固定（见 [PoolDesign.md](PoolDesign.md) §3.3）：
    /// 0 水位线时钟 → 1 容量快照 → 2 预算分配 → 3 下发步进。管理器只做"分配"，池只做"执行"。
    /// </summary>
    private void Update()
    {
        EnsureInitialized();
        if (registered.Count == 0) return;

        TickWatermarks(Time.deltaTime);   // 0. 跨过采样周期 T 的池在这一步结算出新目标（§5.8）
        ReadCapacityStates();             // 1. 逐池取一次快照，作为本帧分配的输入
        AllocateBudgets();                // 2. 按 EDF 分配本帧预算（见「预算分配（EDF）」region 的注释）
        ApplyBudgets();                   // 3. 逐池下发步进量，由池自己执行创建 / 销毁
    }

    /// <summary>
    /// 惰性初始化：收集池、分配帧缓冲、建查找表，只做一次。`Awake` / `Start` / `Update` / `TryGetPool`
    /// 都先经过它，所以既不依赖 `Awake` 调用顺序，也不会重复执行——别的脚本在自己的 `Awake` 里就来查池
    /// 也不会落空（与 PoolBase 的内置池惰性构建同一条思路）。
    /// </summary>
    private void EnsureInitialized()
    {
        if (initialized) return;
        initialized = true;

        CollectPools();
        AllocateFrameBuffers();
        BuildPoolLookup();
    }

    #endregion

    #region 池登记与帧缓冲

    /// <summary>
    /// 把场景配置的数组校验并收集为 IPool 集合。三条开发期校验，都是"报错并跳过这一项"：
    /// 空条目不报；未实现 IPool 的条目报"类型不对"；**同一个池组件重复出现**报"重复登记"——
    /// 后者必须拦，否则同一个池会被登记两次，每帧 tick 两次（水位线时钟双倍推进）、步进两次
    /// （额度下发两遍），而查找表那边还会把它误报成"两个池共用一个预制体"。
    /// </summary>
    private void CollectPools()
    {
        registered.Clear();
        if (pools == null) return;

        for (int i = 0; i < pools.Length; i++)
        {
            if (pools[i] == null) continue;

            if (!(pools[i] is IPool pool))
            {
                if (enableLogs) Debug.LogError($"[{nameof(PoolManager)}] 第 {i} 项 {pools[i].GetType().Name} 未实现 IPool，已跳过。", pools[i]);
                continue;
            }

            if (IsAlreadyRegistered(pool))
            {
                if (enableLogs) Debug.LogError(
                    $"[{nameof(PoolManager)}] 第 {i} 项 {pool.GetType().Name} 是重复登记（同一个池组件在列表里出现了两次），" +
                    "已跳过：重复项会让同一个池每帧被 tick 与步进两次，水位线时钟和额度都会翻倍。", pools[i]);
                continue;
            }

            registered.Add(pool);
        }
    }

    /// <summary>同一个池组件是否已经在集合里（按实例比较——Unity 的 == 会被销毁/假空影响，这里只认引用同一）。</summary>
    private bool IsAlreadyRegistered(IPool pool)
    {
        for (int i = 0; i < registered.Count; i++)
        {
            if (ReferenceEquals(registered[i], pool)) return true;
        }
        return false;
    }

    /// <summary>
    /// 按已登记的池数量分配帧缓冲。两个数组的下标与 registered 一一对应，这个对应关系是调度循环
    /// 成立的前提：快照、预算、下发全部用同一个下标。
    /// </summary>
    private void AllocateFrameBuffers()
    {
        states = new PoolCapacityState[registered.Count];
        budgets = new PoolCapacityBudget[registered.Count];
        order = new int[registered.Count];
    }

    #endregion

    #region 按资源查找

    /// <summary>
    /// 建立"池化预制体根 → 池"的查找表，并顺手做两条开发期校验：
    /// - 池没配预制体：它无法参与查找（Rent 本来也会失败），报错并跳过
    /// - 同一个预制体被两个池登记：同种资源全场景只允许一个池——报错并**保留先登记的那个**；
    ///   两个池都仍然参与每帧调度（不半残），错的只是查找结果
    /// </summary>
    private void BuildPoolLookup()
    {
        poolsByPrefab.Clear();

        for (int i = 0; i < registered.Count; i++)
        {
            IPool pool = registered[i];
            if (!IsAlive(pool)) continue;

            GameObject key = pool.PooledPrefabRoot;
            if (key == null)
            {
                if (enableLogs) Debug.LogError(
                    $"[{nameof(PoolManager)}] 第 {i} 个池 {pool.GetType().Name} 未配置池化预制体，" +
                    "无法参与按资源查找（它的 Rent 也会返回 null）。", pool as Object);
                continue;
            }

            if (poolsByPrefab.TryGetValue(key, out IPool existing))
            {
                if (enableLogs) Debug.LogError(
                    $"[{nameof(PoolManager)}] 池化预制体“{key.name}”被两个池重复登记：" +
                    $"{existing.GetType().Name} 与 {pool.GetType().Name}。" +
                    "同种资源全场景只允许一个池，查找保留先登记的那个，请删掉多余的池组件。", key);
                continue;
            }

            poolsByPrefab.Add(key, pool);
        }
    }

    /// <summary>
    /// 按池化预制体查池（非泛型版）：拿到的是 `IPool`，只有容量成员，业务要取用 / 归还请用泛型重载。
    /// 入参可以是预制体根（`GameObject`）或它上面的任意组件，内部统一归一化到预制体根；
    /// 传非资源对象（如 ScriptableObject）或未登记的预制体都返回 false。查找只在初始化时用，
    /// 业务应把拿到的池引用缓存下来，不要放进每帧 / 每发子弹的热路径。
    /// </summary>
    public bool TryGetPool(Object prefab, out IPool pool)
    {
        EnsureInitialized();

        pool = null;
        GameObject key = NormalizePrefabKey(prefab);
        if (key == null) return false;

        if (!poolsByPrefab.TryGetValue(key, out IPool found))
        {
            if (ShouldWarn(ref warnedLookupMiss))
                LogDevWarning($"[{nameof(PoolManager)}] 预制体“{key.name}”没有对应的池：它没配进管理器的池列表，" +
                              "或池组件上挂的预制体与它不是同一个。");
            return false;
        }

        if (!IsAlive(found))
        {
            // 键是预制体资产（不会随场景销毁），池组件却可能已经被销毁
            if (ShouldWarn(ref warnedLookupStale))
                LogDevWarning($"[{nameof(PoolManager)}] 预制体“{key.name}”对应的池组件已被销毁（场景卸载？），本次查找返回未找到。");
            return false;
        }

        pool = found;
        return true;
    }

    /// <summary>
    /// 按池化预制体查**具体类型**的池：`TElement` 由调用方给（它知道自己要池化什么，比如 `BulletWork`），
    /// key 由预制体给。这样业务只认自己关心的那一个池类型，不需要把 `Rent` / `Release` 提到 `IPool` 上。
    /// 键命中了但池的元素类型对不上（池类配错了）时返回 false 并开发期告警。
    /// </summary>
    public bool TryGetPool<TElement>(Object prefab, out PoolBase<TElement> pool)
        where TElement : Component, IPooledElement
    {
        pool = null;
        if (!TryGetPool(prefab, out IPool found)) return false;

        if (found is PoolBase<TElement> typed)
        {
            pool = typed;
            return true;
        }

        if (ShouldWarn(ref warnedLookupTypeMismatch))
        {
            GameObject key = NormalizePrefabKey(prefab);
            LogDevWarning($"[{nameof(PoolManager)}] 预制体“{(key != null ? key.name : prefab.name)}”对应的池是 " +
                          $"{found.GetType().Name}，其元素类型不是 {typeof(TElement).Name}，按类型查找失败。");
        }
        return false;
    }

    #endregion

    #region 每帧调度（水位线时钟 · 容量快照 · 下发步进）
    // 帧内顺序：TickWatermarks → ReadCapacityStates →（预算分配，单独一块见下一个 region）→ ApplyBudgets

    /// <summary>推进各池的水位线采样时钟：跨过采样周期 T 的池会在这里结算出新的目标容量。</summary>
    private void TickWatermarks(float deltaTime)
    {
        for (int i = 0; i < registered.Count; i++)
        {
            IPool pool = registered[i];
            if (!IsAlive(pool)) continue;   // 池组件已被销毁：它的 OnDestroy 已经清池，跳过即可
            pool.TickWatermark(deltaTime);
        }
    }

    /// <summary>逐池取一次容量快照（现有容量 / 目标容量 / 急迫度），作为本帧分配算法的输入。</summary>
    private void ReadCapacityStates()
    {
        for (int i = 0; i < registered.Count; i++)
        {
            IPool pool = registered[i];
            states[i] = IsAlive(pool) ? pool.GetCapacityState() : default;
        }
    }

    /// <summary>逐池下发本帧步进量；池内部自行保证不超过目标缺口、且只销毁闲置实例。</summary>
    private void ApplyBudgets()
    {
        for (int i = 0; i < registered.Count; i++)
        {
            IPool pool = registered[i];
            if (!IsAlive(pool)) continue;
            pool.ApplyCapacityStep(budgets[i].CreateCount, budgets[i].DestroyCount);
        }
    }

    #endregion

    #region 预算分配（EDF）

    /// <summary>
    /// 本帧的预算分配：**EDF（最早截止时间优先）**，见 [PoolDesign.md](PoolDesign.md) §3.3 / §5.6，
    /// 选型依据与逐个算法的对比见 [PoolBudgetAllocationAlgorithms.md](PoolBudgetAllocationAlgorithms.md)。
    ///
    /// 为什么是 EDF：按本模块的模型，每个池就是一个**可抢占的作业**——工作量 = 缺口 × 实测 ms/实例，
    /// 截止时间 = 闲置耗尽时刻（urgency 是它的单调变换，见 §5.11）。EDF 在"单资源、可抢占、作业独立、
    /// 工作量已知"的模型上是**可行时所有作业都不误期的充要最优解**，正好对准"所有池都别在断供前
    /// 没做完自己的工"这个目标。
    ///
    /// 契约：
    /// - 输入：states[]（现有容量 / 目标容量 / 急迫度，下标与 registered 同）+ 各池的
    ///   `EstimatedCreateMsPerInstance`（首帧预热实测）
    /// - 输出：budgets[]（下标与 registered 同）——本帧给该池的创建数与销毁数；销毁数恒为 0
    ///   （目标容量是棘轮，收缩入口尚未落地，见 §5.7）
    /// - 只写额度、不碰实例：创建 / 销毁由池在 ApplyBudgets 里执行，池自己保证不超过目标缺口、
    ///   且只销毁闲置实例
    /// - 额度以**个数**下发（毫秒到个数的换算在这里完成），因此 IPool 与池侧执行逻辑无需改动
    ///
    /// 步骤：按 urgency 降序（= 截止时间升序）依次取池 → 本帧给它
    /// `min(缺口, floor(剩余工时 / 该池成本))` 个 → 按该池自己的成本扣减剩余工时 → 预算见底的池本帧拿 0
    /// （缺口不变，下一帧仍按 urgency 再排一次）。未花完的工时结转下一帧。
    /// </summary>
    private void AllocateBudgets()
    {
        // 本帧可用工时 = Inspector 预算 + 上一帧结转的余量（结转已夹在预算以内，不会滚雪球）
        float remainingMs = FrameStepBudgetMilliseconds + carryMs;
        carryMs = 0f;

        BuildEdfOrder();

        for (int k = 0; k < order.Length; k++)
        {
            int i = order[k];
            budgets[i] = default;                                          // 先清零：没轮到的池本帧就是 0 额度

            int deficit = states[i].TargetCapacity - states[i].Capacity;   // 这笔工还差多少实例
            if (deficit <= 0) continue;                                    // 已到目标的池不占预算

            float costMs = ResolveCreateCostMs(registered[i]);
            int affordable = (int)(remainingMs / costMs);                  // 本帧预算还买得起几个
            if (affordable <= 0) continue;                                 // 给不动它：顺延到下一帧

            int count = Mathf.Min(deficit, affordable);
            budgets[i].CreateCount = count;
            remainingMs -= count * costMs;                                 // 按该池自己的成本扣：贵的池自然少吃几个
        }

        // 取整与预算不足留下的余量留到下一帧；上限是"一帧的预算"，避免全池无活时攒出一笔横财后集中爆发
        carryMs = Mathf.Clamp(remainingMs, 0f, FrameStepBudgetMilliseconds);
    }

    /// <summary>
    /// 把池下标按 urgency 降序排进 order[]：这正是 EDF 的排序键——urgency 越大，截止时间越近，
    /// 越先拿预算。urgency = x/(x + intervalsToEmpty) 是截止时间 `D_i` 的单调变换，所以不必反解秒数；
    /// 跨池严格等价的前提是各池共用同一份 PoolSettings（T、x 相同，见 §5.11）。
    ///
    /// 用插入排序：N 是个位数～十几个，零分配、无委托、顺序稳定。
    /// 被跳过的池不会饿死：闲置继续被消耗会让它的 urgency 上升，下一帧自然排到前面（自校正，无需老化）。
    /// </summary>
    private void BuildEdfOrder()
    {
        for (int i = 0; i < order.Length; i++) order[i] = i;

        for (int i = 1; i < order.Length; i++)
        {
            int current = order[i];
            float urgency = states[current].Urgency;
            int j = i - 1;
            while (j >= 0 && states[order[j]].Urgency < urgency)
            {
                order[j + 1] = order[j];
                j--;
            }
            order[j + 1] = current;
        }
    }

    /// <summary>
    /// 本池的单实例创建耗时（毫秒 / 实例）：优先用首帧预热的实测标定；没有样本（prewarmCount = 0）
    /// 时退回 <see cref="UnmeasuredCreateCostMs"/>——这一步不能省，否则 floor(预算 / 0) 会溢出。
    /// 最后再夹一个下限，防异常小的标定值让"预算 ÷ 成本"在本帧涨出 int 范围。
    /// </summary>
    private float ResolveCreateCostMs(IPool pool)
    {
        float costMs = pool.EstimatedCreateMsPerInstance;
        if (costMs <= 0f) costMs = UnmeasuredCreateCostMs;
        return Mathf.Max(MinCreateCostMs, costMs);
    }

    #endregion

    #region 内部工具

    /// <summary>
    /// 池组件是否还在。这里不能直接写 `pool == null`：静态类型是接口 `IPool`，接口引用上的 null 比较
    /// 走的是 **C# 原生的引用比较**，不会命中 Unity 在 `UnityEngine.Object` 上定义的 `==` 重载，
    /// 于是池组件被销毁后仍可能被判成"非空"。显式转成 UnityEngine.Object 才能命中 Unity 的语义
    /// （已销毁对象与它的托管包装器比较为 null）——与 PoolBase.IsAlive 同一条理由。
    /// </summary>
    private static bool IsAlive(IPool pool) => (UnityEngine.Object)pool != null;

    /// <summary>
    /// 把"池化预制体"的任意引用形式归一成预制体根 GameObject：组件取它所在层级的根，GameObject 取根。
    /// 池侧（PoolBase.PooledPrefabRoot）用的是同一个口径，所以"手里拿的是组件还是预制体根"都能对上
    /// 同一个键。非资源对象（如 ScriptableObject）不是资源身份，返回 null。
    /// </summary>
    private static GameObject NormalizePrefabKey(Object prefab)
    {
        if (prefab == null) return null;                                        // 含 Unity 的"假空"
        if (prefab is GameObject go) return go.transform.root.gameObject;        // 已经是 GameObject：取根
        if (prefab is Component component) return component.transform.root.gameObject;
        return null;
    }

    /// <summary>
    /// 告警闸门：每类查找问题只在第一次返回 true 并记下"已告警"，之后一律返回 false。
    /// 调用点写成 <c>if (ShouldWarn(ref warnedX)) LogDevWarning(...)</c>，被节流掉的调用连日志字符串都不拼。
    /// </summary>
    private static bool ShouldWarn(ref bool warned)
    {
        if (warned) return false;
        warned = true;
        return true;
    }

    /// <summary>
    /// 开发期提示。标记 [Conditional]：正式包里整条调用连同字符串拼接都会被编译器移除，
    /// 所以调用点不需要 #if，也不会为它付出运行时开销（与 PoolBase.LogContractViolation 同一套做法）。
    /// </summary>
    [System.Diagnostics.Conditional("UNITY_EDITOR")]
    [System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    private void LogDevWarning(string message)
    {
        if (enableLogs) Debug.LogWarning(message, this);
    }

    #endregion
}
