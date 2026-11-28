using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// <b>Locomotion 烘焙产物</b>：把动画混合树在若干 velocity 档位下的输出，
/// 逐帧录成"每根骨相对模型根的 TRS 序列"，供 GPU 侧采样插值。
///
/// <para><b>为什么烘 Animator 的输出而不是 clip</b>：混合树内部怎么混合子 clip
/// （相位映射、权重插值）是引擎实现细节，直接录输出就不需要知道它，
/// 也绕开了"局部空间混合 vs 模型空间混合"的分歧。</para>
///
/// <para><b>★ 每条轨道的周期长度不同</b>（实测结论）：
/// Unity 的混合树按<b>归一化时间</b>对齐子 clip，state 的 length = Σ(权重 × 子clip长度)，
/// 所以 v=0 时周期是整个 idle（6.0s），v=2 时是整个 run（0.8s），中间档在两者之间线性变化。
/// ⇒ 数据结构必须支持 <c>trackFrameCount[]</c>，不能用一个统一的 frameCount。</para>
///
/// <para><b>数据布局</b>：<c>[track][frame][bone]</c> 一维展开，
/// 各 track 的起始偏移见 <see cref="trackOffset"/>。所有读取都走 <see cref="Index"/>。</para>
///
/// <para><b>存储</b>：元数据在本 SO，姿态数组在二进制 <c>.bytes</c>（<see cref="dataFile"/>）。
/// 用二进制是因为文本序列化会把 ~15.8 MB 的数据膨胀成 250 MB+。</para>
/// </summary>
public class LocomotionBakeAsset : ScriptableObject
{
    #region 文件格式常量

    /// <summary>二进制文件头的魔数（小端 "LBA1"）。</summary>
    public const int Magic = 0x3141424C;
    public const int Version = 1;

    #endregion

    #region 来源与规格（Inspector）

    [Header("来源（诊断用）")]
    public string sourcePrefab;
    public string sourceController;
    public string stateName;
    public string stateTag;
    public string blendParameter;

    [Header("规格")]
    public int boneCount;
    public float fps;
    public int trackCount;
    public int totalElements;

    [Header("每档（长度 = trackCount）")]
    public float[] velocities;
    [Tooltip("该档一个完整周期的帧数（各档不同！）")]
    public int[] trackFrameCount;
    [Tooltip("该档在数据区的起始【元素】索引")]
    public int[] trackOffset;
    [Tooltip("该档实测周期误差 · 位置（毫米）")]
    public float[] trackPeriodErrorMm;
    [Tooltip("该档实测周期误差 · 角度（度）")]
    public float[] trackPeriodErrorDeg;

    [Header("周期验证（汇总）")]
    public float periodMaxPosErrorMm;
    public float periodMaxAngleErrorDeg;

    [Header("骨骼名（顺序与数据一致）")]
    public string[] boneNames;

    [Header("数据文件（二进制姿态数据）")]
    public TextAsset dataFile;

    public long ByteSize => dataFile ? dataFile.bytes.Length : 0;

    #endregion

    #region 索引与校验

    /// <summary>一维元素下标。<b>所有读取都必须走这里</b>，别在别处手写展开式。</summary>
    public int Index(int track, int frame, int bone)
        => (trackOffset[track] + frame) * boneCount + bone;

    public bool IsValid =>
        boneCount > 0 && trackCount > 0 && dataFile != null &&
        velocities != null && velocities.Length == trackCount &&
        trackFrameCount != null && trackFrameCount.Length == trackCount &&
        trackOffset != null && trackOffset.Length == trackCount;

    #endregion

    #region 二进制读写（格式定义只此一处，Baker 复用 WriteBinary）

