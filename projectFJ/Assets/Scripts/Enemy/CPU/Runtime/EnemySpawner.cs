using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;

/// <summary>一个刷新事件使用的场景生成区域。</summary>
[Serializable]
public sealed class EnemySpawnArea
{
    [SerializeField, Tooltip("生成区域的世界空间锚点。")]
    private Transform anchor;

    [SerializeField, Tooltip("世界 XZ 平面的完整矩形尺寸（米）：x = 宽，y = 深。")]
    private Vector2 size = new Vector2(20f, 20f);

    [SerializeField, Tooltip("生成矩形中心相对锚点的 XZ 偏移（米）。")]
    private Vector2 centerOffset = Vector2.zero;

    internal Transform Anchor => anchor;
    internal Vector2 Size => size;
    internal Vector2 CenterOffset => centerOffset;

    internal void ValidateValues()
    {
        size.x = Mathf.Max(0f, size.x);
        size.y = Mathf.Max(0f, size.y);
    }
}

/// <summary>由关卡流程触发一次的固定数量刷新配置。</summary>
[Serializable]
public sealed class FixedEnemySpawnBatch
{
    [SerializeField] private EnemySpawnArea spawnArea = new EnemySpawnArea();

    [SerializeField, Min(1), Tooltip("本事件固定生成的总数量。")]
    private int count = 10;

    internal EnemySpawnArea SpawnArea => spawnArea;
    internal int Count => count;

    internal void ValidateValues()
    {
        count = Mathf.Max(1, count);
        spawnArea?.ValidateValues();
    }
}

/// <summary>由关卡流程启动后按固定间隔重复出批的刷新配置。</summary>
[Serializable]
public sealed class ContinuousEnemySpawnBatch
{
    [SerializeField] private EnemySpawnArea spawnArea = new EnemySpawnArea();

    [SerializeField, Min(1), Tooltip("每个刷新间隔固定生成的数量。")]
    private int batchSize = 10;

    [SerializeField, Min(1), Tooltip("本次持续刷新总共生成多少批。")]
    private int batchCount = 1;

    [SerializeField, Min(0.01f), Tooltip("两批生成之间的固定间隔（秒）。")]
    private float intervalSeconds = 5f;

    internal EnemySpawnArea SpawnArea => spawnArea;
    internal int BatchSize => batchSize;
    internal int BatchCount => batchCount;
    internal float IntervalSeconds => intervalSeconds;

    internal void ValidateValues()
    {
        batchSize = Mathf.Max(1, batchSize);
        batchCount = Mathf.Max(1, batchCount);
        intervalSeconds = Mathf.Max(0.01f, intervalSeconds);
        spawnArea?.ValidateValues();
    }
}

/// <summary>
/// 关卡流程驱动的怪物生成执行器。固定批每触发一次形成一批请求，持续刷新启动后按间隔反复出批。
/// 两类请求共享全局存活上限；容量不足以完整容纳当前批次时原地阻塞，不拆批、不丢弃。
/// 持续刷新重复触发会保留持续计时，重置已完成批数并清空容量阻塞进度。
/// 本组件不处理按键、不绘制 HUD，启停与事件时机全部由 GameFlow / LevelFlow 维护。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(900)] // 早于 EnemyManager(1000)：本帧生成的代理可进入同一帧的导航与提交。
public class EnemySpawner : MonoBehaviour
{
    static readonly ProfilerMarker SpawnerUpdateMarker =
        new ProfilerMarker("EnemySpawner.Update");
    static readonly ProfilerMarker SpawnRequestMarker =
        new ProfilerMarker("EnemySpawner.SpawnRequest");
    static readonly ProfilerMarker ResolveSpawnPoseMarker =
        new ProfilerMarker("EnemySpawner.ResolveSpawnPose");

    #region Inspector 配置

    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）。")]
    private bool enableLogs;

    [Header("全局限制")]
    [SerializeField, Min(0), Tooltip("所有刷新事件共享的最终存活数量上限。")]
    private int maxAlive = 500;

