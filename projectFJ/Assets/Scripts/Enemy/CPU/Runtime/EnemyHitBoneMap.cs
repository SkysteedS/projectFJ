using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// <b>受击骨映射表</b>：伤害结算给出的"命中骨" → **两档各自实际使用的那根骨**。
///
/// <para><b>为什么需要它</b>：两档能用的骨集合根本不同 ——</para>
/// <list type="bullet">
/// <item><b>档 A</b>（真布娃娃）：只有 `Muscles` 表里的 **12 根**能受力
/// （Hips / Spine / Chest / Head / 左右上臂 / 左右下臂 / 左右上腿 / 左右下腿）。
/// 给别的骨会走 `RagdollBlend.TryResolveHitBone` 的"骨表里没有 X"告警、这一记无效。</item>
/// <item><b>档 B</b>（查表）：受击表只烘了 **4 根**受击骨（Head / Chest / 左右上臂），
/// 8 个方位、`[dir][hitBone][track][phase][tau][rigidBone]` 的 `hitBone` 轴就是这 4 格。</item>
/// </list>
///
/// <para><b>谁用</b>：管理器在打包受击时解析一次（<c>EnemyManager.TriggerHit</c>），
/// 之后**档 A 的施力与档 B 的提交记录拿到的都是"已经解析好的骨"** —— 下游不再做第二份映射。</para>
///
/// <para><b>不填也能跑</b>：没配到的骨按内置默认规则兜底（<see cref="DefaultTierA"/> /
/// <see cref="DefaultTierB"/>），伤害倍率兜底为 1；资产里只填你想覆盖的那几条即可。</para>
///
/// 设计见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §5.2 / §9、[GPU绘制-实现架构.md](../GPU/GPU绘制-实现架构.md) §4。
/// </summary>
[CreateAssetMenu(fileName = "EnemyHitBoneMap", menuName = "Enemy/受击骨映射表")]
public class EnemyHitBoneMap : ScriptableObject
{
    #region 配置（映射条目）

    /// <summary>一条映射：一个命中骨 → 两档各自实际使用的骨。</summary>
    [Serializable]
    public struct Entry
    {
        [Tooltip("伤害结算给出的命中骨（标准 avatar 骨骼槽位；`LastBone` 是哨兵，不要填）")]
        public HumanBodyBones source;

        [Tooltip("档 A 用哪根：必须是布娃娃 Muscles 表里的 12 根之一。" +
                 "填别的会走 RagdollBlend 的「骨表里没有 X」告警 ⇒ 那一记对档 A 无效")]
        public HumanBodyBones tierA;

        [Tooltip("档 B 用哪根：必须是受击表烘过的 4 根之一（Head / Chest / 左右上臂）。" +
                 "填别的查表会落空 ⇒ 管理器启动时会告警。" +
                 "下半身（腿 / 脚 / 脚趾）请填 `LastBone` = **没有档 B 的格**（表里没有腿）")]
        public HumanBodyBones tierB;

        [Tooltip("命中该源骨时的伤害倍率；最终伤害 = 子弹伤害 × 本倍率")]
        [Min(0.01f)] public float damageMultiplier;
    }

    /// <summary>显式配置的映射（**不要求填满**：没配到的走内置默认规则）。</summary>
    public List<Entry> entries = new List<Entry>();

    // ── 查表缓存（OnEnable / OnValidate 重建，运行期 O(1)）──
    [NonSerialized] private HumanBodyBones[] _tierA;
    [NonSerialized] private HumanBodyBones[] _tierB;
    [NonSerialized] private float[] _damageMultiplier;

    private const int SlotCount = (int)HumanBodyBones.LastBone;   // LastBone 是哨兵，不参与

    #endregion

    #region 骨集合常量（两档各自的合法取值）

    /// <summary>布娃娃 Muscles 表里的那 12 根（档 A 的合法取值）。</summary>
    private static readonly HumanBodyBones[] RagdollBones =
    {
        HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.Head,
        HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm,
        HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm,
        HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg,
        HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg,
    };

    /// <summary>受击表烘过的那 4 根受击骨（档 B 的合法取值，与受击资产 `hitBoneSlots` 对应）。</summary>
    private static readonly HumanBodyBones[] TableHitBones =
    {
        HumanBodyBones.Head, HumanBodyBones.Chest,
        HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm,
    };

    /// <summary>
    /// **"这根骨没有档 B 的格"** 的编码：就是 <see cref="HumanBodyBones.LastBone"/>（它是哨兵、不是真骨）。
    /// 现在只有下半身会用到它 —— 受击表是按"打上半身"烘的，腿 / 脚 / 脚趾没有对应的格，
    /// 见 <see cref="IsLowerBody"/>。
    /// </summary>
    public const HumanBodyBones NoTierB = HumanBodyBones.LastBone;

