using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// 开发期**分段计时**：Stopwatch 打点累加，读数为"每帧 µs"。
/// <para>关掉时每段只有一次 bool 判断（不打点、不分配）⇒ 可以直接留在正式路径上。</para>
/// </summary>
public sealed class PhaseMeter
{
    #region 字段与开关

    readonly string[] _names;
    readonly long[] _ticks;
    readonly int[] _counts;
    long _stamp;

    /// <summary>开关：只在开发期打开（基准的 GPU 池档会开）。</summary>
    public bool Enabled;

    #endregion

    #region 构造与计时 API（每帧调用）

    public PhaseMeter(params string[] names)
    {
        _names = names;
        _ticks = new long[names.Length];
        _counts = new int[names.Length];
    }

    /// <summary>取"打得最多的那一段"的次数当帧数（有的段在某一档里会整段跳过）。</summary>
    public int Frames
    {
        get
        {
            int max = 0;
            for (int i = 0; i < _counts.Length; i++) if (_counts[i] > max) max = _counts[i];
            return max;
        }
    }

    public void Begin()
    {
        if (Enabled) _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public void Mark(int phase)
    {
        if (!Enabled) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _ticks[phase] += now - _stamp;
        _counts[phase]++;
        _stamp = now;
    }

    public void Reset()
    {
        System.Array.Clear(_ticks, 0, _ticks.Length);
        System.Array.Clear(_counts, 0, _counts.Length);
    }

    #endregion

    #region 读数

    /// <summary>形如 <c>打包 61µs · 上传 210µs …　合计 1.02 ms/帧（500 帧）</c>。</summary>
    public string Describe()
    {
        int frames = Mathf.Max(1, Frames);
        double perTickUs = 1e6 / System.Diagnostics.Stopwatch.Frequency;
        long totalTicks = 0;
        var sb = new StringBuilder();
        for (int i = 0; i < _names.Length; i++)
        {
            if (i > 0) sb.Append(" · ");
            sb.Append(_names[i]).Append(' ').Append((_ticks[i] * perTickUs / frames).ToString("F0")).Append("µs");
            totalTicks += _ticks[i];
        }
        sb.Append("　合计 ").Append((totalTicks * perTickUs / frames / 1000.0).ToString("F2"))
          .Append(" ms/帧（").Append(frames).Append(" 帧）");
        return sb.ToString();
    }

    #endregion
}

/// <summary>
/// <b>B 档每帧提交器</b>：把 CPU 的提交记录打包成状态数组 → 上传 → 派发**三趟** compute
/// （剔除 / 写间接参数 / 姿态+蒙皮）→ 一次 `RenderMeshIndirect`。
///
/// <para>职责边界（见 [GPU绘制-实现架构.md](GPU绘制-实现架构.md) §6）：本类**不碰剔除逻辑、不碰骨骼数学**
/// —— 那些都在 <c>EnemyGpuAnim.compute</c> 里；这里只做"写数组、设常量、发命令"。</para>
///
/// <para>状态数组一条 = <b>4 个 float4</b>（64 B），刻意全用 float4 让 C# 与 HLSL 的逐字节对齐确定下来：
/// <c>[0] xyz=世界位置, w=速度值；[1] 根世界旋转；[2] 相位/受击锁定相位/τ/w；[3] 受击骨槽位/方位角/保留</c>。</para>
/// </summary>
[DisallowMultipleComponent]
public class MonsterGpuRenderer : MonoBehaviour
{
    #region 接线（Inspector）

    /// <summary>B 档绘制材质必须用的 shader（生产路径的绘制接线按它校验）。</summary>
    public const string GpuSkinShaderName = "Enemy/ToonGpuSkin";

    [Header("接线")]
    [Tooltip("静态表（MonsterGpuStatic）：两张表 + 骨骼层级 + 掩码都在它手里")]
    [SerializeField] private MonsterGpuStatic staticTables;