    [Header("接线")]
    [SerializeField, Tooltip("实际创建/销毁代理的怪物管理器。")]
    private EnemyManager enemyManager;

    [SerializeField, Tooltip("生成点吸附、格解析和 Gizmo 格中心转换的数据源。")]
    private ArenaHeightfield heightfield;

    [SerializeField, Tooltip("导航 Gizmo 展开 Direct/Edge 格链的流场查询源。")]
    private FlowFieldService flowFields;

    [Header("落点规则")]
    [SerializeField, Min(1), Tooltip("每次生成最多随机尝试多少个点，以跳过不可站立区域。")]
    private int placementAttempts = 8;

    [SerializeField, Min(0f), Tooltip("高度场吸附时向最近可移动面搜索的最大水平半径（米）。")]
    private float snapSearchRadius = 3f;

    [SerializeField, Min(0f), Tooltip("最终出生位置相对高度场表面的抬高距离（米）；0 = 根位置正好贴面。")]
    private float surfaceOffset = 0.05f;

    [SerializeField, Min(0f), Tooltip("随机采样点相对生成区域中心抬高的探测高度（米），只用于选择高度场中的面。")]
    private float sampleHeightOffset = 2f;

    [Header("固定刷新一批")]
    [SerializeField]
    private List<FixedEnemySpawnBatch> fixedBatches =
        new List<FixedEnemySpawnBatch>();

    [Header("持续刷新")]
    [SerializeField]
    private List<ContinuousEnemySpawnBatch> continuousBatches =
        new List<ContinuousEnemySpawnBatch>();

    [Header("导航 Gizmo")]
    [SerializeField, Tooltip("是否读取代理 CurrentPath，并通过 FlowFieldService 展开路径格链。")]
    private bool drawNavigationGizmos = true;

    [SerializeField, Tooltip("是否绘制固定批与持续刷新使用的全部生成范围。")]
    private bool drawSpawnAreaGizmo = true;

    [SerializeField, Min(0f), Tooltip("生成范围线框高度（米），仅影响可视化。")]
    private float spawnAreaGizmoHeight = 2f;

    [SerializeField, Min(0f), Tooltip("路径格中心相对地面抬高，避免 Gizmo 被地面遮住。")]
    private float gizmoPathHeightOffset = 0.12f;

    [SerializeField, Min(0f), Tooltip("目标标记中心相对目标位置抬高。")]
    private float gizmoTargetHeightOffset = 0.8f;

    [SerializeField, Min(1), Tooltip("Scene 视图最多绘制多少只存活代理的路径。")]
    private int gizmoMaxDrawnPaths = 32;

    [SerializeField, Min(1), Tooltip("路径格采样步长；1 = 每格都画，2 = 每隔一格取点。")]
    private int gizmoPointStride = 2;

    #endregion

    #region 运行时常量、缓存与只读状态

    private struct SpawnRecord
    {
        public EnemyProxy Proxy;
        public int UnitId;
    }

    private struct FixedBatchRuntime
    {
        public bool Pending;
        public int Remaining;
    }

    private struct ContinuousBatchRuntime
    {
        public bool Active;
        public bool Pending;
        public int Remaining;
        public int CompletedBatches;
        public float Timer;
    }

    private const int MaxAliveLimit = 500;
    private const int DefaultBodyType = 0;

    // Gizmo 使用固定颜色，不开放调色参数。
    private static readonly Color FixedSpawnAreaColor = new Color(0.25f, 0.9f, 1f, 0.7f);
    private static readonly Color ContinuousSpawnAreaColor = new Color(1f, 0.58f, 0.18f, 0.75f);
    private static readonly Color DirectPathColor = new Color(0.2f, 1f, 0.35f, 0.95f);
    private static readonly Color SourcePathColor = new Color(0.15f, 0.75f, 1f, 0.95f);
    private static readonly Color HandoffPathColor = new Color(1f, 0.72f, 0.15f, 0.95f);
    private static readonly Color EdgePathColor = new Color(1f, 0.25f, 0.85f, 0.95f);
    private static readonly Color TargetPathColor = new Color(0.55f, 1f, 0.15f, 0.95f);
    private static readonly Color TargetMarkerColor = new Color(1f, 0.9f, 0.15f, 1f);

