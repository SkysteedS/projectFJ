using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// <b>B 档（GPU 池）的静态 GPU 表</b>：启动期**一次性**派生 + 上传，运行期只读、永不更新。
///
/// <para><b>为什么必须在启动期一次做完（不许懒加载）</b>：这里要传的是 15.8 MB + 60 MB 级的表 ——
/// 掉在游戏中途就是一次肉眼可见的卡顿，而启动期的固定成本是可接受的。所以 <see cref="Awake"/> 里
/// 直接建好（<see cref="Ready"/> 为 false 时上层不许提交）。</para>
///
/// <para><b>派生数据也在启动期算</b>（bindpose / 父骨下标 / 根→叶序 / 参与掩码 / 受击骨槽位→表下标）：
/// 这些都是从 prefab 的 <c>SkinnedMeshRenderer</c> 与标准 humanoid 槽位层级**毫秒级**推出来的静态事实，
/// 所以**不另立烘焙资产**（免得"换了模型忘了重烘"）。派生时临时实例化一下模板，算完立刻销毁。</para>
///
/// <para>布局口径见 [GPU绘制-实现架构.md](GPU绘制-实现架构.md) §2–§4；两张表的含义见
/// [动画侧烘焙](../Baked/动画侧烘焙-设计文档.md) 与 [物理侧烘焙](../Baked/物理侧烘焙-设计文档.md)。</para>
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(-100)]      // 必须早于使用者（MonsterGpuRenderer.Awake 要检查 Ready）：
                                   // 静态表是"启动期一次做完"的前置，不能被后建的组件抢先检查到 false
public class MonsterGpuStatic : MonoBehaviour
{
    #region 接线（Inspector）

    [Tooltip("模板 prefab（qiuqiu.prefab）：只用来派生 bindpose / 父骨 / 根→叶序 / 参与掩码，算完就销毁")]
    [SerializeField] private GameObject sourcePrefab;

    [Tooltip("移动动画表（Baked/data/Locomotion_qiuqiu.asset）")]
    [SerializeField] private LocomotionBakeAsset locomotion;

    [Tooltip("受击姿态表（Baked/data/Hit_qiuqiu.asset）")]
    [SerializeField] private HitBakeAsset hitAsset;

    [Tooltip("受击骨映射表（可选）：决定「命中骨槽位 → 受击表 hitBone 下标」；留空用内置默认规则")]
    [SerializeField] private EnemyHitBoneMap hitBoneMap;

    [Tooltip("分块上传的块大小（元素数）：避免为 60 MB 的表再开一份同尺寸托管数组")]
    [SerializeField] private int uploadChunkElements = 65536;

    [Header("日志")]
    [Tooltip("正常信息日志（静态表就绪 / 层级自检通过）。告警和错误不受此开关影响")]
    [SerializeField] private bool verboseLog = false;

    #endregion

    #region 静态 GPU 资源（只读）

    /// <summary>移动表 · 位置：`[track][frame][bone]` 一维展开（stride 12 = float3，相对模型根）。</summary>
    public GraphicsBuffer LocomotionPos { get; private set; }

    /// <summary>移动表 · 旋转：同一展开（stride 16 = float4/四元数 xyzw，相对模型根）。</summary>
    public GraphicsBuffer LocomotionRot { get; private set; }

    /// <summary>移动表 · 每档一格（stride 16）：`(帧数, 起始元素下标, 速度值, 0)`。</summary>
    public GraphicsBuffer LocomotionTracks { get; private set; }

    /// <summary>受击表：`[dir][hitBone][track][phase][tau][rigidBone]` 一维展开（stride 16 = 四元数）。</summary>
    public GraphicsBuffer HitPose { get; private set; }

    /// <summary>bindpose（stride 64 = float4x4，按渲染骨下标）。</summary>
    public GraphicsBuffer RigBindpose { get; private set; }

    /// <summary>父骨下标（stride 4；根为 -1）。</summary>
    public GraphicsBuffer RigParent { get; private set; }

    /// <summary>根→叶顺序（stride 4；值是渲染骨下标 ⇒ 层级传播按这个顺序扫）。</summary>
    public GraphicsBuffer RigOrder { get; private set; }

    /// <summary>参与掩码：每个受击骨一格 12 位（bit r = 第 r 根物理骨参与），与 <see cref="HitRigidBoneCount"/> 位宽对应。</summary>
    public GraphicsBuffer HitBoneMask { get; private set; }

