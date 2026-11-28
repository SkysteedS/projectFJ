using UnityEngine;

/// <summary>
/// 对象池统一接口：让 PoolManager 用同一个类型持有一切池——集合、查找、每帧调度都只经本接口，
/// 因此管理器不认识 BulletPool / EnemyPool 等任何具体池类型，池之间的差异全部由派生类承担。
///
/// 两类使用者，边界不要混：
/// - **管理器**（PoolManager）：容量契约（读快照 / 设目标 / 执行步进）、每帧时钟、启动预热、资源身份
/// - **业务**：只用 Rent / Release——它们定义在 PoolBase&lt;T&gt; 上而不在本接口，取用与归还天然强类型
///
/// 另有元素报丧入口 InstanceDestroyedOnActive：由被池化元素在自己的 OnDestroy 里经 OwnPool 调用，
/// 用来修正账目（§4.7.2），同样不是业务接口。
/// 完整设计见 [PoolDesign.md](PoolDesign.md) §3（管理器）/ §4（基类）/ §5（容量策略）。
/// </summary>
public interface IPool
{
    #region 容量契约（管理器只做"分配"，池只做"执行"）

    /// <summary>读取容量快照（现有容量 / 目标容量 / 急迫度）；管理器每帧的分配输入，不产生堆分配。</summary>
    PoolCapacityState GetCapacityState();

    /// <summary>
    /// 设定目标容量（**唯一**容量入口）：夹取到 [CountActive, 池的最大容量] 后与当前目标取 max
    /// （棘轮，只升不降）。诉求只表达"要多少"，不表达"多急"——急迫度由池按水位线自己估算。
    /// 实际创建 / 销毁由管理器每帧分配步进后经 ApplyCapacityStep 执行。
    /// </summary>
    /// <param name="target">期望达到的保有总数（在外 + 闲置）。</param>
    void SetTargetCapacity(int target);

    /// <summary>执行本帧容量步进（createCount / destroyCount）；只由 PoolManager 调用，业务侧不得调用。</summary>
    void ApplyCapacityStep(int createCount, int destroyCount);

    #endregion

    #region 管理器驱动（每帧时钟 · 启动预热 · 创建耗时）

    /// <summary>
    /// 推进本池的水位线采样时钟：由 PoolManager 每帧调用，顺序在容量分配之前
    /// （见 [PoolDesign.md](PoolDesign.md) §3.3 第 0 步 / §5.8）。跨过采样周期时池会结算出新的目标容量。
    /// </summary>
    /// <param name="deltaTime">本帧时长。</param>
    void TickWatermark(float deltaTime);

    /// <summary>
    /// 预热：**当场**创建 prewarmCount 个闲置实例，并顺便标定"单个实例的创建耗时"。
    /// 唯一允许当场创建容量的路径；只在首帧由 PoolManager 调用一次，量级是 prewarmCount 个实例
    /// （加载期可接受的一次性开销），同时给分配算法提供 ms/实例样本。
    /// 重复调用不会重复创建（容量已达目标就直接返回），也不会覆盖已有的标定值。
    /// </summary>
    void Prewarm();

    /// <summary>单个实例的**创建**耗时估计（毫秒 / 实例），由 Prewarm 实测标定；0 表示还没有样本。</summary>
    float EstimatedCreateMsPerInstance { get; }

    #endregion

    /// <summary>
    /// 本池服务的资源身份：**池化预制体的根 GameObject**，也是 PoolManager 建查找表用的键。
    /// 归一化到根，是为了让"手里拿的是组件还是预制体根"都命中同一个键——组件与它所在的
    /// GameObject 是两个不同的对象，引用比较不会互相命中，不归一化就会"表单不一 → 静默查不到"。
    /// 未配置预制体时为 null（这类池无法参与查找，管理器建表时会报错）。
    /// </summary>
    GameObject PooledPrefabRoot { get; }

    /// <summary>
    /// "借出中"（State == Active）的实例被销毁时由元素在 OnDestroy 里调用：池把 CountActive 减掉、
    /// 记录一次契约破坏并告警。元素侧经 <see cref="IPooledElement.OwnPool"/> 拿到池并调用它。
    /// 报丧发生在 Unity 真正拆除对象的时刻（帧末，可能在场景卸载或退出播放的中途），因此<b>只碰
    /// 托管字段</b>：不 Instantiate、不 Destroy、不访问 transform / gameObject / name、不抛异常。
    /// </summary>
    /// <param name="element">被销毁的元素自身（池只读其托管字段，不访问原生成员）。</param>
    void InstanceDestroyedOnActive(IPooledElement element);
}

/// <summary>
/// 对象池容量快照：IPool.GetCapacityState 的返回值，也是 PoolManager 分配本帧预算的唯一输入。
/// 只读值类型，按值返回，不产生堆分配。急迫度是**唯一的排序轴**（见 §5.11）。
/// </summary>
public readonly struct PoolCapacityState
{
    /// <summary>构造容量快照。</summary>
    /// <param name="capacity">现有保有总数（在外 + 闲置）。</param>
    /// <param name="targetCapacity">目标容量（意图）。</param>
    /// <param name="urgency">当前急迫度 (0,1]，由水位线按预测净流出与闲置量估算（§5.11）。</param>
    public PoolCapacityState(int capacity, int targetCapacity, float urgency)
    {
        Capacity = capacity;
        TargetCapacity = targetCapacity;
        Urgency = urgency;
    }

    /// <summary>现有保有总数 = 在外 + 闲置。</summary>
    public int Capacity { get; }

    /// <summary>目标容量（意图；不保证本帧达成，也不保证最终达成）。</summary>
    public int TargetCapacity { get; }

    /// <summary>当前急迫度 (0,1]：闲置撑不到预测窗口时为 1，净流出为 0 时为 0。</summary>
    public float Urgency { get; }
}
