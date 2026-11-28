using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 档 A 怪物的近战骨骼扫掠。攻击起止完全由 Unity AnimationEvent 驱动：
/// <c>MonsterHitBegin</c> / <c>MonsterHitEnd</c> 控制右手，
/// <c>MonsterKickBegin</c> / <c>MonsterKickEnd</c> 控制右脚。
/// 本组件不自行 Update；由 <see cref="EnemyBody"/> 在 A 档主链 Tick 中驱动。
/// </summary>
public class MonsterAttack : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Header("骨骼")]
    [SerializeField] private Transform rightHandBone;
    [SerializeField] private Transform rightFootBone;

    [Header("数值")]
    [Tooltip("Play Mode 可实时调整；为空时使用预制体上的兜底值")]
    [SerializeField] private EnemySettings settings;

    [SerializeField, Min(0f)] private float fallbackHandDamage = 15f;
    [SerializeField, Min(0f)] private float fallbackKickDamage = 20f;
    [SerializeField, Min(0.01f)] private float fallbackSweepRadius = 0.28f;
    [SerializeField] private LayerMask fallbackTargetLayers = (1 << 6) | (1 << 7);

    [Header("调试")]
    [SerializeField] private bool logHits;

    private readonly Collider[] overlapBuffer = new Collider[16];
    private readonly HashSet<ITarget> damagedTargets = new HashSet<ITarget>();

    private Transform activeBone;
    private Vector3 previousBonePosition;
    private float activeDamage;
    private bool sweeping;
    private bool warnedMissingSettings;

    /// <summary>由 A 档实体缓存阶段调用一次；骨骼留空时按 Humanoid 槽位补齐。</summary>
    public void CacheHostReferences()
    {
        Animator animator = GetComponent<Animator>();
        if (animator == null)
            animator = GetComponentInChildren<Animator>(true);

        if (rightHandBone == null && animator != null)
            rightHandBone = animator.GetBoneTransform(HumanBodyBones.RightHand);
        if (rightFootBone == null && animator != null)
            rightFootBone = animator.GetBoneTransform(HumanBodyBones.RightFoot);
    }

    /// <summary>池复用时清空上一只怪物尚未结束的攻击状态。</summary>
    public void ResetForReuse()
    {
        sweeping = false;
        activeBone = null;
        activeDamage = 0f;
        damagedTargets.Clear();
    }

    /// <summary>Unity AnimationEvent：右手攻击开始。</summary>
    public void MonsterHitBegin()
    {
        BeginSweep(rightHandBone, settings != null ? settings.handAttackDamage : fallbackHandDamage);
    }

    /// <summary>Unity AnimationEvent：右手攻击结束。</summary>
    public void MonsterHitEnd()
    {
        EndSweep(rightHandBone);
    }

    /// <summary>Unity AnimationEvent：右脚攻击开始。</summary>
    public void MonsterKickBegin()
    {
        BeginSweep(rightFootBone, settings != null ? settings.kickAttackDamage : fallbackKickDamage);
    }

    /// <summary>Unity AnimationEvent：右脚攻击结束。</summary>
    public void MonsterKickEnd()
    {
        EndSweep(rightFootBone);
    }

    /// <summary>
    /// A 档主链调用。Animator 已求值后，用“上一位置 → 当前位置”的胶囊体检查骨骼扫掠。
    /// 同一攻击事件区间内，同一个 <see cref="ITarget"/> 只接收一次伤害。
    /// </summary>
    public void Tick()
    {
        if (!sweeping || activeBone == null) return;

        Vector3 currentPosition = activeBone.position;
        float radius = settings != null ? settings.attackSweepRadius : fallbackSweepRadius;
        LayerMask targetLayers = settings != null ? settings.attackTargetLayers : fallbackTargetLayers;

        int hitCount = Physics.OverlapCapsuleNonAlloc(
            previousBonePosition,
            currentPosition,
            radius,
            overlapBuffer,
            targetLayers,
            QueryTriggerInteraction.Ignore);

        for (int i = 0; i < hitCount; i++)
        {
            Collider hit = overlapBuffer[i];
            overlapBuffer[i] = null;
            if (hit == null) continue;

            ITarget target = hit.GetComponentInParent<ITarget>();
            if (target == null || !damagedTargets.Add(target)) continue;

            target.ReceiveDamage(gameObject, activeDamage);
            if (logHits && enableLogs)
                Debug.Log($"[{nameof(MonsterAttack)}]「{name}」{activeBone.name} 命中 " +
                          $"「{hit.name}」，伤害 {activeDamage:F1}。", hit);
        }

        previousBonePosition = currentPosition;
    }

    private void BeginSweep(Transform bone, float damage)
    {
        if (bone == null)
        {
            if (enableLogs) Debug.LogWarning($"[{nameof(MonsterAttack)}]「{name}」攻击骨骼未配置，动画事件被忽略。", this);
            return;
        }

        if (settings == null) WarnMissingSettings();

        activeBone = bone;
        activeDamage = Mathf.Max(0f, damage);
        previousBonePosition = bone.position;
        damagedTargets.Clear();
        sweeping = true;

        // 开始事件通常落在攻击动作中段；先查当前骨骼位置，避免只查随后一帧的位移。
        Tick();
    }

    private void EndSweep(Transform expectedBone)
    {
        // Begin/End 可能因动画切换而不成对；只允许对应骨骼结束当前扫掠。
        if (!sweeping || activeBone != expectedBone) return;

        Tick();
        ResetForReuse();
    }

    private void WarnMissingSettings()
    {
        if (warnedMissingSettings) return;
        warnedMissingSettings = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(MonsterAttack)}]「{name}」未引用 EnemySettings：" +
                         "当前使用预制体兜底伤害、半径与目标层。", this);
    }
}
