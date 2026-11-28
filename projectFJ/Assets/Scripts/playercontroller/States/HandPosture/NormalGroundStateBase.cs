using UnityEngine;

/// <summary>
/// HandPosture 层 · 地面 × 手部 = Normal（默认手部）变体基类。
/// 收走 4 个 Normal×Ground 状态（Unarmed/Rifle/Pistol/Grenade）共有的：
/// - 落地过渡（landingFallBlend / landingBlendTimer / landingBlendActive）；
/// - 武器切换档位插值（weaponSwitchBlendTimer / Start*Tier / Active / AnimDriven：插值的是手持档位，逼近仍走常态加速度）；
/// - Enter 公共三段（落地交接捕获 → HandingChanged 消费并启动切枪插值 → 贴地压速）；
/// - Tick 骨架与转向/参数写入/手部 IK 写入辅助。
/// 差异缝：WriteHands（Unarmed 空实现；Rifle/Pistol/Grenade 在 Handing 层覆写，
/// 经本层 IK 写入辅助只提供锚点数据）。
/// 可调参数（速度档位/时长/阈值）见 PlayerMotionValuesSO；档位按 ctx.Handing 查询。
/// </summary>
public abstract class NormalGroundStateBase : GroundStateBase
{
    #region 状态内结构常量（语义见注释；可调参数见 PlayerMotionValuesSO）
    /// <summary>落地过渡计时归零值（计时结束判定）。</summary>
    static readonly float TimerExpired = 0f;
    /// <summary>无下落捕获时的 falling speed 分量（常态分量）。</summary>
    static readonly float NoLandingFallSpeed = 0f;
    /// <summary>武器切换档位过渡兜底时长下限（s）：防 weaponSwitchSpeedBlendTime = 0 时兜底计时除零。</summary>
    const float MinWeaponSwitchBlendTime = 0.001f;
    #endregion

    float landingFallBlend;     // 落地时捕获的垂直速度（原始 m/s，负值向下；落地过渡期保持）
    float landingBlendTimer;    // 落地过渡保持计时（与动画 body posture 过渡时长对齐）
    bool landingBlendActive;    // 落地过渡是否进行中（布尔语义，代替裸 "!= 0" 判断）
    float weaponSwitchBlendTimer;       // 武器切换档位插值兜底计时（查不到 Switching Weapon tag 时才用）
    float weaponSwitchStartWalkTier;    // 档位插值起点：旧手持的行走档（Enter 按 Motion.PreviousHanding 捕获）
    float weaponSwitchStartRunTier;     // 档位插值起点：旧手持的奔跑档（过渡中按 Shift 换档也不跳变）
    bool weaponSwitchBlendActive;       // 武器切换档位插值进行中
    bool weaponSwitchAnimDriven;        // 已检测到切换动画（此后进度与动画 normalizedTime 同步，直到动画退出）

    #region 状态生命周期与移动（Enter/Tick/旋转/速度/垂直交接）
    public override void Enter(PlayerContext ctx)
    {
        // 跨状态交接读取（设计文档 §5 约定：写入 = 状态类 Tick 末尾，读取 = 新状态 Enter）：
        // 滞空→落地：仅"仍在下降"段（低于落地判定阈值）才捕获，供落地过渡保持下落姿态。
        landingBlendActive = ctx.Motion.VerticalVelocity < ctx.Values.landingVerticalThreshold;
        landingFallBlend = landingBlendActive ? ctx.Motion.VerticalVelocity : NoLandingFallSpeed;
        landingBlendTimer = landingBlendActive ? ctx.Values.landingBlendTime : TimerExpired;

        // 武器切换（状态机 SwitchTo 时写入 HandingChanged 标记）：捕获【旧手持的走/跑档位】作为插值起点，
        // 启动"旧手持档位 → 新手持档位"的档位插值（进度与 Switching Weapon 动画 normalizedTime 同步，
        // 查不到该动画时用 weaponSwitchSpeedBlendTime 兜底计时；标记用后即毁）。
        // 捕的是【档位】而不是【当前速度】：速度一律由 Tick 的恒加速度逼近产生，切换期不再对速度限流
        // （否则"站立 + 拔枪 + 移动"会被切换动画进度拖住：0→档位要等动画播完）。
        // Enter 时 ctx.Handing 已是新手持，旧手持须从 Motion.PreviousHanding 取（SwitchTo 写入、用后不清）。
        if (ctx.Motion.HandingChanged)
        {
            ctx.Motion.HandingChanged = false;
            weaponSwitchBlendActive = true;
            weaponSwitchAnimDriven = false;
            weaponSwitchBlendTimer = ctx.Values.weaponSwitchSpeedBlendTime;
            weaponSwitchStartWalkTier = ctx.Values.GroundTierSpeed(false, ctx.Motion.PreviousHanding);
            weaponSwitchStartRunTier = ctx.Values.GroundTierSpeed(true, ctx.Motion.PreviousHanding);
        }
        else
        {
            weaponSwitchBlendActive = false;
        }

        // 着地：保持与地面接触的向下压速度
        var velocity = ctx.Motion.Velocity;
        velocity.y = ctx.Values.groundStickSpeed;
        ctx.Motion.Velocity = velocity;
    }

