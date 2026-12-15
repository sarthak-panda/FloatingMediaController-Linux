using Tmds.DBus.Protocol;

namespace AudioProbe;

internal sealed record DesktopInfo(
    string SessionType, string CurrentDesktop, string? Compositor, bool HasWaylandDisplay, bool HasX11Display);

internal sealed record ProcInfo(uint Pid, uint ParentPid, string? Comm, string? Exe, string? SandboxAppId);

internal static class Desktop
{
    public static DesktopInfo Detect()
    {
        string Env(string k) => Environment.GetEnvironmentVariable(k) ?? "";
        string? compositor =
            Env("HYPRLAND_INSTANCE_SIGNATURE").Length > 0 ? "Hyprland" :
            Env("SWAYSOCK").Length > 0 ? "Sway" :
            Env("NIRI_SOCKET").Length > 0 ? "niri" :
            Env("I3SOCK").Length > 0 ? "i3" :
            Env("KDE_FULL_SESSION").Length > 0 ? "KWin" :
            Env("XDG_CURRENT_DESKTOP").Contains("GNOME", StringComparison.OrdinalIgnoreCase) ? "Mutter" :
            Env("XDG_CURRENT_DESKTOP").Contains("COSMIC", StringComparison.OrdinalIgnoreCase) ? "cosmic-comp" : null;
        return new DesktopInfo(
            Env("XDG_SESSION_TYPE") is { Length: > 0 } t ? t : "unknown",
            Env("XDG_CURRENT_DESKTOP") is { Length: > 0 } d ? d : "unknown",
            compositor, Env("WAYLAND_DISPLAY").Length > 0, Env("DISPLAY").Length > 0);
    }

    public static ProcInfo? Proc(uint pid)
    {
        var dir = $"/proc/{pid}";
        if (!Directory.Exists(dir)) return null;
        string? Read(string f) { try { return File.ReadAllText(Path.Combine(dir, f)).Trim(); } catch { return null; } }
        string? exe = null;
        try { exe = new FileInfo(Path.Combine(dir, "exe")).LinkTarget; } catch { }
        uint ppid = 0;
        var stat = Read("stat");
        if (stat != null)
        {
            // "pid (comm) state ppid ...": comm may contain spaces and parentheses, so split after the last ')'.
            var rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            if (rest.Length > 1) uint.TryParse(rest[1], out ppid);
        }
        return new ProcInfo(pid, ppid, Read("comm"), exe, SandboxAppId(Read("cgroup")));
    }

    /// <summary>Flatpak and Snap apps run in a systemd scope named after the app id.</summary>
    internal static string? SandboxAppId(string? cgroup)
    {
        if (cgroup == null) return null;
        foreach (var part in cgroup.Split('/', '\n'))
        {
            if (part.StartsWith("app-flatpak-", StringComparison.Ordinal))
            {
                var id = part["app-flatpak-".Length..];
                var dash = id.LastIndexOf('-');
                return dash > 0 ? id[..dash] : id;
            }
            if (part.StartsWith("snap.", StringComparison.Ordinal))
                return "snap:" + part.Split('.')[1];
        }
        return null;
    }

    /// <summary>True when <paramref name="pid"/> is <paramref name="ancestor"/> or one of its descendants.</summary>
    public static bool IsSameOrDescendant(uint pid, uint ancestor)
    {
        for (int depth = 0; depth < 32 && pid > 1; depth++)
        {
            if (pid == ancestor) return true;
            var p = Proc(pid);
            if (p == null) return false;
            pid = p.ParentPid;
        }
        return false;
    }

    public static async Task<string> TrayStatusAsync(DBusConnection bus)
    {
        var names = await bus.ListServicesAsync();
        if (!names.Contains("org.kde.StatusNotifierWatcher"))
            return "no StatusNotifierWatcher on the session bus → no tray (stock GNOME without the AppIndicator extension, or a bar without a tray)";
        return "StatusNotifierWatcher present → tray icon available";
    }

    public static async Task<string> GlobalShortcutsStatusAsync(DBusConnection bus)
    {
        var names = await bus.ListServicesAsync();
        var activatable = await bus.ListActivatableServicesAsync();
        const string portal = "org.freedesktop.portal.Desktop";
        if (!names.Contains(portal) && !activatable.Contains(portal))
            return "no xdg-desktop-portal → use the --toggle command bound in the desktop's own shortcut settings";
        try
        {
            MessageBuffer msg;
            using (var w = bus.GetMessageWriter())
            {
                w.WriteMethodCallHeader(portal, "/org/freedesktop/portal/desktop", "org.freedesktop.DBus.Properties", "Get", "ss");
                w.WriteString("org.freedesktop.portal.GlobalShortcuts");
                w.WriteString("version");
                msg = w.CreateMessage();
            }
            var v = await bus.CallMethodAsync(msg, static (Message m, object? _) => m.GetBodyReader().ReadVariantValue());
            return $"GlobalShortcuts portal version {v.GetUInt32()} → register Ctrl+Alt+M through the portal";
        }
        catch (DBusErrorReplyException e)
        {
            return $"portal present but no GlobalShortcuts interface ({e.ErrorName}) → --toggle fallback";
        }
    }
}
