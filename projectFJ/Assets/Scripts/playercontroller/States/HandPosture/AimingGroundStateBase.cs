using UnityEngine;
using UnityEngine.Animations.Rigging;

/// <summary>
/// HandPosture 层 · 地面 × 手部 = Aiming 变体基类。
/// 收走 Rifle/Pistol/Grenade 三份 Aiming×Ground 共有的瞄准移动与程序化 IK 接管链：
/// - 旋转：始终朝向相机水平前方（SmoothDampAngle 阻尼追角，两段式进入对齐）；
/// - 速度：瞄准锁定各手持【自己的】瞄准档（rifle/pistol/grenade 独立档位，不接受奔跑）；两轴各自 MoveTowards 平滑，供 2D 混合树；
/// - 垂直/离地提议继承 GroundStateBase；位移由地面族 OnAnimatorMove 统一实现；
/// - 程序化 IK：轴点位置/父级只读（代码不改它的父级与位置）、枪根切父/过渡/退出还原、
///   腕-枪相对位姿捕获与一次性重锁、双手 ChainIK target 推算——全部为三份瞄准状态的公共流程；
///   轴点世界旋转不在此列：它由本状态每帧确定性推进（TickAxisRotation 写 ctx.AxisPointRotation），
///   再由主体类 PlayerControllerScript.LateUpdate 应用到轴点 transform。
///
/// Handing 层差异缝（叶子只覆写解析/语义，不写流程）：
/// - AimWeaponRoot / AimPivot / AimAxisOffset：枪根/轴点/offset 按武器解析；
/// - AimLocalRotation：枪根作为轴点子级时的 localRotation（默认 identity；Grenade 横握标定覆写）；
/// - AlwaysAimToFront：true = 稳定期也恒用"角色 yaw × 相机 pitch"身前目标（Grenade）；
///   false = 仅进瞄准过渡期用身前目标、稳定期用视线远点（Rifle/Pistol）；
/// - OnPostAimTargetsUpdated：Tick 中瞄准目标更新后的扩展缝（Grenade 调 GrenadeArcPreview）。
/// 可调参数见 PlayerMotionValuesSO；提议目标组合经 ctx.Handing 推导。
/// </summary>
public abstract class AimingGroundStateBase : GroundStateBase
{
    #region 状态内结构常量（语义见注释；可调参数见 PlayerMotionValuesSO）
    /// <summary>着地（非下落）时 falling speed 分量的常态值。</summary>
    static readonly float NoFallingSpeed = 0f;
    /// <summary>IK 过渡/重锁时长下限（s）：防"时长为 0"导致除零或瞬间完成（Inspector 输入 0 或负值时兜底）。</summary>
    static readonly float MinRigTransitionDuration = 0.001f;
    /// <summary>瞄准方向平方长度下限：低于该值视为方向无效（轴点与瞄准点重合时跳过旋转）。</summary>
    static readonly float MinAimDirSqr = 1e-6f;
    /// <summary>无轴点时的回退基准高度（m）：以角色根上方该高度近似轴点（仅枪身前目标回退路径）。</summary>
    static readonly float FallbackAxisHeight = 1.2f;
    /// <summary>相机水平分量下限：相机近垂直（朝天/朝地）时回退纯角色 forward，防 NaN。</summary>
    static readonly float MinCameraHorizLen = 1e-4f;
    /// <summary>移动目标补偿的启用阈值（平方速度）：低于该值按静止目标处理。</summary>
    static readonly float MovingAimTargetSpeedSqr = 1e-6f;
    #endregion

    float currentSpeed;         // 档位速度（该手持的瞄准档 × 输入模长，跨帧平滑；瞄准轴投影的基准）
    float aimVerticalSpeed;     // 瞄准轴：相机前后分量（平滑状态跨帧保持）
    float aimHorizontalSpeed;   // 瞄准轴：相机左右分量（平滑状态跨帧保持）
    float aimYaw;               // 瞄准朝向（平滑后的角色 yaw，度；SmoothDampAngle 状态跨帧保持）
    float aimYawVelocity;       // 瞄准朝向的当前角速度（°/s；SmoothDampAngle 内部状态）
    float aimAlignTimer;        // 进入对齐阶段剩余时长（>0 时用高响应平滑时间快速到位）

    // —— 程序化 IK 接管（轴点位置/父级只读；世界旋转由本状态推进、主体类 LateUpdate 应用；枪根为轴点子级；双手由枪根反推）——
    Transform rigRoot;                  // 枪根（Handing 层 AimWeaponRoot 解析：RifleRoot/PistolRoot/GrenadeRoot）
    Transform rigPivot;                 // 轴点（Handing 层 AimPivot 解析；本类不写它的 transform，旋转经 ctx.AxisPointRotation 由主体类 LateUpdate 应用）
    Vector3 rigOffset;                  // 枪根作为轴点子级时的 localPosition（Handing 层 AimAxisOffset 解析）
    Shoot rigShoot;                     // 本武器的射击组件（进入瞄准时按枪根解析一次；ShootDesign.md §4）
    bool warnedMissingShoot;            // 瞄准态未找到射击组件时只告警一次
    bool rigHeld;                       // true = 瞄准 IK 接管中（枪根已切到轴点下）
    Transform rigSavedParent;           // 进入前父级（优先 ctx.RightHandWrist）
    Vector3 rigSavedLocalPosition;      // 进入前 local TRS（退出时恢复，交还动画系统）
    Quaternion rigSavedLocalRotation;
    Vector3 rigSavedLocalScale;
    Vector3 rigStartLocalPosition;      // 过渡起点 local（切父后保持进入瞬间世界位姿）
    Quaternion rigStartLocalRotation;
    float rigTransitionRemaining;       // 过渡剩余时间；>0 = 仍在进瞄准插值阶段
    float rigTransitionDuration;        // 本次过渡总时长（进入时锁定）

    // 瞄准方向统一 = 视线远点（相机 forward × aimMissPointDistance）：方向随视线连续变化，
    // 命中↔未命中切换不再引起枪口/头/胸转向跳变（无需落点平滑——旧"跳变检测+追赶"已随
    // 命中点目标删除，见 2026-09-03 记录与 UpdateAimTargets 注释）。
    // 近物命中时子弹（未来从出弹点沿该方向）与准星的微小视差偏移由弹道特效掩盖（后续工作）。

    // 进入瞬间捕获的"腕-枪"常量位姿（枪根空间 local）；瞄准全程据此推算 ChainIK target 的世界位姿
    bool rightWristCaptured;
    Vector3 rightWristLocalPos;
    Quaternion rightWristLocalRot;
    bool leftWristCaptured;
    Vector3 leftWristLocalPos;
    Quaternion leftWristLocalRot;

    // 轴点当前世界旋转（状态类确定性推进：RotateTowards 限速后写入 ctx.AxisPointRotation，
    // LateUpdate 应用它、双手 target 也用它推算——三者同帧同值，消除"枪先转、手后算"错位穿模）
    Quaternion rigAxisRotation;

