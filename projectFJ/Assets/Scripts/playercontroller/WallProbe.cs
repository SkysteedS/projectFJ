using UnityEngine;

/// <summary>
/// 墙面探测（参数化射线阵列）：
/// 从角色根部向前方射出【参数化射线阵列】——列数 × 行数 × 行间距 × 列间距，全部命中，
/// 且满足 竖直 / 面向 / 面占比 判定才算可攀爬。
/// 法线拟合 = **命中点表面法线聚类**（容差 maxNormalSpread）→ 取最大簇（并列时取与探测方向最一致者）
/// → 求均值 → 归一化 → 统一朝向角色；锚点 = 该簇命中点的平均。
/// 【不再用"全部命中算术平均"】：阵列压在棱线/折缝上时，个别命中会落到相邻侧面（实测差 80°），
/// 平均会把法线一次拽偏 40°+ → 朝向校验时过时不过（朝向震荡），朝向一旦被稳住还会连续失败被判脱墙。
/// 两种模式：
/// - Evaluate（严格，进入攀爬用）：任一射线未命中即失败（表面不连续），全部命中后才做几何校验；
/// - EvaluateCoverage（覆盖式，攀爬中持续贴墙用）：全部射线都发射统计，允许部分缺失
///   （如头顶射线越过墙顶），是否“缺失过半”由调用方按 Values.climbWallExitMissRatio 判定。
/// 仅作探测工具：进入攀爬的裁决在状态机信号边（Jump + 速度朝墙），状态内每帧重测用于退出条件。
/// </summary>
[System.Serializable]
public class WallProbe
{
    /// <summary>探测失败原因（诊断用：LastFailReason；判定逻辑本身不变）。</summary>
    public enum Fail
    {
        /// <summary>通过。</summary>
        None = 0,
        /// <summary>角色前向无效（投影到水平面后为零向量）。</summary>
        BadDirection,
        /// <summary>一条射线都没命中。</summary>
        NoHit,
        /// <summary>命中法线平均为零向量（所选簇法线和退化）。</summary>
        NormalInvalid,
        /// <summary>拟合法线 |y| 超过 maxSlope（打到斜坡/顶面）。</summary>
        Slope,
        /// <summary>拟合法线与角色前向夹角超过 maxFacingAngle（朝向不满足）。</summary>
        Facing,
        /// <summary>最大簇占比低于 clusterMinShare（表面碎片化/跨多个面，读数不可信）。</summary>
        ClusterShare,
    }

    #region 诊断（只读：最近一次探测的失败原因与关键数值；供攀爬状态按 climbProbeDebugLog 打印）
    readonly float[] lastDeviations = new float[MaxRays];   // 各命中法线相对【所选簇法线】的夹角（°）
    int lastDeviationCount;      // 上表有效条数
    Fail lastFailReason;         // 最近一次失败原因
    float lastFacingAngle;       // Angle(拟合法线, -角色前向)
    float lastNormalSpread;      // 所选簇内命中法线相对簇法线的最大夹角（°）
    float lastMeanAbsY;          // 所选面法线 |y|（斜坡判定用值）
    float lastClusterShare;      // 选中簇占比（簇命中数 / 总命中数）
    int lastIgnoredCount;        // 被剔除的命中数（不属于选中簇，例如棱线另一侧的侧面命中）

    /// <summary>最近一次探测的失败原因（None = 通过）。</summary>
    public Fail LastFailReason => lastFailReason;

    /// <summary>最近一次探测的“拟合法线 vs 角色前向”夹角（°）。</summary>
    public float LastFacingAngle => lastFacingAngle;

    /// <summary>最近一次探测中【所选簇内】命中法线相对簇法线的最大夹角（°）。</summary>
    public float LastNormalSpread => lastNormalSpread;

    /// <summary>最近一次探测的拟合法线 |y|。</summary>
    public float LastMeanAbsY => lastMeanAbsY;

    /// <summary>最近一次探测的选中簇占比（簇命中数 / 总命中数）。</summary>
    public float LastClusterShare => lastClusterShare;

    /// <summary>最近一次探测被剔除的命中数（不属于选中簇，例如棱线另一侧的侧面命中）。</summary>
    public int LastIgnoredCount => lastIgnoredCount;

