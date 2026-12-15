namespace FloatingMediaController.Platform;

/// <summary>
/// The XDG base directories (https://specifications.freedesktop.org/basedir-spec/), with the spec's defaults.
/// A relative value in an XDG variable is invalid by the spec and is ignored.
/// </summary>
internal static class XdgPaths
{
    public const string AppFolder = "FloatingMediaController";

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>settings.json lives here: ~/.config/FloatingMediaController.</summary>
    public static string Config => Path.Combine(ConfigHome, AppFolder);

    /// <summary>app.log lives here: ~/.local/state/FloatingMediaController.</summary>
    public static string State => Path.Combine(StateHome, AppFolder);

    public static string Cache => Path.Combine(CacheHome, AppFolder);

    public static string ConfigHome => Dir("XDG_CONFIG_HOME", ".config");

    public static string StateHome => Dir("XDG_STATE_HOME", Path.Combine(".local", "state"));

    public static string DataHome => Dir("XDG_DATA_HOME", Path.Combine(".local", "share"));

    public static string CacheHome => Dir("XDG_CACHE_HOME", ".cache");

    /// <summary>XDG_DATA_HOME first, then XDG_DATA_DIRS (default /usr/local/share:/usr/share).</summary>
    public static IReadOnlyList<string> DataDirs
    {
        get
        {
            var list = new List<string> { DataHome };
            var dirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
            var parts = string.IsNullOrWhiteSpace(dirs) ? new[] { "/usr/local/share", "/usr/share" } : dirs.Split(':');
            foreach (var d in parts)
            {
                if (Path.IsPathRooted(d) && !list.Contains(d.TrimEnd('/')))
                    list.Add(d.TrimEnd('/'));
            }

            return list;
        }
    }

    /// <summary>
    /// $XDG_RUNTIME_DIR (per user, mode 0700, on tmpfs), or null when it is not set or not usable.
    /// </summary>
    public static string? RuntimeDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return !string.IsNullOrEmpty(dir) && Path.IsPathRooted(dir) && Directory.Exists(dir) ? dir : null;
        }
    }

    private static string Dir(string variable, string fallbackUnderHome)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrEmpty(value) && Path.IsPathRooted(value) ? value : Path.Combine(Home, fallbackUnderHome);
    }
}