    // 上一次瞄准查询快照：只在真正射出一发时打印，避免瞄准期间逐帧刷日志。
    bool aimDebugValid;
    bool aimDebugEnvironmentHit;
    RaycastHit aimDebugEnvironmentHitInfo;
    bool aimDebugEnemyHit;
    EnemyBoneHit aimDebugEnemyHitInfo;
    Vector3 aimDebugTargetVelocity;
    float aimDebugTargetRadius;
    bool aimDebugUseEnemyHit;
    bool aimDebugCompensationApplied;
    Vector3 aimDebugRayOrigin;
    Vector3 aimDebugRayDirection;
    Vector3 aimDebugCompensatedEnemyPoint;
    Vector3 aimDebugCameraAngularVelocity;
    Vector3 aimDebugTargetPlanarVelocity;
    Vector3 aimDebugTargetViewVelocity;
    Vector3 aimDebugCameraViewVelocity;
    Vector3 aimDebugResidualViewVelocity;
    Vector3 aimDebugAssistViewVelocity;
    float aimDebugAssistRightSpeed;
    float aimDebugAssistUpSpeed;
    float aimDebugAssistSpeedWeight;
    float aimDebugVerticalOffsetLimit;
    float aimDebugFlightTime;
    Vector3 aimDebugVelocityOffset;
    Vector3 aimDebugBoneRadiusOffset;
    Vector3 previousAimCameraForward;
    bool hasPreviousAimCameraForward;

    // 手-枪锁定策略：
    // 进入瞬间一次性捕获（手立即贴枪，连续无跳，握位=进入时刻动画混合位）；
    // 等 aimHandCaptureTime（> 动画 crossfade）后【一次性】重捕获"动画稳态握位"，
    // 并在 aimHandRelockBlendTime 内平滑过渡（手在枪上从混合握位滑到稳态握位，无跳无脱手）。
    // 注意：不可在 crossfade 期间每帧重捕获——每帧重捕获会让 target=动画腕位，
    // 手被钉在动画位置（脱离程序化枪位）→ 手/枪分离观感（上一版已踩坑）。
    bool rigHandLocked;
    float rigRelockRemaining;
    float rigRelockBlendRemaining;
    float rigRelockBlendDuration;
    Vector3 rightWristPrevPos;        // 重捕获前的旧握位快照（平滑过渡起点）
    Quaternion rightWristPrevRot;
    Vector3 leftWristPrevPos;
    Quaternion leftWristPrevRot;

    #region Handing 层差异缝（叶子只解析武器数据/声明语义，不写流程）
    /// <summary>枪根（瞄准 IK 接管对象）：Rifle/Pistol/Grenade 叶子解析各自 ctx 引用。</summary>
    protected abstract Transform AimWeaponRoot(PlayerContext ctx);

    /// <summary>轴点（旋转不变点；父级与位置只读，世界旋转由本状态确定性推进、主体类 LateUpdate 应用）：Rifle/Pistol → ctx.AimAxisPoint；Grenade → ctx.GrenadeAxisPoint。</summary>
    protected abstract Transform AimPivot(PlayerContext ctx);

    /// <summary>枪根作为轴点子级时的 localPosition（offset）：各武器独立标定字段。</summary>
    protected abstract Vector3 AimAxisOffset(PlayerContext ctx);

    /// <summary>
    /// 枪根作为轴点子级时的 localRotation：默认 identity（步枪/手枪瞄准姿态竖直）；
    /// Grenade 覆写为 ctx.GrenadeAxisLocalRotation（横握手雷需相对肘部轴点的旋转标定）。
    /// </summary>
    protected virtual Quaternion AimLocalRotation(PlayerContext ctx) => Quaternion.identity;

    /// <summary>
    /// 是否稳定期也恒用"角色 yaw × 相机 pitch"身前目标（Grenade 抛掷偏航占位 = true）；
    /// false = 仅进瞄准过渡期用身前点、稳定期切视线远点（Rifle/Pistol）。
    /// </summary>
    protected virtual bool AlwaysAimToFront => false;

    /// <summary>Tick 中瞄准目标更新后的扩展缝（默认空；Grenade 叶子覆写调 GrenadeArcPreview.Tick）。</summary>
    protected virtual void OnPostAimTargetsUpdated(PlayerContext ctx) { }

    /// <summary>
    /// 是否执行瞄准程序化 IK 接管（默认 true）。
    /// 覆写 false = 本状态只用瞄准族的移动 / 转向，不开火、不切枪根、不写双手 / 头胸 target、不写轴点旋转
    /// —— 投掷走廊（ThrowingGrenadeGroundStateBase）用它把手臂交给投掷动画（ShootDesign.md §7.6）。
    /// </summary>
    protected virtual bool TakesOverAimRig => true;

    /// <summary>
    /// 开火命中一发后的扩展缝（默认空）：手雷叶子据此把"投掷"提议成投掷走廊状态（ShootDesign.md §7.6）。
    /// 调用时机 = TickShoot 内本发结果产出、相机后坐分发之后；参数为本发结果（只读）。
    /// </summary>
    protected virtual void OnShotFired(PlayerContext ctx, in ShootShot shot) { }

    /// <summary>瞄准 IK 接管是否生效（手雷叶子把弧线门控交给 GrenadeArcPreview 时读取）。</summary>
    protected bool RigHeld => rigHeld;

    /// <summary>本武器的射击组件（进入瞄准时按枪根解析；供叶子做只读查询，例如手雷读剩余库存）。</summary>
    protected Shoot RigShoot => rigShoot;

    /// <summary>枪根进瞄准过渡是否进行中（手雷叶子把弧线门控交给 GrenadeArcPreview 时读取）。</summary>
    protected bool RigTransitioning => rigTransitionRemaining > 0f;
    #endregion

