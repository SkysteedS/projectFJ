using UnityEngine;

/// <summary>
/// 枪械射击组件（抽象）：在 Shoot 骨架上实现枪械公共部分。
/// - 弹道：先在 **垂直于视线** 的圆内取落点，再定方向 = 枪口 → 落点（ShootDesign.md §6）
/// - 提交：把 ShotRequest 交给 `Shoot.bulletManager`（基类持引用，场景内指派；管理器与弹种 1:1）
/// - 表现：每帧输出枪械 offset（形态由叶子声明、幅度由 ShootData 给）
/// 晃动形态：RifleShoot = 沿枪管轴位移；PistolShoot = 枪口上扬旋转（各自只填一种，不混用）。
/// </summary>
public abstract class GunShoot : Shoot
{
    #region 结构常量
    /// <summary>落点与枪口的最小距离（m）：低于该值视为方向无效（退化为视线方向）。</summary>
    const float MinLandingDistance = 1e-3f;
    /// <summary>视线方向的有效性下限（平方长度）：低于该值视为无效输入（退化为枪口前方）。</summary>
    const float MinSightSqr = 1e-6f;
    /// <summary>视线方向与世界上方近平行的判定阈值：超过则换用世界右向构造垂直基。</summary>
    const float PerpendicularUpThreshold = 0.99f;
    /// <summary>散布圆绘制的分段数下限（防 Inspector 误配画不出圆）。</summary>
    const int MinSpreadGizmoSegments = 3;
    /// <summary>落点痕迹保留条数（Scene 视图看分布用）。</summary>
    const int LandingTraceCount = 16;
    /// <summary>调试球的屏幕恒定尺寸系数：乘以 HandleUtility.GetHandleSize（与场景相机距离成正比）后，
    /// 标记球在屏幕上大小恒定 —— 只有标记球做屏幕化，散布圆仍按真实半径绘制。</summary>
    const float AimMarkerScreenFactor = 0.035f;
    const float LandingMarkerScreenFactor = 0.04f;
    const float TraceMarkerScreenFactor = 0.012f;
    /// <summary>未进入瞄准时的预览距离（m）：在枪口前方该距离处画预览圆（编辑模式也能看到）。</summary>
    const float PreviewDistance = 10f;
    /// <summary>未指派 ShootData 时预览圆的兜底半径（m）：仅 Gizmos 预览用，不参与发射解算。</summary>
    const float FallbackSpreadRadius = 0.1f;
    /// <summary>标签相对标记球的垂直偏移系数（乘以标记球尺寸）。</summary>
    const float LabelOffsetFactor = 0.6f;
    /// <summary>非编辑器（开发构建）下的标记球尺寸基准：无 HandleUtility.GetHandleSize 时的固定回退值。</summary>
    const float FallbackHandleSize = 0.1f;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    // 调试叠层的数值换算与"读数变化键"位宽（粒度说明见 OnGUI）
    const float MetersToCentimeters = 100f;      // 半径显示：m → cm（保留 1 位小数）
    const float MetersToMillimeters = 1000f;     // 变化键粒度：0.1cm
    const int OverlayRadiusKeyStride = 100000;   // 半径占高位（须大于"余弹 × OverlayAmmoKeyScale"的取值域）
    const int OverlayAmmoKeyScale = 1000;        // 余弹粒度：1 发
    const float OverlayCooldownKeyScale = 100f;  // CD 粒度：0.01s
    static readonly Rect OverlayRect = new Rect(12f, 12f, 460f, 24f);   // 叠层文本位置（Game 视图左上）
#endif

    // Scene 视图配色（语义见各处绘制点）
    static readonly Color SpreadCircleColor = new Color(0.20f, 0.90f, 1.00f);          // 青：当前散布圆
    static readonly Color PreviewCircleColor = new Color(0.20f, 0.90f, 1.00f, 0.35f);  // 半透明青：未瞄准时的预览圆
    static readonly Color AimPointColor = new Color(0.65f, 0.65f, 0.65f);              // 灰：瞄点
    static readonly Color LandingColor = new Color(1.00f, 0.85f, 0.20f);               // 黄：最近一发落点
    static readonly Color LandingTraceColor = new Color(1.00f, 0.85f, 0.20f, 0.35f);   // 淡黄：落点痕迹
    static readonly Color TrajectoryColor = new Color(1.00f, 0.50f, 0.20f);            // 橙：枪口 → 落点
    #endregion

