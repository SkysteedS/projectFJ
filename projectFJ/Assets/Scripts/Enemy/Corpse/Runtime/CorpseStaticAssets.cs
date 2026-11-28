using System;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace EnemyCorpse
{
    /// <summary>
    /// 尸体姿态的运行时静态资源：
    /// <list type="bullet">
    /// <item>混合档：上传 <c>[pose][bone]</c> 的 Hips-local position/rotation，给 GPU 与进入姿态混合；</item>
    /// <item>固定档：为每个姿态派生一份**预蒙皮 mesh**，顶点已经是 Hips-local 姿态；
    /// 每个顶点带 synthetic root bone 0，实例只需 Hips root matrix。</item>
    /// </list>
    ///
    /// <para>骨骼顺序 / bindpose / 源 mesh 权重全部复用 <see cref="MonsterGpuStatic"/> 的同一副骨架，
    /// 不另立第二套烘焙口径。启动期一次完成，运行期只读。</para>
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-90)]      // 必须晚于 MonsterGpuStatic(-100)
    public class CorpseStaticAssets : MonoBehaviour
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 接线、输出与顶点格式

        [StructLayout(LayoutKind.Sequential)]
        private struct CorpseVertex
        {
            public Vector3 position;
            public Vector3 normal;
            public Vector4 tangent;
            public Vector2 uv;
            public Vector4 boneIndices;   // 固定档统一指向根矩阵 0
            public Vector4 boneWeights;   // (1,0,0,0)
        }

        [SerializeField] private MonsterGpuStatic staticTables;
        [SerializeField] private CorpsePoseAsset poseAsset;

        /// <summary>混合档：姿态位置，stride 12，索引 = pose * boneCount + bone。</summary>
        public GraphicsBuffer PosePositions { get; private set; }

        /// <summary>混合档：姿态旋转，stride 16，xyzw，索引同 PosePositions。</summary>
        public GraphicsBuffer PoseRotations { get; private set; }

        /// <summary>
        /// 固定档：每个姿态一份预蒙皮 mesh（Hips-local）。
        /// 顶点带 synthetic root bone（index 0、权重 1），供 ToonGpuSkin 的 1-bone root-table 路径使用。
        /// </summary>
        public Mesh[] PreSkinnedMeshes { get; private set; }

        public int PoseCount { get; private set; }
        public int BoneCount { get; private set; }
        public int HipsBoneIndex { get; private set; } = -1;
        public CorpsePoseAsset PoseAsset => poseAsset;
        public MonsterGpuStatic StaticTables => staticTables;
        public bool Ready { get; private set; }

        #endregion

        #region 生命周期与构建

        private void Awake() => BuildAll();
        private void OnDestroy() => Release();

        [ContextMenu("重建尸体静态资源")]
        private void RebuildFromMenu()
        {
            Release();
            BuildAll();
        }

        /// <summary>启动期入口；幂等。所有源资源必须已就绪。</summary>
        public void BuildAll()
        {
            if (Ready) return;
            if (staticTables == null || !staticTables.Ready || !staticTables.HasRuntimeResources)
            {
                Debug.LogError($"[{nameof(CorpseStaticAssets)}] MonsterGpuStatic 未就绪：不能派生尸体姿态资源。", this);
                return;
            }

            if (poseAsset == null || !poseAsset.IsValid)
            {
                Debug.LogError($"[{nameof(CorpseStaticAssets)}] CorpsePoseAsset 为空或无效。", this);
                return;
            }

            if (staticTables.SourceBoneWeights == null ||
                staticTables.RepackedMesh == null ||
                staticTables.SourceBoneWeights.Length != staticTables.RepackedMesh.vertexCount)
            {
                Debug.LogError($"[{nameof(CorpseStaticAssets)}] 源 mesh 权重与 RepackedMesh 顶点数不匹配。", this);
                return;
            }

            try
            {
                poseAsset.EnsureLoaded();
                if (!poseAsset.TryGetPoseArrays(out Vector3[] posePositions, out Quaternion[] poseRotations))
                    throw new InvalidOperationException("CorpsePoseAsset 姿态数组不可用。");

                BoneCount = poseAsset.boneCount;
                PoseCount = poseAsset.poseCount;
                HipsBoneIndex = poseAsset.hipsBoneIndex;

                if (BoneCount != staticTables.BoneCount)
                    throw new InvalidOperationException(
                        $"骨数不一致：PoseAsset={BoneCount}，MonsterGpuStatic={staticTables.BoneCount}");
                if (HipsBoneIndex != staticTables.HipsBoneIndex)
                    throw new InvalidOperationException(
                        $"Hips 下标不一致：PoseAsset={HipsBoneIndex}，MonsterGpuStatic={staticTables.HipsBoneIndex}");

                PosePositions = new GraphicsBuffer(
                    GraphicsBuffer.Target.Structured, posePositions.Length, 12);
                PoseRotations = new GraphicsBuffer(
                    GraphicsBuffer.Target.Structured, poseRotations.Length, 16);
                PosePositions.SetData(posePositions);
                PoseRotations.SetData(poseRotations);

                PreSkinnedMeshes = BuildPreSkinnedMeshes(
                    staticTables.RepackedMesh,
                    staticTables.SourceBoneWeights,
                    posePositions,
                    poseRotations);

                Ready = true;
                if (enableLogs) Debug.Log($"[{nameof(CorpseStaticAssets)}] 就绪：" +
                          $"{PoseCount} 姿态 × {BoneCount} 骨；" +
                          $"骨数据 {PosePositions.count * 12 / 1024f:F1}KB + " +
                          $"{PoseRotations.count * 16 / 1024f:F1}KB；" +
                          $"预蒙皮 mesh {PreSkinnedMeshes.Length} 份", this);
            }
            catch (Exception e)
            {
                Debug.LogError($"[{nameof(CorpseStaticAssets)}] 构建失败：{e}", this);
                Release();
            }
        }

        #endregion

        #region 查询与预蒙皮派生

        /// <summary>取某个姿态某根骨的 Hips-local 矩阵（诊断/Editor 用）。</summary>
        public bool TryGetPoseLocalMatrix(
            int pose,
            int bone,
            out Matrix4x4 localBone)
        {
            localBone = Matrix4x4.identity;
            if (!Ready || poseAsset == null ||
                (uint)pose >= (uint)PoseCount || (uint)bone >= (uint)BoneCount)
                return false;

            if (!poseAsset.TryGetPoseArrays(out Vector3[] positions, out Quaternion[] rotations))
                return false;

            int index = pose * BoneCount + bone;
            localBone = Matrix4x4.TRS(positions[index], rotations[index], Vector3.one);
            return true;
        }

        private readonly struct PreSkinSource
        {
            public readonly Mesh Mesh;
            public readonly BoneWeight[] Weights;
            public readonly Vector3[] Vertices;
            public readonly Vector3[] Normals;
            public readonly Vector4[] Tangents;
            public readonly Vector2[] Uvs;

            public PreSkinSource(Mesh mesh, BoneWeight[] weights)
            {
                Mesh = mesh;
                Weights = weights;
                Vertices = mesh.vertices;
                Normals = mesh.normals;
                Tangents = mesh.tangents;
                Uvs = mesh.uv;
            }
        }

        private Mesh[] BuildPreSkinnedMeshes(
            Mesh source,
            BoneWeight[] weights,
            Vector3[] posePositions,
            Quaternion[] poseRotations)
        {
            var sourceData = new PreSkinSource(source, weights);
            var meshes = new Mesh[PoseCount];
            for (int pose = 0; pose < PoseCount; pose++)
            {
                Matrix4x4[] skinMatrices = BuildPoseSkinMatrices(
                    pose, posePositions, poseRotations);
                CorpseVertex[] vertices = BuildPreSkinnedVertices(sourceData, skinMatrices);
                Mesh mesh = CreatePreSkinnedMesh(source, pose, vertices);
                WarnIfCenterMismatch(pose, mesh);
                meshes[pose] = mesh;
            }
            return meshes;
        }

        private Matrix4x4[] BuildPoseSkinMatrices(
            int pose,
            Vector3[] posePositions,
            Quaternion[] poseRotations)
        {
            var skinMatrices = new Matrix4x4[BoneCount];
            int poseBase = pose * BoneCount;
            for (int bone = 0; bone < BoneCount; bone++)
            {
                Matrix4x4 localBone = Matrix4x4.TRS(
                    posePositions[poseBase + bone],
                    poseRotations[poseBase + bone],
                    Vector3.one);
                if (!staticTables.TryGetBindpose(bone, out Matrix4x4 bindpose))
                    throw new InvalidOperationException($"缺 bindpose[{bone}]");
                skinMatrices[bone] = localBone * bindpose;
            }
            return skinMatrices;
        }

        private static CorpseVertex[] BuildPreSkinnedVertices(
            in PreSkinSource source,
            Matrix4x4[] skinMatrices)
        {
            var vertices = new CorpseVertex[source.Vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                BoneWeight bw = source.Weights[i];
                Vector3 srcNormal = source.Normals != null ? source.Normals[i] : Vector3.up;
                Vector4 srcTangent = source.Tangents != null
                    ? source.Tangents[i]
                    : new Vector4(1f, 0f, 0f, 1f);
                Vector3 p = Vector3.zero;
                Vector3 n = Vector3.zero;
                Vector3 t = Vector3.zero;

                Accumulate(skinMatrices, bw.boneIndex0, bw.weight0,
                    source.Vertices[i], srcNormal, srcTangent, ref p, ref n, ref t);
                Accumulate(skinMatrices, bw.boneIndex1, bw.weight1,
                    source.Vertices[i], srcNormal, srcTangent, ref p, ref n, ref t);
                Accumulate(skinMatrices, bw.boneIndex2, bw.weight2,
                    source.Vertices[i], srcNormal, srcTangent, ref p, ref n, ref t);
                Accumulate(skinMatrices, bw.boneIndex3, bw.weight3,
                    source.Vertices[i], srcNormal, srcTangent, ref p, ref n, ref t);

                vertices[i] = new CorpseVertex
                {
                    position = p,
                    normal = n.sqrMagnitude > 1e-12f ? n.normalized : Vector3.up,
                    tangent = source.Tangents != null
                        ? new Vector4(
                            t.sqrMagnitude > 1e-12f ? t.normalized.x : 1f,
                            t.sqrMagnitude > 1e-12f ? t.normalized.y : 0f,
                            t.sqrMagnitude > 1e-12f ? t.normalized.z : 0f,
                            source.Tangents[i].w)
                        : new Vector4(1f, 0f, 0f, 1f),
                    uv = source.Uvs != null ? source.Uvs[i] : Vector2.zero,
                    boneIndices = Vector4.zero,
                    boneWeights = new Vector4(1f, 0f, 0f, 0f),
                };
            }
            return vertices;
        }

        private static Mesh CreatePreSkinnedMesh(
            Mesh source,
            int pose,
            CorpseVertex[] vertices)
        {
            var mesh = new Mesh { name = $"{source.name} (pre-skinned pose {pose})" };
            mesh.indexFormat = source.indexFormat;
            mesh.SetVertexBufferParams(vertices.Length, new[]
            {
                new VertexAttributeDescriptor(VertexAttribute.Position,  VertexAttributeFormat.Float32, 3, 0),
                new VertexAttributeDescriptor(VertexAttribute.Normal,    VertexAttributeFormat.Float32, 3, 0),
                new VertexAttributeDescriptor(VertexAttribute.Tangent,   VertexAttributeFormat.Float32, 4, 0),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 0),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 4, 0),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 4, 0),
            });
            mesh.SetVertexBufferData(
                vertices, 0, 0, vertices.Length, 0, MeshUpdateFlags.Default);
            mesh.subMeshCount = source.subMeshCount;
            for (int sub = 0; sub < source.subMeshCount; sub++)
                mesh.SetIndices(source.GetIndices(sub), source.GetTopology(sub), sub, false);
            mesh.RecalculateBounds();
            return mesh;
        }

        private void WarnIfCenterMismatch(int pose, Mesh mesh)
        {
            if (poseAsset.centerOffsets == null || pose >= poseAsset.centerOffsets.Length)
                return;

            float centerError = Vector3.Distance(
                mesh.bounds.center, poseAsset.centerOffsets[pose]);
            if (centerError > 0.02f)
                if (enableLogs) Debug.LogWarning(
                    $"[{nameof(CorpseStaticAssets)}] pose {pose} 预蒙皮 bounds.center 与 centerOffset 差 {centerError:F4}m；" +
                    "检查 bindpose / 权重顺序是否与姿态资产一致。", this);
        }

        private static void Accumulate(
            Matrix4x4[] skins,
            int bone,
            float weight,
            Vector3 srcPos,
            Vector3 srcNormal,
            Vector4 srcTangent,
            ref Vector3 pos,
            ref Vector3 normal,
            ref Vector3 tangent)
        {
            if (weight <= 0f || (uint)bone >= (uint)skins.Length) return;
            Matrix4x4 m = skins[bone];
            pos += m.MultiplyPoint3x4(srcPos) * weight;
            normal += m.MultiplyVector(srcNormal) * weight;
            tangent += m.MultiplyVector(new Vector3(srcTangent.x, srcTangent.y, srcTangent.z)) * weight;
        }

        #endregion

        #region 释放

        private void Release()
        {
            Ready = false;
            PosePositions?.Dispose(); PosePositions = null;
            PoseRotations?.Dispose(); PoseRotations = null;

            if (PreSkinnedMeshes != null)
            {
                for (int i = 0; i < PreSkinnedMeshes.Length; i++)
                {
                    Mesh mesh = PreSkinnedMeshes[i];
                    if (mesh == null) continue;
                    if (Application.isPlaying) Destroy(mesh);
                    else DestroyImmediate(mesh);
                }
            }
            PreSkinnedMeshes = null;
        }

        #endregion
    }
}
