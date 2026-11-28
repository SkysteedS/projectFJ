using System;
using UnityEngine;

#region Enumerations and Transition Rules

/// <summary>目标格的变化来源。策略由外部 provider 决定，流场只接收离散目标格。</summary>
public enum FlowFieldTargetKind
{
    Static,
    Dynamic,
}

/// <summary>源格搜索方向，与 FlowFieldSourceBuilder 的初始化口径一致。</summary>
public enum FlowSourceDirectionMode
{
    WorldDirection,
    EdgeNormalRight,
    EdgeNormalLeft,
}

/// <summary>推导 Source 场终止源格时使用的源格优先级排序方式。</summary>
public enum FlowSourcePriorityMode
{
    Lexicographic,
    IntegerWeighted,
}

public enum FlowFieldState
{
    Uninitialized,
    Building,
    Ready,
    NoTarget,
    NoSource,
    Failed,
}

public enum FlowFieldKind
{
    Direct,
    Source,
}

public enum FlowTransitionRule
{
    BothEndsMoveable = 0,
    LandingMoveableOnly = 1,
}

#endregion

#region Serialized Target and Edge-Band Definitions

/// <summary>一个 Direct 目标场注册项：目标 + 体型。</summary>
[Serializable]
public sealed class FlowFieldTargetDefinition
{
    [Header("目标")]
    [Tooltip("目标提供器；静态/动态类型与目标参数由组件决定")]
    public FlowFieldTargetProvider targetSource;

    // 兼容 2026-10-26 之前只引用 Transform 的旧场景。
    [HideInInspector]
    public Transform target;

    [HideInInspector]
    public string targetId;

    [HideInInspector]
    public FlowFieldTargetKind targetKind = FlowFieldTargetKind.Static;

    [Tooltip("体型下标，对应 HeightfieldBodyTypesSO 与 moveBits 段")]
    [Min(0)] public int bodyType;

    [HideInInspector]
    public float targetSnapRadius = 3f;

    [Header("通行规则")]
    [Tooltip("BothEndsMoveable：两端都可移动；LandingMoveableOnly：只要求高差/掩码合法且落点可移动")]
    public FlowTransitionRule transitionRule = FlowTransitionRule.BothEndsMoveable;

    [Header("跨格落")]
    public bool useFallHops = true;
    [Tooltip("最终可站立落点相对跨格落起点至少要下降的世界高度（m）；与台阶高度独立。")]
    [Min(0f)] public float fallHopMinDropHeight = 1f;
    [Min(0f)] public float fallHopMaxDistance = 4f;
    [Tooltip("关闭后不再检查 fallHopMinDropHeight。")]
    public bool fallHopNeedsDrop = true;

    public string ResolveId(int index)
    {
        if (targetSource != null)
            return targetSource.TryResolveTargetId(out string providerId)
                ? providerId
                : null;
        if (!string.IsNullOrEmpty(targetId)) return targetId.Trim();
        return target != null ? "legacy-target#" + index : null;
    }

    public int ResolveTargetIndex()
    {
        return targetSource != null ? targetSource.TargetIndex : -1;
    }

    public FlowFieldTargetKind ResolveTargetKind()
    {
        return targetSource != null ? targetSource.TargetKind : targetKind;
    }

    public Transform ResolveTargetTransform()
    {
        return targetSource != null ? targetSource.TargetTransform : target;
    }

    public bool HasTargetSource()
    {
        return targetSource != null || target != null;
    }
}

/// <summary>一个 EdgeIngress 源格场注册项：边缘带 + 体型。</summary>
[Serializable]
public sealed class FlowFieldEdgeBandDefinition
{
    [Header("AI 查询筛选")]
    [Tooltip("关闭后 AI 枚举到该注册项时直接跳过；不影响 Edge 身份、源格场或边缘带数据。")]
    public bool aiQueryEnabled = true;

    [Header("边缘带身份")]
    [Tooltip("稳定、唯一、英文的边缘带 id；同一 id 可按不同体型分别注册")]
    public string edgeBandId = "Edge";

    [Tooltip("体型下标，对应 HeightfieldBodyTypesSO 与 moveBits 段")]
    [Min(0)] public int bodyType;

    [Header("通行规则")]
    public FlowTransitionRule transitionRule = FlowTransitionRule.BothEndsMoveable;

