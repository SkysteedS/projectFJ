using UnityEngine;

/// <summary>
/// 导航后处理参数。每帧流场消费和速度后处理读取本资产；避障求解独立按时间片执行，
/// 不得因为本资产中的避障参数存在就退化为全员每帧求解。
/// </summary>
[CreateAssetMenu(
    fileName = "EnemyNavigationSettings",
    menuName = "Enemy/Navigation Settings")]
public sealed class EnemyNavigationSettings : ScriptableObject
{
    #region 每帧导航

    [Header("每帧流场消费与速度")]
    [Tooltip("导航期望速度上限（米 / 秒）。")]
    [Min(0f)] public float maxSpeed = 2f;

    [Tooltip("速度大小上升时的最大加速度（米 / 秒²）。")]
    [Min(0.01f)] public float acceleration = 8f;

    [Tooltip("速度大小下降时的最大减速度（米 / 秒²）。")]
    [Min(0.01f)] public float deceleration = 12f;

    [Tooltip("速度方向变化时使用的最大速度向量变化率（米 / 秒²）；与代理 yaw 平滑配合。")]
    [Min(0.01f)] public float velocityDirectionAcceleration = 10f;

    [Tooltip("导航层写入代理的每单位最大转向速度（度 / 秒）。")]
    [Min(0.01f)] public float turnSpeedDegreesPerSecond = 360f;

    [Tooltip("当前位置解析失败时，向最近同体型可移动面吸附的最大半径（米）。")]
    [Min(0.01f)] public float positionSnapRadius = 1.5f;

    [Tooltip("水平速度低于该值后归零，避免极慢滑动与方向抖动（米 / 秒）。")]
    [Min(0f)] public float velocityEpsilon = 0.01f;

    [Tooltip("垂直速度变化使用的最大加速度（米 / 秒²）。")]
    [Min(0.01f)] public float verticalAcceleration = 15f;

    [Tooltip("垂直速度绝对值上限（米 / 秒）。")]
    [Min(0f)] public float maxVerticalSpeed = 3f;

    [Tooltip("无支撑自由下坠的垂直终速（米 / 秒）；向上和普通贴地修正仍使用 maxVerticalSpeed。")]
    [Min(0.1f)] public float fallTerminalSpeed = 8f;

    #endregion

    #region 流场垂直速度

    [Header("流场垂直速度")]
    [Tooltip("代理根相对高度场面的垂直偏移（米）。可为负；0 = 根位置贴面，" +
             "正值抬高，负值下沉。")]
    public float flowRootHeightOffset = 0.05f;

    [Tooltip("垂直速度 =（下一格目标 Y - 当前 Y）× 该增益；再由 Composer 加速度与上限约束。")]
    [Min(0.01f)] public float flowVerticalResponseGain = 4f;

    [Tooltip("高度误差低于该值后垂直期望速度归零（米）。")]
    [Min(0.001f)] public float flowVerticalHeightEpsilon = 0.02f;

    [Tooltip("流场/接地查询从代理根向上抬起的搜索高度（米）。" +
             "用于容忍积分轻微穿过地面，避免根刚从面下方经过就被误判为无支撑。")]
    [Min(0.1f)] public float flowGroundSearchHeight = 1.5f;

    #endregion

    #region 目标追踪

    [Header("末端目标追踪")]
    [Tooltip("与当前 Path 目标的水平距离小于该值时尝试进入追踪（米）。")]
    [Min(0f)] public float trackingEnterDistance = 6f;

    [Tooltip("追踪中水平距离大于该值时退出追踪（米）；应不小于进入距离。")]
    [Min(0f)] public float trackingExitDistance = 8f;

    [Tooltip("追踪保持到距目标该水平距离时停止；继续保留追踪状态以便目标移动后恢复（米）。")]
    [Min(0f)] public float trackingStopDistance = 0.75f;

    [Tooltip("代理根与目标位置的最大高度差；超过时不能进入或继续追踪（米）。")]
    [Min(0.01f)] public float trackingMaxHeightDifference = 1.5f;

    [Tooltip("物理视线检测时从代理根和目标位置向上抬起的视点高度（米）。")]
    [Min(0f)] public float trackingSightHeight = 1f;

    [Tooltip("Raycast 终点相对目标位置的内收距离，用于避免把目标自身表面算成遮挡（米）。")]
    [Min(0f)] public float trackingSightClearance = 0.15f;

