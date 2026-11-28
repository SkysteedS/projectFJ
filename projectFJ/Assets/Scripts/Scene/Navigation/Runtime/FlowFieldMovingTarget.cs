using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 移动目标提交器。低频采样真实目标格，以固定提交锚点做空间死区与高度层判定；
/// 只有跨阈值、跨槽层或失效/恢复时才向流场提交新版本。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(240)]
public abstract class FlowFieldMovingTarget : FlowFieldTargetProvider
{
    #region Serialized Configuration and Runtime State

    [Serializable]
    private struct SubmittedAnchor
    {
        public int CellId;
        public int Version;
        public float SubmittedAt;
    }

    [Header("引用")]
    [SerializeField] private FlowFieldService flowFields;
    [SerializeField] private ArenaHeightfield heightfield;

    [Header("提交锚点")]
    [Tooltip("目标当前位置采样间隔（秒）")]
    [Min(0.05f)] [SerializeField] private float sampleIntervalSeconds = 0.5f;

    [Tooltip("Allowed no-commit hex-ring radius around the last committed anchor; submit at radius + 1")]
    [Min(1)] [SerializeField] private int commitRingRadius = 8;

    [Tooltip("同一槽层内的高度突变达到此值也立即提交（m）")]
    [Min(0.05f)] [SerializeField] private float heightDeltaCommitMeters = 0.5f;

    [Tooltip("无法解析目标时保留旧锚点的宽限时间；超时后提交无效状态")]
    [Min(0f)] [SerializeField] private float invalidGraceSeconds = 0.5f;

    [Header("Gizmos")]
    [SerializeField] private bool showGizmos = true;
    [SerializeField] private bool showObservedCell = true;
    [SerializeField] private bool showCommitRing = true;
    [Range(1, 32)] [SerializeField] private int submitHistoryCount = 8;
    [SerializeField] private float markerRadius = 0.16f;
    [SerializeField] private Color committedColor = new Color(0.1f, 1f, 0.85f, 1f);
    [SerializeField] private Color observedColor = new Color(1f, 0.75f, 0.1f, 1f);
    [SerializeField] private Color historyColor = new Color(0.2f, 0.8f, 1f, 1f);
    [SerializeField] private Color ringColor = new Color(0.15f, 0.9f, 1f, 0.55f);

    [Header("Logging")]
    [SerializeField] private bool logSubmissions;

    private readonly List<SubmittedAnchor> submitHistory = new List<SubmittedAnchor>(16);
    private static readonly int[] RingDq = { 1, 1, 0, -1, -1, 0 };
    private static readonly int[] RingDr = { 0, -1, -1, 0, 1, 1 };
    private int committedAnchorCell = -1;
    private int observedCell = -1;
    private int targetVersion;
    private int lastSubmittedCell = -1;
    private int lastSubmittedVersion;
    private float nextSampleTime;
    private float invalidSince = -1f;
    private string lastResolveError;
    private bool initialized;
    private bool warnedMissingReferences;

    #endregion

    #region Public Identity, Sampling and Lifecycle

    public int CommittedAnchorCell { get { return committedAnchorCell; } }
    public int ObservedCell { get { return observedCell; } }
    public int TargetVersion { get { return targetVersion; } }
    public int LastSubmittedCell { get { return lastSubmittedCell; } }
    public int LastSubmittedVersion { get { return lastSubmittedVersion; } }
    public override FlowFieldTargetKind TargetKind
    {
        get { return FlowFieldTargetKind.Dynamic; }
    }

    protected virtual void OnEnable()
    {
        initialized = false;
        observedCell = -1;
        invalidSince = -1f;
    }

    protected virtual void OnDisable()
    {
        if (!Application.isPlaying || !initialized ||
            committedAnchorCell < 0 || flowFields == null)
            return;
        SubmitCell(-1, "disabled");
    }

    protected virtual void Start()
    {
        initialized = TryInitializeAnchor();
    }