    #region 状态生命周期与瞄准移动（Enter/Exit/Tick）
    public override void Enter(PlayerContext ctx)
    {
        // 运动交接（player-controller-design §5 约定：写入 = 上一状态 Tick，读取 = 新状态 Enter）：
        // 档位速度与【两轴分量】都要继承 —— 两轴分量由上一帧速度投影到相机轴还原
        //（Tick 里 velocity = camForward × aimVerticalSpeed + camRight × aimHorizontalSpeed，投影即原值）。
        // 为什么不能清零：瞄准 ↔ 投掷这类同族状态切换，每帧都用这两轴重建 2D 混合树参数，
        // 清零会让混合树瞬间回到 (0,0) = 站立 idle，表现为"切状态时突然直起身子"（移动中最明显）。
        currentSpeed = ctx.Motion.HorizontalSpeed;
        Vector3 inheritedVelocity = ctx.Motion.Velocity;
        inheritedVelocity.y = 0f;
        Vector3 camForward = CameraForward(ctx);
        Vector3 camRight = CameraRight(ctx);
        aimVerticalSpeed = Vector3.Dot(inheritedVelocity, camForward);
        aimHorizontalSpeed = Vector3.Dot(inheritedVelocity, camRight);

        // 瞄准朝向初值 = 当前角色朝向（yaw），避免从 0° 起算；进入对齐阶段计时启动。
        // 进入瞄准不做瞬时写入旋转——改为"两段式插值"：前 aimAlignTime 用高响应平滑时间
        // （aimAlignSmoothTime，快速但平滑地转向相机方向），之后恢复常规瞄准跟随参数。
        // 兼顾：① 无瞬转/无卡顿；② 肩位枢轴扫动被压缩在对齐窗口内，混合端点尽早稳定。
        Vector3 fwd = ctx.Transform.forward;
        aimYaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
        aimYawVelocity = 0f;
        aimAlignTimer = ctx.Values.aimAlignTime;

        if (TakesOverAimRig)
        {
            // 程序化 IK 接管：捕获腕-枪相对位姿 → 枪根切到轴点下 → 启动过渡
            BeginAimRig(ctx);

            // 进入即设置瞄准引导目标（首帧目标位置正确，约束无"从旧位置追过来"的过程；
            // 瞄准方向=视线远点，无跳变平滑字段）
            UpdateAimTargets(ctx);
        }
    }

    public override void Exit(PlayerContext ctx)
    {
        // 退出瞄准：先冻结最后一份"瞄准位"——瞄准状态此后不再写 target，主体类的目标混合需要它作为
        // 固定端点把手臂混合回 idle 位（见 PlayerControllerScript.UpdateAimHandIkBlendTargets）：
        // 右手记世界位姿，左手记【武器局部】位姿（与瞄准期间"腕-枪局部量"同一种算法，避免与枪错位）。
        // 未接管枪根（装配缺失）时没有有效瞄准位，快照直接作废、混合不介入。
        if (rigHeld)
            ctx.BeginAimExitBlend(ctx.Handing, rigRoot, ctx.RightArmChainConstraint, ctx.LeftArmChainConstraint);
        else
            ctx.ClearAimExitBlend();
        ctx.AimRigActive = false;
        // 中止本轮射击循环：表现偏移、CD 与散布累积复位（ShootDesign.md §5.2），并释放本武器射击组件引用
        if (rigShoot != null) rigShoot.AbortShotCycle();
        rigShoot = null;
        aimDebugValid = false;
        hasPreviousAimCameraForward = false;
        // 相机后坐：结束上抬推进、清掉 roll 表现（已抬上去的角度留在瞄准轴上，由玩家压枪）
        ctx.CameraRecoil?.StopRecoil();
        RestoreAimRig(ctx);
    }

    public override void Tick(PlayerContext ctx)
    {
        float dt = Time.deltaTime;

        if (TakesOverAimRig)
        {
            // 开火分发必须先于枪根基准位姿写入：本发 offset 与手部推算同帧生效（ShootDesign.md §8）
            TickShoot(ctx);

            // 过渡期内把枪根 local 平滑修正到 offset；过渡结束后每帧持续应用 offset（改值即时生效）
            TickAimRigTransition(ctx);

            // 每帧把头/胸约束的目标移到相机瞄准点（枪口方向由 GunAimPoint 驱动轴点旋转，见 TickAxisRotation）
            UpdateAimTargets(ctx);

            // 扩展缝：瞄准目标更新后的武器特例（Grenade 弧线预览）
            OnPostAimTargetsUpdated(ctx);
        }

        RotateTowardCameraForward(ctx);

        // 档位速度平滑（瞄准锁定【该手持】自己的瞄准档：rifle/pistol/grenade 独立档位，不接受奔跑输入，Shift 无效）
        currentSpeed = ctx.Values.MoveAimSpeed(currentSpeed, ctx.Input.Move.magnitude, dt, ctx.Handing);

        // WASD 投影到相机前/右轴（越肩视角：不转向，动画 2D 混合树表现方向）
        Vector3 camForward = CameraForward(ctx);
        Vector3 camRight = CameraRight(ctx);
        Vector3 moveDir = camForward * ctx.Input.Move.y + camRight * ctx.Input.Move.x;
        if (moveDir.sqrMagnitude > ctx.Values.minMoveSqrMagnitude)
        {
            moveDir.Normalize();
        }

        float targetVertical = Vector3.Dot(moveDir, camForward) * currentSpeed;
        float targetHorizontal = Vector3.Dot(moveDir, camRight) * currentSpeed;
        aimVerticalSpeed = Mathf.MoveTowards(aimVerticalSpeed, targetVertical, ctx.Values.aimAcceleration * dt);
        aimHorizontalSpeed = Mathf.MoveTowards(aimHorizontalSpeed, targetHorizontal, ctx.Values.aimAcceleration * dt);

        // 垂直：着地贴地 / 离地累积重力（瞄准中走下边沿；地面族公共计算）
        float vertical = NextGroundVertical(ctx, ctx.Motion.VerticalVelocity, dt);

        // 写回共享运动槽（水平 = 两瞄准轴合成的相机空间速度；供滞空继承）
        var velocity = ctx.Motion.Velocity;
        velocity = camForward * aimVerticalSpeed + camRight * aimHorizontalSpeed;
        velocity.y = vertical;
        ctx.Motion.Velocity = velocity;

        // 离地且垂直速度越过死区 → 提议滞空（请求边裁决；瞄准无滞空组合，切换即取消瞄准）
        if (TryRequestAirborneExit(ctx, vertical)) return;

        WriteAnimatorParams(ctx);
    }

