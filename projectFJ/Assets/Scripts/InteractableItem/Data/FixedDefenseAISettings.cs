using UnityEngine;

/// <summary>固定防御设施 AI 的感知、视线与评分配置。</summary>
[CreateAssetMenu(fileName = "FixedDefenseAISettings", menuName = "FixedDefense/Fixed Defense AI Settings")]
public sealed class FixedDefenseAISettings : ScriptableObject
{
    [Header("视觉")]
    [Tooltip("从炮塔枪口到目标胸口点的最大三维距离")]
    [Min(0.1f)] public float viewDistance = 30f;

    [Tooltip("候选队列正常刷新周期（秒）；进入 Working 时立即刷新一次")]
    [Min(0f)] public float candidateRefreshInterval = 0.1f;

    [Header("视线")]
    [Tooltip("静态环境遮挡层。应排除炮塔自身层、怪物层与子弹层")]
    public LayerMask lineOfSightMask = ~((1 << 6) | (1 << 7) | (1 << 8) | (1 << 9));

    [Tooltip("射线终点向炮塔方向回退的距离，避免终点贴表面时数值误差")]
    [Min(0f)] public float lineOfSightEndMargin = 0.05f;

    [Header("评分")]
    [Tooltip("速度归一化参考值（m/s）：水平速度达到该值时速度效用为 1")]
    [Min(0.01f)] public float speedNormalizationReference = 10f;

    [Header("移动提前量")]
    [Tooltip("是否按目标速度和子弹初速预测命中点。")]
    public bool leadMovingTargets = true;

    [Tooltip("提前量迭代次数；使用当前 Muzzle 位置与预测飞行时间反复求交。")]
    [Range(1, 8)] public int leadPredictionIterations = 4;

    [Tooltip("提前量的最大预测时间，防止异常速度或极慢子弹产生离谱瞄点（秒）。")]
    [Min(0f)] public float leadPredictionMaxSeconds = 1f;

    [Tooltip("空间哈希粗筛额外扩大的半径，用于覆盖目标在预测时间内的位移（米）。")]
    [Min(0f)] public float leadQueryPadding = 2f;

    private void OnValidate()
    {
        viewDistance = Mathf.Max(0.1f, viewDistance);
        candidateRefreshInterval = Mathf.Max(0f, candidateRefreshInterval);
        lineOfSightEndMargin = Mathf.Max(0f, lineOfSightEndMargin);
        speedNormalizationReference = Mathf.Max(0.01f, speedNormalizationReference);
        leadPredictionIterations =
            Mathf.Clamp(leadPredictionIterations, 1, 8);
        leadPredictionMaxSeconds =
            Mathf.Max(0f, leadPredictionMaxSeconds);
        leadQueryPadding = Mathf.Max(0f, leadQueryPadding);
    }
}
