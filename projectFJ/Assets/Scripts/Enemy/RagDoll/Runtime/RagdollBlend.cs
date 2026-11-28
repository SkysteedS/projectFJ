using System;
using System.Collections.Generic;
using UnityEngine;

namespace RagDoll.Runtime
{
    /// <summary>
    /// <b>布娃娃与动画的混合层</b>（设计文档 §2 / §3.3 / §4 / §6 / §8.3 / §8.4）。
    ///
    /// <para>挂在<b>角色根节点</b>上，同级需要有 <c>Muscles</c> 层级（用菜单
    /// <c>RagDoll / Build Ragdoll</c> 建）。</para>
    ///
    /// <para><b>两条驱动路径</b>（互斥，由谁先开窗决定）：</para>
    /// <list type="bullet">
    /// <item><b>自驱动</b>（烘焙工具 / 基准在用）：<see cref="Hit"/> 只登记 →
    /// 由持有方**显式调用** <see cref="TickSelfDriven"/> 开窗并自己跑窗口时钟。
    /// <b>本组件不注册任何 Unity 生命周期回调</b>（原因见 <see cref="TickSelfDriven"/>）。</item>
    /// <item><b>外部驱动</b>（怪物层 A 档）：<see cref="BeginWindow"/> 开窗 +
    /// <see cref="AdvanceWindowExternal"/> 逐帧喂 τ / w（带"保持段无驱动"开关）+ <see cref="EndWindowExternal"/> 关窗 ——
    /// 窗口时钟与曲线归 CPU 侧代理（<c>EnemyWindowCurve</c>），本组件只负责物理执行。</item>
    /// </list>
    ///
    /// <para><b>骨骼的开启 / 复位 / 关闭全在本组件内部完成</b>，调用方不需要知道布娃娃是怎么开关的：</para>
    /// <list type="table">
    /// <item><term>常态</term><description>全 kinematic，不模拟、不写任何骨 → 画面 = 纯动画（§8，零成本）</description></item>
    /// <item><term>受击瞬间</term><description>划参与集合 → 复位到动画姿态 → 脱开 → 冲量（§6）</description></item>
    /// <item><term>窗口内</term><description>喂驱动目标 → 物理姿态按 <c>w</c> 混到 Target 骨（§3.3 / §4）</description></item>
    /// <item><term>窗口结束</term><description><c>w=0</c> → 收回 kinematic（§6.4）</description></item>
    /// </list>
    ///
    /// <para><b>性能约定</b>：每帧入口（<see cref="TickSelfDriven"/> / <see cref="AdvanceWindowExternal"/>）
    /// 及其调用链<b>不产生堆分配</b>，也不做 <c>GetComponent</c> / <c>Find</c> ——
    /// 所有引用在 <see cref="Start"/> 里缓存完毕。</para>
    /// </summary>
    [DisallowMultipleComponent]
    public class RagdollBlend : MonoBehaviour
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 常量

        const string MusclesRootName = "Muscles";

        #endregion

        #region 序列化参数

        [Header("表达窗口（§2）")]
        [Tooltip("窗口总时长（秒）。设计值 0.3–0.5")]
        public float windowSeconds = 0.4f;

        [Tooltip("窗口尖峰的混合值。1 = 尖峰处完全用物理姿态")]
        [Range(0f, 1f)] public float peakW = 1f;

        [Tooltip("**上升段占窗口的比例**。\n" +
                 "前半 0 → 尖峰（smoothstep，两端斜率都是 0）；后半 尖峰 → 0（线性）。\n" +
                 "设计文档要求上升 0.02–0.05s ⇒ 0.4s 窗口取 0.05–0.125")]
        [Range(0.01f, 0.99f)] public float riseFraction = 0.125f;

        [Tooltip("窗口结束后收回 kinematic（§6.4 硬复位）。常态就该是收着的")]
        public bool repinAfterWindow = true;

        [Header("锚点（§6.2）")]
        [Tooltip("这根骨在受击期间保持 kinematic，当作整条链的固定端。\n" +
                 "没有碰撞体 ⇒ 全放开的话布娃娃会穿过地面掉下去")]
        public HumanBodyBones pinnedBone = HumanBodyBones.Hips;

        [Header("物理偏移时间滤波（§8.4）")]
        [Tooltip("滤波时间常数 τ（秒）。0 = 关闭，退回逐帧直接插值（最原始行为，抖动最明显）。\n" +
                 "τ 越大 ⇒ 抖动压得越平，但滞后越大、「顿挫」（头停在某处再走）倾向越强。\n" +
                 "参考：0.01 轻微 / 0.02 中等（默认）/ 0.04 强 / 0.08 很明显。")]
        [Range(0f, 0.2f)] public float offsetFilterTau = 0.02f;

        #endregion

        #region 骨骼数据

        /// <summary>一根参与骨的全部缓存引用。建表时一次性取好，之后每帧只读。</summary>
        struct Bone
        {
            public HumanBodyBones slot;
            public Transform target;        // 渲染骨（Animator 驱动）
            public Transform targetParent;  // 它在 Target 层级里的父级 —— 相对旋转的参照系
            public Transform muscle;        // 对应的物理骨
            public Transform muscleParent;  // 物理骨的父级（= 关节的 connectedBody）—— "无驱动"时算当前相对旋转
            public Transform tip;           // 骨段末端 = Target 链上的下一个关节；没有孩子时 null
            public Rigidbody body;
            public ConfigurableJoint joint; // Hips 没有
            public Quaternion Jc;           // 关节坐标系在**子骨本地系**里的朝向（axis / secondaryAxis）
            public Quaternion Q0;           // 建关节时的相对旋转（子相对父）
            public int depth;               // Target 层级深度，用来排「根→叶」
        }