    [Tooltip("追踪视线物理 Raycast 的障碍层；目标自身及其子 Collider 不算遮挡。")]
    public LayerMask trackingObstacleLayers = ~0;

    [Tooltip("视线结果刷新间隔（秒）；距离和高度条件仍每帧检查。")]
    [Min(0.02f)] public float trackingSightRefreshSeconds = 0.1f;

    [Tooltip("前方地面坡度探测距离（米）。")]
    [Min(0.05f)] public float trackingGroundProbeDistance = 0.75f;

    [Tooltip("地面坡度采样向上查找的高度（米）。")]
    [Min(0.1f)] public float trackingGroundSearchHeight = 1.5f;

    [Tooltip("用于计算垂直速度的最大地面坡度角（度），超过时钳制。")]
    [Range(0f, 80f)] public float trackingMaxGroundSlopeDegrees = 55f;

    [Tooltip("进入追踪后，根朝向从移动方向混合到目标方向的时长（秒）。")]
    [Min(0.01f)] public float trackingFacingBlendInSeconds = 0.15f;

    [Tooltip("退出追踪后，根朝向从目标方向混合回移动方向的时长（秒）。")]
    [Min(0.01f)] public float trackingFacingBlendOutSeconds = 0.25f;

    [Tooltip("追踪期间根高度向当前支撑面闭合的响应增益；与地面坡度前馈相加。")]
    [Min(0.01f)] public float trackingGroundingResponseGain = 4f;

    [Tooltip("追踪期间根高度与支撑面目标的误差低于该值后闭合速度归零（米）。")]
    [Min(0.001f)] public float trackingGroundingHeightEpsilon = 0.02f;

    #endregion

    #region 流场漏斗拉直

    [Header("流场漏斗拉直")]
    [Tooltip("Direct 普通路径最多向前读取的格数。")]
    [Min(1)] public int funnelLookaheadCells = 8;

    [Tooltip("单代理漏斗刷新间隔（秒）。只在流场消费路径生效，追踪期间不刷新。")]
    [Min(0.02f)] public float funnelRefreshIntervalSeconds = 0.15f;

    [Tooltip("漏斗方向修正的保存有效期（秒）。过期后不再参与速度合成。")]
    [Min(0.02f)] public float funnelResultValiditySeconds = 0.35f;

    [Tooltip("Source 段持续向前读取的安全格数上限；仅防损坏数据形成无限循环。")]
    [Min(1)] public int funnelSourceSafetyCells = 256;

    [Tooltip("漏斗前视点的最小距离（米）。")]
    [Min(0.05f)] public float funnelMinLookaheadDistance = 1f;

    [Tooltip("前视距离 = 速度 × 该时间；同时受最小 / 最大距离限制。")]
    [Min(0.01f)] public float funnelLookaheadSeconds = 0.35f;

    [Tooltip("漏斗前视点的最大距离（米）。")]
    [Min(0.05f)] public float funnelMaxLookaheadDistance = 4f;

    [Tooltip("单次刷新允许修正的最大水平方向角（度）。")]
    [Range(0f, 180f)] public float funnelMaxCorrectionDegrees = 60f;

    [Tooltip("已保存的漏斗前视方向追随低频刷新结果的角速度（度 / 秒）。" +
             "几何只低频刷新，该追随每帧执行，避免跨格时方向阶跃。")]
    [Min(0.01f)] public float funnelDirectionTurnRateDegreesPerSecond = 120f;

    #endregion

    #region 调试

    [Header("日志")]
    [Tooltip("导航汇总日志的写入间隔（秒）。仅在组件文件日志开关开启时生效。")]
    [Min(0.1f)] public float logSummaryIntervalSeconds = 1f;

    [Tooltip("逐单位状态快照的写入间隔（秒）。仅在组件逐单位日志开关开启时生效。")]
    [Min(0.1f)] public float logUnitIntervalSeconds = 0.5f;

    #endregion

    #region 源格停驻

    [Header("源格停驻与牺牲信号")]
    [Tooltip("是否启用 Source 格停驻检测。关闭时导航层不会向外发送牺牲信号。")]
    public bool reportSourceStall = true;

    [Tooltip("未接通的 Source 格优先原地等待；暂停该单位的避障恢复与同向超速，接通后自动恢复。")]
    public bool avoidancePreferSourceWaiting = true;

