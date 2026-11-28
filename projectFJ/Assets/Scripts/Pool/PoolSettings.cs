using UnityEngine;

/// <summary>
/// 池参数资产（ScriptableObject）：一处调参、全局生效，Play Mode 下改完立即生效（结算时实时读取）。
/// 设计见 [PoolDesign.md](PoolDesign.md) §5.12。
///
/// Inspector 摆放：
/// - 顶层只放"经常要动"的量：预热数量、采样间隔、取样次数、常备最小值、常备比例
/// - 其余（预测间隔数 x、φ、夹取倍数、目标容量上限）收在可折叠的分组里
/// - **池化预制体不在资产里**：它是 PoolBase&lt;T&gt; 上的泛型字段，靠 T 保证"预制体上必须有该元素
///   组件"（拖不进错的预制体）；放进资产只能存 GameObject，会丢掉这层编译期保证（见 §4.1）
/// </summary>
[CreateAssetMenu(fileName = "PoolSettings", menuName = "ProjectFJ/对象池/池参数")]
public class PoolSettings : ScriptableObject
{
    #region 序列化参数（Inspector）

    [Header("常用")]
    [Tooltip("预热数量：启动 Awake 时由 PoolManager 当场创建这么多闲置实例（一次性加载期开销），" +
             "并借这段创建实测出单个实例的创建耗时，供预算分配把时间换算成个数")]
    [SerializeField] private int prewarmCount = 32;

    [Tooltip("采样间隔 T（秒）：水位线每隔这么久结算一次")]
    [SerializeField] private float sampleInterval = 0.1f;

    [Tooltip("取样次数 K：回归窗口长度。越长越稳、越短越跟手；改动会重置水位线的学习窗口")]
    [SerializeField] private int windowLength = 8;

    [Tooltip("常备最小值：接住预料不到的固定尺寸阶跃（例如一个弹匣）")]
    [SerializeField] private int minReserve = 8;

    [Tooltip("常备比例：闲置量占总保有量的比例下限，接住随负载缩放的阶跃（例如尸潮）")]
    [Range(0f, 0.9f)]
    [SerializeField] private float reserveRatio = 0.25f;

    [Header("其他")]
    [Tooltip("预测细节（预测间隔数、φ、夹取倍数）：平时不用动，要调时展开")]
    [SerializeField] private PredictionTuning prediction = new PredictionTuning();

    [Tooltip("容量上限：平时不用动，要调时展开")]
    [SerializeField] private CapacityLimits limits = new CapacityLimits();

    #endregion

    #region 参数类型（Inspector 里是可折叠分组）

    /// <summary>预测相关的细节参数（Inspector 里是一组可折叠的设置）。</summary>
    [System.Serializable]
    public class PredictionTuning
    {
        [Tooltip("预测间隔数 x：预测\"x 个采样间隔之后\"的流量水平，不是下一个间隔")]
        public int horizonIntervals = 3;

        [Tooltip("借出序列的斜率外推衰减 φ_out：外部压力（射速 / 波次）有延续性，取接近 1")]
        [Range(0f, 1f)]
        public float phiOut = 0.95f;

        [Tooltip("归还序列的斜率外推衰减 φ_in：归还的斜率常是\"集中到期\"的回声，不外推，取 0")]
        [Range(0f, 1f)]
        public float phiIn = 0f;

        [Tooltip("预测夹取倍数：预测借出不得超过\"窗口内峰值 × 该倍数\"，防止趋势外推失控")]
        public float predictionCapMultiple = 3f;
    }

    /// <summary>容量上限（Inspector 里是一组可折叠的设置）。</summary>
    [System.Serializable]
    public class CapacityLimits
    {
        [Tooltip("池的最大容量：池最多会准备这么多实例（预热与水位线抬目标都不会超过它）。设成一个足够大的值即可——它是一道安全阀，正常不应触发；它不限制在外数量（业务要用多少给多少），也不限制归还后堆在池里的保有量")]
        public int maxSize = 1024;
    }

    #endregion

    #region 对外读取（全部夹取到合法范围，池侧不再重复校验）

    /// <summary>预热数量。</summary>
    public int PrewarmCount => Mathf.Max(0, prewarmCount);

    /// <summary>采样间隔 T（秒）；最小 0.01 秒。</summary>
    public float SampleInterval => Mathf.Max(0.01f, sampleInterval);

    /// <summary>回归窗口长度 K；夹取到 [2, 32]。它是缓冲区大小，改动会让水位线重建并重置学习窗口。</summary>
    public int WindowLength => Mathf.Clamp(windowLength, 2, 32);

    /// <summary>常备最小值（绝对常备闲置量）。</summary>
    public int MinReserve => Mathf.Max(0, minReserve);

    /// <summary>常备比例；夹取到 [0, 0.9]。</summary>
    public float ReserveRatio => Mathf.Clamp(reserveRatio, 0f, 0.9f);

    /// <summary>预测间隔数 x；夹取到 [1, 16]。</summary>
    public int HorizonIntervals => Mathf.Clamp(prediction.horizonIntervals, 1, 16);

    /// <summary>借出序列的斜率外推衰减 φ_out。</summary>
    public float PhiOut => Mathf.Clamp01(prediction.phiOut);

    /// <summary>归还序列的斜率外推衰减 φ_in。</summary>
    public float PhiIn => Mathf.Clamp01(prediction.phiIn);

    /// <summary>预测夹取倍数；最小 1。</summary>
    public float PredictionCapMultiple => Mathf.Max(1f, prediction.predictionCapMultiple);

    /// <summary>池的最大容量（目标容量的上限）；最小 1。正常应设得足够大、不会触发。</summary>
    public int MaxTargetCapacity => Mathf.Max(1, limits.maxSize);

    #endregion
}
