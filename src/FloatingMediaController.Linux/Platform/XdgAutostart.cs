using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Platform;

/// <summary>
/// "Start on login": ~/.config/autostart/floating-media-controller.desktop (GNOME, KDE, XFCE, Cinnamon, MATE,
/// Budgie, COSMIC). As on Windows, a switch flipped in the desktop's own startup settings is honoured: those
/// write Hidden=true (or X-GNOME-Autostart-enabled=false) into the same file.
/// </summary>
internal static class XdgAutostart
{
    public const string FileName = "floating-media-controller.desktop";

    public static string FilePath(string? configHome = null) => Path.Combine(configHome ?? XdgPaths.ConfigHome, "autostart", FileName);

    public static bool IsEnabled(string? configHome = null)
    {
        try
        {
            var path = FilePath(configHome);
            if (!File.Exists(path))
                return false;

            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Equals("Hidden=true", StringComparison.OrdinalIgnoreCase) ||
                    line.Equals("X-GNOME-Autostart-enabled=false", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Reading the autostart entry");
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string? executable = null, string? configHome = null)
    {
        var path = FilePath(configHome);
        try
        {
            if (!enabled)
            {
                File.Delete(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Entry(executable ?? Executable()));
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"Changing the autostart entry (enabled={enabled})");
        }
    }

    /// <summary>The command installed packages put on PATH (/usr/bin/floating-media-controller).</summary>
    public const string CommandName = "floating-media-controller";

    /// <summary>
    /// What starts this app again: the AppImage when run from one; the plain command name when that is on PATH and
    /// is this executable (deb, rpm, AUR: a link to /usr/lib/floating-media-controller); else this executable's path.
    /// </summary>
    internal static string Executable() =>
        Executable(Environment.GetEnvironmentVariable, Environment.ProcessPath);

    internal static string Executable(Func<string, string?> env, string? processPath)
    {
        if (env("APPIMAGE") is { Length: > 0 } appImage)
            return appImage;
        if (processPath is null)
            return CommandName;

        foreach (var dir in (env("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (SameFile(Path.Combine(dir, CommandName), processPath))
                return CommandName;
        }

        return processPath;
    }

    private static bool SameFile(string candidate, string path)
    {
        try
        {
            return File.Exists(candidate) && RealPath(candidate) == RealPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string RealPath(string path) =>
        new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);

    internal static string Entry(string executable) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=Floating Media Controller\n" +
        "Comment=Every playing tab and app, in one floating widget\n" +
        $"Exec={Quote(executable)}\n" +
        $"Icon={AppInfo.Id}\n" +
        "Terminal=false\n" +
        "X-GNOME-Autostart-enabled=true\n";

    /// <summary>Quotes an Exec argument as the Desktop Entry spec asks.</summary>
    internal static string Quote(string arg)
    {
        if (arg.All(c => char.IsLetterOrDigit(c) || c is '/' or '.' or '-' or '_'))
            return arg;

        var escaped = arg.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("`", "\\\\`").Replace("$", "\\\\$").Replace("%", "%%");
        return "\"" + escaped + "\"";
    }
}
