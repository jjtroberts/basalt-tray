namespace BasaltTray;

/// <summary>BasaltTray.log beside BasaltTray.json (or the exe): actions, state changes and errors. Kept under ~1 MB by
/// starting over when it grows past that.</summary>
static class TrayLog
{
    static readonly object Gate = new();
    static string? path;

    public static string? Path => path;

    public static void Init(string? settingsPath)
    {
        string dir = settingsPath != null ? System.IO.Path.GetDirectoryName(settingsPath)! : AppContext.BaseDirectory;
        path = System.IO.Path.Combine(dir, "BasaltTray.log");
    }

    public static void Write(string message)
    {
        if (path == null) return;
        lock (Gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
            }
            catch { /* logging must never break the tray */ }
        }
    }
}
