using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// Inspector 中的一个固定字符串 ID 槽位。一个唯一 ID 对应一个无参数 UnityEvent。
/// 这个 UnityEvent 内部可以继续配置多个 Inspector 监听。
/// </summary>
[Serializable]
public sealed class LevelFlowEventBinding
{
    [Tooltip("全局唯一字符串 ID，例如 relay_01.energy_deposited")]
    [SerializeField] private string eventId;

    [SerializeField] private UnityEvent unityEvent = new UnityEvent();

    public string EventId => eventId;
    public UnityEvent UnityEvent => unityEvent;
}

/// <summary>
/// 游戏期间运行的关卡流程事件分发器。
///
/// 外部流程输入只有一条通道：调用 <see cref="Invoke(string)"/>，
/// 它会触发唯一的 C# 事件 <see cref="FlowRequested"/>。控制器内部监听该事件，
/// 把固定字符串 ID 哈希后查找 Inspector 配置的 UnityEvent 并执行。
///
/// 控制器初始不可用；必须等待 GameFlowController 在所有启动依赖就绪并开始游戏后
/// 调用 <see cref="Activate"/>。
/// </summary>
[DisallowMultipleComponent]
public sealed class LevelFlowController : MonoBehaviour
{
    [Header("固定事件配置")]
    [SerializeField]
    private List<LevelFlowEventBinding> eventBindings =
        new List<LevelFlowEventBinding>();

    [Header("调试")]
    [SerializeField] private bool logDebug;

    private readonly Dictionary<int, LevelFlowEventBinding> eventMap =
        new Dictionary<int, LevelFlowEventBinding>();

    /// <summary>
    /// 控制器唯一对外的流程事件。调用方通过 <see cref="Invoke"/> 发起请求。
    /// </summary>
    public event Action<string> FlowRequested;

    /// <summary>GameFlowController 开始游戏后为 true；此前所有流程请求都会被忽略。</summary>
    public bool IsActive { get; private set; }

    private void Awake()
    {
        RebuildEventMap();
        FlowRequested += DispatchRequestedEvent;
    }

    private void OnDestroy()
    {
        FlowRequested -= DispatchRequestedEvent;
    }

    private void OnValidate()
    {
        RebuildEventMap();
    }

    /// <summary>
    /// 启用关卡流程。由 GameFlowController 在开始游戏后调用。
    /// </summary>
    public void Activate()
    {
        if (IsActive) return;

        IsActive = true;
        if (logDebug) Debug.Log($"[{nameof(LevelFlowController)}] 已激活", this);
    }

    /// <summary>
    /// 停用关卡流程。停用后所有外部流程请求都会被忽略。
    /// </summary>
    public void Deactivate()
    {
        if (!IsActive) return;

        IsActive = false;
        if (logDebug) Debug.Log($"[{nameof(LevelFlowController)}] 已停用", this);
    }

    /// <summary>
    /// 外部流程的唯一调用入口。未激活时忽略请求。
    /// </summary>
    public void Invoke(string id)
    {
        if (!IsActive) return;
        if (string.IsNullOrWhiteSpace(id))
        {
            Debug.LogWarning(
                $"[{nameof(LevelFlowController)}] 收到空流程 ID",
                this);
            return;
        }

        FlowRequested?.Invoke(id);
    }

    /// <summary>
    /// 从 Inspector 序列化列表重建运行时映射。
    /// </summary>
    [ContextMenu("重建关卡事件映射")]
    public void RebuildEventMap()
    {
        eventMap.Clear();
        if (eventBindings == null) return;

        for (int i = 0; i < eventBindings.Count; i++)
        {
            LevelFlowEventBinding binding = eventBindings[i];
            if (binding == null || string.IsNullOrWhiteSpace(binding.EventId))
                continue;

            int eventHash = StableHash(binding.EventId);
            if (eventMap.TryGetValue(
                    eventHash,
                    out LevelFlowEventBinding existing))
            {
                if (string.Equals(
                        existing.EventId,
                        binding.EventId,
                        StringComparison.Ordinal))
                {
                    Debug.LogError(
                        $"[{nameof(LevelFlowController)}] 固定 ID「{binding.EventId}」" +
                        $"存在重复配置，索引 {i} 已被忽略。",
                        this);
                }
                else
                {
                    Debug.LogError(
                        $"[{nameof(LevelFlowController)}] 固定 ID 哈希碰撞：" +
                        $"「{existing.EventId}」与「{binding.EventId}」均哈希为 " +
                        $"{eventHash}，索引 {i} 已被忽略。",
                        this);
                }
                continue;
            }

            eventMap.Add(eventHash, binding);
        }
    }

    private void DispatchRequestedEvent(string id)
    {
        int eventHash = StableHash(id);
        if (!eventMap.TryGetValue(eventHash, out LevelFlowEventBinding binding) ||
            !string.Equals(binding.EventId, id, StringComparison.Ordinal))
        {
            Debug.LogWarning(
                $"[{nameof(LevelFlowController)}] 未配置固定 ID「{id}」",
                this);
            return;
        }

        binding.UnityEvent?.Invoke();

        if (logDebug)
        {
            Debug.Log(
                $"[{nameof(LevelFlowController)}] 已分发「{id}」",
                this);
        }
    }

    /// <summary>
    /// 32 位 FNV-1a 稳定字符串哈希。不得改用 string.GetHashCode：
    /// .NET 不保证它跨进程 / 平台稳定。
    /// </summary>
    private static int StableHash(string value)
    {
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= 16777619u;
            }
            return (int)hash;
        }
    }
}
