/// <summary>
/// 池的调试快照：一次取全部观测值，供日志、调试面板与验收使用（见
/// [PoolDesign.md](PoolDesign.md) §11.4）。只读值类型、按值返回，不产生堆分配。
///
/// 三类观测：
/// - **当前值**：负载（在外数）、闲置、保有量、目标、急迫度——看"池现在什么状态"
/// - **累计值**：借出、强制实例化、创建、销毁、三类契约破坏、撞最大容量——看"池经历了什么"
/// - **高水位**：在外数峰值、保有量峰值、单次步进创建量的峰值——看"最坏情况到过哪"
///
/// 由它们派生的两个比率是日常最该盯的：
/// - <see cref="ReuseRate"/>：1 − 创建总数 / 借出总数。接近 1 说明池化真的在复用
/// - <see cref="MissRate"/>：强制实例化 / 借出总数。它就是"欠配率"——池没备够货、只能当场 new 的比例
/// </summary>
public readonly struct PoolStats
{
    /// <summary>构造快照。参数较多，调用点用命名参数写（见 PoolBase.GetStats）。</summary>
    public PoolStats(
        PoolRuntimeState state,
        int countActive,
        int countInactive,
        int capacity,
        int targetCapacity,
        float urgency,
        int countRents,
        int countUnbudgetedCreates,
        int countCreated,
        int countDestroyed,
        int countExternalDestroys,
        int countDiscardedInstances,
        int countInvalidReleases,
        int countCapacityCapHits,
        int peakActive,
        int peakCapacity,
        int peakStepCreates,
        float netOutflow,
        float predictedOut,
        float createMsPerInstance,
        int createCostSamples)
    {
        State = state;
        CountActive = countActive;
        CountInactive = countInactive;
        Capacity = capacity;
        TargetCapacity = targetCapacity;
        Urgency = urgency;
        CountRents = countRents;
        CountUnbudgetedCreates = countUnbudgetedCreates;
        CountCreated = countCreated;
        CountDestroyed = countDestroyed;
        CountExternalDestroys = countExternalDestroys;
        CountDiscardedInstances = countDiscardedInstances;
        CountInvalidReleases = countInvalidReleases;
        CountCapacityCapHits = countCapacityCapHits;
        PeakActive = peakActive;
        PeakCapacity = peakCapacity;
        PeakStepCreates = peakStepCreates;
        NetOutflow = netOutflow;
        PredictedOut = predictedOut;
        CreateMsPerInstance = createMsPerInstance;
        CreateCostSamples = createCostSamples;
    }

    #region 当前值

    /// <summary>池状态：Active 正常服务，Cleared 已清池。</summary>
    public PoolRuntimeState State { get; }

    /// <summary>在外实例数（池负载量）：已借出、尚未归还。</summary>
    public int CountActive { get; }

    /// <summary>闲置实例数：池里待命、可立即取用。</summary>
    public int CountInactive { get; }

    /// <summary>保有量 = 在外 + 闲置：池当前实际持有的实例总数。</summary>
    public int Capacity { get; }

    /// <summary>目标容量（意图）：池希望达到的保有量。</summary>
    public int TargetCapacity { get; }

    /// <summary>当前急迫度 (0,1]：水位线按预测净流出与闲置量估算。</summary>
    public float Urgency { get; }

    #endregion

    #region 累计值

    /// <summary>借出总次数（分母）。</summary>
    public int CountRents { get; }

    /// <summary>强制实例化次数：借出时池内无闲置、只能当场 new 的次数（欠配信号）。</summary>
    public int CountUnbudgetedCreates { get; }

    /// <summary>累计创建实例数（预创建 + 强制实例化）。</summary>
    public int CountCreated { get; }

    /// <summary>累计销毁实例数（收缩 + 清池 + 取用剔除 + 清池后归还）。</summary>
    public int CountDestroyed { get; }

    /// <summary>契约破坏：在外实例被销毁（元素报丧）的累计次数。</summary>
    public int CountExternalDestroys { get; }

    /// <summary>契约破坏：取用 / 收缩时剔除无效引用的累计次数。</summary>
    public int CountDiscardedInstances { get; }

    /// <summary>契约破坏：违规归还（重复归还 / 跨池归还 / 归还未取出）的累计次数。</summary>
    public int CountInvalidReleases { get; }

    /// <summary>目标被"池的最大容量"夹住的累计次数。不为 0 说明目标诉求或负载超出预期。</summary>
    public int CountCapacityCapHits { get; }

    #endregion

    #region 高水位

    /// <summary>在外数峰值（负载高水位）。</summary>
    public int PeakActive { get; }

    /// <summary>保有量峰值（内存高水位）。</summary>
    public int PeakCapacity { get; }

    /// <summary>单次容量步进里创建过的最大数量（帧尖峰探针）。</summary>
    public int PeakStepCreates { get; }

    #endregion

    #region 水位线与创建标定

    /// <summary>水位线最近一次结算出的预测净流出（次 / 采样间隔）。</summary>
    public float NetOutflow { get; }

    /// <summary>水位线最近一次结算出的预测借出水平（次 / 采样间隔）。</summary>
    public float PredictedOut { get; }

    /// <summary>单个实例的创建耗时估计（毫秒 / 实例），由首帧预热实测标定；0 表示还没有样本。</summary>
    public float CreateMsPerInstance { get; }

    /// <summary>创建耗时标定的有效样本数（不含被丢弃的首具）；0 表示没有测过。</summary>
    public int CreateCostSamples { get; }

    #endregion

    #region 派生比率

    /// <summary>复用率 = 1 − 创建总数 / 借出总数。接近 1 说明全程在复用，接近 0 说明每次借出都在新建。</summary>
    public float ReuseRate => CountRents <= 0 ? 0f : 1f - (float)CountCreated / CountRents;

    /// <summary>欠配率 = 强制实例化 / 借出总数。越高说明池越经常没备够货。</summary>
    public float MissRate => CountRents <= 0 ? 0f : (float)CountUnbudgetedCreates / CountRents;

    #endregion

    #region 输出

    /// <summary>格式化成多行文本，供 Console 输出。</summary>
    public override string ToString()
    {
        return
            $"状态={State}  负载(在外)={CountActive}  闲置={CountInactive}  保有={Capacity}  目标={TargetCapacity}  " +
            $"峰值(在外/保有)={PeakActive}/{PeakCapacity}  急迫度={Urgency:F2}\n" +
            $"借出={CountRents}  强制实例化={CountUnbudgetedCreates}（欠配率 {MissRate:P2}）  " +
            $"创建={CountCreated}  销毁={CountDestroyed}  复用率={ReuseRate:P2}\n" +
            $"契约破坏：报丧={CountExternalDestroys}  取用剔除={CountDiscardedInstances}  违规归还={CountInvalidReleases}  " +
            $"撞最大容量={CountCapacityCapHits}  单次步进创建峰值={PeakStepCreates}\n" +
            $"水位线：预测净流出={NetOutflow:F2}  预测借出={PredictedOut:F2}\n" +
            $"创建标定：{CreateMsPerInstance:F4} ms/实例（样本 {CreateCostSamples}）";
    }

    #endregion
}