        /// <summary>按 depth 升序（根→叶）。<b>顺序是硬要求</b>，见 <see cref="BlendToTarget"/>。</summary>
        readonly List<Bone> bones = new List<Bone>();
        readonly Dictionary<HumanBodyBones, int> index = new Dictionary<HumanBodyBones, int>();
        readonly Dictionary<Transform, int> byTarget = new Dictionary<Transform, int>();

        /// <summary>建表后固定不变，缓存下来避免每帧读 <c>List.Count</c>。</summary>
        int boneCount;

        /// <summary>这一次受击解开了哪些骨。<b>独立数组</b>，不放进 <see cref="Bone"/> ——
        /// 它是 struct，<c>bones[i].active = x</c> 编译不过（CS1612）。</summary>
        bool[] active;

        Animator animator;
        Bone pinned;
        int pinnedIndex = -1;
        bool pinnedHasBody;

        #endregion

        #region 窗口状态

        float windowStart = -999f;
        bool windowOpen;
        float currentW;

        /// <summary>逐骨滤波后的偏移（= 动画系里的 <c>anim⁻¹·muscle</c>）。只在窗口内使用。</summary>
        Quaternion[] offsetFiltered;
        /// <summary>本帧的滤波系数，由 <see cref="offsetFilterTau"/> 与帧间隔算出。</summary>
        float filterAlpha;
        /// <summary>本窗口是否已把滤波器对齐过。跨窗口必须复位，否则会从上一轮残留值滑过去。</summary>
        bool filterPrimed;

        // 挂起的受击请求：Hit() 只登记，下一次 TickSelfDriven 里才执行（原因见 BeginWindow）
        bool pendingHit;
        int pendingIndex = -1;
        Vector3 pendingImpulse;
        float pendingAlong = 1f;

        /// <summary>
        /// 窗口是否由**外部驱动**（怪物层 A 档：代理持有时钟，逐帧喂 τ / w）。
        /// true 时本组件不碰窗口时序，只做外部调用的那几步；
        /// 自驱动路径（<see cref="Hit"/> + <see cref="TickSelfDriven"/>，烘焙工具 / 基准在用）保持原行为。
        /// </summary>
        bool externalWindowDriven;

        /// <summary>
        /// <b>驱动权重</b>（0…1）：关节目标的"动画成分"占多少。
        /// <list type="bullet">
        /// <item><c>1</c> = 目标就是动画姿态 ⇒ 完整驱动（打完自己站回去），与烘焙口径一致。</item>
        /// <item><c>0</c> = 目标就是**当前姿态** ⇒ 关节误差为 0、弹簧不出力，<b>无驱动</b>：
        /// 姿态被保持住，物理照旧自由演化（不钉住、不重置、不重新施力）。</item>
        /// <item>中间值 = 目标落在两者之间 ⇒ 拉力按比例减弱（回正段用它做平缓过渡，
        /// 避免"无驱动 → 全驱动"切变时弹簧对着一个大误差猛拉一下）。</item>
        /// </list>
        /// <para>由外部驱动路径逐帧指定（<see cref="AdvanceWindowExternal"/>）；开新窗口一律复位为 1
        /// ⇒ <b>单次受击与烘焙口径逐字一致</b>。</para>
        /// </summary>
        float driveWeight = 1f;

        #endregion

        #region 帧级缓存（每帧只读一次）

        float frameTime;
        float frameDelta;
        float frameW;

        /// <summary>窗口是否正在进行。</summary>
        public bool IsActive => windowOpen;
        /// <summary>当前混合权重。</summary>
        public float CurrentW => currentW;
        /// <summary>窗口已进行的秒数（未进行时为负）。</summary>
        public float Elapsed => windowOpen ? Time.time - windowStart : -1f;

        #endregion

        #region 生命周期

        void Start()
        {
            animator = GetComponentInChildren<Animator>();
            if (!animator || !animator.isHuman)
            {
                if (enableLogs) Debug.LogError($"[RagdollBlend] \"{name}\" 下面没有 humanoid Animator，关掉。", this);
                enabled = false;
                return;
            }

            var muscles = transform.Find(MusclesRootName);
            if (!muscles)
            {
                if (enableLogs) Debug.LogError($"[RagdollBlend] 找不到 {MusclesRootName}。菜单 RagDoll / Build Ragdoll 建一副。", this);
                enabled = false;
                return;
            }

            BuildBoneTable(muscles);

            // ⚠ 这里必须查 bones.Count，**不能查 boneCount** ——
            //   boneCount 是在 SortBonesRootToLeaf() 里才赋值的，而那一步在下面。
            //   查 boneCount 的话它此刻还是 0，于是每次进 Play 都会走"一根骨都没对上"并把组件关掉。
            //   （重构时把 bones.Count 换成 boneCount 引入过这个 bug。）
            if (bones.Count == 0)
            {
                if (enableLogs) Debug.LogError("[RagdollBlend] 一根骨都没对上。", this);
                enabled = false;
                return;
            }

            SortBonesRootToLeaf();
            AllocateRuntimeState();

            // 常态：收着。并且**先把骨架摆到基准再冻结** —— 此刻 active 还是空的，
            // 不摆的话 12 根刚体会带着预制体里那份静置姿态进 Play，
            // 之后第一次复位就是「从静置姿态瞬移到当前动画姿态」，物理基准来路不明。
            SnapAllBodiesToAnimation();
            PinAll();
        }

        #endregion

        #region 建表（Start 一次性）

