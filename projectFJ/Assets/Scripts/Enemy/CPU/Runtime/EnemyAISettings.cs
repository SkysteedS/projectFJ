using System;
using UnityEngine;

/// <summary>
/// 一个目标在 Utility 评分中的固定基准偏好。
/// targetIndex 与 targetId 必须同时匹配，避免流场目录调整后仅凭下标把权重配到错误对象上。
/// </summary>
[Serializable]
public sealed class EnemyAITargetWeightEntry
{
    /// <summary>流场目录中的目标下标；只与 targetId 组合使用，不单独作为身份。</summary>
    [Min(0)] public int targetIndex;

    /// <summary>流场目标的稳定 id；与场景 provider 的 TryResolveTargetId 对齐。</summary>
    public string targetId;

    /// <summary>
    /// 该目标的固定基准偏好，0～1。它不是全局权重；最终贡献还要乘
    /// <see cref="EnemyAISettings.targetBaselineWeight"/>。
    /// </summary>
    [Range(0f, 1f)] public float baselineWeight = 0.5f;
}

/// <summary>
/// Utility AI 的共享数值资产。所有业务可调权重与查询尺度集中在此，便于 Play Mode 实时调参。
/// <para>
/// 决策分两阶段：先给最终 Target 评分，再在该目标的全部 Path 候选中评分。所有参与评分的分项
/// 都先归一化到 [0,1]，最终分数再除以“实际启用权重之和”，避免关闭某项权重后分数尺度变化。
/// AI 最终只向代理写一条 <see cref="EnemyAIPath"/>；速度和攻击分别由后续导航、战斗阶段决定。
/// </para>
/// </summary>
[CreateAssetMenu(fileName = "EnemyAISettings", menuName = "Enemy/AI Settings")]
public sealed class EnemyAISettings : ScriptableObject
{
    [Header("位置解析")]
    [Tooltip("位置无法直接解析到格时，向最近可移动面吸附的水平半径（米）。")]
    [Min(0.1f)] public float positionSnapRadius = 3f;

    [Header("查询刷新")]
    [Tooltip("单个单位两次正常 AI 决策之间的最短间隔（秒）。每个代理独立计时；当前目标失效可绕过它。")]
    [Min(0.05f)] public float decisionIntervalSeconds = 0.5f;

    [Tooltip("全局目标需求、路径需求与目标周围密度的共享快照刷新间隔（秒）。它与单单位决策冷却独立。")]
    [Min(0.05f)] public float crowdRefreshIntervalSeconds = 0.5f;

    [Tooltip("目标周围空间哈希计数半径（米）；先查圆，再按 XZ 精确距离过滤。")]
    [Min(0.1f)] public float targetDensityRadius = 4f;

    [Tooltip("路径成本饱和归一化参考值（流场格步）。NormalizedCost = cost / (cost + 该值)：" +
             "值越大，达到同一归一化压力所需的格步越多。不可达路径固定为 1。")]
    [Min(0.01f)] public float pathCostNormalizationReference = 100f;

    [Header("目标基准权重")]
    [Tooltip("targetIndex + targetId 必须成对匹配，并手动与流场目标目录保持同步；" +
             "未匹配项使用 defaultTargetBaselineWeight。修改流场目标后必须同步检查本列表。")]
    public EnemyAITargetWeightEntry[] targetWeights =
    {
        new EnemyAITargetWeightEntry { targetIndex = 0, targetId = "Player", baselineWeight = 1f },
        new EnemyAITargetWeightEntry { targetIndex = 1, targetId = "MachineGun1", baselineWeight = 0.55f },
        new EnemyAITargetWeightEntry { targetIndex = 2, targetId = "MachineGun2", baselineWeight = 0.55f },
        new EnemyAITargetWeightEntry { targetIndex = 3, targetId = "MachineGun3", baselineWeight = 0.55f },
        new EnemyAITargetWeightEntry { targetIndex = 4, targetId = "MachineGun4", baselineWeight = 0.55f },
    };

    [Tooltip("targetIndex + targetId 未命中目标列表时使用的固定基准偏好。")]
    [Range(0f, 1f)] public float defaultTargetBaselineWeight = 0.5f;

    [Header("目标评分权重")]
    [Tooltip("目标固定基准偏好的全局权重；与每个目标的 baselineWeight 相乘后参与评分。")]
    [Range(0f, 1f)] public float targetBaselineWeight = 1f;

