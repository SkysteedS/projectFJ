using UnityEngine;

/// <summary>
/// AI 可读取的最小目标状态。Valid 表示目标实现和数据可用；Attackable 表示此刻能否被选为目标。
/// 两者分开，才能区分“目标不存在”与“目标存在但暂时不可攻击”，后者不应被误判为失效。
/// </summary>
public readonly struct EnemyTargetStatus
{
    /// <summary>目标组件与必要数据是否存在且可读取。</summary>
    public readonly bool Valid;

    /// <summary>当前是否允许 AI 选择/继续攻击该目标；仅在 Valid=true 时有业务意义。</summary>
    public readonly bool Attackable;

    /// <summary>当前生命值；用于 Utility 的受伤进度评分。</summary>
    public readonly float Health;

    /// <summary>最大生命值；与 Health 组合得到 [0,1] 生命比例。</summary>
    public readonly float MaxHealth;

    public EnemyTargetStatus(bool valid, bool attackable, float health, float maxHealth)
    {
        Valid = valid;
        Attackable = attackable;
        Health = health;
        MaxHealth = maxHealth;
    }
}

/// <summary>
/// 玩家与固定防御设施共用的最小目标入口；实现者为 PlayerEnemyTarget 与
/// FixedDefenseEnemyTarget。
/// 当前承担受伤结算与 AI 只读状态查询。
/// 怪物侧仍使用自己的骨骼命中与布娃娃链路，不实现或依赖本接口。
/// </summary>
public interface ITarget
{
    /// <summary>接收一次近战伤害。</summary>
    /// <param name="source">伤害来源，当前为发起攻击的怪物实体根对象。</param>
    /// <param name="damage">伤害值。</param>
    void ReceiveDamage(GameObject source, float damage);

    /// <summary>
    /// 读取当前有效性与可攻击状态、血量；查询本身不产生伤害或其它副作用。
    /// 该接口不保证 Health 归零等于不可攻击，具体规则由玩家/防御设施实现决定。
    /// </summary>
    EnemyTargetStatus GetEnemyTargetStatus();
}
