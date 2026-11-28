using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace EnemyCorpse
{
    /// <summary>
    /// 尸体姿态烘焙产物：<b>每个姿态 = 99 根动画骨相对 <c>Hips</c> 的 TRS</b>。
    /// 不包含根运动、根旋转、翻滚或时间轴；运行时 root 由脚本给。
    ///
    /// 数据布局（一维）：<c>[pose][bone]</c>，位置与旋转分两块存。
    /// 所有读取都走 <see cref="Index"/>，不要手写展开式。
    /// </summary>
    public class CorpsePoseAsset : ScriptableObject
    {
        #region 格式与元数据

        /// <summary>小端 "CPA1"。</summary>
        public const int Magic = 0x31415043;
        public const int Version = 1;

        [Header("来源（诊断用）")]
        public string sourcePrefab;

        [Header("规格")]
        public int boneCount;
        public int poseCount;
        public int totalElements;

        [Header("姿态根（Hips）")]
        public int hipsBoneIndex = -1;
        public string hipsBoneName;

        [Header("骨骼名（顺序与数据一致）")]
        public string[] boneNames;

        [Header("每姿态元数据（长度 = poseCount）")]
        public string[] poseNames;
        public int[] archetypes;
        public int[] seeds;
        [Tooltip("从姿态根（蜷缩体中心）到最远顶点的距离")]
        public float[] rollRadii;
        [Tooltip("模型中心相对 Hips 的局部偏移（Hips 空间）；用于烘焙校验，运行时渲染根直接使用 HipsWorld")]
        public Vector3[] centerOffsets;
        public Vector3[] boundsSize;
        [Tooltip("烘焙时的世界中心；运行时通常不用，只作诊断")]
        public Vector3[] boundsCenter;
        [Tooltip("最低点相对姿态根的高度（负数）")]
        public float[] lowestY;
        public bool[] editedManually;

        [Header("数据文件（二进制姿态数据）")]
        public TextAsset dataFile;

        public long ByteSize => dataFile ? dataFile.bytes.Length : 0;

        public bool IsValid =>
            boneCount > 0 && poseCount > 0 && totalElements == boneCount * poseCount &&
            dataFile != null && boneNames != null && boneNames.Length == boneCount &&
            hipsBoneIndex >= 0 && hipsBoneIndex < boneCount &&
            centerOffsets != null && centerOffsets.Length == poseCount;

        #endregion

        #region 索引与二进制写入

        /// <summary>一维元素下标。<b>所有读取都必须走这里</b>。</summary>
        public int Index(int pose, int bone) => pose * boneCount + bone;

        /// <summary>
        /// 写二进制姿态数据。布局：
        /// <code>
        /// int magic / version
        /// int boneCount / poseCount / totalElements
        /// int nameCount; (int len + utf8)[nameCount] boneNames
        /// ---- 数据区 ----
        /// float3[totalElements] positions
        /// float4[totalElements] rotations
        /// </code>
        /// </summary>
        public static void WriteBinary(
            string path,
            int boneCount,
            int poseCount,
            string[] boneNames,
            Vector3[] positions,
            Quaternion[] rotations)
        {
            if (positions == null || rotations == null)
                throw new ArgumentNullException(nameof(positions), "尸体姿态数据为空，不能写盘");

            int total = boneCount * poseCount;
            if (positions.Length < total || rotations.Length < total)
                throw new ArgumentException(
                    $"姿态数据长度不足：需要 {total}，positions={positions.Length}，rotations={rotations.Length}");

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(boneCount);
                bw.Write(poseCount);
                bw.Write(total);

                int nameCount = boneNames?.Length ?? 0;
                bw.Write(nameCount);
                for (int i = 0; i < nameCount; i++)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(boneNames[i] ?? "");
                    bw.Write(bytes.Length);
                    bw.Write(bytes);
                }

                for (int i = 0; i < total; i++)
                {
                    Vector3 p = positions[i];
                    bw.Write(p.x); bw.Write(p.y); bw.Write(p.z);
                }
                for (int i = 0; i < total; i++)
                {
                    Quaternion q = rotations[i];
                    bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); bw.Write(q.w);
                }
            }
        }

        #endregion

        #region 运行时读取

        [NonSerialized] Vector3[] _positions;
        [NonSerialized] Quaternion[] _rotations;

        /// <summary>把数据读进内存；重复调用只读一次。</summary>
        public void EnsureLoaded()
        {
            if (_positions != null && _rotations != null) return;
            if (!dataFile) throw new InvalidOperationException("CorpsePoseAsset: dataFile 为空");
            if (boneCount <= 0 || poseCount <= 0)
                throw new InvalidDataException("CorpsePoseAsset: boneCount / poseCount 非法");

            byte[] bytes = dataFile.bytes;
            using (var ms = new MemoryStream(bytes, false))
            using (var br = new BinaryReader(ms))
            {
                int magic = br.ReadInt32();
                if (magic != Magic) throw new InvalidDataException($"魔数不符: 0x{magic:X8}");
                int ver = br.ReadInt32();
                if (ver != Version) throw new InvalidDataException($"版本不符: {ver}");

                int bc = br.ReadInt32();
                int pc = br.ReadInt32();
                int total = br.ReadInt32();
                if (bc != boneCount || pc != poseCount || total != totalElements)
                    throw new InvalidDataException(
                        $"元数据不匹配：文件(bones={bc}, poses={pc}, total={total}) " +
                        $"vs SO(bones={boneCount}, poses={poseCount}, total={totalElements})");
                if (total != boneCount * poseCount)
                    throw new InvalidDataException(
                        $"元素数不自洽：{boneCount} × {poseCount} ≠ {total}");

                int nameCount = br.ReadInt32();
                for (int i = 0; i < nameCount; i++)
                {
                    int len = br.ReadInt32();
                    br.BaseStream.Position += len;
                }

                var pos = new Vector3[total];
                var rot = new Quaternion[total];
                for (int i = 0; i < total; i++)
                    pos[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                for (int i = 0; i < total; i++)
                    rot[i] = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                _positions = pos;
                _rotations = rot;
            }
        }

        /// <summary>GPU / 烘焙器上传用：交出整块姿态数组（只读）。</summary>
        public bool TryGetPoseArrays(out Vector3[] positions, out Quaternion[] rotations)
        {
            EnsureLoaded();
            positions = _positions;
            rotations = _rotations;
            return _positions != null && _rotations != null;
        }

        #endregion
    }
}
