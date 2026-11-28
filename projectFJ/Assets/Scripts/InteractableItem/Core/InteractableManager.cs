using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 一次交互请求的结果：把"为什么没成"分成**可区分的原因**，
/// 让 DEBUG 与调用方都说得出卡在哪一步（bool 会把四种失败压成一个值）。
/// </summary>
public enum InteractRequestResult
{
    /// <summary>没有任何结果（只在"还没判断"时出现；调用方不该用它做分支）。</summary>
    None = 0,

    /// <summary>视图里没有目标：没有可交互物，或者目标还没攒够 `enterFrames` 帧。</summary>
    NoTarget = 1,

    /// <summary>没有交互主体：聚合器没指派 `interactorSource`（元素结算需要它）。</summary>
    NoSubject = 2,

    /// <summary>这一具不在本聚合器所辖任何管理器的 Waiting List 里（多管理器时都说不认识它）。</summary>
    NotMine = 3,

    /// <summary>目标在本管理器的清单里，但已经不在 `Waiting`（同帧被别的路径改过 / 已结算）。</summary>
    NotWaiting = 4,

    /// <summary>元素不接受。**当前必然是这个**：基类 `InteractableWork.RequestInteract` 是空壳、恒 false。</summary>
    Refused = 5,

    /// <summary>已交给元素，且元素接受。</summary>
    Dispatched = 6,
}

