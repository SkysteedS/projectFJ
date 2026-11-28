using System;
using UnityEngine;

namespace EnemyCorpse.EditorTools
{
    /// <summary>一根骨的编辑器中间态（parent-local TRS）。</summary>
    [Serializable]
    public struct CorpseBoneTRS
    {
        public Vector3 position;
        public Quaternion rotation;
        public Vector3 scale;
    }

    /// <summary>程序化生成参数。生成器只把它们写进 generated 快照；手工编辑不再依赖它们。</summary>
    [Serializable]
    public class CorpsePoseGenParams
    {
        [Tooltip("整体前屈/后伸（度；正=前屈）")]
        public float spineCurl = 45f;
        public float headTuck = 20f;
        public float hipFlex = 95f;
        public float kneeFlex = 110f;
        public float shoulderAdduct = 35f;
        public float shoulderCurl = 55f;
        public float elbowCurl = 100f;
        [Tooltip("脚掌俯仰（度）")]
        public float footPitch = 0f;
        [Tooltip("脚尖外摆/内扣（度；正值 = 向外）")]
        public float footYaw = 0f;
        [Tooltip("脚掌扭转/翻掌（度）")]
        public float footTwist = 0f;
        public float sideBend = 0f;
        public float twist = 0f;
        public float headTurn = 0f;
        public float asymmetry = 0.05f;
        public float legSpread = 0f;
        [Tooltip("整体折叠强度：0.2~1.5。原生骨架/预设太大时先降这个")]
        public float intensity = 0.8f;
        public int armStyle = 0;
        public int legStyle = 0;
    }

    /// <summary>一个尸体姿态槽：生成快照 + 手工编辑后的最终快照。</summary>
    [Serializable]
    public class CorpsePoseSlot
    {
        public string name = "Pose";
        public int archetype;
        public int seed;
        public bool kept = true;

        [Tooltip("生成器刚生成时的 parent-local TRS；用于单骨/整体重置")]
        public CorpseBoneTRS[] generated;

        [Tooltip("手工编辑后的 parent-local TRS；烘焙只读这一份")]
        public CorpseBoneTRS[] edited;

        public CorpsePoseGenParams gen = new CorpsePoseGenParams();
        public bool editedManually;

        [Header("预览指标（缓存）")]
        public float rollRadius;
        public Vector3 boundsSize;
        public Vector3 boundsCenter;
        public float lowestY;

        public int BoneCount => edited != null ? edited.Length : 0;
    }

    /// <summary>
    /// Editor-only 姿态草稿：8 个槽位、每槽 99 骨 parent-local TRS。
    /// 这是姿态生产期间的唯一真相；最终烘焙时才转成 <c>CorpsePoseAsset</c> 的 root-relative TRS。
    /// </summary>
    [CreateAssetMenu(menuName = "Enemy/Corpse Pose Draft", fileName = "CorpsePoseDraft")]
    public class CorpsePoseDraft : ScriptableObject
    {
        [Header("来源")]
        public GameObject sourcePrefab;
        public string sourcePrefabName;

        [Header("骨骼（顺序必须与 SkinnedMeshRenderer.bones 一致）")]
        public string[] boneNames;

        [Header("8 个姿态槽")]
        public CorpsePoseSlot[] slots;
    }
}
