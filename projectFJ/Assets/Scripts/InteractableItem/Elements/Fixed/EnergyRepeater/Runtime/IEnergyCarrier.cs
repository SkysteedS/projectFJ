/// <summary>
/// 玩家侧真实能源载体契约。
///
/// 场上任一时刻最多只有一份真实能源；中继器只通过本接口检查、移出和接收能源，
/// 不依赖具体玩家组件。临时能量不属于真实能源，不经过本接口转移。
/// </summary>
public interface IEnergyCarrier
{
    /// <summary>当前携带的真实能源值；0 表示没有真实能源。</summary>
    float Energy { get; }

    /// <summary>是否携带真实能源。调用方只需要判断是否大于 0。</summary>
    bool HasRealEnergy { get; }

    /// <summary>
    /// 移出玩家当前携带的全部真实能源。
    /// 成功时能源归零并输出原值；没有能源时返回 false，不改变状态。
    /// </summary>
    bool TryRemoveRealEnergy(out float amount);

    /// <summary>
    /// 接收一份真实能源。玩家已经持有真实能源或数量无效时返回 false，且不改变状态。
    /// </summary>
    bool TryAcceptRealEnergy(float amount);
}
