using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// 导航后处理专用文件日志。日志开启时直接写入项目 Temp 下的固定文件；
/// 关闭时不打开文件、不格式化诊断字符串。详细逐单位日志与控制台警告相互独立。
/// </summary>
public static class EnemyNavigationLog
{
    private static readonly object Gate = new object();
    private static StreamWriter writer;
    private static bool enabled;
    private static bool unitDetailsEnabled;
    private static bool announcedPath;
    private static int pendingLineCount;
    private static double lastFlushRealtime;

    public static bool Enabled => enabled;
    public static bool UnitDetailsEnabled => enabled && unitDetailsEnabled;

    public static string FilePath
    {
        get
        {
            string root = Application.isEditor
                ? Path.Combine(Application.dataPath, "..", "Temp")
                : Path.Combine(Application.persistentDataPath, "Logs");
            return Path.GetFullPath(
                Path.Combine(root, "EnemyNavigationDiagnostics.log"));
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSession()
    {
        lock (Gate)
        {
            CloseWriter();
            enabled = false;
            unitDetailsEnabled = false;
            announcedPath = false;
        }
        Application.quitting -= CloseOnQuit;
        Application.quitting += CloseOnQuit;
    }

    /// <summary>更新日志开关；只由场景导航组件调用。</summary>
    public static void Configure(
        bool fileEnabled,
        bool enableUnitDetails,
        UnityEngine.Object context)
    {
        lock (Gate)
        {
            bool wasEnabled = enabled;
            enabled = fileEnabled;
            unitDetailsEnabled = enableUnitDetails;
            if (!enabled)
            {
                CloseWriter();
                return;
            }

            try
            {
                EnsureWriter();
                if (!wasEnabled)
                    writer.Flush();
            }
            catch (Exception exception)
            {
                enabled = false;
                CloseWriter();
                Debug.LogWarning(
                    "[Nav.Warning] Cannot open navigation log: " +
                    exception.Message,
                    context);
            }
        }
    }

    public static void Summary(string message)
    {
        WriteToFile("Nav.Summary", message);
    }

    public static void Event(string category, string message)
    {
        WriteToFile(category, message);
    }

    public static void Unit(string message)
    {
        if (!UnitDetailsEnabled) return;
        WriteToFile("Nav.Unit", message);
    }

    public static void Warning(string message, UnityEngine.Object context = null)
    {
        if (!enabled) return;
        WriteToFile("Nav.Warning", message);
        Debug.LogWarning("[Nav.Warning] " + message, context);
    }

    private static void WriteToFile(string category, string message)
    {
        if (!enabled) return;
        lock (Gate)
        {
            try
            {
                EnsureWriter();
                writer.WriteLine(string.Format(
                    "frame={0} t={1:F3}s [{2}] {3}",
                    Time.frameCount,
                    Time.realtimeSinceStartupAsDouble,
                    category,
                    message));
                pendingLineCount++;
                double now = Time.realtimeSinceStartupAsDouble;
                if (pendingLineCount >= 128 ||
                    now - lastFlushRealtime >= 0.5)
                {
                    writer.Flush();
                    pendingLineCount = 0;
                    lastFlushRealtime = now;
                }
            }
            catch (Exception exception)
            {
                enabled = false;
                CloseWriter();
                Debug.LogWarning(
                    "[Nav.Warning] File logging failed: " +
                    exception.Message);
            }
        }
    }

    private static void EnsureWriter()
    {
        if (writer != null) return;
        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        writer = new StreamWriter(
            new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite),
            new UTF8Encoding(false))
        {
            AutoFlush = false,
        };
        pendingLineCount = 0;
        lastFlushRealtime = Time.realtimeSinceStartupAsDouble;
        if (!announcedPath)
        {
            announcedPath = true;
            Debug.Log("[Nav.Log] Diagnostics: " + path);
        }
    }

    private static void CloseOnQuit()
    {
        lock (Gate)
            CloseWriter();
    }

    private static void CloseWriter()
    {
        if (writer == null) return;
        writer.Flush();
        writer.Dispose();
        writer = null;
        pendingLineCount = 0;
    }
}