    /// <summary>
    /// 开火分发（ShootDesign.md §4 / §8）：取开火输入 → 上报本武器的 Shoot（节奏 / 次数 / 单发连发
    /// 都在 Shoot 内裁决）→ 命中一发时把相机侧参数分发给相机后坐。
    /// - 可射击时机由"只有瞄准态有此路径"编码，不再做运行期姿态判定；
    /// - 瞄点取上一帧的 `ctx.LastAimPoint`：那正是玩家扣扳机时屏幕上看到的那一点（相机位姿本身也在
    ///   LateUpdate 才写入，帧内先后关系与渲染一致）；
    /// - 子弹请求由 Shoot 内部交给 `bulletManager`，本方法不重复提交。
    /// </summary>
    void TickShoot(PlayerContext ctx)
    {
        if (rigShoot == null)
        {
            if (!warnedMissingShoot)
            {
                warnedMissingShoot = true;
                if (ctx.LogEnabled) Debug.LogWarning($"[AimShoot] 瞄准态未在枪根下找到 Shoot 组件（{ctx.Handing}）：" +
                                 "检查武器预制体是否挂了 RifleShoot / PistolShoot / GrenadeShoot");
            }
            return;
        }

        rigShoot.Tick(Time.deltaTime);

        PlayerInputState input = ctx.Input;
        Vector3 sight = ctx.MainCamera != null ? ctx.MainCamera.transform.forward : ctx.Transform.forward;
        var target = new ShootTarget(ctx.LastAimPoint, sight);

        bool fired = rigShoot.SubmitFireInput(input.FireHeld,
                                              input.HadSignalThisFrame(PlayerInputState.Signal.FirePressed),
                                              target, out ShootShot shot);
        if (!fired) return;

        if (rigShoot is GunShoot gunShoot)
            LogAimShot(ctx, gunShoot, target, shot);

        // 相机侧后坐（ShootDesign.md §7.4 / §7.5）：武器侧只给每发数值 —— 上抬（真实后坐）由相机侧按
        // "每发角度 ÷ 射击间隔"逐帧匀速写进瞄准 POV 轴、roll（表现）按同一间隔逐发脉冲回落；
        // 本方法只负责把参数交出去，不碰相机。
        ctx.CameraRecoil?.AddRecoil(shot.RecoilUpDeg, rigShoot.ShotInterval, shot.RollDeg);

        // 本发之后的武器特例（手雷 → 投掷走廊）
        OnShotFired(ctx, shot);
    }
    #endregion

    #region 瞄准目标与轴点旋转（约束目标位置、确定性旋转推进）
    /// <summary>
    /// 瞄准引导目标更新：
    /// 头/胸的瞄准方向【统一 = 视线远点】（相机中心 forward × aimMissPointDistance 处的点）；
    /// 枪口目标（GunAimPoint）驱动轴点旋转：Rifle/Pistol 过渡期用角色身前点、结束后用视线远点；
    /// Grenade（AlwaysAimToFront）恒定用"角色 yaw × 相机 pitch"身前点（抛掷偏航占位）——
    /// 方向随视线连续变化，命中↔未命中/表面切换不再引起转向跳变（原"命中点+跳变平滑"方案已弃用，
    /// 视差切换是目前体感跳变的根源，方向统一到视线后该根源消失）。
    /// 准星落点同时查询场景 PhysX 与枪械子弹管理器的空间哈希怪物线段命中，取沿线更近者；
    /// 怪物查询只读骨骼命中点，不施加伤害 / 冲量，也不改怪物状态。
    /// 枪口在"进瞄准过渡期"指向角色身前（角色可能仍在转身，若此时追相机瞄准点，
    /// 枪口会随转身扫出大圆弧），过渡结束后切换到视线远点。
    /// 过渡期方向 = 角色 yaw + 相机 pitch：偏航随角色对齐过程平滑，俯仰提前取相机值，
    /// 避免过渡结束切到视线远点时出现俯仰阶跃。
    /// 只移动目标对象 position，不改约束引用（约束装配即定，与本项目程序化 IK 目标约定一致）；
    /// 约束 weight 由动画参数经 SetIKweight 回写，本方法不参与。
    /// </summary>
    void UpdateAimTargets(PlayerContext ctx)
    {
        Camera cam = ctx.MainCamera;
        if (cam == null) return;

        // 准星判定射线：场景 PhysX 与 GPU 怪物空间哈希各查一次，沿线最近的命中决定 LastAimPoint。
        // 场景射线负责墙体遮挡；怪物查询只读，不施加受击（真正受击仍由子弹命中链路负责）。
        float rayDistance = ctx.Values.aimRayDistance;
        Vector3 rayOrigin = cam.transform.position;
        Vector3 rayDirection = cam.transform.forward;
        Vector3 cameraAngularVelocity =
            ResolveCameraAngularVelocity(rayDirection, Time.deltaTime);
        var ray = new Ray(rayOrigin, rayDirection);
        bool environmentHit = Physics.Raycast(ray, out RaycastHit hitInfo,
                                              rayDistance, ctx.Values.aimRayMask);

        Vector3 rayEnd = rayOrigin + rayDirection * rayDistance;
        EnemyBoneHit enemyBoneHit = default;
        Vector3 enemyTargetVelocity = Vector3.zero;
        float enemyTargetRadius = 0f;
        GunShoot gunShoot = rigShoot as GunShoot;
        bool enemyHit = gunShoot != null &&
                        gunShoot.TryQueryAimHit(
                            rayOrigin, rayEnd, 0f, out enemyBoneHit,
                            out enemyTargetVelocity, out enemyTargetRadius);

        const float HitTieEpsilon = 1e-5f;
        bool useEnemyHit = enemyHit &&
                           (!environmentHit || enemyBoneHit.Distance < hitInfo.distance - HitTieEpsilon);
        bool hit = useEnemyHit || environmentHit;

        // 瞄准方向目标 = 视线远点（统一、连续；近物命中时与准星的微小视差偏移由后续弹道特效掩盖）
        Vector3 lookPoint = rayOrigin + rayDirection * ctx.Values.aimMissPointDistance;

        // 移动目标追踪辅助：贴地怪只采用 XZ 速度，避免根节点跟随坡面的世界 Y 直接变成子弹上跳。
        Vector3 enemyAimPoint = enemyBoneHit.Point;
        Vector3 targetPlanarVelocity = ctx.Values.movingAimTargetUsePlanarVelocityOnly
            ? new Vector3(enemyTargetVelocity.x, 0f, enemyTargetVelocity.z)
            : enemyTargetVelocity;
        Vector3 targetViewVelocity = ProjectOntoViewPlane(targetPlanarVelocity, rayDirection);
        Vector3 cameraViewVelocity = ProjectOntoViewPlane(
            Vector3.Cross(cameraAngularVelocity, enemyBoneHit.Point - rayOrigin),
            rayDirection);
        Vector3 residualViewVelocity = targetViewVelocity - cameraViewVelocity;
        Vector3 trackingViewVelocity =
            cameraViewVelocity * ctx.Values.movingAimTargetCameraTrackingScale;
        Vector3 assistViewVelocity = residualViewVelocity + trackingViewVelocity;
        float aimAssistFlightTime = gunShoot != null
            ? EstimateProjectileFlightTime(gunShoot.muzzle, enemyBoneHit.Point, gunShoot.bulletData)
            : 0f;
        float assistSpeedWeight = ResolveAssistSpeedWeight(
            targetViewVelocity.magnitude,
            ctx.Values.movingAimTargetMinAssistSpeed,
            ctx.Values.movingAimTargetFullAssistSpeed);
        Vector3 cameraRight = cam.transform.right;
        Vector3 cameraUp = cam.transform.up;
        float assistRightSpeed = Vector3.Dot(assistViewVelocity, cameraRight);
        float assistUpSpeed = Vector3.Dot(assistViewVelocity, cameraUp);
        float verticalScale = ctx.Values.movingAimTargetVerticalScale;
        Vector3 velocityOffset =
            (cameraRight * assistRightSpeed +
             cameraUp * (assistUpSpeed * verticalScale)) *
            (aimAssistFlightTime * ctx.Values.movingAimTargetVelocityScale * assistSpeedWeight);

        Vector3 boneRadiusOffset = Vector3.zero;
        if (targetViewVelocity.sqrMagnitude > MovingAimTargetSpeedSqr)
        {
            float boneRadius = enemyTargetRadius * ctx.Values.movingAimTargetBoneRadiusScale;
            Vector3 targetViewDirection = targetViewVelocity.normalized;
            boneRadiusOffset =
                cameraRight * Vector3.Dot(targetViewDirection, cameraRight) * boneRadius +
                cameraUp * (Vector3.Dot(targetViewDirection, cameraUp) * boneRadius * verticalScale);
            boneRadiusOffset *= assistSpeedWeight;
        }

        // 水平/竖直分别成形后，再限制最终竖直位移；水平偏移不参与该上限。
        Vector3 unclampedCompensation = velocityOffset + boneRadiusOffset;
        float compensationRight = Vector3.Dot(unclampedCompensation, cameraRight);
        float compensationUp = Vector3.Dot(unclampedCompensation, cameraUp);
        float verticalOffsetLimit = Mathf.Max(0f, ctx.Values.movingAimTargetMaxVerticalOffset);
        compensationUp = Mathf.Clamp(compensationUp, -verticalOffsetLimit, verticalOffsetLimit);
        Vector3 compensationOffset =
            cameraRight * compensationRight + cameraUp * compensationUp;
        bool compensationApplied =
            useEnemyHit &&
            ctx.Values.movingAimTargetRadiusCompensation &&
            compensationOffset.sqrMagnitude > 1e-10f;
        if (compensationApplied)
            enemyAimPoint += compensationOffset;

        // 记录本帧瞄准信息（Scene 视图 Gizmos 调试：绿=命中 / 黄=未命中远点）
        ctx.LastAimPoint = useEnemyHit ? enemyAimPoint
                         : environmentHit ? hitInfo.point
                         : lookPoint;
        ctx.LastAimValid = true;
        ctx.LastAimHit = hit;

        aimDebugValid = true;
        aimDebugEnvironmentHit = environmentHit;
        aimDebugEnvironmentHitInfo = hitInfo;
        aimDebugEnemyHit = enemyHit;
        aimDebugEnemyHitInfo = enemyBoneHit;
        aimDebugTargetVelocity = enemyTargetVelocity;
        aimDebugTargetRadius = enemyTargetRadius;
        aimDebugUseEnemyHit = useEnemyHit;
        aimDebugCompensationApplied = compensationApplied;
        aimDebugRayOrigin = rayOrigin;
        aimDebugRayDirection = rayDirection;
        aimDebugCompensatedEnemyPoint = enemyAimPoint;
        aimDebugCameraAngularVelocity = cameraAngularVelocity;
        aimDebugTargetPlanarVelocity = targetPlanarVelocity;
        aimDebugTargetViewVelocity = targetViewVelocity;
        aimDebugCameraViewVelocity = cameraViewVelocity;
        aimDebugResidualViewVelocity = residualViewVelocity;
        aimDebugAssistViewVelocity = assistViewVelocity;
        aimDebugAssistRightSpeed = assistRightSpeed;
        aimDebugAssistUpSpeed = assistUpSpeed;
        aimDebugAssistSpeedWeight = assistSpeedWeight;
        aimDebugVerticalOffsetLimit = verticalOffsetLimit;
        aimDebugFlightTime = aimAssistFlightTime;
        aimDebugVelocityOffset = velocityOffset;
        aimDebugBoneRadiusOffset = boneRadiusOffset;

        bool transitioning = rigHeld && rigTransitionRemaining > 0f;
        Vector3 gunTarget = (transitioning || AlwaysAimToFront) ? AimFrontTarget(ctx) : lookPoint;

        // 枪口专用瞄准点：过渡期=角色身前点（角色仍在转身对齐，不追相机落点）；
        // 平时=视线远点。PlayerControllerScript.LateUpdate 据此覆盖轴点旋转。
        ctx.GunAimPoint = gunTarget;

        // 轴点旋转确定性推进：必须【先】于双手推算——手部 target 与 LateUpdate 写入轴点的
        // 旋转使用同一值（ctx.AxisPointRotation），消除"枪先转、手后算"的同帧错位穿模。
        TickAxisRotation(ctx);

        SetAimTargetPosition(ctx.HeadAimConstraint, lookPoint);
        SetAimTargetPosition(ctx.BodyAimConstraint, lookPoint);

        // 瞄准全程：双手 ChainIK target 由"进入时捕获的腕-枪相对位姿 × 当前枪根位姿"推算
        UpdateHandTargets(ctx);
    }