    private readonly List<SpawnRecord> spawned = new List<SpawnRecord>(256);

    // Gizmo 和流场查询都发生在主线程；这些缓冲只用于避免 Scene 重绘时反复分配。
    private readonly List<int> directPath = new List<int>(256);
    private readonly List<int> sourceLeg = new List<int>(256);
    private readonly List<int> handoffLeg = new List<int>(64);
    private readonly List<int> edgeLeg = new List<int>(128);
    private readonly List<int> targetLeg = new List<int>(256);
    private readonly HashSet<int> drawnTargetIndices = new HashSet<int>();

    private FixedBatchRuntime[] fixedRuntime = Array.Empty<FixedBatchRuntime>();
    private ContinuousBatchRuntime[] continuousRuntime =
        Array.Empty<ContinuousBatchRuntime>();
    private bool warnedNoSurface;
    private bool warnedMissingAnchor;

    public int MaxAlive => maxAlive;
    public int TrackedAliveCount
    {
        get
        {
            PruneRecords();
            return spawned.Count;
        }
    }

    #endregion

    #region Unity 生命周期

    private void Awake()
    {
        if (enemyManager == null) enemyManager = FindObjectOfType<EnemyManager>();
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>();
        if (flowFields == null) flowFields = FindObjectOfType<FlowFieldService>();

        if (enemyManager == null)
        {
            if (enableLogs) Debug.LogError($"[{nameof(EnemySpawner)}] 找不到 EnemyManager，刷怪器不可用。", this);
            enabled = false;
            return;
        }

        EnsureRuntimeStateArrays();
    }

    private void OnValidate()
    {
        maxAlive = Mathf.Clamp(maxAlive, 0, MaxAliveLimit);
        placementAttempts = Mathf.Max(1, placementAttempts);
        snapSearchRadius = Mathf.Max(0f, snapSearchRadius);
        surfaceOffset = Mathf.Max(0f, surfaceOffset);
        sampleHeightOffset = Mathf.Max(0f, sampleHeightOffset);
        spawnAreaGizmoHeight = Mathf.Max(0f, spawnAreaGizmoHeight);
        gizmoPathHeightOffset = Mathf.Max(0f, gizmoPathHeightOffset);
        gizmoTargetHeightOffset = Mathf.Max(0f, gizmoTargetHeightOffset);
        gizmoMaxDrawnPaths = Mathf.Max(1, gizmoMaxDrawnPaths);
        gizmoPointStride = Mathf.Max(1, gizmoPointStride);
        if (fixedBatches != null)
        {
            for (int i = 0; i < fixedBatches.Count; i++)
                fixedBatches[i]?.ValidateValues();
        }
        if (continuousBatches != null)
        {
            for (int i = 0; i < continuousBatches.Count; i++)
                continuousBatches[i]?.ValidateValues();
        }
    }

    private void Update()
    {
        using (SpawnerUpdateMarker.Auto())
        {
            EnsureRuntimeStateArrays();

            for (int i = 0; i < fixedRuntime.Length; i++)
            {
                if (fixedRuntime[i].Pending)
                    AdvanceFixedBatch(i);
            }

            float deltaTime = Time.deltaTime;
            for (int i = 0; i < continuousRuntime.Length; i++)
                TickContinuousBatch(i, deltaTime);
        }
    }

    #endregion

    #region 关卡流程入口

    /// <summary>
    /// 触发固定批列表中的指定事件。若该批正在等待容量，会按完整数量重新等待。
    /// </summary>
    public void TriggerFixedBatch(int eventIndex)
    {
        if (!IsValidFixedIndex(eventIndex))
            return;

        FixedEnemySpawnBatch entry = fixedBatches[eventIndex];
        fixedRuntime[eventIndex] = new FixedBatchRuntime
        {
            Pending = true,
            Remaining = entry.Count,
        };
        AdvanceFixedBatch(eventIndex);
    }

