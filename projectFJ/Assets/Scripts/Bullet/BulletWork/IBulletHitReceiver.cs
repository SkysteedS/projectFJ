using UnityEngine;

/// <summary>
/// 玩家枪弹命中普通环境碰撞体后的可选接收接口。
///
/// 与 <see cref="ITarget"/> 分离：本接口只接收直线子弹的环境命中，
/// 不参与怪物 AI 目标选择，也不接收怪物近战伤害。
/// 接收方应放在被命中 Collider 自身或其父级上。
/// </summary>
public interface IBulletHitReceiver
{
    /// <summary>
    /// 接收一次直线子弹命中。调用时子弹已经停在命中点，伤害已应用本发 Buff 倍率。
    /// </summary>
    void OnBulletHit(in RaycastHit hit, float damage, bool power);
}