    /// <summary>解析出来的档 B 骨**有没有**对应的格（<see cref="NoTierB"/> 表示没有）。</summary>
    /// <param name="tierB">解析结果。</param>
    public static bool HasTierB(HumanBodyBones tierB) => tierB != NoTierB;

    /// <summary>档 A 的合法骨集合（诊断 / 校验用）</summary>
    public static IReadOnlyList<HumanBodyBones> ValidTierABones => RagdollBones;

    /// <summary>档 B 的合法骨集合（= 受击表烘过的那 4 根）</summary>
    public static IReadOnlyList<HumanBodyBones> ValidTierBBones => TableHitBones;

    #endregion

    #region 生命周期（缓存重建 / 默认填充）

    private void OnEnable() => Rebuild();
    private void OnValidate() => Rebuild();

    /// <summary>资产第一次创建时（右键 Create）自动按默认规则填满，省得手填。</summary>
    private void Reset() => FillDefaults();

    /// <summary>按内置默认规则重填整张表（Inspector 右键）。</summary>
    [ContextMenu("按默认规则重填")]
    public void FillDefaults()
    {
        entries.Clear();
        for (int i = 0; i < SlotCount; i++)
        {
            var source = (HumanBodyBones)i;
            entries.Add(new Entry
            {
                source = source,
                tierA = DefaultTierA(source),
                tierB = DefaultTierB(source),
                damageMultiplier = 1f,
            });
        }

        Rebuild();
    }

    #endregion

    #region 默认规则（层级表 + 最近匹配）

    /// <summary>
    /// **默认规则（档 A）**：命中骨自己没有物理体时，**沿层级往上找最近的有物理的骨**
    /// （往上到根都没有才往下找，见 <see cref="NearestInSet"/>）。
    /// </summary>
    public static HumanBodyBones DefaultTierA(HumanBodyBones source) => NearestInSet(source, RagdollBones);

    /// <summary>
    /// **默认规则（档 B）**：命中骨自己没有烘过的格时，**沿层级往上找最近的有烘焙的骨**。
    /// <para>⚠ <b>下半身（腿 / 脚 / 脚趾）一律不映射</b>（<see cref="NoTierB"/>）：受击表是按"打上半身"烘的，
    /// 没有腿的格 —— 与其拿躯干那一格硬凑（看起来像"打腿结果胸口在动"），不如干脆不演。
    /// 代价是**打腿对档 B 单位完全没有受击表现**（管理器会丢弃这一记并告警一次）。</para>
    /// </summary>
    public static HumanBodyBones DefaultTierB(HumanBodyBones source)
        => IsLowerBody(source) ? NoTierB : NearestInSet(source, TableHitBones);

    /// <summary>下半身（腿 / 脚 / 脚趾）：受击表里没有对应的格。</summary>
    private static bool IsLowerBody(HumanBodyBones slot) => slot switch
    {
        HumanBodyBones.LeftUpperLeg or HumanBodyBones.RightUpperLeg or
        HumanBodyBones.LeftLowerLeg or HumanBodyBones.RightLowerLeg or
        HumanBodyBones.LeftFoot or HumanBodyBones.RightFoot or
        HumanBodyBones.LeftToes or HumanBodyBones.RightToes => true,
        _ => false,
    };

