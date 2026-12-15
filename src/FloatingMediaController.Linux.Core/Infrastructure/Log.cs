using System.Diagnostics;

namespace FloatingMediaController.Infrastructure;

/// <summary>
/// Linux counterpart of the Windows app's <c>Log</c> (same API, so shared code uses it unchanged).
/// Writes a small, size-capped log to $XDG_STATE_HOME/FloatingMediaController/app.log
/// (~/.local/state/FloatingMediaController/app.log by default).
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 512 * 1024;

    public static string Directory { get; set; } = DefaultDirectory();

    public static void Info(string message) => Write("INFO", message);

    public static void Error(Exception? ex, string? context = null) =>
        Write("ERROR", context is null ? ex?.ToString() ?? "(null)" : $"{context}: {ex}");

    internal static string DefaultDirectory()
    {
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state) || !Path.IsPathRooted(state))
            state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(state, "FloatingMediaController");
    }

    private static void Write(string level, string message)
    {
        Debug.WriteLine($"[{level}] {message}");
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                var path = Path.Combine(Directory, "app.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) info.Delete();
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
