using UnityEngine;

/// <summary>
/// BodyPosture 层 · 攀爬族基类（Climbing；当前仅 Unarmed×Normal 一支合法组合，方案 A = 族行为宿主）。
/// 以原 Unarmed_Normal_Climbing_State 唯一实现为基线整体承载攀爬族字段与流程：
/// - 进入：地面 Jump 信号边（攀爬优先）或滞空持久边（空中抓墙）——条件见 PlayerControllerScript；
/// - 墙面覆盖式复测（法线经聚类选簇 + 低通）与脱墙去抖（容忍头顶射线越过墙顶）、QuitClimb 信号边、向下爬至着陆自动退出；
/// - 头部/身体 Multi-Aim 注视、手脚步进节奏 IK（墙面坐标系姿态，参数见 PlayerMotionValuesSO
///   【攀爬手部/脚部 IK】区）、朝墙 RotateTowards、贴墙收敛位移（全部脚本接管）；
/// - 攀爬期间的物理隔离（Enter 设置 / Exit 还原）：胶囊体尺寸覆盖（height × climbCapsuleHeightScale、
///   center.y += climbCapsuleCenterYOffset）＋ 关闭"玩家层 × WallProbe.climbableLayer"的碰撞——
///   攀爬位移全由脚本按拟合平面驱动，可攀爬面若仍参与 CC 碰撞，斜面会把上下爬的位移顶掉；
/// - 到顶探测（优先于脱墙退出）：较高手手腕上方【竖直胶囊】连续扫不到墙面侧面 → 写 ctx.TopOutGrabLeftHand 并请求
///   ClimbTopOut（登顶族见 ClimbTopOutStateBase / 其 Handing 叶子）；用胶囊而非细射线是为了不被方块接缝漏检；
/// - 动画参数：只写速度分量（攀爬树不用，写 0）；body/hand/handing 由主体类同步。
///
/// HandPosture/Handing 层（NormalClimbingStateBase 与 Handing 叶子）为空锚点：
/// 结构一致性 + 未来手部变体扩展点。IK 权重由动画状态机管理，本族只写 target TRS。
/// </summary>
public abstract class ClimbingStateBase : PlayerStateBase
{
    #region 状态内结构常量（语义见注释；可调参数见 PlayerMotionValuesSO）
    /// <summary>墙面法线平方长度下限（无效法线判定）。</summary>
    const float MinNormalSqr = 0.0001f;
    /// <summary>攀爬树不使用水平/垂直速度参数时的分量值。</summary>
    static readonly float IdleSpeedParam = 0f;
    /// <summary>输入向量平方长度下限（低于视为静止；与 ClimbDirCategory 的静止判定同一阈值口径）。</summary>
    const float InputDeadZoneSqr = 0.01f;
    /// <summary>姿态平滑时间下限（s）：防"切换时间为 0"导致除零（Inspector 输入 0 或负值时兜底）。</summary>
    const float MinSwitchTime = 0.01f;
    /// <summary>注视对齐角度误差下限（°）：两方向夹角小于该值视为已同向，不做插值。</summary>
    const float LookAlignAngleEpsilon = 0.01f;
    /// <summary>墙面法线平滑时间下限（s）：防 climbNormalSmoothTime = 0 时除零（0 = 不平滑，直接采纳）。</summary>
    const float MinNormalSmoothTime = 0.001f;
    /// <summary>抖动追踪日志的触发阈值（°，诊断用）：原始法线相对上次记录的夹角 ≥ 该值就打一行。</summary>
    const float JitterLogDeltaDeg = 1.5f;
    /// <summary>抖动追踪日志的心跳间隔（帧，诊断用）：即使没超过阈值也每隔该帧数打一行。</summary>
    const int JitterLogIntervalFrames = 30;
    /// <summary>墙面侧面判定：命中法线 |y| 上限（低于视为竖直墙面，排除顶面/墙后地面）。</summary>
    const float WallSideNormalMaxAbsY = 0.5f;
    /// <summary>攀爬方向类别：无输入。与 ClimbDirCategory 返回值同源（0/1/-1/2/-2）。</summary>
    const int ClimbDirNone = 0;
    /// <summary>攀爬方向类别：向右。</summary>
    const int ClimbDirRight = 1;
    /// <summary>攀爬方向类别：向左。</summary>
    const int ClimbDirLeft = -1;
    /// <summary>攀爬方向类别：向上。</summary>
    const int ClimbDirUp = 2;
    /// <summary>攀爬方向类别：向下。</summary>
    const int ClimbDirDown = -2;
    /// <summary>胶囊体高度倍率下限：防 Inspector 输入 0/负值把 CC 高度设成非法值。</summary>
    const float MinCapsuleHeightScale = 0.01f;
    /// <summary>退出前"胶囊仍插在可攀爬层里"的粗推出步长（m）与最大步数（兜底用，正常不该触发）。</summary>
    const float PushOutStep = 0.02f;
    const int MaxPushOutSteps = 25;
    /// <summary>Unity 物理层总数（遍历 WallProbe.climbableLayer 掩码用）。</summary>
    const int PhysicsLayerCount = 32;
    #endregion

    #region 运行态与状态生命周期（Enter/Exit/Tick/OnAnimatorMove + 墙面 / 手部 IK 运行态字段）
    Vector3 wallNormal;   // 墙面法线（朝向角色）：探测返回原始值 → 经 SmoothWallNormal 低通后供朝向/坐标系/IK/贴墙距离统一使用
    Vector3 wallPoint;    // 最近一次检测到的墙面锚点（所选命中簇的平均）
    int wallMissFrames;   // 墙面检测连续失败帧数
    Vector3 lastLoggedRawNormal;  // 诊断（climbProbeDebugLog）：上次抖动日志记录的【原始】法线，用于量化逐帧变化
    int climbDownGroundedFrames;  // 向下爬且持续着地的连续帧数（达 climbDownExitFrames 自动退出）
    int topOutProbeMissCount;     // 到顶探测连续未命中帧数（达 topOutProbeMissFrames 触发登顶）
    bool topOutProbeLeftHand;     // 最近一次到顶探测选中的手（取实际较高的那只）：true = 左手
    readonly RaycastHit[] topOutHits = new RaycastHit[8];   // 到顶探测胶囊扫掠的命中缓存（预分配，避免每帧 GC）

    // —— 攀爬手部 IK（程序化目标：跟随头部的水平线 + 中线对称姿态）——
    // 骨骼与目标（Enter 缓存；攀爬期间 RigBuilder 每帧读取 target 世界位姿）
    Transform climbHead;            // 头部骨骼（水平线锚点）
    Transform climbLeftTip;         // 左手约束 tip（腕骨；调试对比用）
    Transform climbRightTip;
    Transform climbLeftTarget;      // 左手 TwoBoneIK target
    Transform climbRightTarget;     // 右手 TwoBoneIK target
    Transform climbLeftFallbackBone;   // 左手回退手骨（Rig 缺装配时用；BeginHandIk 缓存，Tick 不查人形骨骼）
    Transform climbRightFallbackBone;  // 右手回退手骨（同上）
    bool climbIkReady;              // 装配完整（头部 + 双手 target 均非空）；false 时跳过手部 IK

    bool climbHandPhase;            // 姿态相位：false / true（上下换手 / 收开互换）
    int climbHandLastCategory;      // 上次输入方向类别（ClimbDirNone / ±1 左右 / ±2 上下）
    float climbStepTimer;       // 步进交替计时
    Vector2 climbHandLOffset;       // 当前（平滑后）左手姿态偏移（x=横向沿墙面右轴，y=高度沿墙面上轴）
    Vector2 climbHandROffset;       // 当前（平滑后）右手姿态偏移
    Vector2 climbHandLOffsetTarget; // 姿态目标偏移（方向类别/步进交替时更新）
    Vector2 climbHandROffsetTarget; // 姿态目标偏移
    Quaternion climbHandLRotation;  // 当前（平滑后）左手 target 旋转（墙面基准 × 左手偏移）
    Quaternion climbHandRRotation;  // 当前（平滑后）右手 target 旋转

    // 攀爬头部 IK（head Multi-Aim 的 source[0] = "head look target"；无外部写入，本状态内写）
    Transform climbHeadLookTarget;  // head Multi-Aim 的目标 transform
    bool climbHeadLookReady;        // 头部骨骼 + 目标均非空
    Vector3 climbHeadLookDir;       // 当前头部注视方向（逐帧平滑）