    /// <summary>受击骨**槽位** → 受击表 `hitBone` 下标（stride 4，长度 = `LastBone`；**-1 = 这一档没有对应的格**）。</summary>
    public GraphicsBuffer HitBoneSlotToIndex { get; private set; }

    /// <summary>
    /// **渲染骨下标 → 受击表物理骨下标**（stride 4，长度 = 骨数；**-1 = 这根骨不是物理骨**）。
    /// 参与掩码的位是按"物理骨编号"排的，而趟②的循环是按渲染骨下标走的 ⇒ 需要这张映射把两边对上。
    /// </summary>
    public GraphicsBuffer RigidOfBone { get; private set; }

    /// <summary>剔除用包围球：中心（模型本地系，米）—— 单位原点在脚底，所以中心在 y 上。</summary>
    public Vector3 BoundsCenter { get; private set; }

    /// <summary>剔除用包围球半径（米，已按模型包围盒放大一点留余量）。</summary>
    public float BoundsRadius { get; private set; }

    /// <summary>
    /// <b>重打包 mesh</b>（P4）：顶点布局 = 位置/法线/切线/UV **+ TEXCOORD2 骨骼索引 + TEXCOORD3 骨骼权重**。
    /// <para>Unity 的 <c>Mesh</c> 不把 <c>boneWeights</c> 暴露给 shader，所以离线重建一份带这两个通道的 mesh，
    /// 由我们自己的顶点阶段做 4 骨 LBS（蒙皮矩阵由 compute 每帧算好）。</para>
    /// </summary>
    public Mesh RepackedMesh { get; private set; }

    /// <summary>源 mesh 的骨骼权重（与 RepackedMesh 顶点同序）；尸体预蒙皮派生用。</summary>
    public BoneWeight[] SourceBoneWeights { get; private set; }

    #endregion

    #region 规格（派发 / 诊断用）

    public int BoneCount { get; private set; }
    /// <summary>Hips 在渲染骨数组里的下标（尸体姿态/绘制根；派生失败为 -1）。</summary>
    public int HipsBoneIndex { get; private set; } = -1;
    public string HipsBoneName { get; private set; }
    public int TrackCount { get; private set; }
    public int LocomotionElementCount { get; private set; }

    public int HitDirCount { get; private set; }
    public int HitBoneCount { get; private set; }
    public int HitTrackCount { get; private set; }
    public int HitPhaseCount { get; private set; }
    public int HitTauCount { get; private set; }
    public int HitRigidBoneCount { get; private set; }
    public long HitElementCount { get; private set; }

    /// <summary>受击表的 τ 采样帧率（τ → 采样点：`tauF = τ × fps − 1`，表里没有 τ=0 点）。</summary>
    public float HitFps { get; private set; }

    /// <summary>静态表是否已经全部就绪（false 时上层**不许**提交绘制）。</summary>
    public bool Ready { get; private set; }

    /// <summary>
    /// 运行时资源是否仍然完整。域重载会丢掉 <see cref="GraphicsBuffer"/> 等原生对象，
    /// 但对象上的普通字段可能被保留；所以“可提交”不能只看 <see cref="Ready"/>。
    /// </summary>
    public bool HasRuntimeResources =>
        LocomotionPos != null && LocomotionRot != null && LocomotionTracks != null &&
        HitPose != null && RigBindpose != null && RigParent != null && RigOrder != null &&
        HitBoneMask != null && HitBoneSlotToIndex != null && RigidOfBone != null &&
        RepackedMesh != null;

    /// <summary>诊断/开发期工具读取源资产用；运行期绘制不依赖这里。</summary>
    public LocomotionBakeAsset Locomotion => locomotion;
    /// <summary>诊断/开发期工具读取源资产用；运行期绘制不依赖这里。</summary>
    public HitBakeAsset HitAsset => hitAsset;

    #endregion

    private void Awake() => BuildAll();
    private void OnDestroy() => Release();

    /// <summary>Inspector 右键 → 重建并打印清单（诊断用）。</summary>
    [ContextMenu("重建静态表并打印清单")]
    private void RebuildFromMenu()
    {
        Release();
        BuildAll();
    }