    protected virtual void LateUpdate()
    {
        if (!initialized)
        {
            initialized = TryInitializeAnchor();
            if (!initialized) return;
        }
        if (Time.time < nextSampleTime) return;

        nextSampleTime = Time.time + Mathf.Max(0.05f, sampleIntervalSeconds);
        if (!CacheReferences()) return;

        if (!TryResolveObservedCell(heightfield, out int currentCell, out lastResolveError))
        {
            observedCell = -1;
            if (invalidSince < 0f) invalidSince = Time.time;
            if (committedAnchorCell >= 0 &&
                Time.time - invalidSince >= Mathf.Max(0f, invalidGraceSeconds))
                SubmitCell(-1, "target-invalid");
            return;
        }

        observedCell = currentCell;
        invalidSince = -1f;
        if (committedAnchorCell < 0)
        {
            SubmitCell(currentCell, "target-recovered");
            return;
        }

        int k = heightfield.Geometry.slotCapacity;
        int observedSlot = HeightfieldKernels.SlotOf(currentCell, k);
        int anchorSlot = HeightfieldKernels.SlotOf(committedAnchorCell, k);
        Vector3 anchorWorld = FlowFieldSourceBuilder.CellWorld(
            heightfield, committedAnchorCell, k, heightfield.Geometry);
        Vector3 observedWorld = FlowFieldSourceBuilder.CellWorld(
            heightfield, currentCell, k, heightfield.Geometry);
        float heightDelta = Mathf.Abs(observedWorld.y - anchorWorld.y);
        int observedColumn = HeightfieldKernels.ColOf(currentCell, k);
        int anchorColumn = HeightfieldKernels.ColOf(committedAnchorCell, k);
        int observedRow = HeightfieldKernels.PlayableRowOf(
            observedColumn, heightfield.Geometry.columnsPerRow);
        int anchorRow = HeightfieldKernels.PlayableRowOf(
            anchorColumn, heightfield.Geometry.columnsPerRow);
        int observedQ = HeightfieldKernels.AxialQ(
            observedRow,
            HeightfieldKernels.PlayableColOf(
                observedColumn, heightfield.Geometry.columnsPerRow));
        int anchorQ = HeightfieldKernels.AxialQ(
            anchorRow,
            HeightfieldKernels.PlayableColOf(
                anchorColumn, heightfield.Geometry.columnsPerRow));
        int ringDistance = HexRingDistance(
            anchorQ, anchorRow, observedQ, observedRow);

        if (observedSlot != anchorSlot)
        {
            SubmitCell(currentCell, "layer-changed");
        }
        else if (heightDelta >= Mathf.Max(0.05f, heightDeltaCommitMeters))
        {
            SubmitCell(currentCell, "height-changed");
        }
        // Radius N means distance 0..N is the dead zone; only leaving it submits.
        else if (ringDistance > Mathf.Max(1, commitRingRadius))
        {
            SubmitCell(currentCell, "ring-exceeded");
        }
    }

    private bool TryInitializeAnchor()
    {
        if (!CacheReferences()) return false;
        if (!TryResolveObservedCell(heightfield, out int initialCell, out lastResolveError))
        {
            invalidSince = Time.time;
            return false;
        }

        committedAnchorCell = initialCell;
        observedCell = initialCell;
        invalidSince = -1f;
        nextSampleTime = Time.time + Mathf.Max(0.05f, sampleIntervalSeconds);
        return true;
    }

    private bool CacheReferences()
    {
        if (flowFields == null) flowFields = FindObjectOfType<FlowFieldService>();
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>();
        bool ready = flowFields != null && heightfield != null && heightfield.IsReady;
        if (!ready && !warnedMissingReferences)
        {
            warnedMissingReferences = true;
            if (enableLogs) FlowLog.Warning(enableLogs,
                "Flow.Warning",
                "Moving target is missing FlowFieldService or ArenaHeightfield.", this);
        }
        else if (ready)
        {
            warnedMissingReferences = false;
        }
        return ready;
    }

    #endregion

    #region Submission, Validation and Gizmos

    private void SubmitCell(int cellId, string reason)
    {
        int nextVersion = targetVersion + 1;
        if (!flowFields.SubmitTargetCell(this, cellId, nextVersion)) return;

        targetVersion = nextVersion;
        lastSubmittedCell = cellId;
        lastSubmittedVersion = targetVersion;
        if (cellId >= 0)
        {
            committedAnchorCell = cellId;
            submitHistory.Add(new SubmittedAnchor
            {
                CellId = cellId,
                Version = targetVersion,
                SubmittedAt = Time.time,
            });
            int maxHistory = Mathf.Max(1, submitHistoryCount);
            if (submitHistory.Count > maxHistory)
                submitHistory.RemoveRange(0, submitHistory.Count - maxHistory);
        }
        else
        {
            committedAnchorCell = -1;
        }

        if (logSubmissions)
        {
            if (enableLogs) FlowLog.Detail(enableLogs, "Flow.Target.Submit", string.Format(
                "v={0} cell={1} reason={2}",
                targetVersion, cellId, reason), this);
        }
    }

    private void OnDrawGizmos()
    {
        DrawRuntimeGizmos(false);
    }

    private void OnDrawGizmosSelected()
    {
        DrawRuntimeGizmos(true);
    }

