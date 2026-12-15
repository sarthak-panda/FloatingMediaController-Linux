using System.Collections.Concurrent;

namespace FloatingMediaController.Platform;

/// <summary>
/// Finds app icons in the user's icon theme (https://specifications.freedesktop.org/icon-theme-spec/):
/// the current theme, the themes it inherits, hicolor, then /usr/share/pixmaps. Returns a file path,
/// PNG or SVG; .xpm files are skipped.
/// </summary>
internal sealed class IconTheme
{
    private static readonly string[] Extensions = { ".png", ".svg" };

    private readonly IReadOnlyList<string> _baseDirs;
    private readonly IReadOnlyList<string> _themeNames;
    private readonly ConcurrentDictionary<(string, int, int), string?> _cache = new();
    private readonly ConcurrentDictionary<string, Theme?> _themes = new(StringComparer.Ordinal);

    public IconTheme(IReadOnlyList<string>? baseDirs = null, string? themeName = null)
    {
        _baseDirs = baseDirs ?? DefaultBaseDirs();
        var name = themeName ?? CurrentThemeName();
        // Fallbacks for when the current theme lacks an app's icon: the desktops' default themes, then hicolor.
        _themeNames = new[] { name, "Adwaita", "breeze", "hicolor" }.Where(n => !string.IsNullOrEmpty(n)).Cast<string>().Distinct().ToList();
    }

    public static IconTheme Shared { get; } = new();

    public string CurrentTheme => _themeNames[0];

    /// <summary>The icon file for <paramref name="iconName"/> nearest to <paramref name="size"/> px, or null.</summary>
    /// <param name="iconName">An icon name ("vlc", "org.gnome.Rhythmbox3") or an absolute path (some .desktop files have one).</param>
    public string? Find(string? iconName, int size = 32, int scale = 1)
    {
        if (string.IsNullOrWhiteSpace(iconName))
            return null;
        return _cache.GetOrAdd((iconName, size, scale), key => Lookup(key.Item1, key.Item2, key.Item3));
    }

    private string? Lookup(string iconName, int size, int scale)
    {
        if (Path.IsPathRooted(iconName))
            return File.Exists(iconName) ? iconName : null;

        // Strip an extension some .desktop files wrongly include ("Icon=foo.png").
        foreach (var ext in Extensions.Append(".xpm"))
        {
            if (iconName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                iconName = iconName[..^ext.Length];
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var themeName in _themeNames)
        {
            if (FindInTheme(themeName, iconName, size, scale, visited) is { } found)
                return found;
        }

        foreach (var dir in _baseDirs)
        {
            foreach (var ext in Extensions)
            {
                var path = Path.Combine(dir, iconName + ext);
                if (File.Exists(path))
                    return path;
            }
        }

        return null;
    }

    /// <summary>The theme, then the themes it inherits from, depth-first (as the spec's FindIconHelper).</summary>
    private string? FindInTheme(string themeName, string icon, int size, int scale, HashSet<string> visited)
    {
        if (!visited.Add(themeName) || LoadTheme(themeName) is not { } theme)
            return null;

        if (theme.Lookup(icon, size, scale, Extensions) is { } found)
            return found;

        foreach (var parent in theme.Inherits)
        {
            if (FindInTheme(parent, icon, size, scale, visited) is { } inherited)
                return inherited;
        }

        return null;
    }

    private Theme? LoadTheme(string name) => _themes.GetOrAdd(name, n =>
    {
        var roots = _baseDirs.Select(d => Path.Combine(d, n)).Where(Directory.Exists).ToList();
        var index = roots.Select(r => Path.Combine(r, "index.theme")).FirstOrDefault(File.Exists);
        return index is null ? null : Theme.Parse(index, roots);
    });

    private static IReadOnlyList<string> DefaultBaseDirs()
    {
        var dirs = new List<string> { Path.Combine(XdgPaths.Home, ".icons") };
        dirs.AddRange(XdgPaths.DataDirs.Select(d => Path.Combine(d, "icons")));
        foreach (var extra in new[]
                 {
                     Path.Combine(XdgPaths.DataHome, "flatpak", "exports", "share", "icons"),
                     "/var/lib/flatpak/exports/share/icons",
                     "/var/lib/snapd/desktop/icons",
                 })
        {
            if (!dirs.Contains(extra))
                dirs.Add(extra);
        }

        dirs.Add("/usr/share/pixmaps");
        return dirs.Distinct().ToList();
    }

    /// <summary>The icon theme from GTK's or KDE's settings files (GNOME's dconf setting is not a plain file).</summary>
    internal static string? CurrentThemeName()
    {
        var config = XdgPaths.ConfigHome;
        foreach (var (file, group, key) in new[]
                 {
                     (Path.Combine(config, "kdeglobals"), "[Icons]", "Theme"),
                     (Path.Combine(config, "gtk-4.0", "settings.ini"), "[Settings]", "gtk-icon-theme-name"),
                     (Path.Combine(config, "gtk-3.0", "settings.ini"), "[Settings]", "gtk-icon-theme-name"),
                 })
        {
            if (ReadIni(file, group, key) is { Length: > 0 } value)
                return value.Trim('"');
        }

        return null;
    }

    private static string? ReadIni(string path, string group, string key)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var inGroup = false;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                    inGroup = line == group;
                else if (inGroup && line.StartsWith(key, StringComparison.Ordinal) && line[key.Length..].TrimStart().StartsWith('='))
                    return line[(line.IndexOf('=') + 1)..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: no preference.
        }

        return null;
    }

