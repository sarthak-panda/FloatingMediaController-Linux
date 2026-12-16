using FloatingMediaController.Infrastructure;
using Tmds.DBus.Protocol;

namespace FloatingMediaController.Platform;

/// <summary>What the current desktop session is, read from the environment once at start-up.</summary>
internal sealed record DesktopEnvironment(string SessionType, string Desktop, string? Compositor, bool XWayland)
{
    public static DesktopEnvironment Detect() => Detect(Environment.GetEnvironmentVariable);

    internal static DesktopEnvironment Detect(Func<string, string?> env)
    {
        var wayland = !string.IsNullOrEmpty(env("WAYLAND_DISPLAY"));
        var type = env("XDG_SESSION_TYPE") is { Length: > 0 } t ? t.ToLowerInvariant() : wayland ? "wayland" : env("DISPLAY") is { Length: > 0 } ? "x11" : "unknown";
        var desktop = env("XDG_CURRENT_DESKTOP") is { Length: > 0 } d ? d : env("DESKTOP_SESSION") ?? "unknown";
        string? compositor =
            !string.IsNullOrEmpty(env("HYPRLAND_INSTANCE_SIGNATURE")) ? "hyprland" :
            !string.IsNullOrEmpty(env("SWAYSOCK")) ? "sway" :
            !string.IsNullOrEmpty(env("NIRI_SOCKET")) ? "niri" :
            !string.IsNullOrEmpty(env("I3SOCK")) ? "i3" :
            null;
        return new DesktopEnvironment(type, desktop, compositor, wayland && !string.IsNullOrEmpty(env("DISPLAY")));
    }

    /// <summary>Tiling compositors: no minimize, and the user's own config starts apps and binds keys.</summary>
    public bool IsTiling => Compositor is not null;

    public bool Is(string name) => Desktop.Split(':').Any(d => d.Equals(name, StringComparison.OrdinalIgnoreCase));

    public override string ToString() =>
        $"session={SessionType} desktop={Desktop}{(Compositor is null ? string.Empty : " compositor=" + Compositor)}{(XWayland ? " (XWayland)" : string.Empty)}";
}

/// <summary>
/// What the widget can offer on this desktop. Settings hides what the desktop cannot do, rather than greying it
/// out (plan §5.3).
/// </summary>
public sealed class PlatformCapabilities
{
    internal PlatformCapabilities(DesktopEnvironment desktop, bool hasTray, bool hasCompositor)
    {
        Desktop = desktop;
        HasTray = hasTray;
        HasCompositor = hasCompositor;
    }

    internal DesktopEnvironment Desktop { get; }

    /// <summary>A StatusNotifierItem host is running (KDE, most tiling bars, GNOME with the AppIndicator extension).</summary>
    public bool HasTray { get; }

    /// <summary>Translucency and rounded corners work; without a compositor the panel is drawn opaque.</summary>
    public bool HasCompositor { get; }

    /// <summary>Minimizing to a taskbar button: not on tiling compositors, which have neither.</summary>
    public bool CanMinimize => !Desktop.IsTiling;

    /// <summary>XDG autostart is honoured by full desktops; tiling compositors start apps from their own config.</summary>
    public bool CanAutostart => !Desktop.IsTiling;

    /// <summary>Real blur behind the widget. Phase 4 (KWin blur); hidden until then.</summary>
    public bool CanBlur => false;

    /// <summary>Apps may register a global shortcut themselves. Phase 4 (portal, XGrabKey); until then the command is shown.</summary>
    public bool CanRegisterShortcut => false;

    public static PlatformCapabilities Unknown { get; } = new(new DesktopEnvironment("unknown", "unknown", null, false), true, true);

    public static async Task<PlatformCapabilities> DetectAsync()
    {
        var desktop = DesktopEnvironment.Detect();
        var tray = await HasStatusNotifierWatcherAsync().ConfigureAwait(false);
        bool compositor;
        try
        {
            compositor = X11.HasCompositor() ?? true; // no X server reachable: assume one
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            compositor = true;
        }

        var caps = new PlatformCapabilities(desktop, tray, compositor);
        Log.Info($"Desktop: {desktop}; tray={tray}; compositor={compositor}");
        return caps;
    }

    private static async Task<bool> HasStatusNotifierWatcherAsync()
    {
        if (DBusAddress.Session is not { } address)
            return false;

        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync().ConfigureAwait(false);
            var timeout = Task.Delay(TimeSpan.FromSeconds(2));
            var call = bus.CallMethodAsync(NameHasOwner(bus, "org.kde.StatusNotifierWatcher"), static (Message m, object? _) => m.GetBodyReader().ReadBool());
            return await Task.WhenAny(call, timeout).ConfigureAwait(false) == call && await call.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Looking for a tray (StatusNotifierWatcher)");
            return false;
        }
    }

    private static MessageBuffer NameHasOwner(DBusConnection bus, string name)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s");
        w.WriteString(name);
        return w.CreateMessage();
    }
}
