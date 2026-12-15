using System.Globalization;

namespace FloatingMediaController.Platform;

/// <summary>An installed app, from its .desktop file.</summary>
/// <param name="Id">The desktop file id without ".desktop": "firefox", "org.gnome.Rhythmbox3".</param>
/// <param name="Program">The catalog name of the program it runs (<see cref="LinuxNames.Normalize"/>).</param>
internal sealed record DesktopEntry(string Id, string Name, string? Icon, string? Program, string? WmClass, string? SandboxAppId, string Path);

/// <summary>
/// The installed apps (https://specifications.freedesktop.org/desktop-entry-spec/), for names and icons:
/// the Linux counterpart of reading an exe's description and icon on Windows. Includes Flatpak and Snap apps.
/// Read once, on first use; <see cref="Reload"/> reads again (after an app is installed).
/// </summary>
internal sealed class DesktopEntries
{
    private readonly Func<IReadOnlyList<string>> _dataDirs;
    private readonly string? _locale;
    private Index? _index;

    public DesktopEntries(Func<IReadOnlyList<string>>? dataDirs = null, string? locale = null)
    {
        _dataDirs = dataDirs ?? DefaultDataDirs;
        _locale = locale ?? Locale();
    }

    public static DesktopEntries Shared { get; } = new();

    public void Reload() => Volatile.Write(ref _index, null);

    public IReadOnlyCollection<DesktopEntry> All => GetIndex().ById.Values;

    /// <summary>
    /// Finds an app by the most specific clue first: a .desktop id (MPRIS DesktopEntry), a sandbox app id,
    /// a window class, then a program name.
    /// </summary>
    public DesktopEntry? Find(string? desktopId = null, string? sandboxAppId = null, string? programName = null, string? wmClass = null)
    {
        var index = GetIndex();
        if (Clean(desktopId) is { } id && index.ById.TryGetValue(id, out var byId))
            return byId;
        if (Clean(sandboxAppId) is { } sandbox && (index.BySandbox.TryGetValue(sandbox, out var bySandbox) || index.ById.TryGetValue(sandbox, out bySandbox)))
            return bySandbox;
        if (Clean(wmClass) is { } cls && index.ByWmClass.TryGetValue(cls, out var byClass))
            return byClass;
        if (Clean(programName) is { } program)
        {
            if (index.ByProgram.TryGetValue(LinuxNames.Normalize(program), out var byProgram))
                return byProgram;
            if (index.ById.TryGetValue(program, out var byProgramId))
                return byProgramId;
        }

        return null;
    }