    private sealed class Theme
    {
        private readonly IReadOnlyList<string> _roots;
        private readonly IReadOnlyList<SubDir> _dirs;

        private Theme(IReadOnlyList<string> roots, IReadOnlyList<SubDir> dirs, IReadOnlyList<string> inherits)
        {
            _roots = roots;
            _dirs = dirs;
            Inherits = inherits;
        }

        public IReadOnlyList<string> Inherits { get; }

        public static Theme Parse(string indexPath, IReadOnlyList<string> roots)
        {
            var groups = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            Dictionary<string, string>? current = null;
            foreach (var raw in File.ReadLines(indexPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                if (line[0] == '[' && line[^1] == ']')
                {
                    var name = line[1..^1];
                    if (!groups.TryGetValue(name, out current))
                        groups[name] = current = new Dictionary<string, string>(StringComparer.Ordinal);
                    continue;
                }

                var eq = line.IndexOf('=');
                if (current is not null && eq > 0)
                    current.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim());
            }

            var main = groups.GetValueOrDefault("Icon Theme") ?? new Dictionary<string, string>();
            static IEnumerable<string> List(Dictionary<string, string> g, string key) =>
                g.TryGetValue(key, out var v) ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Enumerable.Empty<string>();

            var dirs = new List<SubDir>();
            foreach (var name in List(main, "Directories").Concat(List(main, "ScaledDirectories")).Distinct())
            {
                if (!groups.TryGetValue(name, out var g))
                    continue;
                int Int(string key, int fallback) => g.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;
                var size = Int("Size", 0);
                if (size <= 0)
                    continue;
                // App icons only: their context is "Applications" (or "apps"); leave out actions, devices, …
                var context = g.GetValueOrDefault("Context");
                if (context is not null && context is not ("Applications" or "apps") && !name.Contains("apps", StringComparison.Ordinal))
                    continue;
                dirs.Add(new SubDir(name, size, Int("Scale", 1), g.GetValueOrDefault("Type") ?? "Threshold",
                    Int("MinSize", size), Int("MaxSize", size), Int("Threshold", 2)));
            }

            var inherits = List(main, "Inherits").ToList();
            if (!inherits.Contains("hicolor") && Path.GetFileName(Path.GetDirectoryName(indexPath)) != "hicolor")
                inherits.Add("hicolor");
            return new Theme(roots, dirs, inherits);
        }

        /// <summary>The spec's LookupIcon: a directory that matches the size exactly, else the closest.</summary>
        public string? Lookup(string icon, int size, int scale, string[] extensions)
        {
            string? closest = null;
            var best = int.MaxValue;
            foreach (var dir in _dirs)
            {
                foreach (var root in _roots)
                {
                    foreach (var ext in extensions)
                    {
                        var path = Path.Combine(root, dir.Name, icon + ext);
                        if (!File.Exists(path))
                            continue;
                        if (dir.Matches(size, scale))
                            return path;
                        var distance = dir.Distance(size, scale);
                        if (distance < best)
                        {
                            best = distance;
                            closest = path;
                        }
                    }
                }
            }

            return closest;
        }

        private sealed record SubDir(string Name, int Size, int Scale, string Type, int MinSize, int MaxSize, int Threshold)
        {
            public bool Matches(int size, int scale) => Scale == scale && Type switch
            {
                "Fixed" => Size == size,
                "Scalable" => MinSize <= size && size <= MaxSize,
                _ => Size - Threshold <= size && size <= Size + Threshold,
            };

            public int Distance(int size, int scale)
            {
                var wanted = size * scale;
                return Type switch
                {
                    "Fixed" => Math.Abs(Size * Scale - wanted),
                    "Scalable" when wanted < MinSize * Scale => MinSize * Scale - wanted,
                    "Scalable" when wanted > MaxSize * Scale => wanted - MaxSize * Scale,
                    "Scalable" => 0,
                    _ when wanted < (Size - Threshold) * Scale => (Size - Threshold) * Scale - wanted,
                    _ when wanted > (Size + Threshold) * Scale => wanted - (Size + Threshold) * Scale,
                    _ => 0,
                };
            }
        }
    }
}