    // 攀爬脚部 IK（TwoBoneIK tip = 脚踝；target 场景装配为 left/right leg ik target）
    Transform climbHips;             // 臀部骨骼（脚部基准线锚点）
    Transform climbLeftLegTarget;    // 左脚 TwoBoneIK target
    Transform climbRightLegTarget;   // 右脚 TwoBoneIK target
    Transform climbLeftFootTip;      // 左脚踝（调试）
    Transform climbRightFootTip;     // 右脚踝（调试）
    bool climbFootIkReady;           // 臀部 + 双脚 target 均非空
    Vector2 climbFootLOffset;        // 当前（平滑后）左脚偏移（x=横向，y=高度，相对臀部基准线）
    Vector2 climbFootROffset;
    Vector2 climbFootLOffsetTarget;  // 左脚目标偏移
    Vector2 climbFootROffsetTarget;
    Quaternion climbFootLRotation;   // 当前左脚 target 旋转（墙面基准 × 左脚偏移）
    Quaternion climbFootRRotation;

    // 攀爬身体 IK（body Multi-Aim：约束 Chest；source[0] = "body look target"）
    Transform climbBodyLookTarget;   // body Multi-Aim 的目标 transform
    Transform climbBodyLookOrigin;   // 被约束骨骼（Chest；目标点以此为原点）
    bool climbBodyLookReady;
    Vector3 climbBodyLookDir;        // 当前身体注视方向（逐帧平滑）

    // —— 攀爬期间物理隔离（Enter 设置 / Exit 恢复；可调参数见 PlayerMotionValuesSO 的【攀爬 · 胶囊体尺寸覆盖】）——
    readonly int[] savedIgnoreLayerIndices = new int[PhysicsLayerCount];   // 本次被改动碰撞状态的层号
    readonly bool[] savedIgnoreLayerValues = new bool[PhysicsLayerCount];  // 各层改动前的忽略状态（退出按原样写回）
    int climbableIgnoreCount;        // 本次实际改动的层数
    int climbPlayerLayer = -1;       // 进入时的玩家层（"玩家层 × 可攀爬层"的碰撞被临时关闭）
    bool climbableCollisionIgnored;  // 碰撞是否处于"已关闭"状态（防重复关闭 / 误恢复）
    float baseCapsuleHeight;         // 进入前的 CC height（退出恢复）
    float baseCapsuleCenterY;        // 进入前的 CC center.y（退出恢复）
    bool capsuleOverridden;          // 胶囊体尺寸覆盖是否生效（防重复套用倍率）

    public override void Enter(PlayerContext ctx)
    {
        // 攀爬期间的物理隔离（先于一切探测/运动，保证整个状态都在同一套物理前提上跑）：
        // ① 胶囊体尺寸覆盖（比身体略大，防身体嵌进坡面）；② 关闭与可攀爬层的碰撞（见 BeginClimbPhysicsOverrides）。
        BeginClimbPhysicsOverrides(ctx);

        // 进入即覆盖式复测一次（信号边刚用严格条件探测通过，一般直接命中）；失败按"立即计入退出"处理（防御）
        if (TryRefreshWall(ctx, out wallNormal, out wallPoint))
        {
            wallMissFrames = 0;
        }
        else
        {
            wallMissFrames = ctx.Values.climbExitMissFrames;
        }

        // 攀爬不应用重力：垂直速度清 0（水平速度语义在攀爬期间无效，一并清 0，退出后由地面状态接管）
        var velocity = ctx.Motion.Velocity;
        velocity.x = 0f;
        velocity.z = 0f;
        velocity.y = 0f;
        ctx.Motion.Velocity = velocity;

        climbDownGroundedFrames = 0;
        ctx.ClimbDownReachedGround = false;
        ctx.ClimbWallLost = false;
        topOutProbeMissCount = 0;
        topOutProbeLeftHand = false;
        ctx.TopOutGrabLeftHand = false;   // 防御默认右手；登顶请求前会按探测手重写
        ctx.TopOutProbeActive = false;

        BeginHandIk(ctx);
        BeginFootIk(ctx);
        BeginBodyLook(ctx);
    }

    public override void Exit(PlayerContext ctx)
    {
        // IK 权重归零由动画层负责（ik 层退出 climb 时的过渡动画/曲线），脚本不写 IK 权重参数
        // 手部 IK 无其他需要还原的层权重；只关掉调试可视化
        ctx.ClimbIkDebugActive = false;
        ctx.TopOutProbeActive = false;

        // 物理隔离的恢复顺序：先缩回原尺寸（缩小"插在墙里"的体积）→ 兜底粗推出 → 恢复碰撞。
        // 顺序不能反：先恢复碰撞再缩尺寸的话，恢复那一帧可能正好被挡在里面。
        RestoreClimbCapsule(ctx);
        PushOutOfClimbable(ctx);
        RestoreClimbableCollision();
    }

    #region 攀爬期间物理隔离（胶囊体尺寸覆盖 + 可攀爬层碰撞关闭；Exit 全部还原）
    /// <summary>
    /// 进入攀爬的物理隔离，两件事：
    /// ① 胶囊体尺寸覆盖：height × climbCapsuleHeightScale，center.y += climbCapsuleCenterYOffset；
    /// ② 关闭"玩家层 × WallProbe.climbableLayer"的碰撞（用的就是探针已有的层掩码，不引入新参数）。
    ///
    /// 为什么必须关碰撞：攀爬位移完全由本状态按拟合平面的切平面驱动（ComputeClimbDelta）＋贴墙收敛，
    /// 一旦可攀爬面仍参与 CharacterController 碰撞，斜面/折面上 CC 的 collide-and-slide 会把"沿面向上/向下"
    /// 的位移分量吃掉——表现就是上下爬被坡面顶住、原地不动。
    ///
    /// 只改物理层的【碰撞矩阵】，不动任何查询：WallProbe / GroundProbe 走 Physics.Raycast / SphereCast，
    /// 射线查询由各自的 layerMask 决定、不受碰撞矩阵影响，所以墙面复测与"向下爬至着陆"判定照常工作。
    /// 逐层用 Physics.GetIgnoreLayerCollision 备份原值，退出按原样写回，避免覆盖项目里既有的层设置。
    /// </summary>
    void BeginClimbPhysicsOverrides(PlayerContext ctx)
    {
        ApplyClimbCapsule(ctx);
        IgnoreClimbableCollision(ctx);
    }

    /// <summary>
    /// 胶囊体尺寸覆盖：只动 height 与 center.y（radius 由使用者自行标定）。
    /// 高度放大 h×(scale−1) 会让底沿下移 h×(scale−1)/2，要让底沿停在原处就用 climbCapsuleCenterYOffset 补回来。
    /// 覆盖值只作用于本状态生命周期，Exit 用本次 Enter 捕获的原值还原。
    /// </summary>
    void ApplyClimbCapsule(PlayerContext ctx)
    {
        CharacterController controller = ctx.CharacterController;
        if (controller == null || capsuleOverridden) return;

        baseCapsuleHeight = controller.height;
        baseCapsuleCenterY = controller.center.y;

        float scale = Mathf.Max(MinCapsuleHeightScale, ctx.Values.climbCapsuleHeightScale);
        controller.height = baseCapsuleHeight * scale;

        Vector3 center = controller.center;
        center.y = baseCapsuleCenterY + ctx.Values.climbCapsuleCenterYOffset;
        controller.center = center;

        capsuleOverridden = true;
    }

    /// <summary>胶囊体尺寸还原（用 Enter 捕获的原值）。</summary>
    void RestoreClimbCapsule(PlayerContext ctx)
    {
        if (!capsuleOverridden) return;

        CharacterController controller = ctx.CharacterController;
        if (controller != null)
        {
            controller.height = baseCapsuleHeight;
            Vector3 center = controller.center;
            center.y = baseCapsuleCenterY;
            controller.center = center;
        }
        capsuleOverridden = false;
    }

    /// <summary>
    /// 关闭"玩家层 × 可攀爬层"的碰撞：逐层备份原值后写入 true。
    /// 同层跳过（物理上不存在"忽略自己"）；掩码为空则什么都不做。
    /// </summary>
    void IgnoreClimbableCollision(PlayerContext ctx)
    {
        climbableCollisionIgnored = false;
        climbableIgnoreCount = 0;
        climbPlayerLayer = -1;
        if (ctx.Transform == null || ctx.WallProbe == null) return;

        int playerLayer = ctx.Transform.gameObject.layer;
        int climbableMask = ctx.WallProbe.climbableLayer.value;
        if (climbableMask == 0) return;

        climbPlayerLayer = playerLayer;
        for (int layer = 0; layer < PhysicsLayerCount; layer++)
        {
            if ((climbableMask & (1 << layer)) == 0) continue;
            if (layer == playerLayer) continue;

            savedIgnoreLayerIndices[climbableIgnoreCount] = layer;
            savedIgnoreLayerValues[climbableIgnoreCount] = Physics.GetIgnoreLayerCollision(playerLayer, layer);
            climbableIgnoreCount++;
            Physics.IgnoreLayerCollision(playerLayer, layer, true);
        }

        climbableCollisionIgnored = climbableIgnoreCount > 0;
    }

