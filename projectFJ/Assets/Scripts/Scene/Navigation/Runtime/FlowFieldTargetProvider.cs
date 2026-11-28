using UnityEngine;

/// <summary>
/// Flow-field target identity and initial-cell source. Concrete gameplay components derive
/// from this class so the registration points at the real owner, not a detached marker.
/// </summary>
[DisallowMultipleComponent]
public abstract class FlowFieldTargetProvider : MonoBehaviour
{
    public const int UnregisteredTargetIndex = -1;

    [Header("日志")]
    [SerializeField, Tooltip("启用该目标组件及其派生类的全部日志（含警告与错误）；默认关闭。")]
    protected bool enableLogs = false;

    #region Serialized Target Identity and Configuration

    [Header("目标身份")]
    [Tooltip("All flow-field target ids. This component's identity is targetIndex in that list.")]
    [SerializeField] private FlowTargetSO targetCatalog;

    [Tooltip("-1 = 本实例明确不注册为业务 Target；>= 0 = 使用 targetCatalog 中对应下标的身份")]
    [Min(UnregisteredTargetIndex)]
    [SerializeField] private int targetIndex = UnregisteredTargetIndex;

    [Tooltip("Point used for height-field lookup. Leave empty to use this component's Transform.")]
    [SerializeField] private Transform targetPoint;

    [Header("目标查询")]
    [SerializeField, Tooltip("关闭后保持目标注册，但最终返回给 AI 的目标状态 Valid=false。")]
    private bool targetQueryEnabled = true;

    [Header("高度场吸附")]
    [Tooltip("Planar search radius used when snapping to the nearest surface (m).")]
    [Min(0.1f)] [SerializeField] private float targetSnapRadius = 3f;

    #endregion

    #region Public Identity, Cell Resolution and Validation

    public virtual FlowFieldTargetKind TargetKind { get { return FlowFieldTargetKind.Static; } }
    public FlowTargetSO TargetCatalog { get { return targetCatalog; } }
    public int TargetIndex { get { return targetIndex; } }
    public bool HasConfiguredTargetIndex { get { return targetIndex >= 0; } }
    public Transform TargetTransform { get { return targetPoint != null ? targetPoint : transform; } }
    public Vector3 TargetPosition { get { return TargetTransform.position; } }
    public float TargetSnapRadius { get { return Mathf.Max(0.01f, targetSnapRadius); } }
    public bool TargetQueryEnabled { get { return targetQueryEnabled; } }

    /// <summary>
    /// 只在最终查询结果上应用顶层开关。关闭时仅把 Valid 置为 false，
    /// 派生类结果中的 Attackable、Health 与 MaxHealth 原样保留。
    /// </summary>
    protected EnemyTargetStatus ApplyTargetQueryGate(EnemyTargetStatus status)
    {
        if (targetQueryEnabled)
            return status;

        return new EnemyTargetStatus(
            false,
            status.Attackable,
            status.Health,
            status.MaxHealth);
    }

    public void SetTargetQueryEnabled(bool enabled)
    {
        targetQueryEnabled = enabled;
    }

    public void EnableTargetQuery()
    {
        targetQueryEnabled = true;
    }

    public void DisableTargetQuery()
    {
        targetQueryEnabled = false;
    }

    public bool TryResolveTargetId(out string targetId)
    {
        targetId = null;
        if (!HasConfiguredTargetIndex || targetCatalog == null)
            return false;

        return targetCatalog.TryGetId(targetIndex, out targetId);
    }

    /// <summary>
    /// 校验目标身份配置。
    /// -1 是合法的“明确不注册”状态；只有用户声明 >= 0 时才要求目录和下标有效。
    /// </summary>
    public bool TryValidateTargetConfiguration(out string error)
    {
        error = null;
        if (targetIndex < UnregisteredTargetIndex)
        {
            error =
                $"targetIndex={targetIndex} 小于保留值 {UnregisteredTargetIndex}。" +
                " 未注册请使用 -1。";
            return false;
        }

        if (!HasConfiguredTargetIndex)
            return true;

        if (targetCatalog == null)
        {
            error = $"targetIndex={targetIndex} 已声明注册，但 targetCatalog 为空。";
            return false;
        }

        if (!targetCatalog.TryGetId(targetIndex, out string targetId) ||
            string.IsNullOrEmpty(targetId))
        {
            error =
                $"targetIndex={targetIndex} 超出 targetCatalog「{targetCatalog.name}」" +
                $"的下标范围 0..{targetCatalog.Count - 1}，或对应 id 无效。";
            return false;
        }

        return true;
    }

    /// <summary>Snap to the nearest physical surface first, then fall back to the nearest moveable cell.</summary>
    public virtual bool TryResolveTargetCell(
        ArenaHeightfield heightfield,
        int bodyType,
        out int targetCell,
        out string error)
    {
        targetCell = -1;
        error = null;
        if (heightfield == null || !heightfield.IsReady)
        {
            error = "Heightfield is not ready.";
            return false;
        }

        float snapRadius = TargetSnapRadius;
        bool found = heightfield.TrySnapNearest(
            TargetPosition, snapRadius, -1, out int nearestCell, out _);
        if (found)
        {
            int moveOffset = heightfield.MoveBitsByteOffset(bodyType);
            if (HeightfieldKernels.MoveableBit(
                    heightfield.MoveBits, moveOffset, nearestCell))
            {
                targetCell = nearestCell;
                return true;
            }
        }

        // The nearest geometric surface may be invalid for this body; use the nearest moveable fallback.
        float moveableRadius = Mathf.Max(snapRadius, heightfield.CellSpacing * 4f);
        if (heightfield.TrySnapNearest(
                TargetPosition, moveableRadius, bodyType,
                out int moveableCell, out _))
        {
            targetCell = moveableCell;
            return true;
        }

        error = string.Format(
            "position={0}, snapRadius={1:F2}m, fallbackRadius={2:F2}m, body={3}: " +
            "no moveable landing cell",
            TargetPosition, snapRadius, moveableRadius, bodyType);
        return false;
    }

    /// <summary>Read the target's current cell; nearby-surface snapping is only a fallback.</summary>
    public bool TryResolveObservedCell(
        ArenaHeightfield heightfield,
        out int cell,
        out string error)
    {
        cell = -1;
        error = null;
        if (heightfield == null || !heightfield.IsReady)
        {
            error = "Heightfield is not ready.";
            return false;
        }

        cell = heightfield.ResolveCell(
            TargetPosition.x, TargetPosition.y, TargetPosition.z);
        if (cell >= 0) return true;

        if (heightfield.TrySnapNearest(
                TargetPosition, TargetSnapRadius, -1,
                out cell, out _))
            return true;

        error = string.Format(
            "position={0}, snapRadius={1:F2}m: no surface",
            TargetPosition, TargetSnapRadius);
        cell = -1;
        return false;
    }

    protected virtual void OnValidate()
    {
        targetIndex = Mathf.Max(UnregisteredTargetIndex, targetIndex);
        targetSnapRadius = Mathf.Max(0.1f, targetSnapRadius);
        if (!TryValidateTargetConfiguration(out string error) && enableLogs)
            FlowLog.Error(true, "Flow.Error", error, this);
    }

    #endregion
}