    /// <summary>启动期入口：派生 → 建 buffer → 一次性上传。幂等（已就绪直接返回）。</summary>
    public void BuildAll()
    {
        if (Ready && HasRuntimeResources) return;
        if (Ready) Release();      // 域重载后的半残状态：重建，不能把空 buffer 当“已就绪”
        if (sourcePrefab == null || locomotion == null || !locomotion.IsValid ||
            hitAsset == null || !hitAsset.IsValid)
        {
            Debug.LogError($"[{nameof(MonsterGpuStatic)}] 静态表没配全：" +
                           "需要 sourcePrefab（qiuqiu.prefab）+ 有效的 LocomotionBakeAsset + HitBakeAsset。", this);
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            DeriveRigData();
            CreateAndUploadTables();
        }
        catch (Exception e)
        {
            Debug.LogError($"[{nameof(MonsterGpuStatic)}] 静态表构建失败：{e}", this);
            Release();
            return;
        }

        Ready = true;
        if (verboseLog)
            if (verboseLog) Debug.Log($"[{nameof(MonsterGpuStatic)}] 静态表就绪（**启动期一次完成，不懒加载**，用时 {watch.ElapsedMilliseconds} ms）：" +
                      $"骨 {BoneCount} · 移动表 {TrackCount} 档 / {LocomotionElementCount:N0} 元素 · " +
                      $"受击表 {HitDirCount}方位×{HitBoneCount}骨×{HitTrackCount}档×{HitPhaseCount}相位×{HitTauCount}τ×{HitRigidBoneCount}骨 " +
                      $"= {HitElementCount:N0} 元素", this);
    }

    #region 派生：bindpose / 父骨 / 根→叶序 / 参与掩码 / 槽位→表下标

    [NonSerialized] private Matrix4x4[] _bindpose;
    [NonSerialized] private int[] _parent;
    [NonSerialized] private int[] _order;
    [NonSerialized] private uint[] _mask;
    [NonSerialized] private int[] _slotToIndex;
    [NonSerialized] private int[] _rigidOfBone;
    [NonSerialized] private int[] _renderBoneOfSlot;

    /// <summary>
    /// 从模板 prefab 派生静态骨骼数据。**临时实例化一下模板**（摆到很远的地方、算完立刻销毁）：
    /// 因为 humanoid 槽位映射要通过 <c>Animator.GetBoneTransform</c> 拿，而它必须先把这个 Animator
    /// 初始化过（一次都没 enable 过的 Animator 可能返回 null —— 烘焙侧踩过同一个坑）。
    /// </summary>
    private void DeriveRigData()
    {
        GameObject template = Instantiate(sourcePrefab, new Vector3(0f, -10000f, 0f), Quaternion.identity);
        template.hideFlags = HideFlags.HideAndDontSave;

        try
        {
            var smr = template.GetComponentInChildren<SkinnedMeshRenderer>(true);
            var animator = template.GetComponentInChildren<Animator>(true);
            if (smr == null || smr.sharedMesh == null || smr.bones == null || smr.bones.Length == 0)
            {
                throw new InvalidOperationException("模板上找不到 SkinnedMeshRenderer / mesh / bones");
            }

            if (animator != null)
            {
                animator.enabled = true;
                animator.Update(0f);        // 初始化 Avatar 骨骼映射（否则 GetBoneTransform 可能全 null）
            }

            BoneCount = smr.bones.Length;
            _bindpose = smr.sharedMesh.bindposes;      // isReadable:0 也读得到（已实测）
            if (_bindpose == null || _bindpose.Length != BoneCount)
                throw new InvalidOperationException($"bindposes 数量（{(_bindpose == null ? 0 : _bindpose.Length)}）与骨数（{BoneCount}）不符");

            ResolveHipsBoneIndex(smr, animator);
            BuildHierarchy(smr.bones);
            BuildBounds(smr);
            BuildRepackedMesh(smr);
            SourceBoneWeights = smr.sharedMesh.boneWeights;
            BuildHitBoneMask(animator);
            BuildRigidOfBone(smr, animator);
            BuildSlotToTableIndex();
        }
        finally
        {
            if (Application.isPlaying) Destroy(template);
            else DestroyImmediate(template);
        }
    }

    /// <summary>
    /// 找 Hips 在渲染骨数组里的下标。优先用 humanoid 槽位，拿不到时再用骨名兜底；
    /// 尸体绘制以它为根，找不到必须报错，不能在运行期悄悄画错根。
    /// </summary>
    private void ResolveHipsBoneIndex(SkinnedMeshRenderer smr, Animator animator)
    {
        HipsBoneIndex = -1;
        HipsBoneName = null;

        Transform hips = animator != null ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
        if (hips == null)
        {
            for (int i = 0; i < smr.bones.Length; i++)
            {
                Transform t = smr.bones[i];
                if (t != null && string.Equals(t.name, "Hips", StringComparison.OrdinalIgnoreCase))
                {
                    hips = t;
                    break;
                }
            }
        }

        if (hips != null)
        {
            for (int i = 0; i < smr.bones.Length; i++)
            {
                if (ReferenceEquals(smr.bones[i], hips))
                {
                    HipsBoneIndex = i;
                    HipsBoneName = hips.name;
                    break;
                }
            }
        }

        if (HipsBoneIndex < 0)
            throw new InvalidOperationException("找不到 Hips（humanoid 槽位与骨名兜底都失败）");
    }

