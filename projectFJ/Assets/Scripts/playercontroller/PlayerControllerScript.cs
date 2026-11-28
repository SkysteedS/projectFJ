using UnityEngine;
using UnityEngine.Animations.Rigging;
using UnityEngine.InputSystem;

public enum PlayerHanding
{
    Unarmed = 0,
    Rifle = 1,
    Pistol = 2,  // 手枪
    Grenade = 3
}

public enum PlayerHandPosture
{
    Normal = 0,
    Aiming = 1,
    ThrowingGrenade = 2,
    /// <summary>投掷后的**回收手雷**走廊（Reget Grenade：把下一颗掏出来并挂回手上）。
    /// 独立取值让动画层能按 `hand posture` 分相：身体层（body layer）的投掷状态以 `== ThrowingGrenade`
    /// 为门 —— 投掷段一结束门即关闭，身体按自己的 Exit Time 混合回正、不会被重新进入（重播投掷）。</summary>
    RegettingGrenade = 3
}

public enum PlayerBodyPosture
{
    Ground = 0,
    Jumping = 1,
    Climbing = 2,
    ClimbTopOut = 3
}

/// <summary>
/// 玩家主体类（组合器 + 唯一裁决者）：持组件引用、桥接输入、注册状态/转换边、同步动画姿态参数、回写程序化 IK。
/// - 组件持有：Animator / CharacterController / 主相机 / IK 约束 / 武器根与轴点（Inspector 装配，语义见各字段注释）。
/// - 输入桥接：`Get*Input` 回调由 InputSystem 按方法名绑定，方法体只转发到 `InputActionBridge`。
/// - 状态机装配：`InitStateMachine` 注册全部状态与转换边（数据驱动的唯一变更点）。
/// - 每帧次序（Update）：帧快照捕获 → 瞄准请求缓存 → 着地探测 → IK 权重回写 → 机器裁决 →
///   姿态参数同步 → 换枪轨迹接管 → 瞄准进出手部混合；LateUpdate 在 Animator 求值之后应用轴点旋转。
/// 可调数值见 PlayerMotionValuesSO；状态类见 States/（分层继承链）；架构见 player-controller-design.md。
/// </summary>
public class PlayerControllerScript : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用角色主体、状态机与各状态类的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    /// <summary>供 PlayerContext / 状态机与普通状态类读取的日志主开关。</summary>
    public bool LogsEnabled => enableLogs;

    #region Animator 哈希（参数 + Tag；状态类直接引用本类公开静态成员；语义见各注释）
    /// <summary>body posture（Int）：0 着地 / 1 滞空 / 2 攀爬 / 3 登顶（对应 PlayerBodyPosture）。</summary>
    public static readonly int AnimBodyPosture = Animator.StringToHash("body posture");
    /// <summary>hand posture（Int）：0 正常 / 1 瞄准 / 2 投掷手雷（投掷段走廊）/ 3 回收手雷（回收段走廊），
    /// 对应 PlayerHandPosture。动画层按它分相（body layer 的投掷状态以 ==2 为门）。</summary>
    public static readonly int AnimHandPosture = Animator.StringToHash("hand posture");
    /// <summary>player handing（Int）：0 空手 / 1 步枪 / 2 手枪 / 3 手雷（对应 PlayerHanding）。</summary>
    public static readonly int AnimPlayerHanding = Animator.StringToHash("player handing");
    /// <summary>vertical speed（Float）：水平面内【前后轴】速度（m/s），非瞄准时全速计入此轴。</summary>
    public static readonly int AnimVerticalSpeed = Animator.StringToHash("vertical speed");
    /// <summary>horizontal speed（Float）：水平面内【左右轴】速度（m/s），非瞄准时为 0。</summary>
    public static readonly int AnimHorizontalSpeed = Animator.StringToHash("horizontal speed");
    /// <summary>falling speed（Float）：【垂直方向】速度（原始 m/s，正值向上 / 负值向下，越界由混合树钳制）。</summary>
    public static readonly int AnimFallingSpeed = Animator.StringToHash("falling speed");
    /// <summary>程序化 IK 权重（Float）：由动画状态机全权管理，脚本只读取回写 constraint.weight。</summary>
    public static readonly int AnimRightHandIKWeight = Animator.StringToHash("right hand ik weight");
    public static readonly int AnimLeftHandIKWeight = Animator.StringToHash("left hand ik weight");
    public static readonly int AnimRightLegIKWeight = Animator.StringToHash("right leg ik weight");
    public static readonly int AnimLeftLegIKWeight = Animator.StringToHash("left leg ik weight");

    /// <summary>步枪瞄准 IK 权重（Float）：控制器里已定义该参数；脚本侧当前没有读写点
    /// （保留声明以便按参数名检索，接线后由动画侧或 IK 回写使用）。</summary>
    public static readonly int AnimRifleAimIKWeight = Animator.StringToHash("rifle ik weight");
    public static readonly int AnimHeadAimIKWeight = Animator.StringToHash("head ik weight");
    public static readonly int AnimBodyAimIKWeight = Animator.StringToHash("body ik weight");

    public static readonly int AnimRightArmChainIKWeight = Animator.StringToHash("right arm chain ik weight");
    public static readonly int AnimLeftArmChainIKWeight = Animator.StringToHash("left arm chain ik weight");

    /// <summary>登顶动画 Tag（对应 Animator 控制器中 climb to end 状态的 m_Tag）：登顶状态类判进度、
    /// 本类调试区打印 Tag 标记共用同一份来源（`ClimbTopOutStateBase` 直接引用本成员，不再内联 StringToHash）。</summary>
    public static readonly int ClimbToEndTagHash = Animator.StringToHash("ClimbToEnd");
    #endregion

    #region 类内结构常量（IK 混合判定）
    /// <summary>IK 权重"已参与混合"的下限：低于它视为该套 IK 未生效（瞄准进出双手 target 对齐的判定阈值）。</summary>
    const float IkBlendOverlapEpsilon = 0.005f;
    #endregion

    #region 组件引用
    Animator animator;
    CharacterController characterController;
    Transform playerTransform;
    Camera mainCamera;

    /// <summary>步枪根（PlayerControllerScript.Rifle）：步枪 IK 锚点的武器根参照，拔/收枪动画事件（GrabRifle/PutRifle）切挂点与换枪轨迹接管都按它解析 WeaponSwitch；由你在场景拖入，场景装配前可为空。</summary>
    public GameObject Rifle;
    /// <summary>手枪根（PlayerControllerScript.Pistol）：手枪正常状态左手 IK 目标参照；由你在场景拖入，场景装配前可为空。</summary>
    public GameObject Pistol;
    /// <summary>手雷根（PlayerControllerScript.Grenade）：拔/收手雷动画事件切挂点用（GrabGrenade/PutGrenade）；由你在场景拖入，场景装配前可为空。</summary>
    public GameObject Grenade;
    /// <summary>右手腕（PlayerControllerScript.RightHandWrist）：退出瞄准时枪根要恢复的父级（为空时退回进入前的父级）；由你在场景拖入，场景装配前可为空。</summary>
    public GameObject RightHandWrist;

    /// <summary>
    /// 玩家数据（背包）：**手雷进入边要查它的手雷储备**（见 <see cref="HasGrenadeAmmo"/>）。
    /// 枪械进入边不查它——枪永远是那把枪，没子弹只是打不响；手雷则"武器与弹药是同一个东西"。
    /// </summary>
    public PlayerData playerData;

    /// <summary>
    /// 交互物聚合视图（InteractableItem 模块）：非瞄准状态按交互键时请它把请求发给视图的第一个
    /// （= HUD 列表最上面那一个，InteractableDesign.md §10.1）。未装配时按交互键只打一条 DEBUG。
    /// 注意：它是**聚合器**（内部能看到多个管理器），不是管理器本身。
    /// </summary>
    public InteractableAggregator interactables;

    [Tooltip("轴点（旋转不变点/枪托抵肩点）：由你在场景放置并拖入；是 Multi-Aim 的约束对象。父级与位置只读（脚本不写）；旋转由瞄准态推进、由主体类 LateUpdate 每帧写入（ctx.AxisPointRotation）")]
    public Transform aimAxisPoint;

    [Tooltip("枪根作为轴点子级时的 localPosition（offset）：瞄准期间每帧写入，Inspector 调整后立即生效")]
    public Vector3 aimAxisOffset = Vector3.zero;

    [Tooltip("手枪根作为轴点子级时的 localPosition（offset）：手枪瞄准期间每帧写入；手枪与步枪到轴点的距离不同，需单独标定，Inspector 调整后立即生效")]
    public Vector3 pistolAimAxisOffset = Vector3.zero;

    [Tooltip("手雷轴点（肘部附近）：手雷瞄准/抛掷俯仰的旋转原点；由你在场景放置并拖入。父级与位置只读（脚本不写）；旋转由瞄准态推进、由主体类 LateUpdate 每帧写入（ctx.AxisPointRotation）")]
    public Transform grenadeAimAxisPoint;

    [Tooltip("手雷根作为轴点子级时的 localPosition（offset）：手雷瞄准期间每帧写入；肘部到手雷握持点的标定值，Inspector 调整后立即生效")]
    public Vector3 grenadeAimAxisOffset = Vector3.zero;

    [Tooltip("手雷根作为轴点子级时的 localRotation（Euler）：手雷横握需要相对轴点的旋转标定（步枪/手枪瞄准姿态竖直、localRotation 恒等即可；手雷投掷前为横向，需把模型朝向转到目标方向）")]
    public Vector3 grenadeAimAxisLocalEuler = Vector3.zero;

    [Tooltip("相机后坐执行端（player camera 上的 CameraRecoil，须实现 ICameraRecoil，见 ShootDesign.md §7.4 / §7.5）：留空则在 Start 一次性在场景内查找；找不到只告警一次（射击本身不受影响，只是相机后坐不施加）")]
    public MonoBehaviour cameraRecoil;

    /// <summary>右手 TwoBoneIK 约束（持械常态接管右臂；target 由状态类/主体类按标定值写入）。</summary>
    public TwoBoneIKConstraint rightHandConstraint;
    /// <summary>右臂 ChainIK 约束（瞄准态与投掷/回收走廊接管右臂：target 每帧写"腕-枪相对位姿 × 枪根位姿"）。</summary>
    public ChainIKConstraint rightArmChainConstraint;
    /// <summary>左手 TwoBoneIK 约束（常态左手贴握护木/手枪；target 由状态类写入）。</summary>
    public TwoBoneIKConstraint leftHandConstraint;
    /// <summary>左臂 ChainIK 约束（瞄准态接管左臂：与右手同一套混合公式，两端点在武器局部空间表达）。</summary>
    public ChainIKConstraint leftArmChainConstraint;
    /// <summary>右腿 TwoBoneIK 约束（攀爬脚步 IK；target 由攀爬状态每帧写入）。</summary>
    public TwoBoneIKConstraint rightLegConstraint;
    /// <summary>左腿 TwoBoneIK 约束（攀爬脚步 IK；target 由攀爬状态每帧写入）。</summary>
    public TwoBoneIKConstraint leftLegConstraint;

    /// <summary>头部 Multi-Aim 约束（瞄准/攀爬时只移动其 sourceObjects[0] 目标点的位置来定方向，装配引用不改）。</summary>
    public MultiAimConstraint headAimConstraint;
    /// <summary>胸部 Multi-Aim 约束（同头部：只移动目标点位置；权重由动画参数经 SetIKweight 回写）。</summary>
    public MultiAimConstraint bodyAimConstraint;

    // 三个武器根的挂点切换组件缓存（Start 一次性解析；动画事件路径只读缓存，不再每次 GetComponentInChildren）
    WeaponSwitch rifleSwitch;
    WeaponSwitch pistolSwitch;
    WeaponSwitch grenadeSwitch;
    bool warnedRifleSwitch;    // 对应武器根未指派 / WeaponSwitch 缺失时只告警一次（动画事件可能逐帧触发，防刷屏）
    bool warnedPistolSwitch;
    bool warnedGrenadeSwitch;
    bool warnedThrowOutsideCorridor;   // 投掷事件在走廊外触发（动画配置错）只告警一次
    #endregion

    // 输入（帧快照数据层，实现见 PlayerInputState.cs）
    [Header("输入")]
    [SerializeField] PlayerInputState input = new PlayerInputState();

    // 运动数值（物理常量 + 纯计算，见 PlayerMotionValuesSO.cs；资产单例承载，组件只持引用——Play Mode 中改资产即实时全局生效）
    [Header("运动数值")]
    [SerializeField] PlayerMotionValuesSO motionValues;

    #region 物理探测（着地判定：替代 CharacterController.isGrounded——边缘帧级抽搐，见 GroundProbe.cs）
    [Header("着地探测")]
    [SerializeField] GroundProbe groundProbe = new GroundProbe();

    [Header("墙面探测（攀爬检测，参数化射线阵列，见 WallProbe.cs）")]
    [SerializeField] WallProbe wallProbe = new WallProbe();
    #endregion

    #region 调试可视化（Gizmos：开关配置 + 全部绘制；仅编辑器/开发构建调用，与业务逻辑隔离）
    // Gizmos 绘制尺寸（m）：调试可视化专用，不参与任何运行期逻辑
    const float AimPointGizmoRadius = 0.06f;          // 瞄准落点线框球半径
    const float ClimbIkTargetGizmoRadius = 0.09f;     // 攀爬手部 IK 目标线框球半径
    const float ClimbHandGizmoRadius = 0.06f;         // 攀爬手骨（腕）实际位置线框球半径
    const float TopOutAnchorGizmoRadius = 0.08f;      // 登顶探测手掌锚点线框球半径
    const float TopOutProbeGizmoRadius = 0.06f;       // 登顶探测起点/终点线框球半径（扫掠体两端球另按 topOutProbeRadius 画）
    const float TopOutGrabPointGizmoRadius = 0.1f;    // 登顶抓取点（墙顶扫描/兜底快照）线框球半径

    [Header("调试 Gizmos（全部默认关闭；勾选后按类别在 Scene 视图显示）")]
    [Tooltip("瞄准调试（相机瞄准线/落点）")]
    [SerializeField] bool showAimGizmos;
    [Tooltip("攀爬手/脚 IK 调试（目标、手骨实际位置、连线）")]
    [SerializeField] bool showClimbIkGizmos;
    [Tooltip("登顶到顶探测调试（手掌锚点、向上竖线、探测胶囊与颜色）")]
    [SerializeField] bool showClimbTopOutGizmos;
    [Tooltip("墙面探测阵列调试（选中角色时显示；编辑模式下开启即实时预览命中）")]
    [SerializeField] bool showWallProbeGizmos;
    [Tooltip("着地探测调试（选中角色时显示）")]
    [SerializeField] bool showGroundProbeGizmos;
    /// <summary>编辑模式/运行时选中角色时显示着地/墙面探测 Gizmos（受对应开关门控）。</summary>
    void OnDrawGizmosSelected()
    {
        if (showGroundProbeGizmos)
        {
            // 编辑模式下 characterController 尚未在 Start 赋值：仅本分支按需兜底查找一次（开关关闭时不做任何查找）
            var cc = characterController != null ? characterController : GetComponent<CharacterController>();
            groundProbe.DrawGizmos(transform, cc);
        }
        if (showWallProbeGizmos) wallProbe.DrawGizmos(transform, transform.forward);
    }

    /// <summary>
    /// 调试可视化（Scene 视图常驻，运行时生效）：
    /// - 瞄准：落点（命中=青线绿球 / 远点=黄线黄球）；
    /// - 攀爬 IK（showClimbIkGizmos 且正攀爬时）：青色 = 双手 IK 目标，
    ///   黄色 = 手骨（腕）实际位置，红色 = 目标到手骨连线（线越长 = IK 越没拉到位）。
    /// - 登顶探测（showClimbTopOutGizmos）：手掌锚点上方射向墙面的【竖直胶囊】扫掠（两端球按配置半径画）——
    ///   黄色 = 命中墙面侧面（仍在爬），绿色 = 未命中（已越过墙顶、到顶候选）。
    /// 以上均需对应开关开启（默认全关）。
    /// </summary>
    void OnDrawGizmos()
    {
        if (showAimGizmos) DrawAimGizmos();
        if (showClimbIkGizmos) DrawClimbIkGizmos();
        if (showClimbTopOutGizmos) DrawClimbTopOutGizmos();
    }

    void DrawAimGizmos()
    {
        if (context == null || !context.LastAimValid) return;

        Gizmos.color = context.LastAimHit
            ? new Color(0.2f, 1f, 0.4f)   // 命中（绿）
            : new Color(1f, 0.8f, 0.2f);  // 远点（黄）
        if (mainCamera != null)
            Gizmos.DrawLine(mainCamera.transform.position, context.LastAimPoint);
        Gizmos.DrawWireSphere(context.LastAimPoint, AimPointGizmoRadius);

    }

    /// <summary>攀爬手部 IK 调试绘制（攀爬状态经 PlayerContext 每帧写入；非攀爬时 ClimbIkDebugActive = false 不绘制）。</summary>
    void DrawClimbIkGizmos()
    {
        if (context == null || !context.ClimbIkDebugActive) return;

        // IK 目标位置（青色线框）
        Gizmos.color = Color.cyan;
        Gizmos.DrawWireSphere(context.ClimbLeftTarget, ClimbIkTargetGizmoRadius);
        Gizmos.DrawWireSphere(context.ClimbRightTarget, ClimbIkTargetGizmoRadius);

        // IK 目标轴向（调旋转偏移时参考）：红 = 目标 +X、绿 = +Y、蓝 = +Z
        if (leftHandConstraint != null && leftHandConstraint.data.target != null)
            DrawTargetAxes(leftHandConstraint.data.target);
        if (rightHandConstraint != null && rightHandConstraint.data.target != null)
            DrawTargetAxes(rightHandConstraint.data.target);
        if (leftLegConstraint != null && leftLegConstraint.data.target != null)
            DrawTargetAxes(leftLegConstraint.data.target);
        if (rightLegConstraint != null && rightLegConstraint.data.target != null)
            DrawTargetAxes(rightLegConstraint.data.target);

        // 手骨实际位置（黄色线框）
        Gizmos.color = Color.yellow;
        Gizmos.DrawWireSphere(context.ClimbLeftHandPos, ClimbHandGizmoRadius);
        Gizmos.DrawWireSphere(context.ClimbRightHandPos, ClimbHandGizmoRadius);

        // 目标与手骨连线：线越长说明 IK 越没拉到位
        Gizmos.color = Color.red;
        Gizmos.DrawLine(context.ClimbLeftTarget, context.ClimbLeftHandPos);
        Gizmos.DrawLine(context.ClimbRightTarget, context.ClimbRightHandPos);
    }

    /// <summary>
    /// 登顶到顶探测调试绘制（攀爬状态经 PlayerContext 每帧写入；非攀爬/未开启调试时 TopOutProbeActive = false 不绘制）：
    /// 白圈 = 被选中的手掌锚点（TwoBoneIK target），白色竖线 = 向上偏移；探测【竖直胶囊】——按 topOutProbeHeight
    /// 与 topOutProbeRadius 画出两端球（便于判断某条接缝能否被漏过），黄色 = 命中墙面侧面（仍在爬），
    /// 绿色 = 未命中（已越过墙顶、到顶候选）；终点球画在墙面表面（命中时）或扫掠尽头（未命中时）。
    /// 登顶期间另画抓取点调试：品红球 = 墙顶扫描 + topOutMatchPositionOffset 后的 MatchTarget 目标（含扫描起点→抓取点连线），
    /// 橙色球 = 扫描失败回退的 IK target 快照（说明抓取点不是缘上，需调扫描参数）。
    /// </summary>
    void DrawClimbTopOutGizmos()
    {
        if (context == null) return;

        if (context.TopOutProbeActive)
        {
            // 手掌锚点（被选中的高位手 target）
            Gizmos.color = Color.white;
            Gizmos.DrawWireSphere(context.TopOutProbeAnchor, TopOutAnchorGizmoRadius);
            // 向上偏移竖线：锚点 → 扫掠起点（起点沿墙面法线外拉，横向偏移很小）
            Gizmos.DrawLine(context.TopOutProbeAnchor, context.TopOutProbeOrigin);

            // 探测扫掠体（竖直胶囊：两端球按配置半径画，便于判断缝隙能否漏过）：
            // 黄色 = 命中墙面侧面（仍在爬）；绿色 = 未命中（到顶候选）
            Gizmos.color = context.TopOutProbeHitWall ? Color.yellow : Color.green;
            Gizmos.DrawLine(context.TopOutProbeOrigin, context.TopOutProbeEnd);
            float probeRadius = Mathf.Max(context.Values.topOutProbeRadius, TopOutProbeGizmoRadius);
            float probeHalfHeight = Mathf.Max(0f, context.Values.topOutProbeHeight) * 0.5f;
            Gizmos.DrawWireSphere(context.TopOutProbeOrigin + Vector3.up * probeHalfHeight, probeRadius);
            Gizmos.DrawWireSphere(context.TopOutProbeOrigin - Vector3.up * probeHalfHeight, probeRadius);
            Gizmos.DrawWireSphere(context.TopOutProbeEnd, TopOutProbeGizmoRadius);
        }

        // 登顶抓取点（Enter 一次性写入；退出登顶后清空）
        if (context.TopOutGrabPointValid)
        {
            Gizmos.color = context.TopOutGrabUsedScan ? Color.magenta : new Color(1f, 0.5f, 0f);
            Gizmos.DrawLine(context.TopOutGrabScanOrigin, context.TopOutGrabPoint);
            Gizmos.DrawWireSphere(context.TopOutGrabPoint, TopOutGrabPointGizmoRadius);
        }
    }

    /// <summary>以 target 位置为原点绘制三色轴向（调参参照：红 X / 绿 Y / 蓝 Z）。</summary>
    static void DrawTargetAxes(Transform t)
    {
        const float axisLen = 0.12f;
        Gizmos.color = Color.red;
        Gizmos.DrawRay(t.position, t.right * axisLen);
        Gizmos.color = Color.green;
        Gizmos.DrawRay(t.position, t.up * axisLen);
        Gizmos.color = Color.blue;
        Gizmos.DrawRay(t.position, t.forward * axisLen);
    }

    #endregion

    #region 状态机（扁平单机：当前状态类实例 + 状态字典 + 转换边表）
    PlayerStateMachine machine;   // 唯一状态机（裁决 + 切换执行）
    PlayerContext context;        // 状态类的只读通道

    /// <summary>当前手持装备（只读）：HUD 等外部观察方据此读取对应弹药；状态机未初始化时返回空手。</summary>
    public PlayerHanding CurrentHanding => machine != null ? machine.Handing : PlayerHanding.Unarmed;

    /// <summary>玩家状态上下文（只读）：与状态类使用同一份共享引用集合。</summary>
    public PlayerContext Context => context;

    #endregion

    #region IK 权重回写（Animator 参数 → constraint.weight）
    // IK 权重值缓存（float.NaN 初值保证首帧必写；同值帧跳过 constraint.weight 赋值）
    float lastRightHandWeight = float.NaN;
    float lastLeftHandWeight = float.NaN;
    float lastRightLegWeight = float.NaN;
    float lastLeftLegWeight = float.NaN;
    float lastRightArmChainWeight = float.NaN;
    float lastLeftArmChainWeight = float.NaN;
    float lastHeadAimWeight = float.NaN;
    float lastBodyAimWeight = float.NaN;

    /// <summary>
    /// IK 权重桥接（架构约定：权重由动画层参数控制，此处只做"读参数 → 回写 constraint.weight"）。
    /// 每帧读取动画参数并回写对应约束；约束未装配时跳过（null 防御，避免空手场景也 NRE）。
    /// 值缓存：仅当读到的参数与上次写入不同才赋 constraint.weight（多数帧同值，跳过赋值开销）。
    /// </summary>
    void SetIKweight()
    {
        WriteConstraintWeight(rightHandConstraint, AnimRightHandIKWeight, ref lastRightHandWeight);
        WriteConstraintWeight(leftHandConstraint, AnimLeftHandIKWeight, ref lastLeftHandWeight);
        WriteConstraintWeight(rightLegConstraint, AnimRightLegIKWeight, ref lastRightLegWeight);
        WriteConstraintWeight(leftLegConstraint, AnimLeftLegIKWeight, ref lastLeftLegWeight);
        WriteConstraintWeight(rightArmChainConstraint, AnimRightArmChainIKWeight, ref lastRightArmChainWeight);
        WriteConstraintWeight(leftArmChainConstraint, AnimLeftArmChainIKWeight, ref lastLeftArmChainWeight);
        WriteConstraintWeight(headAimConstraint, AnimHeadAimIKWeight, ref lastHeadAimWeight);
        WriteConstraintWeight(bodyAimConstraint, AnimBodyAimIKWeight, ref lastBodyAimWeight);
    }

    void WriteConstraintWeight(TwoBoneIKConstraint constraint, int paramHash, ref float lastWeight)
    {
        if (constraint == null) return;
        float next = animator.GetFloat(paramHash);
        if (lastWeight == next) return;
        lastWeight = next;
        constraint.weight = next;
    }

    void WriteConstraintWeight(ChainIKConstraint constraint, int paramHash, ref float lastWeight)
    {
        if (constraint == null) return;
        float next = animator.GetFloat(paramHash);
        if (lastWeight == next) return;
        lastWeight = next;
        constraint.weight = next;
    }

    void WriteConstraintWeight(MultiAimConstraint constraint, int paramHash, ref float lastWeight)
    {
        if (constraint == null) return;
        float next = animator.GetFloat(paramHash);
        if (lastWeight == next) return;
        lastWeight = next;
        constraint.weight = next;
    }
    #endregion

    #region 换枪轨迹接管（右手 TwoBoneIK target）
    /// <summary>
    /// 拔枪（Grab Rifle）/ 收枪（Put Rifle）期间接管右手 TwoBoneIK target 轨迹——
    /// 替代原 grab/put ik clip 里的 target TRS 曲线（clip 只保留权重曲线）。
    /// 背景：clip 一旦绑定 target，Animator 的 Write Defaults 会在切换帧（如 Grab Rifle→Rifle Idle）
    /// 把 target 写回初始化时缓存的场景值 → 与状态类标定写入竞态一帧；去掉绑定后 Animator 不再写它，
    /// 轨迹改由本方法按 "Switching Weapon" 动画进度逐帧写入（脚本侧唯一权威，时序同状态类 Update 写入）。
    /// 轨迹 = 标定位（chestRightHandAnchorLocalPosition/Euler）→ 中段位（rifleSwitchIkMidLocalPosition/Euler）
    /// → 回到标定位；grab/put 的离位/中段/回归时间窗取自原 clip 关键帧，见 PlayerMotionValuesSO。
    /// 非切换动画帧直接返回：常态由 Rifle_Normal_Ground_State.WriteRightHandCalibratedPose 维持标定值。
    /// 手枪/手雷不启用本接管：掏/收动作简单，拔枪/持枪帧由各自状态每帧直接写标定值。
    /// </summary>
    void UpdateRightHandSwitchIkTarget()
    {
        if (context == null || rightHandConstraint == null) return;
        Transform target = rightHandConstraint.data.target;
        if (target == null) return;

        // 切换动画（Grab/Put Rifle，tag "Switching Weapon"）未播放 → 不接管（状态类写标定值）
        if (!context.TryGetWeaponSwitchAnimProgress(out float nt)) return;

        // 判别收枪还是拔枪：机器在 SlotRifle 按下当帧即切到空手/步枪，动画层随后/同时播 Put/Grab Rifle。
        // 收枪不能只看当前 Handing（收任何武器后都是 Unarmed），用切换前手持识别是否步枪收枪；
        // 手枪/手雷不采用本接管（掏/收动作简单，拔枪/持枪帧由状态直接写标定值），在此排除。
        bool isGrab = context.Handing == PlayerHanding.Rifle;
        bool isPutRifle = context.Handing == PlayerHanding.Unarmed
                          && context.Motion.PreviousHanding == PlayerHanding.Rifle;
        if (!isGrab && !isPutRifle) return;

        // 换枪轨迹接管与"瞄准退出混合"互斥：拔/收枪期间右手 target 由本方法按动画进度写入（轨迹里没有标定位），
        // 因此作废退出瞄准快照——unarmed idle 就是从换枪过来的，那段手臂 IK 走本方法而不是瞄准混合。
        context.ClearAimExitBlend();

        PlayerMotionValuesSO v = context.Values;
        float t = Mathf.Clamp01(nt);

        // 位置与旋转在原 clip 中的关键帧时间窗不同，分别采样（原 clip 关键帧间为 0 切线，
        // 离位段与回归段各用 SmoothStep 逼近）
        bool isPut = isPutRifle;
        SwitchIkWindow posWin = isGrab ? v.grabSwitchPositionWindow : v.putSwitchPositionWindow;
        SwitchIkWindow rotWin = isGrab ? v.grabSwitchRotationWindow : v.putSwitchRotationWindow;
        float posF = SampleSwitchIkDip(t, posWin);
        float rotF = SampleSwitchIkDip(t, rotWin);

        target.localPosition = Vector3.Lerp(v.chestRightHandAnchorLocalPosition,
                                            v.rifleSwitchIkMidLocalPosition, posF);
        target.localRotation = Quaternion.Euler(
            Vector3.Lerp(v.chestRightHandAnchorLocalEuler, v.rifleSwitchIkMidLocalEuler, rotF));

        if (v.rightHandIkFrameDebugLog)
        {
            if (enableLogs) Debug.Log($"[RightHandIK] Switch f{Time.frameCount} {target.name} " +
                      $"nt={t:F3} posBlend={posF:F2} rotBlend={rotF:F2} localPos={target.localPosition:F3} " +
                      $"localRot={target.localRotation.eulerAngles:F1} (grab={isGrab})");
        }
    }

    /// <summary>切换 IK 中段轨迹采样：标定位 → 中段位 → 标定位（0..1，窗内 SmoothStep 缓动）。</summary>
    static float SampleSwitchIkDip(float t, SwitchIkWindow window)
    {
        if (t <= window.rampInStart || t >= window.rampOutEnd) return 0f;
        if (t < window.dipMid)
            return SmoothStep01((t - window.rampInStart) / (window.dipMid - window.rampInStart));
        return 1f - SmoothStep01((t - window.dipMid) / (window.rampOutEnd - window.dipMid));
    }

    /// <summary>归一化缓动（smoothstep，0→1 两端零导数，与原 0 切线关键帧语义一致）。</summary>
    static float SmoothStep01(float t) => t * t * (3f - 2f * t);
    #endregion

    #region 瞄准进出手部混合（TwoBoneIK ↔ ChainIK target 对齐）
    /// <summary>
    /// 瞄准进出交叉淡化帧处理双手两套 IK 的 target 对齐：
    /// 持枪站立时右臂由 TwoBoneIK（target = 标定位，Chest 子物体）接管；
    /// 瞄准时右臂由 ChainIK（target = 瞄准腕位，AimingGroundStateBase 每帧写入）接管。
    /// 动画层在正常/瞄准状态间 crossfade 时两者权重同时 > 0，若两 target 各执一词，
    /// 同一手臂链会被解向两个不同位姿 → 扭转/争抢（此前 target 由动画绑定跟随混合，
    /// 脚本接管后该自然混合消失，差异便暴露）。
    /// 本方法在权重重叠帧把两个 target 写到【同一世界位姿】：
    /// P = Lerp/Slerp(idle 端点, 瞄准端点, chainW/(twoW+chainW))，两个约束始终一致、不再争夺；
    /// 左右手走同一套公式（各读自己的权重），修复"退瞄准时右手先归位、左手滞后"的不同步。
    ///
    /// 两端点必须都是【有效值，且不被本方法写污染】——这是进/出两个方向唯一的分歧点：
    /// - idle 端点：锚点标定值实时还原到世界（右手 = Chest 子物体锚点；左手 = 武器根 × 护木锚点），
    ///   每帧重算，与被写进 target 的值无关；
    /// - 瞄准端点：进瞄准 = 瞄准状态【本帧刚写入】的 ChainIK target（活值）；
    ///   退出瞄准 = 瞄准状态退出瞬间的【快照】（ctx.AimExitBlend*，见 AimingGroundStateBase.Exit）——
    ///   退出后瞄准状态不再写 target，若此时仍读 chain target 当前值，读到的其实是本方法上一帧
    ///   自己写下的中间值，混合因子逐帧复合（剩余距离 = ∏t）→ 手被指数式拉回 idle 位，
    ///   即"退出比进场快得多、右手尤其明显"的根因。
    /// 权重单一侧（TwoBoneIK 或 ChainIK 接近 0）由对应状态自行维持，本方法不介入。
    /// </summary>
    void UpdateAimHandIkBlendTargets()
    {
        if (context == null) return;
        if (rightHandConstraint == null || rightArmChainConstraint == null) return;

        // 换枪动画期间（拔枪/收枪；unarmed idle 就是从拔枪过来的）手臂 pose 与 target 由换枪流程接管
        // （见 UpdateRightHandSwitchIkTarget），瞄准目标统一不介入——否则两者会抢写同一个 target。
        if (context.IsWeaponSwitchAnimPlaying()) return;

        Transform twoBoneTarget = rightHandConstraint.data.target;
        Transform chainTarget = rightArmChainConstraint.data.target;
        if (twoBoneTarget == null || chainTarget == null) return;

        float twoWeight = rightHandConstraint.weight;
        float chainWeight = rightArmChainConstraint.weight;

        // 退出瞄准快照的生命周期：混合结束（ChainIK 权重归零）或手持已变（退出瞄准后又收枪）→ 作废，
        // 避免下一轮进瞄准/下一次持枪时误用旧瞄准位。
        if (context.AimExitBlendActive
            && (chainWeight <= IkBlendOverlapEpsilon || context.Handing != context.AimExitBlendHanding))
        {
            context.ClearAimExitBlend();
        }

        if (twoWeight <= IkBlendOverlapEpsilon || chainWeight <= IkBlendOverlapEpsilon) return;

        PlayerMotionValuesSO v = context.Values;

        // 持枪标定位：标定值（Chest 局部）还原到世界——按当前手持选择锚点：
        // 手枪用 pistolRightHandAnchor*、手雷用 grenadeRightHandAnchor*、其余（步枪）用 chestRightHandAnchor*
        PlayerHanding handing = context.Handing;

        // 空手：状态类不写手部 IK target（Unarmed 的 WriteHands 是空实现），该 target 归换枪轨迹/动画所有，
        // 瞄准目标混合不介入（否则会拿步枪/手枪锚点去拉空手手臂）。
        if (handing == PlayerHanding.Unarmed) return;

        bool isPistol = handing == PlayerHanding.Pistol;
        bool isGrenade = handing == PlayerHanding.Grenade;
        Vector3 holdAnchorLocalPos = isPistol
            ? v.pistolRightHandAnchorLocalPosition
            : isGrenade
                ? v.grenadeRightHandAnchorLocalPosition
                : v.chestRightHandAnchorLocalPosition;
        Vector3 holdAnchorLocalEuler = isPistol
            ? v.pistolRightHandAnchorLocalEuler
            : isGrenade
                ? v.grenadeRightHandAnchorLocalEuler
                : v.chestRightHandAnchorLocalEuler;
        Quaternion holdAnchorLocalRot = Quaternion.Euler(holdAnchorLocalEuler);

        // 手雷标定未完成（锚点全 0）时状态类本身就跳过写入（见 Grenade_Normal_Ground_State），
        // 这里同样不参与——否则会把右手拉向 Chest 原点，比"不混合"更糟。
        if (isGrenade && holdAnchorLocalPos == Vector3.zero && holdAnchorLocalEuler == Vector3.zero) return;

        Transform anchor = twoBoneTarget.parent;
        Vector3 holdPos = anchor != null
            ? anchor.TransformPoint(holdAnchorLocalPos)
            : twoBoneTarget.position;
        Quaternion holdRot = anchor != null
            ? anchor.rotation * holdAnchorLocalRot
            : twoBoneTarget.rotation;

        // 瞄准端点（右手）：进瞄准 = 本帧瞄准状态刚写入的 ChainIK target 活值；
        // 退出瞄准 = 退出瞬间的快照——瞄准状态此后不再写 target，若仍读 target 当前值，
        // 读到的是本方法上一帧自己写下的中间值，混合因子会逐帧复合（剩余距离 = ∏t）。
        Vector3 aimPos = context.AimExitBlendActive ? context.AimExitRightWristPosition : chainTarget.position;
        Quaternion aimRot = context.AimExitBlendActive ? context.AimExitRightWristRotation : chainTarget.rotation;

        // 混合因子随权重比例推进：0 = idle 位 … 1 = 瞄准位（两端点都必须是有效值，见方法注释）
        float t = chainWeight / (twoWeight + chainWeight);
        WriteTwoTargets(twoBoneTarget, chainTarget, holdPos, holdRot, aimPos, aimRot, t);

        // 左手同一套处理（权重各自读）：修复退出瞄准时"右手已归位、左手还在追"的不同步
        UpdateLeftHandAimBlend(handing, v);
    }

    /// <summary>
    /// 左手目标统一（与右手同一公式，权重各自读），但两端点都在【武器局部空间】表达、再用武器当前位姿
    /// 转世界——与瞄准期间"腕-枪局部量 × 枪当前位姿"是同一种算法。右手不需要这么做：枪本身挂在右腕下，
    /// 跟着右手走；左手若用世界空间插值，冻结的瞄准点会与移动中的枪分离（退出瞬间手与枪错位）。
    /// idle 端点 = 护木锚点（步枪 gunLeftHandAnchorLocal*、手枪 pistolLeftHandAnchorLocal*）；
    /// 瞄准端点 = 进瞄准读瞄准状态本帧写入的 target 换算回局部 / 退出瞄准读退出瞬间的局部快照。
    /// 跳过：手雷（左手不写程序化 IK，左臂由动画驱动）、约束/武器根未装配、权重未重叠、
    /// 以及"退出瞄准但没有左手快照"（此时宁可不动，也不退回自引用的读值）。
    /// </summary>
    void UpdateLeftHandAimBlend(PlayerHanding handing, PlayerMotionValuesSO v)
    {
        if (handing == PlayerHanding.Grenade) return;
        if (leftHandConstraint == null || leftArmChainConstraint == null) return;

        Transform twoBoneTarget = leftHandConstraint.data.target;
        Transform chainTarget = leftArmChainConstraint.data.target;
        if (twoBoneTarget == null || chainTarget == null) return;

        float twoWeight = leftHandConstraint.weight;
        float chainWeight = leftArmChainConstraint.weight;
        if (twoWeight <= IkBlendOverlapEpsilon || chainWeight <= IkBlendOverlapEpsilon) return;

        // 退出瞄准：没有左手快照就不参与（否则 aimPos 会读到本方法上一帧写下的中间值）
        bool exitBlend = context.AimExitBlendActive;
        if (exitBlend && !context.AimExitBlendLeftValid) return;

        // 左手两端点都取【武器局部空间】值、再用武器当前位姿转世界——与瞄准期间"腕-枪局部量 × 枪当前位姿"
        // 是同一种算法；枪在两个状态之间怎么动，手都贴在同一处（世界空间插值时，冻结的瞄准点会与移动中的
        // 护木点分离，就是"退出瞬间手与枪错位"的来源）。
        Transform weaponRoot = handing == PlayerHanding.Pistol ? context.PistolRoot : context.RifleRoot;
        if (weaponRoot == null) return;
        Vector3 anchorLocalPos = handing == PlayerHanding.Pistol
            ? v.pistolLeftHandAnchorLocalPosition
            : v.gunLeftHandAnchorLocalPosition;
        Vector3 anchorLocalEuler = handing == PlayerHanding.Pistol
            ? v.pistolLeftHandAnchorLocalEuler
            : v.gunLeftHandAnchorLocalEuler;
        Quaternion anchorLocalRot = Quaternion.Euler(anchorLocalEuler);

        // 瞄准端点（局部）：退出瞄准 = 退出瞬间的局部快照；进瞄准 = 瞄准状态本帧写入的 target 换算回局部
        Vector3 aimLocalPos = exitBlend
            ? context.AimExitLeftWristLocalPosition
            : weaponRoot.InverseTransformPoint(chainTarget.position);
        Quaternion aimLocalRot = exitBlend
            ? context.AimExitLeftWristLocalRotation
            : Quaternion.Inverse(weaponRoot.rotation) * chainTarget.rotation;

        // 局部量插值后再转世界：t=1 取瞄准握位、t=0 取护木锚点（全程都贴在枪上，不会脱手）
        float t = chainWeight / (twoWeight + chainWeight);
        Vector3 holdPos = weaponRoot.TransformPoint(anchorLocalPos);
        Quaternion holdRot = weaponRoot.rotation * anchorLocalRot;
        Vector3 aimPos = weaponRoot.TransformPoint(aimLocalPos);
        Quaternion aimRot = weaponRoot.rotation * aimLocalRot;
        WriteTwoTargets(twoBoneTarget, chainTarget, holdPos, holdRot, aimPos, aimRot, t);
    }

    /// <summary>把两个约束 target 写到同一世界位姿（权重重叠帧公共写法）：t=0 取 idle 端点、t=1 取瞄准端点。</summary>
    static void WriteTwoTargets(Transform twoBoneTarget, Transform chainTarget,
                                Vector3 holdPos, Quaternion holdRot,
                                Vector3 aimPos, Quaternion aimRot, float t)
    {
        Vector3 pos = Vector3.Lerp(holdPos, aimPos, t);
        Quaternion rot = Quaternion.Slerp(holdRot, aimRot, t);
        twoBoneTarget.SetPositionAndRotation(pos, rot);
        chainTarget.SetPositionAndRotation(pos, rot);
    }
    #endregion

    #region 生命周期（Start / Update / LateUpdate）
    // 生命周期：Start 在首帧前调用一次（缓存组件引用并初始化状态机）
    void Start()
    {
        animator = GetComponent<Animator>();
        characterController = GetComponent<CharacterController>();
        playerTransform = transform;
        mainCamera = Camera.main;

        CacheWeaponSwitches();
        InitStateMachine();
    }

    /// <summary>
    /// 一次性解析三个武器根上的 WeaponSwitch 并缓存（动画事件路径只读缓存，不再每次 GetComponentInChildren）。
    /// 武器根未指派 / 组件缺失时解析为空，首次用到时由 SwitchWeaponMount 告警一次（不打断事件分发）。
    /// </summary>
    void CacheWeaponSwitches()
    {
        rifleSwitch = Rifle != null ? Rifle.GetComponentInChildren<WeaponSwitch>(true) : null;
        pistolSwitch = Pistol != null ? Pistol.GetComponentInChildren<WeaponSwitch>(true) : null;
        grenadeSwitch = Grenade != null ? Grenade.GetComponentInChildren<WeaponSwitch>(true) : null;
    }

    /// <summary>
    /// 解析相机后坐执行端（ICameraRecoil，见 ShootDesign.md §7.4 / §7.5，InitStateMachine 取用）：
    /// Inspector 指派优先；未指派时在场景内一次性查找 CameraRecoil（player camera 上的组件）。
    /// 找不到只告警一次 —— 射击节奏 / 弹道 / 枪械 offset 都不受影响，只是相机上抬与 roll 不施加。
    /// 解析在 Start 完成，运行期不再做任何物体 / 路径查询。
    /// </summary>
    ICameraRecoil ResolveCameraRecoil()
    {
        ICameraRecoil recoil = cameraRecoil as ICameraRecoil;
        if (recoil == null && cameraRecoil == null)
            recoil = FindObjectOfType<CameraRecoil>();

        if (recoil == null)
        {
            if (enableLogs) Debug.LogWarning(cameraRecoil != null
                ? "[PlayerControllerScript] cameraRecoil 未实现 ICameraRecoil，相机后坐不会生效。"
                : "[PlayerControllerScript] 场景内未找到 CameraRecoil（player camera 上的相机后坐组件），相机后坐不会生效。", this);
        }
        return recoil;
    }

    // 生命周期：Update 每帧执行帧快照捕获、着地探测、状态机调度与动画参数同步
    void Update()
    {
        input.Capture();        // 帧快照：必须在一切输入消费逻辑之前（输入层约定，见设计文档 §4）
        UpdateAimRequestQueue(); // 切枪动画期间按下的瞄准：缓存到动画结束（必须在机器裁决之前，此刻信号尚未被消费）
        if (context != null)
        {
            context.IsGrounded = groundProbe.Evaluate(playerTransform, characterController);  // 着地探测（去抖）
        }
        SetIKweight();
        machine?.Tick(context); // 状态机：信号裁决 → 持久边裁决 → 当前状态 Tick（注册为空时经 ?. 跳过）
        SyncAnimatorPostureParams(); // 姿态组合（body/hand/handing）每帧同步：状态切换后动画分支随之切换
        UpdateRightHandSwitchIkTarget(); // 拔/收枪切换帧：脚本按动画进度接管右手 target 轨迹（替代原 clip 内 target 曲线）
        UpdateAimHandIkBlendTargets();    // 瞄准进出交叉淡化帧：双手 TwoBoneIK 与 ChainIK 的 target 写到同一混合位姿（消除争夺扭转）
    }

    /// <summary>
    /// 轴点旋转的应用（LateUpdate 执行：保证在 Animator 求值之后，见下方说明）：
    /// 轴点仍是 Chest 的子级（位置跟随胸口，防穿模），但其【旋转】不再交给被胸部动画
    /// 逐帧扰动的 Multi-Aim 增量补偿（±限制的补偿额被动画消耗→移动/甩枪跟不上），
    /// 而是由瞄准状态在 Tick 中用 RotateTowards 以 aimAxisMaxRotSpeed 限速推进
    /// （确定性值 ctx.AxisPointRotation，见 AimingGroundStateBase.TickAxisRotation），
    /// 此处只做应用：写入轴点 worldRotation。
    /// 关键：双手 ChainIK target 与轴点写入使用【同一确定性旋转】——若在本处各自推进/
    /// 推算，两者会用到不同时点的旋转，导致"枪先转、手后算"的同帧错位穿模（已修复）。
    /// 轴点按手持选择：步枪/手枪 → aimAxisPoint（肩部附近）；手雷 → grenadeAimAxisPoint（肘部附近）。
    /// 轴向语义：沿用原枪口装配约定（aimAxis=Z_NEG）——aimAxisNegZ=true 时让轴点 -Z 指向瞄准点。
    /// </summary>
    void LateUpdate()
    {
        LogRightHandIkFrameEnd();   // 帧末调试日志：Animator 求值后、渲染前的实际值

        if (context == null || !context.AimRigActive) return;
        Transform pivot = context.Handing == PlayerHanding.Grenade
            ? context.GrenadeAxisPoint
            : context.AimAxisPoint;
        if (pivot == null) return;

        pivot.rotation = context.AxisPointRotation;
    }
    #endregion

    #region 输入缓存（切枪动画期间的瞄准请求）
    /// <summary>
    /// 瞄准输入的缓存（"切枪动画期间按下的瞄准不丢"）——解决"拔枪/拿手雷动画没播完就进瞄准"这一整类 IK 错位：
    /// 按下拔枪后，arms 层要播完切枪动作（tag `Switching Weapon`）才落到 idle，动画期间枪根还没挂回手上
    /// （`GrabRifle` / `GrabGrenade` 事件未触发）。若这时直接进瞄准，`BeginAimRig` 会：
    /// ① 捕获"手 vs 还在背上的枪"的错误握位；② 之后被挂点事件抢走枪根父级（`WeaponSwitch` 与瞄准接管同时驱动父级）；
    /// ③ 退出瞄准时把枪还原成错位姿势，连 idle 的左手 IK（以武器根为参照）一起错。
    /// 规则：**切枪动画期间不做瞄准裁决**（三条瞄准入口边都带 `!IsWeaponSwitchAnimPlaying()`）——
    /// - 按住模式：入口是每帧评估的持久边，动画结束当帧只要还按着就自动进瞄准，无需缓存；
    /// - 切换模式：按键是边沿（`AimPressed`），会被裁决丢弃，所以在按键当帧把请求缓存进 `ctx.AimRequestQueued`，
    ///   动画结束后由同一条持久边消费（条件里读 `AimRequestQueued`）；再按一次 = 取消缓存（与"切换瞄准"的开关语义一致）。
    /// **只缓存"掏枪"方向**：`Switching Weapon` tag 同时挂在掏枪与收枪动画上，光看 tag 分不出方向；
    /// 而收枪时状态机的手持已经切到空手，空手的"正常 × 着地"组合【没有瞄准入口边】可消费缓存，
    /// 请求会一直滞留到下次掏枪、在掏枪动画刚结束那一帧突然进瞄准（枪根/挂点还没稳 → 手–枪相对位姿错乱）。
    /// 因此 `machine.Handing == Unarmed` 时既不缓存也顺手清掉（判据见方法内注释）。
    /// 生命周期：只在"正常手部 × 着地"族里保留（进瞄准/起跳/攀爬/投掷走廊都会清掉，避免陈旧请求很久之后突然生效）；
    /// 未被阻塞时的按键按原路（信号边）处理，缓存同时清空。
    /// 调用时机：Update 开头、`machine.Tick` 之前 —— 此刻信号尚未被裁决消费，可安全探测。
    /// </summary>
    void UpdateAimRequestQueue()
    {
        if (context == null || machine == null) return;

        // 离开"正常手部 × 着地"族（含已进瞄准）：缓存作废
        if (machine.Hand != PlayerHandPosture.Normal || machine.Body != PlayerBodyPosture.Ground)
        {
            context.ClearAimRequest();
            return;
        }

        // 收枪方向不缓存：收枪动画播放期间手持已经切到空手，而空手 × 正常手部 × 着地这一组合
        // 没有任何瞄准入口边，缓存下去无人消费 → 会滞留到下次掏枪，在掏枪动画刚结束那一帧被消费，
        // 此时枪根/挂点尚未稳定，BeginAimRig 会抓到错误的手–枪相对位姿（手部相对位置错乱）。
        // 掏枪方向不受影响：掏枪时手持已是该武器，缓存照旧由瞄准入口的持久边消费。
        if (machine.Handing == PlayerHanding.Unarmed)
        {
            context.ClearAimRequest();
            return;
        }

        // 按住模式不需要缓存：入口持久边每帧评估，"还按着"这件事本身就是持久的
        if (!context.Values.aimToggleMode) return;

        if (!context.Input.HadSignalThisFrame(PlayerInputState.Signal.AimPressed)) return;

        if (!context.IsWeaponSwitchAnimPlaying())
        {
            // 未被阻塞：正常入口边当帧处理这次按键，缓存不留
            context.ClearAimRequest();
            return;
        }

        // 阻塞中：按一次缓存、再按一次取消
        if (context.AimRequestQueued) context.ClearAimRequest();
        else context.QueueAimRequest();
    }
    #endregion

    #region 动画参数同步（姿态三枚举 → Animator 参数）
    /// <summary>
    /// 姿态三枚举 → 动画参数（body posture / hand posture / player handing）。
    /// 状态类只负责运动数据（速度分量），姿态切换后的动画分支由本处统一驱动；
    /// 覆盖"瞄准中跳跃 → 取消瞄准"等组合变化（切到 Normal 手部即回正常动画分支）。
    /// </summary>
    void SyncAnimatorPostureParams()
    {
        if (machine == null || context == null) return;
        // 经 AnimParams 缓存写入：姿态参数多数帧不变，同值跳过 SetInteger
        context.AnimParams.SetInteger(AnimBodyPosture, (int)machine.Body);
        context.AnimParams.SetInteger(AnimHandPosture, (int)machine.Hand);
        context.AnimParams.SetInteger(AnimPlayerHanding, (int)machine.Handing);
    }
    #endregion

    #region 调试 · 右手 IK 帧末日志
    /// <summary>
    /// 帧末调试日志（Values.rightHandIkFrameDebugLog）：输出右手 IK target 在
    /// Animator 求值之后、渲染之前的实际局部值——与状态类「Write」日志对比：
    /// 帧末值 ≠ 写入值 = 有 Animator 写回（动画曲线绑定）在脚本之后覆盖了它。
    /// </summary>
    void LogRightHandIkFrameEnd()
    {
        if (context == null || !context.Values.rightHandIkFrameDebugLog) return;
        if (rightHandConstraint == null || rightHandConstraint.data.target == null) return;

        Transform t = rightHandConstraint.data.target;
        if (enableLogs) Debug.Log($"[RightHandIK] FrameEnd f{Time.frameCount} {t.name} " +
                  $"localPos={t.localPosition:F3} localRot={t.localRotation.eulerAngles:F1}");
    }
    #endregion

    #region Animation Event 分发
    // 入口写在主体类（Animator 所在对象）：武器根引用已在手，WeaponSwitch 在 Start 一次性解析并缓存，
    // 事件路径只读缓存，无需再挂独立组件/拖引用。

    /// <summary>武器动画事件入口（仅 String 参数）。</summary>
    public void OnWeaponEvent(string message) => DispatchWeaponEvent(message);

    /// <summary>武器动画事件入口（Float + String 参数）。</summary>
    public void OnWeaponEvent(float value, string message) => DispatchWeaponEvent(message);

    /// <summary>武器动画事件入口（Float + Int + String 参数，与事件面板当前配置匹配）。</summary>
    public void OnWeaponEvent(float value, int index, string message) => DispatchWeaponEvent(message);

    /// <summary>武器动画事件入口（Float + Int + String + Object 参数）。</summary>
    public void OnWeaponEvent(float value, int index, string message, Object sender) => DispatchWeaponEvent(message);

    /// <summary>
    /// 投掷出手事件入口（`throw grenade.anim` 的 `OnThrowGrenade`，无参）：**转发给当前投掷走廊状态**，
    /// 由走廊在出手帧触发武器组件（申请投掷物 + 收纳手上那具）—— 走廊握着 `Shoot` 与 `WeaponSwitch`
    /// 的缓存引用，时机也归它管（同段动作重复触发由走廊自己去重）。非走廊状态下触发属动画配置错误，只告警一次。
    /// </summary>
    public void OnThrowGrenade() => DispatchThrowEvent();

    /// <summary>把出手事件转给当前状态：只有投掷走廊族认得它（`NotifyThrowReleased`）。</summary>
    void DispatchThrowEvent()
    {
        if (machine == null || context == null) return;

        if (machine.Current is ThrowingGrenadeGroundStateBase corridor)
        {
            corridor.NotifyThrowReleased(context);
            return;
        }

        if (warnedThrowOutsideCorridor) return;
        warnedThrowOutsideCorridor = true;
        if (enableLogs) Debug.LogWarning($"[ThrowGrenade] 收到出手事件（OnThrowGrenade）时当前状态是 " +
                         $"{machine.CurrentKey}，不是投掷走廊：事件被忽略。" +
                         "检查动画事件是否挂在了投掷段之外的状态上。", this);
    }

    /// <summary>武器动画事件分发：按分发键调用对应武器（rifle/pistol/grenade）上 WeaponSwitch 的切换操作（组件引用取 Start 缓存的实例）。</summary>
    void DispatchWeaponEvent(string message)
    {
        switch (message)
        {
            case "GrabRifle":
                SwitchWeaponMount(Rifle, rifleSwitch, ref warnedRifleSwitch, true, message);   // 拔枪：切到使用中挂点
                break;
            case "PutRifle":
                SwitchWeaponMount(Rifle, rifleSwitch, ref warnedRifleSwitch, false, message);  // 收枪：切到收纳挂点
                break;
            case "GrabPistol":
                SwitchWeaponMount(Pistol, pistolSwitch, ref warnedPistolSwitch, true, message);  // 拔手枪：切到使用中挂点
                break;
            case "PutPistol":
                SwitchWeaponMount(Pistol, pistolSwitch, ref warnedPistolSwitch, false, message); // 收手枪：切到收纳挂点
                break;
            case "GrabGrenade":
                SwitchWeaponMount(Grenade, grenadeSwitch, ref warnedGrenadeSwitch, true, message);   // 拔手雷：切到使用中挂点
                break;
            case "PutGrenade":
                SwitchWeaponMount(Grenade, grenadeSwitch, ref warnedGrenadeSwitch, false, message);  // 收手雷：切到收纳挂点
                break;
            default:
                if (enableLogs) Debug.LogWarning($"[WeaponEvent] 未处理的分发键：{message}", this);
                break;
        }
    }

    /// <summary>
    /// 把指定武器的单实体挂点切到使用中/收纳位。
    /// WeaponSwitch 由 Start 经 GetComponentInChildren 一次性解析并缓存（挂在武器本体或内部子对象（如 handle）均可命中）；
    /// 武器根未指派 / 组件缺失时告警一次（同一武器不重复刷屏，事件本身不中断）。
    /// </summary>
    void SwitchWeaponMount(GameObject weaponRoot, WeaponSwitch weaponSwitch, ref bool warned,
                           bool switchToInUse, string message)
    {
        if (weaponRoot == null)
        {
            if (!warned)
            {
                warned = true;
                if (enableLogs) Debug.LogWarning(
                    $"[WeaponEvent] 武器事件 '{message}' 未找到武器根（Rifle/Pistol/Grenade 字段未指派）",
                    this);
            }
            return;
        }

        if (weaponSwitch == null)
        {
            if (!warned)
            {
                warned = true;
                if (enableLogs) Debug.LogWarning(
                    $"[WeaponEvent] 武器事件 '{message}' 未找到 WeaponSwitch（{weaponRoot.name}（含子物体）上无该组件）",
                    this);
            }
            return;
        }

        if (switchToInUse)
        {
            weaponSwitch.SwitchToInUse();      // isUsing = true
        }
        else
        {
            weaponSwitch.SwitchToStored();     // isUsing = false
        }
    }
    #endregion

    #region 攀爬进入检测（地面 Jump 信号边 + 滞空持久边共用条件：墙面命中 + 水平速度朝墙）
    /// <summary>
    /// 可攀爬判定（两处共用，见 InitStateMachine）：
    /// ① 墙面探测命中（参数化射线阵列，见 WallProbe）；
    /// ② 存在朝向墙面的速度——水平速度大小 ≥ 阈值，且方向与墙面法线反方向夹角 ≤ climbApproachAngle。
    /// 用途 1（地面 Jump 信号边）：跳跃键统一"移动动作"——命中 → 直接进攀爬，未命中 → 跳跃兜底；
    /// 用途 2（滞空持久边）：滞空期每帧重测——不论上升/下降，命中即抓墙进攀爬。起跳瞬间
    ///   离墙稍远（超出墙面探测距离）或水平速度不足导致地面判定未命中的场景，
    ///   由飞行/下落途中的本判定补上，不再只在"起跳按下"那一刻检测。
    /// 站立按 Jump（速度 ≈ 0）不满足条件 → 走跳跃兜底。
    /// </summary>
    bool TryEnterClimb(PlayerContext ctx)
    {
        if (!ctx.WallProbe.Evaluate(ctx.Transform, ctx.Transform.forward, out _, out _)) return false;
        if (!ctx.WallProbe.LastSucceeded) return false;

        if (ctx.Motion.HorizontalSpeed < ctx.Values.climbApproachMinSpeed) return false;

        Vector3 horizontal = ctx.Motion.Velocity;
        horizontal.y = 0f;
        float angle = Vector3.Angle(horizontal.normalized, -ctx.WallProbe.LastNormal);
        return angle <= ctx.Values.climbApproachAngle;
    }
    #endregion

    #region 手雷进入边的库存判定（数据来自 PlayerData）
    bool warnedMissingPlayerDataForGrenade;

    /// <summary>
    /// 还有没有手雷可掏：**从空手进入手雷手持的前置条件**（边 ⑱ 的条件）。
    ///
    /// 为什么只有这一条边需要它：
    /// - **手雷的"武器"与"弹药"在视觉上是同一个东西** —— 一颗都没有时就不该能把手雷掏出来；
    ///   枪械不同：枪永远在手，没子弹只是打不响，所以步枪 / 手枪的进入边不带这个条件。
    /// - 投掷走廊的其余手雷边（㉘ 投掷 / ㉚ 回收 / ㉜ 回瞄准）**不能加**：它们是在"这一发已经扣掉之后"
    ///   才被评估的，最后一颗投出时储备已经是 0，加了它反而让最后一颗播不出投掷动画。
    ///   走廊的库存分支由 `Grenade_Aiming_Ground_State.OnShotFired` 按当帧结果决定（㉘/㉙）。
    /// - 手雷手持内部的迁移边（瞄准进出、跳跃、落地等）也都不需要：能走到那里就说明手上已经有一颗。
    ///
    /// 参数只为匹配 <see cref="TransitionEdge"/> 的 condition 签名，本判定不使用上下文。
    /// </summary>
    bool HasGrenadeAmmo(PlayerContext ctx)
    {
        if (playerData != null) return playerData.HasAmmo(PlayerHanding.Grenade);

        if (!warnedMissingPlayerDataForGrenade)
        {
            warnedMissingPlayerDataForGrenade = true;
            if (enableLogs) Debug.LogWarning($"[{nameof(PlayerControllerScript)}] 未指派 PlayerData（背包）：" +
                             "手雷进入边一律拒绝（没有库存时不该能掏出）。请把它挂上。", this);
        }
        return false;
    }
    #endregion

    #region 状态机初始化（状态与转换边注册——数据驱动的变更点）
    /// <summary>
    /// 注册状态与转换边。新增状态 = 加枚举 + 加状态类 + 加相关边，旧状态零改动。
    /// 转换边类型（详见 TransitionEdge 注释）：
    /// - 信号边：绑定输入信号，注册顺序 = 裁决优先级（Jump = 攀爬优先、跳跃兜底）；
    /// - 持久边：每帧评估的真值条件（瞄准按住/松开）；
    /// - 请求边：状态类 Tick 内提议（物理条件，如落地）。
    /// 合法性由"状态/边是否存在"编码：非法组合（如持枪攀爬、瞄准中切枪）没有对应边，
    /// 信号被评估后丢弃 → 天然不可达，无需额外规则表。
    /// </summary>
    void InitStateMachine()
    {
        machine = new PlayerStateMachine(enableLogs);
        context = new PlayerContext(animator, characterController, playerTransform, mainCamera, input, machine,
                                    rightHandConstraint, leftHandConstraint, rightLegConstraint, leftLegConstraint,
                                    motionValues, wallProbe,
                                    headAimConstraint, bodyAimConstraint,
                                    rightArmChainConstraint, leftArmChainConstraint,
                                    Rifle != null ? Rifle.transform : null,
                                    aimAxisPoint,
                                    aimAxisOffset,
                                    RightHandWrist != null ? RightHandWrist.transform : null,
                                    Pistol != null ? Pistol.transform : null,
                                    pistolAimAxisOffset,
                                    Grenade != null ? Grenade.transform : null,
                                    grenadeAimAxisPoint,
                                    grenadeAimAxisOffset,
                                    Quaternion.Euler(grenadeAimAxisLocalEuler),
                                    ResolveCameraRecoil(),
                                    interactables,
                                    enableLogs);


        // 状态注册（组合 → 状态类实例；工厂映射见 PlayerStateFactory。仅注册已实现的状态）
        machine.RegisterState(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerStateFactory.Create(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping, enableLogs));
        machine.RegisterState(PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerStateFactory.Create(PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping, enableLogs));
        machine.RegisterState(PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerStateFactory.Create(PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping, enableLogs));
        machine.RegisterState(PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerStateFactory.Create(PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping, enableLogs));
        machine.RegisterState(PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Grenade, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Grenade, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Grenade, PlayerHandPosture.RegettingGrenade, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Grenade, PlayerHandPosture.RegettingGrenade, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Unarmed, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            PlayerStateFactory.Create(PlayerHanding.Unarmed, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground, enableLogs));
        machine.RegisterState(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            PlayerStateFactory.Create(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing, enableLogs));
        machine.RegisterState(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.ClimbTopOut,
            PlayerStateFactory.Create(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.ClimbTopOut, enableLogs));

        // —— 空手 ——
        // ⓪ 信号边（攀爬优先，必须注册在 ① 跳跃边【之前】——注册顺序 = 裁决优先级，命中即切换）：
        //    跳跃键 = 统一"移动动作"：存在可攀爬墙面 + 水平速度朝墙 → 进攀爬；未命中则走 ① 跳跃兜底
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            condition: TryEnterClimb,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃·攀爬检测优先"));

        // ① 信号边：地面按下 Jump → 起跳（需物理着地）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（空手·地面起跳）"));

        // ② 请求边：滞空 → 地面（落地；垂直速度 ≤ 判定阈值防起跳瞬间着地标志残留误判，对应落地断言）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.IsGrounded && ctx.Motion.VerticalVelocity <= ctx.Values.landingVerticalThreshold,
            label: "落地（空手）"));

        // ③ 请求边：地面 → 滞空（走出边沿：离地且垂直速度越过死区阈值；条件与 Ground 状态提议一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "走出边沿进入滞空（空手）"));

        // ③a 持久边：滞空 → 攀爬（空中抓墙，上升/下降均可）——
        //    地面 Jump 判定只在"起跳按下瞬间"探测一次：起跳时离墙稍远（超过墙面探测距离）或
        //    水平速度尚不足即漏判，此后滞空期再无检测。本边在滞空期每帧用同一条件重测，
        //    飞行上升段 / 下落途中一旦墙面命中 + 水平速度朝墙即进入攀爬（不要求再次按键）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            condition: TryEnterClimb,
            evaluateEveryFrame: true,
            label: "空中抓墙（滞空·上升/下降均检测）"));

        // ③b 信号边：攀爬中按退出输入（QuitClimb）→ 退回默认姿态（地面）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            triggerSignal: PlayerInputState.Signal.QuitClimb,
            label: "退出攀爬"));

        // ③c 请求边：攀爬 → 地面（物理驱逐 / 自动退出，均由攀爬状态在 Tick 中提议）：
        //    - 墙面覆盖式复测缺失 ≥ climbWallExitMissRatio 连续 climbExitMissFrames 帧（ctx.ClimbWallLost）；
        //    - 向下爬至可着陆连续 climbDownExitFrames 帧（ctx.ClimbDownReachedGround）；
        //    - 兜底：严格探测 LastSucceeded=false（历史语义保留）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.WallProbe.LastSucceeded || ctx.ClimbWallLost || ctx.ClimbDownReachedGround,
            label: "退出攀爬（脱墙 / 向下爬至可着陆）"));

        // ③d 请求边：登顶 → 地面（登顶动画 Tag=ClimbToEnd 播放到退出进度阈值 topOutExitNormalizedTime，
        //     默认 0.9 —— 刻意提前退出，末段站稳收尾交给地面状态/动画 crossfade；由登顶状态 Tick 提议）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.ClimbTopOut,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            label: "登顶动画结束退出"));

        // ③e 请求边：攀爬 → 登顶（手部到顶探测命中后由攀爬状态提议并写入固定手，
        //    见 ClimbingStateBase.TryRequestTopOut）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Climbing,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.ClimbTopOut,
            label: "到顶进入登顶（悬挂手固定）"));

        // —— 步枪 ——
        // ④ 信号边：空手按 1（SlotRifle）→ 切换步枪（地面正常手部）。
        //    条件阻塞：武器切换动画（Switching Weapon tag）播放期间禁止切换——动画播完才允许。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.SlotRifle,
            label: "切换步枪"));

        // ④b 信号边：步枪地面再按 1（SlotRifle）→ 收回步枪（切回空手）。
        //    同样阻塞于武器切换动画（收回动画自身播放期间再按键无效）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.SlotRifle,
            label: "收回步枪（回空手）"));

        // ⑤ 信号边：步枪地面按 Jump → 起跳（与空手规则一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（步枪·地面起跳）"));

        // ⑥ 信号边：步枪瞄准中按 Jump → 取消瞄准并起跳（切到正常手部滞空）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（瞄准中·取消瞄准）"));

        // ⑦ 瞄准进出（两种模式按 Values.aimToggleMode 互斥；支持运行时切模式）——
        //    按住模式（持久边）：按住 Aim 进入、松开退出；
        //    同一条边还承担切换模式下的"切枪动画期间缓存下来的瞄准请求"（ctx.AimRequestQueued）。
        //    判据必须含 !IsWeaponSwitchAnimPlaying()：切枪动画（拔/收枪、拿手雷）期间 arms 层还在播切枪动作、
        //    枪根也还没挂回手上，此时进瞄准会抓错握位并被挂点事件抢走枪根父级（见 UpdateAimRequestQueue 与 §6.9）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying()
                           && (ctx.Values.aimToggleMode ? ctx.AimRequestQueued : ctx.Input.Aim),
            evaluateEveryFrame: true,
            label: "步枪·瞄准进入（按住 / 缓存请求）"));
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.Values.aimToggleMode && !ctx.Input.Aim,
            evaluateEveryFrame: true,
            label: "松开瞄准"));
        //    切换模式（信号边）：按一次 Aim 进瞄准、再按一次退出
        //    （切枪动画期间按键被条件挡下 —— 缓存由 UpdateAimRequestQueue 接管，动画结束后自动进瞄准）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode && !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "切换瞄准（进）"));
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode,
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "切换瞄准（出）"));

        // ⑧ 请求边：步枪滞空 → 落地（正常手部）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.IsGrounded && ctx.Motion.VerticalVelocity <= ctx.Values.landingVerticalThreshold,
            label: "落地（步枪）"));

        // ⑨ 请求边：步枪地面 → 滞空（走出边沿）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "走出边沿进入滞空（步枪）"));

        // ⑩ 请求边：步枪瞄准中走出边沿 → 切滞空正常手部（瞄准无滞空组合，切换即取消瞄准）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Rifle, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Rifle, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "瞄准中走出边沿进入滞空"));

        // —— 手枪 ——
        // ⑪ 信号边：空手按 2（SlotPistol）→ 切换手枪（地面正常手部）。
        //    条件阻塞：武器切换动画（Switching Weapon tag）播放期间禁止切换（与步枪 ④ 同规则）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.SlotPistol,
            label: "切换手枪"));

        // ⑪b 信号边：手枪地面再按 2（SlotPistol）→ 收回手枪（切回空手）。
        //    同样阻塞于武器切换动画（收回动画自身播放期间再按键无效）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.SlotPistol,
            label: "收回手枪（回空手）"));

        // ⑫ 信号边：手枪地面按下 Jump → 起跳（需物理着地；与步枪 ⑤ 规则一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（手枪·地面起跳）"));

        // ⑬ 请求边：手枪滞空 → 地面（落地；垂直速度 ≤ 判定阈值防起跳瞬间着地标志残留误判）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.IsGrounded && ctx.Motion.VerticalVelocity <= ctx.Values.landingVerticalThreshold,
            label: "落地（手枪）"));

        // ⑭ 请求边：手枪地面 → 滞空（走出边沿：离地且垂直速度越过死区阈值；
        //    条件与 Pistol_Normal_Ground_State 的提议一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "走出边沿进入滞空（手枪）"));

        // ⑮ 手枪瞄准进出（两种模式按 Values.aimToggleMode 互斥，与步枪 ⑦ 同规则；支持运行时切模式）——
        //    按住模式（持久边）：按住 Aim 进入、松开退出；同时承担切换模式下缓存的瞄准请求（ctx.AimRequestQueued）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying()
                           && (ctx.Values.aimToggleMode ? ctx.AimRequestQueued : ctx.Input.Aim),
            evaluateEveryFrame: true,
            label: "手枪·瞄准进入（按住 / 缓存请求）"));
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.Values.aimToggleMode && !ctx.Input.Aim,
            evaluateEveryFrame: true,
            label: "手枪·松开瞄准"));
        //    切换模式（信号边）：按一次 Aim 进瞄准、再按一次退出（切枪动画期间按键被挡下 → 走缓存）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode && !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "手枪·切换瞄准（进）"));
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode,
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "手枪·切换瞄准（出）"));

        // ⑯ 信号边：手枪瞄准中按 Jump → 取消瞄准并起跳（切到正常手部滞空；与步枪 ⑥ 同规则）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（手枪瞄准中·取消瞄准）"));

        // ⑰ 请求边：手枪瞄准中走出边沿 → 切滞空正常手部（瞄准无滞空组合，切换即取消瞄准）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Pistol, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Pistol, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "瞄准中走出边沿进入滞空（手枪）"));

        // —— 手雷 ——
        // ⑱ 信号边：空手按 3（SlotGrenade）→ 切换手雷（地面正常手部）。
        //    条件阻塞：武器切换动画（Switching Weapon tag）播放期间禁止切换（与步枪 ④ 同规则）。
        //    另加**手雷库存**条件：一颗都没有时不该能把手雷掏出来（HasGrenadeAmmo，读 PlayerData）。
        //    这是唯一需要它的手雷边——其余手雷边要么在手雷手持内部，要么在"这一发已扣掉之后"评估（理由见 HasGrenadeAmmo）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying() && HasGrenadeAmmo(ctx),
            triggerSignal: PlayerInputState.Signal.SlotGrenade,
            label: "切换手雷（需有库存）"));

        // ⑱b 信号边：手雷地面再按 3（SlotGrenade）→ 收回手雷（切回空手）。
        //    同样阻塞于武器切换动画（收回动画自身播放期间再按键无效）。
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.SlotGrenade,
            label: "收回手雷（回空手）"));

        // ⑲ 信号边：手雷地面按 Jump → 起跳（需物理着地；与手枪 ⑫ 规则一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（手雷·地面起跳）"));

        // ⑳ 请求边：手雷滞空 → 地面（落地；垂直速度 ≤ 判定阈值防起跳瞬间着地标志残留误判）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.IsGrounded && ctx.Motion.VerticalVelocity <= ctx.Values.landingVerticalThreshold,
            label: "落地（手雷）"));

        // ㉑ 请求边：手雷地面 → 滞空（走出边沿：离地且垂直速度越过死区阈值；
        //    条件与 Grenade_Normal_Ground_State 的提议一致）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "走出边沿进入滞空（手雷）"));

        // —— 手雷瞄准（弧线预览已接入，见 Grenade_Aiming_Ground_State 组合 GrenadeArcPreview；偏航仍为占位：角色 yaw × 相机 pitch）——
        // ㉒ 按住模式（持久边）：按住 Aim 进入、松开退出；同时承担切换模式下缓存的瞄准请求（ctx.AimRequestQueued）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.IsWeaponSwitchAnimPlaying()
                           && (ctx.Values.aimToggleMode ? ctx.AimRequestQueued : ctx.Input.Aim),
            evaluateEveryFrame: true,
            label: "手雷·瞄准进入（按住 / 缓存请求）"));
        // ㉓ 松开模式（持久边）：松开 Aim 退出瞄准
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => !ctx.Values.aimToggleMode && !ctx.Input.Aim,
            evaluateEveryFrame: true,
            label: "手雷·松开瞄准"));
        // ㉔ 切换模式（信号边）：按一次 Aim 进瞄准（切枪动画期间按键被挡下 → 走缓存）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode && !ctx.IsWeaponSwitchAnimPlaying(),
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "手雷·切换瞄准（进）"));
        // ㉕ 切换模式（信号边）：再按一次 Aim 退出瞄准
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            condition: ctx => ctx.Values.aimToggleMode,
            triggerSignal: PlayerInputState.Signal.AimPressed,
            label: "手雷·切换瞄准（出）"));

        // ㉖ 信号边：手雷瞄准中按 Jump → 取消瞄准并起跳（与步枪 ⑥ 同规则）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.IsGrounded,
            triggerSignal: PlayerInputState.Signal.Jump,
            label: "跳跃（手雷瞄准中·取消瞄准）"));

        // ㉗ 请求边：手雷瞄准中走出边沿 → 切滞空正常手部（瞄准无滞空组合，切换即取消瞄准）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Normal, PlayerBodyPosture.Jumping,
            condition: ctx => ctx.Motion.VerticalVelocity < ctx.Values.airborneFallThreshold
                           || ctx.Motion.VerticalVelocity > ctx.Values.airborneRiseThreshold,
            label: "瞄准中走出边沿进入滞空（手雷）"));

        // ㉘ 请求边：手雷瞄准 → 投掷走廊（开火命中一发 = 投掷，由 Grenade_Aiming_Ground_State 提议）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            label: "投掷手雷（进入走廊·还有库存）"));

        // ㉙ 请求边：手雷瞄准 → 投掷走廊（空手分支：投出的是最后一颗）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            label: "投掷手雷（进入走廊·最后一颗）"));

        // ㉚ 请求边：投掷走廊（投掷段）→ 回收走廊（还有库存：把下一颗挂回手上）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.RegettingGrenade, PlayerBodyPosture.Ground,
            label: "投掷结束·还有手雷 → 回收走廊（挂回手上）"));

        // ㉛ 请求边：投掷走廊（空手分支）→ 空手待机（投出最后一颗）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Unarmed, PlayerHandPosture.ThrowingGrenade, PlayerBodyPosture.Ground,
            PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground,
            label: "投掷结束·无手雷 → 空手"));

        // ㉜ 请求边：回收走廊 → 回瞄准（进入瞄准时重新接管枪根 = rebind）
        machine.RegisterEdge(new TransitionEdge(
            PlayerHanding.Grenade, PlayerHandPosture.RegettingGrenade, PlayerBodyPosture.Ground,
            PlayerHanding.Grenade, PlayerHandPosture.Aiming, PlayerBodyPosture.Ground,
            label: "回收结束·还有手雷 → 回瞄准"));

        // 进入初始状态（地面）
        machine.Enter(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground, context);
    }
    #endregion

    #region 位移接管（委托给当前状态）
    /// <summary>
    /// Animator 根运动入口：委托给当前状态的 OnAnimatorMove（地面沿用根运动 + 手写垂直、
    /// 滞空全量脚本接管）。不实现本方法时 Unity 会把根运动直接写 transform，绕过
    /// CharacterController 造成穿墙/跳步，因此必须接管。
    /// </summary>
    void OnAnimatorMove()
    {
        machine?.Current?.OnAnimatorMove(context);
    }
    #endregion

    #region 输入回调（纯转发到 InputActionBridge，无业务逻辑）
    // 由场景 PlayerInput 组件按方法名（m_Event）绑定调用：改名/删除即断输入（见 code-conventions §7）。

    /// <summary>移动输入（Move，连续值）：写入帧快照实时层的移动量（Vector2，模长即输入强度）。</summary>
    public void GetMoveInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnMove(input, ctx);
    }

    /// <summary>奔跑输入（Run，连续值）：写入帧快照实时层的奔跑键按住真值。</summary>
    public void GetRunInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnRun(input, ctx);
    }

    /// <summary>跳跃输入（Jump，边沿）：置位 Jump 信号 —— 语义为"统一移动动作"（可攀爬则进攀爬，否则跳跃兜底）。</summary>
    public void GetJumpInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnJump(input, ctx);
    }

    /// <summary>步枪槽位输入（Rifle，边沿）：置位 SlotRifle 信号（空手按 = 拔枪，持枪按 = 收枪）。</summary>
    public void GetRifleInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnRifle(input, ctx);
    }

    /// <summary>手枪槽位输入（Pistol，边沿）：置位 SlotPistol 信号（空手按 = 拔枪，持枪按 = 收枪）。</summary>
    public void GetPistolInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnPistol(input, ctx);
    }

    /// <summary>手雷槽位输入（HandGrenade，边沿）：置位 SlotGrenade 信号（空手按 = 拿雷，持雷按 = 收雷）。</summary>
    public void GetGrenadeInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnGrenade(input, ctx);
    }

    /// <summary>开火输入（Fire，连续值 + 边沿）：写入开火按住真值，并置位 FirePressed 信号。</summary>
    public void GetFireInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnFire(input, ctx);
    }

    /// <summary>瞄准输入（Aiming，连续值 + 边沿）：写入瞄准按住真值，并置位 AimPressed 信号（按住/切换两种模式共用）。</summary>
    public void GetAimingInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnAim(input, ctx);
    }

    /// <summary>换弹输入（Reload，边沿）：置位 Reload 信号。</summary>
    public void GetReloadInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnReload(input, ctx);
    }

    /// <summary>交互输入（Interacct，边沿；action 名拼写即如此）：置位 Interact 信号。</summary>
    public void GetInteractInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnInteract(input, ctx);
    }

    /// <summary>退出攀爬输入（QuitClimb，边沿）：置位 QuitClimb 信号（攀爬中按下即回地面姿态）。</summary>
    public void GetQuitClimbInput(InputAction.CallbackContext ctx)
    {
        InputActionBridge.OnQuitClimb(input, ctx);
    }

    #endregion
}