    /// <summary>
    /// 启动持续刷新；同一事件重复触发时保留计时，重置已完成批数并清空容量等待。
    /// </summary>
    public void TriggerContinuousSpawn(int eventIndex)
    {
        if (!IsValidContinuousIndex(eventIndex))
            return;

        ContinuousBatchRuntime state = continuousRuntime[eventIndex];
        if (!state.Active)
            state.Timer = 0f;

        state.Active = true;
        state.Pending = false;
        state.Remaining = 0;
        state.CompletedBatches = 0;
        continuousRuntime[eventIndex] = state;
    }

    /// <summary>停止指定持续刷新；不处理已经生成的怪物。</summary>
    public void StopContinuousSpawn(int eventIndex)
    {
        if (!IsValidContinuousIndex(eventIndex))
            return;
        continuousRuntime[eventIndex] = default;
    }

    /// <summary>停止全部持续刷新；不处理已经生成的怪物。</summary>
    public void StopAllContinuousSpawns()
    {
        for (int i = 0; i < continuousRuntime.Length; i++)
            continuousRuntime[i] = default;
    }

    #endregion

    #region 批量生成与刷怪点解析

    private void AdvanceFixedBatch(int eventIndex)
    {
        FixedEnemySpawnBatch entry = fixedBatches[eventIndex];
        FixedBatchRuntime state = fixedRuntime[eventIndex];
        SpawnRequest(entry.SpawnArea, ref state.Remaining);
        if (state.Remaining <= 0)
            state.Pending = false;
        fixedRuntime[eventIndex] = state;
    }

    private void TickContinuousBatch(int eventIndex, float deltaTime)
    {
        ContinuousBatchRuntime state = continuousRuntime[eventIndex];
        if (!state.Active)
            return;

        ContinuousEnemySpawnBatch entry = continuousBatches[eventIndex];
        if (state.Pending)
        {
            SpawnRequest(entry.SpawnArea, ref state.Remaining);
            if (state.Remaining <= 0)
                CompleteContinuousBatch(entry, ref state);
            continuousRuntime[eventIndex] = state;
            return;
        }

        state.Timer += deltaTime;
        if (state.Timer < entry.IntervalSeconds)
        {
            continuousRuntime[eventIndex] = state;
            return;
        }

        state.Pending = true;
        state.Remaining = entry.BatchSize;
        SpawnRequest(entry.SpawnArea, ref state.Remaining);
        if (state.Remaining <= 0)
            CompleteContinuousBatch(entry, ref state);
        else
        {
            // 容量等待期间不继续累积下一次间隔，避免解除阻塞后连续倾泻多批。
            state.Timer = entry.IntervalSeconds;
        }
        continuousRuntime[eventIndex] = state;
    }

    private static void CompleteContinuousBatch(
        ContinuousEnemySpawnBatch entry,
        ref ContinuousBatchRuntime state)
    {
        state.Pending = false;
        state.CompletedBatches++;
        state.Timer = 0f;
        if (state.CompletedBatches >= entry.BatchCount)
            state.Active = false;
    }

    /// <summary>
    /// 容量足够容纳整批时才生成。落点解析失败时保留剩余数量，后续帧继续尝试。
    /// </summary>
    private int SpawnRequest(EnemySpawnArea spawnArea, ref int remaining)
    {
        using var spawnRequestScope = SpawnRequestMarker.Auto();
        if (enemyManager == null || !enemyManager.isActiveAndEnabled ||
            remaining <= 0)
            return 0;

        PruneRecords();
        int effectiveMaxAlive = Mathf.Min(
            Mathf.Min(maxAlive, MaxAliveLimit),
            Mathf.Max(0, enemyManager.Capacity));
        int available = Mathf.Max(
            0,
            effectiveMaxAlive - enemyManager.ActiveCount);
        if (available < remaining)
            return 0;

        int spawnedCount = 0;
        for (int i = 0; i < remaining; i++)
        {
            bool resolved;
            Vector3 position;
            float yaw;
            using (ResolveSpawnPoseMarker.Auto())
            {
                resolved = TryResolveSpawnPose(
                    spawnArea,
                    out position,
                    out yaw);
            }
            if (!resolved)
                break;

            EnemyProxy proxy = enemyManager.Spawn(
                position,
                yaw,
                float.NaN,
                DefaultBodyType);
            if (proxy == null)
                break;

            spawned.Add(new SpawnRecord { Proxy = proxy, UnitId = proxy.UnitId });
            spawnedCount++;
        }

        remaining -= spawnedCount;
        return spawnedCount;
    }

