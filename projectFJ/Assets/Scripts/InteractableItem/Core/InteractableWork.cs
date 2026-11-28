using UnityEngine;

/// <summary>
/// 运动侧相位（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §5.2）：只管"位姿归谁写"，
/// 与交互相位是两条互不解释的链，唯一耦合是一条只读守卫——交互迁移要求运动侧已落定（§7.4）。
/// 最终形态（是否与交互侧拆成两条独立字段）见 §16-①，当前按本文档 §5.2 落地。
/// </summary>
public enum InteractableMotionPhase
{
    /// <summary>位姿由脚本或 PhysX 推进（飞行段 / 物理段），尚不可被交互检测选中。</summary>
    Flying = 0,

    /// <summary>已落定：位姿交给 kinematic 静止态，可被交互检测选中（该状态下位姿不再自行变化）。</summary>
    Rested = 1,
}

/// <summary>
/// 交互相位（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §5.3）：两条交互路径的差别只是
/// "有没有 Waiting 这一跳"——立即型 `Unready → Ready → Working → Consumed`，
/// 按键型 `Unready → Ready → Waiting → Working → Consumed`。
///
/// **不使用 `Idle` 命名**：项目里 `PooledState.Idle`（池内闲置）与 `BulletPhase.Idle`（未发射）的语义
/// 都是"不工作"，与本链的待命态相反，同名会让人每次都要停下来想一遍。
/// </summary>
public enum InteractablePhase
{
    /// <summary>
    /// 未就绪：**默认相位，不可交互**（飞行中 / 尚未落定 / 尚未启用 / 可恢复停用）。
    /// 完成就绪条件后转 `Ready`；固定防御设施耐久归零时也可从 `Working` 回到这里等待恢复（§5.3）。
    /// </summary>
    Unready = 0,

    /// <summary>待命：已落定、可被检测选中（不等于"已可交互"——还要过距离与射线，见 §7）。</summary>
    Ready = 1,

    /// <summary>已被检测选中、等待玩家按键。高亮与 UI 提示挂在本相位的 Enter / Exit 上（唯一挂点）。</summary>
    Waiting = 2,

    /// <summary>正在结算（可能跨若干帧的表现）。**不是终态**——终态是 `Consumed`（§16-② 已定案）。</summary>
    Working = 3,

    /// <summary>终态：等待管理器复位并归还池（管理器每帧**第 3 步**回收，见 §6.1）。</summary>
    Consumed = 4,
}

/// <summary>
/// 一次生成请求（管理器 → 交互物）：带"生成哪种、补多少、在哪、朝哪、以什么速度出去"。
/// 与 `ShotRequest` 同构——**只带编号，不带池也不带预制体**：一个池一个预制体 = 一种交互物，
/// 编号 → 池的换算在管理器里（注册表 + PoolManager，见 [InteractableDesign.md](../Docs/InteractableDesign.md) §13.1）。
/// 只读值类型，按只读引用传递，无堆分配。
/// </summary>
public readonly struct InteractableSpawnRequest
{
    /// <summary>交互物编号：在 `InteractableRegistry` 里配好，管理器启动时已换成池（§13.1）。</summary>
    public readonly string Id;

    /// <summary>
    /// 补充数量：血量按点、弹药按发（浮点，投递方按发四舍五入）。
    /// **由生成方决定、随请求带进来**——交互物自己不配数量（同一编号在掉落 / 奖励两种场合可以给不同的量）。
    /// </summary>
    public readonly float Amount;

    /// <summary>出生点（世界坐标）。</summary>
    public readonly Vector3 Origin;

    /// <summary>初始朝向（世界旋转）。</summary>
    public readonly Quaternion Rotation;

    /// <summary>初始速度（世界向量，m/s）：爆出的方向与力度由生成方决定。</summary>
    public readonly Vector3 InitialVelocity;

    /// <summary>
    /// 飞行段的重力（世界向量，m/s²）：发射器默认填 `Physics.gravity`。
    /// 物理段用的是 `Physics.gravity`，所以这个值**与它不一致时，交接给刚体那一帧速度会有一次跳变**，
    /// 交互物会开发期告警一次——参数化只为调试弧线。
    /// </summary>
    public readonly Vector3 Gravity;

    public InteractableSpawnRequest(string id, float amount, Vector3 origin, Quaternion rotation,
                                    Vector3 initialVelocity, Vector3 gravity)
    {
        Id = id;
        Amount = amount;
        Origin = origin;
        Rotation = rotation;
        InitialVelocity = initialVelocity;
        Gravity = gravity;
    }
}