    #region 枪械引用与调试开关
    [Header("枪械引用")]
    [Tooltip("枪口（出弹点）：子弹起点，方向由它指向散布落点")]
    public Transform muzzle;

    [Header("调试 Gizmos")]
    [Tooltip("散布调试：瞄点、当前散布圆（瞄点处、垂直于视线）、最近一发落点与弹道线、落点痕迹")]
    [SerializeField] bool showSpreadGizmos = true;
    [Tooltip("散布圆分段数：越大越圆滑")]
    [SerializeField] int spreadGizmoSegments = 32;

    [Header("调试自动开火")]
    [Tooltip("勾选后本武器不依赖角色状态机与开火输入，自己按射击间隔循环开火（观察子弹用，ShootDesign.md §5.5）；" +
             "余弹打空自动补满。正式玩法请保持取消勾选")]
    [SerializeField] bool debugAutoFire;
    #endregion

    #region 运行期状态（发射口解析 / 散布半径累积 / 落点痕迹 / 叠层文本缓存）
    int rollSign = 1;           // 相机 roll 左右交替：每发取反
    bool warnedMissingManager;  // 未指派子弹管理器只告警一次
    bool warnedMissingParts;    // 缺 muzzle/bulletData 只告警一次
    float currentSpreadRadius;  // 当前散布半径（m）：每发累加、随时间匀速回落，起点 ShootData.spreadRadiusStart
    Vector3 lastLanding;        // 最近一发的落点（世界坐标）：Scene 视图调试用
    bool hasLastLanding;        // 最近一发落点是否有效
    readonly Vector3[] landingTrace = new Vector3[LandingTraceCount];   // 落点痕迹环形缓冲（固定长度，无分配）
    int landingTraceNext;       // 痕迹写入下标
    int landingTraceFilled;     // 痕迹已写入条数
    bool loggedGizmoCall;       // Gizmo 回调自检日志只报一次
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    string debugOverlayText;        // 调试叠层文本（缓存：读数不变时不重建，避免逐帧分配）
    int debugOverlayLastKey = int.MinValue;   // 叠层读数的变化键
#endif
    #endregion

    /// <summary>
    /// 当前散布半径（m）：连发累积与回落的结果。
    /// 消费方：CrosshairHud（屏幕空间外圈）与调试叠层。
    /// </summary>
    public float CurrentSpreadRadius => currentSpreadRadius;

    /// <summary>
    /// 瞄准只读线段查询：复用本武器子弹管理器的空间哈希与骨骼精测，不发射、不施加受击。
    /// </summary>
    public bool TryQueryAimHit(Vector3 start, Vector3 end, float radius,
                               out EnemyBoneHit hit,
                               out Vector3 targetVelocity,
                               out float targetRadius)
    {
        hit = default;
        targetVelocity = Vector3.zero;
        targetRadius = 0f;
        return bulletManager != null &&
               bulletManager.TryQueryNearestEnemyHit(
                   start, end, radius, out hit, out targetVelocity, out targetRadius);
    }

    /// <summary>最近一发的实际落点（已包含散布）：瞄准诊断读取。</summary>
    public Vector3 LastLanding => lastLanding;

    /// <summary>最近一发实际落点是否有效。</summary>
    public bool HasLastLanding => hasLastLanding;

    #region 执行路径（Awake 装配校验 → 命中一发时解算落点并提交发射请求）
    protected override void Awake()
    {
        base.Awake();
        WarnMissingPartsOnce();
    }