        /// <summary>
        /// 扫 <c>Muscles</c> 层级建骨表。
        /// <para>骨骼定位走 <c>Animator.GetBoneTransform</c>（Avatar 映射），<b>不按名字猜</b> ——
        /// FBX 里骨骼的真实名字和 humanoid 槽位名通常不是一回事（§README）。</para>
        /// </summary>
        void BuildBoneTable(Transform muscles)
        {
            // Muscles 下每个物体的名字就是 HumanBodyBones 的枚举名
            foreach (var m in muscles.GetComponentsInChildren<Transform>(true))
            {
                if (m == muscles) continue;
                if (!Enum.TryParse(m.name, out HumanBodyBones slot)) continue;

                var t = animator.GetBoneTransform(slot);
                if (!t) continue;

                var j = m.GetComponent<ConfigurableJoint>();
                Transform muscleParent = null;
                Quaternion jc = Quaternion.identity;

                if (j)
                {
                    // 关节坐标系：本地 X = axis，本地 Y = secondaryAxis，本地 Z = 叉乘。
                    // 这是**子骨本地系**里的朝向，跟骨骼自己的 X/Y/Z 不重合 —— 换算时必须带上它。
                    Vector3 ax = j.axis, sec = j.secondaryAxis;
                    jc = Quaternion.LookRotation(Vector3.Cross(ax, sec), sec);
                    if (j.connectedBody) muscleParent = j.connectedBody.transform;
                }

                bones.Add(new Bone
                {
                    slot = slot,
                    target = t,
                    // ★ 用 Target 自己的父级，不用关节的 connectedBody：
                    //   相对旋转本来就是相对它的；而且这样对 Hips 也成立（Hips 没有关节）
                    targetParent = t.parent,
                    muscle = m,
                    muscleParent = muscleParent,
                    // ★ 骨段末端必须查 **Target** 的孩子，不能查 Muscles 的：
                    //   Muscles 树里 Chest 的第一个孩子是 Head（真正的下一节是 Neck），
                    //   而小臂 / 小腿 / 头在 Muscles 里是叶子 —— 照抄那棵树会得到 2 倍长的
                    //   力臂，或者力臂为 0（打上去只平移、不转）。
                    tip = t.childCount > 0 ? t.GetChild(0) : null,
                    body = m.GetComponent<Rigidbody>(),
                    joint = j,
                    Jc = jc,
                    // 建关节时子相对父的旋转。**必须取肌肉的**：Target 早被动画改过了，
                    // 只有 Muscles 还停在建骨架那一刻的姿势上。
                    Q0 = muscleParent ? Quaternion.Inverse(muscleParent.rotation) * m.rotation
                                      : Quaternion.identity,
                    depth = Depth(t),
                });
            }
        }

        /// <summary>
        /// 按 <b>根→叶</b> 排序并重建索引。
        ///
        /// <para><b>顺序是硬要求</b>：<see cref="BlendToTarget"/> 写世界旋转时，
        /// 父骨必须先写 —— 否则 Unity 用「还没混过的父级」反推 local，子骨要抵消
        /// 父级已经走过的部分，整体刚性转动会被逐节拧成香蕉形（§3.3）。</para>
        ///
        /// <para>⚠ <b>这里是 <see cref="index"/> 与 <see cref="byTarget"/> 唯一被填充的地方。</b>
        /// 不要在这里写 <c>index.Clear()</c> —— 建表阶段并不填它（填了也会被排序打乱），
        /// 清了就等于整个字典是空的，<see cref="Hit"/> 永远报「骨表里没有 XXX」。
        /// 这个 bug 在一次重构里出现过。</para>
        /// </summary>
        void SortBonesRootToLeaf()
        {
            bones.Sort((a, b) => a.depth.CompareTo(b.depth));
            boneCount = bones.Count;

            index.Clear();                  // 词典可能被重复初始化（域重载后重跑 Start），先清再填
            byTarget.Clear();
            for (int i = 0; i < boneCount; i++)
            {
                index[bones[i].slot] = i;
                byTarget[bones[i].target] = i;
                if (bones[i].slot == pinnedBone) pinnedIndex = i;
            }

            pinned = pinnedIndex >= 0 ? bones[pinnedIndex] : default;
            pinnedHasBody = pinned.body != null;
            if (!pinnedHasBody)
                if (enableLogs) Debug.LogWarning($"[RagdollBlend] 锚点 {pinnedBone} 没找到，受击时整条会往下掉。", this);
        }

        void AllocateRuntimeState()
        {
            active = new bool[boneCount];
            offsetFiltered = new Quaternion[boneCount];
        }

        static int Depth(Transform t) { int d = 0; while (t.parent) { t = t.parent; d++; } return d; }

        #endregion

        #region 唯一对外 API（§11）

        /// <summary>
        /// 施加一次受击。<b>参与集合、复位、脱开、驱动目标、开窗口、到点收回，全在组件内部完成。</b>
        /// <para>⚠ 本方法<b>只登记</b>，真正的动作发生在下一次 <see cref="TickSelfDriven"/>
        /// （自驱动路径的每帧入口）—— 所以调用方<b>必须自己每帧调它一次</b>，
        /// 且要晚于本帧动画求值（见 <see cref="TickSelfDriven"/>）。</para>
        /// </summary>
        /// <param name="bone">打在哪根骨上（<c>HumanBodyBones</c> 槽位名，不是骨骼的实际名字）</param>
        /// <param name="worldImpulse">世界系冲量（N·s）</param>
        /// <param name="alongBone">
        /// 作用点在骨段上的位置：0 = 关节处（施力点正好落在枢轴上，**转不动**），
        /// 1 = 骨段末端（力臂最大）。别用 0 —— 打不出转动；0.5 落在骨中点上。
        /// </param>
        public void Hit(HumanBodyBones bone, Vector3 worldImpulse, float alongBone = 1f)
        {
            if (!TryResolveHitBone(bone, out int i)) return;

            // ⚠ 只**登记**，真正的动作在下一次 TickSelfDriven 里做。原因见 BeginWindow：
            //   调用方多半在 Update 里调，而 Update 跑在动画求值之前。
            pendingIndex = i;
            pendingImpulse = worldImpulse;
            pendingAlong = alongBone;
            pendingHit = true;
        }