    [Tooltip("姿态合成用的 compute（EnemyGpuAnim.compute）")]
    [SerializeField] private ComputeShader animCompute;

    [Tooltip("剔除用的相机：留空则用 Camera.main（提交段在 LateUpdate、排在相机之后，拿到的就是本帧相机）")]
    [SerializeField] private Camera targetCamera;

    [Tooltip("状态数组容量：必须与 EnemySettings.capacity 一致（512）")]
    [SerializeField] private int capacity = 512;

    [Tooltip("视锥外扩（米）：给主渲染和阴影共用的保守范围")]
    [SerializeField, Min(0f)] private float cullFrustumMargin = 5f;

    [Header("日志")]
    [Tooltip("正常信息日志（就绪 / 接线 / 首次绘制提交）。告警和错误不受此开关影响")]
    [SerializeField] private bool verboseLog = false;

    [Tooltip("把每次提交的可见数打到 Console（开发期核对剔除用）")]
    [SerializeField] private bool logVisibleCount = false;

    [Header("绘制（P4）")]
    [Tooltip("B 档用的材质（改造后的 toon shader：Enemy/ToonGpuSkin）。留空 = 只算不画")]
    [SerializeField] private Material gpuMaterial;

    [Tooltip("绘制用的层（档 B 单位没有 GameObject，层只影响相机剔除）")]
    [SerializeField] private int drawLayer = 0;

    [Tooltip("B 档是否投影（与档 A 的 MeshRenderer 同口径；阴影阶段会复用本次提交的实例集）")]
    [SerializeField] private bool castShadows = true;

    [Tooltip("★ 生产路径的绘制接线（保持勾上）：Awake 里自己把「重打包 mesh + B 档材质」接好 ——\n" +
             "  · mesh 自取 staticTables.RepackedMesh；\n" +
             "  · 材质必须是 «Enemy/ToonGpuSkin»。若 gpuMaterial 挂的是别的 shader（例如档 A 那份 toon），\n" +
             "    就把它当**属性来源**、运行时按 GPU 皮肤 shader 重建一份（贴图/描边口径与档 A 一致）。\n" +
             "关掉它 = 只算姿态不画。")]
    [SerializeField] private bool autoWireDraw = true;

    #endregion

    #region GPU 资源与只读出口

    private GraphicsBuffer _states;        // float4 × capacity×4
    private GraphicsBuffer _visible;       // uint × capacity
    private GraphicsBuffer _visibleCount;  // uint × 1
    private GraphicsBuffer _drawArgs;      // 5 × uint（IndirectArguments：count=5、stride=4，见 Awake 的注）
    private GraphicsBuffer _animLocal;     // float4x4 × capacity×bone
    private GraphicsBuffer _finalWorld;    // float4x4 × capacity×bone
    private GraphicsBuffer _skinMatrices;  // float4x4 × capacity×bone

    private int _kCull, _kArgs, _kPose;

    /// <summary>蒙皮矩阵 buffer（B 档 shader 按实例号读它）。</summary>
    public GraphicsBuffer SkinMatrices => _skinMatrices;
    /// <summary>间接绘制参数（[1] = 本帧可见数）：间接绘制提交用它。</summary>
    public GraphicsBuffer DrawArgs => _drawArgs;
    /// <summary>可见列表（存记录下标；顺序是原子取号来的、**不承载语义**）—— 诊断时按它反查"某条记录落在第几个槽位"。</summary>
    public GraphicsBuffer VisibleList => _visible;
    /// <summary>本帧可见数（诊断：同步回读，**只在开发期用**）。</summary>
    public int LastVisibleCount { get; private set; }
    /// <summary>本帧提交的记录数。</summary>
    public int LastSubmittedCount { get; private set; }

    /// <summary>最近一次 <see cref="DescribeFrameState"/> 回读到的间接绘制 <c>instanceCount</c>（诊断用）。</summary>
    public uint LastDrawInstanceCount { get; private set; }