    [Tooltip("目标受伤进度（1 - Health01）的权重；值越高越偏好低血量目标。")]
    [Range(0f, 1f)] public float targetHealthWeight = 0.2f;

    [Tooltip("该目标全部 Path 候选中最佳成本机会的权重，用于先比较最终目标而不是只看某条路线。")]
    [Range(0f, 1f)] public float targetPathCostWeight = 0.35f;

    [Tooltip("目标全局需求压力的权重；评分使用 1 - 需求比例，使单位向其他目标分散。")]
    [Range(0f, 1f)] public float targetGlobalDemandWeight = 0.15f;

    [Tooltip("目标周围现有单位密度的权重；评分使用 1 - 密度，降低目标附近拥挤。")]
    [Range(0f, 1f)] public float targetDensityWeight = 0.15f;

    [Tooltip("沿用当前最终目标的粘性权重，减少周期性重决策造成的目标抖动。")]
    [Range(0f, 1f)] public float targetStickinessWeight = 0.15f;

    [Tooltip("目标选择的 Gumbel-Softmax 温度。Rank = Score + Temperature × GumbelNoise，" +
             "按最大 Rank 选择；等价于按 softmax(Score / Temperature) 抽样。" +
             "越小越接近硬选最高分，越大目标分配越分散；0 = 完全硬选。")]
    [Range(0f, 0.5f)] public float targetSelectionTemperature = 0.03f;

    [Header("路径评分权重")]
    [Tooltip("Direct / EdgeIngress 基础偏好的全局权重。")]
    [Range(0f, 1f)] public float pathModeWeight = 1f;

    [Tooltip("Direct 路线的基础偏好分项；成本明显更低时仍可压过 EdgeIngress。")]
    [Range(0f, 1f)] public float directBaseWeight = 0.35f;

    [Tooltip("完整 EdgeConnected 路线的基础偏好分项；SourceReachable 使用 Direct 基准，Unreachable 为 0。")]
    [Range(0f, 1f)] public float edgeBaseWeight = 0.65f;

    [Tooltip("路径成本机会的权重；NormalizedCost 越低，成本机会越高。")]
    [Range(0f, 1f)] public float pathCostWeight = 0.6f;

    [Tooltip("上一轮同 Target + Edge 路径需求压力的权重；评分使用 1 - 需求比例以分散路线。")]
    [Range(0f, 1f)] public float pathDemandWeight = 0.2f;

    [Tooltip("沿用当前 Direct 或完整 EdgeConnected Path 的粘性权重；SourceOnly 不使用。")]
    [Range(0f, 1f)] public float pathStickinessWeight = 0.2f;

    [Tooltip("SourceReachable 沿用当前 Edge 时的粘性值；用于抑制分流时的反复换边。")]
    [Range(0f, 1f)] public float sourcePathStickinessValue = 0.2f;

    [Tooltip("Path 最终排名的均匀随机容差（PathScore）。Rank = PathScore + Random(-Jitter, +Jitter)，" +
             "随机键按 UnitId 稳定，不使用 Gumbel；0 = 关闭。")]
    [Range(0f, 0.1f)] public float pathSelectionJitter = 0.02f;

    [Tooltip("Path 稳定加权分配温度。越小越偏向最高分，越大越容易按 UnitId 稳定分散到多条可用路线。")]
    [Range(0.01f, 0.3f)] public float pathSelectionTemperature = 0.08f;

    [Tooltip("参与 Path 分流的最低原始 PathScore。低于该值的可达路线不获得分流权重；" +
             "若所有路线都低于该值，则不分流，硬选排名最高的一条作为保底。")]
    [Range(0f, 1f)] public float pathDistributionMinScore = 0.5f;

    [Tooltip("已选 Path 未达到该保持时长时，即使采样到其他路线也优先保持当前路线，避免频繁变向。")]
    [Min(0f)] public float pathMinimumHoldSeconds = 0.75f;

    [Tooltip("切换路线所需的最低 RankingScore 优势；低于该值时继续当前可用路线。")]
    [Range(0f, 0.2f)] public float pathSwitchScoreMargin = 0.02f;

    [Header("Target–Edge 交互")]
    [Tooltip("Edge 路径使用目标到对应边缘带的水平最近距离计算亲和度；越近越高。" +
             "该权重决定亲和度对 Path 评分的贡献。")]
    [Range(0f, 1f)] public float targetEdgeInteractionWeight = 1f;

