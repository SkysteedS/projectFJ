using UnityEngine;

/// <summary>
/// 表达窗口曲线 —— **CPU 侧的唯一实现**。
/// A 档（真布娃娃按 w 混合）、B 档（GPU 记录里的 w）、烘焙 / 回归工具一律调这里，
/// 以此保证"CPU 与 GPU 两端同式"。
/// 契约本身留在 [动画侧烘焙-设计文档] §7 与 [物理侧烘焙-设计文档] §7。
///
/// <para><b>窗口三段</b>（首击 / 保持 / 回正，见 [EnemyProxy.StepHitWindow] 与 CPU 侧实现架构 §5.2）：
/// <see cref="Shape"/> 只负责**首击**那段形状（上升 smoothstep → 线性衰减）；
/// 保持段（窗口内再次受击）由代理冻结 τ / w 表达，**不再用曲线**；
/// 回正段是"从保持值线性衰减到 0"的无参式，也不用曲线。</para>
///
/// ⚠ 公式与改动前的 <c>RagdollBlend.Shape / ShapeInverse</c> **逐字一致** ——
/// 只允许搬家、不允许改数值行为，否则 A 档手感会变（受击表的 w 曲线口径也依赖它）。
/// </summary>
public static class EnemyWindowCurve
{
    #region 窗口形状（首击那一段）

    /// <summary>
    /// 窗口形状。<paramref name="t"/> 是归一化时间 0…1，返回 0…1。
    /// 前半 0 → 尖峰（smoothstep，两端斜率都是 0）；后半 尖峰 → 0（线性）。
    /// </summary>
    /// <param name="t">归一化时间。</param>
    /// <param name="riseFraction">上升段占窗口的比例（来自窗口参数）。</param>
    /// <returns>归一化权重（还要乘 peakW）。</returns>
    public static float Shape(float t, float riseFraction)
    {
        if (t <= 0f || t >= 1f) return 0f;
        if (t < riseFraction)
        {
            float x = t / riseFraction;
            return x * x * (3f - 2f * x);   // smoothstep：起步慢、到顶也慢
        }
        return 1f - (t - riseFraction) / (1f - riseFraction);   // 后半：线性回到 0
    }

    #endregion

    #region 反函数（自驱动路径的软重启用）

    /// <summary>
    /// <see cref="Shape"/> 的反函数：给定归一化权重 <paramref name="s"/>∈[0,1]（= w / peakW），
    /// 返回对应的归一化时间 t∈[0,1)。
    /// <para>现在**只剩 <c>RagdollBlend</c> 的自驱动路径**在用（窗口内重触发 = 软重启，靠它反推
    /// <c>windowStart</c> 让 w 连续）；游戏侧的重触发已改为"只续期"，不再需要反算 τ。
    /// 保留它是为了不动烘焙 / 基准那条路径的既有行为。</para>
    /// </summary>
    /// <param name="s">归一化权重（w / peakW）。</param>
    /// <param name="riseFraction">上升段占窗口的比例。</param>
    /// <returns>归一化时间。</returns>
    public static float ShapeInverse(float s, float riseFraction)
    {
        s = Mathf.Clamp(s, 0f, 1f);
        if (s <= 0f) return 0f;

        float tRise = SmoothStepInverse(s) * riseFraction;                // s = x²(3−2x)，x = t/rise
        float tFall = riseFraction + (1f - s) * (1f - riseFraction);      // s = 1 − (t−rise)/(1−rise)
        return Mathf.Max(tRise, tFall);   // 取 Δ 更大的那一段：保证不出现"倒退的时间"
    }

    #endregion

    #region 反函数工具

    /// <summary>smoothstep（<c>x²(3−2x)</c>）在 [0,1] 上的反函数，牛顿迭代 8 次足够（单调、无奇异）。</summary>
    /// <param name="s">目标值。</param>
    /// <returns>x ∈ [0,1]。</returns>
    private static float SmoothStepInverse(float s)
    {
        float x = s;
        for (int i = 0; i < 8; i++)
        {
            float f = x * x * (3f - 2f * x) - s;
            float df = 6f * x * (1f - x);           // 导数；x=0/1 处为 0 ⇒ 下面夹住
            if (Mathf.Abs(df) < 1e-4f) break;
            x = Mathf.Clamp01(x - f / df);
        }
        return x;
    }

    #endregion
}
