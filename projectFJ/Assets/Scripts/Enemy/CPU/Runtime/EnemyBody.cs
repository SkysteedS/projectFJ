using RagDoll.Runtime;
using UnityEngine;

/// <summary>
/// 档 A 实体（近处单位）：挂在怪物预制体根上的组件，是"真 Animator + 真布娃娃"这条表现的入口。
/// - 只做三件事：缓存宿主引用、按管理器的指令写位姿 / 摆动画相位、把受击转发给 [RagdollBlend]
/// - **不含任何 AI / 状态逻辑**（那些在 [EnemyProxy] 里）；不认识管理器、不认识两张表
/// - 池契约：`OwnPool` / `State` 由池写入，`OnDestroy` 里报丧（[IPooledElement]）
/// - 相位抄回：管理器在 LateUpdate 段（本帧动画求值之后）读 [ReadPhase]，保证 CPU 手里始终有精确相位
/// 设计见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §2、§4.4、§5。
/// </summary>
public class EnemyBody : MonoBehaviour, IPooledElement
{
    private static readonly int AttackingHash =
        Animator.StringToHash("Attacking");
    private static readonly int AttackMethodHash =
        Animator.StringToHash("Attack Method");
    private static readonly int AttackStateTag =
        Animator.StringToHash("Attack");
    private const int BaseAnimatorLayer = 0;

    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Header("组件引用（留空则在 CacheHostReferences 里就地查找）")]
    [Tooltip("模型根上的 Animator：档 A 的相位由它驱动")]
    [SerializeField] private Animator animator;

    [Tooltip("模型根上的布娃娃混合组件：受击表现与混合由它负责，本组件只转发")]
    [SerializeField] private RagdollBlend ragdoll;

    [Tooltip("A 档近战骨骼扫掠；攻击起止由 Animator 的四条 AnimationEvent 驱动")]
    [SerializeField] private MonsterAttack monsterAttack;

    private SkinnedMeshRenderer skinnedMesh;
    private int hipsBoneIndex = -1;
    private bool warnedMissingAnimator;
    private bool warnedMissingRagdoll;
    private bool warnedMissingMonsterAttack;
    private bool warnedMissingBonePose;

    #region 池契约（IPooledElement）

    /// <summary>所属池（池写入，业务不得修改）。</summary>
    public IPool OwnPool { get; set; }

    /// <summary>借用状态（池写入，业务不得修改）。</summary>
    public PooledState State { get; set; }

    /// <summary>自缓存的宿主 Transform（由池在实例创建后调用一次 [CacheHostReferences] 写入）。</summary>
    public Transform CachedTransform { get; private set; }

    /// <summary>自缓存的宿主 GameObject（同上）。</summary>
    public GameObject CachedGameObject { get; private set; }

    /// <summary>缓存宿主引用并解析组件（幂等；由池在实例创建后调用一次）。</summary>
    public void CacheHostReferences()
    {
        if (CachedTransform == null) CachedTransform = transform;
        if (CachedGameObject == null) CachedGameObject = gameObject;

        if (animator == null) animator = GetComponent<Animator>();
        if (ragdoll == null) ragdoll = GetComponent<RagdollBlend>();
        if (monsterAttack == null) monsterAttack = GetComponent<MonsterAttack>();
        if (monsterAttack != null) monsterAttack.CacheHostReferences();
        if (skinnedMesh == null) skinnedMesh = GetComponentInChildren<SkinnedMeshRenderer>(true);
        ResolveBonePose();

        if (animator == null) WarnOnce(ref warnedMissingAnimator,
            "预制体根上没有 Animator：档 A 的动画相位无法驱动。");
        if (ragdoll == null) WarnOnce(ref warnedMissingRagdoll,
            "预制体根上没有 RagdollBlend：档 A 的受击表现不会生效。");
        if (monsterAttack == null) WarnOnce(ref warnedMissingMonsterAttack,
            "预制体根上没有 MonsterAttack：档 A 近战攻击不会造成伤害。");
    }

    private void OnDestroy() => ((IPooledElement)this).DestroyClaim();

    #endregion

    #region 槽位归属（防"上一具怪物的残留"）

    /// <summary>当前租用本实体的代理 UnitId；0 = 无人租用。</summary>
    public int OwnerUnitId { get; private set; }

    /// <summary>被某个代理租用（由管理器在 B→A 交接时调用）。</summary>
    /// <param name="ownerUnitId">租用者的稳定标识。</param>
    public void Bind(int ownerUnitId)
    {
        OwnerUnitId = ownerUnitId;
        EnsureReferences();
        if (monsterAttack != null) monsterAttack.ResetForReuse();
        SetAttacking(false, 0);
    }

    /// <summary>解除租用（由管理器在 A→B 交接时调用）。</summary>
    public void Unbind()
    {
        if (monsterAttack != null) monsterAttack.ResetForReuse();
        SetAttacking(false, 0);
        OwnerUnitId = 0;
    }

    /// <summary>这一具现在是否由指定代理租用（写任何状态前先校验）。</summary>
    /// <param name="ownerUnitId">要校验的稳定标识。</param>
    /// <returns>归属一致返回 true。</returns>
    public bool IsOwnedBy(int ownerUnitId) => OwnerUnitId == ownerUnitId;

    #endregion

    #region 管理器指令面

    /// <summary>写根位姿（世界系）：位置 + 偏航（只绕 Y 轴）。</summary>
    /// <param name="position">世界位置（米）。</param>
    /// <param name="yaw">偏航角（度）。</param>
    public void SetWorldPose(Vector3 position, float yaw)
    {
        EnsureReferences();
        CachedTransform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
    }

    /// <summary>
    /// 把移动动画摆到指定归一化相位。**必须在管理器的 Update 段调用**（本帧动画求值在其后），
    /// 否则这一帧引擎会按旧相位落骨。
    /// </summary>
    /// <param name="stateHash">移动状态的 Animator 状态哈希（由管理器从烘焙资产的状态名算出）。</param>
    /// <param name="normalizedTime">归一化时间 [0,1)。</param>
    public void PlayLocomotionPhase(int stateHash, float normalizedTime)
    {
        EnsureReferences();
        if (animator == null) return;
        animator.Play(stateHash, 0, Mathf.Repeat(normalizedTime, 1f));
    }

    /// <summary>
    /// 强制当场求值一次动画（可选保险丝）。设计上交接不需要它——交接在 Update 段、动画求值在其后、
    /// 布娃娃在 LateUpdate 才抄快照；仅在实测发现交接当帧姿态不对时才用（见 EnemySettings）。
    /// </summary>
    public void EvaluatePoseNow()
    {
        if (animator == null) return;
        animator.Update(0f);
    }

    /// <summary>
    /// 读当前移动状态的归一化相位 [0,1)。**CPU 侧 API**（不构成对 GPU 的依赖）。
    /// 管理器在 LateUpdate 段调用，拿到的是本帧动画求值之后的精确值。
    /// </summary>
    /// <returns>归一化时间（已做 Repeat）。</returns>
    public float ReadPhase()
    {
        if (animator == null) return 0f;
        return Mathf.Repeat(animator.GetCurrentAnimatorStateInfo(0).normalizedTime, 1f);
    }

    /// <summary>读取当前 Animator 骨骼的世界位姿，供命中体积解析使用。</summary>
    public bool TryGetBoneWorldPose(HumanBodyBones slot, out Vector3 position,
                                    out Quaternion rotation, out float scale)
    {
        EnsureReferences();
        Transform bone = animator != null ? animator.GetBoneTransform(slot) : null;
        if (bone == null)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            scale = 0f;
            return false;
        }

        position = bone.position;
        rotation = bone.rotation;
        Vector3 s = bone.lossyScale;
        scale = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
        if (scale <= 1e-5f) scale = 1f;
        return true;
    }

    /// <summary>
    /// 拷贝当前可见骨架的 99 骨 Hips-local 刚体矩阵。调用时机必须在尸体交割前，
    /// 此时 Transform 仍是上一帧渲染出来的姿态。
    /// </summary>
    /// <param name="dst">目标数组（建议由管理器预分配，长度 ≥ SMR.bones.Length）。</param>
    /// <param name="count">实际写入的骨数。</param>
    /// <returns>成功返回 true；没有 SMR/骨骼或目标数组太小时返回 false。</returns>
    public bool TryCaptureHipsLocalMatrices(
        Matrix4x4[] dst,
        out int count,
        out Matrix4x4 hipsWorld)
    {
        EnsureReferences();
        count = 0;
        hipsWorld = Matrix4x4.identity;

        Transform[] bones = skinnedMesh != null ? skinnedMesh.bones : null;
        if (bones == null || bones.Length == 0 || hipsBoneIndex < 0 ||
            hipsBoneIndex >= bones.Length || bones[hipsBoneIndex] == null ||
            dst == null || dst.Length < bones.Length)
        {
            WarnOnce(ref warnedMissingBonePose, "没有可用的 SMR.bones / Hips，无法导出 A 档骨骼矩阵。");
            return false;
        }

        hipsWorld = bones[hipsBoneIndex].localToWorldMatrix;
        Matrix4x4 hipsInv = hipsWorld.inverse;
        for (int i = 0; i < bones.Length; i++)
        {
            Transform bone = bones[i];
            dst[i] = bone != null
                ? hipsInv * bone.localToWorldMatrix
                : Matrix4x4.identity;
        }

        count = bones.Length;
        return true;
    }

    /// <summary>受击窗口是否开启（由管理器抄回 CPU 侧镜像）。</summary>
    public bool IsHitWindowOpen => ragdoll != null && ragdoll.IsActive;

    /// <summary>当前窗口权重（同上）。</summary>
    public float CurrentHitW => ragdoll != null ? ragdoll.CurrentW : 0f;

    /// <summary>
    /// **外部驱动**：直接开窗 —— 复位到**这一帧**动画姿态 → 脱开 → 施加冲量 → 开窗。
    /// **必须由代理在动画求值之后（管理器的 LateUpdate 段）调用**：在 Update 里调会抄到上一帧的蒙皮姿态。
    /// 窗口时钟从此归代理（[EnemyProxy] 逐帧用 [AdvanceHitWindow] 喂 τ / w），
    /// [RagdollBlend] 的自驱动通路（`Hit` + 持有方**显式调用**的 `TickSelfDriven()`）只留给
    /// 烘焙工具 / 基准。
    /// </summary>
    /// <param name="bone">受击骨。</param>
    /// <param name="worldImpulse">世界系冲量（N·s）。</param>
    /// <param name="alongBone">施力点沿骨段的位置（0 = 关节，1 = 骨段末端）；与烘焙口径一致取资产值。</param>
    public void BeginHitWindow(HumanBodyBones bone, Vector3 worldImpulse, float alongBone)
    {
        if (ragdoll == null)
        {
            WarnOnce(ref warnedMissingRagdoll, "预制体根上没有 RagdollBlend：受击被忽略。");
            return;
        }

        ragdoll.BeginWindow(bone, worldImpulse, alongBone);
    }

    /// <summary>**外部驱动**：用代理给的 τ / w 推进一帧（跟锚点 → 滤波 → 喂驱动 → 混合）。</summary>
    /// <param name="tau">窗口已进行的秒数（只用于让诊断读数有意义）。</param>
    /// <param name="w">本帧权重（由代理按 [EnemyWindowCurve] 算出）。</param>
    /// <param name="driveWeight">
    /// 驱动权重 0…1：1 = 满驱动（目标 = 动画姿态）；**0 = 无驱动**（目标 = 当前姿态 ⇒ 物理不再被
    /// 拉回动画，姿态被保持住，物理照旧自由演化）。连续受击的保持段传 0，回正段按进度渐变回 1。
    /// </param>
    public void AdvanceHitWindow(float tau, float w, float driveWeight)
    {
        if (ragdoll == null) return;
        ragdoll.AdvanceWindowExternal(tau, w, driveWeight);
    }

    /// <summary>**外部驱动**：关窗（按组件自己的 `repinAfterWindow` 收回 kinematic）。</summary>
    public void EndHitWindow()
    {
        if (ragdoll == null) return;
        ragdoll.EndWindowExternal();
    }

    /// <summary>
    /// 驱动移动动画的**混合参数**（Locomotion 混合树的 `velocity`：idle↔run 全靠它）。
    /// **档 A 每帧必须写**（由代理在 Update 段下发）；不写的话模型永远播 idle。
    /// </summary>
    /// <param name="blendParameterHash">混合参数名的哈希（由管理器从移动烘焙资产读出，不硬编码）。</param>
    /// <param name="speed">速度值（米 / 秒）。</param>
    public void DriveLocomotion(int blendParameterHash, float speed)
    {
        EnsureReferences();
        if (animator == null) return;
        animator.SetFloat(blendParameterHash, speed);
    }

    /// <summary>
    /// 写攻击动画参数。先写 Attack Method，再切 Attacking，保证 Bool 触发转移时
    /// Animator 已经能按正确分支进入 Hit / Kick。
    /// </summary>
    public void SetAttacking(bool attacking, int attackMethod)
    {
        EnsureReferences();
        if (animator == null) return;
        animator.SetInteger(
            AttackMethodHash,
            attackMethod & 1);
        animator.SetBool(AttackingHash, attacking);
    }

    /// <summary>
    /// 当前 Base Layer 是否仍参与攻击动画。
    /// 混入：current 仍非 Attack，但 IsInTransition 时 next 是 Attack；
    /// 混出：current 仍是 Attack，next 已切到 Locomotion。两者都必须阻止 A→B。
    /// </summary>
    public bool IsAttackAnimationActive()
    {
        EnsureReferences();
        if (animator == null || !animator.isActiveAndEnabled)
            return false;

        AnimatorStateInfo current =
            animator.GetCurrentAnimatorStateInfo(BaseAnimatorLayer);
        if (current.tagHash == AttackStateTag)
            return true;

        if (!animator.IsInTransition(BaseAnimatorLayer))
            return false;
        AnimatorStateInfo next =
            animator.GetNextAnimatorStateInfo(BaseAnimatorLayer);
        return next.tagHash == AttackStateTag;
    }

    /// <summary>
    /// 推进 A 档近战骨骼扫掠。由管理器在 Animator 求值后的 LateUpdate 段调用，
    /// 保证读到的是本帧真实骨骼位置；B 档没有实体，不会走到这里。
    /// </summary>
    public void TickAttack()
    {
        EnsureReferences();
        if (monsterAttack != null) monsterAttack.Tick();
    }

    #endregion

    #region 内部工具

    /// <summary>兜底解析：池调用过 [CacheHostReferences] 后这里就是空转（只看宿主缓存，避免重复 GetComponent）。</summary>
    private void EnsureReferences()
    {
        if (CachedTransform == null) CacheHostReferences();
    }

    private void ResolveBonePose()
    {
        hipsBoneIndex = -1;
        if (skinnedMesh == null || skinnedMesh.bones == null)
            return;

        Transform hips = animator != null
            ? animator.GetBoneTransform(HumanBodyBones.Hips)
            : null;
        if (hips == null)
        {
            Transform[] bones = skinnedMesh.bones;
            for (int i = 0; i < bones.Length; i++)
            {
                if (bones[i] != null && bones[i].name == "Hips")
                {
                    hips = bones[i];
                    break;
                }
            }
        }

        if (hips == null)
            return;

        Transform[] all = skinnedMesh.bones;
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] == hips)
            {
                hipsBoneIndex = i;
                return;
            }
        }
    }

    /// <summary>同类问题只报一次（与池模块、管理器同一写法）。</summary>
    private void WarnOnce(ref bool warned, string message)
    {
        if (warned) return;
        warned = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(EnemyBody)}] {message}", this);
    }

    #endregion
}