    /// <summary>
    /// 解算本发落点与方向并组装发射请求（ShootDesign.md §6；时序见 BulletDesign.md §5.4）：
    /// ① 先定落点：在【垂直于视线】、以瞄点为圆心的平面内，取当前散布半径 `CurrentSpreadRadius`（m）的圆内随机点；
    /// ② 再定方向：方向 = 枪口 → 落点，起点 = 枪口；③ 朝向 = 该方向（LookRotation，见 ResolveRotation）。
    /// 请求只带起点 / 朝向 / 弹药资产（`BulletData`），初速等数值由子弹元素按引用读（BulletDesign.md §3）。
    /// 圆取在**视线平面**而不是弹道平面：散布是"准星周围的一个圈"，不是"沿弹道轴的锥"。
    /// 零托管分配。
    /// </summary>
    protected override bool ExecuteShot(in ShootTarget target, out ShootShot shot)
    {
        shot = default;
        if (muzzle == null || bulletData == null)
        {
            return false;   // 装配告警在 Awake 一次性给出，发射路径不重复刷日志
        }

        Vector3 origin = muzzle.position;
        Vector3 sight = ResolveSight(target);
        Vector3 landing = SpreadLandingPoint(target.AimPoint, sight, currentSpreadRadius);
        Vector3 direction = ResolveDirection(origin, landing, sight);
        RecordLanding(landing);
        var request = new ShotRequest(
            origin,
            ResolveRotation(direction),
            bulletData,
            CurrentShotPower);

        // 累加：本发用的是累积前的半径（首发 = 起始值），发射后按 (上限 − 起始) / x 增长并夹到上限
        currentSpreadRadius = Mathf.Min(shootData.spreadRadiusEnd,
                                        currentSpreadRadius + shootData.SpreadStepPerShot);

        // 相机侧参数：上抬 = 真实后坐；roll = 表现，左右交替（每发取反）
        shot = new ShootShot(request, shootData.recoilUpPerShot,
                             rollSign * shootData.cameraRollPerShot, false);
        rollSign = -rollSign;


        // 提交给子弹管理器（管理器与弹种 1:1，见 BulletDesign.md §3）：
        // 未指派只告警一次、丢弃本发，不阻断射击节奏与表现
        if (bulletManager != null) bulletManager.Launch(request);
        else WarnMissingManager();
        return true;
    }

