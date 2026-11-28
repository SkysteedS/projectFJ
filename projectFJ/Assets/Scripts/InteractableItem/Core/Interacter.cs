using System;
using UnityEngine;

/// <summary>
/// 最简交互主体（挂在角色身上）：把 Inspector 上指派的一个 Transform 的世界坐标当作
/// <see cref="IInteractor.DetectionCenter"/> 交出去（见 [InteractableDesign.md](../Docs/InteractableDesign.md) §7.2）。
///
/// 另外承担**补给投递的落点**（§10）：交互物结算时只给"编号 + 数量"，本组件拿编号去查
/// **交互物注册表**（与生成侧同一张表：编号 → 预制体 + 资源类型），落到 `PlayerData` 上并 Debug 一行。
///
/// 它不做别的：不检测、不裁决、不认识交互物与管理器。检测基准点通常是角色的胶囊中段
/// （`CharacterController` 的中心），指派一个孩子节点或直接指向 `CharacterController` 所在物体即可。
/// </summary>
public class Interacter : MonoBehaviour, IInteractor, IEnergyCarrier
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Header("检测")]
    [Tooltip("检测基准点：通常指向角色胶囊中段（或相机）。本组件只读它的世界坐标")]
    [SerializeField] private Transform detectionCenter;

    [Header("补给投递")]
    [Tooltip("交互物注册表：按编号查这一编号补的是什么资源（与生成侧同一张表，没有第二份映射）")]
    [SerializeField] private InteractableRegistry registry;

    [Tooltip("玩家数据（背包）：补给加到它上面")]
    [SerializeField] private PlayerData playerData;

    [Header("调试")]
    [Tooltip("开：每次投递打印一行（编号 / 项目 / 数量 / 投递后的各项数值）。压测时关")]
    [SerializeField] private bool logDebug = true;

    #endregion

    #region 运行期状态

    private bool warnedMissingCenter;
    private bool warnedMissingPlayerData;
    private bool warnedMissingRegistry;
    private bool warnedUnknownId;
    private bool warnedMissingEnergyCarrier;

    #endregion

    #region 真实能源转发（IEnergyCarrier）

    /// <summary>玩家当前真实能源；状态由 PlayerData 唯一持有。</summary>
    public float Energy => playerData != null ? playerData.Energy : 0f;

    /// <summary>玩家是否携带真实能源。</summary>
    public bool HasRealEnergy => playerData != null && playerData.HasRealEnergy;

    /// <summary>把接收请求转发给 PlayerData。</summary>
    public bool TryAcceptRealEnergy(float amount)
    {
        if (playerData == null)
        {
            WarnMissingEnergyCarrier();
            return false;
        }

        return playerData.TryAcceptRealEnergy(amount);
    }

    /// <summary>把全部能源移出请求转发给 PlayerData。</summary>
    public bool TryRemoveRealEnergy(out float amount)
    {
        if (playerData == null)
        {
            WarnMissingEnergyCarrier();
            amount = 0f;
            return false;
        }

        return playerData.TryRemoveRealEnergy(out amount);
    }

    #endregion

    /// <summary>
    /// 一次成功投递后的获得通知：参数为交互物编号与本次数量。
    /// UI 只监听这个事件，不轮询 PlayerData，也不持有交互物。
    /// </summary>
    public event Action<string, float> ResourceGained;

    /// <summary>供获得提示 UI 把编号解析成显示名；不暴露任何写入入口。</summary>
    public InteractableRegistry Registry => registry;

    /// <summary>
    /// 检测基准点（世界坐标）：交互物用它算距离。未指派时退回本组件所在位置，并在开发期告警一次。
    /// </summary>
    public Vector3 DetectionCenter
    {
        get
        {
            if (detectionCenter != null) return detectionCenter.position;

            if (!warnedMissingCenter)
            {
                warnedMissingCenter = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(Interacter)}] 未指派检测基准点 Transform：退回本组件所在位置。" +
                                 "基准点通常应是角色胶囊中段（§7.2），否则半径标定的口径会不对。", this);
            }
            return transform.position;
        }
    }

    #region 补给投递（IInteractor）

    /// <summary>
    /// 补给投递：按编号查交互物注册表 → 给 <see cref="PlayerData"/> 对应项加上数量 → Debug 一行。
    /// 没挂 PlayerData、编号查不到、数量无效都**只告警一次并返回**，不抛异常——
    /// 配置缺失不该让一次拾取把游戏打断。
    /// </summary>
    public void AddResource(string id, float amount)
    {
        if (registry == null)
        {
            WarnMissingRegistry();
            return;
        }

        if (playerData == null)
        {
            WarnMissingPlayerData();
            return;
        }

        if (!registry.TryGetEntry(id, out InteractableRegistry.Entry entry))
        {
            WarnUnknownId(id);
            return;
        }

        bool applied = playerData.AddResource(entry.resource, amount);
        if (applied)
            ResourceGained?.Invoke(id, amount);

        if (logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(Interacter)}] 补给投递：编号 {id} → {entry.resource} +{amount}" +
                      $"（{(applied ? "已加上" : "数量无效或凑不满一发，已忽略")}）" +
                      $"｜当前 血量 {playerData.Health:F0}/{playerData.MaxHealth:F0}、" +
                      $"步枪 {playerData.RifleAmmo}、手枪 {playerData.PistolAmmo}、手雷 {playerData.GrenadeAmmo}", this);
        }
    }

    #endregion

    #region 开发期告警（同类问题只报第一次）

    void WarnMissingPlayerData()
    {
        if (warnedMissingPlayerData) return;
        warnedMissingPlayerData = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(Interacter)}] 未指派 PlayerData（背包）：补给投递被丢弃。", this);
    }

    void WarnMissingRegistry()
    {
        if (warnedMissingRegistry) return;
        warnedMissingRegistry = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(Interacter)}] 未指派交互物注册表：补给投递被丢弃（查不到这一编号补的是什么）。", this);
    }

    void WarnUnknownId(string id)
    {
        if (warnedUnknownId) return;
        warnedUnknownId = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(Interacter)}] 交互物注册表里没有编号「{id}」：这次补给被丢弃。" +
                         "编号 = 交互物上配的编号 = 注册表里的 id，三处要对得上。", this);
    }

    void WarnMissingEnergyCarrier()
    {
        if (warnedMissingEnergyCarrier) return;
        warnedMissingEnergyCarrier = true;
        Debug.LogWarning(
            $"[{nameof(Interacter)}] 未指派 PlayerData（背包）：真实能源交互不可用。",
            this);
    }

    #endregion
}
