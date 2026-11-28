using UnityEngine;

/// <summary>
/// 手雷投掷出手点的运行时工具：把 <see cref="GrenadeThrowPathData"/> 里"Hips 局部空间"的出手点
/// 按**当前角色骨架**还原成世界坐标；并提供出手点的**实测记录**（多次投掷取平均，用来校准这个值）。
///
/// 同时承载"投掷方向口径"：方向 = **视线远点 − 出手点**（见 <see cref="ResolveThrowDirection"/>）——
/// 与头 / 胸 / 枪口统一到视线远点的做法一致，避免"准星命中点 ↔ 远点"切换带来的方向瞬移。
///
/// 为什么锚在 Hips：出手点是"实际投掷时手雷离手的位置"。离线采集只能在 clip 上量，
/// 而运行时的上半身还会被 body 层与右臂 IK 改写（实测 Spine 局部仍差 ~0.12m），
/// 所以改成只依赖髋部位姿——记录与还原用同一个坐标系，实测均值直接覆盖即可对齐。
/// </summary>
public static class GrenadeThrowPath
{
    static Vector3 releaseSampleSum;   // 出手点实测值累加（Hips 局部空间）
    static int releaseSampleCount;     // 出手点实测次数

    /// <summary>方向平方长度下限：低于该值视为退化方向（相机异常 / 出手点与瞄准点重合）。</summary>
    const float MinDirectionSqr = 1e-8f;

    /// <summary>俯仰角变化下限（°）：小于该值视为"没变"，跳过绕右轴旋转（防无意义写入）。</summary>
    const float MinPitchDeltaDeg = 0.01f;

    /// <summary>烘焙帧率的兜底值（fps）：数据表里的 ReleaseTime 非正时使用。</summary>
    const float FallbackSampleFps = 30f;

    /// <summary>
    /// 采集出手点时那次瞄准的俯仰角（度，抬头为正）：实测值是在"接近平视、略低头"的姿势下取的。
    /// 出手点随视角变化（投掷姿势跟着相机俯仰走），换算时按"当前俯仰角 − 这个基准"绕角色右轴旋转。
    /// </summary>
    public const float BasePitchDeg = -5f;

    /// <summary>
    /// 已记录的出手点实测次数（本次运行内累积）。
    /// 规划中：实测回收（走廊出手帧调 <see cref="RecordReleaseSample"/>）尚未接线，当前恒为 0。
    /// </summary>
    public static int ReleaseSampleCount => releaseSampleCount;

    /// <summary>出手点实测均值（Hips 局部）；还没记录过时返回数据表里的默认值。</summary>
    public static Vector3 ReleaseSampleAverage
        => releaseSampleCount > 0 ? releaseSampleSum / releaseSampleCount : GrenadeThrowPathData.ReleaseInHipsSpace;

    /// <summary>角色 Hips 骨骼（手部段的锚点）；拿不到时返回 null。</summary>
    public static Transform ResolveHips(PlayerContext ctx)
        => ctx != null && ctx.Animator != null ? ctx.Animator.GetBoneTransform(HumanBodyBones.Hips) : null;