    private static string? Clean(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        id = id.Trim();
        return id.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase) ? id[..^".desktop".Length] : id;
    }

    private Index GetIndex()
    {
        var index = Volatile.Read(ref _index);
        if (index is null)
        {
            index = Build();
            Volatile.Write(ref _index, index);
        }

        return index;
    }

    private Index Build()
    {
        var index = new Index();
        foreach (var dir in _dataDirs())
        {
            var apps = System.IO.Path.Combine(dir, "applications");
            if (!Directory.Exists(apps))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(apps, "*.desktop", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                // The id of applications/kde4/foo.desktop is "kde4-foo". Earlier directories win.
                var id = System.IO.Path.GetRelativePath(apps, file)[..^".desktop".Length].Replace('/', '-');
                if (index.ById.ContainsKey(id) || index.Hidden.Contains(id))
                    continue;
                var entry = Parse(id, file, _locale, out var visible);
                if (entry is null)
                {
                    index.Hidden.Add(id); // Hidden=true deletes the entry for lower-priority directories too
                    continue;
                }

                index.ById[id] = entry;
                if (!visible)
                    continue; // NoDisplay entries are found by id only (helpers, URL handlers)
                if (entry.SandboxAppId is { } sandbox)
                    index.BySandbox.TryAdd(sandbox, entry);
                if (entry.WmClass is { } cls)
                    index.ByWmClass.TryAdd(cls, entry);
                if (entry.Program is { } program)
                    index.ByProgram.TryAdd(program, entry);
            }
        }

        return index;
    }

    /// <summary>Reads the [Desktop Entry] group. Null for non-apps and hidden entries.</summary>
    internal static DesktopEntry? Parse(string id, string path, string? locale, out bool visible)
    {
        visible = false;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inMain = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line[0] == '[')
            {
                inMain = line == "[Desktop Entry]";
                continue;
            }

            var eq = line.IndexOf('=');
            if (inMain && eq > 0)
                values.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim());
        }

        string? Get(string key) => values.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
        if (Get("Type") is { } type && type != "Application")
            return null;
        if (Get("Hidden") == "true")
            return null;

        var name = LocalizedName(values, locale) ?? Get("Name");
        if (name is null)
            return null;

        var exec = Get("Exec");
        var (program, sandboxFromExec) = Program(exec);
        var sandbox = Get("X-Flatpak") ?? (Get("X-SnapInstanceName") is { } snap ? "snap." + snap : null) ?? sandboxFromExec;
        visible = Get("NoDisplay") != "true";
        return new DesktopEntry(id, Unescape(name), Get("Icon"), program, Get("StartupWMClass")?.ToLowerInvariant() is { } c ? c : null, sandbox, path);
    }

    private static string? LocalizedName(Dictionary<string, string> values, string? locale)
    {
        if (string.IsNullOrEmpty(locale))
            return null;
        // "de_DE.UTF-8@euro" → try Name[de_DE@euro], Name[de_DE], Name[de@euro], Name[de].
        var at = locale.IndexOf('@');
        var modifier = at >= 0 ? locale[at..] : string.Empty;
        var bare = at >= 0 ? locale[..at] : locale;
        var dot = bare.IndexOf('.');
        if (dot >= 0)
            bare = bare[..dot];
        var lang = bare.Split('_')[0];
        foreach (var key in new[] { bare + modifier, bare, lang + modifier, lang }.Distinct())
        {
            if (values.TryGetValue($"Name[{key}]", out var v) && v.Length > 0)
                return v;
        }

        return null;
    }

    /// <summary>
    /// The program an Exec line runs, and the sandboxed app it starts: "env FOO=1 /usr/bin/vlc --started-from-file %U"
    /// → "vlc"; "/usr/bin/flatpak run --branch=stable --command=spotify com.spotify.Client" → "spotify" in "com.spotify.Client".
    /// </summary>
    internal static (string? Program, string? Sandbox) Program(string? exec)
    {
        if (exec is null)
            return (null, null);
        var tokens = Tokenize(exec);
        var i = 0;
        if (i < tokens.Count && System.IO.Path.GetFileName(tokens[i]) == "env")
        {
            i++;
            while (i < tokens.Count && (tokens[i].Contains('=') || tokens[i].StartsWith('-')))
                i++;
        }

        if (i >= tokens.Count)
            return (null, null);

        var program = System.IO.Path.GetFileName(tokens[i]);
        if (program == "flatpak" && tokens.Skip(i + 1).Contains("run"))
        {
            string? command = null, app = null;
            foreach (var t in tokens.Skip(tokens.IndexOf("run", i) + 1))
            {
                if (t.StartsWith("--command=", StringComparison.Ordinal))
                    command = t["--command=".Length..];
                else if (!t.StartsWith('-'))
                {
                    app = t;
                    break;
                }
            }

            return (command is null ? null : LinuxNames.Normalize(command), app);
        }

        if (program == "snap" && i + 2 < tokens.Count && tokens[i + 1] == "run")
        {
            var snap = tokens.Skip(i + 2).FirstOrDefault(t => !t.StartsWith('-'));
            return snap is null ? (null, null) : (LinuxNames.Normalize(snap.Split('.')[0]), "snap." + snap.Split('.')[0]);
        }

        return (LinuxNames.Normalize(program), null);
    }

    private static List<string> Tokenize(string exec)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < exec.Length; i++)
        {
            var c = exec[i];
            if (c == '"')
                quoted = !quoted;
            else if (c == '\\' && quoted && i + 1 < exec.Length)
                current.Append(exec[++i]);
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                    tokens.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(c);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    private static string Unescape(string s) =>
        s.Contains('\\') ? s.Replace("\\s", " ").Replace("\\n", " ").Replace("\\t", " ").Replace("\\\\", "\\") : s;

    private static IReadOnlyList<string> DefaultDataDirs()
    {
        var dirs = XdgPaths.DataDirs.ToList();
        // Sandboxed apps export their .desktop files here; most distributions add these to XDG_DATA_DIRS,
        // but a session started oddly may not have them.
        foreach (var extra in new[]
                 {
                     System.IO.Path.Combine(XdgPaths.DataHome, "flatpak", "exports", "share"),
                     "/var/lib/flatpak/exports/share",
                     "/var/lib/snapd/desktop",
                 })
        {
            if (!dirs.Contains(extra))
                dirs.Add(extra);
        }

        return dirs;
    }

    private static string? Locale()
    {
        foreach (var v in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var value = Environment.GetEnvironmentVariable(v);
            if (!string.IsNullOrEmpty(value) && value != "C" && value != "POSIX" && !value.StartsWith("C.", StringComparison.Ordinal))
                return value;
        }

        var culture = CultureInfo.CurrentUICulture.Name;
        return string.IsNullOrEmpty(culture) ? null : culture.Replace('-', '_');
    }

    private sealed class Index
    {
        public Dictionary<string, DesktopEntry> ById { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DesktopEntry> BySandbox { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DesktopEntry> ByWmClass { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DesktopEntry> ByProgram { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Hidden { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