    void WarnMissingManager()
    {
        if (warnedMissingManager) return;
        warnedMissingManager = true;
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] 未指派 bulletManager（子弹管理器），发射请求未送出。", this);
    }

    /// <summary>装配校验（muzzle / bulletData）：由 Awake 调用，缺件只告警一次，发射路径不再重复打印。</summary>
    void WarnMissingPartsOnce()
    {
        if (warnedMissingParts) return;
        if (muzzle != null && bulletData != null) return;
        warnedMissingParts = true;
        if (enableLogs) Debug.LogWarning($"[{GetType().Name}] 缺少 muzzle 或 bulletData，无法发射。", this);
    }
    #endregion

    #region 表现推进与复位（每帧 offset 曲线推进 / 复位扩展 / 叶子声明的晃动形态）
    /// <summary>
    /// 每帧推进枪械表现：① 散布半径按 `ShootData` 的速率匀速回落到起始值（与连发累加同时发生）；
    /// ② 枪械 offset 幅度 = 冲击曲线求值（快起快落回 0）、方向 = 叶子声明的形态。
    /// 状态类每帧读取 ShakeLocalPosition / ShakeLocalEuler 叠加到枪根位姿。
    /// </summary>
    protected override void TickEffects(float deltaTime)
    {
        if (shootData == null) return;

        // 散布回落：速率 = (上限 − 起始) / t，最多回到起始值（持续射击时与累加同时发生）
        if (currentSpreadRadius > shootData.spreadRadiusStart)
            currentSpreadRadius = Mathf.Max(shootData.spreadRadiusStart,
                                            currentSpreadRadius - shootData.SpreadRecoverPerSecond * deltaTime);

        // 枪械 offset 曲线：幅度 = 冲击曲线求值（快起快落回 0），形态由叶子声明
        float amplitude = shootData.EvaluateImpulse(EffectProgress01);
        GetShakeForm(shootData, out Vector3 offsetForm, out Vector3 eulerForm);
        ShakeLocalPosition = offsetForm * amplitude;
        ShakeLocalEuler = eulerForm * amplitude;

    }

    /// <summary>复位扩展：散布半径退回起始值（复位 / 退出瞄准中止射击循环时调用）。</summary>
    protected override void OnResetShoot()
    {
        currentSpreadRadius = shootData != null ? shootData.spreadRadiusStart : 0f;
    }

    /// <summary>
    /// 晃动形态（子类声明，各自只填一种，另一项必须为 0）：
    /// offset = 枪根局部位移（m，步枪抵肩 = 沿枪管轴）；euler = 枪根局部旋转（度，手枪不抵肩 = 上扬）。
    /// </summary>
    protected abstract void GetShakeForm(ShootData data, out Vector3 offset, out Vector3 euler);
    #endregion

    #region 解算辅助（视线 / 方向 / 散布落点 / 垂直基 / 落点痕迹记录）
    /// <summary>视线方向（= 落点圆所在的平面法线）：输入无效时退化为枪口前方。</summary>
    Vector3 ResolveSight(in ShootTarget target)
    {
        Vector3 sight = target.AimDirection;
        if (sight.sqrMagnitude < MinSightSqr) sight = muzzle.forward;
        return sight.normalized;
    }

    /// <summary>
    /// 方向 = 枪口 → 落点（先定落点、再定方向）；落点与枪口过近（退化输入）时用视线方向兜底。
    /// </summary>
    static Vector3 ResolveDirection(Vector3 origin, Vector3 landing, Vector3 sight)
    {
        Vector3 toLanding = landing - origin;
        return toLanding.sqrMagnitude < MinLandingDistance * MinLandingDistance
            ? sight
            : toLanding.normalized;
    }

    /// <summary>
    /// 出膛朝向 = 飞行方向。方向与世界上下近平行时（垂直向上/向下开枪）换用世界右向作参考上向量，
    /// 避免 LookRotation 的 forward 与 up 共线退化。
    /// </summary>
    static Quaternion ResolveRotation(Vector3 direction)
    {
        Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > PerpendicularUpThreshold
            ? Vector3.right
            : Vector3.up;
        return Quaternion.LookRotation(direction, up);
    }

    /// <summary>
    /// 在垂直于 normal 的平面内、以 center 为圆心取半径 radius 的圆内随机点（按面积均匀）；
    /// radius ≤ 0 时返回圆心（= 无散布）。垂直基在 normal 与世界上方近平行时换用世界右向，避免叉乘退化。
    /// </summary>
    static Vector3 SpreadLandingPoint(Vector3 center, Vector3 normal, float radius)
    {
        if (radius <= 0f) return center;

        BuildPlaneBasis(normal, out Vector3 right, out Vector3 up);

        Vector2 inCircle = Random.insideUnitCircle * radius;
        return center + right * inCircle.x + up * inCircle.y;
    }

    /// <summary>构造以 normal 为法线的平面正交基（normal 与世界上方近平行时换用世界右向，避免叉乘退化）。</summary>
    static void BuildPlaneBasis(Vector3 normal, out Vector3 right, out Vector3 up)
    {
        Vector3 n = normal.normalized;
        Vector3 reference = Mathf.Abs(Vector3.Dot(n, Vector3.up)) > PerpendicularUpThreshold
            ? Vector3.right
            : Vector3.up;
        right = Vector3.Normalize(Vector3.Cross(reference, n));
        up = Vector3.Cross(n, right);
    }

    /// <summary>记录一发落点：更新最近落点并写入痕迹环形缓冲（固定长度，覆盖最旧一条）。</summary>
    void RecordLanding(Vector3 landing)
    {
        lastLanding = landing;
        hasLastLanding = true;
        landingTrace[landingTraceNext] = landing;
        landingTraceNext = (landingTraceNext + 1) % LandingTraceCount;
        if (landingTraceFilled < LandingTraceCount) landingTraceFilled++;
    }
    #endregion

    #region 调试自动开火（不依赖状态机与输入；观察子弹用）
    /// <summary>调试自动开火的补弹量（发）：打空时往背包里补这么多，只为让观察循环不中断。</summary>
    const int DebugAutoFireRefill = 60;

    /// <summary>
    /// 调试开火循环：让武器脱离角色状态机也能按 `ShootData.shootInterval` 持续开火，用来观察子弹。
    /// - **没有第二套计时**：CD / 单发连发 / 余弹全部沿用基类裁决，开火间隔就是 `ShootData.shootInterval`；
    ///   没有状态机时没人调 <see cref="Shoot.Tick"/>，所以这里先补一次（`Tick` 自带帧幂等，
    ///   瞄准中两个驱动方同帧调用也只推进一次）；
    /// - **打空自动补弹**：余弹耗尽时直接往背包里补 `DebugAutoFireRefill` 发（**只属于这个调试工具**——
    ///   武器无权给自己发弹药；正式流程由拾取补给加），不补的话几十发之后就没得看了；
    /// - 落点圆心 = **枪口前方**（与未进入瞄准时的散布预览圆同一处），视线 = 枪口前方。
    /// </summary>
    void Update()
    {
        if (!debugAutoFire) return;
        if (shootData == null || muzzle == null) return;

        Tick(Time.deltaTime);   // 无状态机时 CD 与冲击曲线也得推进（同帧重复调用会被 Tick 忽略）

        if (RemainingCount <= 0 && playerData != null) playerData.AddAmmo(WeaponSlot, DebugAutoFireRefill);
        if (!IsReady) return;

        var target = new ShootTarget(muzzle.position + muzzle.forward * PreviewDistance, muzzle.forward);
        TryFireStandalone(target);
    }
    #endregion

    #region 调试绘制（Scene 视图：散布圆 / 落点 / 痕迹 + 数值标签；由引擎在编辑器与开发构建里调用）
    void OnDrawGizmos()
    {
        // 开关关闭 ⇒ 直接返回。本方法由引擎在 Scene 视图重绘时回调，与"组件 gizmo 开关 / Scene 视图 Gizmos 菜单"
        // 无关（那些只影响绘制与否，不阻止回调），所以自检日志与所有绘制都必须排在这个开关之后，
        // 否则关掉开关仍会照样刷日志。
        if (!showSpreadGizmos) return;

        // ⓪ 自检（开关打开时只报一次）：确认 Gizmo 回调真的进来了、组件类型与 ShootData 是否如预期
        if (!loggedGizmoCall)
        {
            loggedGizmoCall = true;
            if (enableLogs) Debug.Log($"[Shoot] Gizmo 回调已生效：{GetType().Name} @ {name}" +
                      $"（散布调试={showSpreadGizmos}，瞄准中={HasTarget}，ShootData={(shootData != null ? "有" : "缺")}）", this);
        }

        // ① 未进入瞄准（编辑模式 / 非瞄准态）：在枪口前方按起始半径画预览圆 —— 保证"一定有东西可看"，
        //    也用来区分"gizmo 没生效"与"瞄点太远看不见"。
        if ((!HasTarget || shootData == null) && muzzle != null)
        {
            Vector3 previewCenter = muzzle.position + muzzle.forward * PreviewDistance;
            Gizmos.color = PreviewCircleColor;
            DrawSpreadCircle(previewCenter, muzzle.forward, shootData != null ? shootData.spreadRadiusStart : FallbackSpreadRadius);

            Gizmos.color = AimPointColor;
            Gizmos.DrawWireSphere(muzzle.position, MarkerScale(muzzle.position) * AimMarkerScreenFactor);

#if UNITY_EDITOR
            UnityEditor.Handles.Label(previewCenter + Vector3.up * MarkerScale(previewCenter) * LabelOffsetFactor,
                "散布预览（未进入瞄准）");
#endif
        }

        // ② 当前散布圆：瞄点处、垂直于视线的平面内，半径 = 当前散布半径（随连发累加 / 回落实时变化）。
        //    圆按**真实半径**绘制（这是要观察的量）；标记球与标签做屏幕恒定尺寸，远距离也看得见。
        if (HasTarget && shootData != null)
        {
            Vector3 aim = LastTarget.AimPoint;
            Vector3 normal = LastTarget.AimDirection;
            BuildPlaneBasis(normal, out Vector3 right, out _);

            Gizmos.color = AimPointColor;
            Gizmos.DrawWireSphere(aim, MarkerScale(aim) * AimMarkerScreenFactor);

            Gizmos.color = SpreadCircleColor;
            DrawSpreadCircle(aim, normal, currentSpreadRadius);
            Gizmos.DrawLine(aim, aim + right * currentSpreadRadius);   // 半径辐条

#if UNITY_EDITOR
            UnityEditor.Handles.Label(aim + Vector3.up * MarkerScale(aim) * LabelOffsetFactor,
                $"散布半径 {currentSpreadRadius * MetersToCentimeters:F1}cm   余弹 {RemainingCount}   CD {CooldownRemaining:F2}s");
#endif
        }

        // ③ 落点痕迹：历史落点分布（连发时应能看出圆在变大、落点始终在圆内）
        Gizmos.color = LandingTraceColor;
        for (int i = 0; i < landingTraceFilled; i++)
        {
            Gizmos.DrawSphere(landingTrace[i], MarkerScale(landingTrace[i]) * TraceMarkerScreenFactor);
        }

        // ④ 最近一发落点与弹道线
        if (!hasLastLanding) return;

        Gizmos.color = LandingColor;
        Gizmos.DrawSphere(lastLanding, MarkerScale(lastLanding) * LandingMarkerScreenFactor);

        if (muzzle != null)
        {
            Gizmos.color = TrajectoryColor;
            Gizmos.DrawLine(muzzle.position, lastLanding);
        }
    }

    /// <summary>画一个垂直于 normal 的线框圆（折线近似；分段数见 Inspector）。</summary>
    void DrawSpreadCircle(Vector3 center, Vector3 normal, float radius)
    {
        if (radius <= 0f || normal.sqrMagnitude < MinSightSqr) return;

        BuildPlaneBasis(normal, out Vector3 right, out Vector3 up);

        int segments = Mathf.Max(MinSpreadGizmoSegments, spreadGizmoSegments);
        Vector3 prev = center + right * radius;
        for (int i = 1; i <= segments; i++)
        {
            float angle = i / (float)segments * Mathf.PI * 2f;
            Vector3 next = center + (right * Mathf.Cos(angle) + up * Mathf.Sin(angle)) * radius;
            Gizmos.DrawLine(prev, next);
            prev = next;
        }
    }

    /// <summary>
    /// 标记球的屏幕恒定尺寸基准：编辑器下取 HandleUtility.GetHandleSize（随场景相机距离缩放），
    /// 非编辑器（开发构建）退回固定值。
    /// </summary>
    static float MarkerScale(Vector3 worldPosition)
    {
#if UNITY_EDITOR
        return UnityEditor.HandleUtility.GetHandleSize(worldPosition);
#else
        return FallbackHandleSize;
#endif
    }
    #endregion

    #region 调试叠层（Game 视图：Gizmos 只画在 Scene 视图，这里给一份屏幕读数兜底）
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    void OnGUI()
    {
        if (!showSpreadGizmos || !HasTarget) return;

        // 读数变化键：半径 0.1cm / 余弹 1 / CD 0.01s 粒度，变化时才重建文本
        int key = Mathf.RoundToInt(currentSpreadRadius * MetersToMillimeters) * OverlayRadiusKeyStride
                + RemainingCount * OverlayAmmoKeyScale
                + Mathf.RoundToInt(CooldownRemaining * OverlayCooldownKeyScale);
        if (key != debugOverlayLastKey)
        {
            debugOverlayLastKey = key;
            debugOverlayText = $"散布半径 {currentSpreadRadius * MetersToCentimeters:F1}cm   余弹 {RemainingCount}   CD {CooldownRemaining:F2}s";
        }

        GUI.Label(OverlayRect, debugOverlayText);
    }
#endif
    #endregion
}