    [Header("边缘带 / 源格")]
    [Tooltip("边缘带起点")]
    public Transform edgeFrom;

    [Tooltip("边缘带终点；为空时边缘带退化为单点")]
    public Transform edgeTo;

    [Tooltip("沿边缘带的采样间距（m）；0 = 使用格心间距")]
    [Min(0f)] public float edgeSampleStep;

    [Tooltip("边缘带采样点吸附半径（m）")]
    [Min(0.1f)] public float edgeSnapRadius = 3f;

    [Tooltip("寻找第一圈源候选的最大搜索圈数")]
    [Range(1, 24)] public int sourceFirstSearchRings = 8;

    [Tooltip("从首圈开始继续收集的总圈数")]
    [Range(1, 8)] public int sourceBandRingCount = 3;

    [Tooltip("边缘最低顶面 - 源格顶面 ≥ 此值")]
    [Min(0f)] public float sourceDropThreshold;

    [Tooltip("源格到边缘带连通判定使用的有界 BFS 列圈半径")]
    [Range(1, 32)] public int connectedSearchRings = 6;

    [Header("源格搜索方向")]
    public bool limitSourceSearchDirection;
    public Vector3 sourceSearchDirection = Vector3.forward;
    public FlowSourceDirectionMode sourceDirectionMode = FlowSourceDirectionMode.EdgeNormalRight;
    [Range(0f, 180f)] public float sourceSearchHalfAngleDegrees = 45f;

    [Header("终止源格优先级")]
    [Tooltip("仅用于未连通阶段推导终止源格；同档源格不互相导航")]
    public FlowSourcePriorityMode sourcePriorityMode = FlowSourcePriorityMode.Lexicographic;
    [Min(0)] public int sourceHeightWeight = 1;
    [Min(0)] public int sourceRimDistanceWeight = 1;

    [Header("跨格落")]
    public bool useFallHops = true;
    [Tooltip("最终可站立落点相对跨格落起点至少要下降的世界高度（m）；与台阶高度独立。")]
    [Min(0f)] public float fallHopMinDropHeight = 1f;
    [Min(0f)] public float fallHopMaxDistance = 4f;
    [Tooltip("关闭后不再检查 fallHopMinDropHeight。")]
    public bool fallHopNeedsDrop = true;

    public string ResolveId(int index)
    {
        string id = string.IsNullOrEmpty(edgeBandId) ? null : edgeBandId.Trim();
        return string.IsNullOrEmpty(id) ? "edge#" + index : id;
    }

    public bool HasEdgeBand()
    {
        return edgeFrom != null;
    }
}

#endregion

#region Runtime Registration and Source-Seed Views

/// <summary>One runtime-registered target identity, shared with AI consumers.</summary>
public readonly struct FlowFieldTargetInfo
{
    public readonly int TargetIndex;
    public readonly string TargetId;
    public readonly FlowFieldTargetKind TargetKind;
    public readonly FlowFieldTargetProvider TargetSource;

    public FlowFieldTargetInfo(
        int targetIndex,
        string targetId,
        FlowFieldTargetKind targetKind,
        FlowFieldTargetProvider targetSource)
    {
        TargetIndex = targetIndex;
        TargetId = targetId;
        TargetKind = targetKind;
        TargetSource = targetSource;
    }
}

/// <summary>运行时成功注册的边缘带身份，供 AI 选择间接路线。</summary>
public readonly struct FlowFieldEdgeBandInfo
{
    public readonly string EdgeBandId;
    public readonly int BodyType;
    public readonly FlowFieldEdgeBandDefinition Definition;

    public FlowFieldEdgeBandInfo(
        string edgeBandId,
        int bodyType,
        FlowFieldEdgeBandDefinition definition)
    {
        EdgeBandId = edgeBandId;
        BodyType = bodyType;
        Definition = definition;
    }
}

/// <summary>运行期固定源格。身份字段在 Awake 初始化后不再重扫。</summary>
public struct FlowFieldSourceSeed
{
    public int SourceCell;
    public int RimCell;
    public float RimDistance;
    public int HeightDeficitCentimeters;
    public int RimDistanceSteps;
    /// <summary>优先级档位；相同档位不因 cellId 产生先后。</summary>
    public int PriorityRank;
    public long SeedCost;
}

#endregion