    private bool IsValidFixedIndex(int eventIndex)
    {
        EnsureRuntimeStateArrays();
        if (fixedBatches != null &&
            eventIndex >= 0 &&
            eventIndex < fixedBatches.Count &&
            fixedBatches[eventIndex] != null)
        {
            return true;
        }

        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnemySpawner)}] 固定刷新下标 {eventIndex} 无效。",
                this);
        }
        return false;
    }

    private bool IsValidContinuousIndex(int eventIndex)
    {
        EnsureRuntimeStateArrays();
        if (continuousBatches != null &&
            eventIndex >= 0 &&
            eventIndex < continuousBatches.Count &&
            continuousBatches[eventIndex] != null)
        {
            return true;
        }

        if (enableLogs)
        {
            Debug.LogWarning(
                $"[{nameof(EnemySpawner)}] 持续刷新下标 {eventIndex} 无效。",
                this);
        }
        return false;
    }

    private void EnsureRuntimeStateArrays()
    {
        int fixedCount = fixedBatches != null ? fixedBatches.Count : 0;
        if (fixedRuntime.Length != fixedCount)
        {
            var resized = new FixedBatchRuntime[fixedCount];
            Array.Copy(
                fixedRuntime,
                resized,
                Mathf.Min(fixedRuntime.Length, resized.Length));
            fixedRuntime = resized;
        }

        int continuousCount =
            continuousBatches != null ? continuousBatches.Count : 0;
        if (continuousRuntime.Length != continuousCount)
        {
            var resized = new ContinuousBatchRuntime[continuousCount];
            Array.Copy(
                continuousRuntime,
                resized,
                Mathf.Min(continuousRuntime.Length, resized.Length));
            continuousRuntime = resized;
        }
    }

    /// <summary>杀死最近一具由本刷怪器生成、仍存活且尚未进入交割的怪物。</summary>
    public bool KillOneSpawned()
    {
        PruneRecords();
        for (int i = spawned.Count - 1; i >= 0; i--)
        {
            EnemyProxy proxy = spawned[i].Proxy;
            if (proxy == null || !proxy.Alive || proxy.KillPending) continue;
            enemyManager.Kill(proxy);
            return true;
        }
        return false;
    }

    /// <summary>给本刷怪器生成且仍存活的全部怪物打死亡标记。</summary>
    public int KillAllSpawned()
    {
        PruneRecords();
        int killed = 0;
        for (int i = 0; i < spawned.Count; i++)
        {
            EnemyProxy proxy = spawned[i].Proxy;
            if (proxy == null || !proxy.Alive || proxy.KillPending) continue;
            enemyManager.Kill(proxy);
            killed++;
        }
        return killed;
    }

    private bool TryResolveSpawnPose(
        EnemySpawnArea spawnArea,
        out Vector3 position,
        out float yaw)
    {
        position = default;
        yaw = 0f;

        if (heightfield == null || !heightfield.IsReady)
        {
            if (!warnedNoSurface)
            {
                warnedNoSurface = true;
                if (enableLogs) Debug.LogWarning(
                    $"[{nameof(EnemySpawner)}] ArenaHeightfield 未就绪：" +
                    "刷怪器不会退回到物理地面生成。", this);
            }
            return false;
        }

        if (!TryResolveSpawnAreaCenter(spawnArea, out Vector3 center))
        {
            if (!warnedMissingAnchor)
            {
                warnedMissingAnchor = true;
                if (enableLogs)
                {
                    Debug.LogWarning(
                        $"[{nameof(EnemySpawner)}] 存在未指定 Anchor 的生成区域。",
                        this);
                }
            }
            return false;
        }

        int attempts = Mathf.Max(1, placementAttempts);
        Vector3 candidate = default;
        bool snapped = false;
        for (int attempt = 0; attempt < attempts && !snapped; attempt++)
        {
            candidate = SampleSpawnCandidate(spawnArea, center);
            snapped = heightfield.TrySnapNearest(
                candidate,
                Mathf.Max(0.1f, snapSearchRadius),
                DefaultBodyType,
                out int _,
                out candidate);

            if (snapped && !IsInsideSpawnArea(spawnArea, center, candidate))
                snapped = false;
        }

        if (!snapped)
        {
            if (!warnedNoSurface)
            {
                warnedNoSurface = true;
                if (enableLogs) Debug.LogWarning(
                    $"[{nameof(EnemySpawner)}] 在生成范围内连续尝试 {attempts} 次仍找不到" +
                    "该体型可移动的高度场面。请检查生成范围与吸附半径。", this);
            }
            return false;
        }

        warnedNoSurface = false;
        warnedMissingAnchor = false;
        position = candidate + Vector3.up * surfaceOffset;
        yaw = UnityEngine.Random.Range(0f, 360f);
        return true;
    }

    /// <summary>
    /// 在世界 XZ 的矩形生成范围内采样一个候选点。y 只用于让高度场在多层中选中合适的面，
    /// 最终三个坐标都来自 TrySnapNearest，不会直接拿候选 y 出生。
    /// </summary>
    private Vector3 SampleSpawnCandidate(
        EnemySpawnArea spawnArea,
        Vector3 center)
    {
        Vector2 size = spawnArea.Size;
        Vector2 half = size * 0.5f;

        return center + new Vector3(
            UnityEngine.Random.Range(-half.x, half.x),
            sampleHeightOffset,
            UnityEngine.Random.Range(-half.y, half.y));
    }

    /// <summary>吸附可能把采样点拉回范围外，因此最终候选必须再次经过矩形范围校验。</summary>
    private static bool IsInsideSpawnArea(
        EnemySpawnArea spawnArea,
        Vector3 center,
        Vector3 candidate)
    {
        Vector2 size = spawnArea.Size;
        float halfX = Mathf.Max(0f, size.x) * 0.5f;
        float halfZ = Mathf.Max(0f, size.y) * 0.5f;
        return candidate.x >= center.x - halfX &&
               candidate.x <= center.x + halfX &&
               candidate.z >= center.z - halfZ &&
               candidate.z <= center.z + halfZ;
    }

    private static bool TryResolveSpawnAreaCenter(
        EnemySpawnArea spawnArea,
        out Vector3 center)
    {
        center = default;
        if (spawnArea == null || spawnArea.Anchor == null)
            return false;

        Vector2 offset = spawnArea.CenterOffset;
        center = spawnArea.Anchor.position + new Vector3(offset.x, 0f, offset.y);
        return true;
    }

    #endregion

    #region 导航 Gizmo

    private void OnDrawGizmos()
    {
        DrawSpawnAreaGizmos();
        DrawTrackedNavigationGizmos();
    }

    /// <summary>绘制两套刷新列表使用的全部生成范围。</summary>
    private void DrawSpawnAreaGizmos()
    {
        if (!drawSpawnAreaGizmo)
            return;

        if (fixedBatches != null)
        {
            for (int i = 0; i < fixedBatches.Count; i++)
            {
                FixedEnemySpawnBatch entry = fixedBatches[i];
                if (entry != null)
                    DrawSpawnAreaGizmo(entry.SpawnArea, FixedSpawnAreaColor);
            }
        }

        if (continuousBatches != null)
        {
            for (int i = 0; i < continuousBatches.Count; i++)
            {
                ContinuousEnemySpawnBatch entry = continuousBatches[i];
                if (entry != null)
                    DrawSpawnAreaGizmo(entry.SpawnArea, ContinuousSpawnAreaColor);
            }
        }
    }

    private void DrawSpawnAreaGizmo(EnemySpawnArea spawnArea, Color color)
    {
        if (!TryResolveSpawnAreaCenter(spawnArea, out Vector3 center))
            return;

        Vector2 size = spawnArea.Size;
        float width = Mathf.Max(0f, size.x);
        float depth = Mathf.Max(0f, size.y);
        float height = Mathf.Max(0f, spawnAreaGizmoHeight);
        center.y += height * 0.5f;

        Gizmos.color = color;
        Gizmos.DrawWireCube(
            center,
            new Vector3(width, Mathf.Max(0.01f, height), depth));
    }

    /// <summary>
    /// 逐只读取代理的最终高层 Path，并通过 FlowFieldService 的正式查询接口展开格链。
    /// 这里不读取 Utility 候选或评分，也不根据速度方向补线。
    /// </summary>
    private void DrawTrackedNavigationGizmos()
    {
        if (!drawNavigationGizmos || !Application.isPlaying || heightfield == null ||
            flowFields == null || !heightfield.IsReady || !flowFields.IsReady)
            return;

        int maxPaths = Mathf.Max(1, gizmoMaxDrawnPaths);
        int drawnPaths = 0;
        drawnTargetIndices.Clear();
        for (int i = 0; i < spawned.Count && drawnPaths < maxPaths; i++)
        {
            SpawnRecord record = spawned[i];
            EnemyProxy proxy = record.Proxy;
            if (proxy == null || proxy.UnitId != record.UnitId ||
                !proxy.Alive || proxy.KillPending)
                continue;

            EnemyAIPath path = proxy.CurrentPath;
            if (!path.HasValue ||
                !flowFields.TryGetTargetInfo(
                    path.TargetIndex, out FlowFieldTargetInfo targetInfo))
                continue;

            if (drawnTargetIndices.Add(path.TargetIndex))
                DrawTargetMarker(targetInfo, proxy.BodyType);
            if (!TryResolvePathStartCell(
                    proxy.WorldPosition, proxy.BodyType, out int startCell))
                continue;

            bool built;
            if (path.HasEdge)
            {
                built = flowFields.TryBuildSegmentedPath(
                    targetInfo.TargetId,
                    path.EdgeBandId,
                    proxy.BodyType,
                    startCell,
                    sourceLeg,
                    handoffLeg,
                    edgeLeg,
                    targetLeg,
                    out _,
                    out _,
                    out _,
                    out _);
                if (!built)
                {
                    // Edge 尚未形成时仍要显示“先到 Source 格”的半程路线。
                    built = flowFields.TryBuildFieldPath(
                        path.EdgeBandId,
                        proxy.BodyType,
                        FlowFieldKind.Source,
                        startCell,
                        sourceLeg);
                    if (built)
                    {
                        DrawCellPath(
                            sourceLeg, SourcePathColor);
                        drawnPaths++;
                        continue;
                    }
                }
            }
            else
            {
                built = flowFields.TryBuildFieldPath(
                    targetInfo.TargetId,
                    proxy.BodyType,
                    FlowFieldKind.Direct,
                    startCell,
                    directPath);
            }

            if (!built) continue;

            if (path.HasEdge)
            {
                DrawCellPath(
                    sourceLeg, SourcePathColor);
                DrawCellPath(
                    handoffLeg, HandoffPathColor);
                DrawCellPath(
                    edgeLeg, EdgePathColor);
                DrawCellPath(
                    targetLeg, TargetPathColor);
            }
            else
            {
                DrawCellPath(
                    directPath, DirectPathColor);
            }
            drawnPaths++;
        }
    }

    /// <summary>目标标记来自流场注册目标；即使路线暂时不可达，也能看到 AI 当前选中的目标。</summary>
    private void DrawTargetMarker(
        in FlowFieldTargetInfo targetInfo,
        int bodyType)
    {
        Vector3 position;
        if (targetInfo.TargetSource != null)
        {
            position = targetInfo.TargetSource.TargetPosition;
        }
        else if (!flowFields.TryGetTargetCell(
                     targetInfo.TargetIndex, bodyType,
                     out int targetCell))
        {
            return;
        }
        else
        {
            position = CellToWorld(targetCell);
        }

        Vector3 markerCenter =
            position + Vector3.up * Mathf.Max(0f, gizmoTargetHeightOffset);
        Gizmos.color = TargetMarkerColor;
        Gizmos.DrawWireSphere(markerCenter, 0.35f);
        Gizmos.DrawLine(
            markerCenter + Vector3.left * 0.55f,
            markerCenter + Vector3.right * 0.55f);
        Gizmos.DrawLine(
            markerCenter + Vector3.back * 0.55f,
            markerCenter + Vector3.forward * 0.55f);
        Gizmos.DrawLine(
            markerCenter + Vector3.down * 0.55f,
            markerCenter + Vector3.up * 0.55f);
    }

    /// <summary>
    /// 将流场返回的格链转换为世界空间线段。只画格心，不连接代理每帧变化的位置；
    /// 后者会在选中格边界附近反复改变短线段，看起来像路径自身抖动。
    /// </summary>
    private void DrawCellPath(
        List<int> cells,
        Color color)
    {
        if (cells == null || cells.Count == 0) return;

        Gizmos.color = color;
        int stride = Mathf.Max(1, gizmoPointStride);
        Vector3 previous = Vector3.zero;
        bool hasPrevious = false;

        for (int i = 0; i < cells.Count; i++)
        {
            bool isEndpoint = i == 0 || i == cells.Count - 1;
            if (!isEndpoint && i % stride != 0)
                continue;

            Vector3 current = CellToWorld(cells[i]);
            if (hasPrevious)
                Gizmos.DrawLine(previous, current);
            previous = current;
            hasPrevious = true;
        }

        if (hasPrevious)
            Gizmos.DrawSphere(previous, 0.07f);
    }

    private Vector3 CellToWorld(int cellId)
    {
        HeightfieldGeometry geometry = heightfield.Geometry;
        Vector3 position = FlowFieldSourceBuilder.CellWorld(
            heightfield,
            cellId,
            geometry.slotCapacity,
            geometry);
        position.y += Mathf.Max(0f, gizmoPathHeightOffset);
        return position;
    }

    /// <summary>
    /// 与 AI 的起点解析保持一致：先按世界位置向下采样表面并校验体型可移动位，
    /// 失败后再退化为最近可移动面吸附。
    /// </summary>
    private bool TryResolvePathStartCell(
        Vector3 worldPosition,
        int bodyType,
        out int cellId)
    {
        cellId = -1;
        if (heightfield == null || !heightfield.IsReady ||
            bodyType < 0 || bodyType >= heightfield.BodyTypeCount)
            return false;

        float surfaceY = heightfield.SampleHeight(
            worldPosition.x, worldPosition.y, worldPosition.z);
        if (!float.IsNaN(surfaceY))
        {
            cellId = heightfield.ResolveCell(
                worldPosition.x, surfaceY, worldPosition.z);
            if (cellId >= 0 &&
                HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits,
                    heightfield.MoveBitsByteOffset(bodyType),
                    cellId))
                return true;
        }

        float snapRadius = Mathf.Max(
            heightfield.CellSpacing,
            snapSearchRadius);
        return heightfield.TrySnapNearest(
            worldPosition, snapRadius, bodyType, out cellId, out _);
    }

    #endregion

    #region 刷怪记录生命周期

    private void PruneRecords()
    {
        for (int i = spawned.Count - 1; i >= 0; i--)
        {
            SpawnRecord record = spawned[i];
            EnemyProxy proxy = record.Proxy;
            bool valid = proxy != null &&
                         proxy.UnitId == record.UnitId &&
                         (proxy.Alive || proxy.KillPending);
            if (!valid) spawned.RemoveAt(i);
        }
    }

    #endregion
}