    /// <summary>按进入时的备份恢复碰撞矩阵（只写回本次改过的层）。</summary>
    void RestoreClimbableCollision()
    {
        if (!climbableCollisionIgnored) return;

        for (int i = 0; i < climbableIgnoreCount; i++)
        {
            Physics.IgnoreLayerCollision(climbPlayerLayer, savedIgnoreLayerIndices[i], savedIgnoreLayerValues[i]);
        }

        climbableCollisionIgnored = false;
        climbableIgnoreCount = 0;
        climbPlayerLayer = -1;
    }

    /// <summary>
    /// 退出前的兜底检查：恢复碰撞之前，若胶囊体仍与可攀爬层重叠，就沿最近一次墙面法线逐步推出来——
    /// 否则恢复碰撞那一帧 CC 要么把人弹出去、要么直接卡死。
    /// 只查实体碰撞体（QueryTriggerInteraction.Ignore）：可攀爬面若做成 trigger 体积，人本来就在里面，
    /// 不存在"被它卡住"，也不该往外推。胶囊体半径/高度标定正确时这一步不该触发。
    /// </summary>
    void PushOutOfClimbable(PlayerContext ctx)
    {
        if (ctx.CharacterController == null || ctx.Transform == null || ctx.WallProbe == null) return;
        if (wallNormal.sqrMagnitude < MinNormalSqr) return;

        int climbableMask = ctx.WallProbe.climbableLayer.value;
        if (climbableMask == 0) return;

        for (int step = 0; step < MaxPushOutSteps; step++)
        {
            if (!OverlapsClimbable(ctx, climbableMask)) return;
            ctx.Transform.position += wallNormal * PushOutStep;
        }
    }

    /// <summary>
    /// 胶囊体是否与可攀爬层重叠：按当前 CC 参数取世界胶囊两端球心（重叠查询不受碰撞矩阵影响，
    /// 所以"已关碰撞"状态下这一步依然能测出来）。
    /// </summary>
    static bool OverlapsClimbable(PlayerContext ctx, int climbableMask)
    {
        CharacterController controller = ctx.CharacterController;
        Vector3 center = ctx.Transform.TransformPoint(controller.center);
        Vector3 up = ctx.Transform.up;
        float half = Mathf.Max(controller.height * 0.5f - controller.radius, 0f);
        return Physics.CheckCapsule(center - up * half, center + up * half, controller.radius,
                                    climbableMask, QueryTriggerInteraction.Ignore);
    }
    #endregion

    public override void Tick(PlayerContext ctx)
    {
        RotateTowardWall(ctx);

        // 墙面覆盖式复测：成功则更新墙面平面与去抖计数；失败保留最近有效墙面（瞬时断测不抖动），
        // 连续失败 climbExitMissFrames 帧后置 ClimbWallLost 并提议回地面（请求边裁决）
        if (TryRefreshWall(ctx, out Vector3 normal, out Vector3 point))
        {
            LogProbeRecovered(ctx);      // 诊断（climbProbeDebugLog）：刚失败过又成功的那一帧，与失败行对照
            SmoothWallNormal(ctx, normal, point);   // 原始拟合值 → 低通后再供全局使用（去残余抖动）
            LogProbeJitter(ctx, normal); // 诊断（climbProbeDebugLog）：量化"不失败但在抖"的幅度与频率
            wallMissFrames = 0;
        }
        else
        {
            wallMissFrames++;
            LogProbeFailure(ctx);   // 诊断（climbProbeDebugLog）：打印失败原因与五条校验的实际值
        }

        // 到顶探测优先于脱墙退出：墙顶附近“探测失效（顶部再无墙面命中）”通常与“手腕越过墙顶”同帧出现，
        // 若先判脱墙会把角色驱逐回地面而不是登顶
        if (TryRequestTopOut(ctx)) return;

        // 脱墙退出（去抖达标才驱逐）
        if (wallMissFrames >= ctx.Values.climbExitMissFrames)
        {
            LogClimbExit(ctx, "脱墙（墙面连续未被接受）");
            ctx.ClimbWallLost = true;
            ctx.RequestTransition(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground);
            return;
        }

        // 向下爬至可着陆：达标即请求回 Normal 地面姿态（切换已发生时本帧不再推进攀爬逻辑）
        if (TryRequestDownClimbExit(ctx)) return;

        // 头部注视：方向 = 移动方向（最大转角 Values.climbHeadLookAngle 可调）；无输入保持上一角度
        UpdateHeadLook(ctx);
        // 身体注视：方向 = 移动方向（最大转角 Values.climbBodyLookAngle，比头小）；无输入保持上一角度
        UpdateBodyLook(ctx);

        UpdateClimbIk(ctx);
        WriteAnimatorParams(ctx);
    }

    /// <summary>
    /// 向下爬至可着陆的自动退出：持续按“下”（S，方向类别 ClimbDirDown）且 GroundProbe 去抖后的着地标志
    /// （ctx.IsGrounded）连续达 Values.climbDownExitFrames 帧 → 置 ctx.ClimbDownReachedGround 并请求
    /// 回 Normal 地面姿态（“退出攀爬”请求边 ③c 的条件并入该标志）。帧数 ≤ 0 = 关闭；条件任一
    /// 不满足即清零计数。返回 true 表示本帧已请求切换（调用方应停止推进本帧攀爬逻辑）。
    /// </summary>
    bool TryRequestDownClimbExit(PlayerContext ctx)
    {
        int required = ctx.Values.climbDownExitFrames;
        if (required <= 0)
        {
            ctx.ClimbDownReachedGround = false;
            return false;
        }

        bool down = ClimbDirCategory(ctx.Input.Move) == ClimbDirDown;
        if (down && ctx.IsGrounded)
        {
            climbDownGroundedFrames++;
            if (climbDownGroundedFrames >= required)
            {
                LogClimbExit(ctx, "向下爬至着陆（S + 着地）");
                ctx.ClimbDownReachedGround = true;
                ctx.RequestTransition(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.Ground);
                return true;
            }
        }
        else
        {
            climbDownGroundedFrames = 0;
            ctx.ClimbDownReachedGround = false;
        }
        return false;
    }
    #endregion

    #region 登顶到顶探测（手部胶囊扫掠 → 进入 ClimbTopOut）
    /// <summary>
    /// 手部到顶探测并请求进入登顶：从较高手的手腕上方（向上/手掌方向两段偏差）沿墙面方向做【竖直胶囊扫掠】，
    /// 连续 topOutProbeMissFrames 帧扫不到墙面【侧面】= 该手已越过墙顶边缘 → 把该手写入 ctx.TopOutGrabLeftHand
    /// （登顶状态据此对同一只手 MatchTarget）并请求 ClimbTopOut。向下输入（S）期间不触发，避免“想下爬却在
    /// 顶缘附近被拉进登顶”。返回 true 表示本帧已请求切换（调用方应停止推进本帧攀爬逻辑）。
    /// 用胶囊而非细射线：细射线会正好穿过方块接缝/折缝楔形缝而漏检，被误判成“已越过墙顶”。
    /// </summary>
    bool TryRequestTopOut(PlayerContext ctx)
    {
        if (!ctx.Values.topOutAutoTrigger || ClimbDirCategory(ctx.Input.Move) == ClimbDirDown)
        {
            topOutProbeMissCount = 0;
            ctx.TopOutProbeActive = false;
            return false;
        }

        if (TryDetectReachedTop(ctx))
        {
            topOutProbeMissCount++;
        }
        else
        {
            topOutProbeMissCount = 0;
        }

        int required = ctx.Values.topOutProbeMissFrames;
        if (required <= 0 || topOutProbeMissCount < required) return false;

        LogClimbExit(ctx, "到顶请求（切 ClimbTopOut）");
        ctx.TopOutGrabLeftHand = topOutProbeLeftHand;
        ctx.RequestTransition(PlayerHanding.Unarmed, PlayerHandPosture.Normal, PlayerBodyPosture.ClimbTopOut);
        return true;
    }

