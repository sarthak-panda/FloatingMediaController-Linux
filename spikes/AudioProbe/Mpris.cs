using Tmds.DBus.Protocol;

namespace AudioProbe;

internal sealed record MprisPlayer(
    string BusName, uint? ProcessId, string? Identity, string? DesktopEntry,
    string? Status, string? Title, string? Artist, string? ArtUrl, string? TrackId,
    TimeSpan? Length, TimeSpan? Position, double Rate,
    bool CanPlay, bool CanPause, bool CanGoNext, bool CanGoPrevious, bool CanSeek, bool CanControl);

/// <summary>MPRIS2 over the D-Bus session bus: the Linux counterpart of GSMTC.</summary>
internal sealed class Mpris : IDisposable
{
    public const string Prefix = "org.mpris.MediaPlayer2.";
    private const string ObjectPath = "/org/mpris/MediaPlayer2";
    private const string RootIface = "org.mpris.MediaPlayer2";
    private const string PlayerIface = "org.mpris.MediaPlayer2.Player";

    private readonly DBusConnection _bus;

    private Mpris(DBusConnection bus) => _bus = bus;

    public DBusConnection Bus => _bus;

    public static async Task<Mpris> ConnectAsync()
    {
        var address = DBusAddress.Session ?? throw new InvalidOperationException("No D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set)");
        var bus = new DBusConnection(address);
        await bus.ConnectAsync();
        return new Mpris(bus);
    }