    /// <summary>
    /// 标准 humanoid 槽位的**父级表**（布娃娃与受击表都只有一部分骨，要"沿层级往上找"就得有这个）。
    /// 只描述标准 avatar 的父子关系；`Hips` 是根 ⇒ 返回 <see cref="HumanBodyBones.LastBone"/> 表示"没有父级"。
    /// <para><b>公开</b>是因为 GPU 侧算"参与掩码"（受击骨子树 ∪ 受击骨→Hips 祖先链）也要用同一张父子表 ——
    /// 只留一处，免得两边各写一份漂移。</para>
    /// </summary>
    public static HumanBodyBones ParentSlot(HumanBodyBones slot) => slot switch
    {
        HumanBodyBones.Hips => HumanBodyBones.LastBone,
        HumanBodyBones.Spine => HumanBodyBones.Hips,
        HumanBodyBones.Chest => HumanBodyBones.Spine,
        HumanBodyBones.UpperChest => HumanBodyBones.Chest,
        HumanBodyBones.Neck => HumanBodyBones.UpperChest,
        HumanBodyBones.Head => HumanBodyBones.Neck,
        HumanBodyBones.LeftEye or HumanBodyBones.RightEye or HumanBodyBones.Jaw => HumanBodyBones.Head,
        HumanBodyBones.LeftShoulder => HumanBodyBones.Chest,
        HumanBodyBones.RightShoulder => HumanBodyBones.Chest,
        HumanBodyBones.LeftUpperArm => HumanBodyBones.LeftShoulder,
        HumanBodyBones.RightUpperArm => HumanBodyBones.RightShoulder,
        HumanBodyBones.LeftLowerArm => HumanBodyBones.LeftUpperArm,
        HumanBodyBones.RightLowerArm => HumanBodyBones.RightUpperArm,
        HumanBodyBones.LeftHand => HumanBodyBones.LeftLowerArm,
        HumanBodyBones.RightHand => HumanBodyBones.RightLowerArm,
        HumanBodyBones.LeftUpperLeg => HumanBodyBones.Hips,
        HumanBodyBones.RightUpperLeg => HumanBodyBones.Hips,
        HumanBodyBones.LeftLowerLeg => HumanBodyBones.LeftUpperLeg,
        HumanBodyBones.RightLowerLeg => HumanBodyBones.RightUpperLeg,
        HumanBodyBones.LeftFoot => HumanBodyBones.LeftLowerLeg,
        HumanBodyBones.RightFoot => HumanBodyBones.RightLowerLeg,
        HumanBodyBones.LeftToes => HumanBodyBones.LeftFoot,
        HumanBodyBones.RightToes => HumanBodyBones.RightFoot,
        // 手指：这里把一节指骨整体挂到手（真的父级是上一节指骨）—— 对"往上找物理 / 烘焙骨"的
        // 结果完全等价（一路走上去都是手 → 小臂 / 上臂），省 24 条分支。
        _ => ParentOfFinger(slot),
    };

    /// <summary>手指槽位的"父级"归到手（见 <see cref="ParentSlot"/> 的说明；手指在枚举里是连续两段）。</summary>
    private static HumanBodyBones ParentOfFinger(HumanBodyBones slot)
    {
        int v = (int)slot;
        if (v >= (int)HumanBodyBones.LeftThumbProximal && v <= (int)HumanBodyBones.LeftLittleDistal)
            return HumanBodyBones.LeftHand;
        if (v >= (int)HumanBodyBones.RightThumbProximal && v <= (int)HumanBodyBones.RightLittleDistal)
            return HumanBodyBones.RightHand;
        return HumanBodyBones.LastBone;
    }

    /// <summary>
    /// 判断 <paramref name="ancestor"/> 是否是 <paramref name="node"/> 的祖先。
    /// 使用与受击映射相同的标准 Avatar 父级表。
    /// </summary>
    public static bool IsAncestorOf(HumanBodyBones ancestor, HumanBodyBones node)
    {
        for (var parent = ParentSlot(node);
             parent != HumanBodyBones.LastBone;
             parent = ParentSlot(parent))
        {
            if (parent == ancestor) return true;
        }
        return false;
    }

    /// <summary>
    /// 将命中查询得到的真实沿骨比例转换成**布娃娃施力骨**上的比例。
    /// <list type="bullet">
    /// <item>命中骨本身就是施力骨：保留真实比例；</item>
    /// <item>上级骨映射到下级骨：施力点取下级骨起点 <c>0</c>；</item>
    /// <item>下级骨映射到上级骨：施力点取上级骨末端 <c>1</c>。</item>
    /// </list>
    /// 跨分支等非祖先 / 后代关系返回 <c>false</c>，并回退到 <c>1</c>，由调用方决定是否告警。
    /// </summary>
    public static bool TryResolveMappedAlongBone(
        HumanBodyBones source, HumanBodyBones target, float sourceAlong, out float targetAlong)
    {
        if (source == target)
        {
            targetAlong = Mathf.Clamp01(sourceAlong);
            return true;
        }
        if (IsAncestorOf(source, target))
        {
            targetAlong = 0f;
            return true;
        }
        if (IsAncestorOf(target, source))
        {
            targetAlong = 1f;
            return true;
        }

        targetAlong = 1f;
        return false;
    }

