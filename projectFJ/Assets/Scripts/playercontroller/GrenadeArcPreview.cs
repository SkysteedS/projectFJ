using UnityEngine;

/// <summary>
/// 手雷弧线预览（独立工具类，供 Grenade_Aiming_Ground_State 组合调用）：
/// 职责：接管"手雷瞄准期间的抛物线弧线预览"这一整套逻辑——
/// - 渲染器（LineRenderer）引用的查找与初始参数（世界空间采样、折角/端帽圆滑）；
/// - 落点探测：沿弹道**逐段线扫**（与手雷真飞出去"撞到谁算谁"同口径）+ 段内二分逼出首个接触时刻
///   （TryFindArcLanding）——地面 / 箱顶 / 墙 一体对待，不会把落点算到物体内部；
/// - 落点兜底：探测不到时**继续沿弹道往下画**，直到比起点低出 grenadeArcFallbackDropDistance（可调）；
/// - 曲线形状：**单条二次贝塞尔**，只由"起点（aim 手雷）+ 落点 + 起始俯仰角"决定，无顶点/高度约束
///   （BuildCurve：控制柄 = 水平弦长 ÷ (2·cos 起始俯仰)，见方法注释）；
/// - 末端标识：**用同一个 LineRenderer** 在落点画一个贴在命中面上的小圆环（AppendEndRing）——
///   不新增任何物体/材质，也不会碰到手雷的层级（2026-09-16：之前的独立球体方案已删除）；
/// - 显示节奏：进瞄准过渡期与短暂延迟内不显示，之后按 grenadeArcSampleCount 重采样写入；
/// - 淡入：只缩 alpha 通道、不动用户配色（渐变键数组在 Enter 一次性缓存，避免淡入期帧级托管分配）。
///
/// 与状态类的关系：Grenade_Aiming_Ground_State 只负责"何时调用"——
/// 状态 Enter 时调 Enter(ctx)、每帧 Tick 调 Tick(ctx, rigHeld, rigTransitioning)、退出时调 Exit()；
/// 本类只经 PlayerContext 读取组件与数值（ctx.GrenadeRoot / ctx.GrenadeAxisPoint /
/// ctx.AxisPointRotation / ctx.Values / ctx.MainCamera 与 ctx.LastAimPoint），
/// 不依赖状态类内部字段，也不参与状态切换裁决。
/// 数值参数见 PlayerMotionValuesSO（grenadeArc* 区）；初速读取手雷上 Shoot.bulletData。
/// </summary>
public class GrenadeArcPreview
{
    /// <summary>
    /// 调试用的代码版本标记：出现在每条调试日志里，用来确认 Unity 跑的是哪一版代码
    /// （外部改文件后如果没触发重编译，日志里就看不到当前标记 —— 先解决刷新问题）。
    /// </summary>
    public const string DebugTag = "arccurve5";

    #region 结构常量（语义见注释；可调参数见 PlayerMotionValuesSO）
    /// <summary>弧线折角圆滑顶点数（LineRenderer.numCornerVertices）。</summary>
    static readonly int ArcCornerVertices = 4;
    /// <summary>弧线端点圆帽顶点数（LineRenderer.numCapVertices）。</summary>
    static readonly int ArcCapVertices = 4;
    /// <summary>弧线显示采样点数下限（防 positionCount < 2）。</summary>
    static readonly int MinArcSampleCount = 2;
    /// <summary>落点粗采样步长（s）：先稀疏探测"接近地面"区间，再在区间内二分精化，减少每帧垂直射线数。</summary>
    static readonly float ArcCoarseStep = 0.1f;
    /// <summary>探测最大步数下限（防 Inspector 误配 0/负值）。</summary>
    static readonly int MinDetectSteps = 1;
    /// <summary>落点圆环的采样段数（首尾重合，画成闭合环）。</summary>
    const int ArcEndRingSegments = 18;
    /// <summary>显示采样点数上限（防 Inspector 误填超大值撑爆缓存）。</summary>
    static readonly int ArcDisplayMaxSamples = 256;
    /// <summary>时值下限（s）：防淡入时长 / 二分区间为 0 或负值导致除零、瞬间完成。</summary>
    static readonly float MinDuration = 0.001f;
    /// <summary>过零点二分迭代次数：把"粗采样一步"细分到 2^-N，8 次即 0.1s/256 ≈ 0.4ms。</summary>
    const int CrossingIterations = 8;
    /// <summary>初速方向平方长度下限：低于该值视为方向无效（旋转异常时的防御）。</summary>
    static readonly float MinAimDirSqr = 1e-6f;
    /// <summary>起点→落点水平弦长下限（m）：低于该值时按该值取控制柄长度，防形状塌陷/除零。</summary>
    const float MinChord = 0.05f;
    /// <summary>起始俯仰角余弦的下限：视角接近垂直时水平速度趋近 0、控制柄发散（θ 超出 ±84° 按边界处理）。</summary>
    const float MinCosPitch = 0.1f;
    /// <summary>控制柄长度下限（m）：防零长控制柄把曲线退化成直线。</summary>
    const float MinHandle = 0.01f;
    /// <summary>末端圆环半径下限（m）：防 Inspector 误配 0 / 负值导致圆环退化成一点。</summary>
    const float MinRingRadius = 0.01f;
    #endregion

