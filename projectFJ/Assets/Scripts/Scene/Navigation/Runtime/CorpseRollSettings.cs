using UnityEngine;

/// <summary>Runtime corpse roll planning parameters shared by all source fields.</summary>
[CreateAssetMenu(
    fileName = "CorpseRollSettings",
    menuName = "ProjectFJ/Scene/尸体滚落规划设置",
    order = 30)]
public class CorpseRollSettings : ScriptableObject
{
    [Tooltip("每具贡献尸体在最终落点增加的高度（m）")]
    [Min(0.01f)] public float depositHeight = 0.4f;

    [Tooltip("继续向邻格滚动所需的最小下坡高差（m）")]
    [Min(0.001f)] public float reposeDrop = 0.1f;

    [Tooltip("与最大下坡落差相差不超过该值的邻格进入随机候选（m）")]
    [Min(0f)] public float choiceBand = 0.1f;

    [Tooltip("目标候选是 Source Seed 时使用的优先级权重")]
    [Min(0f)] public float sourcePriorityWeight = 100f;

    [Tooltip("Source 圈数不超过该值时使用档位 1，开放 2 个方向")]
    [Range(0, 31)] public int tier1EndRing = 1;

    [Tooltip("圈数大于档位 1 且不超过该值时使用档位 2；更大时使用档位 3")]
    [Range(0, 31)] public int tier2EndRing = 3;

    [Tooltip("尸体 Anchor 位置吸附到高度场可移动格的最大半径（m）")]
    [Min(0.05f)] public float positionSnapRadius = 1f;

    [Tooltip("单次滚落规划最多允许的格数")]
    [Range(2, 2048)] public int maxPathSteps = 512;

    [Header("玩家坡道碰撞体")]
    [Tooltip("所有坡道侧墙底部使用的固定世界 Y；不会随坡道最低点变化")]
    public float rampColliderBottomWorldY = -1f;

    [Tooltip("所有 Source 场坡道共用的每帧软预算（ms）；cook 和完整拓扑重建各自独占一帧")]
    [Min(0.05f)] public float rampColliderFrameBudgetMs = 0.3f;

    [Tooltip("坡道 MeshCollider 使用的 Unity Layer")]
    [Range(0, 31)] public int rampColliderLayer;

    [Tooltip("在 Scene 视图显示坡道边界、Bounds 和固定底部顶点")]
    public bool showRampColliderGizmos = true;

}