        /// <summary>
        /// **外部驱动路径**：直接开窗（不登记、不等 LateUpdate）—— 由怪物层 A 档的代理在
        /// **动画求值之后**调用；窗口时钟归调用方（随后用 <see cref="AdvanceWindowExternal"/> 喂 τ / w）。
        /// <para>顺序与自驱动路径完全一致：划参与集合 → 复位 → 脱开 → 冲量（共用 OpenWindowCore）。</para>
        /// </summary>
        /// <param name="bone">受击骨槽位。</param>
        /// <param name="worldImpulse">世界系冲量（N·s）。</param>
        /// <param name="alongBone">施力点沿骨段的位置（0 = 关节，1 = 骨段末端）。</param>
        public void BeginWindow(HumanBodyBones bone, Vector3 worldImpulse, float alongBone)
        {
            if (!TryResolveHitBone(bone, out int i)) return;

            OpenWindowCore(i, worldImpulse, alongBone);

            externalWindowDriven = true;    // 时钟从此归外部
            driveWeight = 1f;               // 新窗口一律满驱动 ⇒ 单次受击与烘焙口径逐字一致
            windowOpen = true;
        }

        /// <summary>
        /// **外部驱动路径**：用外部给的 τ / w 推进一帧（跟锚点 → 算滤波系数 → 喂驱动 → 混合）。
        /// τ 只用来让只读的 <see cref="Elapsed"/> 保持有意义（混合用的是 w）。
        /// </summary>
        /// <param name="tau">窗口已进行的秒数。</param>
        /// <param name="w">本帧权重（由外部按 <see cref="EnemyWindowCurve"/> 算出）。</param>
        /// <param name="driveWeight">
        /// 驱动权重 0…1（见 <see cref="driveWeight"/> 字段）：1 = 完整驱动（目标 = 动画姿态，
        /// 也就是那个"恢复动作"的来源）；0 = <b>无驱动</b>（目标 = 当前姿态 ⇒ 姿态被保持住，
        /// 物理照旧自由演化）。<b>连续受击的保持段传 0，回正段按进度把 0 渐变到 1。</b>
        /// 默认 1 ⇒ 首击与单次受击的行为一字不变。
        /// </param>
        public void AdvanceWindowExternal(float tau, float w, float driveWeight = 1f)
        {
            if (!windowOpen) return;

            this.driveWeight = Mathf.Clamp01(driveWeight);
            windowStart = Time.time - tau;
            currentW = w;
            frameW = w;
            frameDelta = Time.deltaTime;

            FollowPinnedBone();
            UpdateFilterAlpha();
            FeedJointTargets();
            BlendToTarget();
        }

        /// <summary>
        /// **外部驱动路径**：关窗（按 <see cref="repinAfterWindow"/> 收回 kinematic），
        /// 时钟交回内部（下次 <see cref="Hit"/> 又走自驱动）。
        /// </summary>
        public void EndWindowExternal()
        {
            windowOpen = false;
            currentW = 0f;
            filterPrimed = false;
            driveWeight = 1f;
            if (repinAfterWindow) PinInternal();
            externalWindowDriven = false;
        }

        /// <summary>受击骨 → 骨表下标；顺带做缺骨 / 缺刚体的开发期告警。</summary>
        /// <param name="bone">受击骨槽位。</param>
        /// <param name="i">骨表下标。</param>
        /// <returns>可用返回 true。</returns>
        bool TryResolveHitBone(HumanBodyBones bone, out int i)
        {
            if (!index.TryGetValue(bone, out i))
            {
                if (enableLogs) Debug.LogWarning($"[RagdollBlend] 骨表里没有 {bone}。", this);
                return false;
            }
            if (bones[i].body == null)
            {
                if (enableLogs) Debug.LogWarning($"[RagdollBlend] {bone} 没有 Rigidbody。", this);
                return false;
            }
            return true;
        }

        #endregion

        #region 窗口形状（§2 / §5.4）

        /// <summary>
        /// 窗口形状。<paramref name="t"/> 是归一化时间 0…1，返回 0…1。
        ///
        /// <para>上升段用 <b>smoothstep</b>（<c>3x²−2x³</c>），<b>两端斜率都是 0</b>。
        /// 这一点是实测出来的：原来用 ease-out（<c>1−(1−x)²</c>，起步最快），
        /// 于是「进入窗口的第一帧」就是整个窗口里最大的一次跳变 ——
        /// 0.125 × 0.4s = 50ms ≈ 3 帧，第一帧直接跳到 0.56，看上去就是「闪一下」。
        /// 换成 smoothstep 后第一帧只到 0.26，而且贴上尖峰时也不会有折角。</para>
        /// </summary>
        public float Shape(float t)
            => EnemyWindowCurve.Shape(t, riseFraction);

        /// <summary>
        /// <see cref="Shape"/> 的反函数：给定归一化权重 <paramref name="s"/>∈[0,1]（= w / peakW），
        /// 返回对应的归一化时间 t∈[0,1)。<b>自驱动路径的"窗口内重触发"</b>靠它把
        /// <c>windowStart</c> 反推回去（见 <see cref="BeginWindowFromPending"/>）。
        ///
        /// <para><b>取 Δ 更大的那一段</b>：上升段和衰减段在 s 上有重叠区间，
        /// 两段的反函数只有在 s=1 处才相等。取 Δ 大的那一段，保证算出的 t 落在
        /// 当前真正所处的那一段上 —— 否则会得到「倒退的时间」，w 反而往下走。</para>
        /// </summary>
        public float ShapeInverse(float s)
            => EnemyWindowCurve.ShapeInverse(s, riseFraction);

