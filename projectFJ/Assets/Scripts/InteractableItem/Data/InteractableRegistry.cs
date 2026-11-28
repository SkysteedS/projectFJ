using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 交互物注册表（ScriptableObject 资产）：**编号 →（池化预制体 + 补给资源 + 显示/阈值）** 的对照表，
/// 是"这个编号是什么交互物、补什么"的唯一真值（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §13.1）。
///
/// 一行 = 一种交互物，两个消费者各取所需：
/// - **生成侧**（`InteractableManager`）：用 `prefab` 换池，借出来生成；
/// - **投递侧**（`Interacter`）：用 `resource` 把结算时给来的编号落成 `PlayerData` 的哪一项。
///
/// 因为编号同时就是**资源 id**，"加一种补给"只需要：建池 + 建预制体 + 在本表加一行，
/// 生成与投递两侧都跟着走，**不需要改代码，也没有第二张表要对**。
///
/// **为什么拐一层预制体，而不是直接存池**：`ScriptableObject` 资产里**存不下场景对象的引用**
/// （池是挂在场景里的组件，写进资产会丢），只能存资产；预制体是资产，所以能安全地存进本表。
/// 于是链路是 `编号 → 预制体 →（PoolManager 的"预制体根 → 池"查找表）→ 池`，
/// 第二步由 `InteractableManager` 在启动时预解析并缓存（§13.1）。
///
/// **独立于脚本**：加一种生成交互物 = 建一个池 + 建一个预制体 + 在本资产里加一行，**不需要改任何代码**。
/// 编号一旦发布要保持稳定：换名字等于换了一种交互物，已经配好的生成方会失配。
/// </summary>
[CreateAssetMenu(fileName = "InteractableRegistry", menuName = "ProjectFJ/交互物/注册表")]
public class InteractableRegistry : ScriptableObject
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本资产的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    /// <summary>注册表的一行：业务编号、池化预制体、补给资源、UI 名称与同类超量阈值。</summary>
    [System.Serializable]
    public struct Entry
    {
        [Tooltip("业务侧生成时使用的编号：它同时就是**资源 id**（生成侧用它换池，投递侧用它换资源类型）")]
        public string id;

        [Tooltip("该编号对应的池化预制体（预制体资产，不是场景实例）：管理器启动时用它去 PoolManager 换池")]
        public GameObject prefab;

        [Tooltip("这一编号补充的资源类型：结算时按编号查到它，落到 PlayerData 的对应项上")]
        public PlayerResource resource;

        [Tooltip("获得提示中的显示名称；留空时直接显示编号")]
        public string displayName;

        [Tooltip("场上同一编号的池化交互物数量超过该值时，把所有该类实例直接结算给玩家并回收。0 = 不启用")]
        [Min(0)] public int bulkCollectThreshold;
    }

    [Tooltip("编号 →（池化预制体 + 补给资源 + 显示名 + 同类数量阈值）。加一种生成交互物 = 建池 + 建预制体 + 在这里加一行")]
    [SerializeField] private Entry[] entries;

    /// <summary>
    /// 注册表条目（只读）。**只在启动预解析时读一次**（§13.1），不在每帧路径上。
    /// 未配置时可能为 null（新建的资产实例），读方要判空。
    /// </summary>
    public IReadOnlyList<Entry> Entries => entries;

    /// <summary>
    /// 按编号查这一行（线性扫；表只有几行，且两个调用点都不在每帧路径上）。
    /// 生成侧用它换池、投递侧用它换资源类型——**同一张表、同一个编号**。
    /// </summary>
    public bool TryGetEntry(string id, out Entry entry)
    {
        entry = default;
        if (entries == null || string.IsNullOrEmpty(id)) return false;

        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].id != id) continue;
            entry = entries[i];
            return true;
        }
        return false;
    }

    /// <summary>
    /// 把注册表打到 Console：Project 窗口里右键本资产 →「输出注册表」。
    /// 用来核对"哪个编号配了哪个预制体、补什么资源"，以及肉眼查重复编号。
    /// </summary>
    [ContextMenu("输出注册表")]
    private void LogEntries()
    {
        if (entries == null || entries.Length == 0)
        {
            if (enableLogs) Debug.Log($"[{nameof(InteractableRegistry)}]「{name}」没有任何条目。", this);
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            Entry entry = entries[i];
            if (enableLogs) Debug.Log($"[{nameof(InteractableRegistry)}]「{name}」[{i}] 编号「{entry.id}」→ " +
                      $"预制体 {(entry.prefab != null ? entry.prefab.name : "(未配)")}、" +
                      $"资源 {entry.resource}", this);
        }
    }
}