/// <summary>
/// 交互物元素**基类**：被 `InteractablePool` 池化的元素，同时实现 [IPooledElement](../../Pool/IPooledElement.cs)
/// 与 [IInteractable](IInteractable.cs) 两个契约。与 `BulletWork` 同构：本类只提供"工具"与"空壳"，
/// **不含调度、不含策略**——调度由 [InteractableManager](InteractableManager.cs) 每帧统一调用一次 `Tick`，
/// 两条状态链的迁移与行为由子类自己写（通用检测是例外，见下）。
///
/// 三条互不解释的状态链（§5.1），同一具身上共存：
/// - 运动侧 <see cref="MotionPhase"/>：`Flying` / `Rested`
/// - 交互侧 <see cref="Phase"/>：`Unready` / `Ready` / `Waiting` / `Working` / `Consumed`
/// - 池状态 <see cref="State"/>：由池写入、本类只存（与上面两条无关）
///
/// 位姿唯一写入者（§5.2）：任一时刻只有一个写入者（脚本或 PhysX 二选一），由子类的运动链自行保证。
///
/// 本类不做：不碰池、不自行归池、不实现 `Update`、不认识玩家状态机与输入。
/// **可交互检测（§7）已在本类实现**（距离 + 射线，见 `TickDetection`）；
/// 位姿推进与物理段落（§9）仍由子类写。
/// </summary>
public class InteractableWork : MonoBehaviour, IPooledElement, IInteractable
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    protected bool enableLogs = false;

    #region 池契约（宿主缓存 / OwnPool / State / 报丧）

    private Transform cachedTransform;    // 宿主 Transform 缓存（创建后写入，销毁前一直有效）
    private GameObject cachedGameObject;  // 宿主 GameObject 缓存（同上）

    /// <summary>自缓存的宿主 Transform；在 CacheHostReferences 之后有效（也是 IInteractable 的读取面成员）。</summary>
    public Transform CachedTransform => cachedTransform;

    /// <summary>自缓存的宿主 GameObject；在 CacheHostReferences 之后有效。</summary>
    public GameObject CachedGameObject => cachedGameObject;

    /// <summary>
    /// 所属池（"发牌的池"，不是借用方）：创建时由池写入一次，池的唯一销毁出口会置回 null 表示脱钩。
    /// 只由池写入，业务不得修改。管理器归还时经它反查具体的 `InteractablePool`（见 §9.5）。
    /// </summary>
    public IPool OwnPool { get; set; }

    /// <summary>借用状态：借出时由池置 Active、归还后置 Idle。只由池写入，业务不得修改。</summary>
    public PooledState State { get; set; }

    /// <summary>缓存宿主引用：由池在实例创建后调用，重复调用无副作用。</summary>
    public void CacheHostReferences()
    {
        cachedTransform = transform;
        cachedGameObject = gameObject;
    }

    /// <summary>
    /// Unity 的销毁消息：把销毁这件事转告给池（校验与限制都在 `IPooledElement.DestroyClaim` 的默认实现里）。
    /// 必须转成接口类型调用（默认接口成员不是实现类的成员）；只做一次托管方法调用，不碰任何原生成员。
    /// 退出播放 / 应用退出时直接跳过：那一刻全场一起拆除，报丧没有意义（见 PoolDesign.md §4.7）。
    /// </summary>
    private void OnDestroy()
    {
        if (!Application.isPlaying) return;
        ((IPooledElement)this).DestroyClaim();
    }

    #endregion

    #region 本条数据（Init 写入，子类经访问器读）

    private InteractableSpawnRequest spawn;   // 本条生成请求（Init 时存成变量）

    /// <summary>本条生成请求（Init 写入）；子类做飞行段推进时从这里取起点与初速。</summary>
    protected InteractableSpawnRequest Spawn => spawn;

    /// <summary>
    /// 本具的资源编号 = **出生请求里的编号**（`Launch` → `Init` 赋值，**不在 Inspector 配**）。
    /// 它同时是交互物注册表里的 id，所以结算时直接拿去查"补什么资源"即可，不存在两份编号对不齐的问题。
    /// 固定交互物没有出生请求，编号由那一类自己解决（当前为空）。
    /// </summary>
    public string ResourceId => spawn.Id;

    /// <summary>
    /// 本具的补充数量 = **出生请求里的数量**（`Launch` → `Init` 赋值，**不在 Inspector 配**）。
    /// 由生成方决定：同一编号在"掉落"与"波次奖励"两种场合可以给不同的量。
    /// 固定交互物没有出生请求，数量由那一类自己解决（当前为 0）。
    /// </summary>
    public float ResourceAmount => spawn.Amount;

    /// <summary>
    /// 出生点（世界坐标，只读）。**规划中**：当前没有调用者——子类要起点直接读 `Spawn.Origin` 即可，
    /// 留着这一层只是为了将来"只给子类起点、不给整个请求"时再收窄。
    /// </summary>
    public Vector3 Origin => spawn.Origin;

    /// <summary>初始速度（世界向量 m/s，只读）。</summary>
    public Vector3 InitialVelocity => spawn.InitialVelocity;

    #endregion

    #region 运动侧相位（Flying / Rested）

    /// <summary>
    /// 当前运动侧相位（只能经 <see cref="MarkFlying"/> / <see cref="MarkRested"/> 改写）。
    /// 子类的位姿推进与物理段落据此分派；也是交互侧迁移那条只读守卫的输入（§7.4）。
    /// </summary>
    public InteractableMotionPhase MotionPhase { get; private set; } = InteractableMotionPhase.Rested;

    /// <summary>
    /// 进入 `Flying`（出生时调用）并触发 <see cref="EnterFlying"/>。**幂等**：已在 `Flying` 就直接返回。
    ///
    /// 为什么必须幂等：`EnterFlying` 里是一次性副作用（复位脚本段速度、关碰撞体、切 kinematic）。
    /// 重复触发会把**已经交给物理的状态又改回去**（比如一具正在滚的东西被"重新出生"：速度清零、碰撞体关掉、
    /// 然后悬在空中），而且会把调用方"多走了一次迁移"的逻辑错误掩盖成"行为怪怪的"。
    ///
    /// 因此**"重新起飞"（例如落定后被爆炸掀飞）不能靠重复调本方法** —— 那是"再来一次起点"，
    /// 要另开显式入口（例如 `Relaunch(in request)`）表达，别复用出生这条路径。
    /// </summary>
    protected void MarkFlying()
    {
        if (MotionPhase == InteractableMotionPhase.Flying) return;
        MotionPhase = InteractableMotionPhase.Flying;
        EnterFlying();
    }

    /// <summary>进入 `Rested`（落定）并触发 <see cref="EnterRested"/>。幂等：已在 `Rested` 就直接返回。</summary>
    protected void MarkRested()
    {
        if (MotionPhase == InteractableMotionPhase.Rested) return;
        MotionPhase = InteractableMotionPhase.Rested;
        EnterRested();
    }

    /// <summary>进入 `Flying` 时的回调（空壳）：物理段落落地时在这里复位速度、打开脚本段等。</summary>
    protected virtual void EnterFlying() { }

    /// <summary>
    /// 进入 `Rested` 时的回调（空壳）。**当前没有子类使用它**：`FlyingInteractableWork` 是在自己的
    /// `EnterRest` 里就地清速度、转 kinematic，最后才 `MarkRested`（§9.4）。留作扩展缝。
    /// </summary>
    protected virtual void EnterRested() { }

    #endregion

    #region 交互相位（Unready / Ready / Waiting / Working / Consumed）

    /// <summary>当前交互相位（只能经 `Mark*` 改写）。管理器据此决定是否写入 Waiting List、是否回收（§6.1）。</summary>
    public InteractablePhase Phase { get; private set; } = InteractablePhase.Unready;

    /// <summary>
    /// 本帧是否仍在等待玩家按键（= 处于 `Waiting`）。Waiting List 的读方在真正使用目标之前用它做二次确认，
    /// 防的是"同一帧内目标已被结算或已归还池"（§8）。
    /// </summary>
    public bool IsAwaitingInput => Phase == InteractablePhase.Waiting;

    /// <summary>
    /// 进 `Ready`（待命，可被检测）：**落定完成**时调用（`Unready → Ready`），
    /// 以及失去焦点时回退（`Waiting → Ready`，会先收掉高亮）。**幂等**：已在 `Ready` 就直接返回
    /// （`ExitWaiting` 是一次性副作用，重复触发会重复收高亮）。
    /// </summary>
    protected void MarkReady()
    {
        if (Phase == InteractablePhase.Ready) return;
        if (Phase == InteractablePhase.Waiting) ExitWaiting();
        Phase = InteractablePhase.Ready;
    }

    /// <summary>
    /// 进入不可交互的 `Unready`（幂等）。用于固定交互物的可恢复停用，例如防御设施耐久归零：
    /// `Working → Unready`，之后由业务自行满足条件并调用 <see cref="MarkReady"/>。
    /// 离开 `Waiting` 时会先收掉高亮；其他相位不触发额外回调。
    /// </summary>
    protected void MarkUnready()
    {
        if (Phase == InteractablePhase.Unready) return;
        if (Phase == InteractablePhase.Waiting) ExitWaiting();
        Phase = InteractablePhase.Unready;
    }

    /// <summary>进 `Waiting`（按键型路径的中间节点）并触发 <see cref="EnterWaiting"/>。幂等。</summary>
    protected void MarkWaiting()
    {
        if (Phase == InteractablePhase.Waiting) return;
        Phase = InteractablePhase.Waiting;
        EnterWaiting();
    }

    /// <summary>
    /// 进 `Working`（开始结算）并触发 <see cref="EnterWorking"/>。幂等，且**已在终态时直接返回**：
    /// 这是"同一帧被两个消费者各结算一次"的守卫（§8）。
    /// </summary>
    protected void MarkWorking()
    {
        if (Phase == InteractablePhase.Working || Phase == InteractablePhase.Consumed) return;
        if (Phase == InteractablePhase.Waiting) ExitWaiting();   // 离开 Waiting 必须收高亮
        Phase = InteractablePhase.Working;
        EnterWorking();
    }

    /// <summary>
    /// 进终态 `Consumed`：管理器在**本帧第 3 步**复位并归还池（§6.1）。幂等（与 `MarkDeath` 同一规矩）。
    /// `Working` 是结算相位、**不是终态**（§16-② 已定案），管理器只认 `Consumed`。
    /// </summary>
    protected void MarkConsumed()
    {
        if (Phase == InteractablePhase.Consumed) return;
        if (Phase == InteractablePhase.Waiting) ExitWaiting();
        Phase = InteractablePhase.Consumed;
    }

    /// <summary>进入 `Waiting` 时的回调（空壳）：高亮 / UI 提示的唯一挂点（§5.3）。</summary>
    protected virtual void EnterWaiting() { }

    /// <summary>离开 `Waiting` 时的回调（空壳）：收高亮 / 收提示。归池与结算路径都会经过它。</summary>
    protected virtual void ExitWaiting() { }

    /// <summary>进入 `Working` 时的回调（空壳）：结算表现（投递、播动画、飞向玩家）在这里起头。</summary>
    protected virtual void EnterWorking() { }

    #endregion

    #region 初始化流程（唯一的非虚流程；管理器在 Rent 之后调用）

    /// <summary>
    /// Unity 生命周期：缓存宿主引用并进入"池内静止态"（与 `GrenadeBulletWork.Awake` 同一形态）。
    /// 注意基类没有写 `Awake`，本类是唯一入口——子类若也写 `Awake` 必须自行调用
    /// <see cref="CacheHostReferences"/>（Unity 只调用派生类声明的那个同名方法）。
    /// </summary>
    private void Awake()
    {
        CacheHostReferences();   // 兜底：非池化摆放（直接拖进场景）时也能保证缓存有效
        EnterParkedState();
    }

    /// <summary>
    /// 初始化本具：写入生成请求 → 摆好位姿 → 清交互侧状态 → <see cref="MarkFlying"/>。
    /// 与 `BulletWork.Init` 同构：这是管理器在 `Rent` 之后调用的固定入口，子类不复写它，
    /// 本条特有的初始化写在 <see cref="EnterFlying"/> 里。
    /// </summary>
    public void Init(in InteractableSpawnRequest request)
    {
        spawn = request;
        Phase = InteractablePhase.Unready;                     // 直接写：出生不触发任何交互相位回调
        CachedTransform.SetPositionAndRotation(request.Origin, request.Rotation);
        MarkFlying();                                          // 进 Flying（并触发 EnterFlying）
    }

    /// <summary>
    /// 池内静止态：两条链都回到初始值，且**不触发任何相位回调**（停电不是相位迁移）。
    /// 由 <see cref="Awake"/> 与 <see cref="ResetForPool"/> 复用。
    /// `protected`：子类自带 `Awake` 时（基类的不会被 Unity 调用）需要它把两条链摆回初始值。
    /// </summary>
    protected void EnterParkedState()
    {
        MotionPhase = InteractableMotionPhase.Rested;
        Phase = InteractablePhase.Unready;
        spawn = default;
    }

    #endregion

    #region 可交互检测（配置 + 实现，见 §7）

    [Header("可交互检测")]
    [Tooltip("交互半径（m）：以主体的 DetectionCenter 为球心，本具到它的三维距离超过它就不可交互（§7.2）。" +
             "注意半径不含垂直分量豁免——躺在地上的物品到角色胶囊中段天然带约 0.9m 的垂直距离，按这个口径标定")]
    [SerializeField] private float interactRadius = 2f;

    [Tooltip("射线豁免层：射线**除了**这些层之外，命中任何东西都视为被遮挡（§7.3）。" +
             "至少要把交互物自己那一层放进来，否则堆在一起的物品会互相遮挡；玩家层也建议放进来")]
    [SerializeField] private LayerMask rayExcludeLayers;

    [Tooltip("射线终点余量（m）：射程 = 两点距离 − 本具碰撞体半径 − 它。\n" +
             "必须刨掉本具碰撞体半径，否则射程末端会落进自己的碰撞体里、被判成「被自己遮挡」")]
    [SerializeField] private float rayEndMargin = 0.05f;

    [Tooltip("开：射线被遮挡时打印一次阻挡物（换了阻挡物才再打一次）。验证期开着，压测时关")]
    [SerializeField] private bool logDetectionDebug = true;

    Collider selfCollider;      // 本具碰撞体（算射线终点用；首次检测时惰性取一次）
    float selfRayRadius = -1f;  // 本具碰撞体的等效半径（< 0 = 还没算过）
    Collider lastBlocker;       // 上一次的阻挡物（调试日志只在换阻挡物时打一次）

    /// <summary>
    /// 可交互检测：在 **`Ready` 与 `Waiting` 两个相位**做（未就绪 / 已在结算都不参与）——
    /// `Waiting` 也要检测，是为了"失去条件就退回 `Ready`"（§5.3）；先算距离再发射线（§7.1 的顺序）。
    /// - 距离不过：直接判定为不可交互，不发射线
    /// - 距离过了：从**主体基准点**射向本具（这个方向的好处是主体自己的碰撞体在射线起点内部、不会被报告），
    ///   射程 = 两点距离 − **本具碰撞体半径** − `rayEndMargin`。刨掉自己的半径是关键：否则射程末端会落进
    ///   自己的碰撞体里，射线命中的就是自己，永远判成"被遮挡"；
    ///   掩码取 `~rayExcludeLayers`，除豁免层外命中即视为被遮挡
    ///
    /// 相位迁移只经 <see cref="OnDetectionConfirmed"/> 与 <see cref="OnDetectionLost"/> 这两个缝，
    /// 于是"可交互之后走哪条路"由子类决定（§5.3），而检测口径全场只有这一份。
    /// </summary>
    protected virtual void TickDetection(float deltaTime, IInteractor interactor)
    {
        // `Ready`：找可交互目标；`Waiting`：继续盯着，条件不再满足就回退（两个缝都在下面）
        if (Phase != InteractablePhase.Ready && Phase != InteractablePhase.Waiting) return;
        if (interactor == null) return;                 // 装配缺失：管理器已告警一次

        Vector3 center = interactor.DetectionCenter;
        Vector3 toSubject = center - CachedTransform.position;
        float distance = toSubject.magnitude;

        if (distance <= 0f || distance > interactRadius)
        {
            OnDetectionLost(interactor);
            return;
        }

        Vector3 direction = -toSubject / distance;                      // 主体 → 本具
        float rayDistance = Mathf.Max(0f, distance - SelfRayRadius() - rayEndMargin);
        int mask = ~rayExcludeLayers.value;                             // 除豁免层外，命中任何东西都算遮挡

        // TODO(§16-⑧ 每帧射线预算)：现在是"距离通过就发一条"，脚边堆 K 具就是 K 条/帧。
        // 量级参考：一次射线约 2~5µs，几十条无感、上百条开始显眼（详见 §16-⑧）。
        // 需要时按距离取最近若干条封顶，其余候选沿用上一帧结论。
        // TODO(§16-⑥ Waiting 迟滞)：元素侧还没有进/出半径，站在边界上会每帧 `Ready ↔ Waiting` 抖
        // （高亮会闪）；聚合器的 N 帧逻辑只保护 UI 列表，管不到元素自己的状态。
        if (Physics.Raycast(center, direction, out RaycastHit blockHit, rayDistance, mask, QueryTriggerInteraction.Ignore))
        {
            LogBlockedBy(blockHit);
            OnDetectionLost(interactor);
            return;
        }

        lastBlocker = null;
        OnDetectionConfirmed(interactor);
    }

    /// <summary>
    /// 本具碰撞体的等效半径（射线终点要停在它之外）：取世界包围盒的最大半长，
    /// 对球 / 胶囊 / 盒都是"从原点到表面"的保守值。首次用到时算一次并缓存。
    /// </summary>
    float SelfRayRadius()
    {
        if (selfRayRadius >= 0f) return selfRayRadius;

        if (selfCollider == null) selfCollider = GetComponent<Collider>();
        if (selfCollider == null)
        {
            selfRayRadius = 0f;
            return 0f;
        }

        Vector3 extents = selfCollider.bounds.extents;
        selfRayRadius = Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z));
        return selfRayRadius;
    }

    /// <summary>
    /// 调试：射线被谁挡住。同一阻挡物只打一次（换了才再打），所以稳态下不会刷屏。
    /// 这一条是"走近了却不可交互"这类问题最快的定位手段。
    /// </summary>
    void LogBlockedBy(in RaycastHit blockHit)
    {
        if (!logDetectionDebug) return;
        if (blockHit.collider == null || blockHit.collider == lastBlocker) return;

        lastBlocker = blockHit.collider;
        int layer = blockHit.collider.gameObject.layer;
        string layerName = LayerMask.LayerToName(layer);

        if (enableLogs) Debug.Log($"[{nameof(InteractableWork)}]「{name}」射线被遮挡：{blockHit.collider.name}" +
                  $"（层 {(string.IsNullOrEmpty(layerName) ? layer.ToString() : layerName)}，" +
                  $"距主体 {blockHit.distance:F2}m）→ 本帧判定为不可交互。", this);
    }

    #endregion

    #region 每帧入口（由管理器对全部在外实例调用一次，见 §6.1）

    /// <summary>
    /// 每帧入口：由 <see cref="InteractableManager"/> 对存活集合的每一具调用一次。
    /// **基类不写任何分派**（与 `BulletWork.Tick` 同一规矩）——本具这一帧该推进位姿、该做检测，还是都该跳过，
    /// 由子类自己按相位决定（想用下面两个惯例名就在重写里分派过去，也可以完全不用它们）。
    /// 相位迁移在本帧内发生时不重入：迁移结果下一帧才被观察到（与子弹同一约定）。
    /// </summary>
    /// <param name="deltaTime">本帧时长（也用于迟滞计时等）。</param>
    /// <param name="interactor">
    /// 交互主体；距离基准点取它的 <see cref="IInteractor.DetectionCenter"/>（§7.2）。
    /// **可能为 null**（装配缺失时管理器只告警一次）：位姿推进不依赖它，检测前需要判空。
    /// </param>
    public virtual void Tick(float deltaTime, IInteractor interactor) { }

    /// <summary>
    /// 惯例名：位姿推进（空壳）。飞行段用 `BulletWork.MoveByGravity` + `Sweep` 的口径写（§9.1）；
    /// 物理段由 PhysX 自己推进，所以子类在物理段必须直接返回——位姿任一时刻只有一个写入者（§5.2）。
    /// </summary>
    protected virtual void TickMotion(float deltaTime) { }

    #endregion

    #region 检测结果落点（两条路径的分叉缝，见 §5.3）

    /// <summary>
    /// 检测确认"这一具此刻可被交互"时的落点：**两种交互物的差别就在这里**——
    /// 默认走按键型（进 `Waiting` 等玩家按键）；立即型子类重写本方法直接进结算
    /// （`MarkWorking()` 或直接 `MarkConsumed()`）。
    /// 因为差别落在相位图的这一跳上，所以不需要 `InteractTriggerMode` 之类的模式字段。
    /// </summary>
    protected virtual void OnDetectionConfirmed(IInteractor interactor) => MarkWaiting();

    /// <summary>
    /// 检测确认"不再可被交互"时的落点（离开范围 / 被遮挡 / 不再满足守卫）。
    /// 默认只在 `Waiting` 时回 `Ready`（收高亮）；`Ready` 与结算中调用它都是空操作。
    /// </summary>
    protected virtual void OnDetectionLost(IInteractor interactor)
    {
        if (Phase == InteractablePhase.Waiting) MarkReady();
    }

    #endregion

    #region 主动交互入口（由管理器裁决后转发，§6.1 第 3 步 / §10）

    /// <summary>
    /// 玩家侧主动交互（按键型路径的"按键"那一跳）。由管理器在裁决出目标后转发，元素自己决定是否迁移。
    /// 空壳：返回是否接受本次交互；实现时按键型应走 `MarkWorking()` 并返回 true。
    /// **输入裁决不在元素**："按键能不能生效"由角色状态机的边决定（§10）。
    /// </summary>
    public virtual bool RequestInteract(IInteractor interactor) => false;

    /// <summary>
    /// 管理器批量结算入口：该实例的资源已经由管理器按类型汇总投递，
    /// 这里只把交互相位推进到终态，避免再走正常的单体重叠检测结算。
    /// </summary>
    public void ConsumeForBulkCollection()
    {
        MarkConsumed();
    }

    #endregion

    #region 归还复位（由管理器在归还池之前调用）

    /// <summary>
    /// 归还前的复位：本链（运动侧 + 交互侧）回到初始值，再交回池。
    /// - 与 `BulletWork.ResetForPool` 的分工相同：**复位是业务的事，池不参与**（PoolDesign.md §4.5）
    /// - 必须在这里补一次 <see cref="ExitWaiting"/>：归池可能发生在 `Waiting` 中（被别的消费者拿走、
    ///   或池的收缩路径命中），漏掉就会让高亮留在场上
    /// - 物理侧复位（`isKinematic` / `useGravity` / 速度 / 角速度 / 碰撞体关闭）随物理段落落地时补进来（§9.5）
    /// </summary>
    public virtual void ResetForPool()
    {
        if (Phase == InteractablePhase.Waiting) ExitWaiting();
        EnterParkedState();
    }

    #endregion
}
