using FloatingMediaController.Infrastructure;
using Tmds.DBus.Protocol;

namespace FloatingMediaController.Platform;

/// <summary>A global shortcut backend: the GlobalShortcuts portal, an X11 key grab, or none.</summary>
public interface IGlobalShortcut : IDisposable
{
    /// <summary>For the log and Settings.</summary>
    string Name { get; }

    /// <summary>
    /// True when the app picks the keys (X11). False when the desktop has the last word (the portal: it may
    /// ask the user, and the user can change the keys in the desktop's settings).
    /// </summary>
    bool ChoosesKeyItself { get; }

    /// <summary>The keys the desktop reports for the shortcut ("Ctrl+Alt+M"), when it says.</summary>
    string? ActiveTrigger { get; }

    event Action? Pressed;

    /// <summary>The desktop changed the shortcut (portal ShortcutsChanged).</summary>
    event Action? Changed;

    /// <summary>Binds the shortcut (null: none). Returns why it failed, or null.</summary>
    Task<string?> SetAsync(Hotkey? hotkey);

    /// <summary>Opens the desktop's own page for the app's shortcuts, where it has one.</summary>
    Task ConfigureAsync();
}

/// <summary>
/// The XDG GlobalShortcuts portal (KDE Plasma 5.27+, GNOME 48+, Hyprland): the desktop owns the key and calls
/// back with Activated. Works on Wayland, where an app can't grab keys itself.
/// </summary>
internal sealed class PortalShortcut : IGlobalShortcut
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string ObjectPath = "/org/freedesktop/portal/desktop";
    private const string Interface = "org.freedesktop.portal.GlobalShortcuts";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    internal const string ShortcutId = "toggle-widget";
    internal const string SessionToken = "floating_media_controller";
    internal const string Description = "Show, hide or find the Floating Media Controller widget";

    private readonly DBusConnection _bus;
    private readonly uint _version;
    private string? _session;
    private int _token;
    private IDisposable? _activated, _changed;

    private PortalShortcut(DBusConnection bus, uint version)
    {
        _bus = bus;
        _version = version;
    }

    public string Name => $"GlobalShortcuts portal v{_version}";

    public bool ChoosesKeyItself => false;

    public string? ActiveTrigger { get; private set; }

    public event Action? Pressed;

    public event Action? Changed;

    /// <summary>Connects and checks that a portal backend offers GlobalShortcuts; null when none does.</summary>
    public static async Task<PortalShortcut?> TryCreateAsync(string? address = null)
    {
        address ??= DBusAddress.Session;
        if (address is null)
            return null;

        var bus = new DBusConnection(address);
        try
        {
            await bus.ConnectAsync().ConfigureAwait(false);
            var version = await bus.CallMethodAsync(VersionMessage(bus),
                static (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32()).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await RegisterHostAppAsync(bus).ConfigureAwait(false);
            return new PortalShortcut(bus, version);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
            Log.Info($"No GlobalShortcuts portal: {ex.Message}");
            bus.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Tells xdg-desktop-portal 1.19+ which app this is, so the desktop can name the shortcut after it. Earlier
    /// portals work out a host app's id from its systemd scope; older backends may then show no name.
    /// </summary>
    private static async Task RegisterHostAppAsync(DBusConnection bus)
    {
        try
        {
            await bus.CallMethodAsync(RegisterMessage(bus, AppInfo.Id)).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException)
        {
            // Not offered before 1.19, or already known: nothing to do.
        }
    }

    public async Task<string?> SetAsync(Hotkey? hotkey)
    {
        try
        {
            if (hotkey is null)
            {
                // The portal has no unbind: closing the session drops its shortcuts.
                await CloseSessionAsync().ConfigureAwait(false);
                ActiveTrigger = null;
                return null;
            }

            if (_session is null)
            {
                // A fixed session token: KDE 5.27 names the app's shortcut group after it when the portal knows no
                // app id, so a per-launch token would add a new group to System Settings every time.
                var created = await RequestAsync(t => CreateSessionMessage(_bus, t, SessionToken)).ConfigureAwait(false);
                if (created is not { Code: 0 } ok || !ok.Results.TryGetValue("session_handle", out var handle))
                    return created is { Code: 1 } ? "The shortcut was turned down." : "The desktop did not open a shortcut session.";

                _session = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
                Log.Info($"GlobalShortcuts session {_session}");
                await WatchAsync(_session).ConfigureAwait(false);
            }

            var bound = await RequestAsync(t => BindMessage(_bus, _session, hotkey.Value.PortalTrigger, t)).ConfigureAwait(false);
            if (bound is null)
                return "The desktop did not answer.";
            if (bound.Value.Code == 1)
                return "The shortcut was turned down.";
            if (bound.Value.Code != 0)
                return "The desktop could not set the shortcut.";

            ActiveTrigger = bound.Value.Results.TryGetValue("shortcuts", out var list) ? TriggerOf(list) : null;
            return null;
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or ObjectDisposedException)
        {
            Log.Info($"GlobalShortcuts: {ex.Message}");
            return "The desktop could not set the shortcut.";
        }
    }

    /// <summary>Opens the desktop's shortcut settings for this app (portal version 2).</summary>
    public async Task ConfigureAsync()
    {
        if (_version < 2 || _session is null)
            return;
        try
        {
            await _bus.CallMethodAsync(ConfigureMessage(_bus, _session)).ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            Log.Info($"ConfigureShortcuts: {ex.Message}");
        }
    }

    public bool CanConfigure => _version >= 2;

    private async Task WatchAsync(string session)
    {
        _activated = await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = Interface, Member = "Activated", Path = ObjectPath },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                return (Session: r.ReadObjectPathAsString(), Id: r.ReadString());
            },
            n =>
            {
                if (n.HasValue && n.Value.Session == _session && n.Value.Id == ShortcutId)
                    Pressed?.Invoke();
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);

        _changed = await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = Interface, Member = "ShortcutsChanged", Path = ObjectPath },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var session = r.ReadObjectPathAsString();
                string? trigger = null;
                var end = r.ReadArrayStart(DBusType.Struct);
                while (r.HasNext(end))
                {
                    r.AlignStruct();
                    var id = r.ReadString();
                    var props = r.ReadDictionaryOfStringToVariantValue();
                    if (id == ShortcutId && props.TryGetValue("trigger_description", out var d) && d.GetString() is { Length: > 0 } text)
                        trigger = text;
                }

                return (Session: session, Trigger: trigger);
            },
            n =>
            {
                if (!n.HasValue || n.Value.Session != _session)
                    return;
                ActiveTrigger = n.Value.Trigger;
                Changed?.Invoke();
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls a portal method that answers through a Request object's Response signal. The match is added before
    /// the call, on the path the portal will use (…/request/SENDER/TOKEN), so the answer can't be missed.
    /// </summary>
    private async Task<(uint Code, Dictionary<string, VariantValue> Results)?> RequestAsync(Func<string, MessageBuffer> build)
    {
        var token = $"fmc{Environment.ProcessId}_{Interlocked.Increment(ref _token)}";
        var sender = (_bus.UniqueName ?? throw new InvalidOperationException("Not connected")).TrimStart(':').Replace('.', '_');
        var path = $"/org/freedesktop/portal/desktop/request/{sender}/{token}";
        var answer = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var match = await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = RequestInterface, Member = "Response", Path = path },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                return (r.ReadUInt32(), r.ReadDictionaryOfStringToVariantValue());
            },
            n =>
            {
                if (n.HasValue)
                    answer.TrySetResult(n.Value);
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);

        await _bus.CallMethodAsync(build(token), static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString()).ConfigureAwait(false);

        // A desktop may ask the user first (KDE, GNOME): give them time to answer.
        var done = await Task.WhenAny(answer.Task, Task.Delay(TimeSpan.FromMinutes(2))).ConfigureAwait(false);
        return done == answer.Task ? answer.Task.Result : null;
    }

    /// <summary>The trigger_description of our shortcut in an a(sa{sv}) list.</summary>
    private static string? TriggerOf(VariantValue list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var item = list.GetItem(i);
            if (item.GetItem(0).GetString() != ShortcutId)
                continue;
            var props = item.GetItem(1);
            for (var j = 0; j < props.Count; j++)
            {
                var entry = props.GetDictionaryEntry(j);
                if (entry.Key.GetString() == "trigger_description" && entry.Value.GetString() is { Length: > 0 } text)
                    return text;
            }
        }

        return null;
    }

    private async Task CloseSessionAsync()
    {
        if (_session is not { } session)
            return;
        _session = null;
        _activated?.Dispose();
        _changed?.Dispose();
        try
        {
            await _bus.CallMethodAsync(CloseMessage(_bus, session)).ConfigureAwait(false);
        }
        catch (DBusExceptionBase)
        {
            // Already gone.
        }
    }

    public void Dispose()
    {
        _activated?.Dispose();
        _changed?.Dispose();
        _bus.Dispose();
    }

    // ------------------------------------------------------------------ messages (no MessageWriter across an await)

    private static MessageBuffer VersionMessage(DBusConnection bus)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, ObjectPath, "org.freedesktop.DBus.Properties", "Get", "ss");
        w.WriteString(Interface);
        w.WriteString("version");
        return w.CreateMessage();
    }

    private static MessageBuffer RegisterMessage(DBusConnection bus, string appId)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, ObjectPath, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}");
        w.WriteString(appId);
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return w.CreateMessage();
    }

    private static MessageBuffer CreateSessionMessage(DBusConnection bus, string token, string sessionToken)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, ObjectPath, Interface, "CreateSession", "a{sv}");
        w.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["handle_token"] = VariantValue.String(token),
            ["session_handle_token"] = VariantValue.String(sessionToken),
        });
        return w.CreateMessage();
    }

    private static MessageBuffer BindMessage(DBusConnection bus, string session, string trigger, string token)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, ObjectPath, Interface, "BindShortcuts", "oa(sa{sv})sa{sv}");
        w.WriteObjectPath(session);
        var array = w.WriteArrayStart(DBusType.Struct);
        w.WriteStructureStart();
        w.WriteString(ShortcutId);
        w.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["description"] = VariantValue.String(Description),
            ["preferred_trigger"] = VariantValue.String(trigger),
        });
        w.WriteArrayEnd(array);
        w.WriteString(string.Empty); // no parent window: the widget is an X11 window the portal can't refer to on Wayland
        w.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
        return w.CreateMessage();
    }

    private static MessageBuffer ConfigureMessage(DBusConnection bus, string session)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, ObjectPath, Interface, "ConfigureShortcuts", "osa{sv}");
        w.WriteObjectPath(session);
        w.WriteString(string.Empty);
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return w.CreateMessage();
    }

    private static MessageBuffer CloseMessage(DBusConnection bus, string session)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(Service, session, "org.freedesktop.portal.Session", "Close", null);
        return w.CreateMessage();
    }
}