        #endregion

        #region 开窗 / 关窗（§6）

        /// <summary>
        /// 真正进入窗口：划集合 → 复位 → 脱开 → 冲量 → 开窗口。
        ///
        /// <para><b>必须在<b>本帧动画求值之后</b>调</b> —— 自驱动路径里就是持有方在帧末显式调
        /// <see cref="TickSelfDriven"/> 的那一帧（原先它是组件的 <c>LateUpdate</c>）；外部驱动路径
        /// 由代理在管理器的提交段（LateUpdate、排在相机之后）调 <see cref="BeginWindow"/>。
        /// 实测的 PlayerLoop 顺序：</para>
        /// <code>
        /// FixedUpdate                                   PhysX 步进
        /// Update/ScriptRunBehaviourUpdate               ← Hit() 通常在这里被调用
        /// PreLateUpdate/DirectorUpdateAnimationBegin    动画求值开始
        /// PreLateUpdate/DirectorUpdateAnimationEnd      动画写骨骼
        /// PreLateUpdate/ScriptRunBehaviourLateUpdate    ← 这里
        /// </code>
        /// <para>在 <c>Update</c> 里复位的话，抄到的是<b>上一帧</b>的蒙皮姿态，而同一帧的
        /// <c>LateUpdate</c> 又拿<b>这一帧</b>的动画去混合它 —— 窗口第一帧基准就错开一个动画帧，
        /// 动得越快越明显（表现就是「进入窗口那一下闪」）。</para>
        ///
        /// <para><b>⚠ 窗口已开着时再受击</b>：这里仍是"保留 w、把 <c>windowStart</c> 反推"的
        /// <b>软重启</b>（重开会让 <c>w</c> 一帧内从峰值掉到 0、画面「啪」地弹回动画）。
        /// <b>这条分支只服务自驱动路径</b>（烘焙 / 对拍 / 基准都不在窗口内重触发 ⇒ 实际走不到它）；
        /// <b>游戏侧的重触发由 CPU 侧代理统一处理</b>（窗口内再次受击 = 只续期、形变保持），
        /// 见 <c>EnemyProxy.Hit</c> / <c>EnemyProxy.StepHitWindow</c>。</para>
        /// </summary>
        void BeginWindowFromPending()
        {
            bool restart = windowOpen;
            float wNow = currentW;

            OpenWindowCore(pendingIndex, pendingImpulse, pendingAlong);
            driveWeight = 1f;           // 自驱动路径（烘焙 / 对拍 / 基准）永远满驱动

            if (restart)
            {
                // 本帧 t 从 Shape⁻¹(wNow) 出发 ⇒ 本帧 w 连续。currentW 不动，
                // 稍后由 AdvanceWindow 用同一个 t 重算，值仍是 wNow。
                float s0 = ShapeInverse(wNow / Mathf.Max(1e-4f, peakW));
                windowStart = Time.time - s0 * windowSeconds;
            }
            else
            {
                windowStart = Time.time;    // 首次：t=0 ⇒ w=0，入窗口不跳
                currentW = 0f;
                filterPrimed = false;       // 新窗口：滤波器直接对齐，不产生虚假过渡
            }

            windowOpen = true;
        }

        /// <summary>
        /// 开窗的**共享内核**（两条驱动路径的唯一实现，顺序是硬要求）：
        /// ① 划参与集合（这一击解开哪些骨）→ ② 复位到**这一帧**动画姿态 → ③ 除锚点外交给 PhysX → ④ 冲量。
        /// </summary>
        /// <param name="i">受击骨在骨表里的下标。</param>
        /// <param name="impulse">世界系冲量（N·s）。</param>
        /// <param name="alongBone">施力点沿骨段的位置。</param>
        void OpenWindowCore(int i, Vector3 impulse, float alongBone)
        {
            MarkActive(i);
            SnapAllBodiesToAnimation();
            ReleaseActive();
            ApplyImpulse(i, impulse, alongBone);
        }

        /// <summary>推进窗口计时，返回本帧的权重 <c>w</c>；已到点则关窗并返回 false。</summary>
        bool AdvanceWindow()
        {
            float t = (frameTime - windowStart) / Mathf.Max(1e-4f, windowSeconds);
            if (t >= 1f)
            {
                windowOpen = false;
                currentW = 0f;
                if (repinAfterWindow) PinInternal();
                return false;
            }

            currentW = peakW * Shape(t);
            return true;
        }

        #endregion

        #region ① 参与集合（§6.2）

        /// <summary>
        /// 只解开<b>跟这一击有关</b>的那条链 —— 打上半身时腿必须还是 kinematic。
        ///
        /// <para>不划集合的后果：所有骨一起放开，腿挂在锚点下面自由摆动，
        /// 于是「打胸口」变成「双脚翘起来」；而那一击根本不需要腿参与。</para>
        ///
        /// <para>⚠ <b>没解开的骨一根都不写</b>：它们停在动画姿态上（kinematic + 不参与混合）。
        /// 若照旧对它们做混合，读到的是上次冻结留下的陈旧姿态 —— 腿会在窗口里跳一下。</para>
        /// </summary>
        void MarkActive(int hit)
        {
            Array.Clear(active, 0, active.Length);

            MarkSubtree(bones[hit].target);         // 被打的骨 + 它的整条子树

            var t = bones[hit].target.parent;       // 再沿链往上，直到锚点（含）
            while (t)
            {
                if (byTarget.TryGetValue(t, out int k))
                {
                    active[k] = true;
                    if (bones[k].slot == pinnedBone) break;
                }
                t = t.parent;
            }
        }

        void MarkSubtree(Transform t)
        {
            if (byTarget.TryGetValue(t, out int k)) active[k] = true;
            for (int c = 0; c < t.childCount; c++) MarkSubtree(t.GetChild(c));
        }

