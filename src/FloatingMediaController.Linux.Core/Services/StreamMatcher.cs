using FloatingMediaController.Platform;

namespace FloatingMediaController.Services;

/// <summary>
/// Which audio streams belong to an MPRIS player: the Linux counterpart of the shared AppMatcher, which matches
/// Windows media sessions to audio sessions by AUMID. Rules, in order; the first that finds any stream wins:
/// <list type="number">
/// <item>Same process, or a child of the player's process (browsers and Electron apps play from a child).</item>
/// <item>Same Flatpak or Snap app (the player's D-Bus connection may be the sandbox's proxy, not the app).</item>
/// <item>The player's .desktop id is the stream's icon name or app name ("org.gnome.Rhythmbox3").</item>
/// <item>Same program name.</item>
/// </list>
/// </summary>
internal static class StreamMatcher
{
    /// <summary>Last segments of reverse-DNS ids too generic to identify an app on their own.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "client", "app", "application", "desktop", "player", "browser", "music", "media", "video", "audio", "main",
    };

    public static IReadOnlyList<AudioSessionSnapshot> Match(MprisPlayer player, IReadOnlyList<AudioSessionSnapshot> streams, IProcessTree processes)
    {
        // 1. The player's own process tree. Not when the owner is a sandbox's D-Bus proxy (ProcessName null):
        //    the app is then not a descendant of it.
        if (player.ProcessName is not null && player.ProcessId != 0)
        {
            var byTree = streams.Where(s => s.ProcessVerified && processes.IsSameOrDescendant(s.ProcessId, player.ProcessId)).ToList();
            if (byTree.Count > 0)
                return byTree;
        }

        // 2. The same sandboxed app.
        if (player.SandboxAppId is { } sandbox)
        {
            var bySandbox = streams.Where(s => string.Equals(s.SandboxAppId, sandbox, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bySandbox.Count > 0)
                return bySandbox;
        }

        // 3. The .desktop id.
        var entry = Key(player.DesktopEntry);
        if (entry is not null)
        {
            var byEntry = streams.Where(s => Key(s.IconName) == entry || Key(s.AppName) == entry || Key(s.SandboxAppId) == entry).ToList();
            if (byEntry.Count > 0)
                return byEntry;
        }

        // 4. The program's name: the bus owner's, or the one in the bus name ("org.mpris.MediaPlayer2.vlc").
        var name = player.Session.AppId;
        return streams.Where(s => s.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>The streams of the browser that a tab from the extension is in ("Chrome", "Firefox").</summary>
    public static IReadOnlyList<AudioSessionSnapshot> BrowserStreams(string? browser, IReadOnlyList<AudioSessionSnapshot> streams)
    {
        var names = LinuxNames.BrowserProcesses(browser);
        return streams.Where(s => names.Contains(s.ProcessName, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// True when a connected extension already lists this browser's tabs one by one, so the browser's own MPRIS
    /// player is hidden (as the Windows widget hides the browser's GSMTC session).
    /// </summary>
    public static bool IsCoveredByExtension(MprisPlayer player, IEnumerable<string> connectedBrowsers) =>
        connectedBrowsers.Any(b => LinuxNames.BrowserProcesses(b).Contains(player.Session.AppId, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// A comparable form of an app id: "org.gnome.Rhythmbox3" → "rhythmbox", "vlc.desktop" → "vlc";
    /// null for ids too generic to trust ("com.spotify.Client" → "client" → null).
    /// </summary>
    internal static string? Key(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var k = id.Trim().ToLowerInvariant();
        if (k.EndsWith(".desktop", StringComparison.Ordinal))
            k = k[..^".desktop".Length];
        var dot = k.LastIndexOf('.');
        if (dot >= 0)
            k = k[(dot + 1)..];
        k = k.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        k = LinuxNames.Normalize(k);
        return k.Length < 3 || Generic.Contains(k) ? null : k;
    }
}