    #region 弧线预览状态（渲染器引用与采样/淡入缓存）
    LineRenderer arcRenderer;           // 弧线预览渲染器（手雷根子物体，场景装配；Enter 时查找）
    Vector3[] arcSamplePoints = new Vector3[ArcDisplayMaxSamples];   // 显示采样缓存（防每帧 GC）
    Vector3 curveControl;               // 本帧曲线控制点（仅调试打印读；形状算法见 BuildCurve）
    Transform hipsBone;                 // 角色 Hips 骨骼：出手点（数据表 Hips 局部坐标）的锚点
    bool arcDumped;                     // 本次瞄准是否已打印过关键点（调试；Enter 时复位）
    Shoot shoot;                        // 投掷初速数据源（手雷上的 Shoot；bulletData.bulletInitialSpeed）
    bool bulletDataWarned;              // 初速数据缺失时只告警一次
    float arcShowTimer;                 // 显示延迟计时（进入瞄准后开始倒计时）
    float arcFadeAlpha;                 // 当前弧线 alpha（淡入推进 0..1）
    Gradient arcBaseGradient;           // 进入时缓存的用户配色（淡入只缩 alpha，不动色相）

    // 预测落点（静态）：投掷走廊在出手帧读它，和"用实际出手位置算出来的落点"对比 —— 量化出手点估计误差
    /// <summary>最近一次瞄准算出来的预测落点。</summary>
    public static Vector3 LastPredictedLanding { get; private set; }

    /// <summary>是否有可用的预测落点（当帧探测到地形才成立）。</summary>
    public static bool HasLastPredictedLanding { get; private set; }

    /// <summary>该预测落点是否来自地形命中（false = 探测未命中、用的解析兜底落点）。</summary>
    public static bool LastPredictedFromTerrain { get; private set; }

    /// <summary>该预测对应的出手方向俯仰角（度）。</summary>
    public static float LastPredictedPitchDeg { get; private set; }
    Gradient arcFadeGradient = new Gradient();          // 复用的输出渐变（避免每帧新建 Gradient）
    GradientColorKey[] baseColorKeys;   // 用户配色键快照（Enter 一次性缓存）
    GradientAlphaKey[] baseAlphaKeys;   // 用户透明度键快照（Enter 一次性缓存）
    GradientAlphaKey[] fadeAlphaKeys;   // 淡入用可变副本：每帧原地缩放 alpha 后 SetKeys
    #endregion