    private void DrawRuntimeGizmos(bool selected)
    {
        if (!showGizmos) return;
        if (heightfield == null) heightfield = FindObjectOfType<ArenaHeightfield>();
        if (heightfield == null || !heightfield.IsReady) return;

        int k = heightfield.Geometry.slotCapacity;
        if (submittedHistoryShouldDraw())
        {
            for (int i = 0; i < submitHistory.Count; i++)
            {
                SubmittedAnchor entry = submitHistory[i];
                float age01 = submitHistory.Count <= 1
                    ? 1f
                    : i / (float)(submitHistory.Count - 1);
                Color color = historyColor;
                color.a *= Mathf.Lerp(0.2f, 0.9f, age01);
                DrawCell(entry.CellId, color, k);
            }
        }

        if (committedAnchorCell >= 0)
            DrawCell(committedAnchorCell, committedColor, k);
        if (showObservedCell && observedCell >= 0 && observedCell != committedAnchorCell)
            DrawCell(observedCell, observedColor, k);

        if (committedAnchorCell >= 0 && observedCell >= 0)
        {
            Vector3 anchor = FlowFieldSourceBuilder.CellWorld(
                heightfield, committedAnchorCell, k, heightfield.Geometry);
            Vector3 observed = FlowFieldSourceBuilder.CellWorld(
                heightfield, observedCell, k, heightfield.Geometry);
            Gizmos.color = observedColor;
            Gizmos.DrawLine(anchor + Vector3.up * 0.08f, observed + Vector3.up * 0.08f);
        }

        if (showCommitRing && committedAnchorCell >= 0)
            DrawRingBoundary(committedAnchorCell, k, Mathf.Max(1, commitRingRadius));

#if UNITY_EDITOR
        if (selected && committedAnchorCell >= 0)
        {
            Vector3 labelAt = FlowFieldSourceBuilder.CellWorld(
                heightfield, committedAnchorCell, k, heightfield.Geometry) +
                Vector3.up * (heightfield.CellSpacing * 0.9f);
            UnityEditor.Handles.Label(labelAt,
                string.Format("flow target v{0}\ncell {1}", targetVersion, committedAnchorCell));
        }
#endif
    }

    private bool submittedHistoryShouldDraw()
    {
        return submitHistoryCount > 0 && submitHistory.Count > 0;
    }

    private static int HexRingDistance(int aq, int ar, int bq, int br)
    {
        int dq = bq - aq;
        int dr = br - ar;
        return (Mathf.Abs(dq) + Mathf.Abs(dr) + Mathf.Abs(dq + dr)) / 2;
    }

    private void DrawCell(int cellId, Color color, int slotCapacity)
    {
        if (cellId < 0) return;
        Vector3 center = FlowFieldSourceBuilder.CellWorld(
            heightfield, cellId, slotCapacity, heightfield.Geometry);
        Gizmos.color = color;
        Gizmos.DrawSphere(center + Vector3.up * 0.04f, Mathf.Max(0.02f, markerRadius));
        DrawHex(center + Vector3.up * 0.02f, heightfield.CellSpacing * 0.46f, color);
    }

    private static void DrawHex(Vector3 center, float radius, Color color)
    {
        Gizmos.color = color;
        Vector3 previous = Vector3.zero;
        for (int i = 0; i <= 6; i++)
        {
            float angle = (30f + i * 60f) * Mathf.Deg2Rad;
            Vector3 point = center + new Vector3(
                Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
            if (i > 0) Gizmos.DrawLine(previous, point);
            previous = point;
        }
    }

    private void DrawRingBoundary(int anchorCell, int slotCapacity, int ringRadius)
    {
        int anchorColumn = HeightfieldKernels.ColOf(anchorCell, slotCapacity);
        int anchorRow = HeightfieldKernels.PlayableRowOf(
            anchorColumn, heightfield.Geometry.columnsPerRow);
        int anchorQ = HeightfieldKernels.AxialQ(
            anchorRow,
            HeightfieldKernels.PlayableColOf(
                anchorColumn, heightfield.Geometry.columnsPerRow));
        Vector3 anchorWorld = FlowFieldSourceBuilder.CellWorld(
            heightfield, anchorCell, slotCapacity, heightfield.Geometry);
        Vector2 origin = heightfield.OriginXZ;
        Gizmos.color = ringColor;
        Vector3 first = default;
        Vector3 previous = default;
        for (int i = 0; i < 6; i++)
        {
            int row = anchorRow + RingDr[i] * ringRadius;
            int q = anchorQ + RingDq[i] * ringRadius;
            int column = HeightfieldKernels.OffsetColumn(row, q);
            var xz = HeightfieldKernels.ColumnCenterXZ(
                row, column, origin.x, origin.y,
                heightfield.CellSpacing, heightfield.RowPitch);
            Vector3 point = new Vector3(xz.x, anchorWorld.y + 0.03f, xz.y);
            if (i == 0) first = point;
            else Gizmos.DrawLine(previous, point);
            previous = point;
        }
        Gizmos.DrawLine(previous, first);
    }

    protected override void OnValidate()
    {
        base.OnValidate();
        sampleIntervalSeconds = Mathf.Max(0.05f, sampleIntervalSeconds);
        commitRingRadius = Mathf.Max(1, commitRingRadius);
        heightDeltaCommitMeters = Mathf.Max(0.05f, heightDeltaCommitMeters);
        invalidGraceSeconds = Mathf.Max(0f, invalidGraceSeconds);
    }

    #endregion
}
