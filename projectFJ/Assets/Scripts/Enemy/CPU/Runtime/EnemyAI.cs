using System;
using UnityEngine;

/// <summary>
/// 代理最终选择的高层路线类型。Utility 的候选、权重和分数全部留在 AI 内部，不进入代理。
/// <para>
/// Direct：当前位置直接沿最终目标的 Direct 流场前进。<br/>
/// EdgeIngress：先沿 EdgeIngress 的 Source 场到最近源格。完整链路已接通时继续经交接进入
/// 边缘带，再沿目标 Direct 场前进；尚未接通时导航只承诺到最近 Source 格。
/// </para>
/// </summary>
public enum EnemyAIRouteMode : byte
{
    None = 0,
    Direct = 1,
    EdgeIngress = 2,
}

/// <summary>
/// AI 最终写入代理的高层路径，也是 AI 与导航后处理之间唯一的目标/路线契约。
/// <para>
/// 有效路径必须包含最终 TargetIndex；EdgeBandId 为 null 表示直接读取目标的 Direct 场，
/// 非空表示选择指定 EdgeIngress；当前可能只到最近 Source 格，也可能已完整接通，具体状态由
/// 导航后处理实时查询流场决定。这里不包含具体格序列、速度、朝向或攻击意图。
/// </para>
/// <para>
/// default 是“无路径”状态：HasValue=false、TargetIndex=-1、RouteMode=None。即使在 Source
/// 格暂时不消费 TargetIndex，只要路径有值也应保留最终目标，作为进入边缘带后的选择先验。
/// </para>
/// </summary>
public readonly struct EnemyAIPath
{
    readonly int targetIndex;

    /// <summary>是否包含有效最终目标。无效路径不会传给导航后处理。</summary>
    public readonly bool HasValue;

    /// <summary>
    /// 可选 EdgeIngress id；null 表示 Direct。构造时会去除纯空白值，
    /// 因此 HasEdge 是运行时判断路线模式的首选入口。
    /// </summary>
    public readonly string EdgeBandId;

    /// <summary>有效时返回最终目标下标；无效时为 -1。</summary>
    public int TargetIndex => HasValue ? targetIndex : -1;

    /// <summary>路径有效且需要经过 EdgeIngress。</summary>
    public bool HasEdge => HasValue && !string.IsNullOrEmpty(EdgeBandId);

    /// <summary>把有效性与 EdgeBandId 收敛成单一路线模式，便于消费者分派。</summary>
    public EnemyAIRouteMode RouteMode =>
        !HasValue ? EnemyAIRouteMode.None :
        HasEdge ? EnemyAIRouteMode.EdgeIngress : EnemyAIRouteMode.Direct;

    /// <summary>
    /// 构造高层路径。targetIndex &lt; 0 会产生无效路径；空或纯空白 EdgeBandId
    /// 会归一化为 null，即 Direct。
    /// </summary>
    public EnemyAIPath(int targetIndex, string edgeBandId)
    {
        this.targetIndex = targetIndex;
        HasValue = targetIndex >= 0;
        EdgeBandId = HasValue && !string.IsNullOrWhiteSpace(edgeBandId)
            ? edgeBandId
            : null;
    }
}

/// <summary>
/// 怪物 AI 每帧入口。管理器在代理积分前调用一次，并传入当前存活代理视图。
/// <para>
/// AI 可以读取代理的位置、体型、当前 Path 和决策计时，并通过代理的 AI 终端接口写入
/// CurrentPath 与推进/消费决策计时；不得写期望速度、转向、攻击状态或移动控制权。
/// 速度与避障由导航后处理生产，攻击由战斗阶段生产。
/// </para>
/// <para>
/// 不得保存 activeProxies 的本帧下标或依赖其跨帧稳定：活动数组会使用 swap-remove 重排。
/// 需要跨帧状态时保存在代理对象自身的 AI 字段中。Utility 候选、评分、目标比较和路线比较
/// 全部留在 AI 实现内部。
/// </para>
/// </summary>
public interface IEnemyAIController
{
    /// <summary>
    /// 推进一帧 AI。调用顺序保证死亡交割已完成，且代理积分尚未发生。
    /// 实现应按代理自己的决策计时决定是否执行昂贵评分；本方法不保证每个代理每帧都重算 Path。
    /// </summary>
    /// <param name="activeProxies">当前存活代理视图；仅本帧维度有效，不对应稳定身份。</param>
    void Tick(ArraySegment<EnemyProxy> activeProxies);

    /// <summary>
    /// 读取当前已绑定目标的实时世界位置。攻击消费者通过代理 CurrentPath.TargetIndex 调用；
    /// 该入口只读目标快照，不重新选择目标或路线。
    /// </summary>
    bool TryGetTargetPosition(int targetIndex, out Vector3 position);
}