    void LogAimShot(PlayerContext ctx, GunShoot gunShoot, in ShootTarget target, in ShootShot shot)
    {
        if (!ctx.Values.aimTargetDebugLog) return;

        string enemy = !aimDebugValid
            ? "no-query"
            : aimDebugEnemyHit
                ? $"hit UnitId={aimDebugEnemyHitInfo.UnitId} bone={aimDebugEnemyHitInfo.Bone} " +
                  $"distance={aimDebugEnemyHitInfo.Distance:F3} raw={aimDebugEnemyHitInfo.Point} " +
                  $"velocity={aimDebugTargetVelocity} speed={aimDebugTargetVelocity.magnitude:F3} " +
                  $"hitRadius={aimDebugTargetRadius:F3} " +
                  $"compensated={aimDebugCompensatedEnemyPoint}"
                : "miss";
        string environment = !aimDebugValid
            ? "no-query"
            : aimDebugEnvironmentHit
                ? $"hit distance={aimDebugEnvironmentHitInfo.distance:F3} " +
                  $"point={aimDebugEnvironmentHitInfo.point} " +
                  $"collider={(aimDebugEnvironmentHitInfo.collider != null ? aimDebugEnvironmentHitInfo.collider.name : "(null)")}"
                : "miss";
        string winner = !aimDebugValid
            ? "Unknown"
            : aimDebugUseEnemyHit ? "Enemy" : aimDebugEnvironmentHit ? "Environment" : "Miss";
        string rawEnemyPoint = aimDebugValid && aimDebugEnemyHit
            ? aimDebugEnemyHitInfo.Point.ToString()
            : "none";
        Vector3 shotDirection = shot.Request.Rotation * Vector3.forward;

        Debug.Log(
            $"[AimShot] frame={Time.frameCount} weapon={gunShoot.GetType().Name} winner={winner} " +
            $"compensation={ctx.Values.movingAimTargetRadiusCompensation} applied={aimDebugCompensationApplied}\n" +
            $"  aim rawEnemy={rawEnemyPoint} final={target.AimPoint} " +
            $"rayOrigin={aimDebugRayOrigin} rayDirection={aimDebugRayDirection}\n" +
            $"  assist cameraOmega={aimDebugCameraAngularVelocity} " +
            $"targetPlanarVelocity={aimDebugTargetPlanarVelocity} " +
            $"targetViewVelocity={aimDebugTargetViewVelocity} " +
            $"cameraViewVelocity={aimDebugCameraViewVelocity} " +
            $"residual={aimDebugResidualViewVelocity} flight={aimDebugFlightTime:F3}s\n" +
            $"  assist rightSpeed={aimDebugAssistRightSpeed:F3} " +
            $"upSpeed={aimDebugAssistUpSpeed:F3} " +
            $"speedWeight={aimDebugAssistSpeedWeight:F3} " +
            $"velocityOffset={aimDebugVelocityOffset} " +
            $"boneRadiusOffset={aimDebugBoneRadiusOffset} " +
            $"velocityScale={ctx.Values.movingAimTargetVelocityScale:F2} " +
            $"trackingScale={ctx.Values.movingAimTargetCameraTrackingScale:F2} " +
            $"verticalScale={ctx.Values.movingAimTargetVerticalScale:F2} " +
            $"verticalLimit={aimDebugVerticalOffsetLimit:F3} " +
            $"assistViewVelocity={aimDebugAssistViewVelocity} " +
            $"boneScale={ctx.Values.movingAimTargetBoneRadiusScale:F2}\n" +
            $"  enemy {enemy}\n" +
            $"  environment {environment}\n" +
            $"  shot muzzle={shot.Request.Origin} landing={gunShoot.LastLanding} direction={shotDirection}",
            ctx.Transform);
    }