    #region 生命周期（Enter/Tick/Exit：由 Grenade_Aiming_Ground_State 按状态生命周期调用）
    /// <summary>
    /// 进入瞄准：查找弧线渲染器与投掷初速数据源，准备世界空间采样与淡入状态。
    /// 只做一次性准备；未装配 LineRenderer（手雷根无子物体渲染器）时静默跳过（弧线不显示）。
    /// </summary>
    public void Enter(PlayerContext ctx)
    {
        arcRenderer = ctx.GrenadeRoot != null ? ctx.GrenadeRoot.GetComponentInChildren<LineRenderer>(true) : null;
        // 投掷初速数据源：手雷上的 Shoot（不把初速放进运动数值资产）
        shoot = ctx.GrenadeRoot != null ? ctx.GrenadeRoot.GetComponentInChildren<Shoot>(true) : null;
        hipsBone = GrenadeThrowPath.ResolveHips(ctx);
        arcDumped = false;
        if (arcRenderer == null) return;

        arcRenderer.useWorldSpace = true;
        arcRenderer.numCornerVertices = ArcCornerVertices;   // 折角圆滑（部分版本不在 Inspector 暴露，脚本统一设置）
        arcRenderer.numCapVertices = ArcCapVertices;         // 端点圆帽
        arcRenderer.positionCount = 0;
        arcRenderer.enabled = false;   // 过渡/延迟期间先不显示

        // 用户配色快照 + 键数组一次性缓存：colorKeys/alphaKeys 每次访问都返回新托管数组，
        // 淡入期每帧经 ApplyFadeAlpha 重写渐变，若逐帧重取会制造帧级 GC（见 ApplyFadeAlpha）。
        arcBaseGradient = arcRenderer.colorGradient;
        baseColorKeys = arcBaseGradient.colorKeys;
        baseAlphaKeys = arcBaseGradient.alphaKeys;
        fadeAlphaKeys = new GradientAlphaKey[baseAlphaKeys.Length];
        for (int i = 0; i < baseAlphaKeys.Length; ++i)
        {
            fadeAlphaKeys[i] = baseAlphaKeys[i];
        }

        arcShowTimer = ctx.Values.grenadeArcShowDelay;
        arcFadeAlpha = 0f;
    }

