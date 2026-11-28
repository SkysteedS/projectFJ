using System;
using UnityEngine;

/// <summary>
/// 一个体型的判据参数：**只有身高与半径两项**——其余全部由高度场组件按几何推导
/// （足迹窗口半径 <c>R = ceil(半径 / d)</c>、定点体高 <c>round(身高 / heightStep)</c>）。
/// </summary>
[Serializable]
public struct HeightfieldBodyType
{
    [Tooltip("身高（m）：纵向判据 ceilY − slotY ≥ 身高（头顶放不下 ⇒ 不可移动）")]
    [Min(0f)] public float height;

    [Tooltip("半径（m）：横向判据的足迹窗口半径 R = ceil(半径 / d)，典型 0.4 / d=0.5 ⇒ R=1（7 格窗口）")]
    [Min(0f)] public float radius;
}

/// <summary>
/// 高度场体型表（ScriptableObject）：**下标即体型 id**，是 <c>moveBits</c> 的分份依据
/// （每体型一份可移动位图，几何掩码与体型无关，仍然只有一份）。
///
/// 口径：
/// - 本资产**只存体型参数**，不做任何惰性缓存（设计文档 §12.3 的禁令：资产里算一次存下来的东西
///   会让资产被标脏并落盘）；所有派生量在运行时算在 <see cref="ArenaHeightfield"/> 的 NativeArray 里。
/// - 体型参数**不参与烘焙**（烘焙只产出几何事实），所以改这里不需要重烘，只影响运行时位图。
/// - 玩法侧的"这是什么怪"由怪物侧决定；这里只回答"它的判定体积是多大"。
/// </summary>
[CreateAssetMenu(fileName = "HeightfieldBodyTypes", menuName = "场景/高度场体型表", order = 11)]
public class HeightfieldBodyTypesSO : ScriptableObject
{
    [Tooltip("体型表：下标即体型 id。改这里不需要重烘（体型不参与烘焙），但会让运行时位图重算")]
    [SerializeField] private HeightfieldBodyType[] bodyTypes = Array.Empty<HeightfieldBodyType>();

    /// <summary>体型数量（0 = 没有配体型，可移动位图不发一份，寻路侧也就无从判通行）。</summary>
    public int Count { get { return bodyTypes == null ? 0 : bodyTypes.Length; } }

    /// <summary>取第 <paramref name="index"/> 个体型；越界返回身高半径均为 0 的空体型。</summary>
    public HeightfieldBodyType Get(int index)
    {
        if (bodyTypes == null || index < 0 || index >= bodyTypes.Length) return default(HeightfieldBodyType);
        return bodyTypes[index];
    }

    /// <summary>
    /// 基本合理性检查：身高必须为正（否则纵向判据恒真），半径可以为 0（点体型）。
    /// 通过返回 true；否则 <paramref name="error"/> 给出原因。
    /// </summary>
    public bool Validate(out string error)
    {
        if (bodyTypes == null || bodyTypes.Length == 0)
        {
            error = "体型表为空：至少配一个体型，否则 moveBits 没有可分份的对象。";
            return false;
        }

        for (int i = 0; i < bodyTypes.Length; i++)
        {
            if (bodyTypes[i].height <= 0f)
            {
                error = string.Format("体型[{0}] 身高必须为正（当前 {1}）。", i, bodyTypes[i].height);
                return false;
            }
            if (bodyTypes[i].radius < 0f)
            {
                error = string.Format("体型[{0}] 半径不能为负（当前 {1}）。", i, bodyTypes[i].radius);
                return false;
            }
            if (!IsFinite(bodyTypes[i].height) || !IsFinite(bodyTypes[i].radius))
            {
                error = string.Format("体型[{0}] 参数不是有限数。", i);
                return false;
            }
        }

        error = null;
        return true;
    }

    static bool IsFinite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }
}
