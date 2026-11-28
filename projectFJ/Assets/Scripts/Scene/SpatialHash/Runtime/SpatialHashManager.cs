using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// 场景侧空间哈希驱动者：
/// - 从 <see cref="EnemyManager"/> 的活体代理刷新单位快照；
/// - 复用 <see cref="UnitSpatialHash"/> 的数组，每帧只重建桶内容；
/// - 以 <see cref="rangeCenter"/> 为中心、rangeWidth × rangeLength 为长宽构建独立矩形范围；
/// - 不读取高度场边界，也不读取 BodyType / 体型表。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(1100)]
public sealed class SpatialHashManager : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Header("数据源")]
    [SerializeField] private EnemyManager source;

    [Header("范围（世界 XZ）")]
    [Tooltip("矩形中心；只取 Transform.position，旋转不参与第一版世界轴对齐网格")]
    [SerializeField] private Transform rangeCenter;

    [Tooltip("矩形 X 方向长度（米）；由使用方设置，空间哈希不自动加边距")]
    [Min(0.01f)] [SerializeField] private float rangeWidth = 220f;

    [Tooltip("矩形 Z 方向长度（米）；由使用方设置，空间哈希不自动加边距")]
    [Min(0.01f)] [SerializeField] private float rangeLength = 220f;

    [Tooltip("格子边长（米）；参数化，不写死")]
    [Min(0.01f)] [SerializeField] private float cellSize = 2f;

    [Header("单位覆盖")]
    [Tooltip("空间哈希覆盖半径 = 代理半径 × 该比例")]
    [Min(0f)] [SerializeField] private float coverageScale = 1.5f;

    [Tooltip("代理半径过小时的最小覆盖半径（米），避免零半径单位完全查不到")]
    [Min(0f)] [SerializeField] private float minCoverageRadius = 0.05f;

    [Header("调试")]
    [SerializeField] private bool drawRangeGizmo = true;

    private UnitSpatialHash hash;
    private long lastRebuildTicks;
    private bool warnedMissingSource;
    private bool warnedMissingCenter;
    private bool warnedMissingCapacity;

    /// <summary>供避障 / 命中查询使用的空间哈希；未就绪时为 null。</summary>
    public UnitSpatialHash Hash => hash;

    /// <summary>当前范围中心（只读；用于测试 / Gizmo）。</summary>
    public Vector3 RangeCenterPosition => rangeCenter != null ? rangeCenter.position : transform.position;

    /// <summary>当前范围参数（只读；用于测试 / 调试）。</summary>
    public float RangeWidth => rangeWidth;
    public float RangeLength => rangeLength;
    public float CellSize => cellSize;
    public float CoverageScale => coverageScale;

    /// <summary>最近一次 RebuildNow 的耗时（纳秒）；供基准 / Profiler 观测。</summary>
    public long LastRebuildNanoseconds =>
        lastRebuildTicks > 0
            ? (long)(lastRebuildTicks * (1e9 / System.Diagnostics.Stopwatch.Frequency))
            : 0L;

    /// <summary>最近一次 RebuildNow 的耗时（毫秒）。</summary>
    public double LastRebuildMilliseconds =>
        lastRebuildTicks > 0
            ? lastRebuildTicks * (1000.0 / System.Diagnostics.Stopwatch.Frequency)
            : 0.0;

    /// <summary>空间哈希的启动期分配是否已经完成。</summary>
    public bool IsReady => hash != null && hash.IsReady;

    private void Awake()
    {
        // 首轮用空快照完成网格、桶和单位入口数组分配；之后 Update 只刷新内容。
        RebuildNow();
    }

    private void Update()
    {
        RebuildNow();
    }

    /// <summary>
    /// 立即按当前活体和范围重建一次；测试 / 外部显式驱动使用。正常帧由 Update 自动调用。
    /// </summary>
    public bool RebuildNow()
    {
        if (!EnsureReady())
        {
            lastRebuildTicks = 0;
            return false;
        }

        long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = FillSnapshots();
        Vector3 center = rangeCenter.position;
        hash.Rebuild(
            count,
            new float3(center.x, center.y, center.z),
            rangeWidth,
            rangeLength,
            cellSize,
            coverageScale);
        lastRebuildTicks = System.Diagnostics.Stopwatch.GetTimestamp() - startTicks;
        return true;
    }

    private void OnDestroy()
    {
        hash?.Dispose();
        hash = null;
    }

    private bool EnsureReady()
    {
        if (source == null)
        {
            WarnOnce(ref warnedMissingSource, "未指派 EnemyManager：空间哈希不构建。");
            return false;
        }

        if (source.Capacity <= 0)
        {
            WarnOnce(ref warnedMissingCapacity, "EnemyManager 尚未完成容量初始化：本帧跳过空间哈希。");
            return false;
        }

        if (rangeCenter == null)
        {
            WarnOnce(ref warnedMissingCenter, "未指派 rangeCenter：空间哈希范围和查询都不可用。");
            return false;
        }

        if (hash == null || hash.Capacity != source.Capacity)
        {
            hash?.Dispose();
            hash = new UnitSpatialHash(source.Capacity);
        }

        return true;
    }

    private int FillSnapshots()
    {
        NativeArray<UnitSpatialSnapshot> buffer = hash.SnapshotBuffer;
        var agents = source.ActiveAgents;
        int count = 0;

        for (int i = 0; i < agents.Count && count < buffer.Length; i++)
        {
            EnemyProxy p = agents[i];
            if (p == null || !p.Alive || p.KillPending) continue;

            float radius = p.BodyRadius;
            if (radius <= 0f && coverageScale > 0f)
                radius = minCoverageRadius / coverageScale;
            else if (radius <= 0f)
                radius = minCoverageRadius;

            buffer[count++] = new UnitSpatialSnapshot
            {
                UnitId = p.UnitId,
                ProxySlotIndex = p.SlotIndex,
                Position = new float3(p.Position.x, p.Position.y, p.Position.z),
                Velocity = new float3(p.Velocity.x, p.Velocity.y, p.Velocity.z),
                Height = p.BodyHeight,
                Radius = radius,
            };
        }

        return count;
    }

    private void WarnOnce(ref bool warned, string message)
    {
        if (warned) return;
        warned = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(SpatialHashManager)}] {message}", this);
    }

    private void OnDrawGizmos()
    {
        if (!drawRangeGizmo || rangeCenter == null) return;

        float halfWidth = Mathf.Max(0.01f, rangeWidth) * 0.5f;
        float halfLength = Mathf.Max(0.01f, rangeLength) * 0.5f;
        Vector3 c = rangeCenter.position;

        Vector3 a = new Vector3(c.x - halfWidth, c.y, c.z - halfLength);
        Vector3 b = new Vector3(c.x + halfWidth, c.y, c.z - halfLength);
        Vector3 d = new Vector3(c.x + halfWidth, c.y, c.z + halfLength);
        Vector3 e = new Vector3(c.x - halfWidth, c.y, c.z + halfLength);

        Gizmos.color = Color.cyan;
        Gizmos.DrawLine(a, b);
        Gizmos.DrawLine(b, d);
        Gizmos.DrawLine(d, e);
        Gizmos.DrawLine(e, a);
        Gizmos.DrawLine(c, c + Vector3.up * 0.5f);
    }
}
