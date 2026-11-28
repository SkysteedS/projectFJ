using UnityEngine;

/// <summary>
/// 手枪弹（身份叶）：直线飞行、命中即停、**无穿透**。
/// 推进 / 检测 / 归池条件全部继承自 <see cref="LineBulletWork"/>（数值读 `BulletData`），
/// 本类只声明**命中处置** —— 这是与步枪弹后续分叉的地方（穿透、命中特效、伤害结算）。
/// 现状：命中只打一条调试日志（预制体上的「命中日志」开关控制；BulletDesign.md §7 的命中后果处理器接线前，
/// 先把发射链路跑通）。
/// </summary>
public class PistolBulletWork : LineBulletWork
{
    /// <summary>命中处置：按开关打一条调试日志（停位与转 `Work` 由基类负责，这里不做相位迁移）。</summary>
    protected override void OnHit(in RaycastHit hit)
    {
        if (!LogHit) return;

        if (enableLogs) Debug.Log($"[{nameof(PistolBulletWork)}] 命中 {ColliderName(in hit)}：距离 {hit.distance:F2}m、" +
                  $"命中点 {hit.point}（无穿透，子弹停位）", this);
    }

    protected override void OnEnemyHit(in EnemyBoneHit hit)
    {
        if (!LogHit) return;

        if (enableLogs) Debug.Log($"[{nameof(PistolBulletWork)}] 命中怪物 UnitId={hit.UnitId}，" +
                  $"Bone={hit.Bone}，AlongBone={hit.AlongBone:F4}，距离={hit.Distance:F2}m，" +
                  $"Damage={CurrentDamage:F2}，Power={Power}，Impulse={ImpactImpulseMagnitude:F3} N·s", this);
    }

    /// <summary>命中体名字（空碰撞体时给占位串，避免调试日志自己抛空引用）。</summary>
    static string ColliderName(in RaycastHit hit) => hit.collider != null ? hit.collider.name : "(无碰撞体)";
}