    [Tooltip("离开 Source 格后，ORCA 结果从 0 平滑恢复到完整强度的时长（秒）。" +
             "0 = 离开 Source 后立即恢复完整 ORCA。")]
    [Min(0f)] public float sourceExitAvoidanceRampSeconds = 1f;

    [Tooltip("单位在 Source 格持续没有有效位移多久后上报一次牺牲信号（秒）。")]
    [Min(0.1f)] public float sourceStallSeconds = 1f;

    [Tooltip("相对停驻锚点移动超过该水平距离，视为仍然有有效推进（米）。")]
    [Min(0.001f)] public float sourceStallDisplacement = 0.15f;

    #endregion

    #region 动态避障

    [Header("动态避障")]
    [Tooltip("邻域圆形搜索半径（米）。只对中心距离不超过该值的单位建立 ORCA 约束。")]
    [Min(0.1f)] public float avoidanceNeighborRadius = 3f;

    [Tooltip("每个代理独立避障计时器的目标刷新间隔（秒）。")]
    [Min(0.02f)] public float avoidanceSolveIntervalSeconds = 0.12f;

    [Tooltip("单帧最多提交多少个代理进入 Burst 求解，用于削掉大量计时器同时到期的峰值。")]
    [Min(1)] public int maxAvoidanceSolvesPerFrame = 96;

    [Tooltip("低频避障结果的保存有效期（秒）；应覆盖刷新间隔。")]
    [Min(0.02f)] public float avoidanceResultValiditySeconds = 0.2f;

    [Tooltip("单个单位最多处理的动态邻居数量。")]
    [Min(1)] public int maxAvoidanceNeighbors = 8;

    [Tooltip("单位合并碰撞半径的额外余量（米）。")]
    [Min(0f)] public float avoidanceRadiusPadding = 0.1f;

    [Tooltip("避障预测的时间窗（秒）。")]
    [Min(0.05f)] public float avoidanceTimeHorizonSeconds = 0.35f;

    [Tooltip("上下层单位高度区间相交的宽松余量（米）。")]
    [Min(0f)] public float avoidanceVerticalPadding = 0.1f;

    [Tooltip("不可通行邻格边界半平面的安全余量（米）。")]
    [Min(0f)] public float avoidanceBoundaryMargin = 0.05f;

    [Tooltip("合法 fall-hop 方向要求的最小前向速度（米/秒）；不足会落进不可达区域。")]
    [Min(0.1f)] public float avoidanceFallHopMinimumSpeed = 1f;

    [Tooltip("边界半平面覆盖的预测时间窗（秒）；实际至少覆盖避障结果有效期。")]
    [Min(0.05f)] public float avoidanceBoundaryHorizonSeconds = 0.35f;

    [Tooltip("低于该水平速度时不进入动态避障，避免停止状态被重新推走。")]
    [Min(0f)] public float avoidanceMinimumSpeed = 0.05f;

    [Tooltip("避障求解得到的水平速度低于该值时不采用，直接按零速度等待（米/秒）。")]
    [Min(0f)] public float avoidanceMinimumSolvedSpeed = 0.2f;

    [Tooltip("非追踪模式允许的倒退出比例（0=完全禁止倒退，0.1=允许 10%）。")]
    [Range(0f, 1f)] public float avoidanceBackwardTolerance = 0.1f;

    [Tooltip("普通模式复用低频偏移所需的最小方向余弦。流场 Next 方向变化超过阈值时，" +
             "立即丢弃旧偏移，等待下一次避障刷新。")]
    [Range(0f, 1f)] public float avoidanceOffsetDirectionThreshold = 0.5f;

    [Tooltip("静态边界挡住期望方向时，非追踪解至少要有该比例的前向分量；" +
             "不足则选择原地等待，避免沿墙左右绕圈。0 = 只禁止纯侧移，1 = 必须全速前向。")]
    [Range(0f, 1f)] public float avoidanceBoundaryHoldForwardRatio = 0.35f;

    [Tooltip("非同路单位按目标距离分配责任时，紧急重叠情况下给高优先级单位保留的最小让行比例。" +
             "同路前后优先关系不受此值限制。")]
    [Range(0f, 0.5f)] public float avoidancePriorityMinimumShare = 0.08f;

    [Tooltip("计算目标距离责任比例时加到距离上的最小值，避免除零（米）。")]
    [Min(0.001f)] public float avoidancePriorityDistanceEpsilon = 0.05f;

