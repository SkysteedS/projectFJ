using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 交互物聚合器（**角色侧独立组件**）：把若干 [InteractableManager](InteractableManager.cs) 的 Waiting List
/// 汇总成**一份稳定的只读视图**，供将来的 HUD（屏幕右侧列表）读取（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §10.1）。
///
/// 三条口径：
/// - **聚合视图**：回答"当前有哪些可交互"并给它们排序，**不替角色状态机选唯一高亮目标**；
///   但视图的**第一个就是交互目标**（`TryRequestFirstInteraction`，§10）——"看到的"与"交互到的"必须一致；
/// - **拉取，不接收写入**：每帧从各管理器的只读 Waiting List 拉快照、**重建**自己的候选集合——
///   写的一直是自己的数据，**没有跨对象写入 ⇒ 多管理器之间不存在竞态**，也就不需要"申请 + 裁定"；
/// - **连续 N 帧才算变化**：某具要连续 `enterFrames` 帧在候选里才进视图、连续 `exitFrames` 帧都不在才出视图。
///   走路的单帧位移约 0.1m（跑 6m/s @60fps），边界处每帧进出一次会让 UI 闪。
/// - **顺序按距离分档（近的在前），同档保持进入顺序**：管理器**不做排序**（§16-⑨ 定案），
///   "谁更靠前"在这里决定。距离分档是为了防"两个距离接近的物品来回换位"。
/// - **它同时是"交互哪一个"的来源**：`TryRequestFirstInteraction()` 把请求发给视图里的第一个
///   （= UI 列表最上面那一个）。**看到的和交互到的必须是同一个东西**，所以目标只能从这里取，
///   不能去问管理器那份没排序的清单。
///
/// **不替代元素侧迟滞**（§16-⑥）：本组件稳的是 UI 列表；元素自己的状态与高亮抖动要靠元素的进/出半径去稳。
///
/// 本组件不做：不检测（元素自己做）、不裁决焦点、不认识玩家状态机、不碰 UI、不做去重
/// （"同一具被两个管理器持有"是装配错误，只告警，见 §10.1）。
/// </summary>
public class InteractableAggregator : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Header("来源")]
    [Tooltip("要汇总的管理器：每帧从它们各自的 Waiting List 拉取。多个管理器汇总成一份视图")]
    [SerializeField] private InteractableManager[] managers;

    [Tooltip("交互主体（实现 IInteractor 的组件）：取它的 DetectionCenter 作为排序距离基准。" +
             "留空则不排序、保持进入顺序")]
    [SerializeField] private MonoBehaviour interactorSource;

    [Header("稳定（连续 N 帧才算变化）")]
    [Tooltip("进入：某具连续这么多帧都在候选里，才进聚合视图")]
    [Min(1)]
    [SerializeField] private int enterFrames = 5;

    [Tooltip("离开：某具连续这么多帧都不在候选里，才出聚合视图")]
    [Min(1)]
    [SerializeField] private int exitFrames = 8;

    [Header("排序")]
    [Tooltip("距离分档宽度（m）：按距离从近到远排，但只有跨过档位才会换位（防两个距离接近的物品来回换位）。" +
             "同档内保持进入顺序")]
    [Min(0.01f)]
    [SerializeField] private float distanceSortBucket = 0.25f;

    [Header("调试")]
    [Tooltip("开：视图内容变化时打印一行（进了谁 / 出了谁）。接 UI 之后可以关")]
    [SerializeField] private bool logDebug = true;

    #endregion

    #region 内部状态

    /// <summary>跟踪中的一条：谁、以及**连续偏离当前视图状态的帧数**（在视图里数"连续缺席"，不在视图里数"连续在场"）。</summary>
    struct Tracked
    {
        public IInteractable Item;
        public int Deviation;
    }

    private readonly List<IInteractable> candidates = new List<IInteractable>();  // 本帧候选（各管理器汇总；复用 ⇒ 零分配）
    private readonly List<Tracked> tracked = new List<Tracked>();                 // 进出计数表
    private readonly List<IInteractable> items = new List<IInteractable>();       // 聚合视图（按距离分档、同档保持进入顺序；UI 与交互目标都读它）
    private readonly List<float> sortKeys = new List<float>();                    // 与 items 同下标的距离档（排序用，复用）

    private IInteractor subject;   // 排序距离的基准（Awake 解析一次；留空则不排序）
    private bool warnedMissingManagers;
    private bool warnedDuplicate;
    private bool warnedMissingSubject;

    #endregion

    #region 只读对外（将来的 HUD 读这里）

    /// <summary>
    /// 聚合视图（**按距离分档从近到远，同档保持进入顺序**）：当前范围内可主动交互的交互物。
    /// 只读、每帧复用同一个 List；**读方不要缓存引用**（内容会变），要缓存就缓存 <see cref="Version"/>。
    /// </summary>
    public IReadOnlyList<IInteractable> Items => items;

    /// <summary>视图内容版本号：进 / 出各 +1。读方每帧只比它，变了才重建文本或列表。</summary>
    public int Version { get; private set; }

    /// <summary>当前视图里的条目数。</summary>
    public int Count => items.Count;

    #endregion

    #region 交互目标（视图的第一个）

    /// <summary>
    /// 把一次交互请求发给**视图里的第一个**（UI 列表最上面那一个，也就是最近的那个）。
    ///
    /// 为什么必须走视图：HUD 列出的就是这份顺序，玩家按 F 时预期交互的是"列表最上面 / 眼前那一个"。
    /// 若改去问管理器那份没排序的清单，就会出现"看着面前的东西、却交互到别的上去"。
    /// 代价是视图有 `enterFrames` 帧稳定延迟（默认 5 帧 ≈ 0.08s）：刚进范围立刻按 F 可能扑空，
    /// 重按一次即可——这比"交互错对象"轻得多。嫌钝就把 `enterFrames` 降到 2~3。
    ///
    /// 路由：目标可能来自任意一个管理器，所以依次问各管理器"这是你的吗"，
    /// 由**持有它的那个管理器**校验（仍在 Waiting）并转发给元素（§10）。
    /// </summary>
    /// <param name="result">失败原因 / 成功标记（见 <see cref="InteractRequestResult"/>）。</param>
    /// <returns>是否真的发起了交互。</returns>
    public bool TryRequestFirstInteraction(out InteractRequestResult result)
    {
        result = InteractRequestResult.NoTarget;
        if (items.Count == 0) return false;

        if (subject == null)
        {
            WarnMissingSubject();
            result = InteractRequestResult.NoSubject;
            return false;
        }

        if (managers == null) return false;

        IInteractable target = items[0];   // UI 上的第一个
        for (int i = 0; i < managers.Length; i++)
        {
            InteractableManager manager = managers[i];
            if (manager == null) continue;

            if (manager.RequestInteraction(target, subject, out InteractRequestResult one))
            {
                result = one;
                return true;
            }

            // 记住"最具体"的失败原因：NotMine 只是"不是这家"，换下一家继续问
            if (one != InteractRequestResult.NotMine) result = one;
        }

        return false;
    }

    #endregion

    #region 每帧：拉取 → 稳定计数 → 变化时更新版本

    private void Awake()
    {
        subject = interactorSource as IInteractor;
    }

    private void Update()
    {
        CollectCandidates();

        bool changed = TickTracking();

        // 顺序也是内容的一部分：距离变化导致换位时，读方也要知道（§10.1）
        if (items.Count > 1 && SortByDistance()) changed = true;

        if (changed) Version++;
    }

    /// <summary>
    /// 按**距离分档**从近到远重排（同档保持原顺序）。用插入排序的原因：稳定、无分配、n 小
    /// （`List.Sort` 不稳定，同档的两个条目会来回换位）。
    /// 距离档 = `floor(到 DetectionCenter 的距离 / distanceSortBucket)`——分档而不是直接用距离，
    /// 是为了让"两个距离接近的物品"在玩家小幅移动时不反复交换位置。
    /// 没有指派交互主体时不排序（保持进入顺序）。
    /// </summary>
    /// <returns>顺序是否发生变化。</returns>
    private bool SortByDistance()
    {
        if (subject == null) return false;

        float bucketSize = Mathf.Max(0.01f, distanceSortBucket);
        Vector3 center = subject.DetectionCenter;

        // 每帧重建排序键：n 次原生 position 读取（n = 视图条目数，个位数）
        sortKeys.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            Transform t = items[i].CachedTransform;
            float distance = t != null ? Vector3.Distance(center, t.position) : float.MaxValue;
            sortKeys.Add(Mathf.Floor(distance / bucketSize));
        }

        bool reordered = false;

        for (int i = 1; i < items.Count; i++)
        {
            IInteractable item = items[i];
            float key = sortKeys[i];
            int j = i - 1;

            while (j >= 0 && sortKeys[j] > key)
            {
                items[j + 1] = items[j];
                sortKeys[j + 1] = sortKeys[j];
                j--;
            }

            if (j + 1 == i) continue;   // 没挪动

            items[j + 1] = item;
            sortKeys[j + 1] = key;
            reordered = true;
        }

        if (reordered && logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(InteractableAggregator)}] 聚合视图顺序变化（按距离重排）：" +
                      $"当前 {items.Count} 项，最近「{NameOf(items[0])}」", this);
        }

        return reordered;
    }

    /// <summary>
    /// 把各管理器的 Waiting List 汇总成本帧候选（复用同一个 List ⇒ 零分配）。
    /// 用下标遍历而不是 foreach：`IReadOnlyList` 的 foreach 会装箱枚举器（每帧一次分配）。
    /// </summary>
    private void CollectCandidates()
    {
        candidates.Clear();

        if (managers == null || managers.Length == 0)
        {
            WarnMissingManagers();
            return;
        }

        for (int m = 0; m < managers.Length; m++)
        {
            InteractableManager manager = managers[m];
            if (manager == null) continue;

            IReadOnlyList<IInteractable> waiting = manager.Waiting;
            if (waiting == null) continue;

            for (int i = 0; i < waiting.Count; i++)
            {
                IInteractable item = waiting[i];
                if (!IsOnField(item)) continue;

                // 同一具出现在两份清单里 = 它被两个管理器同时持有（装配错：会被 Tick 两次）。
                // 只告警、不去重 —— 去重会把错误掩盖成"这具物体行为怪怪的"（§10.1）。
                // 注：这里是 O(n²)（n = 本帧候选数）；n 是"在半径内且无遮挡"的数量，常态个位数、
                // 极端几十，可以忽略。TODO：n 到几百时改用 HashSet 判重（那之前上哈希只是过度设计）。
                if (candidates.Contains(item))
                {
                    WarnDuplicate();
                    continue;
                }

                candidates.Add(item);
            }
        }
    }

    /// <summary>
    /// 进出计数：`Deviation` = **连续偏离当前视图状态的帧数**——
    /// 已在视图里就数"连续缺席"，还没进视图就数"连续在场"，一旦状态真的翻转就清零重新数。
    /// 这样进要 `enterFrames` 帧、出要 `exitFrames` 帧，且边界处来回抖动的条目两者都攒不满，不会进出。
    /// </summary>
    /// <returns>视图内容是否变化。</returns>
    private bool TickTracking()
    {
        bool changed = false;

        // ① 候选里新出现的先进跟踪表（Deviation 从 0 起，本帧就算"连续在场 1 帧"）
        for (int i = 0; i < candidates.Count; i++)
        {
            if (FindTracked(candidates[i]) >= 0) continue;
            tracked.Add(new Tracked { Item = candidates[i], Deviation = 0 });
        }

        // ② 逐条更新（倒序 + RemoveAt：条目数是个位数，不需要 swap-remove）
        for (int i = tracked.Count - 1; i >= 0; i--)
        {
            Tracked entry = tracked[i];

            // 已销毁 / 已停用 / 已归池的立刻清掉，不让它挂在视图里等计数
            if (!IsOnField(entry.Item))
            {
                if (Remove(items, entry.Item))
                {
                    changed = true;
                    if (logDebug) if (enableLogs) Debug.Log($"[{nameof(InteractableAggregator)}] 聚合视图 -1：（已销毁 / 已停用 / 已归池）→ 当前 {items.Count} 项", this);
                }
                tracked.RemoveAt(i);
                continue;
            }

            bool present = candidates.Contains(entry.Item);
            bool inView = items.Contains(entry.Item);

            if (inView)
            {
                entry.Deviation = present ? 0 : entry.Deviation + 1;

                if (entry.Deviation >= exitFrames)
                {
                    Remove(items, entry.Item);
                    tracked.RemoveAt(i);
                    changed = true;
                    if (logDebug) LogExit(entry.Item);
                    continue;
                }
            }
            else
            {
                entry.Deviation = present ? entry.Deviation + 1 : 0;

                if (entry.Deviation >= enterFrames)
                {
                    items.Add(entry.Item);      // 追加在末尾：进入顺序 = 稳定排序键
                    entry.Deviation = 0;        // 含义切换为"连续缺席帧数"；条目继续留在跟踪表里
                    changed = true;
                    if (logDebug) LogEnter(entry.Item);
                }
                else if (entry.Deviation == 0)
                {
                    tracked.RemoveAt(i);        // 没进过视图、现在也不在候选：不再跟踪
                    continue;
                }
            }

            tracked[i] = entry;
        }

        return changed;
    }

    #endregion

    #region 工具

    /// <summary>
    /// 这一具还"在场上"吗：**存在**（不是已销毁）且**处于激活状态**。
    ///
    /// 两条都要判：
    /// - 判"存在"要显式转 `UnityEngine.Object` 再比——接口类型的 `!= null` 是原生引用比较，
    ///   识别不出"已被销毁"（与池模块 `PoolBase.IsAlive` 同一口径）；
    /// - 判"激活"是因为**池归还是 `SetActive(false)`（不销毁）**，被停用的交互物不该继续显示在视图里。
    ///   在编辑器里"移除"一个测试物体时，取消勾选 / 停用也走这一条，所以不判它就只看得见 +1 看不见 -1。
    ///
    /// 非 `UnityEngine.Object` 的实现会被判成不在场上——本模块的实现者都是 MonoBehaviour。
    /// </summary>
    static bool IsOnField(IInteractable item)
    {
        if ((item as Object) == null) return false;   // 已销毁

        Transform t = item.CachedTransform;
        return t != null && t.gameObject.activeInHierarchy;
    }

    int FindTracked(IInteractable item)
    {
        for (int i = 0; i < tracked.Count; i++)
        {
            if (ReferenceEquals(tracked[i].Item, item)) return i;
        }
        return -1;
    }

    static bool Remove(List<IInteractable> list, IInteractable item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (!ReferenceEquals(list[i], item)) continue;
            list.RemoveAt(i);
            return true;
        }
        return false;
    }

    static string NameOf(IInteractable item)
        => item.CachedTransform != null ? item.CachedTransform.name : "(已失效)";

    void LogEnter(IInteractable item)
    {
        if (enableLogs)
            Debug.Log($"[{nameof(InteractableAggregator)}] 聚合视图 +1：「{NameOf(item)}」→ 当前 {items.Count} 项", this);
    }

    void LogExit(IInteractable item)
    {
        if (enableLogs)
            Debug.Log($"[{nameof(InteractableAggregator)}] 聚合视图 -1：「{NameOf(item)}」→ 当前 {items.Count} 项", this);
    }

    /// <summary>
    /// 把当前视图整个打出来：Inspector 里右键本组件 →「输出当前聚合视图」。
    /// 用来核对"现在到底认为有哪些能交互 / 版本号是多少"，不用靠猜（尤其是排查"只有进没有出"这类问题）。
    /// </summary>
    [ContextMenu("输出当前聚合视图")]
    private void LogCurrentView()
    {
        if (items.Count == 0)
        {
            if (enableLogs) Debug.Log($"[{nameof(InteractableAggregator)}] 当前聚合视图为空（Version {Version}）", this);
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (enableLogs) Debug.Log($"[{nameof(InteractableAggregator)}] 当前聚合视图 [{i}]：{NameOf(items[i])}（Version {Version}）", this);
        }
    }

    #endregion

    #region 开发期告警（同类问题只报第一次）

    void WarnMissingManagers()
    {
        if (warnedMissingManagers) return;
        warnedMissingManagers = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableAggregator)}] 未指派任何 InteractableManager：聚合视图恒为空。", this);
    }

    void WarnMissingSubject()
    {
        if (warnedMissingSubject) return;
        warnedMissingSubject = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableAggregator)}] 未指派交互主体（实现 IInteractor 的组件）：" +
                         "交互请求发不出去（元素结算需要主体），排序也会退化成进入顺序。", this);
    }

    void WarnDuplicate()
    {
        if (warnedDuplicate) return;
        warnedDuplicate = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(InteractableAggregator)}] 同一具交互物出现在两份 Waiting 清单里：" +
                         "它被两个管理器同时持有（会被 Tick 两次）。请检查是否有实例被 RegisterFixed 注册给了两个管理器。", this);
    }

    #endregion
}
