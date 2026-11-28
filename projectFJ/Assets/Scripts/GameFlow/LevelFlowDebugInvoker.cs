using UnityEngine;

/// <summary>
/// 关卡流程按键调试组件。只在 LevelFlowController 激活后显示 HUD 并响应按键。
/// </summary>
[DisallowMultipleComponent]
public sealed class LevelFlowDebugInvoker : MonoBehaviour
{
    [Header("引用")]
    [SerializeField] private LevelFlowController levelFlowController;

    [Header("调试")]
    [Tooltip("要调用的唯一字符串 ID，例如 relay_01.energy_deposited")]
    [SerializeField] private string eventId;

    [Tooltip("LevelFlowController 激活后，按此键调用配置的 Event ID")]
    [SerializeField] private KeyCode triggerKey = KeyCode.F9;

    [Tooltip("LevelFlowController 可用时显示调试 HUD")]
    [SerializeField] private bool showHud = true;

    [SerializeField] private bool logDebug = true;

    private void Awake()
    {
        if (levelFlowController == null)
            levelFlowController = FindObjectOfType<LevelFlowController>(true);
    }

    [ContextMenu("调用配置的 Event ID")]
    public void InvokeConfiguredEvent()
    {
        InvokeEvent(eventId);
    }

    public void InvokeEvent(string id)
    {
        if (levelFlowController == null)
        {
            Debug.LogWarning(
                $"[{nameof(LevelFlowDebugInvoker)}] 未找到 LevelFlowController。",
                this);
            return;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            Debug.LogWarning(
                $"[{nameof(LevelFlowDebugInvoker)}] Event ID 不能为空。",
                this);
            return;
        }

        if (logDebug)
        {
            Debug.Log(
                $"[{nameof(LevelFlowDebugInvoker)}] Invoke(\"{id}\")",
                this);
        }

        levelFlowController.Invoke(id);
    }

    private void OnGUI()
    {
        if (!showHud ||
            levelFlowController == null ||
            !levelFlowController.IsActive)
            return;

        GUILayout.BeginArea(
            new Rect(20f, 230f, 420f, 64f),
            GUI.skin.box);
        GUILayout.Label($"Level Flow Active：{eventId}");
        GUILayout.Label($"按 [{triggerKey}] 调用");
        GUILayout.EndArea();

        Event currentEvent = Event.current;
        if (currentEvent.type != EventType.KeyDown ||
            currentEvent.keyCode != triggerKey)
            return;

        currentEvent.Use();
        InvokeConfiguredEvent();
    }
}