    /// <summary>
    /// 每帧更新（在 Grenade_Aiming_Ground_State.Tick 中、瞄准方向/轴点旋转确定后调用）：
    /// 落点扫掠（沿弹道线段 Linecast + 段内二分）→ 单条贝塞尔曲线（起点/落点/起始俯仰）→ 末点圆环
    /// → 写入弧线预览；显示节奏（手雷根过渡期/延迟）与淡入在此统一管理。
    /// </summary>
    /// <param name="ctx">状态上下文（经 ctx.GrenadeAxisPoint / ctx.AxisPointRotation 取本帧确定性旋转）</param>
    /// <param name="aimRigHeld">瞄准 IK 接管是否生效（手雷根已挂到轴点下；false = 装配缺失，不绘制）</param>
    /// <param name="aimRigTransitioning">手雷根进瞄准过渡是否进行中（true = 暂不显示弧线）</param>
    public void Tick(PlayerContext ctx, bool aimRigHeld, bool aimRigTransitioning)
    {
        if (arcRenderer == null || !aimRigHeld) return;
        Transform pivot = ctx.GrenadeAxisPoint;
        if (pivot == null) return;

        // 显示节奏：手雷根过渡期与短暂延迟内不绘制（避免手臂尚未到位时弧线乱摆/突兀出现）
        if (aimRigTransitioning)
        {
            arcRenderer.enabled = false;
            return;
        }
        if (arcShowTimer > 0f)
        {
            arcShowTimer -= Time.deltaTime;
            arcRenderer.enabled = false;
            return;
        }

        // 起点（绘制曲线的起点）= 手雷此刻的位置 = 轴点当前位姿 + 本帧确定性旋转 × local offset
        Vector3 aimOrigin = pivot.position + ctx.AxisPointRotation * ctx.GrenadeAxisOffset;

        // 本帧瞄准轴（俯仰角与水平朝向的来源）：轴点瞄准轴（aimAxisNegZ=true → 轴点 -Z 指向瞄准点）
        Vector3 aimAxis = ctx.Values.aimAxisNegZ
            ? -(ctx.AxisPointRotation * Vector3.forward)
            : ctx.AxisPointRotation * Vector3.forward;

        // **弹道起点 = 出手点**（Hips 局部基准值 + 按当前俯仰角绕角色右轴旋转）：落点从它起算；
        // 绘制曲线只吃"起点（手雷）/ 落点 / 起始俯仰"三个量，出手点位置不参与形状。取不到时退回手雷当前位置。
        Vector3 origin = aimOrigin;
        if (!GrenadeThrowPath.TryGetReleaseWorldPoint(hipsBone, aimAxis, out origin)) origin = aimOrigin;

        // 初速方向：**统一取视线远点**（口径见 GrenadeThrowPath.TryGetThrowAimPoint / ResolveThrowDirection）——
        // 不再用 ctx.LastAimPoint（命中时它是准星命中点）：那个点在射线离开表面那一瞬会从近处跳成 100m 远点，
        // 出手点又与相机有 0.3~0.5m 视差 ⇒ 方向瞬移几度、落点甩到视线里别的物体上（沿斜面往右划时最明显）。
        Vector3 aimPoint = ctx.LastAimPoint;
        GrenadeThrowPath.TryGetThrowAimPoint(ctx, out aimPoint);   // 拿不到时退回 LastAimPoint（同旧行为）
        Vector3 dir = aimPoint - origin;
        if (dir.sqrMagnitude < MinAimDirSqr)
        {
            dir = aimAxis;
        }
        float speed = 0f;
        if (shoot != null && shoot.bulletData != null)
        {
            speed = shoot.bulletData.bulletInitialSpeed;
        }
        // 弹道重力幅度：**以手雷自己的 BulletData.gravity 为准**（GrenadeData = (0,-15,0)）——
        // 落点预测与投掷物飞行读同一份资产；PlayerMotionValuesSO.gravity 是角色垂直运动的口径，不参与
        float g = GrenadeThrowPath.ResolveThrowGravityMagnitude(
            shoot != null ? shoot.bulletData : null, ctx.Values);
        if (speed <= 0f && !bulletDataWarned)
        {
            bulletDataWarned = true;
            if (ctx.LogEnabled) Debug.LogWarning(
                "[GrenadeArc] 未取得投掷初速：请在手雷上挂 Shoot 并指派 bulletData（bulletInitialSpeed > 0）",
                ctx.Transform);
        }
        if (speed <= 0f || dir.sqrMagnitude < MinAimDirSqr)
        {
            arcRenderer.positionCount = 0;
            arcRenderer.enabled = false;
            return;
        }
        dir.Normalize();

        // 1) 落点探测：沿弹道逐段线扫（命中即落点；命中面法线用于末端圆环贴面），见 TryFindArcLanding
        bool landed = false;
        Vector3 landPoint = default;
        Vector3 landNormal = Vector3.up;
        float endTime = ArcCoarseStep * Mathf.Max(MinDetectSteps, ctx.Values.grenadeArcDetectMaxSteps);
        if (TryFindArcLanding(ctx, origin, dir, speed, g, out float landTime, out landPoint, out landNormal))
        {
            landed = true;
            endTime = landTime;
        }
        else
        {
            // 兜底：**没探到落点也要继续画**，沿弹道一路往下，直到比曲线起点低出
            // grenadeArcFallbackDropDistance（可调）为止。
            // 为什么不再用"起点正下方那层地面高度"（旧实现）：那是玩家脚下这一层（平台 / 坡顶），
            // 崖边往外投时弧线会在半空中突然断掉 —— 观感就是"到某个高度之后就不画了"。
            float drop = Mathf.Max(MinDuration, ctx.Values.grenadeArcFallbackDropDistance);
            float dropTargetY = aimOrigin.y - drop;
            float deltaY = origin.y - dropTargetY;            // 出手点相对"限制高度"的高度差
            float verticalSpeed = dir.y * speed;
            float fallTime = (verticalSpeed + Mathf.Sqrt(Mathf.Max(0f, verticalSpeed * verticalSpeed + 2f * g * deltaY))) / g;
            fallTime = Mathf.Clamp(fallTime, MinDuration, endTime);
            endTime = fallTime;
            landPoint = SampleArcPoint(origin, dir, speed, g, fallTime);
        }

        // 2) 曲线形状：**单条二次贝塞尔**，只由三个量决定 —— 起点（aim 手雷位置）、
        //    落点（出手点预测出来的视线中心落点）、起始俯仰角（当前视角俯仰 + grenadeArcPitchOffsetDeg）。
        //    不再有顶点/高度约束，也没有"顶点水平距离下限 / 最小抬升 / 控制柄系数"这类夹逼，
        //    所以视角连续变化时曲线连续变化（此前"弧顶跳变"来自夹逼量依赖跳动的落点，见 BuildCurve）。
        int count = Mathf.Clamp(ctx.Values.grenadeArcSampleCount, MinArcSampleCount, ArcDisplayMaxSamples);
        Vector3 end = landed ? landPoint : SampleArcPoint(origin, dir, speed, g, endTime);

        // 存下本次预测落点（出手帧做"预测 vs 实际"比对用）：探测到地形就用探测结果（弹道点），
        // 没探到就用上面解析兜底出来的那个落点（并标记来源，比对时能区分）。
        HasLastPredictedLanding = true;
        LastPredictedLanding = end;
        LastPredictedFromTerrain = landed;
        LastPredictedPitchDeg = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg;

        // 起始俯仰角 = 当前视角俯仰（轴点瞄准轴，与相机俯仰同源）+ 偏移值（PlayerMotionValuesSO）
        float viewPitchDeg = Mathf.Asin(Mathf.Clamp(
            aimAxis.sqrMagnitude > MinAimDirSqr ? aimAxis.normalized.y : 0f, -1f, 1f)) * Mathf.Rad2Deg;
        float curvePitchDeg = viewPitchDeg + ctx.Values.grenadeArcPitchOffsetDeg;
        int total = BuildCurve(aimOrigin, end, aimAxis, curvePitchDeg, count);
        // 末端标识：同一个 LineRenderer 在落点补一个贴命中面的小圆环（不新增物体/材质）
        total = AppendEndRing(end, landNormal, ctx.Values.grenadeArcEndRingRadius, total);

        // 调试：本次瞄准第一次算出完整弧线时，把关键点打印一次（定位落点/形状异常用）
        if (ctx.Values.grenadePathDumpDebug && !arcDumped)
        {
            arcDumped = true;
            float apexTime = g > 0f ? Mathf.Clamp(dir.y * speed / g, 0f, endTime) : 0f;
            Vector3 realApex = SampleArcPoint(origin, dir, speed, g, apexTime);
            float drawnApexY = float.MinValue;
            for (int i = 0; i < total; ++i)
            {
                if (arcSamplePoints[i].y > drawnApexY) drawnApexY = arcSamplePoints[i].y;
            }
            if (ctx.LogEnabled) Debug.Log($"[GrenadeArc|{DebugTag}] 视角俯仰 {viewPitchDeg:F1}° + 偏移 {ctx.Values.grenadeArcPitchOffsetDeg:F1}°" +
                      $" = 起始 {curvePitchDeg:F1}°（投掷方向俯仰 {Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg:F1}°）" +
                      $"  方向依据 {Format(aimPoint)}（{(ctx.Values.grenadeThrowAimAtHitPoint && ctx.LastAimHit ? "准星命中点" : "视线远点")}）" +
                      $"  准星命中 {Format(ctx.LastAimPoint)}\n" +
                      $"  起点(手雷) {Format(aimOrigin)}  出手点 {Format(origin)}" +
                      $"  弹道方向 {Format(dir)}  初速 {speed:F1} 重力 {g:F1}\n" +
                      $"  落点 {Format(end)}（{(landed ? $"扫掠命中 法线{Format(landNormal)}" : $"未碰到任何碰撞体 → 兜底下落 {ctx.Values.grenadeArcFallbackDropDistance:F1}m")}）" +
                      $"  控制点 {Format(curveControl)}  水平弦长 {Horizontal(end - aimOrigin).magnitude:F2}m\n" +
                      $"  真实弹道最高点 {Format(realApex)}  绘制曲线最高点 y={drawnApexY:F2}  点数 {total}", ctx.Transform);
        }

        arcRenderer.SetPositions(arcSamplePoints);
        // positionCount 写在 SetPositions 之后：数组长度（ArcDisplayMaxSamples）大于 total，
        // 若 SetPositions 按数组长度改点数，多出来的下标会画出上一帧/零值残留（末端出现来路不明的点）。
        arcRenderer.positionCount = total;

        // 淡入：alpha 从 0 平滑升到 1（时长 = Values.grenadeArcFadeInTime），只缩透明度不改用户配色
        arcRenderer.enabled = true;
        if (arcFadeAlpha < 1f)
        {
            float fadeTime = Mathf.Max(MinDuration, ctx.Values.grenadeArcFadeInTime);
            arcFadeAlpha = Mathf.Min(1f, arcFadeAlpha + Time.deltaTime / fadeTime);
            ApplyFadeAlpha(arcFadeAlpha);
        }
    }