        #endregion

        #region ②③⑤ 复位 / 脱开 / 收回（§6.4 / §8.3）

        /// <summary>
        /// ② 把物理骨摆到当前动画姿态（<b>全部</b>骨，不只看 <see cref="active"/>）。
        ///
        /// <para>⚠ <b>必须 Transform 和 Rigidbody 两个一起写。</b>
        /// 只写 <c>body.position</c> 的话物理体挪过去了、<b>Transform 没动</b>；
        /// 而 <c>Physics.SyncTransforms()</c> 是 <b>Transform → PhysX 的单向同步</b>，
        /// 于是它把<b>旧 Transform</b> 灌回物理体 —— <b>复位当场被撤销</b>。
        /// 工程里 <c>Physics.autoSyncTransforms = 0</c>，所以这个覆盖不会自动发生、
        /// 也不会自动被掩盖（§8.3）。</para>
        ///
        /// <para><b>★ 为什么是无条件的全量复位</b>（踩过的坑：多次受击后骨架可见地歪掉、
        /// 再打一下「整个上半身旋转」）：参与集合是<b>逐击重算</b>的，若复位跟着集合走 ——
        /// </para>
        /// <list type="bullet">
        /// <item>第 1 击打手臂 → 集合含 Spine/Chest/左臂链，这几根被放开并被打歪</item>
        /// <item>第 2 击打头 → 集合变成 Spine/Chest/Head，<b>手臂不在里面 ⇒ 跳过复位</b></item>
        /// </list>
        /// <para>⇒ 手臂永久停在第 1 击的歪姿态上，下一次一放开就是从一个错的基准开始。
        /// 设计约定是「每一次新窗口开启时把原生骨架的位姿复制给物理骨架」——
        /// <b>复制是全量的，只有「这一击解开哪些」才按集合</b>。两件事不能混。</para>
        ///
        /// <para>顺带也覆盖了窗口结束时的残留：<see cref="PinInternal"/> 只把刚体<b>冻在原地</b>、
        /// 不复位，不做全量覆盖的话上一轮姿态会一直留到下一次受击。</para>
        /// </summary>
        void SnapAllBodiesToAnimation()
        {
            // 顺序：根→叶。写父骨的 Transform 会把子骨一起带走，所以子骨必须在这之后再写一遍。
            for (int i = 0; i < boneCount; i++) WritePose(bones[i]);

            // 两边已经一致 ⇒ 这里是空操作，不会再撤销任何东西。
            // ★ 全流程只在这里同步一次：摆位/脱开/收回是同一次受击里的连续动作，
            //   各自再调一次纯属空跑（原来一次受击里调了 4 次）。
            Physics.SyncTransforms();
        }

        static void WritePose(in Bone b)
        {
            if (b.body == null) return;
            b.muscle.SetPositionAndRotation(b.target.position, b.target.rotation);
            b.body.position = b.target.position;
            b.body.rotation = b.target.rotation;
        }

        /// <summary>③ 脱开：参与集合里除锚点外全部交给 PhysX，并清掉速度（⇒ 冲量不叠加）。</summary>
        void ReleaseActive()
        {
            for (int i = 0; i < boneCount; i++)
            {
                if (!active[i]) continue;
                SetKinematic(bones[i], i == pinnedIndex);
            }
            // 位姿刚在上面写过，这里只改了 kinematic 标志，无需再次同步
        }

        /// <summary>⑤ 收回：<b>参与集合</b>全部 kinematic，物理停止。</summary>
        void PinInternal()
        {
            for (int i = 0; i < boneCount; i++)
            {
                if (!active[i]) continue;
                SetKinematic(bones[i], true);
            }
        }

        /// <summary>启动时的全量收回。<b>全部</b>骨，不只看 <see cref="active"/>。</summary>
        void PinAll()
        {
            for (int i = 0; i < boneCount; i++) SetKinematic(bones[i], true);
            Physics.SyncTransforms();
        }

        /// <summary>
        /// 切一根骨的 kinematic 状态，并把速度清零。
        /// <para>⚠ 顺序：<b>先清速度、最后才设 isKinematic</b>。
        /// kinematic 刚体不接受 velocity 赋值，顺序反了就是
        /// <c>Setting linear velocity of a kinematic body is not supported</c>。</para>
        /// </summary>
        static void SetKinematic(in Bone b, bool kinematic)
        {
            if (b.body == null) return;
            b.body.isKinematic = false;
            b.body.velocity = Vector3.zero;
            b.body.angularVelocity = Vector3.zero;
            b.body.isKinematic = kinematic;
            if (!kinematic) b.body.WakeUp();
        }

        #endregion

        #region ④ 冲量（§6.3）

        /// <summary>
        /// 冲量。<b>打在骨段上的一个点，不是打质心</b> —— <c>AddForce</c> 作用在质心上、
        /// 对刚体自身零力矩（质心已被挪到骨中点 <c>(0, L/2, 0)</c>），只会让整根骨平移。
        /// 也<b>绝不打 root</b>：力臂丢失 = 扭矩丢失 = 看起来像被吸走而不是被打。
        ///
        /// <para>⚠ 别在同一帧读 <c>velocity</c> 来验证它有没有生效：<c>AddForce</c> 是<b>累加</b>的，
        /// 要到物理步之后才反映到速度上，同帧读<b>永远是 0</b>（照这个假象改过一版，白改）。</para>
        /// </summary>
        void ApplyImpulse(int i, Vector3 imp, float alongBone)
        {
            var b = bones[i];
            if (b.body == null) return;

            Vector3 hitPos = b.muscle.position;
            if (b.tip)
            {
                Vector3 seg = b.tip.position - b.muscle.position;   // 骨段向量（复位后 = 动画姿态）
                hitPos += seg * Mathf.Clamp01(alongBone);
            }

            b.body.WakeUp();
            b.body.AddForceAtPosition(imp, hitPos, ForceMode.Impulse);
        }