    public override void Tick(PlayerContext ctx)
    {
        float dt = Time.deltaTime;

        // 交互键（F）：**非瞄准 × 正常手部**这条链上处理（瞄准态不处理）。
        // 读的是本帧信号副本 `HadSignalThisFrame`：状态机的信号裁决在 Tick 之前会把 frameSignals 统一消费掉，
        // 所以这里必须读 Capture 时留的那份副本（与开火输入同一口径，ShootDesign.md §4）。
        HandleInteractInput(ctx);

        // 武器手部 IK 差异点（Unarmed 空实现；Rifle/Pistol/Grenade 在 Handing 层覆写）
        WriteHands(ctx);

        RotateTowardMoveDirection(ctx);

        // 水平速度：切换期只把【档位】从旧手持插值到新手持，逼近一律走常态恒加速度（moveAcceleration）——
        // 于是"0 → 档位"的逼近时间恒定（不被切换动画进度限流），"旧档位 → 新档位"仍随动画平滑不突兀。
        float targetSpeed;
        if (weaponSwitchBlendActive)
        {
            // 武器切换档位插值：进度优先与 Switching Weapon 动画同步（nt = 动画 normalizedTime），
            // 动画播完/退出即收尾（nt↗1 → 档位为新手持）；查不到该动画时用兜底计时。
            float nt;
            if (ctx.TryGetWeaponSwitchAnimProgress(out float animNt))
            {
                weaponSwitchAnimDriven = true;
                nt = animNt;
                if (nt >= 1f) weaponSwitchBlendActive = false;
            }
            else if (weaponSwitchAnimDriven)
            {
                weaponSwitchBlendActive = false;
                nt = 1f;
            }
            else
            {
                weaponSwitchBlendTimer -= dt;
                float blendTime = Mathf.Max(ctx.Values.weaponSwitchSpeedBlendTime, MinWeaponSwitchBlendTime);
                nt = 1f - Mathf.Clamp01(weaponSwitchBlendTimer / blendTime);
                if (weaponSwitchBlendTimer <= 0f) weaponSwitchBlendActive = false;
            }

            // 走/跑两条档位分别插值（过渡中按 Shift 换档也不跳变），再按输入模长缩放成目标速度
            nt = Mathf.Clamp01(nt);
            float walkTier = Mathf.Lerp(weaponSwitchStartWalkTier,
                                        ctx.Values.GroundTierSpeed(false, ctx.Handing), nt);
            float runTier = Mathf.Lerp(weaponSwitchStartRunTier,
                                       ctx.Values.GroundTierSpeed(true, ctx.Handing), nt);
            targetSpeed = (ctx.Input.Run ? runTier : walkTier) * ctx.Input.Move.magnitude;
        }
        else
        {
            targetSpeed = ctx.Values.GroundTargetSpeed(ctx.Input.Move.magnitude, ctx.Input.Run, ctx.Handing);
        }

        float speed = ctx.Values.MoveGroundSpeedTo(ctx.Motion.HorizontalSpeed, targetSpeed, dt);

        // 垂直：着地贴地 / 离地累积重力（走下边沿）
        float vertical = NextGroundVertical(ctx, ctx.Motion.VerticalVelocity, dt);

        // 写回共享运动槽（水平分量叠加移动方向——无输入沿用最后方向，速度标量插值衰减；
        // 滞空/落地等新状态 Enter 从此读取）
        Vector3 moveDir = MoveDirection(ctx);
        var velocity = ctx.Motion.Velocity;
        velocity.x = moveDir.x * speed;
        velocity.z = moveDir.z * speed;
        velocity.y = vertical;
        ctx.Motion.Velocity = velocity;

        // 离地且垂直速度越过死区 → 提议进滞空（转换条件由请求边裁决；切换后中止本帧写入）
        if (TryRequestAirborneExit(ctx, vertical)) return;

        WriteGroundAnimatorParams(ctx, speed);
    }