    /// <summary>退出瞄准：清空弧线预览（隐藏并释放引用；下次 Enter 重新查找）。</summary>
    public void Exit()
    {
        if (arcRenderer != null)
        {
            arcRenderer.positionCount = 0;
            arcRenderer.enabled = false;
        }
        arcRenderer = null;
        arcBaseGradient = null;
        baseColorKeys = null;
        baseAlphaKeys = null;
        fadeAlphaKeys = null;
        arcFadeAlpha = 0f;
    }
    #endregion

    #region 弹道解析与曲线形状（探测与显示共用）
    /// <summary>解析抛物线采样点：p(t) = origin + dir·v·t + ½g·t²（向下）。探测与显示共用。</summary>
    static Vector3 SampleArcPoint(Vector3 origin, Vector3 dir, float speed, float g, float t)
        => origin + dir * (speed * t) + Vector3.down * (0.5f * g * t * t);

    /// <summary>水平分量（去掉 y）：弦长与曲线水平朝向都只在水平面里做。</summary>
    static Vector3 Horizontal(Vector3 v) => new Vector3(v.x, 0f, v.z);

    /// <summary>调试用坐标格式化（2 位小数）。</summary>
    static string Format(Vector3 v) => $"({v.x:F2}, {v.y:F2}, {v.z:F2})";