        #endregion

        #region 每帧时序（§4）

        /// <summary>
        /// <b>自驱动路径的每帧入口</b>（原 <c>LateUpdate</c>，改成由持有方显式调用）。
        ///
        /// <para><b>为什么不再是 Unity 生命周期回调</b>：调用方（烘焙工具 / 基准）
        /// 本来就要自己决定时机；而注册回调会让"窗口由外部驱动"的实体（怪物层 A 档）
        /// <b>每帧白进一次、进去才发现该拒绝</b>。</para>
        ///
        /// <para><b>调用契约</b>：</para>
        /// <list type="bullet">
        /// <item>必须晚于本帧<b>动画求值</b>（即在 LateUpdate 相位调）——否则开窗复位抄到的是上一帧姿态，见 <see cref="BeginWindow"/>。</item>
        /// <item>每帧<b>恰好一次</b>（重复调用会多推进一步窗口时钟）。</item>
        /// <item>不接窗口的调用方（怪物层 A 档走外部驱动）<b>一次都不要调</b>。</item>
        /// </list>
        ///
        /// <para>职责只到「编排」为止：判窗口、跟锚点、喂驱动、混合，四件事各是一个方法。</para>
        /// </summary>
        public void TickSelfDriven()
        {
            if (boneCount == 0) return;
            if (externalWindowDriven) return;   // 窗口由外部（代理）驱动：本组件不碰时序

            // 每帧只读一次时间 —— Time.deltaTime / Time.time 都是 native 调用
            frameTime = Time.time;
            frameDelta = Time.deltaTime;

            // 受击的实际动作必须在动画求值之后（调用方保证），见 BeginWindow
            if (pendingHit) { pendingHit = false; BeginWindowFromPending(); }

            if (!windowOpen) { currentW = 0f; filterPrimed = false; return; }

            if (!AdvanceWindow()) return;
            frameW = currentW;

            FollowPinnedBone();
            UpdateFilterAlpha();
            FeedJointTargets();
            BlendToTarget();
        }

        /// <summary>
        /// 锚点每帧从动画抄姿态进来（无速度）。
        /// <para>不写的话角色一动画、锚点就留在原地，整条链会被扯开。
        /// ⚠ Transform + Rigidbody 一起写（原因见 <see cref="SnapAllBodiesToAnimation"/>）。</para>
        /// </summary>
        void FollowPinnedBone()
        {
            if (!pinnedHasBody || !pinned.body.isKinematic) return;
            pinned.muscle.SetPositionAndRotation(pinned.target.position, pinned.target.rotation);
            pinned.body.position = pinned.target.position;
            pinned.body.rotation = pinned.target.rotation;
        }

        /// <summary>
        /// ⑥ 喂驱动目标。<b>必须在混合之前</b>：混合会把 Target 覆盖成物理姿态，
        /// 算晚了读到的就是物理姿态 → 驱动变成「抵抗自己上一帧」的纯阻尼，没有回弹。
        ///
        /// <code>
        /// targetRotation = Jc⁻¹ · Q0⁻¹ · Q(t) · Jc
        ///   Q(t) = 动画此刻的相对旋转 = Inverse(父 Target) * 子 Target
        ///   Q0   = 建关节时的相对旋转（子相对父）
        ///   Jc   = 关节坐标系在子骨本地系里的朝向
        /// </code>
        /// <para><c>Q0⁻¹Q(t)</c> 是「相对建关节那一刻转了多少」，再共轭进关节系 —— 这才是 PhysX 要的量。</para>
        /// <para>⚠ 恒等元 ≠「保持现在的动画姿态」，而是「保持建关节时的姿势」（prefab 的 A-pose）——
        /// 所以<b>每帧必须喂</b>，否则弹簧会把骨拽向 A-pose（§6.2.1）。</para>
        ///
        /// <para><b>驱动权重 &lt; 1</b>（<see cref="driveWeight"/>）：这份驱动就是"打完自己站回去"的来源 ——
        /// 权重 0 时目标换成<b>物理骨当前姿态</b>，关节误差为 0 ⇒ 弹簧不出力，姿态被保持住
        /// （物理照旧自由演化，一点没被钉住）；中间值则是目标在"当前"与"动画"之间插值，
        /// 拉力按比例减弱 —— 回正段用它把驱动平缓地放回来，不会对着大误差猛拉一下。</para>
        /// </summary>
        void FeedJointTargets()
        {
            for (int i = 0; i < boneCount; i++)
            {
                var b = bones[i];
                if (!active[i] || b.joint == null) continue;

                // 目标 = 动画姿态（满驱动，与烘焙口径一致）；权重 < 1 时朝"此刻的自己"插过去
                Quaternion qAnim = b.targetParent
                    ? Quaternion.Inverse(b.targetParent.rotation) * b.target.rotation
                    : b.target.rotation;

                if (driveWeight < 1f && b.muscle && b.muscleParent)
                {
                    Quaternion qNow = Quaternion.Inverse(b.muscleParent.rotation) * b.muscle.rotation;
                    qAnim = Quaternion.Slerp(qNow, qAnim, driveWeight);   // 权重 0 ⇒ 目标 = 当前 ⇒ 零误差
                }

                b.joint.targetRotation = Quaternion.Inverse(b.Jc) * Quaternion.Inverse(b.Q0) * qAnim * b.Jc;
            }
        }

