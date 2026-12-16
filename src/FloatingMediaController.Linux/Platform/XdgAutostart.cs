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

    /// <summary>The path that starts this app again: the AppImage when run from one, else this executable.</summary>
    internal static string Executable() =>
        Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } appImage ? appImage : Environment.ProcessPath ?? "floating-media-controller";

    internal static string Entry(string executable) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=Floating Media Controller\n" +
        "Comment=Every playing tab and app, in one floating widget\n" +
        $"Exec={Quote(executable)}\n" +
        "Icon=floating-media-controller\n" +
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