    /// <summary>
    /// 展示用投掷弧 = **单条二次贝塞尔**，只吃三个量：起点（aim 手雷位置）、落点（预测落点）、
    /// 起始俯仰角（视角俯仰 + 偏移）。控制点 P1 = 起点 + 起始方向 × 控制柄长度，其中
    /// **控制柄长度 = 水平弦长 ÷ (2·cos 起始俯仰)**：
    /// - 这个长度不是拟合参数。起点取出手点且起始俯仰 = 真实投掷角时，它正是抛物线"起点切线与终点切线交点"
    ///   的位置（= 初速 × 飞行时间 ÷ 2，而飞行时间 = 水平弦长 ÷ 水平速度），此时二次贝塞尔与真实弹道**逐点重合**；
    ///   本实现起点取 aim 手雷（与出手点相差 0.2~0.4m）⇒ 等于把这条抛物线平移到手上，末端仍精确落在预测落点；
    ///   起始俯仰取"视角 + 偏移"时，等于把同一套口径按新角度重新拱一次 —— 形状连续，无夹逼、无跳变。
    /// - 没有顶点约束：最高点就是这条贝塞尔自己的最高点（低角度自然接近直线下降，不再被抬成拱形）。
    /// - 末端"下探后回勾"守卫：起始俯仰向下且控制柄过长时，控制点会落到落点下方 ⇒ 曲线先降到落点之下
    ///   再勾回来。这里按"控制点不低于落点"截短控制柄（控制点始终在起点射线上，截短不改起始角度）。
    /// 采样按参数 t 等分（t 与水平位移线性 = 等时间步），末点精确等于落点。
    /// 返回写入 <see cref="arcSamplePoints"/> 的点数。
    /// </summary>
    int BuildCurve(Vector3 start, Vector3 end, Vector3 fallbackAxis, float pitchDeg, int count)
    {
        // 水平朝向 = 起点 → 落点（不是相机 yaw）：弧线自己收口，手/出手点偏移不会让它横向甩
        Vector3 flat = Horizontal(end - start);
        float chord = flat.magnitude;
        Vector3 forward = chord > MinChord
            ? flat / chord
            : (Horizontal(fallbackAxis).sqrMagnitude > MinAimDirSqr
                ? Horizontal(fallbackAxis).normalized
                : Vector3.forward);

        float cosPitch = Mathf.Cos(pitchDeg * Mathf.Deg2Rad);
        float sinPitch = Mathf.Sin(pitchDeg * Mathf.Deg2Rad);
        Vector3 curveDir = forward * cosPitch + Vector3.up * sinPitch;   // 起始方向（俯仰 = 参数，水平朝向 = 弦向）

        // 控制柄 = 水平弦长 ÷ (2·cos 起始俯仰)（cos 取下限防视角接近垂直时发散）
        float handle = Mathf.Max(MinChord, chord) / (2f * Mathf.Max(MinCosPitch, cosPitch));
        if (curveDir.y < 0f)
        {
            // 控制点不低于落点：P1.y = start.y + curveDir.y · handle ≥ end.y
            float limit = (start.y - end.y) / Mathf.Max(MinDuration, -curveDir.y);
            handle = Mathf.Min(handle, Mathf.Max(MinHandle, limit));
        }
        handle = Mathf.Max(MinHandle, handle);
        curveControl = start + curveDir * handle;

        for (int i = 0; i < count; ++i)
        {
            float t = i / (float)(count - 1);
            float oneMinusT = 1f - t;
            arcSamplePoints[i] = oneMinusT * oneMinusT * start
                               + 2f * t * oneMinusT * curveControl
                               + t * t * end;
        }
        arcSamplePoints[count - 1] = end;   // 末点 = 预测落点（精确）
        return count;
    }
    #endregion