    /// <summary>顶点缓冲里的一项（字段顺序 = <see cref="BuildRepackedMesh"/> 里声明的属性顺序）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct GpuVertex
    {
        public Vector3 position;
        public Vector3 normal;
        public Vector4 tangent;
        public Vector2 uv;
        public Vector4 boneIndices;     // TEXCOORD2
        public Vector4 boneWeights;     // TEXCOORD3
    }

    /// <summary>
    /// 重建一份带骨骼索引/权重通道的 mesh（**索引缓冲照抄源 mesh**，几何与源 mesh 完全一致）。
    /// 顶点位置/法线保持源 mesh 的数值（也就是 bindpose 空间）—— 因为蒙皮矩阵里已经含了 bindpose。
    /// </summary>
    private void BuildRepackedMesh(SkinnedMeshRenderer smr)
    {
        Mesh src = smr.sharedMesh;
        int vertexCount = src.vertexCount;

        Vector3[] positions = src.vertices;
        Vector3[] normals = src.normals;
        Vector4[] tangents = src.tangents;
        Vector2[] uvs = src.uv;
        BoneWeight[] weights = src.boneWeights;
        if (weights == null || weights.Length != vertexCount)
            throw new InvalidOperationException($"源 mesh 的 boneWeights 不可用（{weights?.Length ?? 0} / {vertexCount}）");

        var vertices = new GpuVertex[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            BoneWeight w = weights[i];
            vertices[i] = new GpuVertex
            {
                position = positions != null && i < positions.Length ? positions[i] : Vector3.zero,
                normal = normals != null && i < normals.Length ? normals[i] : Vector3.up,
                tangent = tangents != null && i < tangents.Length ? tangents[i] : new Vector4(1f, 0f, 0f, 1f),
                uv = uvs != null && i < uvs.Length ? uvs[i] : Vector2.zero,
                boneIndices = new Vector4(w.boneIndex0, w.boneIndex1, w.boneIndex2, w.boneIndex3),
                boneWeights = new Vector4(w.weight0, w.weight1, w.weight2, w.weight3),
            };
        }

        var mesh = new Mesh { name = src.name + " (GPU skin)" };
        mesh.indexFormat = src.indexFormat;
        mesh.SetVertexBufferParams(vertexCount, new[]
        {
            new VertexAttributeDescriptor(VertexAttribute.Position,  VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Normal,    VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Tangent,   VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 4, 0),
        });
        mesh.SetVertexBufferData(vertices, 0, 0, vertexCount, 0, MeshUpdateFlags.Default);

        for (int sub = 0; sub < src.subMeshCount; sub++)
            mesh.SetIndices(src.GetIndices(sub), src.GetTopology(sub), sub, false);
        mesh.RecalculateBounds();

        RepackedMesh = mesh;
    }

    /// <summary>剔除用的包围球：取模板 SMR 的 <c>localBounds</c>（按模型本地系），半径留 25% 余量。</summary>
    private void BuildBounds(SkinnedMeshRenderer smr)
    {
        Bounds b = smr.localBounds;
        BoundsCenter = b.center;
        BoundsRadius = b.extents.magnitude * 1.25f;
        if (BoundsRadius <= 0.01f) BoundsRadius = 2f;      // 兜底：拿不到就用一个够大的默认值
    }