    /// <summary>
    /// 交互键处理（**临时直通版**）：把本帧的交互请求直接交给管理器，
    /// 由它裁决"第一个 Waiting 的是谁"并转发给元素（InteractableDesign.md §10）。
    ///
    /// 现在**没有"正在交互"状态**：只在按键这一帧发一次请求 + 打一条 DEBUG，
    /// 不做玩家动作、不占状态、不进走廊。将来接交互走廊时，这里换成"提议进入交互状态"。
    /// TODO(§16-⑨ 口径)：管理器不排序，所以"第一个"是存活集合的顺序、**不保证是最近的**；
    /// 要"最近"得另开一个查询（见 §10.1 与 §16-⑨）。
    /// </summary>
    static void HandleInteractInput(PlayerContext ctx)
    {
        if (!ctx.Input.HadSignalThisFrame(PlayerInputState.Signal.Interact)) return;

        if (ctx.Interactables == null)
        {
            if (ctx.LogEnabled) Debug.Log("[Interact] 按下交互键，但角色没有指派 InteractableManager（PlayerControllerScript.interactables）。",
                      ctx.Transform);
            return;
        }

        int visible = ctx.Interactables.Count;

        // 目标就是视图第一个：**打名字**，否则"交互到的是谁"从日志里看不出来
        IInteractable target = visible > 0 ? ctx.Interactables.Items[0] : null;
        string targetName = target != null && target.CachedTransform != null ? target.CachedTransform.name : "(无)";

        bool dispatched = ctx.Interactables.TryRequestFirstInteraction(out InteractRequestResult result);

        // 派发已经完成，下面只是诊断输出：关掉开关时不拼字符串、不打日志
        if (!ctx.Values.interactDebugLog) return;

        // 结果细化到"卡在哪一步"：`Refused` 与 `NotWaiting` 都是"有目标但没成"，混淆会误判成接线坏了。
        string hint = result switch
        {
            InteractRequestResult.Refused => "（元素不接受：基类 RequestInteract 目前是空壳、恒 false）",
            InteractRequestResult.NotWaiting => "（目标已不在 Waiting：同帧被改过或已结算）",
            InteractRequestResult.NoTarget => "（视图为空：没有目标，或目标还没攒够 N 帧）",
            InteractRequestResult.NoSubject => "（聚合器没指派交互主体）",
            InteractRequestResult.NotMine => "（视图里的目标不属于任何已登记的管理器）",
            _ => string.Empty,
        };

        if (ctx.LogEnabled) Debug.Log($"[Interact] 按下交互键：视图 {visible} 项，目标「{targetName}」→ {result}{hint}", ctx.Transform);
    }

    /// <summary>
    /// 武器手部 IK 差异缝（本类每帧 Tick 在转向/速度前调用）：
    /// 默认空实现 = 空手不写 IK；Rifle/Pistol/Grenade 叶子覆写，经本类 IK 写入辅助提供锚点数据。
    /// </summary>
    protected virtual void WriteHands(PlayerContext ctx) { }
    #endregion

    #region 转向与速度辅助
    void RotateTowardMoveDirection(PlayerContext ctx)
    {
        // 无输入不改变朝向
        if (ctx.Input.Move.sqrMagnitude <= ctx.Values.minMoveSqrMagnitude) return;

        Vector3 moveDir = CameraSpaceMoveDir(ctx);
        if (moveDir.sqrMagnitude <= ctx.Values.minMoveSqrMagnitude) return;

        Quaternion target = Quaternion.LookRotation(moveDir, Vector3.up);
        ctx.Transform.rotation = Quaternion.RotateTowards(ctx.Transform.rotation, target,
                                                          ctx.Values.rotateSpeed * Time.deltaTime);
    }