    public async Task<string[]> ListPlayerNamesAsync()
    {
        var names = await _bus.ListServicesAsync();
        return names.Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<bool> HasNameAsync(string name) => (await _bus.ListServicesAsync()).Contains(name);

    public Task<uint> GetProcessIdAsync(string busName)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetConnectionUnixProcessID", "s");
            w.WriteString(busName);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg, static (Message m, object? _) => m.GetBodyReader().ReadUInt32());
    }

    public Task<Dictionary<string, VariantValue>> GetAllAsync(string busName, string path, string iface)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(busName, path, "org.freedesktop.DBus.Properties", "GetAll", "s");
            w.WriteString(iface);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg, static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue());
    }

    public Task<VariantValue> GetAsync(string busName, string path, string iface, string property)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(busName, path, "org.freedesktop.DBus.Properties", "Get", "ss");
            w.WriteString(iface);
            w.WriteString(property);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg, static (Message m, object? _) => m.GetBodyReader().ReadVariantValue());
    }

    public async Task<MprisPlayer> ReadPlayerAsync(string busName)
    {
        uint? pid = null;
        try { pid = await GetProcessIdAsync(busName); } catch (DBusErrorReplyException) { }

        var root = await GetAllAsync(busName, ObjectPath, RootIface);
        var player = await GetAllAsync(busName, ObjectPath, PlayerIface);

        string? Str(Dictionary<string, VariantValue> d, string k) => d.TryGetValue(k, out var v) && v.Type == VariantValueType.String ? v.GetString() : null;
        bool Bool(string k) => player.TryGetValue(k, out var v) && v.Type == VariantValueType.Bool && v.GetBool();

        string? title = null, artist = null, art = null, track = null;
        TimeSpan? length = null;
        if (player.TryGetValue("Metadata", out var md) && md.Type == VariantValueType.Dictionary)
        {
            for (int i = 0; i < md.Count; i++)
            {
                var (key, val) = md.GetDictionaryEntry(i);
                var k = key.GetString();
                var v = val.Type == VariantValueType.Variant ? val.GetVariantValue() : val;
                switch (k)
                {
                    case "xesam:title" when v.Type == VariantValueType.String: title = v.GetString(); break;
                    case "xesam:artist" when v.Type == VariantValueType.Array: artist = string.Join(", ", v.GetArray<string>()); break;
                    case "xesam:artist" when v.Type == VariantValueType.String: artist = v.GetString(); break;
                    case "mpris:artUrl" when v.Type == VariantValueType.String: art = v.GetString(); break;
                    case "mpris:trackid" when v.Type == VariantValueType.ObjectPath: track = v.GetObjectPathAsString(); break;
                    case "mpris:trackid" when v.Type == VariantValueType.String: track = v.GetString(); break;
                    case "mpris:length": length = ToTime(v); break;
                }
            }
        }

        TimeSpan? position = null;
        try { position = ToTime(await GetAsync(busName, ObjectPath, PlayerIface, "Position")); } catch (DBusErrorReplyException) { }

        double rate = player.TryGetValue("Rate", out var r) && r.Type == VariantValueType.Double ? r.GetDouble() : 1.0;

        return new MprisPlayer(busName, pid, Str(root, "Identity"), Str(root, "DesktopEntry"),
            Str(player, "PlaybackStatus"), title, artist, art, track, length, position, rate,
            Bool("CanPlay"), Bool("CanPause"), Bool("CanGoNext"), Bool("CanGoPrevious"), Bool("CanSeek"), Bool("CanControl"));
    }

    private static TimeSpan? ToTime(VariantValue v) => v.Type switch
    {
        VariantValueType.Int64 => TimeSpan.FromMicroseconds(v.GetInt64()),
        VariantValueType.UInt64 => TimeSpan.FromMicroseconds(v.GetUInt64()),
        VariantValueType.Int32 => TimeSpan.FromMicroseconds(v.GetInt32()),
        _ => null,
    };

    /// <summary>PlayPause, Play, Pause, Next, Previous, Stop.</summary>
    public Task CallAsync(string busName, string member)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(busName, ObjectPath, PlayerIface, member);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg);
    }

    /// <summary>Absolute seek; needs the current track id, as MPRIS ignores stale ids on purpose.</summary>
    public Task SetPositionAsync(string busName, string trackId, TimeSpan position)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(busName, ObjectPath, PlayerIface, "SetPosition", "ox");
            w.WriteObjectPath(trackId);
            w.WriteInt64((long)position.TotalMicroseconds);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg);
    }

    public Task SeekAsync(string busName, TimeSpan offset)
    {
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(busName, ObjectPath, PlayerIface, "Seek", "x");
            w.WriteInt64((long)offset.TotalMicroseconds);
            msg = w.CreateMessage();
        }
        return _bus.CallMethodAsync(msg);
    }

    /// <summary>Watches every MPRIS player's PropertiesChanged and Seeked signals, and players coming and going.</summary>
    public async Task WatchAsync(Action<string> log)
    {
        await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.DBus.Properties", Member = "PropertiesChanged", Path = ObjectPath },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var iface = r.ReadString();
                var changed = r.ReadDictionaryOfStringToVariantValue();
                return $"{m.SenderAsString} {iface} changed: {string.Join(", ", changed.Keys)}";
            },
            (Exception? e, string text, object? _, object? _) => log(e?.Message ?? text),
            null, null, emitOnCapturedContext: false, ObserverFlags.None);

        await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = PlayerIface, Member = "Seeked", Path = ObjectPath },
            static (Message m, object? _) => $"{m.SenderAsString} Seeked to {TimeSpan.FromMicroseconds(m.GetBodyReader().ReadInt64())}",
            (Exception? e, string text, object? _, object? _) => log(e?.Message ?? text),
            null, null, emitOnCapturedContext: false, ObserverFlags.None);

        await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0Namespace = "org.mpris.MediaPlayer2" },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var name = r.ReadString();
                var oldOwner = r.ReadString();
                var newOwner = r.ReadString();
                return $"{name} {(newOwner.Length == 0 ? "left" : oldOwner.Length == 0 ? "appeared" : "changed owner")}";
            },
            (Exception? e, string text, object? _, object? _) => log(e?.Message ?? text),
            null, null, emitOnCapturedContext: false, ObserverFlags.None);
    }

    public void Dispose() => _bus.Dispose();
}