    /// <summary>
    /// 渲染骨下标 → 物理骨下标：物理骨由**受击表的槽位表**（`rigidBoneSlots`）界定，
    /// 渲染骨由 <c>SkinnedMeshRenderer.bones</c> 界定，两边靠 <c>Animator.GetBoneTransform(槽位)</c> 对上
    /// （与烘焙 / 回放台同一把尺子：**按槽位，不按名字**）。
    /// </summary>
    private void BuildRigidOfBone(SkinnedMeshRenderer smr, Animator animator)
    {
        _rigidOfBone = new int[BoneCount];
        for (int i = 0; i < BoneCount; i++) _rigidOfBone[i] = -1;

        int[] rigidSlots = hitAsset.rigidBoneSlots;
        var indexOf = new Dictionary<Transform, int>(BoneCount);
        for (int i = 0; i < BoneCount; i++) indexOf[smr.bones[i]] = i;

        _renderBoneOfSlot = new int[(int)HumanBodyBones.LastBone];
        for (int i = 0; i < _renderBoneOfSlot.Length; i++)
            _renderBoneOfSlot[i] = -1;

        for (int slot = 0; slot < _renderBoneOfSlot.Length; slot++)
        {
            Transform t = animator != null ? animator.GetBoneTransform((HumanBodyBones)slot) : null;
            if (t != null && indexOf.TryGetValue(t, out int bone))
                _renderBoneOfSlot[slot] = bone;
        }

        int matched = 0;
        for (int r = 0; r < hitAsset.rigidBoneCount && r < rigidSlots.Length; r++)
        {
            Transform t = animator != null ? animator.GetBoneTransform((HumanBodyBones)rigidSlots[r]) : null;
            if (t == null) continue;
            if (!indexOf.TryGetValue(t, out int bone)) continue;

            _rigidOfBone[bone] = r;
            matched++;
        }

        if (matched < hitAsset.rigidBoneCount)
            if (verboseLog) Debug.LogWarning($"[{nameof(MonsterGpuStatic)}] 物理骨只对上 {matched}/{hitAsset.rigidBoneCount} 根：" +
                             "受击姿态的逐骨叠加会少覆盖这几根（其余照常）。", this);
    }

    /// <summary>父骨下标 + 根→叶顺序（与烘焙 / 回放台同一把尺子：按层级深度排）。</summary>
    private void BuildHierarchy(Transform[] bones)
    {
        var indexOf = new Dictionary<Transform, int>(BoneCount);
        for (int i = 0; i < BoneCount; i++) indexOf[bones[i]] = i;

        _parent = new int[BoneCount];
        _order = new int[BoneCount];
        var depth = new int[BoneCount];

        for (int i = 0; i < BoneCount; i++)
        {
            Transform t = bones[i];
            // ⚠⚠ 这里踩过一次**严重**的坑：写成 `TryGetValue(t.parent, out parentIndex)` 时，
            //   查找**失败不会写 out**，而 out 的参数语义是"一定被赋值" ⇒ 失败时留下的是 **0**（不是 -1）。
            //   根骨（Hips）的父级是 Armature 容器、**不在骨骼表里** ⇒ `_parent[0] = 0` ⇒
            //   趟② 里"沿父级往上走"的那句变成 0 → 0 → 0 的**死循环** ⇒ GPU 挂住 ⇒
            //   Windows 判定 GPU 超时（TDR，报 "Failed to present D3D11 swapchain due to device reset"）。
            //   ⇒ **查找失败必须显式落回 -1**。
            int parentIndex = -1;
            if (t != null && t.parent != null && indexOf.TryGetValue(t.parent, out int found))
                parentIndex = found;
            _parent[i] = parentIndex;
            depth[i] = Depth(t);
            _order[i] = i;
        }

        Array.Sort(_order, (x, y) => depth[x].CompareTo(depth[y]));   // 根→叶
        ValidateHierarchy();
    }

    /// <summary>
    /// 自检派生出来的层级：**根必须只有一个、父级必须排在子级之前、深度不能离谱**。
    /// 这几条一旦不成立，GPU 侧"沿父级往上走"就可能不收敛（挂住 ⇒ TDR，编辑器直接崩），
    /// 所以宁可在启动期就报出来，也不要让它跑到 GPU 上。
    /// </summary>
    private void ValidateHierarchy()
    {
        int roots = 0, maxDepth = 0, bad = 0;
        for (int i = 0; i < BoneCount; i++)
        {
            if (_parent[i] < 0) { roots++; continue; }
            if (_parent[i] >= BoneCount || _parent[i] == i) { bad++; continue; }

            int depth = 0;
            for (int p = _parent[i]; p >= 0 && depth <= BoneCount; p = _parent[p]) depth++;
            if (depth > 64) bad++;                       // 父级链不收敛 / 离谱的深度
            if (depth > maxDepth) maxDepth = depth;
        }

        if (roots != 1 || bad > 0)
        {
            if (verboseLog) Debug.LogError($"[{nameof(MonsterGpuStatic)}] 骨骼层级不合法：根 {roots} 个（应恰好 1 个）、异常项 {bad} 个 " +
                           $"（骨数 {BoneCount}）⇒ **不要提交绘制**，先把派生逻辑修对（趟② 会沿父级往上走，链不收敛会挂住 GPU）。", this);
        }
        else
        {
            if (verboseLog)
                if (verboseLog) Debug.Log($"[{nameof(MonsterGpuStatic)}] 骨骼层级自检通过：单根、最大深度 {maxDepth}（骨数 {BoneCount}）", this);
        }
    }