    void WriteGroundAnimatorParams(PlayerContext ctx, float horizontalSpeed)
    {
        // 落地过渡：保持捕获的下落速度（动画下落姿态参数）；计时结束释放
        if (landingBlendActive)
        {
            landingBlendTimer -= Time.deltaTime;
            if (landingBlendTimer <= TimerExpired)
            {
                landingFallBlend = NoLandingFallSpeed;
                landingBlendTimer = TimerExpired;
                landingBlendActive = false;
            }
        }

        // 非瞄准三参数：全速进前后轴（vertical speed）、左右轴固定为 0；
        // falling speed：着地为 0，落地过渡期保持捕获值
        WriteNonAimSpeedParams(ctx, horizontalSpeed, landingBlendActive ? landingFallBlend : NoLandingFallSpeed);
    }
    #endregion

    #region 手部 IK 写入辅助（Handing 层只提供锚点数据与告警标志）
    /// <summary>
    /// 右手 TwoBoneIK 标定位写入（Chest 子物体 local）：脚本是唯一权威写入者。
    /// 只写 target local TRS；缺装配只告警一次（warnOnce 由调用方持有）。
    /// debugTag 用于区分武器日志前缀（如 [RightHandIK][Pistol]），逐帧日志由 rightHandIkFrameDebugLog 开关门控。
    /// </summary>
    protected void WriteRightHandCalibratedPose(PlayerContext ctx,
                                                Vector3 anchorLocalPosition, Vector3 anchorLocalEuler,
                                                string debugTag, ref bool warnOnce)
    {
        Transform target = ctx.RightHandConstraint != null ? ctx.RightHandConstraint.data.target : null;
        if (target == null)
        {
            if (!warnOnce)
            {
                warnOnce = true;
                if (ctx.LogEnabled) Debug.LogWarning(
                    "[RightHandIK] 同步无效：右手 TwoBoneIK 约束 data.target 未装配",
                    ctx.Transform);
            }
            return;
        }

        target.localPosition = anchorLocalPosition;
        target.localRotation = Quaternion.Euler(anchorLocalEuler);

        // 逐帧调试日志（rightHandIkFrameDebugLog）：打印「脚本写入后」的值，与帧末日志对比定位覆盖来源
        if (ctx.Values.rightHandIkFrameDebugLog)
        {
            if (ctx.LogEnabled) Debug.Log($"{debugTag} Write  f{Time.frameCount} {target.name} " +
                      $"localPos={target.localPosition:F3} localRot={target.localRotation.eulerAngles:F1} " +
                      $"| calibrated={anchorLocalPosition:F3}&{anchorLocalEuler:F1}");
        }
    }

    /// <summary>
    /// 左手 TwoBoneIK 贴握写入：目标 = 武器根当前位姿 × 锚点值（武器子物体 local）。
    /// 若 target 仍装配在武器层级内（武器子物体自动跟随）则不写入；
    /// 缺武器根/约束 target 只告警一次（warnOnce 由调用方持有）。
    /// </summary>
    protected void WriteLeftHandGripPose(PlayerContext ctx, Transform weaponRoot,
                                         Vector3 anchorLocalPosition, Vector3 anchorLocalEuler,
                                         string weaponFieldName, ref bool warnOnce)
    {
        Transform target = ctx.LeftHandConstraint != null ? ctx.LeftHandConstraint.data.target : null;
        if (weaponRoot == null || target == null)
        {
            if (!warnOnce)
            {
                warnOnce = true;
                if (ctx.LogEnabled) Debug.LogWarning(
                    $"[LeftHandIK] 同步无效：{weaponFieldName}Root=" +
                    $"{(weaponRoot != null ? weaponRoot.name : $"null（PlayerControllerScript.{weaponFieldName} 未指派）")}，" +
                    $"leftHandTarget={(target != null ? target.name : "null（左手 TwoBoneIK 约束 data.target 未装配）")}",
                    ctx.Transform);
            }
            return;
        }

        // 只写 target 的 transform；参考引用（约束装配）不变
        if (target.IsChildOf(weaponRoot)) return;   // 武器子物体：自动跟随，无需写入

        target.SetPositionAndRotation(
            weaponRoot.TransformPoint(anchorLocalPosition),
            weaponRoot.rotation * Quaternion.Euler(anchorLocalEuler));
    }
    #endregion
}