    /// <summary>
    /// 出手点的世界坐标：先按 `hips.TransformPoint(ReleaseInHipsSpace)` 还原，再按**当前俯仰角**绕角色右轴旋转
    /// （基准 = <see cref="BasePitchDeg"/>）。抬头（俯仰角变大）⇒ 出手点上移并往后；低头 ⇒ 下移并往前。
    /// hips 为空时返回 false。
    /// </summary>
    /// <param name="aimAxisDirection">本帧瞄准轴方向（相机视线方向，用来取俯仰角与水平朝向）。</param>
    public static bool TryGetReleaseWorldPoint(Transform hips, Vector3 aimAxisDirection, out Vector3 world)
    {
        world = default;
        if (hips == null) return false;
        // 有实测记录就用实测均值（本次运行内立即生效），没有则用数据表里的离线值
        world = hips.TransformPoint(ReleaseSampleAverage);

        Vector3 flatAim = new Vector3(aimAxisDirection.x, 0f, aimAxisDirection.z);
        if (flatAim.sqrMagnitude < MinDirectionSqr) return true;   // 方向异常（垂直抬头/低头）：不旋转

        float pitchDeg = Mathf.Asin(Mathf.Clamp(aimAxisDirection.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
        float deltaDeg = Mathf.DeltaAngle(BasePitchDeg, pitchDeg);
        if (Mathf.Abs(deltaDeg) < MinPitchDeltaDeg) return true;

        Vector3 axis = Vector3.Cross(flatAim.normalized, Vector3.up);   // 角色右轴
        Vector3 pivot = hips.position;                                   // 绕髋部旋转（躯干/手臂随视角倾斜的近似）
        world = pivot + Quaternion.AngleAxis(deltaDeg, axis) * (world - pivot);
        return true;
    }

    /// <summary>
    /// 本帧**投掷方向所依据的瞄准点**：统一 = **视线远点**（相机位置 + forward ×
    /// `PlayerMotionValuesSO.aimMissPointDistance`）—— 与头 / 胸 / 枪口"统一到视线远点"的口径一致。
    ///
    /// 为什么不用准星命中点（`ctx.LastAimPoint` 命中时就是它）：命中点会在射线**离开表面那一瞬**从"近处命中点"
    /// 跳成"100m 远点"，而出手点与相机有 0.3~0.5m 视差 ⇒ 投掷方向瞬移（≈ |横向视差| ÷ 命中距离，
    /// 5m 处可达几度），落点被甩到视线里别的物体表面上（"沿斜面往右划、离开斜面瞬间落点跳到左边物体"）。
    /// 方向只跟视线走之后，这条跳变根源消失；代价是弧线不再严格穿过准星点（近处约 0.2~0.4m 视差）。
    ///
    /// `PlayerMotionValuesSO.grenadeThrowAimAtHitPoint` 打开时退回旧口径（命中点），只用于对比手感。
    /// 数值资产缺失 / 相机不可用时返回 false（调用方退回轴点瞄准轴）。
    /// </summary>
    /// <param name="ctx">状态上下文（取 MainCamera / Values / LastAimPoint）。</param>
    /// <param name="aimPoint">输出：本次方向所依据的瞄准点（世界坐标）。</param>
    public static bool TryGetThrowAimPoint(PlayerContext ctx, out Vector3 aimPoint)
    {
        aimPoint = default;
        if (ctx == null || ctx.Values == null) return false;   // 数值资产缺失：调用方退回轴点瞄准轴

        if (ctx.Values.grenadeThrowAimAtHitPoint && ctx.LastAimHit)
        {
            aimPoint = ctx.LastAimPoint;
            return true;
        }

        Camera camera = ctx.MainCamera;
        if (camera == null) return false;
        aimPoint = camera.transform.position + camera.transform.forward * ctx.Values.aimMissPointDistance;
        return true;
    }

    /// <summary>
    /// 本帧投掷方向（单位向量）：从 <paramref name="releaseOrigin"/> 指向"投掷瞄准点"（见
    /// <see cref="TryGetThrowAimPoint"/>）；拿不到瞄准点或方向退化时退回 <paramref name="fallbackDirection"/>。
    /// 调用点：瞄准预览（弧线方向）、投掷走廊的落点比对、以及出手事件的投掷物发射（初速方向）。
    /// </summary>
    public static Vector3 ResolveThrowDirection(PlayerContext ctx, Vector3 releaseOrigin, Vector3 fallbackDirection)
    {
        Vector3 direction = fallbackDirection;
        if (TryGetThrowAimPoint(ctx, out Vector3 aimPoint))
        {
            Vector3 toAim = aimPoint - releaseOrigin;
            if (toAim.sqrMagnitude > MinDirectionSqr) return toAim.normalized;
        }
        return direction.sqrMagnitude > MinDirectionSqr ? direction.normalized : Vector3.forward;
    }

    /// <summary>
    /// 投掷弹道用的**重力幅度**（m/s²，正数向下）：**以手雷自己的 `BulletData.gravity` 为准** ——
    /// 手雷这类抛物线弹种的重力写在弹药资产上（GrenadeData = (0,-15,0)），落点预测与投掷物飞行读同一份，
    /// 调参也以它为准；`PlayerMotionValuesSO.gravity` 是**角色垂直运动**（跳跃/下落）的口径，两者互不影响。
    /// 弹药资产缺失或重力非负（`gravity.y ≥ 0`）时退回角色重力幅度，保证曲线/解算不因漏配而崩。
    /// </summary>
    public static float ResolveThrowGravityMagnitude(BulletData data, PlayerMotionValuesSO values)
    {
        if (data != null && data.gravity.y < 0f) return -data.gravity.y;
        return values != null ? Mathf.Max(0f, -values.gravity) : 0f;
    }

    /// <summary>
    /// 记录一次出手点实测值（Hips 局部空间），返回累计次数；多次投掷后取
    /// <see cref="ReleaseSampleAverage"/> 作为校准值，用烘焙脚本的 `--release-hips "x,y,z"` 写回数据表。
    /// 规划中：当前**无调用者**（走廊出手帧只打印"模型估计 vs 实际出手位置"的差值，人读差值后回烘数据表），
    /// 接"运行期自动收敛"时再由走廊出手帧调用。
    /// </summary>
    public static int RecordReleaseSample(Vector3 releaseInHips)
    {
        releaseSampleSum += releaseInHips;
        return ++releaseSampleCount;
    }

    /// <summary>清空出手点实测记录（重新校准时用）；与 <see cref="RecordReleaseSample"/> 同属规划中的校准 API。</summary>
    public static void ClearReleaseSamples()
    {
        releaseSampleSum = Vector3.zero;
        releaseSampleCount = 0;
    }

    /// <summary>
    /// 动画时间（s）→ 烘焙表下标：按烘焙时的采样帧率换算（帧率由 ReleaseFrame / ReleaseTime 反推）。
    /// 规划中：当前无调用者（烘焙工具侧用 Python 换算）。
    /// </summary>
    public static int FrameIndexAtTime(float clipTime)
    {
        float fps = GrenadeThrowPathData.ReleaseTime > 0f
            ? GrenadeThrowPathData.ReleaseFrame / GrenadeThrowPathData.ReleaseTime
            : FallbackSampleFps;
        return Mathf.RoundToInt(clipTime * fps);
    }

}