    [Tooltip("连续 Blocked/Held 超过该时长后启用最佳努力恢复速度（秒）。")]
    [Min(0.02f)] public float avoidanceBlockedRecoverySeconds = 0.2f;

    [Tooltip("恢复速度形成后至少保持多久，避免刚脱困就立刻回到零速（秒）。")]
    [Min(0.02f)] public float avoidanceRecoveryHoldSeconds = 1f;

    [Tooltip("连续阻塞超过恢复阈值后，ORCA 完整强度从 1 衰减到 0 的时长（秒）。")]
    [Min(0.02f)] public float avoidanceStrengthDecaySeconds = 1f;

    [Tooltip("找到可运动速度并结束强度保持后，从当前强度恢复到完整 ORCA 的时长（秒）。")]
    [Min(0.02f)] public float avoidanceStrengthRestoreSeconds = 1f;

    [Tooltip("同向偏好速度允许的物理速度倍率。只放宽沿 PreferredVelocity 的速度，" +
             "不加速动画，也不会提高横向侧移速度。")]
    [Range(1f, 1.3f)] public float avoidanceSameDirectionSpeedMultiplier = 1.3f;

    #endregion

    private void OnValidate()
    {
        maxSpeed = Mathf.Max(0f, maxSpeed);
        acceleration = Mathf.Max(0.01f, acceleration);
        deceleration = Mathf.Max(0.01f, deceleration);
        velocityDirectionAcceleration =
            Mathf.Max(0.01f, velocityDirectionAcceleration);
        turnSpeedDegreesPerSecond =
            Mathf.Max(0.01f, turnSpeedDegreesPerSecond);
        positionSnapRadius = Mathf.Max(0.01f, positionSnapRadius);
        velocityEpsilon = Mathf.Max(0f, velocityEpsilon);
        verticalAcceleration = Mathf.Max(0.01f, verticalAcceleration);
        maxVerticalSpeed = Mathf.Max(0f, maxVerticalSpeed);
        fallTerminalSpeed = Mathf.Max(0.1f, fallTerminalSpeed);
        // 允许负值：用于补偿模型脚底锚点相对高度场面的固定偏差。
        // 不在这里钳位，具体安全范围由场景和测试标定。
        flowVerticalResponseGain =
            Mathf.Max(0.01f, flowVerticalResponseGain);
        flowVerticalHeightEpsilon =
            Mathf.Max(0.001f, flowVerticalHeightEpsilon);
        flowGroundSearchHeight =
            Mathf.Max(0.1f, flowGroundSearchHeight);
        trackingEnterDistance = Mathf.Max(0f, trackingEnterDistance);
        trackingExitDistance = Mathf.Max(
            trackingEnterDistance, trackingExitDistance);
        trackingStopDistance = Mathf.Clamp(
            trackingStopDistance, 0f, trackingEnterDistance);
        trackingMaxHeightDifference =
            Mathf.Max(0.01f, trackingMaxHeightDifference);
        trackingSightHeight = Mathf.Max(0f, trackingSightHeight);
        trackingSightClearance = Mathf.Max(0f, trackingSightClearance);
        trackingSightRefreshSeconds =
            Mathf.Max(0.02f, trackingSightRefreshSeconds);
        trackingGroundProbeDistance =
            Mathf.Max(0.05f, trackingGroundProbeDistance);
        trackingGroundSearchHeight =
            Mathf.Max(0.1f, trackingGroundSearchHeight);
        trackingMaxGroundSlopeDegrees =
            Mathf.Clamp(trackingMaxGroundSlopeDegrees, 0f, 80f);
        trackingFacingBlendInSeconds =
            Mathf.Max(0.01f, trackingFacingBlendInSeconds);
        trackingFacingBlendOutSeconds =
            Mathf.Max(0.01f, trackingFacingBlendOutSeconds);
        trackingGroundingResponseGain =
            Mathf.Max(0.01f, trackingGroundingResponseGain);
        trackingGroundingHeightEpsilon =
            Mathf.Max(0.001f, trackingGroundingHeightEpsilon);
        funnelLookaheadCells = Mathf.Max(1, funnelLookaheadCells);
        funnelRefreshIntervalSeconds =
            Mathf.Max(0.02f, funnelRefreshIntervalSeconds);
        funnelResultValiditySeconds =
            Mathf.Max(
                funnelRefreshIntervalSeconds,
                funnelResultValiditySeconds);
        funnelSourceSafetyCells =
            Mathf.Max(1, funnelSourceSafetyCells);
        funnelMinLookaheadDistance =
            Mathf.Max(0.05f, funnelMinLookaheadDistance);
        funnelLookaheadSeconds =
            Mathf.Max(0.01f, funnelLookaheadSeconds);
        funnelMaxLookaheadDistance = Mathf.Max(
            funnelMinLookaheadDistance,
            funnelMaxLookaheadDistance);
        funnelMaxCorrectionDegrees =
            Mathf.Clamp(funnelMaxCorrectionDegrees, 0f, 180f);
        funnelDirectionTurnRateDegreesPerSecond =
            Mathf.Max(0.01f, funnelDirectionTurnRateDegreesPerSecond);
        logSummaryIntervalSeconds =
            Mathf.Max(0.1f, logSummaryIntervalSeconds);
        logUnitIntervalSeconds =
            Mathf.Max(0.1f, logUnitIntervalSeconds);
        sourceExitAvoidanceRampSeconds =
            Mathf.Max(0f, sourceExitAvoidanceRampSeconds);
        sourceStallSeconds = Mathf.Max(0.1f, sourceStallSeconds);
        sourceStallDisplacement =
            Mathf.Max(0.001f, sourceStallDisplacement);
        avoidanceNeighborRadius =
            Mathf.Max(0.1f, avoidanceNeighborRadius);
        avoidanceSolveIntervalSeconds =
            Mathf.Max(0.02f, avoidanceSolveIntervalSeconds);
        maxAvoidanceSolvesPerFrame =
            Mathf.Max(1, maxAvoidanceSolvesPerFrame);
        avoidanceResultValiditySeconds = Mathf.Max(
            avoidanceSolveIntervalSeconds,
            avoidanceResultValiditySeconds);
        maxAvoidanceNeighbors = Mathf.Max(1, maxAvoidanceNeighbors);
        avoidanceRadiusPadding = Mathf.Max(0f, avoidanceRadiusPadding);
        avoidanceTimeHorizonSeconds =
            Mathf.Max(0.05f, avoidanceTimeHorizonSeconds);
        avoidanceVerticalPadding =
            Mathf.Max(0f, avoidanceVerticalPadding);
        avoidanceBoundaryMargin =
            Mathf.Max(0f, avoidanceBoundaryMargin);
        avoidanceFallHopMinimumSpeed =
            Mathf.Max(0.1f, avoidanceFallHopMinimumSpeed);
        avoidanceBoundaryHorizonSeconds =
            Mathf.Max(0.05f, avoidanceBoundaryHorizonSeconds);
        avoidanceMinimumSpeed =
            Mathf.Max(0f, avoidanceMinimumSpeed);
        avoidanceMinimumSolvedSpeed =
            Mathf.Max(0f, avoidanceMinimumSolvedSpeed);
        avoidanceBackwardTolerance =
            Mathf.Clamp01(avoidanceBackwardTolerance);
        avoidanceOffsetDirectionThreshold =
            Mathf.Clamp01(avoidanceOffsetDirectionThreshold);
        avoidanceBoundaryHoldForwardRatio =
            Mathf.Clamp01(avoidanceBoundaryHoldForwardRatio);
        avoidancePriorityMinimumShare =
            Mathf.Clamp(avoidancePriorityMinimumShare, 0f, 0.5f);
        avoidancePriorityDistanceEpsilon =
            Mathf.Max(0.001f, avoidancePriorityDistanceEpsilon);
        avoidanceBlockedRecoverySeconds =
            Mathf.Max(0.02f, avoidanceBlockedRecoverySeconds);
        avoidanceRecoveryHoldSeconds =
            Mathf.Max(0.02f, avoidanceRecoveryHoldSeconds);
        avoidanceStrengthDecaySeconds =
            Mathf.Max(0.02f, avoidanceStrengthDecaySeconds);
        avoidanceStrengthRestoreSeconds =
            Mathf.Max(0.02f, avoidanceStrengthRestoreSeconds);
        avoidanceSameDirectionSpeedMultiplier =
            Mathf.Clamp(
                avoidanceSameDirectionSpeedMultiplier, 1f, 1.3f);
    }
}