    /// <summary>
    /// 参与掩码（受击骨 × 物理骨，按 `RagdollBlend.MarkActive` 的规则）：
    /// 第 r 根物理骨参与"打第 h 根受击骨"当且仅当 —— r 在受击骨**子树**里，或 r 在**受击骨→Hips 的祖先链**上（含 Hips）。
    /// </summary>
    private void BuildHitBoneMask(Animator animator)
    {
        HitBoneCount = hitAsset.hitBoneCount;
        HitRigidBoneCount = hitAsset.rigidBoneCount;
        int[] hitSlots = hitAsset.hitBoneSlots;
        int[] rigidSlots = hitAsset.rigidBoneSlots;
        if (hitSlots == null || rigidSlots == null) throw new InvalidOperationException("受击表缺骨槽位表");

        _mask = new uint[HitBoneCount];
        for (int h = 0; h < HitBoneCount; h++)
        {
            uint bits = 0;
            for (int r = 0; r < Mathf.Min(HitRigidBoneCount, 32); r++)
            {
                if (Participates(rigidSlots[r], hitSlots[h])) bits |= 1u << r;
            }
            _mask[h] = bits;
        }

        if (animator == null)
            if (verboseLog) Debug.LogWarning($"[{nameof(MonsterGpuStatic)}] 模板上没有 Animator：参与掩码是按标准槽位层级算的（不依赖实例），继续。", this);
    }

    /// <summary>一根骨是否参与"打 hitSlot"这一记（子树 ∪ 祖先链，规则见上）。</summary>
    private static bool Participates(int rigidSlot, int hitSlot)
    {
        var rigid = (HumanBodyBones)rigidSlot;
        var hit = (HumanBodyBones)hitSlot;

        // ① 子树：从 rigid 往上走，路上遇到 hit ⇒ rigid 在 hit 的子树里
        for (var p = rigid; p != HumanBodyBones.LastBone; p = EnemyHitBoneMap.ParentSlot(p))
        {
            if (p == hit) return true;
        }

        // ② 祖先链：从 hit 往上走（含 Hips），路上遇到 rigid
        for (var p = hit; p != HumanBodyBones.LastBone; p = EnemyHitBoneMap.ParentSlot(p))
        {
            if (p == rigid) return true;
            if (p == HumanBodyBones.Hips) break;      // 锚点包含在内，再往上不属于"链"
        }

        return false;
    }

    /// <summary>受击骨**槽位** → 受击表 `hitBone` 下标（-1 = 这一档没有对应的格）。</summary>
    private void BuildSlotToTableIndex()
    {
        int slots = (int)HumanBodyBones.LastBone;
        _slotToIndex = new int[slots];
        for (int i = 0; i < slots; i++) _slotToIndex[i] = -1;

        for (int i = 0; i < slots; i++)
        {
            var source = (HumanBodyBones)i;
            HumanBodyBones tierB;
            if (hitBoneMap != null)
            {
                hitBoneMap.TryResolve(source, out _, out tierB);
            }
            else
            {
                tierB = EnemyHitBoneMap.DefaultTierB(source);
            }

            if (!EnemyHitBoneMap.HasTierB(tierB)) continue;      // 下半身：没有对应的格

            for (int h = 0; h < hitAsset.hitBoneCount; h++)
            {
                if (hitAsset.hitBoneSlots[h] == (int)tierB) { _slotToIndex[i] = h; break; }
            }
        }
    }

    private static int Depth(Transform t)
    {
        int d = 0;
        while (t != null && t.parent != null) { t = t.parent; d++; }
        return d;
    }

    #region 只读出口（尸体派生 / 开发期诊断）

    // TryGetBindpose 被 CorpseStaticAssets 用于预蒙皮 mesh 派生；其余接口给开发期诊断，
    // 派生数据本身仍在（GPU 侧 buffer 照旧在用）。

    /// <summary>渲染骨下标 → 受击表物理骨下标（-1 = 非物理骨）。诊断用：复算参与集合时要用。</summary>
    public bool TryGetRigidBoneIndex(int renderBone, out int rigidBone)
    {
        if (_rigidOfBone == null || renderBone < 0 || renderBone >= _rigidOfBone.Length)
        {
            rigidBone = -1;
            return false;
        }

        rigidBone = _rigidOfBone[renderBone];
        return rigidBone >= 0;
    }