    /// <summary>
    /// 写二进制姿态文件。布局：
    /// <code>
    ///  int    magic / version
    ///  int    boneCount / trackCount
    ///  float  fps
    ///  int    totalElements
    ///  int[trackCount]    trackFrameCount
    ///  int[trackCount]    trackOffset
    ///  float[trackCount]  velocities
    ///  int    nameCount
    ///  (int len + utf8)[nameCount]   boneNames
    ///  ---- 数据区 ----
    ///  float3[totalElements]  positions
    ///  float4[totalElements]  rotations
    /// </code>
    /// </summary>
    public static void WriteBinary(string path,
                                   int boneCount, int trackCount, float fps, int totalElements,
                                   int[] trackFrameCount, int[] trackOffset, float[] velocities,
                                   string[] boneNames,
                                   Vector3[] positions, Quaternion[] rotations)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Magic);
            bw.Write(Version);
            bw.Write(boneCount);
            bw.Write(trackCount);
            bw.Write(fps);
            bw.Write(totalElements);

            for (int i = 0; i < trackCount; i++) bw.Write(trackFrameCount[i]);
            for (int i = 0; i < trackCount; i++) bw.Write(trackOffset[i]);
            for (int i = 0; i < trackCount; i++) bw.Write(velocities[i]);

            int nameCount = boneNames?.Length ?? 0;
            bw.Write(nameCount);
            for (int i = 0; i < nameCount; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(boneNames[i] ?? "");
                bw.Write(bytes.Length);
                bw.Write(bytes);
            }

            for (int i = 0; i < totalElements; i++)
            {
                bw.Write(positions[i].x); bw.Write(positions[i].y); bw.Write(positions[i].z);
            }
            for (int i = 0; i < totalElements; i++)
            {
                bw.Write(rotations[i].x); bw.Write(rotations[i].y);
                bw.Write(rotations[i].z); bw.Write(rotations[i].w);
            }
        }
    }

    #endregion

    #region 运行时加载与采样

    // ── 运行时缓存（不序列化；域重载后按需重载） ──
    [NonSerialized] Vector3[] _pos;
    [NonSerialized] Quaternion[] _rot;

    /// <summary>把姿态数据从 .bytes 读进内存。重复调用只读一次。</summary>
    public void EnsureLoaded()
    {
        if (_pos != null && _rot != null) return;
        if (!dataFile) throw new InvalidOperationException("LocomotionBakeAsset: dataFile 为空");

        var bytes = dataFile.bytes;
        using (var ms = new MemoryStream(bytes))
        using (var br = new BinaryReader(ms))
        {
            int magic = br.ReadInt32();
            if (magic != Magic) throw new InvalidDataException($"魔数不符: 0x{magic:X8}");
            int ver = br.ReadInt32();
            if (ver != Version) throw new InvalidDataException($"版本不符: {ver}");

            int bc = br.ReadInt32();
            int tc = br.ReadInt32();
            float f = br.ReadSingle();
            int total = br.ReadInt32();

            var tfc = new int[tc];
            var toff = new int[tc];
            var vel = new float[tc];
            for (int i = 0; i < tc; i++) tfc[i] = br.ReadInt32();
            for (int i = 0; i < tc; i++) toff[i] = br.ReadInt32();
            for (int i = 0; i < tc; i++) vel[i] = br.ReadSingle();

            int nameCount = br.ReadInt32();
            for (int i = 0; i < nameCount; i++) br.ReadBytes(br.ReadInt32());

            var pos = new Vector3[total];
            var rot = new Quaternion[total];
            for (int i = 0; i < total; i++) pos[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            for (int i = 0; i < total; i++) rot[i] = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

            // 与元数据交叉校验，防止 .bytes 与 SO 不配套
            if (bc != boneCount || tc != trackCount || total != totalElements)
                throw new InvalidDataException(
                    $"元数据不匹配：文件(bones={bc}, tracks={tc}, total={total}) " +
                    $"vs SO(bones={boneCount}, tracks={trackCount}, total={totalElements})");

            // ★ 再自查一次元素数：total 必须等于 Σ(trackFrameCount) × boneCount，
            //   否则就是「写文件时把帧数当元素数」这类错误（踩过一次）
            long expect = 0;
            foreach (var fc in tfc) expect += fc;
            expect *= bc;
            if (expect != total)
                throw new InvalidDataException(
                    $"元素数不自洽：Σ(trackFrameCount)×boneCount = {expect}，文件里写的是 {total}");

            _pos = pos;
            _rot = rot;
        }
    }

    /// <summary>相邻两帧插值 —— 与运行时 GPU 侧同一条公式，用于对照验证。</summary>
    public void Sample(int track, float normalizedTime, int bone, out Vector3 pos, out Quaternion rot)
    {
        EnsureLoaded();

        int frames = trackFrameCount[track];
        float f = Mathf.Repeat(normalizedTime, 1f) * frames;
        int f0 = Mathf.FloorToInt(f);
        int f1 = (f0 + 1) % frames;                 // 环形，保证循环无缝
        float t = f - f0;

        int baseElem = trackOffset[track];
        int i0 = (baseElem + f0) * boneCount + bone;
        int i1 = (baseElem + f1) * boneCount + bone;

        pos = Vector3.Lerp(_pos[i0], _pos[i1], t);
        rot = Quaternion.Slerp(_rot[i0], _rot[i1], t);
    }

    /// <summary>
    /// <b>GPU 侧上传用</b>：把整块姿态数据交出去（`[track][frame][bone]` 一维展开，
    /// 元素数 = <see cref="totalElements"/>）。**只读**：不要改内容。
    /// <para>两份数组的步长正好等于 GPU 侧要的两个 buffer 的 stride（位置 12 B / 旋转 16 B），
    /// 所以可以直接整块 <c>SetData</c>（分块上传见 <c>MonsterGpuStatic</c>）。</para>
    /// </summary>
    /// <param name="positions">位置（相对模型根）。</param>
    /// <param name="rotations">旋转（相对模型根；字段序即 x,y,z,w，与 HLSL 的 float4 一致）。</param>
    /// <returns>数据可用返回 true。</returns>
    public bool TryGetPoseArrays(out Vector3[] positions, out Quaternion[] rotations)
    {
        EnsureLoaded();
        positions = _pos;
        rotations = _rot;
        return _pos != null && _rot != null;
    }

    #endregion
}