        /// <summary>
        /// ⑧ 把物理姿态按 <c>w</c> 混到渲染骨上。
        ///
        /// <para><b>在世界系里逐骨插值</b>（§2 的原式：<c>最终姿态 = Slerp(动画姿态, 物理姿态, w)</c>）。
        /// 根→叶 ⇒ 写子骨时父骨的世界旋转已经是混合后的，Unity 反推出的 local 自然自洽。</para>
        ///
        /// <para>⚠ <b>不要写成</b> <c>localRotation = Slerp(动画local, Inverse(父的世界) * 肌肉世界, w)</c>。
        /// 那个参照系是<b>混合到一半的父级</b>，子骨于是要抵消父级已经走过的部分 ——
        /// 设布娃娃整体相对动画有一个刚性转角 R，链上会得到 <c>R^w、R^(w²)、R^(w³)…</c>
        /// （w=0.5 时 30°→15°→7.5°），<b>整体刚性转动被逐节拧成香蕉形</b>。
        /// 世界系插值不会：<c>Slerp(A, R·A, w) = R^w·A</c>，每根骨都是同一个 <c>R^w</c>。</para>
        ///
        /// <para><b>只写参与集合</b> —— 没解开的骨留在动画姿态上，一根都不碰。</para>
        /// </summary>
        void BlendToTarget()
        {
            for (int i = 0; i < boneCount; i++)
            {
                var b = bones[i];
                if (!active[i]) continue;

                Quaternion animWorld = b.target.rotation;   // 写之前读 = Animator 这一帧刚写的纯动画
                b.target.rotation = MixBone(i, animWorld, b.muscle.rotation);
            }
            filterPrimed = true;
        }

        #endregion

        #region 混合权重滤波（§8.4）

        /// <summary>
        /// 算出本帧的滤波系数：一阶低通 <c>alpha = 1 − e^(−dt/τ)</c>。
        /// <para>公式里带 <c>dt</c> ⇒ <b>τ 与帧率无关</b>：同一个 τ 在 60fps 和 190fps 下
        /// 每秒钟吸收的量相同，手感一致。</para>
        /// </summary>
        void UpdateFilterAlpha()
        {
            filterAlpha = offsetFilterTau > 0f
                        ? 1f - Mathf.Exp(-Mathf.Max(1e-4f, frameDelta) / offsetFilterTau)
                        : 0f;
        }

        /// <summary>
        /// 单根骨的混合。<paramref name="animWorld"/> 是 Animator 本帧写的纯动画世界旋转。
        ///
        /// <para><b>无滤波时</b>就是 §2 的原式：<c>Slerp(anim, muscle, w)</c>。</para>
        ///
        /// <para><b>开滤波时</b>用幂恒等式改写成等价形式：</para>
        /// <code>
        /// Slerp(anim, muscle, w) ≡ anim · (anim⁻¹·muscle)^w
        ///                             └── offset ──┘
        /// </code>
        /// <para>两式数学等价（数值验证：2 万组随机 + 5 千组 180° 边界，最大偏差 3.4e-6°），
        /// 改写的唯一目的是把 <c>offset</c> 暴露出来做时间滤波 ——
        /// <b>只滤 offset 时只有物理偏离被延迟，动画那一侧原样通过</b>；
        /// 若去滤成品或 <c>muscle</c>，动画也会被拖慢，而且 offset 会被相对放大（§8.4「落地做法：偏移滤波」）。</para>
        ///
        /// <para><c>w = 0</c> 时 <c>offset^0 = 单位元</c> ⇒ 成品<b>恒等于纯动画</b>，
        /// §2 的末端精确性不破。</para>
        /// </summary>
        Quaternion MixBone(int i, Quaternion animWorld, Quaternion muscleWorld)
        {
            if (filterAlpha <= 0f || frameW <= 0f)
                return Quaternion.Slerp(animWorld, muscleWorld, frameW);

            Quaternion raw = Quaternion.Inverse(animWorld) * muscleWorld;

            // 一阶低通：让滤波状态向本帧实测偏移靠近 filterAlpha 的比例。
            // 本窗口第一帧直接对齐，否则会从上一轮的残留值滑过去。
            offsetFiltered[i] = filterPrimed
                ? Quaternion.Slerp(offsetFiltered[i], raw, filterAlpha)
                : raw;

            return animWorld * Pow(offsetFiltered[i], frameW);
        }

        /// <summary>
        /// 四元数的实数次幂 <c>q^t</c>：绕同一轴把转角缩放 <paramref name="t"/> 倍。
        ///
        /// <para><c>q = (sin(θ/2)·axis, cos(θ/2))</c> ⇒ <c>q^t = (sin(tθ/2)·axis, cos(tθ/2))</c>。</para>
        ///
        /// <para><b>两处必须显式处理</b>：</para>
        /// <list type="bullet">
        /// <item><c>q.w &lt; 0</c>：四元数双覆盖，同一个旋转有 ±q 两种表示，
        /// 不取短路径会算出「转 360−θ」。</item>
        /// <item>轴长趋 0：<c>q.w → ±1</c> 时轴没有定义，直接返回单位元（或 180°）。</item>
        /// </list>
        /// <para>⚠ Unity 的 <c>Quaternion</c> 无法表示超过 180° 的旋转，所以本函数假定
        /// 输入偏移的转角 ≤ 180°。实测偏移最大到过 179°，仍在范围内。</para>
        /// </summary>
        static Quaternion Pow(Quaternion q, float t)
        {
            if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);

            float s = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z);
            if (s < 1e-9f)
                return q.w >= 0f ? Quaternion.identity : new Quaternion(1f, 0f, 0f, 0f);

            float inv = 1f / s;
            float h2 = Mathf.Acos(Mathf.Clamp(q.w, -1f, 1f)) * t;
            float sn = Mathf.Sin(h2);
            return new Quaternion(q.x * inv * sn, q.y * inv * sn, q.z * inv * sn, Mathf.Cos(h2));
        }

        #endregion
    }
}