    /// <summary>标准 Avatar 槽位 → SkinnedMeshRenderer.bones 下标。</summary>
    public bool TryGetRenderBoneIndex(HumanBodyBones slot, out int renderBone)
    {
        int index = (int)slot;
        if (_renderBoneOfSlot == null || index < 0 || index >= _renderBoneOfSlot.Length)
        {
            renderBone = -1;
            return false;
        }

        renderBone = _renderBoneOfSlot[index];
        return renderBone >= 0;
    }

    /// <summary>受击骨槽位 → 受击表 `hitBone` 下标（-1 = 这一档没有对应的格）。</summary>
    public int HitBoneIndexForSlot(HumanBodyBones slot)
    {
        int i = (int)slot;
        if (_slotToIndex == null || i < 0 || i >= _slotToIndex.Length) return -1;
        return _slotToIndex[i];
    }

    /// <summary>某个受击骨的参与掩码（bit r = 第 r 根物理骨参与，位号 = `rigidBoneSlots` 的顺序）。</summary>
    public bool TryGetHitMask(int hitBoneIndex, out uint bits)
    {
        if (_mask == null || hitBoneIndex < 0 || hitBoneIndex >= _mask.Length)
        {
            bits = 0u;
            return false;
        }

        bits = _mask[hitBoneIndex];
        return true;
    }

    /// <summary>bindpose（按渲染骨下标）：诊断用 —— 把"骨骼世界矩阵"折成"蒙皮矩阵"与 GPU 出口比时要用。</summary>
    public bool TryGetBindpose(int bone, out Matrix4x4 bindpose)
    {
        if (_bindpose == null || bone < 0 || bone >= _bindpose.Length)
        {
            bindpose = Matrix4x4.identity;
            return false;
        }

        bindpose = _bindpose[bone];
        return true;
    }

    #endregion

    #endregion

    #region 建 buffer + 一次性上传

    private void CreateAndUploadTables()
    {
        if (uploadChunkElements < 1) uploadChunkElements = 1;

        // ── 移动表 ──
        locomotion.EnsureLoaded();
        if (!locomotion.TryGetPoseArrays(out Vector3[] locoPos, out Quaternion[] locoRot))
            throw new InvalidOperationException("移动表姿态数组不可用");

        TrackCount = locomotion.trackCount;
        LocomotionElementCount = locomotion.totalElements;

        LocomotionPos = new GraphicsBuffer(GraphicsBuffer.Target.Structured, LocomotionElementCount, 12);
        LocomotionRot = new GraphicsBuffer(GraphicsBuffer.Target.Structured, LocomotionElementCount, 16);
        UploadArray(LocomotionPos, locoPos, LocomotionElementCount);
        UploadArray(LocomotionRot, locoRot, LocomotionElementCount);

        // 每档一格：(帧数, 起始元素下标, 速度值, 0)
        var tracks = new Vector4[TrackCount];
        for (int t = 0; t < TrackCount; t++)
        {
            tracks[t] = new Vector4(locomotion.trackFrameCount[t], locomotion.trackOffset[t], locomotion.velocities[t], 0f);
        }
        LocomotionTracks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, TrackCount, 16);
        LocomotionTracks.SetData(tracks);

        // ── 受击表 ──
        hitAsset.EnsureLoaded();
        if (!hitAsset.TryGetRawPoseBytes(out byte[] hitBytes, out int hitOffset, out long hitElements))
            throw new InvalidOperationException("受击表姿态数据不可用");

        HitDirCount = hitAsset.dirCount;
        HitTrackCount = hitAsset.trackCount;
        HitPhaseCount = hitAsset.phaseCount;
        HitTauCount = hitAsset.tauCount;
        HitElementCount = hitElements;
        HitFps = hitAsset.fps;

