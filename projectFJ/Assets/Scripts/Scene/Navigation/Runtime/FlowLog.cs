using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// Categorized flow-field logger. Every entry point requires the owning component's
/// log switch. Detailed diagnostics go to a project Temp file; Console warnings and
/// errors are emitted through the same switch.
/// </summary>
public static class FlowLog
{
    private static readonly object Gate = new object();
    private static StreamWriter writer;
    private static bool announcedPath;
    private static int pendingLineCount;
    private static double lastFlushRealtime;

    public static string FilePath
    {
        get
        {
            string root = Application.isEditor
                ? Path.Combine(Application.dataPath, "..", "Temp")
                : Path.Combine(Application.persistentDataPath, "Logs");
            return Path.GetFullPath(Path.Combine(root, "FlowFieldDiagnostics.log"));
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSession()
    {
        lock (Gate)
        {
            CloseWriter();
            announcedPath = false;
            pendingLineCount = 0;
            lastFlushRealtime = 0.0;
        }
        Application.quitting -= CloseOnQuit;
        Application.quitting += CloseOnQuit;
    }

    public static void Detail(bool enabled, string category, string message, UnityEngine.Object context = null)
    {
        if (!enabled) return;
        WriteToFile(category, message, context);
    }

    public static void Pressure(bool enabled, string category, string message, UnityEngine.Object context = null)
    {
        if (!enabled) return;
        WriteToFile(category, message, context);
    }

    public static void Warning(bool enabled, string category, string message, UnityEngine.Object context = null)
    {
        if (!enabled) return;
        WriteToFile(category, message, context);
        Debug.LogWarning("[" + category + "] " + message, context);
    }

    public static void Error(bool enabled, string category, string message, UnityEngine.Object context = null)
    {
        if (!enabled) return;
        WriteToFile(category, message, context);
        Debug.LogError("[" + category + "] " + message, context);
    }

    private static void WriteToFile(
        string category,
        string message,
        UnityEngine.Object context)
    {
        // Diagnostic path only. string ownership and string.Format allocate managed memory, so
        // production FlowFieldService logging flags must remain disabled for zero-alloc frames.
        lock (Gate)
        {
            try
            {
                EnsureWriter();
                string owner = context != null ? " object=" + context.name : string.Empty;
                writer.WriteLine(string.Format(
                    "frame={0} t={1:F3}s [{2}] {3}{4}",
                    Time.frameCount, Time.realtimeSinceStartupAsDouble,
                    category, message, owner));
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
                if (writer != null)
                {
                    try { writer.Dispose(); } catch { }
                    writer = null;
                }
                Debug.LogWarning("[Flow.Warning] File logging failed: " + exception.Message, context);
            }
        }
    }

    private static void EnsureWriter()
    {
        if (writer != null) return;
        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        writer = new StreamWriter(
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        {
            AutoFlush = false,
        };
        pendingLineCount = 0;
        lastFlushRealtime = Time.realtimeSinceStartupAsDouble;
        if (!announcedPath)
        {
            announcedPath = true;
            Debug.Log("[Flow.Log] Detailed diagnostics: " + path);
        }
    }

    private static void CloseOnQuit()
    {
        lock (Gate)
        {
            CloseWriter();
        }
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
