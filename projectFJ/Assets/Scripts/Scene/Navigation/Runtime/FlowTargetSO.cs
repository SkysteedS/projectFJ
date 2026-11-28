using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>所有流场目标的稳定身份表；下标是跨组件与 AI 共享的目标身份。</summary>
[CreateAssetMenu(
    fileName = "FlowTargets",
    menuName = "ProjectFJ/Scene/Flow Field/Target Catalog",
    order = 12)]
public sealed class FlowTargetSO : ScriptableObject
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本资产的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Tooltip("稳定、唯一、英文的目标 id；不要使用显示名或本地化文本")]
    [SerializeField] private string[] targetIds =
    {
        "Player",
        "MachineGun",
    };

    public int Count { get { return targetIds != null ? targetIds.Length : 0; } }
    public IReadOnlyList<string> TargetIds
    {
        get { return targetIds ?? Array.Empty<string>(); }
    }

    public bool TryGetId(int index, out string targetId)
    {
        if (targetIds == null || index < 0 || index >= targetIds.Length)
        {
            targetId = null;
            return false;
        }

        targetId = targetIds[index] != null ? targetIds[index].Trim() : null;
        return IsValidEnglishId(targetId);
    }

    public int IndexOf(string targetId)
    {
        if (targetIds == null || string.IsNullOrEmpty(targetId)) return -1;
        string wanted = targetId.Trim();
        if (!IsValidEnglishId(wanted)) return -1;
        for (int i = 0; i < targetIds.Length; i++)
        {
            string candidate = targetIds[i] != null ? targetIds[i].Trim() : null;
            if (string.Equals(candidate, wanted, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        if (targetIds == null) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < targetIds.Length; i++)
        {
            string id = targetIds[i] != null ? targetIds[i].Trim() : null;
            targetIds[i] = id;
            if (string.IsNullOrEmpty(id))
            {
                if (enableLogs) FlowLog.Warning(enableLogs,
                    "Flow.Warning", "FlowTargetSO contains an empty target id.", this);
                continue;
            }
            if (!IsValidEnglishId(id))
            {
                if (enableLogs) FlowLog.Warning(enableLogs,
                    "Flow.Warning",
                    "FlowTargetSO id must use English letters/digits/_/-: " + id, this);
                continue;
            }
            if (!seen.Add(id))
                if (enableLogs) FlowLog.Warning(enableLogs, "Flow.Warning", "FlowTargetSO duplicate id: " + id, this);
        }
    }
#endif

    private static bool IsValidEnglishId(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool valid =
                (c >= 'A' && c <= 'Z') ||
                (c >= 'a' && c <= 'z') ||
                (c >= '0' && c <= '9') ||
                c == '_' || c == '-';
            if (!valid) return false;
        }
        return true;
    }
}
