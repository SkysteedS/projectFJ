using System;

/// <summary>
/// 导航后处理每帧入口。管理器在 AI 之后、代理积分之前调用一次。
/// <para>
/// 该层只消费 <see cref="EnemyProxy.CurrentPath"/>，每帧负责把 Path 读取为流场方向，
/// 并产出 SteeringVelocity。最终速度由独立的 <see cref="EnemyVelocityComposer"/> 合成和写入。
/// 本层不选择目标或 Edge，不修改 Path，也不负责攻击和最终位置积分。
/// </para>
/// </summary>
public interface IEnemyNavigationController
{
    /// <summary>推进当前存活代理的导航后处理。</summary>
    /// <param name="activeProxies">当前存活代理视图；仅本帧有效，不能跨帧保存。</param>
    void Tick(ArraySegment<EnemyProxy> activeProxies);

    /// <summary>总开关关闭或重新开启时清空全部导航缓存。</summary>
    void Reset(ArraySegment<EnemyProxy> activeProxies);
}

/// <summary>
/// 源格停驻牺牲信号的接收方。
/// <para>
/// 导航层只负责检测“单位停留在 Source 格且长时间没有有效位移”，不直接杀死单位。
/// 外部接收方可以据此调用 <see cref="EnemyManager.Kill"/>，让现有尸体交割和坡道规划链路接管。
/// 回调可能发生在 <see cref="IEnemyNavigationController.Tick"/> 内，不得保存代理跨帧引用。
/// </para>
/// </summary>
public interface IEnemySourceStallSink
{
    /// <summary>
    /// 接收一次源格停驻信号。每个停驻周期最多回调一次；单位离开源格或 Path 改变后重新武装。
    /// </summary>
    /// <param name="proxy">当前仍存活、但已停驻在 Source 格的单位。</param>
    /// <param name="sourceCellId">停驻格 id。</param>
    /// <param name="edgeBandId">当前 Path 对应的 EdgeIngress id，用于尸体坡道归属。</param>
    void OnEnemySourceStall(
        EnemyProxy proxy,
        int sourceCellId,
        string edgeBandId);
}