    [Tooltip("Direct 路径的 Target–Edge 交互固定值。目标靠近 Edge 时 Edge 亲和可高于此值，" +
             "远离时 Edge 亲和低于此值。")]
    [Range(0f, 1f)] public float directTargetEdgeInteractionValue = 0.5f;

    [Tooltip("Target–Edge 亲和度的水平距离参考值（米）：距离 ≥ 它时 Edge 亲和为 0，" +
             "距离为 0 时为 1。目标与直连 Edge 的亲和高于 Direct 固定值时就更容易选坡道。")]
    [Min(0.01f)] public float targetEdgeInteractionReferenceDistance = 20f;

    /// <summary>
    /// 按 targetIndex 与 targetId 的完整组合查找目标基准偏好。
    /// 未命中或 targetId 为空时返回 <see cref="defaultTargetBaselineWeight"/>。
    /// </summary>
    public float ResolveTargetBaselineWeight(int targetIndex, string targetId)
    {
        if (targetWeights != null && !string.IsNullOrEmpty(targetId))
        {
            for (int i = 0; i < targetWeights.Length; i++)
            {
                EnemyAITargetWeightEntry entry = targetWeights[i];
                if (entry == null ||
                    entry.targetIndex != targetIndex ||
                    !string.Equals(entry.targetId, targetId, StringComparison.Ordinal))
                    continue;
                return Mathf.Clamp01(entry.baselineWeight);
            }
        }
        return Mathf.Clamp01(defaultTargetBaselineWeight);
    }

    private void OnValidate()
    {
        positionSnapRadius = Mathf.Max(0.1f, positionSnapRadius);
        decisionIntervalSeconds = Mathf.Max(0.05f, decisionIntervalSeconds);
        crowdRefreshIntervalSeconds = Mathf.Max(0.05f, crowdRefreshIntervalSeconds);
        targetDensityRadius = Mathf.Max(0.1f, targetDensityRadius);
        pathCostNormalizationReference =
            Mathf.Max(0.01f, pathCostNormalizationReference);
        targetBaselineWeight = Mathf.Clamp01(targetBaselineWeight);
        targetHealthWeight = Mathf.Clamp01(targetHealthWeight);
        targetPathCostWeight = Mathf.Clamp01(targetPathCostWeight);
        targetGlobalDemandWeight = Mathf.Clamp01(targetGlobalDemandWeight);
        targetDensityWeight = Mathf.Clamp01(targetDensityWeight);
        targetStickinessWeight = Mathf.Clamp01(targetStickinessWeight);
        targetSelectionTemperature =
            Mathf.Clamp(targetSelectionTemperature, 0f, 0.5f);
        pathModeWeight = Mathf.Clamp01(pathModeWeight);
        directBaseWeight = Mathf.Clamp01(directBaseWeight);
        edgeBaseWeight = Mathf.Clamp01(edgeBaseWeight);
        pathCostWeight = Mathf.Clamp01(pathCostWeight);
        pathDemandWeight = Mathf.Clamp01(pathDemandWeight);
        pathStickinessWeight = Mathf.Clamp01(pathStickinessWeight);
        sourcePathStickinessValue =
            Mathf.Clamp01(sourcePathStickinessValue);
        pathSelectionJitter = Mathf.Clamp(pathSelectionJitter, 0f, 0.1f);
        pathSelectionTemperature =
            Mathf.Clamp(pathSelectionTemperature, 0.01f, 0.3f);
        pathDistributionMinScore =
            Mathf.Clamp01(pathDistributionMinScore);
        pathMinimumHoldSeconds =
            Mathf.Max(0f, pathMinimumHoldSeconds);
        pathSwitchScoreMargin =
            Mathf.Clamp(pathSwitchScoreMargin, 0f, 0.2f);
        targetEdgeInteractionWeight = Mathf.Clamp01(targetEdgeInteractionWeight);
        directTargetEdgeInteractionValue =
            Mathf.Clamp01(directTargetEdgeInteractionValue);
        targetEdgeInteractionReferenceDistance =
            Mathf.Max(0.01f, targetEdgeInteractionReferenceDistance);
        defaultTargetBaselineWeight = Mathf.Clamp01(defaultTargetBaselineWeight);
        if (targetWeights == null) return;
        for (int i = 0; i < targetWeights.Length; i++)
        {
            EnemyAITargetWeightEntry entry = targetWeights[i];
            if (entry == null) continue;
            entry.targetIndex = Mathf.Max(0, entry.targetIndex);
            entry.baselineWeight = Mathf.Clamp01(entry.baselineWeight);
        }
    }
}