    /// <summary>
    /// 到顶判定（单帧）：取世界高度较高的那只手对应的 TwoBoneIK target（脚本每帧写入的权威“手掌”位，
    /// 不受 IK 收敛滞后影响；装配缺失时回退手骨），从该 target 上方 topOutProbeUpOffset 处再沿墙面法线
    /// （远离墙面方向）外推（topOutProbePalmOffset + 胶囊半径）作为起点——保证【胶囊表面】也在墙体外侧，
    /// 避免起点处于碰撞体内部时扫掠不命中（正常爬墙被误判到顶的根因之一）。随后用【竖直胶囊】
    /// （半径 topOutProbeRadius、轴段 topOutProbeHeight）沿 -wallNormal 扫掠：
    /// - 命中任一【墙面侧面】（命中法线接近水平，排除越过墙顶后打中平台顶面/墙后物体的情形）→ 手在该高度
    ///   仍贴墙，未到顶（返回 false）；
    /// - 一条侧面都没命中 → 手掌上方已越过墙顶，可登顶（返回 true）。
    /// 为什么用胶囊而不是细射线：细射线会正好穿过方块接缝/折缝楔形缝而漏检，被误判成"已越过墙顶"
    /// （方块上沿、上方仍有方块时最容易出现）；竖直轴段还能跨过【水平接缝】。
    /// 探测结果（起点/终点/是否命中侧墙）写入 ctx.TopOutProbe* 供 Scene Gizmos 调试。
    /// </summary>
    bool TryDetectReachedTop(PlayerContext ctx)
    {
        ctx.TopOutProbeAnchor = default;
        ctx.TopOutProbeOrigin = default;
        ctx.TopOutProbeEnd = default;
        ctx.TopOutProbeHitWall = false;
        ctx.TopOutProbeActive = false;   // 只有本帧真正发射了探测扫掠才视为数据有效
        if (wallNormal.sqrMagnitude < MinNormalSqr) return false;

        // 锚点优先 TwoBoneIK target（脚本权威“手掌”位，进入攀爬当帧即写入墙面坐标）；
        // 装配缺失（climbIkReady = false）时回退手骨/约束 tip：回退手骨已在 BeginHandIk 缓存，
        // 缓存为空说明装配缺失（BeginHandIk 已告警）→ 直接判"探测无锚点"，Tick 内不查人形骨骼
        Transform leftAnchor = climbLeftTarget != null ? climbLeftTarget
            : (climbLeftTip != null ? climbLeftTip : climbLeftFallbackBone);
        Transform rightAnchor = climbRightTarget != null ? climbRightTarget
            : (climbRightTip != null ? climbRightTip : climbRightFallbackBone);
        if (leftAnchor == null || rightAnchor == null) return false;

        // 交替攀爬中上侧手 = 世界高度较高的那只（与 climbHandPhase 方向语义一致，但直接用高度更鲁棒）
        Transform probeAnchor = leftAnchor.position.y >= rightAnchor.position.y ? leftAnchor : rightAnchor;
        topOutProbeLeftHand = probeAnchor == leftAnchor;
        ctx.TopOutProbeAnchor = probeAnchor.position;

        Vector3 dir = -wallNormal;
        if (dir.sqrMagnitude < MinNormalSqr) return false;
        dir.Normalize();

        ctx.TopOutProbeActive = true;
        // 起点 = 手掌锚点上方 + 沿墙面法线（远离墙）外拉：外拉量 = palmOffset + 半径，
        // 保证【胶囊表面】也在墙外（从碰撞体内部发射扫掠不会命中该碰撞体 → 会误判到顶）。
        float radius = Mathf.Max(0f, ctx.Values.topOutProbeRadius);
        float halfHeight = Mathf.Max(0f, ctx.Values.topOutProbeHeight) * 0.5f;
        Vector3 origin = probeAnchor.position
                         + Vector3.up * ctx.Values.topOutProbeUpOffset
                         + wallNormal * (ctx.Values.topOutProbePalmOffset + radius);
        float length = Mathf.Max(0f, ctx.Values.topOutProbeRayLength);

        // 竖直胶囊扫掠（而非细射线）：细射线会正好穿过方块接缝/折缝楔形缝而漏检，
        // 被误判成"手已越过墙顶"（方块上沿、上方仍有方块时尤其明显）；带半径 + 竖直轴段
        // 后既要缝宽 > 2×半径、又要能跨过水平接缝才会漏。
        Vector3 capsuleTop = origin + Vector3.up * halfHeight;
        Vector3 capsuleBottom = origin - Vector3.up * halfHeight;
        int hitCount = Physics.CapsuleCastNonAlloc(capsuleTop, capsuleBottom, radius, dir, topOutHits, length,
                                                   ctx.WallProbe.climbableLayer);

        // 【遍历全部命中而不是只看第一个】：胶囊的首个接触可能是方块的顶面棱（法线朝上，
        // 会被下面的过滤丢掉），若只看第一个命中就会漏掉更远处的墙面侧面 → 同样误判到顶。
        bool hitWall = false;
        float nearestSide = float.MaxValue;
        Vector3 hitPoint = default;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit h = topOutHits[i];
            if (Mathf.Abs(h.normal.y) >= WallSideNormalMaxAbsY) continue;   // 只认墙面侧面（法线近水平）；顶面/墙后地面不算“还在爬”
            hitWall = true;
            if (h.distance < nearestSide)
            {
                nearestSide = h.distance;
                hitPoint = h.point;
            }
        }

        if (ctx.Values.climbProbeDebugLog && (!hitWall || topOutProbeMissCount > 0))
        {
            if (ctx.LogEnabled) Debug.Log($"[ClimbTopOut] f{Time.frameCount} 胶囊探测 命中数={hitCount} 命中侧墙={hitWall} " +
                      $"半径={radius:F3} 轴段={ctx.Values.topOutProbeHeight:F2} 扫掠长度={length:F2} " +
                      $"锚点={probeAnchor.position:F2} 起点={origin:F2} 未命中累计={topOutProbeMissCount}/{ctx.Values.topOutProbeMissFrames}");
        }