    #endregion

    #region 运行时缓冲（复用，不产生 GC）

    private Vector4[] _packed;                                        // 复用的打包缓冲（不产生 GC）
    private readonly Plane[] _planes = new Plane[6];
    private readonly Vector4[] _frustum = new Vector4[6];
    private readonly uint[] _argsInit = new uint[5];
    private readonly uint[] _zero = new uint[1];
    private readonly uint[] _readback = new uint[1];
    private readonly uint[] _argsReadback = new uint[5];   // 诊断用（同步回读）

    private Mesh _drawMesh;
    private bool _warnedNoStatic;
    private bool _loggedDrawSubmitted;
    private bool _loggedDrawSkipped;
    private bool _materialBound;                                       // 蒙皮矩阵 buffer / 骨数是否已绑上材质
    private Bounds _worldBounds = new Bounds(Vector3.zero, Vector3.one * 1000f);

    #endregion

    #region 状态与开发期开关

    /// <summary>就绪（静态表 + compute + 缓冲都建好了）。false 时 <see cref="Submit"/> 直接返回。</summary>
    public bool Ready { get; private set; }

    /// <summary>静态表（诊断 / 由它自取绘制 mesh 用）。</summary>
    public MonsterGpuStatic StaticTables => staticTables;

    /// <summary>实际用的剔除相机（诊断：CPU 镜像剔除要跟它对齐）。</summary>
    public Camera CullCamera => targetCamera != null ? targetCamera : Camera.main;

    /// <summary>
    /// 每帧打"提交 N / 可见 M"一行（原 Inspector 开关的公开版，给基准 / 开发期诊断用）。
    /// <para>⚠ 它每帧一次同步回读 + 一次字符串分配 ⇒ **开着它测出来的帧时间不是干净的数字**。</para>
    /// </summary>
    public bool LogVisibleCountPerFrame
    {
        get => logVisibleCount;
        set => logVisibleCount = value;
    }

    /// <summary>
    /// **开发期开关**：只跑 compute、不提交间接绘制（用来把"绘制 + 它带来的同步"单独拎出来）。
    /// ⚠ **当前无调用者**：原给基准里"只算不画"的对照档用，那个档已随 2026-10-14 的重做删除；
    /// 接口保留作开发期诊断。
    /// </summary>
    public bool SkipDraw { get; set; }

    /// <summary>**开发期开关**：临时关掉投影，供开发期诊断 / 基准对照使用。</summary>
    public bool CastShadows
    {
        get => castShadows;
        set => castShadows = value;
    }

    /// <summary>分段计时（开发期；见 <see cref="PhaseMeter"/>）。</summary>
    public readonly PhaseMeter Profile = new PhaseMeter(
        "打包+包围盒", "状态数组上传", "相机与视锥", "常量与清零",
        "派发①剔除", "派发②参数", "派发③姿态", "间接绘制提交");

    #endregion

    #region 生命周期与绘制接线

