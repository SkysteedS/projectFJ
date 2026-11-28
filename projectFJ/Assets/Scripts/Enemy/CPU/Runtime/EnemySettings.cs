using UnityEngine;

/// <summary>
/// 怪物侧 CPU 参数资产：单位容量、默认生命值、档 A 准入距离、近战攻击与受击窗口参数。
/// - 只服务怪物层 CPU 侧（[EnemyManager] / [EnemyProxy]）；档 A 槽位池自己的容量参数在池模块的
///   `PoolSettings` 上，两者分工不同，不要合并
/// - 数值在**结算时实时读取**，Play Mode 改完立即生效；`capacity` 例外，它决定数组长度，改动需要重建（见 [EnemyManager]）
/// - **不设档 A 数量上限**：数量由两条距离自己卡住（**退出 ≥ 进入**；相等 = 零迟滞带，不推荐），多一点不影响整体效率；
///   槽位池按水位线自我增长（池模块的容量策略），不够时下一帧补上
/// - 两条距离**不在代码 / 文档里定死**：随观感与战斗表现需求标定（这里给的只是能跑的初值）
/// 设计见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §5。
/// </summary>
[CreateAssetMenu(fileName = "EnemySettings", menuName = "Enemy/Enemy Settings")]
public class EnemySettings : ScriptableObject
{
    #region 容量

    [Header("容量")]
    [Tooltip("活体上限（**定长**）：启动期一次分配、运行期不增长 —— GPU 侧按它做定长缓冲，整块上传、只改 Count。" +
             "满员时生成会被拒绝并告警一次。**尸体不占这个上限**：尸体由独立的尸体侧管理（Kill 后下一帧统一交割）")]
    public int capacity = 512;

    #endregion

    #region 战斗

    [Header("战斗")]
    [Tooltip("新生成单位的默认最大生命值；显式传入非 NaN 的 hp 时以调用方为准")]
    [Min(0.01f)] public float maxHealth = 100f;

    [Tooltip("档 A 右手攻击命中一次造成的伤害")]
    [Min(0f)] public float handAttackDamage = 15f;

    [Tooltip("档 A 右脚攻击命中一次造成的伤害")]
    [Min(0f)] public float kickAttackDamage = 20f;

    [Tooltip("攻击骨骼扫掠胶囊体半径（米）")]
    [Min(0.01f)] public float attackSweepRadius = 0.28f;

    [Tooltip("可被怪物近战命中的层：默认包含 Player(6) 与 MovableInteractable(7)")]
    public LayerMask attackTargetLayers = (1 << 6) | (1 << 7);

    [Tooltip("近战攻击触发的水平中心距（XZ 平面，米）；属于战斗阶段，不属于 AI 寻路。" +
             "必须严格小于档 A 进入距离，否则 B 档永远无法触发攻击。")]
    [Min(0f)] public float attackTriggerDistance = 0.75f;

    [Tooltip("Attacking 保持为 true 的时长（秒）；到时切回 false，让 Animator 正常混出。")]
    [Min(0.01f)] public float attackDurationSeconds = 3f;

    [Tooltip("攻击动作结束、Attacking 归 false 后，再次攻击前的冷却（秒）。")]
    [Min(0f)] public float attackCooldownSeconds = 0.5f;

    [Tooltip("默认最大转向速度（度 / 秒）。导航/转向后处理可对单个代理覆盖；未覆盖时使用本值。")]
    [Min(0.01f)] public float turnSpeedDegreesPerSecond = 360f;

    #endregion

    #region 档 A 准入（进入 / 退出距离）

    [Header("档 A 准入 · 距离（米，带迟滞）")]
    [Tooltip("进入半径：距离 ≤ 它就申请档 A（默认值只是占位，实际随观感 / 战斗表现需求标定）")]
    public float tierAEnterDistance = 7f;

    [Tooltip("退出半径：距离 ≥ 它就退回档 B。**约束是 ≥ 进入半径**（OnValidate 用 Max 夹取）；" +
             "**相等 = 没有迟滞带**（贴着阈值的单位会来回换档，运行时会提醒），建议比进入大 2–3 m")]
    public float tierAExitDistance = 10f;

    #endregion

    #region 体型

    [Header("体型")]
    [Tooltip("体型表（可选，场景侧同一份资产）：**只用于开发期校验体型下标是否越界**。" +
             "半径 / 身高这些判定参数一律以体型表为准（下标即体型 id），不在本资产里另配一份")]
    public HeightfieldBodyTypesSO bodyTypes;

    #endregion

    #region 交接

    [Header("交接")]
    [Tooltip("B→A 交接时是否强制当场求值一次动画（animator.Update(0f)）。" +
             "设计上不是必须：交接写在 Update 段、本帧动画求值在其后，LateUpdate 的布娃娃复位基准本来就正确。主要用于测试" +
             "只在实测发现交接当帧姿态不对时才打开")]
    public bool evaluateAnimatorOnHandoff;

    #endregion

    #region 连续受击（保持 / 回正）

    [Header("连续受击 · 保持与释放（A / B 两档同一套语义）")]
    [Tooltip("**保持时长**（秒）：末次受击之后再撑这么久才开始回正。\n" +
             "窗口内再次受击 = 只**续期**（形变保持、不重置、不重新施力、不换格），所以这一项决定" +
             "「连击期间姿势保持多久」：> 连击间隔 ⇒ 姿势一直保持住（无恢复动作）。\n" +
             "0 = 末击后立刻开始回正。")]
    public float hitHoldSeconds = 0.2f;

    [Tooltip("**回正时长**（秒）：从保持住的形变线性回到纯动画。\n" +
             "档 A 在这一段**恢复关节驱动**（弹簧把骨拉回动画 ⇒ 物理自己回正），档 B 在这一段把 w 衰减到 0。\n" +
             "调大 ⇒ 回正更慢更柔（但要保证它别一直歪着）；调小 ⇒ 回正更快、更容易被看出是「一个动作」。")]
    public float hitReleaseSeconds = 0.3f;

    #endregion

    #region 校验

    /// <summary>把互相冲突的数值夹到自洽区间：两个"退出"阈值必须比对应的"进入"阈值更宽松。</summary>
    private void OnValidate()
    {
        capacity = Mathf.Max(1, capacity);
        maxHealth = Mathf.Max(0.01f, maxHealth);
        handAttackDamage = Mathf.Max(0f, handAttackDamage);
        kickAttackDamage = Mathf.Max(0f, kickAttackDamage);
        attackSweepRadius = Mathf.Max(0.01f, attackSweepRadius);
        attackTriggerDistance = Mathf.Max(0f, attackTriggerDistance);
        attackDurationSeconds = Mathf.Max(0.01f, attackDurationSeconds);
        attackCooldownSeconds = Mathf.Max(0f, attackCooldownSeconds);
        turnSpeedDegreesPerSecond = Mathf.Max(0.01f, turnSpeedDegreesPerSecond);
        tierAExitDistance = Mathf.Max(tierAEnterDistance, tierAExitDistance);
        hitHoldSeconds = Mathf.Max(0f, hitHoldSeconds);
        hitReleaseSeconds = Mathf.Max(0.01f, hitReleaseSeconds);
    }

    #endregion
}