/// <summary>
/// 交互物管理器（场景级服务）：交互物模块的**唯一每帧驱动者**，与 [BulletManager](../../Bullet/BulletManager/BulletManager.cs)
/// 同构，差别是它每帧统一驱动一次元素（两条状态链由元素自己按相位分派，见 [InteractableDesign.md](../Docs/InteractableDesign.md) §6）。
///
/// 两条接入路径，正好区分两类交互物（§13.1）：
/// - **生成交互物**：`Launch(in request)` —— 借池生成（掉落物）。请求里带**编号、数量、位姿、初速、重力**，
///   池与预制体都不离开本组件。
/// - **固定交互物**：`fixedInteractables` 列表（场景预置）或 `RegisterFixed(work)`（运行时放下，
///   例如建造系统）—— 不借池、不领养、不归还，`Consumed` 对它们等于"从管理器退役"。
///
/// 编号 → 池怎么来（§13.1）：注册表资产存**预制体 + 资源类型**（ScriptableObject 存不下场景对象的引用），
/// 启动时用池模块现成的 `PoolManager.TryGetPool`（键 = `IPool.PooledPrefabRoot`）把预制体换成池，
/// 预解析成 `编号 → 池` 缓存。因此本组件既不需要自己列池数组，也不需要认识具体的池类。
///
/// 只做三件事（§6.1，顺序固定）：
/// 1. 遍历**存活集合**各调用一次元素的 `Tick`——位姿推进与可交互性检测由元素自己按相位分派
/// 2. 写 **Waiting List**——本类是唯一写者
/// 3. 回收终态——复位 + 归还池 + 从集合摘除
///
/// 不做：不判断交互语义（元素的相位说了算）、不读玩家输入（"按键能不能生效"由角色状态机的边裁决，§10）、
/// 不碰表现（高亮挂在元素的 Waiting 相位上）。
///
/// 为什么只有一个循环（§6.2）：检测本来就要覆盖全部在外实例，所以分不分"运动集合"都省不下调用，
/// 只会多一份集合与多一个 swap-remove 的出错面；等检测要错峰轮转（每帧只查 1/N，§7.6）时
/// 两者的节奏才真正分叉，那时再拆。
///
/// 循环安全（与 BulletManager 同一套，§5.2）：集合一律用**倒序遍历 + swap-remove**维护
/// （`RemoveAt(末位)` 不做位移，是 O(1)）；倒序让 swap-remove 天然安全——走到下标 i 时，
/// 下标更大的元素本帧都已处理过，被搬进 i 的末尾元素正是其中之一，跳过它就是对的。
///
/// 执行顺序：本类用 [DefaultExecutionOrder] 提前到其它 MonoBehaviour 之前，保证"管理器先 tick、
/// 读方后读"（Waiting List 是权威数据，LateUpdate 式的读取拿到的必须是本帧快照，§6.3）。
/// </summary>
[DefaultExecutionOrder(-100)]
public class InteractableManager : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Header("生成交互物（编号 → 池）")]
    [Tooltip("交互物注册表资产：编号 → 池化预制体。业务侧生成时只给编号，池引用不离开本组件（§13.1）")]
    [SerializeField] private InteractableRegistry registry;

    [Tooltip("场景里的池管理器：启动时用它把注册表里的预制体换成池（「预制体根 → 池」的查找表由池模块提供）。" +
             "本组件因此不需要自己列池数组，也不需要认识具体的池类")]
    [SerializeField] private PoolManager poolManager;

    [Header("固定交互物（不走池）")]
    [Tooltip("场景里预先摆好的交互物（炮塔、补给箱等）：拖进来即在启动时注册进存活集合。" +
             "运行时放下的（建造系统）用 RegisterFixed 注册。它们不借池、不领养、不归还——" +
             "Consumed 对它们等于「从管理器退役」（§13.1）")]
    [SerializeField] private InteractableWork[] fixedInteractables;

    [Header("交互主体")]
    [Tooltip("场景中实现 IInteractor 的组件（角色侧）。管理器持有它并把它传给元素的检测——" +
             "距离基准点取它的 DetectionCenter（§7.2）。" +
             "Unity 不能直接序列化接口字段，所以这里挂 MonoBehaviour，Awake 时转成 IInteractor")]
    [SerializeField] private MonoBehaviour interactorSource;

    #endregion

    #region 运行时引用与集合

    private IInteractor interactor;   // 交互主体：Awake 解析一次（检测时逐具传下去）

    /// <summary>
    /// 编号 → 池：启动时由注册表 + `PoolManager` 预解析一次并缓存（§13.1）。
    /// 预解析而不是生成时现查，是因为 `TryGetPool` 的文档明确要求"拿到就缓存、别放进热路径"——
    /// 一帧掉 100 具时那就是 100 次查找。
    /// </summary>
    private readonly Dictionary<string, PoolBase<InteractableWork>> poolById =
        new Dictionary<string, PoolBase<InteractableWork>>();

    /// <summary>每种交互物的同类数量阈值；0 表示不启用。</summary>
    private readonly Dictionary<string, int> bulkCollectThresholdById =
        new Dictionary<string, int>();

    /// <summary>每种池化交互物当前在场数；批量结算扫描时会按 live 重新校准。</summary>
    private readonly Dictionary<string, int> liveCountById =
        new Dictionary<string, int>();

    /// <summary>存活集合：全部在外实例（几十 ~ 几百）；每帧每具一次 `Tick` 的唯一来源。</summary>
    private readonly List<InteractableWork> live = new List<InteractableWork>();

    /// <summary>Waiting List：本帧可被角色主动交互的。**唯一写者就是本类**（§8），读方只借读不持有。</summary>
    private readonly List<IInteractable> waiting = new List<IInteractable>();

    // 开发期告警节流：同类问题只报第一次（与 BulletManager 同一写法）
    private bool warnedMissingInteractor;
    private bool warnedMissingRegistry;
    private bool warnedMissingPoolManager;
    private bool warnedEmptyRegistryEntry;
    private bool warnedDuplicateId;
    private bool warnedUnpooledEntry;
    private bool warnedUnknownId;
    private bool warnedRentFailed;
    private bool warnedForeignPool;
    private bool warnedPooledAsFixed;
    private bool warnedBulkWithoutInteractor;

    #endregion

    #region 只读对外（Waiting List 的读方）

    /// <summary>
    /// 本帧可被角色主动交互的物体（角色状态机 / UI 的读入口）。
    /// 只读视图、每帧重建复用同一个 List（零分配）；读方**不要缓存引用**——它下一帧会被重填。
    /// 排序（优先级 → 距离，使 `[0]` 成为默认焦点）见 §8 与 §16 待定项。
    /// </summary>
    public IReadOnlyList<IInteractable> Waiting => waiting;

    /// <summary>
    /// 当前在外实例数。**规划中**：当前没有调用者——性能读数见对应池的 `PoolStats`，
    /// 这一项留给将来管理器自己的统计输出（§15）。
    /// </summary>
    public int LiveCount => live.Count;

    #endregion

    #region 生命周期与启动解析

    /// <summary>
    /// 启动三步：解析交互主体（`MonoBehaviour` 字段转接口，Unity 不支持直接序列化接口）→
    /// 预解析注册表（编号 → 池）→ 注册场景预置的固定交互物。
    /// </summary>
    private void Awake()
    {
        interactor = interactorSource as IInteractor;
        ResolveRegistry();
        RegisterFixedInteractables();
    }

    /// <summary>
    /// 把注册表的 `编号 → 预制体` 预解析成 `编号 → 池`（§13.1）。
    /// 池来自池模块现成的 `PoolManager.TryGetPool`（键是预制体根，内部惰性初始化，不依赖脚本顺序），
    /// 所以本组件既不必自己扫池、也不必认识具体的池类。
    /// 单条配置问题只跳过该条并告警一次，**不阻断其余条目**——一条配错不该让整套掉落失效。
    /// </summary>
    private void ResolveRegistry()
    {
        poolById.Clear();
        bulkCollectThresholdById.Clear();
        liveCountById.Clear();

        if (registry == null)
        {
            WarnMissingRegistry();
            return;
        }
        if (poolManager == null)
        {
            WarnMissingPoolManager();
            return;
        }

        IReadOnlyList<InteractableRegistry.Entry> entries = registry.Entries;
        if (entries == null) return;

        for (int i = 0; i < entries.Count; i++)
        {
            InteractableRegistry.Entry entry = entries[i];

            if (entry.prefab == null || string.IsNullOrEmpty(entry.id))
            {
                WarnEmptyRegistryEntry();
                continue;
            }

            if (poolById.ContainsKey(entry.id))
            {
                WarnDuplicateId(entry.id);
                continue;
            }

            // 查不到池通常有两个原因，PoolManager 自己会为"预制体没有对应的池"报一次告警，
            // 这里补一句编号，指出是哪一行配错了。
            if (!poolManager.TryGetPool(entry.prefab, out PoolBase<InteractableWork> pool))
            {
                WarnUnpooledEntry(entry.id, entry.prefab.name);
                continue;
            }

            poolById.Add(entry.id, pool);
            bulkCollectThresholdById[entry.id] =
                Mathf.Max(0, entry.bulkCollectThreshold);
        }
    }

    /// <summary>注册场景预置的固定交互物（Inspector 列表）。</summary>
    private void RegisterFixedInteractables()
    {
        if (fixedInteractables == null) return;
        for (int i = 0; i < fixedInteractables.Length; i++) RegisterFixed(fixedInteractables[i]);
    }

    #endregion

    #region 生成入口（生成交互物：业务只给编号，管理器路由到池）

    /// <summary>
    /// 生成一具**池化**交互物：按编号取池 → 借池 → 领养（挂到本管理器节点下）→ 交给元素初始化 →
    /// 注册进存活集合。与 `BulletManager.Launch` 同一形状：编号无对应池、或取用失败时只告警一次并返回 null，
    /// 不抛异常、不阻断生成方（一次掉落不是玩法节奏的一部分）。
    ///
    /// **业务侧只给编号**：不持池、不持预制体，"业务 → 管理器 → 池"的依赖方向由此保持（§13.1）。
    /// </summary>
    /// <param name="request">生成请求：编号（生成哪种）+ 这一具在哪、朝哪、以什么速度出去。</param>
    /// <returns>生成出来的元素；失败或本次生成触发同类超量结算并立即回收时为 null。</returns>
    public InteractableWork Launch(in InteractableSpawnRequest request)
    {
        string id = request.Id;
        if (string.IsNullOrEmpty(id) || !poolById.TryGetValue(id, out PoolBase<InteractableWork> pool))
        {
            WarnUnknownId(id);
            return null;
        }

        InteractableWork work = pool.Rent();
        if (work == null)
        {
            WarnRentFailed();
            return null;
        }

        // 领养：在外期间挂在管理器节点下（Hierarchy 上一眼能看出"这几具是谁的"）。
        // SetParent(..., false) 保 local TRS，因此这次挂载会改世界位姿 —— 但紧接着的 Init 会写世界位姿，
        // 最终位置仍由元素自己决定。归还时由池把它挂回池容器（PoolBase.OnReleaseInstance），两边各管一段。
        // 注意：`Rent` 会先 SetActive(true)，所以元素在激活瞬间必须已经处于"kinematic + 碰撞体关闭"，
        // 否则它会在池容器原点实打实地参与一帧物理（§9.5）——这一条随物理段落落地时由元素的复位保证。
        work.CachedTransform.SetParent(transform, false);

        work.Init(in request);   // 数据初始化 + 进入 Flying 由元素自己做（管理器只借出与调度）

        live.Add(work);
        liveCountById.TryGetValue(id, out int liveCount);
        liveCountById[id] = liveCount + 1;
        if (TryBulkCollectOverflow(id))
            return null;
        return work;
    }

    /// <summary>
    /// 同类池化实例严格超过注册表阈值时，把该类全部剩余数量一次性投递给玩家并回收。
    /// 这里统计的是实例个数，不是池容量；已进入 Consumed 的实例不会重复结算。
    /// </summary>
    private bool TryBulkCollectOverflow(string id)
    {
        if (string.IsNullOrEmpty(id) ||
            !bulkCollectThresholdById.TryGetValue(
                id, out int threshold) ||
            threshold <= 0)
            return false;

        if (!liveCountById.TryGetValue(id, out int trackedCount) ||
            trackedCount <= threshold)
            return false;

        if (interactor == null)
        {
            WarnBulkWithoutInteractor();
            return false;
        }

        int actualCount = 0;
        float totalAmount = 0f;
        for (int i = 0; i < live.Count; i++)
        {
            InteractableWork work = live[i];
            if (!IsBulkCollectible(work, id))
                continue;
            actualCount++;
            totalAmount += Mathf.Max(0f, work.ResourceAmount);
        }

        // 外部销毁或异常回收可能让增量计数偏大；以实际扫描结果为准。
        liveCountById[id] = actualCount;
        if (actualCount <= threshold)
            return false;

        interactor.AddResource(id, totalAmount);

        for (int i = live.Count - 1; i >= 0; i--)
        {
            InteractableWork work = live[i];
            if (!IsBulkCollectible(work, id))
                continue;

            work.ConsumeForBulkCollection();
            RemoveFromWaitingList(work);
            ReleaseLiveAt(i);
        }

        liveCountById[id] = 0;
        if (enableLogs)
        {
            Debug.Log(
                $"[{nameof(InteractableManager)}] 同类交互物超量结算：" +
                $"「{id}」在场 {actualCount} > {threshold}，一次性获得 {totalAmount} 并回收全部实例。",
                this);
        }
        return true;
    }

    private static bool IsBulkCollectible(
        InteractableWork work,
        string id)
    {
        return work != null &&
               work.OwnPool != null &&
               work.Phase != InteractablePhase.Consumed &&
               string.Equals(work.ResourceId, id, System.StringComparison.Ordinal);
    }

    #endregion

    #region 固定交互物入口（不走池）

    /// <summary>
    /// 注册一具**固定交互物**：场景预置（启动时由 `fixedInteractables` 批量注册）或运行时放下
    /// （建造系统放炮塔）。与 `Launch` 的区别是它不借池、不领养（不改父级）、不摆位姿、不写生成请求——
    /// 只是把它纳入本管理器的存活集合，之后它与其他交互物一样参与每帧 `Tick` 与 Waiting List。
    /// 幂等：重复注册同一具直接返回 true。
    /// </summary>
    /// <returns>是否成功纳入（池化实例不能当固定交互物，返回 false 并告警一次）。</returns>
    public bool RegisterFixed(InteractableWork work)
    {
        if (work == null) return false;
        if (live.Contains(work)) return true;

        // 池化实例（由池创建、OwnPool 已写入）不属于固定交互物：它该由 Launch 借出、由回收路径归还
        if (work.OwnPool != null)
        {
            WarnPooledAsFixed();
            return false;
        }

        live.Add(work);
        return true;
    }

    #endregion

    #region 每帧驱动（三步，顺序固定）

    /// <summary>
    /// 每帧三步（§6.1）。第 2 步写完 Waiting List 之后，读方才能读到本帧的快照——
    /// 本类的执行顺序已用 [DefaultExecutionOrder(-100)] 提到其它 MonoBehaviour 之前，见 §6.3。
    /// </summary>
    private void Update()
    {
        float deltaTime = Time.deltaTime;

        TickLive(deltaTime);      // 1. 每具一次 Tick：位姿推进 + 可交互性检测（元素自己按相位分派）
        WriteWaitingList();       // 2. 写 Waiting List：唯一写入点
        RecycleConsumed();        // 3. 回收终态：复位 + 归还池 + 从集合摘除
    }

    /// <summary>
    /// 第 1 步：对全部在外实例各调用一次 `Tick`。规模是总数（几十 ~ 几百）：
    /// 每具一次托管调用 + 一次距离计算（约 0.1μs/具，300 具约 30μs，见 §12），
    /// 射线只在距离通过之后才发（§7.1）。没有主体时只告警一次、**仍然照常 Tick**——
    /// 位姿推进不依赖主体，只是检测那一段会自己跳过。
    /// </summary>
    private void TickLive(float deltaTime)
    {
        if (interactor == null) WarnMissingInteractor();

        for (int i = 0; i < live.Count; i++)
        {
            InteractableWork work = live[i];
            if (work == null) continue;   // 外部销毁：账目已由池报丧修正，第 3 步统一摘出
            work.Tick(deltaTime, interactor);
        }
    }

    /// <summary>
    /// 第 2 步：重建 Waiting List。**本类是唯一写者**（§8）：
    /// - `Clear()` 不缩容，复用同一个 List ⇒ 全程零分配
    /// - 读方只借读、不持有、不缓存引用（下一帧会被重填）
    /// </summary>
    private void WriteWaitingList()
    {
        waiting.Clear();

        for (int i = 0; i < live.Count; i++)
        {
            InteractableWork work = live[i];
            if (work == null) continue;
            if (work.Phase != InteractablePhase.Waiting) continue;
            waiting.Add(work);
        }

        // 顺序：**本清单不做排序**（§16-⑨ 定案）——它只回答"有哪些"（§8），
        // "谁更靠前"由聚合视图按距离分档提供（§10.1）。
    }

    /// <summary>
    /// 第 3 步：回收终态（`Consumed`）。
    /// 复位是业务的事、池不参与（PoolDesign.md §4.5），但**"从 Waiting List 摘除"必须在这里做**：
    /// 否则读方下一帧会拿到一个已经回到池里、`SetActive(false)` 的死物（§8）。
    /// </summary>
    private void RecycleConsumed()
    {
        for (int i = live.Count - 1; i >= 0; i--)
        {
            InteractableWork work = live[i];

            if (work == null)
            {
                RemoveLiveAt(i);   // 外部销毁：账目已由池报丧修正
                continue;
            }

            // 终态判据只有这一处：只认 `Consumed`（§16-② 已定案；`Working` 是结算相位、不是终态）
            if (work.Phase != InteractablePhase.Consumed) continue;

            RemoveFromWaitingList(work);
            ReleaseLiveAt(i);
        }
    }

    #endregion

    #region 主动交互入口（角色 → 管理器 → 元素）

    /// <summary>
    /// 把一次交互请求发给**指定目标**，校验后转发：这是"拥有它的那个管理器"的转发口，
    /// 目标由**聚合视图的第一个**给出（§10.1）——"看到的"和"交互到的"必须是同一个东西。
    ///
    /// 三件校验（任一不过就返回 false，由调用方去问下一个管理器）：
    /// ① 目标确实属于本管理器（在本帧 Waiting List 里）；② 目标仍在等待按键（同帧重复结算守卫）；
    /// ③ 元素接受（元素自己决定是否迁移到 `Working`）。
    /// 成功后立刻把它从 Waiting List 摘掉：它在本帧内已经不再是"等待按键"了（§8）。
    ///
    /// **本类不自己挑目标**：挑哪一个是聚合视图的事（§10.1），本类只负责"是不是我的、能不能发"。
    /// </summary>
    /// <param name="target">要交互的那一具（来自聚合视图）。</param>
    /// <param name="interactor">交互主体（元素结算时要用）。</param>
    /// <param name="result">失败原因 / 成功标记（见 <see cref="InteractRequestResult"/>），供 DEBUG 与调用方区分。</param>
    /// <returns>是否真的发起了交互。</returns>
    public bool RequestInteraction(IInteractable target, IInteractor interactor, out InteractRequestResult result)
    {
        result = InteractRequestResult.None;

        if (interactor == null) { result = InteractRequestResult.NoSubject; return false; }
        if (target is not InteractableWork work || work == null) { result = InteractRequestResult.NotMine; return false; }
        if (!ContainsWaiting(work)) { result = InteractRequestResult.NotMine; return false; }   // 不是本管理器的
        if (!work.IsAwaitingInput) { result = InteractRequestResult.NotWaiting; return false; } // 同帧失效 / 已在结算
        if (!work.RequestInteract(interactor)) { result = InteractRequestResult.Refused; return false; } // 元素不收

        RemoveFromWaitingList(work);
        result = InteractRequestResult.Dispatched;
        return true;
    }

    /// <summary>这一具是否在本帧 Waiting List 里（线性扫；清单小，且不在每帧路径上）。</summary>
    private bool ContainsWaiting(InteractableWork work)
    {
        for (int i = 0; i < waiting.Count; i++)
        {
            if (ReferenceEquals(waiting[i], work)) return true;
        }
        return false;
    }

    #endregion

    #region 集合维护（swap-remove 与线性摘除）

    /// <summary>swap-remove：把末尾元素搬到被摘位置再缩短列表，O(1) 且不产生托管分配。</summary>
    private void RemoveLiveAt(int index)
    {
        InteractableWork work = live[index];
        if (work != null &&
            work.OwnPool != null &&
            !string.IsNullOrEmpty(work.ResourceId))
        {
            liveCountById.TryGetValue(
                work.ResourceId, out int count);
            liveCountById[work.ResourceId] =
                Mathf.Max(0, count - 1);
        }

        int last = live.Count - 1;
        live[index] = live[last];
        live.RemoveAt(last);
    }

    /// <summary>
    /// 回收一个池化实例并摘除；固定交互物只退役、不复位，保持原有语义。
    /// </summary>
    private void ReleaseLiveAt(int index)
    {
        InteractableWork work = live[index];
        if (work != null &&
            work.OwnPool is PoolBase<InteractableWork> sourcePool)
        {
            work.ResetForPool();
            sourcePool.Release(work);
        }
        else if (work != null && work.OwnPool != null)
        {
            WarnForeignPool();
        }

        RemoveLiveAt(index);
    }

    /// <summary>按引用从 Waiting List 摘除（清单很小，线性扫即可，不需要额外索引）。</summary>
    private void RemoveFromWaitingList(InteractableWork work)
    {
        for (int i = waiting.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(waiting[i], work)) continue;
            waiting.RemoveAt(i);
            return;
        }
    }

    #endregion

    #region 开发期告警（同类问题只报第一次）

    private void WarnMissingInteractor()
    {
        if (warnedMissingInteractor) return;
        warnedMissingInteractor = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 未指派交互主体（实现 IInteractor 的组件）：" +
                         "可交互检测整体跳过，Waiting List 将恒为空。", this);
    }

    private void WarnMissingRegistry()
    {
        if (warnedMissingRegistry) return;
        warnedMissingRegistry = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 未指派交互物注册表资产：所有生成请求都会失败（固定交互物不受影响）。", this);
    }

    private void WarnMissingPoolManager()
    {
        if (warnedMissingPoolManager) return;
        warnedMissingPoolManager = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 未指派 PoolManager：无法把注册表里的预制体换成池，" +
                         "所有生成请求都会失败（固定交互物不受影响）。", this);
    }

    private void WarnEmptyRegistryEntry()
    {
        if (warnedEmptyRegistryEntry) return;
        warnedEmptyRegistryEntry = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 注册表里有空条目（编号为空或未配预制体）：该条已跳过。", this);
    }

    private void WarnDuplicateId(string id)
    {
        if (warnedDuplicateId) return;
        warnedDuplicateId = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 注册表里编号「{id}」出现多次：只保留第一条，" +
                         "后面的被跳过。请保证编号唯一。", this);
    }

    private void WarnUnpooledEntry(string id, string prefabName)
    {
        if (warnedUnpooledEntry) return;
        warnedUnpooledEntry = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 注册表条目「{id}」的预制体「{prefabName}」没有对应的池：" +
                         "该编号生成时会失败。检查预制体是否配在某个 InteractablePool 上、且该池已登记进 PoolManager。", this);
    }

    private void WarnUnknownId(string id)
    {
        if (warnedUnknownId) return;
        warnedUnknownId = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 生成请求的编号「{id}」没有解析出池" +
                         "（空编号 / 未配注册表 / 该条配错）：本具被丢弃。", this);
    }

    private void WarnRentFailed()
    {
        if (warnedRentFailed) return;
        warnedRentFailed = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 池取用失败（未配预制体 / 池已清空 / 池未登记），生成本具被丢弃。", this);
    }

    private void WarnForeignPool()
    {
        if (warnedForeignPool) return;
        warnedForeignPool = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 回收时发现元素的归属池不是 PoolBase<InteractableWork>：无法归还，已从集合摘除。" +
                         "请检查是否有别的池在管理 InteractableWork。", this);
    }

    private void WarnPooledAsFixed()
    {
        if (warnedPooledAsFixed) return;
        warnedPooledAsFixed = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableManager)}] 试图把池化实例注册为固定交互物：已拒绝。" +
                         "池化实例由 Launch 借出、由回收路径归还；固定交互物应是场景预置或用 RegisterFixed 纳入的对象。", this);
    }

    private void WarnBulkWithoutInteractor()
    {
        if (warnedBulkWithoutInteractor) return;
        warnedBulkWithoutInteractor = true;
        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(InteractableManager)}] 同类交互物已超过结算阈值，" +
                "但没有交互主体可接收，暂不回收以免丢失奖励。",
                this);
        }
    }

    #endregion
}