    /// <summary>各命中法线相对【所选簇法线】的夹角清单（如 "3,4,2,…"；被剔除的其它面会显示成大角度，无命中时为空串）。</summary>
    public string GetDeviationList()
    {
        if (lastDeviationCount <= 0) return string.Empty;
        var sb = new System.Text.StringBuilder(lastDeviationCount * 4);
        for (int i = 0; i < lastDeviationCount; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Mathf.RoundToInt(lastDeviations[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 命中明细（诊断用）：逐条打印射线网格的命中【世界位置】与表面法线，并标出列行号（c列/r行，
    /// 与 CastGrid 的填充顺序一致）——用于确认射线阵列到底打在哪些面上（跨面/折缝/棱角一眼可辨）。
    /// </summary>
    public string GetHitDump()
    {
        int n = Mathf.Min(lastHitCount, MaxRays);
        if (n <= 0) return string.Empty;
        int rowCount = Mathf.Clamp(rows, 1, MaxRows);

        var sb = new System.Text.StringBuilder(64 * n);
        for (int i = 0; i < n; i++)
        {
            int c = i / rowCount;   // CastGrid 填充顺序：外层列、内层行
            int r = i % rowCount;
            Vector3 p = hitPoints[i];
            Vector3 nn = hitNormals[i];
            if (i > 0) sb.Append(" | ");
            sb.Append('c').Append(c).Append('r').Append(r)
              .Append(" p(").Append(p.x.ToString("F2")).Append(',').Append(p.y.ToString("F2")).Append(',').Append(p.z.ToString("F2")).Append(')')
              .Append(" n(").Append(nn.x.ToString("F2")).Append(',').Append(nn.y.ToString("F2")).Append(',').Append(nn.z.ToString("F2")).Append(')');
        }
        return sb.ToString();
    }

    readonly bool[] hitGroupUsed = new bool[MaxRays];

    /// <summary>
    /// 命中表面法线的分组清单（诊断用）：如 "5×(-0.00,0.00,-1.00) 5×(1.00,0.00,0.00)"——
    /// 一眼看出射线阵列是否跨面（两组法线差 90° 时，若按"全部命中"求均值会恰好落在中间 ≈45°，
    /// 这正是旧版 Facing 校验被顶掉的情形；现在改由聚类选出主面，被剔除的那组会记入 LastIgnoredCount）。
    /// </summary>
    public string GetHitNormalGroups()
    {
        int n = Mathf.Min(lastHitCount, MaxRays);
        if (n <= 0) return string.Empty;
        for (int i = 0; i < n; i++) hitGroupUsed[i] = false;

        var sb = new System.Text.StringBuilder(96);
        int shown = 0;
        for (int i = 0; i < n; i++)
        {
            if (hitGroupUsed[i]) continue;
            hitGroupUsed[i] = true;
            Vector3 a = hitNormals[i];
            int count = 1;
            for (int j = i + 1; j < n; j++)
            {
                if (hitGroupUsed[j]) continue;
                Vector3 b = hitNormals[j];
                if (Mathf.Abs(a.x - b.x) < 0.05f && Mathf.Abs(a.y - b.y) < 0.05f && Mathf.Abs(a.z - b.z) < 0.05f)
                {
                    hitGroupUsed[j] = true;
                    count++;
                }
            }
            if (shown++ > 0) sb.Append(' ');
            sb.Append(count).Append("×(")
              .Append(a.x.ToString("F2")).Append(',')
              .Append(a.y.ToString("F2")).Append(',')
              .Append(a.z.ToString("F2")).Append(')');
        }
        return sb.ToString();
    }

    /// <summary>诊断复位（每次探测开始）。</summary>
    void ResetDiagnostics()
    {
        lastFailReason = Fail.None;
        lastFacingAngle = 0f;
        lastNormalSpread = 0f;
        lastMeanAbsY = 0f;
        lastClusterShare = 0f;
        lastIgnoredCount = 0;
        lastDeviationCount = 0;
    }

    // —— 法线聚类工作区（预分配，无 GC；每次探测按命中数局部复位）——
    readonly int[] hitCluster = new int[MaxRays];                 // 各命中的簇号（-1 = 未归属）
    readonly int[] clusterHitCount = new int[MaxRays];            // 各簇命中数
    readonly Vector3[] clusterNormalSum = new Vector3[MaxRays];   // 各簇法线和
    readonly Vector3[] clusterPointSum = new Vector3[MaxRays];    // 各簇命中点和
    #endregion

    [Tooltip("视为可攀爬的层（仅探测这些层）")]
    public LayerMask climbableLayer = ~0;

    [Tooltip("底部射线起点高度（自根部上抬，避免贴地误命中）")]
    public float startHeight = 0.1f;

    [Tooltip("列数（横向排布，沿角色左右轴对称；上限 8）")]
    public int columns = 2;

    [Tooltip("行数（纵向排布，自下而上；上限 8）")]
    public int rows = 5;

    [Tooltip("行间距（纵向射线间隔）")]
    public float rowSpacing = 0.4f;

    [Tooltip("列间距（横向射线间隔，列对称于角色中轴）")]
    public float columnSpacing = 0.2f;

    [Tooltip("单条射线长度")]
    public float rayLength = 0.3f;

    [Tooltip("可攀爬的最大朝向角：角色前向与墙面法线反方向的最大夹角")]
    public float maxFacingAngle = 30f;

    [Tooltip("墙面法线 |y| 上限（竖直判定，排除斜坡/天花板）")]
    public float maxSlope = 0.25f;

    [Tooltip("法线【聚类容差】（°）：命中点法线按夹角分簇时，与簇种子夹角 ≤ 该值的命中归入同一簇（视为同一个面）。原语义（“偏离均值超此值即整帧作废”）已由“聚类 + clusterMinShare”取代")]
    public float maxNormalSpread = 45f;

    [Tooltip("最大簇的最小占比：最大簇命中数 / 总命中数 < 该值即判失败（表面碎片化/跨多个面，读数不可信）。取 0.5 = “一半命中落在同一面上就接受”——棱线/折缝处两簇各占一半时，按“与探测方向最一致的那一簇”给出稳定读数，不再整帧作废（这正是折缝处朝向来回震荡与误判脱墙的根因）")]
    public float clusterMinShare = 0.5f;

    [Tooltip("是否检测触发器碰撞体（攀爬面常做成 trigger）")]
    public bool includeTriggers = false;

    #region 预分配（上限 8 列 × 8 行，避免每帧 GC）
    const int MaxColumns = 8;
    const int MaxRows = 8;
    const int MaxRays = MaxColumns * MaxRows;
    /// <summary>方向向量平方长度下限（零向量防护）。</summary>
    const float MinDirectionSqr = 0.0001f;
    readonly Vector3[] hitPoints = new Vector3[MaxRays];   // 各命中点（预分配）
    readonly Vector3[] hitNormals = new Vector3[MaxRays];  // 各命中点表面法线（预分配）
    int lastHitCount;      // 最近一次检测收集到的命中数
    int lastTotalCount;    // 最近一次检测的总射线数（列数 × 行数）
    bool lastSucceeded;    // 最近一次检测是否通过
    Vector3 lastNormal;    // 最近一次通过的墙面法线
    Vector3 lastPoint;     // 最近一次通过的墙面锚点
    #endregion

    /// <summary>最近一次通过的墙面法线（朝向角色；仅 LastSucceeded 时有意义）。</summary>
    public Vector3 LastNormal => lastNormal;

    /// <summary>最近一次通过的墙面锚点（所选簇命中点的平均）。</summary>
    public Vector3 LastPoint => lastPoint;

    /// <summary>最近一次检测是否通过。</summary>
    public bool LastSucceeded => lastSucceeded;

    /// <summary>最近一次检测收集到的命中射线数（全部射线均已发射统计，供覆盖式判定使用）。</summary>
    public int LastHitCount => lastHitCount;

    /// <summary>最近一次检测的总射线数（列数 × 行数）。</summary>
    public int LastTotalCount => lastTotalCount;

    /// <summary>
    /// 检测角色前方是否是可攀爬的连续墙面（结果缓存于 Last* 属性）。
    /// </summary>
    /// <param name="root">角色根 Transform（射线起点基于根部世界坐标）</param>
    /// <param name="forward">角色前向（自动投影到水平面）</param>
    /// <param name="wallNormal">所选簇命中法线的归一化均值（朝向角色）</param>
    /// <param name="wallPoint">所选簇命中点的平均（墙面锚点）</param>
    public bool Evaluate(Transform root, Vector3 forward, out Vector3 wallNormal, out Vector3 wallPoint)
    {
        bool ok = TryEvaluate(root, forward, out wallNormal, out wallPoint);
        lastSucceeded = ok;
        if (ok)
        {
            lastNormal = wallNormal;
            lastPoint = wallPoint;
        }
        return ok;
    }

    bool TryEvaluate(Transform root, Vector3 forward, out Vector3 wallNormal, out Vector3 wallPoint)
    {
        wallNormal = Vector3.zero;
        wallPoint = Vector3.zero;

        int cols = Mathf.Clamp(columns, 1, MaxColumns);
        int rowCount = Mathf.Clamp(rows, 1, MaxRows);
        int total = cols * rowCount;

        ResetDiagnostics();
        Vector3 dir = Vector3.ProjectOnPlane(forward, Vector3.up);
        if (dir.sqrMagnitude < MinDirectionSqr)
        {
            lastFailReason = Fail.BadDirection;
            return false;
        }
        dir.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, dir).normalized;
        Vector3 basePos = root.position + Vector3.up * startHeight;
        QueryTriggerInteraction triggerMode = includeTriggers ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore;

        lastTotalCount = total;
        int count = CastGrid(root, dir, right, basePos, triggerMode, cols, rowCount);
        lastHitCount = count;

        // 严格语义（进入攀爬用）：任一射线未命中 → 表面不连续
        if (count < total) return false;

        return ValidateSurface(count, dir, out wallNormal, out wallPoint);
    }

    /// <summary>
    /// 覆盖式墙面检测（攀爬中持续贴墙用）：全部射线都发射并统计，不因个别射线缺失
    /// （例如头顶射线越过墙顶）立即判失败。存在命中且命中点满足几何校验即返回 true；
    /// 命中/总射线数经 out 与 Last* 暴露，是否“缺失过半”由调用方按需求判定
    /// （攀爬状态用 Values.climbWallExitMissRatio，默认缺失 ≥ 50% 才退出）。
    /// </summary>
    public bool EvaluateCoverage(Transform root, Vector3 forward, out Vector3 wallNormal, out Vector3 wallPoint,
                                 out int hitCount, out int totalCount)
    {
        bool ok = TryEvaluateCoverage(root, forward, out wallNormal, out wallPoint);
        lastSucceeded = ok;
        if (ok)
        {
            lastNormal = wallNormal;
            lastPoint = wallPoint;
        }
        hitCount = lastHitCount;
        totalCount = lastTotalCount;
        return ok;
    }

    bool TryEvaluateCoverage(Transform root, Vector3 forward, out Vector3 wallNormal, out Vector3 wallPoint)
    {
        wallNormal = Vector3.zero;
        wallPoint = Vector3.zero;

        int cols = Mathf.Clamp(columns, 1, MaxColumns);
        int rowCount = Mathf.Clamp(rows, 1, MaxRows);
        int total = cols * rowCount;

        ResetDiagnostics();
        Vector3 dir = Vector3.ProjectOnPlane(forward, Vector3.up);
        if (dir.sqrMagnitude < MinDirectionSqr)
        {
            lastFailReason = Fail.BadDirection;
            return false;
        }
        dir.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, dir).normalized;
        Vector3 basePos = root.position + Vector3.up * startHeight;
        QueryTriggerInteraction triggerMode = includeTriggers ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore;

        lastTotalCount = total;
        int count = CastGrid(root, dir, right, basePos, triggerMode, cols, rowCount);
        lastHitCount = count;

        if (count == 0) return false;
        return ValidateSurface(count, dir, out wallNormal, out wallPoint);
    }

    /// <summary>发射全部网格射线并收集命中点（不因个别未命中提前退出）。</summary>
    int CastGrid(Transform root, Vector3 dir, Vector3 right, Vector3 basePos,
                 QueryTriggerInteraction triggerMode, int cols, int rowCount)
    {
        int count = 0;
        for (int c = 0; c < cols; c++)
        {
            // 列布局：沿左右轴对称（偶数列分布于中轴两侧；奇数列含中轴）→ (c - (cols-1)/2) × columnSpacing
            float lateral = (c - (cols - 1) * 0.5f) * columnSpacing;
            Vector3 columnOrigin = basePos + right * lateral;
            for (int i = 0; i < rowCount; i++)
            {
                Vector3 origin = columnOrigin + Vector3.up * (i * rowSpacing);
                if (Physics.Raycast(origin, dir, out RaycastHit hit, rayLength, climbableLayer, triggerMode)
                    && count < MaxRays)
                {
                    hitPoints[count] = hit.point;
                    hitNormals[count] = hit.normal;
                    count++;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// 命中点法线聚类拟合 + 竖直/面向校验；通过时输出【所选面】的法线与锚点。
    ///
    /// 为什么不再用"全部命中算术平均"：射线阵列压在棱线/折缝上时，个别命中会落到相邻的【侧面】上
    /// （实测：5 条打 a −Z 面 + 5 条打该 cube 的 −X 侧面，两面相差 80°）→ 均值一下被拽偏 42.5°，
    /// "是否正对墙面"的校验于是时过时不过、角色朝向来回震荡；一旦朝向被稳住（平滑/阻尼），探头停在
    /// 棱线上就会连续失败被判脱墙。根因是"拟合在棱线处双稳态"，与朝向写入无关。
    ///
    /// 现在的做法：
    /// ① 按夹角聚类（容差 maxNormalSpread），把命中分成若干"面"（种子法、不链式并簇）；
    /// ② 选簇：命中数最多者；并列时取【与探测方向最一致】的那一簇——棱线两侧各半时读数稳定在
    ///    角色正对的那一面，不再来回翻；最大簇占比 < clusterMinShare 才判失败（真的碎片化）；
    /// ③ 法线与锚点都只由所选簇给出（贴的始终是同一面，锚点也不再被棱线另一侧拉偏）。
    /// 竖直(maxSlope)/朝向(maxFacingAngle) 两条校验语义不变，只是作用对象从"全局均值"换成"所选面"。
    /// </summary>
    bool ValidateSurface(int count, Vector3 dir, out Vector3 wallNormal, out Vector3 wallPoint)
    {
        wallNormal = Vector3.zero;
        wallPoint = Vector3.zero;
        if (count <= 0)
        {
            lastFailReason = Fail.NoHit;
            return false;
        }

        // ① 聚类：以未归属命中为种子，收拢与【种子】夹角 ≤ maxNormalSpread 的命中（只比种子、不链式传递）
        int clusterCount = 0;
        for (int i = 0; i < count; i++)
        {
            hitCluster[i] = -1;
            clusterHitCount[i] = 0;
            clusterNormalSum[i] = Vector3.zero;
            clusterPointSum[i] = Vector3.zero;
        }
        for (int i = 0; i < count; i++)
        {
            if (hitCluster[i] >= 0) continue;
            int id = clusterCount++;
            Vector3 seed = hitNormals[i];
            for (int j = i; j < count; j++)
            {
                if (hitCluster[j] >= 0) continue;
                if (Vector3.Angle(hitNormals[j], seed) > maxNormalSpread) continue;
                hitCluster[j] = id;
                clusterHitCount[id]++;
                clusterNormalSum[id] += hitNormals[j];
                clusterPointSum[id] += hitPoints[j];
            }
        }

        // ② 选簇：命中数最多；并列时取与探测方向最一致者（棱线/折缝处最常见的正是这种并列）
        int best = -1;
        for (int k = 0; k < clusterCount; k++)
        {
            if (clusterHitCount[k] <= 0) continue;
            if (best < 0) { best = k; continue; }
            if (clusterHitCount[k] > clusterHitCount[best]) { best = k; continue; }
            if (clusterHitCount[k] < clusterHitCount[best]) continue;
            if (Vector3.Dot(clusterNormalSum[k].normalized, -dir)
                > Vector3.Dot(clusterNormalSum[best].normalized, -dir)) best = k;
        }

        float share = best >= 0 ? (float)clusterHitCount[best] / count : 0f;
        lastClusterShare = share;
        lastIgnoredCount = best >= 0 ? count - clusterHitCount[best] : count;
        if (best < 0 || share < clusterMinShare)
        {
            lastFailReason = Fail.ClusterShare;   // 表面碎片化：没有一面占多数，读数不可信
            return false;
        }

        // ③ 法线与锚点都只用所选簇
        Vector3 n = clusterNormalSum[best].normalized;
        if (n.sqrMagnitude < MinDirectionSqr)
        {
            lastFailReason = Fail.NormalInvalid;
            return false;
        }
        if (Vector3.Dot(n, dir) > 0f) n = -n; // 法线统一朝向角色

        wallNormal = n;

        // 诊断：所选面 |y| 与"法线 vs 角色前向"夹角；逐条记录相对【所选法线】的偏离
        // （不属于所选簇的命中会显示成大角度，日志里能直接看到被剔除的侧面）
        lastMeanAbsY = Mathf.Abs(n.y);
        lastFacingAngle = Vector3.Angle(n, -dir);
        lastDeviationCount = Mathf.Min(count, MaxRays);
        lastNormalSpread = 0f;
        for (int i = 0; i < count; i++)
        {
            float deviation = Vector3.Angle(hitNormals[i], n);
            if (i < lastDeviationCount) lastDeviations[i] = deviation;
            if (hitCluster[i] == best && deviation > lastNormalSpread) lastNormalSpread = deviation;
        }

        // 竖直判定：所选面法线 y 接近 0
        if (Mathf.Abs(n.y) > maxSlope)
        {
            lastFailReason = Fail.Slope;
            return false;
        }

        // 面向判定：所选面法线与角色前向反向夹角 ≤ maxFacingAngle
        if (Vector3.Angle(n, -dir) > maxFacingAngle)
        {
            lastFailReason = Fail.Facing;
            return false;
        }

        wallPoint = clusterPointSum[best] / clusterHitCount[best];
        lastFailReason = Fail.None;
        return true;
    }

    #region Gizmos 绘制尺寸（m，调试专用：不参与探测逻辑）
    /// <summary>各射线起点线框球半径（m）。</summary>
    const float RayOriginGizmoRadius = 0.03f;
    /// <summary>命中点实心球半径（m）。</summary>
    const float HitPointGizmoRadius = 0.04f;
    /// <summary>命中点局部表面法线线段长度（m）。</summary>
    const float HitNormalGizmoLength = 0.15f;
    /// <summary>宏观墙面锚点线框球半径（m）。</summary>
    const float WallAnchorGizmoRadius = 0.06f;
    /// <summary>宏观拟合墙面法线线段长度（m）。</summary>
    const float WallNormalGizmoLength = 0.5f;
    #endregion

    /// <summary>
    /// 绘制探测点、射线、命中点与拟合法线；编辑模式下会实时执行检测预览。
    /// </summary>
    public void DrawGizmos(Transform root, Vector3 forward)
    {
        if (root == null) return;

        // 编辑模式下实时预览检测结果，方便调整探测参数
#if UNITY_EDITOR
        if (!Application.isPlaying)
        {
            Evaluate(root, forward, out _, out _);
        }
#endif

        Vector3 dir = Vector3.ProjectOnPlane(forward, Vector3.up);
        if (dir.sqrMagnitude < MinDirectionSqr) return;
        dir.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, dir).normalized;
        Vector3 basePos = root.position + Vector3.up * startHeight;
        int cols = Mathf.Clamp(columns, 1, MaxColumns);
        int rowCount = Mathf.Clamp(rows, 1, MaxRows);

        // 探测点 + 射线（未通过黄色，通过绿色）
        Gizmos.color = lastSucceeded ? Color.green : Color.yellow;
        for (int c = 0; c < cols; c++)
        {
            float lateral = (c - (cols - 1) * 0.5f) * columnSpacing;
            Vector3 columnOrigin = basePos + right * lateral;
            for (int i = 0; i < rowCount; i++)
            {
                Vector3 origin = columnOrigin + Vector3.up * (i * rowSpacing);
                Gizmos.DrawWireSphere(origin, RayOriginGizmoRadius);
                Gizmos.DrawLine(origin, origin + dir * rayLength);
            }
        }

        // 命中点
        if (lastHitCount > 0)
        {
            Gizmos.color = Color.green;
            for (int i = 0; i < lastHitCount; i++)
            {
                Gizmos.DrawSphere(hitPoints[i], HitPointGizmoRadius);
                Gizmos.DrawLine(hitPoints[i], hitPoints[i] + hitNormals[i] * HitNormalGizmoLength); // 局部表面法线
            }
        }

        // 宏观法线 + 墙面锚点
        if (lastSucceeded)
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(lastPoint, WallAnchorGizmoRadius);
            Gizmos.DrawLine(lastPoint, lastPoint + lastNormal * WallNormalGizmoLength);
        }
    }
}