        HitPose = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)hitElements, 16);
        UploadQuaternionsFromBytes(HitPose, hitBytes, hitOffset, hitElements);

        // ── 骨骼 / 掩码 / 槽位映射 ──
        RigBindpose = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BoneCount, 64);
        RigBindpose.SetData(_bindpose);

        RigParent = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BoneCount, 4);
        RigParent.SetData(_parent);

        RigOrder = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BoneCount, 4);
        RigOrder.SetData(_order);

        HitBoneMask = new GraphicsBuffer(GraphicsBuffer.Target.Structured, HitBoneCount, 4);
        HitBoneMask.SetData(_mask);

        HitBoneSlotToIndex = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _slotToIndex.Length, 4);
        HitBoneSlotToIndex.SetData(_slotToIndex);

        RigidOfBone = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BoneCount, 4);
        RigidOfBone.SetData(_rigidOfBone);
    }

    /// <summary>分块上传（数组元素尺寸与 buffer stride 一致时可直接整块传）。</summary>
    private void UploadArray<T>(GraphicsBuffer dst, T[] src, int count)
    {
        int chunk = Mathf.Min(uploadChunkElements, Mathf.Max(1, count));
        for (int start = 0; start < count; start += chunk)
        {
            int n = Mathf.Min(chunk, count - start);
            dst.SetData(src, start, start, n);
        }
    }

    /// <summary>
    /// 把受击表的原始字节（`float4[count]`）分块上传。
    /// **不展开成 <c>Quaternion[]</c>**（60 MB 的表再复制一份托管数组不值得），用
    /// <see cref="MemoryMarshal.Cast{TFrom,TTo}(ReadOnlySpan{TFrom})"/> 直接当 float 读。
    /// </summary>
    private void UploadQuaternionsFromBytes(GraphicsBuffer dst, byte[] bytes, int dataOffset, long count)
    {
        int chunk = Mathf.Min(uploadChunkElements, (int)Math.Min(int.MaxValue, Math.Max(1, count)));
        var scratch = new Vector4[chunk];

        for (long start = 0; start < count; start += chunk)
        {
            int n = (int)Math.Min(chunk, count - start);
            var floats = MemoryMarshal.Cast<byte, float>(
                new ReadOnlySpan<byte>(bytes, dataOffset + (int)(start * 16L), n * 16));

            for (int i = 0; i < n; i++)
            {
                int b = i * 4;
                scratch[i] = new Vector4(floats[b], floats[b + 1], floats[b + 2], floats[b + 3]);
            }

            dst.SetData(scratch, 0, (int)start, n);
        }
    }

    /// <summary>诊断：报出"绘制/姿态合成要用到的东西"是否齐备（缺哪一项的症状都是"不报错但看不见"）。</summary>
    public string DescribeSetup()
    {
        var sb = new StringBuilder();
        sb.Append("就绪=").Append(Ready ? "✓" : "✗");
        sb.Append("　模板 prefab=").Append(sourcePrefab ? "✓ " + sourcePrefab.name : "✗ 空");
        sb.Append("　移动表=").Append(locomotion ? "✓ " + locomotion.name : "✗ 空");
        sb.Append("　受击表=").Append(hitAsset ? "✓ " + hitAsset.name : "✗ 空");
        sb.Append("　受击骨映射=").Append(hitBoneMap ? "✓ " + hitBoneMap.name : "（空 ⇒ 内置默认规则）");

        sb.Append("\n    骨=").Append(BoneCount)
          .Append("　移动档=").Append(TrackCount)
          .Append("　受击格=").Append(HitDirCount).Append('×').Append(HitBoneCount).Append('×')
          .Append(HitTrackCount).Append('×').Append(HitPhaseCount).Append('×')
          .Append(HitTauCount).Append('×').Append(HitRigidBoneCount);
        sb.Append("\n    包围球：中心 ").Append(BoundsCenter).Append("　半径 ").Append(BoundsRadius)
          .Append("（剔除趟按它算）");

        sb.Append("\n    重打包 mesh=");
        sb.Append(RepackedMesh
            ? "✓ " + RepackedMesh.name + "（顶点 " + RepackedMesh.vertexCount +
              " / 索引 " + RepackedMesh.GetIndexCount(0) + " / 子网格 " + RepackedMesh.subMeshCount + "）"
            : "✗ 空（绘制必空）");
        return sb.ToString();
    }

    private void Release()
    {
        LocomotionPos?.Dispose(); LocomotionPos = null;
        LocomotionRot?.Dispose(); LocomotionRot = null;
        LocomotionTracks?.Dispose(); LocomotionTracks = null;
        HitPose?.Dispose(); HitPose = null;
        RigBindpose?.Dispose(); RigBindpose = null;
        RigParent?.Dispose(); RigParent = null;
        RigOrder?.Dispose(); RigOrder = null;
        HitBoneMask?.Dispose(); HitBoneMask = null;
        HitBoneSlotToIndex?.Dispose(); HitBoneSlotToIndex = null;
        RigidOfBone?.Dispose(); RigidOfBone = null;
        if (RepackedMesh != null)
        {
            if (Application.isPlaying) Destroy(RepackedMesh);
            else DestroyImmediate(RepackedMesh);
        }
        RepackedMesh = null;
        SourceBoneWeights = null;
        Ready = false;
    }

    #endregion
}