    Vector3 ResolveCameraAngularVelocity(Vector3 currentForward, float deltaTime)
    {
        Vector3 angularVelocity = Vector3.zero;
        if (hasPreviousAimCameraForward && deltaTime > 1e-6f)
        {
            Vector3 axis = Vector3.Cross(previousAimCameraForward, currentForward);
            if (axis.sqrMagnitude > 1e-12f)
            {
                float angle = Vector3.Angle(previousAimCameraForward, currentForward) *
                              Mathf.Deg2Rad;
                angularVelocity = axis.normalized * (angle / deltaTime);
            }
        }

        previousAimCameraForward = currentForward;
        hasPreviousAimCameraForward = true;
        return angularVelocity;
    }

    static Vector3 ProjectOntoViewPlane(Vector3 vector, Vector3 viewForward)
        => vector - viewForward * Vector3.Dot(vector, viewForward);

    static float ResolveAssistSpeedWeight(float speed, float minSpeed, float fullSpeed)
    {
        float min = Mathf.Max(0f, minSpeed);
        if (speed <= min) return 0f;

        float full = Mathf.Max(min + 1e-4f, fullSpeed);
        return Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((speed - min) / (full - min)));
    }

    static float EstimateProjectileFlightTime(Transform muzzle, Vector3 hitPoint, BulletData data)
    {
        if (muzzle == null || data == null || data.bulletInitialSpeed <= 1e-4f) return 0f;
        return Vector3.Distance(muzzle.position, hitPoint) / data.bulletInitialSpeed;
    }

    /// <summary>把约束的第一个源对象（目标）移动到指定位置；约束/源为空时静默跳过。</summary>
    static void SetAimTargetPosition(MultiAimConstraint constraint, Vector3 position)
    {
        if (constraint == null) return;
        var sources = constraint.data.sourceObjects;   // 只读引用，不改数组
        if (sources.Count == 0) return;
        Transform target = sources[0].transform;
        if (target != null) target.position = position;
    }
    #endregion

    #region 程序化 IK 接管（枪根切父/过渡、双手 ChainIK 推算、退出还原）
    /// <summary>
    /// 进入瞄准：① 实时捕获双手腕相对枪根的位姿；② 记录枪根原父级与 local TRS；
    /// ③ 把枪根设为轴点的子级（只改枪，不改轴点）；④ 启动过渡计时。
    /// </summary>
    void BeginAimRig(PlayerContext ctx)
    {
        // 重新进入瞄准：上一次退出的瞄准位快照作废——本状态进入后每帧重写 ChainIK target（活瞄准端点）
        ctx.ClearAimExitBlend();

        rigRoot = AimWeaponRoot(ctx);
        rigPivot = AimPivot(ctx);
        rigOffset = AimAxisOffset(ctx);
        // 本武器的射击组件与枪根同源（武器实体上挂 Shoot 子类）：随枪根一起解析，退出时一并清空
        rigShoot = rigRoot != null ? rigRoot.GetComponentInChildren<Shoot>(true) : null;
        rigHeld = false;
        rigSavedParent = null;
        rigTransitionRemaining = 0f;
        rightWristCaptured = false;
        leftWristCaptured = false;

        // 未装配（缺枪根/轴点）→ 跳过枪根接管：只剩头/胸引导与 GunAimPoint 记录（无枪身可转）
        if (rigRoot == null || rigPivot == null) return;
        if (rigPivot.IsChildOf(rigRoot))
        {
            // 轴点在枪内时无法把枪设为它的子级（会成环）；轴点应是枪外的独立节点
            if (ctx.LogEnabled) Debug.LogWarning("[AimIK] 轴点（aimAxisPoint）是枪的子物体，无法把枪设为它的子级（会成环），已退回旧行为。请把轴点放到枪外（例如角色挂点下的独立空物体）。");
            return;
        }

        // 进入瞬间双手仍握在枪上：以当前实时相对位姿为常量基准
        CaptureHandOffsets(ctx);

        // 记录"回到原父级"的基准 local TRS（退出时原样恢复，动画才能无缝接管）
        rigSavedParent = ctx.RightHandWrist != null ? ctx.RightHandWrist : rigRoot.parent;
        rigSavedLocalPosition = rigRoot.localPosition;
        rigSavedLocalRotation = rigRoot.localRotation;
        rigSavedLocalScale = rigRoot.localScale;

        // 枪根设为轴点子级（世界位姿不跳）；轴点旋转由脚本覆盖时枪自动跟随
        rigRoot.SetParent(rigPivot, true);
        rigStartLocalPosition = rigRoot.localPosition;
        rigStartLocalRotation = rigRoot.localRotation;

        rigTransitionDuration = Mathf.Max(MinRigTransitionDuration, ctx.Values.aimRigTransitionTime);
        rigTransitionRemaining = rigTransitionDuration;
        rigHeld = true;

        // 轴点旋转推进的确定性起点 = 进入瞬间轴点当前世界旋转（RotateTowards 限速插值从此开始）
        rigAxisRotation = rigPivot.rotation;

        // 手-枪锁定：进入瞬间值先贴枪；等 aimHandCaptureTime（动画 crossfade 完成后）
        // 一次性重捕获稳态握位并平滑过渡（见 UpdateHandTargets 注释）
        rigHandLocked = false;
        rigRelockRemaining = Mathf.Max(0f, ctx.Values.aimHandCaptureTime);
        rigRelockBlendRemaining = 0f;

        // 激活轴点旋转程序化覆盖（PlayerControllerScript.LateUpdate 据此接管轴点 worldRotation）
        ctx.AimRigActive = true;
    }

    /// <summary>进入瞬间把左右手 ChainIK 的 tip（腕骨）位姿换算进枪根 local 空间保存。</summary>
    void CaptureHandOffsets(PlayerContext ctx)
    {
        if (ctx.RightArmChainConstraint != null)
        {
            Transform tip = ctx.RightArmChainConstraint.data.tip;
            if (tip != null)
            {
                rightWristLocalPos = rigRoot.InverseTransformPoint(tip.position);
                rightWristLocalRot = Quaternion.Inverse(rigRoot.rotation) * tip.rotation;
                rightWristCaptured = true;
            }
        }
        if (ctx.LeftArmChainConstraint != null)
        {
            Transform tip = ctx.LeftArmChainConstraint.data.tip;
            if (tip != null)
            {
                leftWristLocalPos = rigRoot.InverseTransformPoint(tip.position);
                leftWristLocalRot = Quaternion.Inverse(rigRoot.rotation) * tip.rotation;
                leftWristCaptured = true;
            }
        }
    }

    /// <summary>
    /// 过渡期：枪根 local 从切父起点平滑过渡到（aimAxisOffset, AimLocalRotation）。
    /// 过渡结束后每帧持续写入 localPosition = aimAxisOffset、localRotation = AimLocalRotation，
    /// 使 Inspector 调整 offset 立即生效；轴点本身始终不被写入。
    /// </summary>
    void TickAimRigTransition(PlayerContext ctx)
    {
        if (!rigHeld || rigRoot == null) return;

        Quaternion targetLocalRotation = AimLocalRotation(ctx);
        Vector3 baseLocalPosition;
        Quaternion baseLocalRotation;

        if (rigTransitionRemaining > 0f)
        {
            rigTransitionRemaining = Mathf.Max(0f, rigTransitionRemaining - Time.deltaTime);
            float t = Mathf.Clamp01(1f - rigTransitionRemaining / rigTransitionDuration);
            float smooth = t * t * (3f - 2f * t);
            baseLocalPosition = Vector3.Lerp(rigStartLocalPosition, rigOffset, smooth);
            baseLocalRotation = Quaternion.Slerp(rigStartLocalRotation, targetLocalRotation, smooth);
            if (rigTransitionRemaining <= 0f)
            {
                baseLocalPosition = rigOffset;
                baseLocalRotation = targetLocalRotation;
            }
        }
        else
        {
            // 稳定期：持续应用 offset（轴点坐标系下的 local），改 aimAxisOffset 即时生效
            baseLocalPosition = rigOffset;
            baseLocalRotation = targetLocalRotation;
        }

        // 射击 offset（表现）叠加在基准之上：基准的唯一写入者仍是本状态类，Shoot 只给数值（ShootDesign.md §7.3）；
        // 位移写在枪根局部空间（枪管轴 = 枪根局部 Z），换算进父级空间时用基准旋转。
        Vector3 shakePosition = rigShoot != null ? rigShoot.ShakeLocalPosition : Vector3.zero;
        Vector3 shakeEuler = rigShoot != null ? rigShoot.ShakeLocalEuler : Vector3.zero;
        rigRoot.localPosition = baseLocalPosition + baseLocalRotation * shakePosition;
        rigRoot.localRotation = baseLocalRotation * Quaternion.Euler(shakeEuler);
    }

    /// <summary>
    /// 枪口身前 aim 目标：角色身前远点，方向 = 角色 yaw（水平 forward）+ 相机 pitch。
    /// 水平原点取轴点；角色仍在转身对齐相机 yaw 期间枪口不追相机 yaw，但俯仰直接取相机，
    /// 使过渡结束切到视线远点时俯仰连续（偏航残余由转身插值吸收）。
    /// </summary>
    Vector3 AimFrontTarget(PlayerContext ctx)
    {
        Vector3 origin = rigPivot != null
            ? rigPivot.position
            : ctx.Transform.position + Vector3.up * FallbackAxisHeight;

        // 默认 = 角色正前方（无相机时回退）
        Vector3 dir = ctx.Transform.forward;
        Camera cam = ctx.MainCamera;
        if (cam != null)
        {
            Vector3 camF = cam.transform.forward;
            float camHoriz = Mathf.Sqrt(camF.x * camF.x + camF.z * camF.z);
            if (camHoriz > MinCameraHorizLen)
            {
                // 水平分量保留角色 yaw（dir），竖直分量取相机俯仰（camF.y，上正下负）
                dir = new Vector3(dir.x * camHoriz, camF.y, dir.z * camHoriz);
                if (dir.sqrMagnitude > MinAimDirSqr) dir.Normalize();
            }
        }
        return origin + dir * ctx.Values.aimRayDistance;
    }

    /// <summary>
    /// 轴点旋转的确定性推进（状态 Tick 内执行，LateUpdate 只做应用）：
    /// RotateTowards 以 aimAxisMaxRotSpeed 限速把 rigAxisRotation 插向"本帧枪口瞄准方向"，
    /// 结果写入 ctx.AxisPointRotation——该值同时被 LateUpdate（设置轴点 worldRotation）与
    /// UpdateHandTargets（推算双手 target）使用，保证手/枪同帧同旋转。
    /// 轴向语义：沿用原枪口约定（aimAxis=Z_NEG）——aimAxisNegZ=true 时让轴点 -Z 指向瞄准点。
    /// </summary>
    void TickAxisRotation(PlayerContext ctx)
    {
        if (!rigHeld || rigPivot == null) return;

        Vector3 dir = ctx.GunAimPoint - rigPivot.position;
        if (dir.sqrMagnitude < MinAimDirSqr) return;

        Quaternion target = ctx.Values.aimAxisNegZ
            ? Quaternion.LookRotation(-dir, Vector3.up)
            : Quaternion.LookRotation(dir, Vector3.up);
        rigAxisRotation = Quaternion.RotateTowards(rigAxisRotation, target,
            ctx.Values.aimAxisMaxRotSpeed * Time.deltaTime);
        ctx.AxisPointRotation = rigAxisRotation;
    }

    /// <summary>
    /// 双手 ChainIK target 推算：用进入瞬间捕获的"腕-枪"常量位姿 × 本帧枪根应处位姿
    /// （轴点位置 + rigAxisRotation × 枪根 local，与 LateUpdate 写入轴点的旋转同值），
    /// 得到本帧手腕应在的世界位姿并写入 target。只写 target.transform，不改约束装配。
    /// 注意：正常↔瞄准的动画 crossfade 期间 TwoBoneIK 与 ChainIK 权重同时 > 0，
    /// 双手 TwoBoneIK target 的对齐由 PlayerControllerScript.UpdateAimHandIkBlendTargets
    /// 在本状态之后统一处理（把两 target 写到同一插值位姿，消除争抢扭转），本方法不重复写。
    /// </summary>
    void UpdateHandTargets(PlayerContext ctx)
    {
        if (!rigHeld || rigRoot == null || rigPivot == null) return;

        // 重捕获时机：crossfade 完成后一次性重捕获稳态握位（期间手保持贴枪，见字段注释），
        // 随后在 aimHandRelockBlendTime 内从旧握位平滑过渡到稳态握位
        if (!rigHandLocked)
        {
            rigRelockRemaining -= Time.deltaTime;
            if (rigRelockRemaining <= 0f)
            {
                rightWristPrevPos = rightWristLocalPos;
                rightWristPrevRot = rightWristLocalRot;
                leftWristPrevPos = leftWristLocalPos;
                leftWristPrevRot = leftWristLocalRot;
                CaptureHandOffsets(ctx);
                rigHandLocked = true;
                rigRelockBlendDuration = Mathf.Max(MinRigTransitionDuration, ctx.Values.aimHandRelockBlendTime);
                rigRelockBlendRemaining = rigRelockBlendDuration;
            }
        }

        // 平滑过渡（旧握位 → 稳态握位）；无过渡时直接用当前捕获值
        Vector3 rPos = rightWristLocalPos;
        Quaternion rRot = rightWristLocalRot;
        Vector3 lPos = leftWristLocalPos;
        Quaternion lRot = leftWristLocalRot;
        if (rigRelockBlendRemaining > 0f)
        {
            rigRelockBlendRemaining = Mathf.Max(0f, rigRelockBlendRemaining - Time.deltaTime);
            float t = 1f - rigRelockBlendRemaining / rigRelockBlendDuration;
            float s = t * t * (3f - 2f * t);
            rPos = Vector3.Lerp(rightWristPrevPos, rightWristLocalPos, s);
            rRot = Quaternion.Slerp(rightWristPrevRot, rightWristLocalRot, s);
            lPos = Vector3.Lerp(leftWristPrevPos, leftWristLocalPos, s);
            lRot = Quaternion.Slerp(leftWristPrevRot, leftWristLocalRot, s);
        }

        // 枪根本帧应处位姿（确定性：旋转 = rigAxisRotation，与轴点即将写入的 worldRotation 一致）
        Vector3 gunPos = rigPivot.position + rigAxisRotation * rigRoot.localPosition;
        Quaternion gunRot = rigAxisRotation * rigRoot.localRotation;
        if (rightWristCaptured)
        {
            WriteChainTarget(ctx.RightArmChainConstraint,
                gunPos + gunRot * rPos, gunRot * rRot);
        }
        if (leftWristCaptured)
        {
            WriteChainTarget(ctx.LeftArmChainConstraint,
                gunPos + gunRot * lPos, gunRot * lRot);
        }
    }

    /// <summary>把推算出的手腕世界位姿写入 ChainIK 的 target。</summary>
    static void WriteChainTarget(ChainIKConstraint chain, Vector3 position, Quaternion rotation)
    {
        if (chain == null) return;
        Transform target = chain.data.target;
        if (target == null) return;
        target.SetPositionAndRotation(position, rotation);
    }

    /// <summary>退出瞄准：枪设回进入前父级并恢复 local TRS；轴点全程不动。</summary>
    void RestoreAimRig(PlayerContext ctx)
    {
        if (!rigHeld)
        {
            rigRoot = null;
            rigPivot = null;
            return;
        }

        rigHeld = false;
        rigTransitionRemaining = 0f;
        if (rigRoot != null)
        {
            if (rigSavedParent != null)
            {
                rigRoot.SetParent(rigSavedParent, false);
            }
            else
            {
                rigRoot.SetParent(null, false);
            }
            rigRoot.localPosition = rigSavedLocalPosition;
            rigRoot.localRotation = rigSavedLocalRotation;
            rigRoot.localScale = rigSavedLocalScale;
        }
        rigSavedParent = null;
        rigRoot = null;
        rigPivot = null;
    }
    #endregion

    #region 转向与动画参数（OnAnimatorMove 由 GroundStateBase 统一实现）
    /// <summary>
    /// 瞄准转向：角色始终朝向相机水平前方（相机 forward 投影 XZ）。
    /// 与地面移动转向（RotateTowardMoveDirection）的差异：
    /// - 不随输入门控——无移动输入时也持续追踪（瞄准语义 = "相机即瞄准轴线"，角色必须朝向视线方向，
    ///   避免"站定不动时相机已转、角色朝向滞后"）；有输入时移动方向仍由 2D 混合树表现（横向 strafe）。
    /// 转向以 SmoothDampAngle 做 yaw 单轴阻尼追角：进入瞄准后的 aimAlignTime 内使用高响应平滑时间
    /// （aimAlignSmoothTime）快速到位，随后恢复常规 aimRotateSmoothTime——无瞬转、无恒速阶跃；
    /// aimRotateMaxSpeed 限速钳制防止大误差首帧跳变过陡。仅输出 yaw（Euler(0, yaw, 0)）。
    /// </summary>
    void RotateTowardCameraForward(PlayerContext ctx)
    {
        Vector3 camForward = CameraForward(ctx);   // 已投影 XZ 并归一化；缺主相机时回退世界 forward
        if (camForward.sqrMagnitude <= ctx.Values.minMoveSqrMagnitude) return;

        float targetYaw = Mathf.Atan2(camForward.x, camForward.z) * Mathf.Rad2Deg;

        // 两段式：进入对齐阶段用高响应平滑时间（快速平滑转身），计时结束后恢复常规跟随
        float activeSmoothTime = aimAlignTimer > 0f ? ctx.Values.aimAlignSmoothTime
                                                    : ctx.Values.aimRotateSmoothTime;
        aimYaw = Mathf.SmoothDampAngle(aimYaw, targetYaw, ref aimYawVelocity,
                                       activeSmoothTime, ctx.Values.aimRotateMaxSpeed);
        aimAlignTimer -= Time.deltaTime;

        ctx.Transform.rotation = Quaternion.Euler(0f, aimYaw, 0f);
    }

    void WriteAnimatorParams(PlayerContext ctx)
    {
        var anim = ctx.AnimParams;   // 值缓存写入器：同值跳过 SetFloat
        // 瞄准：水平面内前后/左右轴分别进 2D 混合树两个轴
        anim.SetFloat(PlayerControllerScript.AnimVerticalSpeed, aimVerticalSpeed);
        anim.SetFloat(PlayerControllerScript.AnimHorizontalSpeed, aimHorizontalSpeed);
        // 着地（非下落）时垂直方向速度为 0
        anim.SetFloat(PlayerControllerScript.AnimFallingSpeed, NoFallingSpeed);
    }
    #endregion
}
