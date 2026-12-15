namespace FloatingMediaController.Platform;

/// <summary>
/// Turns Linux process names into the names the shared (Windows) catalog uses: "firefox-bin" → "firefox",
/// "google-chrome-stable" → "chrome", "signal-desktop" → "signal". With these, the upstream AppIdentity,
/// AudioSourceCatalog and BrowserIdentity work unchanged.
/// </summary>
internal static class LinuxNames
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // Browsers
        ["firefox-bin"] = "firefox",
        ["firefox-esr"] = "firefox",
        ["firefox-developer-edition"] = "firefox",
        ["firefox-nightly"] = "firefox",
        ["librewolf-bin"] = "librewolf",
        ["waterfox-bin"] = "waterfox",
        ["google-chrome"] = "chrome",
        ["google-chrome-stable"] = "chrome",
        ["google-chrome-beta"] = "chrome",
        ["google-chrome-unstable"] = "chrome",
        ["chromium-browser"] = "chromium",
        ["brave-browser"] = "brave",
        ["brave-browser-stable"] = "brave",
        ["vivaldi-bin"] = "vivaldi",
        ["vivaldi-stable"] = "vivaldi",
        ["opera-stable"] = "opera",
        ["microsoft-edge"] = "msedge",
        ["microsoft-edge-stable"] = "msedge",
        ["microsoft-edge-beta"] = "msedge",
        ["microsoft-edge-dev"] = "msedge",

        // Calls and chat
        ["signal-desktop"] = "signal",
        ["signal-desktop-beta"] = "signal",
        ["telegram-desktop"] = "telegram",
        ["teams-for-linux"] = "msteams",
        ["zoom.real"] = "zoom",
        ["zoomlauncher"] = "zoom",
        ["discord-canary"] = "discord",
        ["discordcanary"] = "discord",
        ["discord-ptb"] = "discord",
        ["discordptb"] = "discord",
        ["vesktop"] = "discord",
        ["skypeforlinux"] = "skype",
        ["whatsapp-for-linux"] = "whatsapp",
        ["whatsdesk"] = "whatsapp",
        ["slack-desktop"] = "slack",

        // Virtual machines
        ["virtualbox"] = "virtualboxvm",
        ["vboxheadless"] = "virtualboxvm",
    };

    /// <summary>Generic hosts whose own name says nothing about the app they run.</summary>
    private static readonly string[] Interpreters =
    {
        "python", "python2", "python3", "perl", "node", "nodejs", "java", "gjs", "ruby", "mono", "dotnet", "electron", "bash", "sh",
    };

    /// <summary>
    /// The catalog name of a process, from its executable path or name (and, where that is a generic host,
    /// its comm and the audio stream's application.name).
    /// </summary>
    public static string Normalize(string? exeOrBinary, string? comm = null, string? appName = null)
    {
        var name = Base(exeOrBinary) ?? Base(comm) ?? appName ?? string.Empty;

        // Wine and Proton: the executable is the preloader; comm holds the Windows program, "Game.exe".
        if (name.StartsWith("wine", StringComparison.OrdinalIgnoreCase) && name.EndsWith("preloader", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("wine", StringComparison.OrdinalIgnoreCase) || name.Equals("wine64", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(comm) && !comm.StartsWith("wine", StringComparison.OrdinalIgnoreCase))
                name = comm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? comm[..^4] : comm;
        }
        else if (IsInterpreter(name))
        {
            // "python3 /usr/bin/quodlibet": comm is usually set to the program; else the stream's app name.
            if (!string.IsNullOrEmpty(comm) && !IsInterpreter(comm))
                name = comm;
            else if (!string.IsNullOrWhiteSpace(appName))
                name = appName.Trim();
        }

        name = name.Trim();
        return Aliases.TryGetValue(name, out var alias) ? alias : name.ToLowerInvariant();
    }

    /// <summary>The process names a browser reported by the extension ("Chrome", "Firefox") can run as.</summary>
    public static IReadOnlyList<string> BrowserProcesses(string? browser) => browser?.Trim().ToLowerInvariant() switch
    {
        // The extension reports Chromium as "Chrome": both are Chrome to it.
        "chrome" or "chromium" => new[] { "chrome", "chromium" },
        "edge" => new[] { "msedge" },
        "brave" => new[] { "brave" },
        "opera" => new[] { "opera" },
        "vivaldi" => new[] { "vivaldi" },
        "firefox" => new[] { "firefox", "librewolf", "waterfox" },
        _ => Array.Empty<string>(),
    };

    private static bool IsInterpreter(string name)
    {
        var n = name.ToLowerInvariant();
        foreach (var i in Interpreters)
        {
            // "python3.12", "node22", "electron37"
            if (n == i || n.StartsWith(i, StringComparison.Ordinal) && n[i.Length..].All(c => char.IsDigit(c) || c == '.'))
                return true;
        }

        return false;
    }

    private static string? Base(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var slash = path.LastIndexOf('/');
        var b = slash >= 0 ? path[(slash + 1)..] : path;
        return b.Length == 0 ? null : b;
    }
}
