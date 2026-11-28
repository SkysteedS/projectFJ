using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace EnemyCorpse
{
    /// <summary>
    /// CorpseManager 的 GPU 后端。它不持有尸体逻辑状态：
    /// <list type="bullet">
    /// <item>从 <see cref="CorpseProxy"/> 读 A 的 C0 或 B 的 record；</item>
    /// <item>Dying 做 PrepareStart + Blend，输出 world skin matrices；</item>
    /// <item>Dying / Pool 都先经过 GPU 视锥剔除；Pool 用扁平 root + 体型包围球，姿态只在输出区段分组。</item>
    /// </list>
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(1100)]
    public class CorpseRenderer : MonoBehaviour
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 接线、容量与 GPU 资源

        [Header("接线")]
        [SerializeField] private CorpseStaticAssets staticAssets;
        [SerializeField] private ComputeShader prepareStartCompute;
        [SerializeField] private ComputeShader blendCompute;
        [SerializeField] private ComputeShader cullCompute;
        [SerializeField] private Material sourceMaterial;

        [Header("容量")]
        [SerializeField] private int maxDying = 64;
        [Tooltip("每个姿态区段的 GPU 可见 root 容量；逻辑 Pool 超过时自动扩容")]
        [SerializeField, Min(64)] private int poolGpuCapacity = 2048;
        [SerializeField] private int drawLayer;
        [SerializeField] private bool castShadows = true;

        [Header("视锥剔除")]
        [Tooltip("留空则使用 Camera.main")]
        [SerializeField] private Camera cullCamera;
        [Tooltip("视锥外扩（米）：给主渲染和阴影共用的保守范围")]
        [SerializeField, Min(0f)] private float cullFrustumMargin = 5f;
        [Tooltip("体型表：用 radius 生成保守包围球")]
        [SerializeField] private HeightfieldBodyTypesSO bodyTypes;
        [Tooltip("体型半径的保守放大倍数")]
        [SerializeField, Min(1f)] private float cullRadiusScale = 1.5f;

        private MonsterGpuStatic tables;
        private int boneCount;
        private int poseCount;

        private GraphicsBuffer startLocal;
        private GraphicsBuffer hipsWorld;
        private GraphicsBuffer animLocal;
        private GraphicsBuffer finalWorld;
        private GraphicsBuffer poseIds;
        private GraphicsBuffer blendD;
        private GraphicsBuffer dyingSlots;
        private GraphicsBuffer dyingCandidateSlots;
        private GraphicsBuffer dyingCullSpheres;
        private GraphicsBuffer dyingVisibleCount;
        private GraphicsBuffer dyingSkin;
        private GraphicsBuffer dyingArgs;
        private GraphicsBuffer prepareStates;
        private GraphicsBuffer prepareSlots;
        private Vector4[] preparePacked;
        private uint[] prepareSlotArray;

        private Material dyingMaterial;
        private Mesh dyingMesh;

        private GraphicsBuffer poolCullSpheres;
        private GraphicsBuffer poolCullPoseIds;
        private GraphicsBuffer poolCullRoots;
        private GraphicsBuffer poolVisibleRoots;
        private GraphicsBuffer poolVisibleCounts;
        private GraphicsBuffer poolArgs;
        private Material[] poolMaterials;
        private readonly uint[] drawArgsScratch = new uint[5];
        private Vector4[] dyingSphereScratch;
        private uint[] dyingCandidateSlotScratch;
        private uint[] dyingVisibleCountScratch = new uint[1];
        private Vector4[] poolSphereScratch;
        private uint[] poolPoseScratch;
        private Matrix4x4[] poolRootScratch;
        private uint[] poolArgsScratch;
        private uint[] poolCountsZero;
        private uint[] dyingPoseU;
        private float[] dyingBlendD;
        private readonly List<CorpseProxy> prepareTargets = new List<CorpseProxy>(64);
        private readonly Matrix4x4[] hipsWorldUploadScratch = new Matrix4x4[1];
        private Matrix4x4[] dyingHipsScratch;
        private readonly Plane[] cullPlanes = new Plane[6];
        private readonly Vector4[] cullFrustum = new Vector4[6];
        private bool warnedNoCullCamera;

        private int kPrepare;
        private int kBlend;
        private int kCullDying;
        private int kBuildDyingArgs;
        private int kCullPool;
        private int kBuildPoolArgs;
        private bool ready;

        public bool Ready => ready;
        public int MaxDying => maxDying;
        public int PoseCount => poseCount;
        public int BoneCount => boneCount;
        /// <summary>本帧 Pool 的 indirect draw 数；当前每个姿态一次。</summary>
        public int LastPoolBatchCount { get; private set; }

        #endregion

        #region 生命周期与资源构建

        private void Awake() => BuildAll();
        private void OnDestroy() => Release();

        [ContextMenu("重建尸体绘制资源")]
        private void RebuildFromMenu()
        {
            Release();
            BuildAll();
        }

        private void BuildAll()
        {
            if (ready) return;
            if (!TryBindStaticAssets()) return;

            AllocateDyingResources();
            if (!TryCreateSourceMaterial(out Material source, out bool ownsSource))
            {
                Release();
                return;
            }

            BuildDyingMaterial(source);
            BuildPoolResources(source);
            if (ownsSource) DestroyRuntimeObject(source);

            BindStaticResources();
            ready = true;
            if (enableLogs) Debug.Log($"[{nameof(CorpseRenderer)}] 就绪：Dying {maxDying}、Pool GPU 容量 {poolGpuCapacity}、" +
                      $"姿态 {poseCount}、骨 {boneCount}", this);
        }

        private bool TryBindStaticAssets()
        {
            if (staticAssets == null || !staticAssets.Ready)
            {
                Debug.LogError($"[{nameof(CorpseRenderer)}] CorpseStaticAssets 未就绪。", this);
                return false;
            }

            tables = staticAssets.StaticTables;
            boneCount = staticAssets.BoneCount;
            poseCount = Mathf.Max(1, staticAssets.PoseCount);
            maxDying = Mathf.Max(1, maxDying);

            if (tables == null || tables.RepackedMesh == null ||
                prepareStartCompute == null || blendCompute == null || cullCompute == null)
            {
                Debug.LogError($"[{nameof(CorpseRenderer)}] 缺 MonsterGpuStatic / 预蒙皮 mesh / prepare / blend / cull compute。", this);
                return false;
            }
            return true;
        }

        private void AllocateDyingResources()
        {
            dyingSphereScratch = new Vector4[maxDying];
            dyingCandidateSlotScratch = new uint[maxDying];
            dyingHipsScratch = new Matrix4x4[maxDying];
            dyingPoseU = new uint[maxDying];
            dyingBlendD = new float[maxDying];
            preparePacked = new Vector4[maxDying * EnemyGpuStatePacking.VectorsPerRecord];
            prepareSlotArray = new uint[maxDying];

            startLocal = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, maxDying * boneCount, 64);
            hipsWorld = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, maxDying, 64);
            animLocal = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, maxDying * boneCount, 64);
            finalWorld = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, maxDying * boneCount, 64);
            poseIds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 4);
            blendD = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 4);
            dyingSlots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 4);
            dyingCandidateSlots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 4);
            dyingCullSpheres = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 16);
            dyingVisibleCount = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
            dyingSkin = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, maxDying * boneCount, 64);
            dyingArgs = new GraphicsBuffer(
                GraphicsBuffer.Target.IndirectArguments, 5, sizeof(uint));
            prepareStates = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured,
                maxDying * EnemyGpuStatePacking.VectorsPerRecord, 16);
            prepareSlots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maxDying, 4);
        }

        private bool TryCreateSourceMaterial(out Material source, out bool ownsSource)
        {
            dyingMesh = tables.RepackedMesh;
            Shader skinShader = Shader.Find("Enemy/ToonGpuSkin");
            if (skinShader == null)
            {
                Debug.LogError($"[{nameof(CorpseRenderer)}] 找不到 shader「Enemy/ToonGpuSkin」。", this);
                source = null;
                ownsSource = false;
                return false;
            }

            source = sourceMaterial;
            ownsSource = false;
            if (source == null)
            {
                source = new Material(skinShader) { name = "Corpse source (runtime)" };
                ownsSource = true;
            }
            else if (source.shader != skinShader)
            {
                // Inspector 里接的可能是模型原材质；把它当属性来源，运行时换成唯一的 GPU skin shader。
                Material converted = new Material(skinShader) { name = source.name + " (Corpse GPU skin)" };
                converted.CopyPropertiesFromMaterial(source);
                source = converted;
                ownsSource = true;
                if (enableLogs) Debug.Log($"[{nameof(CorpseRenderer)}] sourceMaterial「{sourceMaterial.name}」不是 ToonGpuSkin，" +
                          "已按属性复制生成 GPU skin 材质。", this);
            }

            if (source == null || source.shader == null)
            {
                Debug.LogError($"[{nameof(CorpseRenderer)}] 没有可用的 ToonGpuSkin 材质。", this);
                return false;
            }
            return true;
        }

        private void BuildDyingMaterial(Material source)
        {
            dyingMaterial = new Material(source) { name = "Corpse Dying (runtime)" };
            dyingMaterial.SetFloat("_GpuBoneCount", boneCount);
            dyingMaterial.SetFloat("_GpuSkinBase", 0f);
            dyingMaterial.SetBuffer("_GpuSkinMatrices", dyingSkin);
            SetArgs(dyingArgs, dyingMesh, 0u);
        }

        private void BuildPoolResources(Material source)
        {
            poolMaterials = new Material[poseCount];
            poolGpuCapacity = Mathf.Max(64, poolGpuCapacity);
            AllocatePoolCullBuffers(poolGpuCapacity);

            poolVisibleCounts = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, poseCount, 4);
            poolArgs = new GraphicsBuffer(
                GraphicsBuffer.Target.IndirectArguments, poseCount * 5, sizeof(uint));
            poolArgsScratch = new uint[poseCount * 5];
            poolCountsZero = new uint[poseCount];

            for (int p = 0; p < poseCount; p++)
            {
                poolMaterials[p] = new Material(source) { name = $"Corpse Pool pose {p} (runtime)" };
                poolMaterials[p].SetFloat("_GpuBoneCount", 1);
                poolMaterials[p].SetBuffer("_GpuSkinMatrices", poolVisibleRoots);
                SetPoolMaterialBase(p);

                Mesh mesh = staticAssets.PreSkinnedMeshes[p];
                int o = p * 5;
                poolArgsScratch[o + 0] = mesh.GetIndexCount(0);
                poolArgsScratch[o + 1] = 0u;
                poolArgsScratch[o + 2] = mesh.GetIndexStart(0);
                poolArgsScratch[o + 3] = mesh.GetBaseVertex(0);
                poolArgsScratch[o + 4] = 0u;
            }
            poolArgs.SetData(poolArgsScratch);
        }

        private void AllocatePoolCullBuffers(int capacity)
        {
            poolCullSpheres?.Dispose();
            poolCullPoseIds?.Dispose();
            poolCullRoots?.Dispose();
            poolVisibleRoots?.Dispose();

            poolGpuCapacity = Mathf.Max(64, capacity);
            poolCullSpheres = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, poolGpuCapacity, 16);
            poolCullPoseIds = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, poolGpuCapacity, 4);
            poolCullRoots = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, poolGpuCapacity, 64);
            poolVisibleRoots = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured, poseCount * poolGpuCapacity, 64);

            poolSphereScratch = new Vector4[poolGpuCapacity];
            poolPoseScratch = new uint[poolGpuCapacity];
            poolRootScratch = new Matrix4x4[poolGpuCapacity];

            if (poolMaterials != null)
            {
                for (int p = 0; p < poolMaterials.Length; p++)
                {
                    if (poolMaterials[p] == null) continue;
                    poolMaterials[p].SetBuffer("_GpuSkinMatrices", poolVisibleRoots);
                    SetPoolMaterialBase(p);
                }
            }
            if (ready) BindCullPoolBuffers();
        }

        private void SetPoolMaterialBase(int pose)
        {
            if (poolMaterials == null || pose < 0 || pose >= poolMaterials.Length ||
                poolMaterials[pose] == null)
                return;
            poolMaterials[pose].SetFloat("_GpuSkinBase", pose * poolGpuCapacity);
        }

        private void EnsurePoolCapacity(int required)
        {
            if (required <= poolGpuCapacity) return;
            int next = Mathf.Max(required, poolGpuCapacity * 2);
            AllocatePoolCullBuffers(next);
        }

        private float GetCullRadius(int bodyType)
        {
            float radius = 0f;
            if (bodyTypes != null)
                radius = bodyTypes.Get(bodyType).radius;
            if (radius <= 0.01f && tables != null)
                radius = tables.BoundsRadius;
            if (radius <= 0.01f)
                radius = 2f;
            return radius * Mathf.Max(1f, cullRadiusScale);
        }

        /// <summary>每帧由 CorpseManager 调用一次：当前相机视锥，供 Dying/Pool 共用的 GPU 剔除。</summary>
        public void PrepareCullFrustum()
        {
            Camera cam = cullCamera != null ? cullCamera : Camera.main;
            if (cam == null)
            {
                if (!warnedNoCullCamera)
                {
                    warnedNoCullCamera = true;
                    if (enableLogs) Debug.LogWarning($"[{nameof(CorpseRenderer)}] 没有剔除相机：本帧尸体全部视为可见。", this);
                }
                System.Array.Clear(cullFrustum, 0, cullFrustum.Length);
                return;
            }

            GeometryUtility.CalculateFrustumPlanes(cam, cullPlanes);
            for (int i = 0; i < 6; i++)
            {
                Vector3 n = cullPlanes[i].normal;
                cullFrustum[i] = new Vector4(n.x, n.y, n.z, cullPlanes[i].distance);
            }
        }

        private void SetCullFrustum()
        {
            cullCompute.SetVectorArray("_Frustum", cullFrustum);
            cullCompute.SetFloat("_CullMargin", cullFrustumMargin);
        }

        private void BindCullStatic()
        {
            BindCullDyingBuffers();
            BindCullPoolBuffers();
        }

        private void BindCullDyingBuffers()
        {
            cullCompute.SetBuffer(kCullDying, "_DyingSpheres", dyingCullSpheres);
            cullCompute.SetBuffer(kCullDying, "_DyingCandidateSlots", dyingCandidateSlots);
            cullCompute.SetBuffer(kCullDying, "_DyingVisibleSlots", dyingSlots);
            cullCompute.SetBuffer(kCullDying, "_DyingVisibleCount", dyingVisibleCount);
            cullCompute.SetBuffer(kBuildDyingArgs, "_DyingVisibleCount", dyingVisibleCount);
            cullCompute.SetBuffer(kBuildDyingArgs, "_DyingArgs", dyingArgs);
        }

        private void BindCullPoolBuffers()
        {
            cullCompute.SetBuffer(kCullPool, "_PoolSpheres", poolCullSpheres);
            cullCompute.SetBuffer(kCullPool, "_PoolPoseIds", poolCullPoseIds);
            cullCompute.SetBuffer(kCullPool, "_PoolRoots", poolCullRoots);
            cullCompute.SetBuffer(kCullPool, "_PoolVisibleRoots", poolVisibleRoots);
            cullCompute.SetBuffer(kCullPool, "_PoolVisibleCounts", poolVisibleCounts);
            cullCompute.SetBuffer(kBuildPoolArgs, "_PoolVisibleCounts", poolVisibleCounts);
            cullCompute.SetBuffer(kBuildPoolArgs, "_PoolArgs", poolArgs);
        }

        private void BindStaticResources()
        {
            kPrepare = prepareStartCompute.FindKernel("PrepareStart");
            kBlend = blendCompute.FindKernel("Blend");
            kCullDying = cullCompute.FindKernel("CullDying");
            kBuildDyingArgs = cullCompute.FindKernel("BuildDyingArgs");
            kCullPool = cullCompute.FindKernel("CullPool");
            kBuildPoolArgs = cullCompute.FindKernel("BuildPoolArgs");
            BindPrepareStatic();
            BindBlendStatic();
            BindCullStatic();
        }

        private static void DestroyRuntimeObject(Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }

        #endregion

        #region Dying

        /// <summary>
        /// 上传 A 的 C0、为 B 准备 GPU 起点，并写入本帧初始 Hips。
        /// 后续 Hips 的位移与滚转由 <see cref="DrawDying"/> 每帧同步。
        /// </summary>
        public void PrepareDyingStarts(List<CorpseProxy> dying)
        {
            if (!ready || dying == null || dying.Count == 0) return;

            prepareTargets.Clear();
            int prepareCount = 0;
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                if (p.Prepared || p.DyingSlot < 0 || p.DyingSlot >= maxDying) continue;

                if (TryUploadTierAStart(p))
                    continue;

                // A 快照缺失或 B：统一用 record 走 GPU 起点，保证槽位不会读到旧数据。
                p.StartSource = CorpsePoseSourceKind.GpuTable;
                prepareSlotArray[prepareCount] = (uint)p.DyingSlot;
                PackPrepareState(p, prepareCount);
                prepareCount++;
                prepareTargets.Add(p);
            }

            if (prepareCount == 0) return;

            prepareStates.SetData(
                preparePacked, 0, 0,
                prepareCount * EnemyGpuStatePacking.VectorsPerRecord);
            prepareSlots.SetData(prepareSlotArray, 0, 0, prepareCount);
            prepareStartCompute.SetInt("_StateCount", prepareCount);
            prepareStartCompute.SetInt("_BoneCount", boneCount);
            prepareStartCompute.SetInt("_HipsBoneIndex", staticAssets.HipsBoneIndex);
            prepareStartCompute.Dispatch(kPrepare, (prepareCount + 63) / 64, 1, 1);

            MarkPreparedSlots();
        }

        private bool TryUploadTierAStart(CorpseProxy proxy)
        {
            if (proxy.StartSource != CorpsePoseSourceKind.BoneMatrices ||
                proxy.StartMatrices == null ||
                proxy.BoneCount != boneCount)
                return false;

            startLocal.SetData(
                proxy.StartMatrices, 0, proxy.DyingSlot * boneCount, boneCount);
            hipsWorldUploadScratch[0] = proxy.HipsWorld;
            hipsWorld.SetData(hipsWorldUploadScratch, 0, proxy.DyingSlot, 1);
            proxy.Prepared = true;
            return true;
        }

        private void PackPrepareState(CorpseProxy proxy, int index)
        {
            EnemyGpuStatePacking.Pack(proxy.Record, preparePacked, index);
        }

        private void MarkPreparedSlots()
        {
            for (int i = 0; i < prepareTargets.Count; i++)
                prepareTargets[i].Prepared = true;
            prepareTargets.Clear();
        }

        /// <summary>
        /// Dying：同步当前 Hips → 一次 Blend + 一次 indirect。
        /// 调用前必须已 PrepareDyingStarts；Hips 是尸体中心与滚转根，不能只在进入 Dying 时上传。
        /// </summary>
        public void DrawDying(List<CorpseProxy> dying)
        {
            if (!ready || dying == null || dying.Count == 0) return;

            int candidates = 0;
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                if (!p.Prepared || p.DyingSlot < 0 || p.DyingSlot >= maxDying) continue;

                dyingCandidateSlotScratch[candidates] = (uint)p.DyingSlot;
                Vector3 center = new Vector3(
                    p.HipsWorld.m03, p.HipsWorld.m13, p.HipsWorld.m23);
                dyingSphereScratch[candidates] = new Vector4(
                    center.x, center.y, center.z, GetCullRadius(p.BodyType));
                dyingHipsScratch[p.DyingSlot] = p.HipsWorld;
                dyingPoseU[p.DyingSlot] = (uint)p.PoseId;
                dyingBlendD[p.DyingSlot] = p.BlendD;
                candidates++;
            }
            if (candidates == 0) return;

            // Hips 是视觉根：位置和完整旋转都可能在滚动中逐帧变化。
            hipsWorld.SetData(dyingHipsScratch, 0, 0, maxDying);
            poseIds.SetData(dyingPoseU, 0, 0, maxDying);
            blendD.SetData(dyingBlendD, 0, 0, maxDying);
            dyingCandidateSlots.SetData(dyingCandidateSlotScratch, 0, 0, candidates);
            dyingCullSpheres.SetData(dyingSphereScratch, 0, 0, candidates);
            dyingVisibleCountScratch[0] = 0u;
            dyingVisibleCount.SetData(dyingVisibleCountScratch);
            SetCullFrustum();
            cullCompute.SetInt("_DyingCandidateCount", candidates);
            cullCompute.SetInt("_DyingCapacity", maxDying);
            cullCompute.Dispatch(kCullDying, (candidates + 63) / 64, 1, 1);
            cullCompute.Dispatch(kBuildDyingArgs, 1, 1, 1);

            blendCompute.SetInt("_DyingCount", candidates);
            blendCompute.SetInt("_BoneCount", boneCount);
            blendCompute.Dispatch(kBlend, candidates, 1, 1);

            var rp = new RenderParams(dyingMaterial)
            {
                worldBounds = new Bounds(Vector3.zero, Vector3.one * 2000f),
                shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                receiveShadows = true,
                layer = drawLayer,
            };
            Graphics.RenderMeshIndirect(in rp, dyingMesh, dyingArgs, 1);
        }

        #endregion

        #region Pool

        /// <summary>Pool：扁平 GPU 视锥剔除后，按姿态输出 root 区段并逐个姿态提交 indirect。</summary>
        public void DrawPool(List<CorpseProxy> pool)
        {
            LastPoolBatchCount = 0;
            if (!ready || pool == null || pool.Count == 0) return;

            int count = pool.Count;
            EnsurePoolCapacity(count);

            for (int i = 0; i < count; i++)
            {
                CorpseProxy p = pool[i];
                Vector3 center = new Vector3(
                    p.HipsWorld.m03, p.HipsWorld.m13, p.HipsWorld.m23);
                poolSphereScratch[i] = new Vector4(
                    center.x, center.y, center.z, GetCullRadius(p.BodyType));
                poolPoseScratch[i] = (uint)Mathf.Clamp(p.PoseId, 0, poseCount - 1);
                poolRootScratch[i] = p.HipsWorld;
            }

            poolCullSpheres.SetData(poolSphereScratch, 0, 0, count);
            poolCullPoseIds.SetData(poolPoseScratch, 0, 0, count);
            poolCullRoots.SetData(poolRootScratch, 0, 0, count);
            poolVisibleCounts.SetData(poolCountsZero);

            SetCullFrustum();
            cullCompute.SetInt("_PoolCount", count);
            cullCompute.SetInt("_PoseCount", poseCount);
            cullCompute.SetInt("_PoolCapacity", poolGpuCapacity);
            cullCompute.Dispatch(kCullPool, (count + 63) / 64, 1, 1);
            cullCompute.Dispatch(kBuildPoolArgs, 1, 1, 1);

            for (int pose = 0; pose < poseCount; pose++)
            {
                var rp = new RenderParams(poolMaterials[pose])
                {
                    worldBounds = new Bounds(Vector3.zero, Vector3.one * 2000f),
                    shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                    receiveShadows = true,
                    layer = drawLayer,
                };
                Graphics.RenderMeshIndirect(
                    in rp,
                    staticAssets.PreSkinnedMeshes[pose],
                    poolArgs,
                    1,
                    pose);
                LastPoolBatchCount++;
            }
        }

        #endregion

        #region 参数与资源绑定

        private void SetArgs(GraphicsBuffer buffer, Mesh mesh, uint instanceCount)
        {
            drawArgsScratch[0] = mesh.GetIndexCount(0);
            drawArgsScratch[1] = instanceCount;
            drawArgsScratch[2] = mesh.GetIndexStart(0);
            drawArgsScratch[3] = mesh.GetBaseVertex(0);
            drawArgsScratch[4] = 0u;
            buffer.SetData(drawArgsScratch);
        }

        private void BindPrepareStatic()
        {
            prepareStartCompute.SetBuffer(kPrepare, "_LocoPos", tables.LocomotionPos);
            prepareStartCompute.SetBuffer(kPrepare, "_LocoRot", tables.LocomotionRot);
            prepareStartCompute.SetBuffer(kPrepare, "_LocoTracks", tables.LocomotionTracks);
            prepareStartCompute.SetBuffer(kPrepare, "_HitPose", tables.HitPose);
            prepareStartCompute.SetBuffer(kPrepare, "_BoneParent", tables.RigParent);
            prepareStartCompute.SetBuffer(kPrepare, "_BoneOrder", tables.RigOrder);
            prepareStartCompute.SetBuffer(kPrepare, "_HitMask", tables.HitBoneMask);
            prepareStartCompute.SetBuffer(kPrepare, "_HitSlotToIndex", tables.HitBoneSlotToIndex);
            prepareStartCompute.SetBuffer(kPrepare, "_BoneRigid", tables.RigidOfBone);
            prepareStartCompute.SetBuffer(kPrepare, "_States", prepareStates);
            prepareStartCompute.SetBuffer(kPrepare, "_AnimLocal", animLocal);
            prepareStartCompute.SetBuffer(kPrepare, "_FinalWorld", finalWorld);
            prepareStartCompute.SetBuffer(kPrepare, "_HipsWorld", hipsWorld);
            prepareStartCompute.SetBuffer(kPrepare, "_StartLocal", startLocal);
            prepareStartCompute.SetBuffer(kPrepare, "_OutputSlots", prepareSlots);
            prepareStartCompute.SetInt("_TrackCount", tables.TrackCount);
            prepareStartCompute.SetInt("_HitSlotCount", (int)HumanBodyBones.LastBone);
            prepareStartCompute.SetInt("_HitDirCount", tables.HitDirCount);
            prepareStartCompute.SetInt("_HitBoneCount", tables.HitBoneCount);
            prepareStartCompute.SetInt("_HitTrackCount", tables.HitTrackCount);
            prepareStartCompute.SetInt("_HitPhaseCount", tables.HitPhaseCount);
            prepareStartCompute.SetInt("_HitTauCount", tables.HitTauCount);
            prepareStartCompute.SetInt("_HitRigidBoneCount", tables.HitRigidBoneCount);
            prepareStartCompute.SetFloat("_HitFps", tables.HitFps);
        }

        private void BindBlendStatic()
        {
            blendCompute.SetBuffer(kBlend, "_StartLocal", startLocal);
            blendCompute.SetBuffer(kBlend, "_HipsWorld", hipsWorld);
            blendCompute.SetBuffer(kBlend, "_Bindpose", tables.RigBindpose);
            blendCompute.SetBuffer(kBlend, "_PosePositions", staticAssets.PosePositions);
            blendCompute.SetBuffer(kBlend, "_PoseRotations", staticAssets.PoseRotations);
            blendCompute.SetBuffer(kBlend, "_BoneParent", tables.RigParent);
            blendCompute.SetBuffer(kBlend, "_BoneOrder", tables.RigOrder);
            blendCompute.SetBuffer(kBlend, "_PoseIds", poseIds);
            blendCompute.SetBuffer(kBlend, "_BlendD", blendD);
            blendCompute.SetBuffer(kBlend, "_DyingSlots", dyingSlots);
            blendCompute.SetBuffer(kBlend, "_DyingVisibleCount", dyingVisibleCount);
            // PrepareStart 已消费完；Blend 复用同一块 scratch 做根→叶层级传播。
            blendCompute.SetBuffer(kBlend, "_BlendWorld", finalWorld);
            blendCompute.SetBuffer(kBlend, "_DyingSkinMatrices", dyingSkin);
        }

        #endregion

        #region 释放

        private void Release()
        {
            ready = false;
            if (startLocal != null) startLocal.Dispose();
            if (hipsWorld != null) hipsWorld.Dispose();
            if (animLocal != null) animLocal.Dispose();
            if (finalWorld != null) finalWorld.Dispose();
            if (poseIds != null) poseIds.Dispose();
            if (blendD != null) blendD.Dispose();
            if (dyingSlots != null) dyingSlots.Dispose();
            if (dyingCandidateSlots != null) dyingCandidateSlots.Dispose();
            if (dyingCullSpheres != null) dyingCullSpheres.Dispose();
            if (dyingVisibleCount != null) dyingVisibleCount.Dispose();
            if (dyingSkin != null) dyingSkin.Dispose();
            if (dyingArgs != null) dyingArgs.Dispose();
            if (prepareStates != null) prepareStates.Dispose();
            if (prepareSlots != null) prepareSlots.Dispose();
            if (poolCullSpheres != null) poolCullSpheres.Dispose();
            if (poolCullPoseIds != null) poolCullPoseIds.Dispose();
            if (poolCullRoots != null) poolCullRoots.Dispose();
            if (poolVisibleRoots != null) poolVisibleRoots.Dispose();
            if (poolVisibleCounts != null) poolVisibleCounts.Dispose();
            if (poolArgs != null) poolArgs.Dispose();
            startLocal = hipsWorld = animLocal = finalWorld = null;
            poseIds = blendD = dyingSlots = dyingCandidateSlots = dyingCullSpheres = null;
            dyingVisibleCount = dyingSkin = dyingArgs = null;
            prepareStates = prepareSlots = null;
            poolCullSpheres = poolCullPoseIds = poolCullRoots = null;
            poolVisibleRoots = poolVisibleCounts = poolArgs = null;
            preparePacked = null;
            prepareSlotArray = null;
            dyingSphereScratch = null;
            dyingCandidateSlotScratch = null;
            dyingHipsScratch = null;
            dyingPoseU = null;
            dyingBlendD = null;
            poolSphereScratch = null;
            poolPoseScratch = null;
            poolRootScratch = null;
            poolArgsScratch = null;
            poolCountsZero = null;
            prepareTargets.Clear();
            LastPoolBatchCount = 0;

            if (poolMaterials != null)
                for (int i = 0; i < poolMaterials.Length; i++)
                    DestroyRuntimeObject(poolMaterials[i]);
            DestroyRuntimeObject(dyingMaterial);
            poolMaterials = null;
            dyingMaterial = null;
            dyingMesh = null;
        }

        #endregion
    }
}