    private void Awake()
    {
        if (staticTables == null || !staticTables.Ready || animCompute == null)
        {
            Debug.LogError($"[{nameof(MonsterGpuRenderer)}] 还没就绪：跳过提交。三种可能 —— " +
                           "① staticTables / animCompute 没接；② 静态表构建失败（看 MonsterGpuStatic 的报错）；" +
                           "③ 执行顺序被反了（MonsterGpuStatic 带 [DefaultExecutionOrder(-100)]，应当先跑）。", this);
            return;
        }

        int bones = staticTables.BoneCount;
        capacity = Mathf.Max(1, capacity);
        _packed = new Vector4[capacity * EnemyGpuStatePacking.VectorsPerRecord];

        _states = new GraphicsBuffer(
            GraphicsBuffer.Target.Structured,
            capacity * EnemyGpuStatePacking.VectorsPerRecord, 16);
        _visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 4);
        _visibleCount = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
        // ⚠ 必须按 uint 计数/步长建（count=5、stride=4）：compute 里声明的是 RWStructuredBuffer<uint>，
        //   按"1 个 20 字节元素"建的话，shader 里的 _DrawArgs[1] 会落到第 20 字节 ⇒ 越界写被丢，
        //   instanceCount 永远是 0 ⇒ 一个实例都不画（**不报错**，只是看不见）。
        _drawArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 5, sizeof(uint));
        _animLocal = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * bones, 64);
        _finalWorld = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * bones, 64);
        _skinMatrices = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * bones, 64);

        _kCull = animCompute.FindKernel("CullCompact");
        _kArgs = animCompute.FindKernel("BuildDrawArgs");
        _kPose = animCompute.FindKernel("PoseSkin");

        // 静态表：三趟都用得上，一次绑好
        foreach (int k in new[] { _kCull, _kArgs, _kPose })
        {
            animCompute.SetBuffer(k, "_LocoPos", staticTables.LocomotionPos);
            animCompute.SetBuffer(k, "_LocoRot", staticTables.LocomotionRot);
            animCompute.SetBuffer(k, "_LocoTracks", staticTables.LocomotionTracks);
            animCompute.SetBuffer(k, "_HitPose", staticTables.HitPose);
            animCompute.SetBuffer(k, "_Bindpose", staticTables.RigBindpose);
            animCompute.SetBuffer(k, "_BoneParent", staticTables.RigParent);
            animCompute.SetBuffer(k, "_BoneOrder", staticTables.RigOrder);
            animCompute.SetBuffer(k, "_HitMask", staticTables.HitBoneMask);
            animCompute.SetBuffer(k, "_HitSlotToIndex", staticTables.HitBoneSlotToIndex);
            animCompute.SetBuffer(k, "_BoneRigid", staticTables.RigidOfBone);
            animCompute.SetBuffer(k, "_States", _states);
            animCompute.SetBuffer(k, "_Visible", _visible);
            animCompute.SetBuffer(k, "_VisibleCount", _visibleCount);
            animCompute.SetBuffer(k, "_DrawArgs", _drawArgs);
            animCompute.SetBuffer(k, "_AnimLocal", _animLocal);
            animCompute.SetBuffer(k, "_FinalWorld", _finalWorld);
            animCompute.SetBuffer(k, "_SkinMatrices", _skinMatrices);
        }

        // 静态规格
        animCompute.SetInt("_BoneCount", bones);
        animCompute.SetInt("_TrackCount", staticTables.TrackCount);
        animCompute.SetInt("_Capacity", capacity);
        animCompute.SetInt("_HitSlotCount", (int)HumanBodyBones.LastBone);
        animCompute.SetInt("_HitDirCount", staticTables.HitDirCount);
        animCompute.SetInt("_HitBoneCount", staticTables.HitBoneCount);
        animCompute.SetInt("_HitTrackCount", staticTables.HitTrackCount);
        animCompute.SetInt("_HitPhaseCount", staticTables.HitPhaseCount);
        animCompute.SetInt("_HitTauCount", staticTables.HitTauCount);
        animCompute.SetInt("_HitRigidBoneCount", staticTables.HitRigidBoneCount);
        animCompute.SetFloat("_HitFps", staticTables.HitFps);
        animCompute.SetVector("_BoundsCenterRadius",
            new Vector4(staticTables.BoundsCenter.x, staticTables.BoundsCenter.y, staticTables.BoundsCenter.z,
                        staticTables.BoundsRadius));

        Ready = true;
        if (verboseLog)
            if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] 就绪：容量 {capacity} × {bones} 骨；" +
                      $"状态数组 {capacity * 64} B、骨骼矩阵 {capacity * bones * 64 / 1048576f:F1} MB（两块内部产物 + 一块出口）", this);
        BindMaterialResources();     // 材质若已在 Inspector 里挂好，这里就把 buffer / 骨数绑上
        if (autoWireDraw) WireDrawForProduction();
    }

    /// <summary>
    /// **生产路径的绘制接线**：把 `Graphics.RenderMeshIndirect` 需要的两样接好 ——
    /// 重打包 mesh（自取静态表）与 B 档材质（要求 shader = <see cref="GpuSkinShaderName"/>）。
    /// <para>为什么必须由本类自己做：档 B 的单位是**代理**、没有 GameObject，没有任何业务方会在合适的
    /// 时机来调 <see cref="SetGpuMaterial"/> / <see cref="SetDrawMesh"/>。历史上这段接线一度只写在
    /// 那台可行性测试脚本里 ⇒ 正式路径从来不画（只在测试里画）。</para>
    /// <para>材质处理：<c>gpuMaterial</c> 已经是 GPU 皮肤 shader ⇒ 直接用；挂的是别的 shader（例如档 A 那份
    /// toon）⇒ 把它当**属性来源**，运行时重建一份 GPU 皮肤材质（贴图 / 描边 / 光照口径整份抄）。</para>
    /// </summary>
    private void WireDrawForProduction()
    {
        if (staticTables == null || !staticTables.Ready || staticTables.RepackedMesh == null)
        {
            Debug.LogError($"[{nameof(MonsterGpuRenderer)}] 绘制接线失败：静态表没就绪 / 重打包 mesh 为空 ⇒ B 档不会画。", this);
            return;
        }
        if (gpuMaterial == null)
        {
            Debug.LogError($"[{nameof(MonsterGpuRenderer)}] 绘制接线失败：Inspector 的 gpuMaterial 是空的 " +
                           "（它同时充当 B 档材质与「属性来源」）⇒ B 档不会画。", this);
            return;
        }

        Shader skin = Shader.Find(GpuSkinShaderName);
        if (skin == null)
        {
            Debug.LogError($"[{nameof(MonsterGpuRenderer)}] 找不到 shader「{GpuSkinShaderName}」⇒ B 档不会画。", this);
            return;
        }

        if (gpuMaterial.shader != skin)
        {
            Material source = gpuMaterial;
            gpuMaterial = new Material(skin) { name = source.name + " (GPU skin, runtime)" };
            gpuMaterial.CopyPropertiesFromMaterial(source);
            if (verboseLog)
                if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] gpuMaterial 挂的是「{source.name}」（shader " +
                          $"{source.shader.name}）—— 不是 B 档该用的 {GpuSkinShaderName}，已把它当属性来源、" +
                          $"运行时重建一份 GPU 皮肤材质（外观与档 A 一致）。", this);
        }

        SetGpuMaterial(gpuMaterial);                 // 绑蒙皮矩阵 buffer + 骨数（内部 BindMaterialResources）
        SetDrawMesh(staticTables.RepackedMesh);      // 写间接参数的 indexCount / startIndex / baseVertex

        if (verboseLog)
            if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] 生产路径绘制接线就绪：mesh「{staticTables.RepackedMesh.name}」" +
                      $"（顶点 {staticTables.RepackedMesh.vertexCount} / 索引 {staticTables.RepackedMesh.GetIndexCount(0)}）、" +
                      $"材质「{gpuMaterial.name}」（shader {gpuMaterial.shader.name}）、层 {drawLayer}、投影 {castShadows}", this);
    }

    private void OnDestroy()
    {
        Release(ref _states); Release(ref _visible); Release(ref _visibleCount); Release(ref _drawArgs);
        Release(ref _animLocal); Release(ref _finalWorld); Release(ref _skinMatrices);
        Ready = false;
    }

    private static void Release(ref GraphicsBuffer b)
    {
        b?.Dispose();
        b = null;
    }

    /// <summary>
    /// 指定间接绘制用的 mesh：**必须与静态表同源**（同一副骨架的模型）。它会写入间接参数的
    /// indexCount / startIndex / baseVertex（[1] instanceCount 由 compute 每帧写）。
    /// </summary>
    /// <param name="mesh">重打包后的 mesh（P4 的顶点布局那一步产出）。</param>
    public void SetDrawMesh(Mesh mesh)
    {
        _drawMesh = mesh;
        if (mesh == null)
        {
            _argsInit[0] = 0; _argsInit[1] = 0; _argsInit[2] = 0; _argsInit[3] = 0; _argsInit[4] = 0;
        }
        else
        {
            _argsInit[0] = mesh.GetIndexCount(0);
            _argsInit[1] = 0;                                  // 每帧由 BuildDrawArgs 覆盖
            _argsInit[2] = mesh.GetIndexStart(0);
            _argsInit[3] = mesh.GetBaseVertex(0);
            _argsInit[4] = 0;
        }

        if (_drawArgs != null) _drawArgs.SetData(_argsInit);
    }

    /// <summary>
    /// 指定 B 档材质（改造后的 toon shader）。不设 = 只跑 compute 不画（"只算不画"的开发期诊断模式）。
    /// <para>⚠ 顺带把**蒙皮矩阵 buffer 与骨数绑到材质上**：顶点阶段靠它们取骨骼矩阵，
    /// 漏绑的症状是"不报错、但一个都看不见"（未绑定的 StructuredBuffer 读到全零 ⇒ 顶点全塌到原点）。</para>
    /// </summary>
    public void SetGpuMaterial(Material material)
    {
        gpuMaterial = material;
        _loggedDrawSubmitted = false;
        _loggedDrawSkipped = false;
        _materialBound = false;
        BindMaterialResources();
    }

    /// <summary>把绘制材质需要的资源绑上去（buffer 是常驻的，绑一次即可）。</summary>
    private void BindMaterialResources()
    {
        if (gpuMaterial == null || _skinMatrices == null || staticTables == null) return;

        gpuMaterial.SetBuffer("_GpuSkinMatrices", _skinMatrices);
        gpuMaterial.SetFloat("_GpuBoneCount", staticTables.BoneCount);
        gpuMaterial.SetFloat("_GpuSkinBase", 0f);
        _materialBound = true;
    }

    #endregion

    #region 每帧提交

    /// <summary>
    /// **每帧提交**（由 <c>EnemyManager</c> 在 LateUpdate 提交段调用）：打包 → 上传 → 三趟派发。
    /// </summary>
    /// <param name="records">CPU 的提交缓冲（只读前 <paramref name="count"/> 条）。</param>
    /// <param name="count">本帧要绘制的单位数。</param>
    /// <returns>是否真的提交了（没就绪 / 没相机时不提交）。</returns>
    public bool Submit(EnemySubmitRecord[] records, int count)
    {
        if (!Ready || _states == null) return false;

        Camera cam = targetCamera != null ? targetCamera : Camera.main;
        if (cam == null)
        {
            if (!_warnedNoStatic)
            {
                _warnedNoStatic = true;
                if (verboseLog) Debug.LogWarning($"[{nameof(MonsterGpuRenderer)}] 没有剔除用的相机（targetCamera 空且没有 Camera.main）：跳过提交。", this);
            }
            return false;
        }

        count = Mathf.Clamp(count, 0, capacity);
        LastSubmittedCount = count;
        Profile.Begin();

        // ① 打包（4 个 float4/条；字段顺序见类注释）+ 顺手收紧绘制用的包围盒
        float radius = staticTables != null ? staticTables.BoundsRadius : 4f;
        Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        for (int i = 0; i < count; i++)
        {
            EnemySubmitRecord r = records[i];
            EnemyGpuStatePacking.Pack(r, _packed, i);

            min = Vector3.Min(min, r.Position);
            max = Vector3.Max(max, r.Position);
        }

        if (count > 0)
        {
            // 整批粗剔除用（per-instance 剔除在 compute 里；太大的盒子会让粗剔除失效）
            Vector3 pad = new Vector3(radius, radius, radius);
            _worldBounds.SetMinMax(min - pad, max + pad);
        }

        Profile.Mark(0);            // 打包 + 包围盒（到上传之前为止）

        // ⚠ 这一格要是很大，就是"上传在等 GPU"（驱动的上传暂存要回收就得等本帧 GPU 干完），不是 CPU 拷贝慢
        if (count > 0)
            _states.SetData(
                _packed, 0, 0,
                count * EnemyGpuStatePacking.VectorsPerRecord);
        Profile.Mark(1);            // 状态数组上传（32 KB）

        // ② 视锥平面（本帧相机；提交段排在相机之后，所以这是本帧的）
        GeometryUtility.CalculateFrustumPlanes(cam, _planes);
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = _planes[i].normal;
            _frustum[i] = new Vector4(n.x, n.y, n.z, _planes[i].distance);
        }
        animCompute.SetVectorArray("_Frustum", _frustum);
        animCompute.SetFloat("_CullMargin", cullFrustumMargin);
        animCompute.SetInt("_StateCount", count);
        Profile.Mark(2);

        // ③ 计数清零（4 字节：与其为一个 kernel 派发一次，不如 CPU 直接写）
        _zero[0] = 0u;
        _visibleCount.SetData(_zero);
        Profile.Mark(3);

        // ④ 三趟：剔除 → 收尾写参数 → 姿态+矩阵
        if (count > 0) animCompute.Dispatch(_kCull, (count + 63) / 64, 1, 1);
        Profile.Mark(4);
        animCompute.Dispatch(_kArgs, 1, 1, 1);
        Profile.Mark(5);
        animCompute.Dispatch(_kPose, capacity, 1, 1);
        Profile.Mark(6);

        // ⑤ 间接绘制（P4）：`instanceCount` 由 compute 写在 args 里，这里**不回读**（零回读口径）
        if (gpuMaterial != null && _drawMesh != null && !SkipDraw)
        {
            var rp = new RenderParams(gpuMaterial)
            {
                worldBounds = _worldBounds,                                  // 整批粗剔除；per-instance 在 compute 里
                shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                receiveShadows = true,
                layer = drawLayer,
            };
            Graphics.RenderMeshIndirect(in rp, _drawMesh, _drawArgs, 1);

            if (!_loggedDrawSubmitted)
            {
                _loggedDrawSubmitted = true;
                if (verboseLog)
                    if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] B 档绘制已提交：mesh「{_drawMesh.name}」" +
                              $"材质「{gpuMaterial.name}」（shader {gpuMaterial.shader.name}）层 {drawLayer} 投影 {castShadows}；" +
                              $"instanceCount 由 compute 写、CPU 不回读", this);
            }
        }
        else if (!_loggedDrawSkipped)
        {
            _loggedDrawSkipped = true;
            if (SkipDraw)
            {
                if (verboseLog)
                    if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] 按 SkipDraw 跳过 B 档绘制（只跑 compute）—— 基准的对照档。", this);
            }
            else
            {
                if (verboseLog) Debug.LogWarning($"[{nameof(MonsterGpuRenderer)}] 跳过 B 档绘制：" +
                                 $"材质 {(gpuMaterial != null ? "✓" : "✗（SetGpuMaterial 没调？）")}、" +
                                 $"mesh {( _drawMesh != null ? "✓" : "✗（SetDrawMesh 没调？）")}" +
                                 " —— compute 照常跑，只是不画。", this);
            }
        }

        Profile.Mark(7);            // 间接绘制提交（含 RenderParams 构造）
        if (logVisibleCount) LogVisibleCount();
        return true;
    }

    #endregion

    #region 诊断（开发期专用；含同步回读）

    /// <summary>把本帧可见数读回来（**同步回读，会 stall**：只给开发期核对用，运行期不许调）。</summary>
    /// <returns>本帧可见单位数。</returns>
    public int ReadVisibleCount()
    {
        if (_visibleCount == null) return 0;
        _visibleCount.GetData(_readback);
        LastVisibleCount = (int)_readback[0];
        return LastVisibleCount;
    }

    private void LogVisibleCount()
    {
        int visible = ReadVisibleCount();
        if (verboseLog) Debug.Log($"[{nameof(MonsterGpuRenderer)}] 本帧提交 {LastSubmittedCount}，剔除后可见 {visible}", this);
    }

    // ══════════════════════════════════════════════════════════
    //  诊断（开发期专用；两个方法里都有**同步回读**，会 stall 流水线）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// 接线自检：把"要真画出东西"所需的东西逐项报出来。
    /// <para>这几项失败的症状**全都是"不报错、但看不见"**（未绑定的 StructuredBuffer 读全零 ⇒ 顶点塌到原点），
    /// 所以宁可打印得啰嗦一点。</para>
    /// </summary>
    public string DescribeSetup()
    {
        var sb = new StringBuilder();
        sb.Append("就绪=").Append(Ready ? "✓" : "✗");
        sb.Append("　静态表=").Append(staticTables
            ? (staticTables.Ready ? "✓" : "✗ 没就绪（看它的报错）")
            : "✗ 空");
        sb.Append("　compute=").Append(animCompute ? "✓ " + animCompute.name : "✗ 空");
        sb.Append("　容量=").Append(capacity);
        sb.Append("　剔除相机=").Append(targetCamera ? "✓ " + targetCamera.name : "（空 ⇒ 落回 Camera.main）");

        sb.Append("\n    材质=");
        if (gpuMaterial)
        {
            sb.Append("✓ ").Append(gpuMaterial.name)
              .Append("（shader ").Append(gpuMaterial.shader ? gpuMaterial.shader.name : "✗ 空").Append("）")
              .Append("　蒙皮资源已绑=").Append(_materialBound ? "✓" : "✗（buffer 没绑上 ⇒ 顶点塌到原点）");
        }
        else
        {
            sb.Append("✗ 空（SetGpuMaterial 没调 ⇒ 只算不画）");
        }

        sb.Append("\n    mesh=");
        sb.Append(_drawMesh
            ? "✓ " + _drawMesh.name + "（顶点 " + _drawMesh.vertexCount + " / 索引 " + _drawMesh.GetIndexCount(0) + "）"
            : "✗ 空（SetDrawMesh 没调 ⇒ 只算不画）");

        sb.Append("\n    层=").Append(drawLayer)
          .Append("　投影=").Append(castShadows ? "On" : "Off")
          .Append("　绘制已提交过=").Append(_loggedDrawSubmitted ? "✓" : "✗")
          .Append("　绘制被跳过过=").Append(_loggedDrawSkipped ? "⚠ 是" : "否");

        sb.Append("\n    上一次提交：提交 ").Append(LastSubmittedCount)
          .Append(" 条，可见 ").Append(LastVisibleCount);
        return sb.ToString();
    }

    /// <summary>本帧运行状态：**同步回读**可见数 + 间接绘制参数 + 整批包围盒（开发期核对用）。</summary>
    public string DescribeFrameState()
    {
        if (_drawArgs == null || _visibleCount == null) return "缓冲还没建（未就绪）";

        _drawArgs.GetData(_argsReadback);
        int visible = ReadVisibleCount();
        LastDrawInstanceCount = _argsReadback[1];
        return "GPU 可见 " + visible + "/" + LastSubmittedCount +
               "　args[indexCount=" + _argsReadback[0] + " instanceCount=" + _argsReadback[1] +
               " startIndex=" + _argsReadback[2] + " baseVertex=" + _argsReadback[3] + "]" +
               "　包围盒 center=" + _worldBounds.center + " size=" + _worldBounds.size;
    }

    #endregion
}