        ctx.TopOutProbeOrigin = origin;
        // 命中时只画到墙面表面（不把线画进墙里被遮挡）；未命中才画满扫掠长度
        ctx.TopOutProbeEnd = hitWall ? hitPoint : origin + dir * length;
        ctx.TopOutProbeHitWall = hitWall;
        return !hitWall;
    }
    #endregion

    /// <summary>
    /// 墙面覆盖式复测（攀爬中每帧/进入用）：全部网格射线发射统计，允许部分射线缺失——例如头顶
    /// 射线越过墙顶（为后续登顶检测留出触发窗口，不因顶部少数缺失就脱墙）。
    /// 仍贴墙的条件：命中点几何校验通过，且缺失比例 < Values.climbWallExitMissRatio（默认 < 50%）；
    /// 缺失 ≥ 阈值（默认恰好一半起）即视为本帧脱墙（计入 wallMissFrames 去抖）。
    /// </summary>
    bool TryRefreshWall(PlayerContext ctx, out Vector3 normal, out Vector3 point)
    {
        normal = default;
        point = default;
        if (!ctx.WallProbe.EvaluateCoverage(ctx.Transform, ctx.Transform.forward,
                out Vector3 n, out Vector3 p, out int hitCount, out int totalCount))
        {
            return false;
        }

        float missRatio = totalCount > 0 ? 1f - (float)hitCount / totalCount : 1f;
        if (missRatio >= ctx.Values.climbWallExitMissRatio) return false;

        normal = n;
        point = p;
        return true;
    }

    /// <summary>
    /// 墙面法线低通（残余抖动抑制；Enter 直接采纳、不走本方法，保证进墙立即对齐）：
    /// 探测现在会先按面聚类再取簇（见 WallProbe.ValidateSurface），棱线处"80° 双稳态"已消除；
    /// 但折面上仍可能逐帧在"整簇均值"与"单面均值"之间小幅跳（实测 ~5°），直接跟随会让身体与手/脚 IK 一起打颤。
    /// 这里以 climbNormalSmoothTime 做帧率无关指数逼近（1-exp(-dt/τ)）把这类高频抖动压掉，
    /// 低频真实变化（绕转角、沿斜墙移动）几乎不衰减。
    /// **滞后上限**（climbNormalMaxLag）：平滑值落后原始值超过该角度即直接采纳原始值——
    /// 因为探测射线方向就是角色 forward（由本值驱动），滞后过大会让折角处 Facing 校验连续失败被判脱墙。
    /// </summary>
    void SmoothWallNormal(PlayerContext ctx, Vector3 rawNormal, Vector3 rawPoint)
    {
        wallPoint = rawPoint;

        float smoothTime = ctx.Values.climbNormalSmoothTime;
        if (smoothTime <= MinNormalSmoothTime || wallNormal.sqrMagnitude < MinNormalSqr)
        {
            wallNormal = rawNormal;   // 不平滑 / 当前法线无效（进状态时探测失败）：直接采纳
            return;
        }

        float t = 1f - Mathf.Exp(-Time.deltaTime / smoothTime);
        wallNormal = Vector3.Slerp(wallNormal, rawNormal, t).normalized;

        // 滞后上限：防朝向落后原始法线过多（探测方向 = 角色 forward，滞后会让 Facing 校验在转角处连续失败）
        if (Vector3.Angle(wallNormal, rawNormal) > ctx.Values.climbNormalMaxLag)
        {
            wallNormal = rawNormal;
        }
    }

    #region 攀爬头部 IK（head Multi-Aim：方向 = 移动方向）
    /// <summary>
    /// 头部 IK 注视写入：climb ik.anim 已把 head ik weight 置 1，但 head Multi-Aim 的目标
    /// 无人写入（瞄准状态只在瞄准时写），头部会停在装配位。本方法把目标点写到“头部前方”：
    /// - 有输入：注视方向 = 墙面正向（看墙）向“移动方向”（墙上上下/左右）转动，最大转角
    ///   = Values.climbHeadLookAngle（°）——方向跟随移动方向、偏转角度可调；
    /// - 无输入：保持当前注视角度（不强制回正——四肢保持攀爬姿态时头突然回正很怪）；
    /// - 方向经 climbHeadLookDir 平滑（Values.climbHeadLookSmoothTime），避免键位/方向切换时头部瞬跳。
    /// Multi-Aim 只以目标点位置定方向，因此把点放在头部前方 Values.climbHeadLookTargetDistance 处即可。
    /// </summary>
    void UpdateHeadLook(PlayerContext ctx)
    {
        if (!climbHeadLookReady || climbHead == null || climbHeadLookTarget == null) return;
        if (wallNormal.sqrMagnitude < MinNormalSqr) return;

        Vector3 forward = ctx.Transform.forward;
        Vector3 desired = climbHeadLookDir;   // 默认保持上一角度：无输入不回正
        Vector2 move = ctx.Input.Move;
        if (move.sqrMagnitude > ctx.Values.minMoveSqrMagnitude)
        {
            Vector3 wallUp = ClimbWallUp(wallNormal);
            Vector3 wallRight = ClimbWallRight(wallNormal, wallUp);
            Vector3 moveDir = wallUp * move.y + wallRight * move.x;
            if (moveDir.sqrMagnitude > MinNormalSqr)
            {
                desired = LookDirTowardMove(forward, moveDir.normalized, ctx.Values.climbHeadLookAngle);
            }
        }

        // 头部注视方向平滑时间（s，Values.climbHeadLookSmoothTime）：防 WASD/方向切换时头部瞬跳
        climbHeadLookDir = SmoothLookDir(climbHeadLookDir, desired, ctx.Values.climbHeadLookSmoothTime);
        // 注视目标点距头部骨骼距离（m，Values.climbHeadLookTargetDistance）：Multi-Aim 只用目标点位置定方向，足够远即可
        climbHeadLookTarget.position = climbHead.position + climbHeadLookDir * ctx.Values.climbHeadLookTargetDistance;
    }
    #endregion

    #region 攀爬身体 IK（body Multi-Aim：方向 = 移动方向，角度比头小）
    /// <summary>
    /// 进入攀爬：缓存 body Multi-Aim 的被约束骨骼（Chest）与 source[0]（body look target）。
    /// 装配不完整时告警并停用身体 IK。
    /// </summary>
    void BeginBodyLook(PlayerContext ctx)
    {
        Transform target = null;
        Transform origin = null;
        if (ctx.BodyAimConstraint != null)
        {
            if (ctx.BodyAimConstraint.data.sourceObjects.Count > 0)
            {
                target = ctx.BodyAimConstraint.data.sourceObjects[0].transform;
            }
            origin = ctx.BodyAimConstraint.data.constrainedObject;
        }
        if (origin == null) origin = climbHips;

        climbBodyLookReady = origin != null && target != null;
        if (!climbBodyLookReady)
        {
            if (ctx.LogEnabled) Debug.LogWarning("[ClimbIK] 攀爬身体 IK 装配不完整（body Multi-Aim 的被约束骨骼或目标为空），已停用身体 IK（不影响攀爬）。");
            return;
        }

        climbBodyLookTarget = target;
        climbBodyLookOrigin = origin;
        climbBodyLookDir = ctx.Transform.forward;
    }

    /// <summary>
    /// 身体注视写入：方向 = 墙面正向向“移动方向”转动，最大转角 Values.climbBodyLookAngle（比头小）。
    /// 无输入保持上一角度（不回正，与头一致）；目标点放在被约束骨骼（Chest）前方，
    /// Multi-Aim 以 Chest → 目标点定方向。注意：body aim constraint 当前只约束 Y 轴（左右），
    /// 上下是否可见取决于其 constrainedXAxis 是否开启。
    /// </summary>
    void UpdateBodyLook(PlayerContext ctx)
    {
        if (!climbBodyLookReady || climbBodyLookOrigin == null || climbBodyLookTarget == null) return;
        if (wallNormal.sqrMagnitude < MinNormalSqr) return;

        Vector3 forward = ctx.Transform.forward;
        Vector3 desired = climbBodyLookDir;   // 默认保持上一角度：无输入不回正
        Vector2 move = ctx.Input.Move;
        if (move.sqrMagnitude > ctx.Values.minMoveSqrMagnitude)
        {
            Vector3 wallUp = ClimbWallUp(wallNormal);
            Vector3 wallRight = ClimbWallRight(wallNormal, wallUp);
            Vector3 moveDir = wallUp * move.y + wallRight * move.x;
            if (moveDir.sqrMagnitude > MinNormalSqr)
            {
                desired = LookDirTowardMove(forward, moveDir.normalized, ctx.Values.climbBodyLookAngle);
            }
        }

        // 身体注视方向平滑时间（s，Values.climbBodyLookSmoothTime）
        climbBodyLookDir = SmoothLookDir(climbBodyLookDir, desired, ctx.Values.climbBodyLookSmoothTime);
        // 身体注视目标点距约束骨骼（Chest）距离（m，Values.climbBodyLookTargetDistance）
        climbBodyLookTarget.position = climbBodyLookOrigin.position + climbBodyLookDir * ctx.Values.climbBodyLookTargetDistance;
    }
    #endregion

    public override void OnAnimatorMove(PlayerContext ctx)
    {
        // 攀爬位移全量脚本接管：输入映射到墙面切平面 + 贴墙收敛
        if (wallNormal.sqrMagnitude < MinNormalSqr)
        {
            return;
        }

        Vector3 delta = ComputeClimbDelta(ctx);
        delta += ComputeWallHugDelta(ctx);
        ctx.CharacterController.Move(delta);
    }

    /// <summary>墙面切平面位移：输入映射到墙上坐标（W=上、S=下、D=右、A=左）。</summary>
    Vector3 ComputeClimbDelta(PlayerContext ctx)
    {
        Vector3 wallUp = ClimbWallUp(wallNormal);
        Vector3 wallRight = ClimbWallRight(wallNormal, wallUp);

        Vector3 moveDir = wallUp * ctx.Input.Move.y + wallRight * ctx.Input.Move.x;
        return moveDir * ctx.Values.climbSpeed * Time.deltaTime;
    }

    /// <summary>沿法线收敛到目标贴墙距离（让手部 IK 目标落在臂展内）。</summary>
    Vector3 ComputeWallHugDelta(PlayerContext ctx)
    {
        float distance = Vector3.Dot(ctx.Transform.position - wallPoint, wallNormal);
        float correction = ctx.Values.climbWallHugDistance - distance;
        return wallNormal * correction * Mathf.Clamp01(ctx.Values.climbWallHugSpeed * Time.deltaTime);
    }

    /// <summary>朝向墙面：身体平面垂直于墙面法线（面向墙），up 沿墙面切平面。</summary>
    void RotateTowardWall(PlayerContext ctx)
    {
        if (wallNormal.sqrMagnitude < MinNormalSqr) return;

        Vector3 wallUp = ClimbWallUp(wallNormal);
        Quaternion target = Quaternion.LookRotation(-wallNormal, wallUp);
        ctx.Transform.rotation = Quaternion.RotateTowards(ctx.Transform.rotation, target,
                                                          ctx.Values.rotateSpeed * Time.deltaTime);
    }

    #region 调试 · 攀爬墙面探测诊断（开关：PlayerMotionValuesSO.climbProbeDebugLog，默认关闭）
    /// <summary>探测诊断的公共字段串（失败行与恢复行共用，便于逐字段对照）。</summary>
    string ProbeDebugFields(PlayerContext ctx)
    {
        WallProbe probe = ctx.WallProbe;
        float missRatio = probe.LastTotalCount > 0
            ? 1f - (float)probe.LastHitCount / probe.LastTotalCount
            : 1f;
        Vector3 forward = Vector3.ProjectOnPlane(ctx.Transform.forward, Vector3.up).normalized;
        float distance = Vector3.Dot(ctx.Transform.position - wallPoint, wallNormal);   // 用最近一次有效平面

        return $"f{Time.frameCount} 连失={wallMissFrames}/{ctx.Values.climbExitMissFrames} " +
               $"结果={probe.LastFailReason} 命中={probe.LastHitCount}/{probe.LastTotalCount} " +
               $"缺失比={missRatio:P0}(阈值{ctx.Values.climbWallExitMissRatio:P0}) " +
               $"朝向夹角={probe.LastFacingAngle:F1}°(≤{probe.maxFacingAngle:F0}) " +
               $"簇内最大偏离={probe.LastNormalSpread:F1}°(容差{probe.maxNormalSpread:F0}) " +
               $"簇占比={probe.LastClusterShare:P0}(≥{probe.clusterMinShare:P0}) 剔除命中={probe.LastIgnoredCount} " +
               $"|n.y|={probe.LastMeanAbsY:F3}(≤{probe.maxSlope:F2}) " +
               $"各命中偏离=[{probe.GetDeviationList()}] 法线分布=[{probe.GetHitNormalGroups()}] " +
               $"| 位置={ctx.Transform.position:F2} 前向={forward:F2} 当前法线={wallNormal:F2} 距墙={distance:F2} " +
               $"命中明细=[{probe.GetHitDump()}]";
    }

    /// <summary>探测失败帧的诊断输出（仅开关打开时）：一条失败链只打印到退出阈值之后一帧（防刷屏）。</summary>
    void LogProbeFailure(PlayerContext ctx)
    {
        if (!ctx.Values.climbProbeDebugLog) return;
        if (wallMissFrames > ctx.Values.climbExitMissFrames + 1) return;
        if (ctx.LogEnabled) Debug.Log($"[ClimbProbe] 失败 {ProbeDebugFields(ctx)}");
    }

    /// <summary>从失败中恢复的那一帧（仅开关打开时）：与失败行逐字段对照，直接看出两次读取差在哪。</summary>
    void LogProbeRecovered(PlayerContext ctx)
    {
        if (!ctx.Values.climbProbeDebugLog || wallMissFrames <= 0) return;
        if (ctx.LogEnabled) Debug.Log($"[ClimbProbe] 恢复 {ProbeDebugFields(ctx)}");
    }

    /// <summary>
    /// 退出路径诊断输出（仅开关打开时）：三条退出路径各打印一行——用于区分"脱墙判定"与
    /// "向下爬至着陆 / 到顶请求"（后两条与探测无关，若日志显示是它们触发的，排查方向完全不同）。
    /// </summary>
    void LogClimbExit(PlayerContext ctx, string reason)
    {
        if (!ctx.Values.climbProbeDebugLog) return;

        if (ctx.LogEnabled) Debug.Log($"[ClimbExit] {reason} f{Time.frameCount} 连失={wallMissFrames} " +
                  $"命中={ctx.WallProbe.LastHitCount}/{ctx.WallProbe.LastTotalCount} " +
                  $"| 位置={ctx.Transform.position:F2} 朝向={ctx.Transform.eulerAngles:F1} " +
                  $"当前法线={wallNormal:F2} 锚点={wallPoint:F2}");
    }

    /// <summary>
    /// 抖动追踪（仅开关打开时）：探测**成功**帧也打一行，量化"不掉但一直在抖"的幅度与频率——
    /// 打印【原始拟合法线】/【平滑后法线】/【两者相对上次的夹角】以及目标 yaw 与实际 yaw。
    /// 触发条件：原始法线相对上次记录变化 ≥ JitterLogDeltaDeg，或每 JitterLogIntervalFrames 帧的心跳（防刷屏）。
    /// </summary>
    void LogProbeJitter(PlayerContext ctx, Vector3 rawNormal)
    {
        if (!ctx.Values.climbProbeDebugLog) return;

        float delta = lastLoggedRawNormal.sqrMagnitude > MinNormalSqr
            ? Vector3.Angle(lastLoggedRawNormal, rawNormal)
            : 0f;
        bool changed = delta >= JitterLogDeltaDeg;
        bool heartbeat = Time.frameCount % JitterLogIntervalFrames == 0;
        if (!changed && !heartbeat) return;
        lastLoggedRawNormal = rawNormal;

        Quaternion target = Quaternion.LookRotation(-wallNormal, ClimbWallUp(wallNormal));
        if (ctx.LogEnabled) Debug.Log($"[ClimbJitter] f{Time.frameCount} 原始法线={rawNormal:F3} 平滑法线={wallNormal:F3} " +
                  $"Δ原始={delta:F1}° 目标yaw={target.eulerAngles.y:F1}° 实际yaw={ctx.Transform.eulerAngles.y:F1}° " +
                  $"簇占比={ctx.WallProbe.LastClusterShare:P0} 剔除命中={ctx.WallProbe.LastIgnoredCount} " +
                  $"朝向夹角={ctx.WallProbe.LastFacingAngle:F1}°");
    }
    #endregion

    void WriteAnimatorParams(PlayerContext ctx)
    {
        var anim = ctx.AnimParams;   // 值缓存写入器：同值跳过 SetFloat（攀爬速度常量 0）
        // 攀爬动画分支不消费水平/垂直速度参数（body posture = 2 驱动），写 0
        anim.SetFloat(PlayerControllerScript.AnimVerticalSpeed, IdleSpeedParam);
        anim.SetFloat(PlayerControllerScript.AnimHorizontalSpeed, IdleSpeedParam);
        anim.SetFloat(PlayerControllerScript.AnimFallingSpeed, IdleSpeedParam);
    }

    #region 攀爬手部 IK
    /// <summary>
    /// 进入攀爬：缓存骨骼与双手 IK target；初始姿态 = 双手落在水平线上、中线两侧（避免从远处飞过来）；
    /// 装配不完整（缺头部/任一 target）时告警并停用攀爬手部 IK（身体攀爬不受影响）。
    /// </summary>
    void BeginHandIk(PlayerContext ctx)
    {
        climbHead = ctx.Animator.GetBoneTransform(HumanBodyBones.Head);
        // 头部 IK 目标：head Multi-Aim 的第一个源对象（场景装配为 "head look target"）
        Transform headLookTarget = null;
        if (ctx.HeadAimConstraint != null && ctx.HeadAimConstraint.data.sourceObjects.Count > 0)
        {
            headLookTarget = ctx.HeadAimConstraint.data.sourceObjects[0].transform;
        }
        climbHeadLookReady = climbHead != null && headLookTarget != null;
        if (climbHeadLookReady)
        {
            climbHeadLookTarget = headLookTarget;
            climbHeadLookDir = ctx.Transform.forward;
        }

        climbLeftTip = ctx.LeftHandConstraint != null ? ctx.LeftHandConstraint.data.tip : null;
        climbRightTip = ctx.RightHandConstraint != null ? ctx.RightHandConstraint.data.tip : null;
        if (climbLeftTip == null) climbLeftTip = ctx.Animator.GetBoneTransform(HumanBodyBones.LeftHand);
        if (climbRightTip == null) climbRightTip = ctx.Animator.GetBoneTransform(HumanBodyBones.RightHand);
        // Rig 缺装配时的回退手骨：进入缓存一次（到顶探测用；Tick 不再查人形骨骼）
        climbLeftFallbackBone = ctx.Animator.GetBoneTransform(HumanBodyBones.LeftHand);
        climbRightFallbackBone = ctx.Animator.GetBoneTransform(HumanBodyBones.RightHand);
        climbLeftTarget = ctx.LeftHandConstraint != null ? ctx.LeftHandConstraint.data.target : null;
        climbRightTarget = ctx.RightHandConstraint != null ? ctx.RightHandConstraint.data.target : null;

        climbIkReady = climbHead != null && climbLeftTarget != null && climbRightTarget != null;
        if (!climbIkReady)
        {
            if (ctx.LogEnabled) Debug.LogWarning("[ClimbIK] 攀爬手部 IK 装配不完整（头部骨骼或左/右手 TwoBoneIK 的 target 为空），已停用攀爬手部 IK（身体攀爬不受影响）。请检查 Rig 上左右手 TwoBoneIK 的 target 指派。");
            return;
        }

        climbHandPhase = false;
        climbHandLastCategory = ClimbDirNone;
        climbStepTimer = 0f;

        // 初始偏移：水平线（y=0）+ 中线两侧（x=±中线距离）
        climbHandLOffset = new Vector2(-ctx.Values.climbHandCenterDist, 0f);
        climbHandROffset = new Vector2(ctx.Values.climbHandCenterDist, 0f);
        climbHandLOffsetTarget = climbHandLOffset;
        climbHandROffsetTarget = climbHandROffset;
        // 初始旋转 = 墙面基准 × 各自偏移（立即到位，不做帧间插值，避免进入帧从旧旋转跳变）
        climbHandLRotation = ComputeClimbHandRotation(ctx, ctx.Values.climbLeftHandRotationOffset);
        climbHandRRotation = ComputeClimbHandRotation(ctx, ctx.Values.climbRightHandRotationOffset);
        WriteHandTargets(ctx);
    }

    /// <summary>
    /// 每帧手/脚 IK 姿态推进（共用同一节奏 climbStepInterval / climbSwitchTime）：
    /// 输入方向类别（ClimbDirNone 静止 / ±1 左右 / ±2 上下）→ 类别切换立即交替相位、
    /// 持续同向按步进间隔交替、静止保持姿态 → 手脚偏移分别平滑 → 各自目标合成贴墙。
    /// </summary>
    void UpdateClimbIk(PlayerContext ctx)
    {
        ctx.ClimbIkDebugActive = climbIkReady;   // 仅表示本帧数据有效；是否绘制由主体类 showClimbIkGizmos 开关决定
        if (wallNormal.sqrMagnitude < MinNormalSqr) return;

        int category = ClimbDirCategory(ctx.Input.Move);
        if (category == ClimbDirNone)
        {
            // 无输入：保持当前手脚姿态
            climbStepTimer = 0f;
            climbHandLastCategory = ClimbDirNone;
        }
        else if (category != climbHandLastCategory)
        {
            // 方向类别变化：立即交替姿态（不让旧姿态"沿用"到新方向）
            climbHandPhase = !climbHandPhase;
            climbHandLastCategory = category;
            ComputeClimbHandPose(ctx, category);
            ComputeClimbFootPose(ctx, category);
            climbStepTimer = 0f;
        }
        else
        {
            // 持续同方向移动：按间隔步进交替（两种姿态间循环）
            climbStepTimer += Time.deltaTime;
            if (climbStepTimer >= ctx.Values.climbStepInterval)
            {
                climbHandPhase = !climbHandPhase;
                climbStepTimer = 0f;
                ComputeClimbHandPose(ctx, category);
                ComputeClimbFootPose(ctx, category);
            }
        }

        // 姿态偏移在约 climbSwitchTime 秒内平滑过渡（帧率无关的指数式逼近）
        float t = ctx.Values.climbSwitchTime > MinSwitchTime
            ? Mathf.Clamp01(Time.deltaTime / ctx.Values.climbSwitchTime)
            : 1f;
        climbHandLOffset = Vector2.Lerp(climbHandLOffset, climbHandLOffsetTarget, t);
        climbHandROffset = Vector2.Lerp(climbHandROffset, climbHandROffsetTarget, t);
        if (climbFootIkReady)
        {
            climbFootLOffset = Vector2.Lerp(climbFootLOffset, climbFootLOffsetTarget, t);
            climbFootROffset = Vector2.Lerp(climbFootROffset, climbFootROffsetTarget, t);
        }

        if (climbIkReady) WriteHandTargets(ctx);
        if (climbFootIkReady) WriteFootTargets(ctx);
    }

    /// <summary>
    /// 计算双手期望偏移（墙面坐标：x = 横向沿墙面右轴，y = 高度沿墙面上轴）。
    /// - 上下（±2）：中线两侧固定 climbHandCenterDist；高度 = 水平线 ± climbHandAlternateLength，
    ///   相位决定"哪只手在上"（交替长度一致、上下对称）；
    /// - 左右（±1）：对应移动方向侧的手在水平线下方 climbHandPlaceDist、相反侧手上方同值；
    ///   横向 = 收拢/打开（中线距离 ∓/+ 开合幅度）随相位交替（双手幅度一致）。
    /// </summary>
    void ComputeClimbHandPose(PlayerContext ctx, int category)
    {
        Vector2 leftTarget;
        Vector2 rightTarget;
        float center = ctx.Values.climbHandCenterDist;

        if (category == ClimbDirRight || category == ClimbDirLeft)
        {
            float lateral = climbHandPhase
                ? center + ctx.Values.climbHandOpenAmount                       // 打开（外开于肩膀外）
                : Mathf.Max(0f, center - ctx.Values.climbHandOpenAmount);       // 收拢（内收于头下）
            float place = ctx.Values.climbHandPlaceDist;
            if (category == ClimbDirRight)
            {
                // 向右：右手（对应侧）在下方、左手在上方
                leftTarget = new Vector2(-lateral, place);
                rightTarget = new Vector2(lateral, -place);
            }
            else
            {
                // 向左：左手（对应侧）在下方、右手在上方
                leftTarget = new Vector2(-lateral, -place);
                rightTarget = new Vector2(lateral, place);
            }
        }
        else
        {
            float alternate = ctx.Values.climbHandAlternateLength;
            if (climbHandPhase)
            {
                // 左手在上、右手在下
                leftTarget = new Vector2(-center, alternate);
                rightTarget = new Vector2(center, -alternate);
            }
            else
            {
                // 右手在上、左手在下
                leftTarget = new Vector2(-center, -alternate);
                rightTarget = new Vector2(center, alternate);
            }
        }

        climbHandLOffsetTarget = leftTarget;
        climbHandROffsetTarget = rightTarget;
    }

    /// <summary>
    /// 目标合成并写入：水平线锚点 = 头部 + 墙面上轴 × climbHandLineHeight（跟随头部）；
    /// 墙面右/上轴由墙面法线推出（与角色朝向一致：forward = -法线）；
    /// 合成后投影到当前墙面平面（贴墙），再沿墙面法线向角色方向外推 climbHandWallNormalOffset——
    /// TwoBoneIK target 定位的是腕骨，腕骨不是掌心；不后退时掌心/手会陷入墙内。
    /// </summary>
    void WriteHandTargets(PlayerContext ctx)
    {
        if (!climbIkReady || wallNormal.sqrMagnitude < MinNormalSqr) return;

        Vector3 wallUp = ClimbWallUp(wallNormal);
        Vector3 wallRight = ClimbWallRight(wallNormal, wallUp);
        Vector3 anchor = climbHead.position + wallUp * ctx.Values.climbHandLineHeight;
        float wallOffset = ctx.Values.climbHandWallNormalOffset;

        Vector3 lPos = anchor + wallRight * climbHandLOffset.x + wallUp * climbHandLOffset.y;
        Vector3 rPos = anchor + wallRight * climbHandROffset.x + wallUp * climbHandROffset.y;
        climbLeftTarget.position = ProjectToWall(lPos) + wallNormal * wallOffset;
        climbRightTarget.position = ProjectToWall(rPos) + wallNormal * wallOffset;

        // 旋转写入：target.rotation = 墙面基准旋转 × 左右手偏移；随 climbSwitchTime 平滑（与位置一致），
        // 保证 Inspector 改偏移时手腕不瞬跳。约束 targetRotationWeight=1 且不保留偏移 → 该旋转即腕骨最终朝向。
        if (ctx.Values.climbHandWriteRotation)
        {
            float t = ctx.Values.climbSwitchTime > MinSwitchTime
                ? Mathf.Clamp01(Time.deltaTime / ctx.Values.climbSwitchTime)
                : 1f;
            climbHandLRotation = Quaternion.Slerp(climbHandLRotation,
                ComputeClimbHandRotation(ctx, ctx.Values.climbLeftHandRotationOffset), t);
            climbHandRRotation = Quaternion.Slerp(climbHandRRotation,
                ComputeClimbHandRotation(ctx, ctx.Values.climbRightHandRotationOffset), t);
            climbLeftTarget.rotation = climbHandLRotation;
            climbRightTarget.rotation = climbHandRRotation;
        }

        if (ctx.ClimbIkDebugActive)
        {
            ctx.ClimbLeftTarget = climbLeftTarget.position;
            ctx.ClimbRightTarget = climbRightTarget.position;
            ctx.ClimbLeftHandPos = climbLeftTip != null ? climbLeftTip.position : lPos;
            ctx.ClimbRightHandPos = climbRightTip != null ? climbRightTip.position : rPos;
        }
    }

    /// <summary>
    /// 计算手部 target 的目标世界旋转：墙面基准旋转 × 偏移欧拉。
    /// 墙面基准 = 角色贴墙朝向（forward = -法线朝向墙面、up = 墙面切平面上轴），
    /// 即 RotateTowardWall 使用的同一坐标系——角色对齐墙面后，基准系固定不随身体动画摆动。
    /// </summary>
    Quaternion ComputeClimbHandRotation(PlayerContext ctx, Vector3 eulerOffset)
    {
        // 防御：墙面法线无效（进入时探测失败等）时回退到角色自身朝向，避免 LookRotation 零向量
        if (wallNormal.sqrMagnitude < MinNormalSqr)
        {
            return ctx.Transform.rotation * Quaternion.Euler(eulerOffset);
        }
        Vector3 wallUp = ClimbWallUp(wallNormal);
        Quaternion wallBase = Quaternion.LookRotation(-wallNormal, wallUp);
        return wallBase * Quaternion.Euler(eulerOffset);
    }
    #endregion

    #region 攀爬几何与方向工具（墙面坐标 / 方向类别，头/身/手/脚共用）
    /// <summary>把位置投影到经过 wallPoint、法线为 wallNormal 的墙面上。</summary>
    Vector3 ProjectToWall(Vector3 pos)
    {
        if (wallNormal.sqrMagnitude < MinNormalSqr) return pos;
        return pos - wallNormal * Vector3.Dot(pos - wallPoint, wallNormal);
    }

    /// <summary>输入方向类别：ClimbDirNone 静止 / ClimbDirRight 右 / ClimbDirLeft 左 / ClimbDirUp 上 / ClimbDirDown 下。</summary>
    static int ClimbDirCategory(Vector2 dir)
    {
        if (dir.sqrMagnitude < InputDeadZoneSqr) return ClimbDirNone;
        return Mathf.Abs(dir.x) > Mathf.Abs(dir.y)
            ? (dir.x > 0 ? ClimbDirRight : ClimbDirLeft)
            : (dir.y > 0 ? ClimbDirUp : ClimbDirDown);
    }

    /// <summary>墙面坐标系的“上”轴（世界 up 在墙面切平面上的投影）。</summary>
    static Vector3 ClimbWallUp(Vector3 wallNormal)
        => Vector3.ProjectOnPlane(Vector3.up, wallNormal).normalized;

    /// <summary>墙面坐标系的“右”轴（与角色贴墙朝向 -wallNormal 正交）。</summary>
    static Vector3 ClimbWallRight(Vector3 wallNormal, Vector3 wallUp)
        => Vector3.Cross(wallUp, -wallNormal).normalized;

    /// <summary>注视目标方向：从 forward 向 moveDir 最多转 maxAngleDeg°（Slerp 精确转角）。</summary>
    static Vector3 LookDirTowardMove(Vector3 forward, Vector3 moveDir, float maxAngleDeg)
    {
        float maxAngle = Mathf.Max(0f, maxAngleDeg);
        if (maxAngle <= 0f) return forward;
        float between = Vector3.Angle(forward, moveDir);
        float t = between > LookAlignAngleEpsilon ? Mathf.Clamp01(maxAngle / between) : 0f;
        return Vector3.Slerp(forward, moveDir, t).normalized;
    }

    /// <summary>注视方向平滑：帧率无关的指数式逼近（同 climbSwitchTime 风格）。</summary>
    static Vector3 SmoothLookDir(Vector3 current, Vector3 desired, float smoothTime)
    {
        float t = smoothTime > MinSwitchTime ? Mathf.Clamp01(Time.deltaTime / smoothTime) : 1f;
        return Vector3.Slerp(current, desired, t).normalized;
    }
    #endregion

    #region 攀爬脚部 IK（与手共用节奏 climbStepInterval / climbSwitchTime）
    /// <summary>
    /// 进入攀爬：缓存臀部骨骼与左右腿 TwoBoneIK 的 target/tip；初始双脚在“臀部基准线”两侧。
    /// 装配不完整时告警并停用脚部 IK（身体攀爬不受影响）。
    /// </summary>
    void BeginFootIk(PlayerContext ctx)
    {
        climbHips = ctx.Animator.GetBoneTransform(HumanBodyBones.Hips);
        climbLeftLegTarget = ctx.LeftLegConstraint != null ? ctx.LeftLegConstraint.data.target : null;
        climbRightLegTarget = ctx.RightLegConstraint != null ? ctx.RightLegConstraint.data.target : null;
        climbLeftFootTip = ctx.LeftLegConstraint != null ? ctx.LeftLegConstraint.data.tip : null;
        climbRightFootTip = ctx.RightLegConstraint != null ? ctx.RightLegConstraint.data.tip : null;
        if (climbLeftFootTip == null) climbLeftFootTip = ctx.Animator.GetBoneTransform(HumanBodyBones.LeftFoot);
        if (climbRightFootTip == null) climbRightFootTip = ctx.Animator.GetBoneTransform(HumanBodyBones.RightFoot);

        climbFootIkReady = climbHips != null && climbLeftLegTarget != null && climbRightLegTarget != null;
        if (!climbFootIkReady)
        {
            if (ctx.LogEnabled) Debug.LogWarning("[ClimbIK] 攀爬脚部 IK 装配不完整（臀部骨骼或左/右腿 TwoBoneIK 的 target 为空），已停用脚部 IK（身体攀爬不受影响）。请检查 Rig 上左右腿 TwoBoneIK 的 target 指派。");
            return;
        }

        // 初始偏移：基准线（y=0）+ 中线两侧（避免进入帧从远处甩过来）
        float center = ctx.Values.climbFootCenterDist;
        climbFootLOffset = new Vector2(-center, 0f);
        climbFootROffset = new Vector2(center, 0f);
        climbFootLOffsetTarget = climbFootLOffset;
        climbFootROffsetTarget = climbFootROffset;
        // 初始旋转立即到位（不做帧间插值，避免进入帧跳变）
        climbFootLRotation = ComputeClimbFootRotation(ctx, ctx.Values.climbLeftFootRotationOffset);
        climbFootRRotation = ComputeClimbFootRotation(ctx, ctx.Values.climbRightFootRotationOffset);
        WriteFootTargets(ctx);
    }

    /// <summary>
    /// 计算双脚期望偏移（墙面坐标：x=横向，y=高度，相对“臀部 + climbFootLineHeight”基准线）。
    /// - 上下（±2）：与手同拍反相——climbHandPhase=true（左手在上）时左脚在下、右脚在上；
    /// - 左右（±1）：双脚与手同相【开合】——climbHandPhase=true 时打开（收拢偏移 + 开合幅度）、
    ///   false 时收拢（= 收拢偏移，不与中线并死）；两脚始终停在基准线上（y=0，不上下错动）。
    /// </summary>
    void ComputeClimbFootPose(PlayerContext ctx, int category)
    {
        if (!climbFootIkReady) return;

        float center = ctx.Values.climbFootCenterDist;
        if (category == ClimbDirRight || category == ClimbDirLeft)
        {
            // 与手同相开合（双脚都停在基准线上，不上下错动）
            float close = Mathf.Max(0f, ctx.Values.climbFootClosedOffset);
            float lateral = climbHandPhase
                ? close + ctx.Values.climbFootOpenAmount                        // 打开 = 收拢偏移 + 开合幅度
                : close;                                                        // 收拢 = 收拢偏移（不与中线并死）
            climbFootLOffsetTarget = new Vector2(-lateral, 0f);
            climbFootROffsetTarget = new Vector2(lateral, 0f);
        }
        else
        {
            // 与手同拍反相：climbHandPhase=true（左手在上）→ 左脚在下、右脚在上
            float alt = ctx.Values.climbFootAlternateLength;
            float leftY = climbHandPhase ? -alt : alt;
            float rightY = climbHandPhase ? alt : -alt;
            climbFootLOffsetTarget = new Vector2(-center, leftY);
            climbFootROffsetTarget = new Vector2(center, rightY);
        }
    }

    /// <summary>
    /// 脚部目标合成并写入：基准线锚点 = 臀部 + 墙面上轴 × climbFootLineHeight；
    /// 偏移合成后投影到墙面平面（贴墙），再沿墙面法线向角色方向外推 climbFootWallNormalOffset——
    /// TwoBoneIK target 定位的是脚踝而非脚掌/脚尖，不后退时脚会陷入墙内；
    /// 旋转 = 墙面基准 × 左右脚偏移欧拉，随共用 climbSwitchTime 平滑。
    /// </summary>
    void WriteFootTargets(PlayerContext ctx)
    {
        if (!climbFootIkReady || wallNormal.sqrMagnitude < MinNormalSqr) return;

        Vector3 wallUp = ClimbWallUp(wallNormal);
        Vector3 wallRight = ClimbWallRight(wallNormal, wallUp);
        Vector3 anchor = FootAnchor(ctx);
        float wallOffset = ctx.Values.climbFootWallNormalOffset;

        Vector3 lPos = anchor + wallRight * climbFootLOffset.x + wallUp * climbFootLOffset.y;
        Vector3 rPos = anchor + wallRight * climbFootROffset.x + wallUp * climbFootROffset.y;
        climbLeftLegTarget.position = ProjectToWall(lPos) + wallNormal * wallOffset;
        climbRightLegTarget.position = ProjectToWall(rPos) + wallNormal * wallOffset;

        float t = ctx.Values.climbSwitchTime > MinSwitchTime
            ? Mathf.Clamp01(Time.deltaTime / ctx.Values.climbSwitchTime)
            : 1f;
        climbFootLRotation = Quaternion.Slerp(climbFootLRotation,
            ComputeClimbFootRotation(ctx, ctx.Values.climbLeftFootRotationOffset), t);
        climbFootRRotation = Quaternion.Slerp(climbFootRRotation,
            ComputeClimbFootRotation(ctx, ctx.Values.climbRightFootRotationOffset), t);
        climbLeftLegTarget.rotation = climbFootLRotation;
        climbRightLegTarget.rotation = climbFootRRotation;
    }

    /// <summary>脚部基准线锚点（臀部 + 墙面上轴 × climbFootLineHeight）。</summary>
    Vector3 FootAnchor(PlayerContext ctx)
    {
        Vector3 wallUp = ClimbWallUp(wallNormal);
        Vector3 basePos = climbHips != null ? climbHips.position : ctx.Transform.position;
        return basePos + wallUp * ctx.Values.climbFootLineHeight;
    }

    /// <summary>脚部 target 的目标世界旋转：与手共用墙面基准旋转语义（target 轴向由旋转偏移微调）。</summary>
    Quaternion ComputeClimbFootRotation(PlayerContext ctx, Vector3 eulerOffset)
        => ComputeClimbHandRotation(ctx, eulerOffset);
    #endregion
}
