using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>单根骨的命中体积形状。</summary>
public enum BoneHitShapeKind
{
    Capsule,
    Sphere,
}

/// <summary>
/// 骨骼局部空间里的命中形状。
/// Capsule 使用 localStart → localEnd + radius；Sphere 使用 localStart + radius。
/// </summary>
[Serializable]
public struct BoneHitShape
{
    public bool enabled;
    public BoneHitShapeKind kind;
    public Vector3 localStart;
    public Vector3 localEnd;
    [Min(0.001f)] public float radius;

    public bool IsFinite
    {
        get
        {
            return IsFiniteVector(localStart) && IsFiniteVector(localEnd) &&
                   !float.IsNaN(radius) && !float.IsInfinity(radius);
        }
    }

    public bool IsValid
    {
        get
        {
            if (!enabled || !IsFinite || radius <= 0f) return false;
            return kind == BoneHitShapeKind.Sphere ||
                   Vector3.SqrMagnitude(localEnd - localStart) > 1e-8f;
        }
    }

    static bool IsFiniteVector(Vector3 v)
        => !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
           !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
           !float.IsNaN(v.z) && !float.IsInfinity(v.z);
}

/// <summary>一根标准 Avatar 骨对应的全部命中形状。</summary>
[Serializable]
public sealed class BoneHitEntry
{
    public HumanBodyBones bone;
    public List<BoneHitShape> shapes = new List<BoneHitShape>();
}

/// <summary>
/// 单位骨骼命中体积烘焙资产。
///
/// <para>骨骼身份一律使用 <see cref="HumanBodyBones"/> 标准 Avatar 槽位，不按 FBX 骨骼名字猜。
/// 形状坐标是“骨骼局部空间”，运行时随 A 档 Animator / B 档移动表姿态一起变换。</para>
///
/// <para>一个骨可以拥有多个形状，用于大头、毛绒圈、裙摆等无法用一根胶囊覆盖的异形部位。</para>
/// </summary>
[CreateAssetMenu(fileName = "BoneHitProfile", menuName = "Enemy/骨骼命中体积 Profile")]
public sealed class BoneHitProfileAsset : ScriptableObject
{
    public const int CurrentVersion = 1;

    [Header("来源（诊断 / 重烘追踪）")]
    public GameObject sourcePrefab;
    public string sourceAvatarName;
    public int version = CurrentVersion;

    [Header("完整 Avatar 骨骼")]
    public List<BoneHitEntry> bones = new List<BoneHitEntry>();

    /// <summary>
    /// 核心 12 根受力骨：只用于默认形状 / 默认覆盖。
    /// 命中体积本身覆盖完整 Avatar，不限于这 12 根。
    /// </summary>
    public static readonly HumanBodyBones[] ForceBones =
    {
        HumanBodyBones.Hips,
        HumanBodyBones.Spine,
        HumanBodyBones.Chest,
        HumanBodyBones.Head,
        HumanBodyBones.LeftUpperArm,
        HumanBodyBones.LeftLowerArm,
        HumanBodyBones.RightUpperArm,
        HumanBodyBones.RightLowerArm,
        HumanBodyBones.LeftUpperLeg,
        HumanBodyBones.LeftLowerLeg,
        HumanBodyBones.RightUpperLeg,
        HumanBodyBones.RightLowerLeg,
    };

    /// <summary>
    /// 完整标准 Avatar 槽位（不含 LastBone 哨兵）。
    /// 命中体积按这些槽位烘焙；命中后再经 EnemyHitBoneMap 映射到实际施力骨。
    /// </summary>
    public static readonly HumanBodyBones[] AvatarBones = BuildAvatarBones();

    private static HumanBodyBones[] BuildAvatarBones()
    {
        int count = (int)HumanBodyBones.LastBone;
        var result = new HumanBodyBones[count];
        for (int i = 0; i < count; i++)
            result[i] = (HumanBodyBones)i;
        return result;
    }

    /// <summary>没有命中形状的骨架上的初始半径；只作为手工编辑起点。</summary>
    public static float DefaultRadius(HumanBodyBones bone)
    {
        return bone switch
        {
            HumanBodyBones.Head => 0.15f,
            HumanBodyBones.Chest => 0.14f,
            HumanBodyBones.Spine => 0.12f,
            HumanBodyBones.Hips => 0.11f,
            HumanBodyBones.LeftUpperArm or HumanBodyBones.RightUpperArm => 0.06f,
            HumanBodyBones.LeftLowerArm or HumanBodyBones.RightLowerArm => 0.05f,
            HumanBodyBones.LeftUpperLeg or HumanBodyBones.RightUpperLeg => 0.08f,
            HumanBodyBones.LeftLowerLeg or HumanBodyBones.RightLowerLeg => 0.06f,
            _ => 0.06f,
        };
    }

    /// <summary>
    /// 保证完整 Avatar 槽位都有条目；已有条目的手工形状不动。
    /// </summary>
    public void EnsureEntries()
    {
        if (bones == null) bones = new List<BoneHitEntry>();

        for (int i = 0; i < AvatarBones.Length; i++)
        {
            HumanBodyBones bone = AvatarBones[i];
            if (TryGetEntry(bone, out _)) continue;

            bones.Add(new BoneHitEntry
            {
                bone = bone,
                shapes = new List<BoneHitShape>(),
            });
        }
    }

    public bool TryGetEntry(HumanBodyBones bone, out BoneHitEntry entry)
    {
        if (bones != null)
        {
            for (int i = 0; i < bones.Count; i++)
            {
                if (bones[i] != null && bones[i].bone == bone)
                {
                    entry = bones[i];
                    return true;
                }
            }
        }

        entry = null;
        return false;
    }

    public BoneHitEntry GetOrCreateEntry(HumanBodyBones bone)
    {
        if (TryGetEntry(bone, out BoneHitEntry entry)) return entry;

        entry = new BoneHitEntry
        {
            bone = bone,
            shapes = new List<BoneHitShape>(),
        };
        bones.Add(entry);
        return entry;
    }

    /// <summary>保存前检查；返回 false 时 error 给出第一个具体问题。</summary>
    public bool Validate(out string error)
    {
        if (version != CurrentVersion)
        {
            error = $"Profile 版本 {version} != {CurrentVersion}，请重烘或迁移。";
            return false;
        }
        if (bones == null || bones.Count != AvatarBones.Length)
        {
            error = $"Avatar 骨条目数 {bones?.Count ?? 0} != {AvatarBones.Length}。";
            return false;
        }

        var seen = new HashSet<HumanBodyBones>();
        bool anyShape = false;
        for (int b = 0; b < AvatarBones.Length; b++)
        {
            HumanBodyBones bone = AvatarBones[b];
            if (!seen.Add(bone))
            {
                error = $"重复的骨骼条目：{bone}。";
                return false;
            }
            if (!TryGetEntry(bone, out BoneHitEntry entry))
            {
                error = $"缺少骨骼条目：{bone}。";
                return false;
            }
            if (entry.shapes == null) continue;

            for (int s = 0; s < entry.shapes.Count; s++)
            {
                BoneHitShape shape = entry.shapes[s];
                if (!shape.enabled) continue;
                anyShape = true;
                if (!shape.IsValid)
                {
                    error = $"{bone} 的第 {s} 个形状无效（半径/端点/NaN）。";
                    return false;
                }
            }
        }
        if (!anyShape)
        {
            error = "Profile 中没有任何启用的命中形状。";
            return false;
        }

        error = null;
        return true;
    }
}