    /// <summary>
    /// 命中的骨 → 集合里"最近的那根"：① 自己在集合里就用自己；② 沿父级链往上找第一个；
    /// ③ 往上到根都没有才**往下广度优先**找（例：`Spine` 的祖先只有 `Hips`，而 `Hips` 不在集合里，
    /// 这时最近的是它的子级 `Chest`）。
    /// </summary>
    private static HumanBodyBones NearestInSet(HumanBodyBones source, IReadOnlyList<HumanBodyBones> accepted)
    {
        if (InSet(accepted, source)) return source;

        for (var p = ParentSlot(source); p != HumanBodyBones.LastBone; p = ParentSlot(p))
        {
            if (InSet(accepted, p)) return p;
        }

        var frontier = new List<HumanBodyBones> { source };
        for (int depth = 0; depth < 12 && frontier.Count > 0; depth++)
        {
            var next = new List<HumanBodyBones>();
            for (int i = 0; i < frontier.Count; i++)
            {
                HumanBodyBones parent = frontier[i];
                for (int v = 0; v < SlotCount; v++)
                {
                    var child = (HumanBodyBones)v;
                    if (ParentSlot(child) != parent) continue;
                    if (InSet(accepted, child)) return child;
                    next.Add(child);
                }
            }
            frontier = next;
        }

        return NoTierB;
    }

    /// <summary>值在不在集合里（不引 LINQ）。</summary>
    private static bool InSet(IReadOnlyList<HumanBodyBones> set, HumanBodyBones value)
    {
        for (int i = 0; i < set.Count; i++) if (set[i] == value) return true;
        return false;
    }

    #endregion

    #region 查表缓存与解析入口

    /// <summary>重建查表缓存：显式配置优先，缺的用默认规则补上。</summary>
    private void Rebuild()
    {
        if (_tierA == null || _tierA.Length != SlotCount ||
            _tierB == null || _tierB.Length != SlotCount ||
            _damageMultiplier == null || _damageMultiplier.Length != SlotCount)
        {
            _tierA = new HumanBodyBones[SlotCount];
            _tierB = new HumanBodyBones[SlotCount];
            _damageMultiplier = new float[SlotCount];
        }

        for (int i = 0; i < SlotCount; i++)
        {
            var source = (HumanBodyBones)i;
            _tierA[i] = DefaultTierA(source);
            _tierB[i] = DefaultTierB(source);
            _damageMultiplier[i] = 1f;
        }

        if (entries == null) return;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            int index = (int)e.source;
            if (index < 0 || index >= SlotCount) continue;      // LastBone 之类：忽略
            _tierA[index] = e.tierA;
            _tierB[index] = e.tierB;
            _damageMultiplier[index] = e.damageMultiplier > 0f ? e.damageMultiplier : 1f;
        }
    }

    /// <summary>
    /// 解析一个命中骨 → 两档各自实际使用的骨。**未配置的槽位走默认规则**，所以恒返回 true
    /// （除非传进来的是哨兵 / 越界值）。
    /// </summary>
    /// <param name="source">伤害结算给出的命中骨。</param>
    /// <param name="tierA">档 A 实际施力的骨（布娃娃 12 根之一）。</param>
    /// <param name="tierB">档 B 写进提交记录、用于查表的骨（受击表 4 根之一）。</param>
    /// <returns>是否解析成功。</returns>
    public bool TryResolve(HumanBodyBones source, out HumanBodyBones tierA, out HumanBodyBones tierB)
    {
        if (_tierA == null || _tierA.Length != SlotCount) Rebuild();

        int index = (int)source;
        if (index < 0 || index >= SlotCount)
        {
            tierA = HumanBodyBones.Chest;
            tierB = HumanBodyBones.Chest;
            return false;
        }

        tierA = _tierA[index];
        tierB = _tierB[index];
        return true;
    }

    /// <summary>读取命中源骨的伤害倍率；未配置或非法值回退为 1。</summary>
    public float GetDamageMultiplier(HumanBodyBones source)
    {
        if (_damageMultiplier == null || _damageMultiplier.Length != SlotCount) Rebuild();

        int index = (int)source;
        if (index < 0 || index >= SlotCount) return 1f;

        float value = _damageMultiplier[index];
        return !float.IsNaN(value) && !float.IsInfinity(value) && value > 0f ? value : 1f;
    }

    /// <summary>把"实际会用到的 B 档骨"去重收集起来（供管理器对着受击表校验）。</summary>
    /// <param name="into">收集到这里（会先 Clear）。</param>
    public void CollectEffectiveTierB(List<HumanBodyBones> into)
    {
        if (into == null) return;
        into.Clear();
        if (_tierB == null || _tierB.Length != SlotCount) Rebuild();

        for (int i = 0; i < SlotCount; i++)
        {
            if (!HasTierB(_tierB[i])) continue;                  // 下半身：没有对应的格，不参与校验
            if (!into.Contains(_tierB[i])) into.Add(_tierB[i]);
        }
    }

    #endregion
}