    #region 落点扫掠（沿弹道线段 Linecast + 段内二分）
    /// <summary>
    /// 落点探测：沿弹道**逐段线扫**，与手雷真飞出去时"撞到谁算谁"同一个口径。
    /// 1) 以 ArcCoarseStep 为步长取相邻两个弹道采样点，对这一**段**做 Linecast（掩码 aimRayMask，已排除玩家层）；
    /// 2) 命中段内用二分（CrossingIterations 次 ≈ 0.1s/256 ≈ 0.4ms）逼出**首个接触时刻**，
    ///    落点 = 接触面交点、法线 = 接触面法线（供末端圆环贴面）。
    ///
    /// 为什么换成扫掠：旧实现靠"从采样点上方下投垂直射线找地面高度 + 容差带"，有两个必然后果 ——
    /// ① 采样点进到箱子 / 台阶内部时，向下射线打不出命中，只好退回"上一次探明的地面高度"，
    ///    落点被按到**物体内部**；② 那个"命中面 ↔ 退回高度"的切换会随视角微动来回翻，
    ///    落点整块跳（曲线随之跳）。扫掠没有这两回事：段与碰撞体相交是连续判据，命中点永远在表面上。
    ///
    /// 返回 false = 整条弹道（grenadeArcDetectMaxSteps 上限内）什么都没碰到（悬空 / 深谷）→ 调用方走兜底下落。
    /// </summary>
    public static bool TryFindArcLanding(PlayerContext ctx, Vector3 origin, Vector3 dir, float speed, float g,
                                        out float landTime, out Vector3 landPoint, out Vector3 landNormal)
    {
        landTime = 0f;
        landPoint = default;
        landNormal = Vector3.up;

        LayerMask mask = ctx.Values.aimRayMask;
        int maxSteps = Mathf.Max(MinDetectSteps, ctx.Values.grenadeArcDetectMaxSteps);

        Vector3 previousPoint = origin;
        float previousTime = 0f;
        for (int s = 1; s <= maxSteps; ++s)
        {
            float t = s * ArcCoarseStep;
            Vector3 p = SampleArcPoint(origin, dir, speed, g, t);

            if (Physics.Linecast(previousPoint, p, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
            {
                landTime = ResolveContactTime(ctx, origin, dir, speed, g, previousTime, t);
                Vector3 segmentStart = SampleArcPoint(origin, dir, speed, g, previousTime);
                Vector3 contact = SampleArcPoint(origin, dir, speed, g, landTime);
                if (Physics.Linecast(segmentStart, contact, out hit, mask, QueryTriggerInteraction.Ignore))
                {
                    landPoint = hit.point;
                    landNormal = hit.normal;
                }
                else
                {
                    landPoint = contact;   // 理论上走不到：同一段刚刚才命中过
                }
                return true;
            }

            previousPoint = p;
            previousTime = t;
        }
        return false;
    }

    /// <summary>
    /// 在 [t0, t1] 内二分求**首个接触时刻**（已知 [t0,t1] 这一段命中、t0 之前的段未命中）。
    /// 谓词 = "从 t0 的弹道点到 mid 的弹道点这一段是否与碰撞体相交"，随 mid 单调 ⇒ 二分收敛到首次接触时刻。
    /// 谓词只看弹道自己的线段，不区分地面 / 箱顶 / 墙，也不依赖任何"已知地面高度"。
    /// </summary>
    static float ResolveContactTime(PlayerContext ctx, Vector3 origin, Vector3 dir, float speed, float g,
                                    float t0, float t1)
    {
        LayerMask mask = ctx.Values.aimRayMask;
        Vector3 start = SampleArcPoint(origin, dir, speed, g, t0);
        float clear = t0;
        float blocked = Mathf.Max(t0 + MinDuration, t1);
        for (int i = 0; i < CrossingIterations; ++i)
        {
            float mid = 0.5f * (clear + blocked);
            bool hit = Physics.Linecast(start, SampleArcPoint(origin, dir, speed, g, mid),
                                        out RaycastHit _, mask, QueryTriggerInteraction.Ignore);
            if (hit) blocked = mid;
            else clear = mid;
        }
        return blocked;
    }

    #endregion

    #region 末端圆环（同一个 LineRenderer 画在落点上，不新增物体/材质）
    /// <summary>
    /// 在弧线末点处补一个**贴在命中面上的小圆环**：线头与表面的观感锚点。
    /// - 圆环平面 = 命中面（法线 <paramref name="normal"/>）：地面 / 箱顶 / 墙 / 坡面都不会"竖着飘"；
    /// - 采样点顺序是 弧线末点（圆心）→ 环上一圈，所以会有一小段"辐条"，看起来就是"线插进落点圈"；
    /// - 与弧线共用同一个渲染器 ⇒ 淡入 / 配色 / 宽度曲线自动一致，也不需要第二个物体、第二个材质或装配步骤。
    /// 返回写完之后的总点数（缓存不够时原样返回 <paramref name="startIndex"/>）。
    /// </summary>
    int AppendEndRing(Vector3 center, Vector3 normal, float radius, int startIndex)
    {
        int segments = ArcEndRingSegments;
        // +1 = 首尾重合的收口点（i = segments 那一点）；缓存不够就原样返回（不画圆环，弧线照常）
        if (startIndex + segments + 1 > ArcDisplayMaxSamples) return startIndex;

        float r = Mathf.Max(MinRingRadius, radius);
        Vector3 n = normal.sqrMagnitude > MinAimDirSqr ? normal.normalized : Vector3.up;
        Vector3 tangent = Vector3.Cross(n, Vector3.up);
        if (tangent.sqrMagnitude < MinAimDirSqr) tangent = Vector3.Cross(n, Vector3.right);
        tangent.Normalize();
        Vector3 bitangent = Vector3.Cross(n, tangent);

        int total = startIndex;
        for (int i = 0; i <= segments; ++i)
        {
            float angle = 2f * Mathf.PI * i / segments;
            Vector3 offset = tangent * (Mathf.Cos(angle) * r) + bitangent * (Mathf.Sin(angle) * r);
            arcSamplePoints[total++] = center + offset;
        }
        return total;
    }
    #endregion

    #region 淡入写入（渐变键缓存版：只缩 alpha，不动色相；帧内零托管分配）
    /// <summary>
    /// 把用户配色按当前 alpha 写入渲染器：淡入只缩 alpha 通道，不动色相/宽度曲线。
    /// 键数组（baseColorKeys/baseAlphaKeys）在 Enter 一次性快照；本方法只原地缩放
    /// fadeAlphaKeys 副本后 SetKeys——不再每帧调用 colorKeys/alphaKeys getter
    /// （两者每次调用都返回新托管数组，会造成淡入期的帧级 GC）。
    /// </summary>
    void ApplyFadeAlpha(float alpha)
    {
        if (arcRenderer == null || arcBaseGradient == null
            || baseColorKeys == null || fadeAlphaKeys == null) return;

        for (int i = 0; i < fadeAlphaKeys.Length; ++i)
        {
            fadeAlphaKeys[i].alpha = baseAlphaKeys[i].alpha * alpha;
        }
        arcFadeGradient.mode = arcBaseGradient.mode;
        arcFadeGradient.SetKeys(baseColorKeys, fadeAlphaKeys);
        arcRenderer.colorGradient = arcFadeGradient;
    }
    #endregion
}
