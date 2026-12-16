// A scriptable MPRIS2 player for the integration tests.
//
//   FakeMprisPlayer [name]        registers org.mpris.MediaPlayer2.<name> and <name>.instance<pid>
//
// It prints {"ready":pid} when both names are owned, then a JSON line for every command it receives
// ({"call":"Pause"}). Lines on stdin script it: "quit", "status Paused" (a change made in the player itself).
//
// For demos and screenshots (tests/ui), the defaults can be replaced with environment variables:
// FMC_FAKE_IDENTITY, FMC_FAKE_DESKTOP, FMC_FAKE_TITLE, FMC_FAKE_ARTIST, FMC_FAKE_ART (an image file),
// FMC_FAKE_LENGTH and FMC_FAKE_POSITION (seconds), FMC_FAKE_STATUS (Playing, Paused), FMC_FAKE_CAN_PREVIOUS=1.
using System.Diagnostics;
using Tmds.DBus.Protocol;

var name = args.Length > 0 ? args[0] : "fmcfake";
var player = new FakePlayer(name);
await player.StartAsync();
Console.WriteLine($"{{\"ready\":{Environment.ProcessId}}}");

// Not on this thread: after the await above it is the bus's message-reading thread, and blocking it on
// stdin would stop every method call from being handled.
await Task.Run(() =>
{
    string? line;
    while ((line = Console.ReadLine()) is not null && line != "quit")
    {
        if (line.StartsWith("status ", StringComparison.Ordinal))
            player.SetStatus(line[7..].Trim());
    }
});

player.Dispose();

internal sealed class FakePlayer : IPathMethodHandler, IDisposable
{
    private const string Root = "org.mpris.MediaPlayer2";
    private const string PlayerIface = "org.mpris.MediaPlayer2.Player";
    private readonly string _name;
    private readonly object _gate = new();
    private readonly DBusConnection _bus = new(DBusAddress.Session!);
    private readonly string _art = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fmc-fake-art-{Environment.ProcessId}.png");
    private Process? _pacat;
    private static readonly bool CanAlwaysGoPrevious = Environment.GetEnvironmentVariable("FMC_FAKE_CAN_PREVIOUS") == "1";
    private static readonly long LengthUs = (long)(Seconds("FMC_FAKE_LENGTH") ?? 120) * 1_000_000;
    private string _status = Environment.GetEnvironmentVariable("FMC_FAKE_STATUS") ?? "Playing";
    private int _track = 1;
    private long _positionUs = (long)(Seconds("FMC_FAKE_POSITION") ?? 0) * 1_000_000;
    private DateTime _since = DateTime.UtcNow;
    private volatile bool _stop;

    public FakePlayer(string name) => _name = name;

    private static double? Seconds(string variable) =>
        double.TryParse(Environment.GetEnvironmentVariable(variable), System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : null;

    // Set but empty counts as set (an artist of "" is a track without an artist).
    private static string Env(string variable, string fallback) =>
        Environment.GetEnvironmentVariable(variable) ?? fallback;

    public string Path => "/org/mpris/MediaPlayer2";

    public bool HandlesChildPaths => false;

    public async Task StartAsync()
    {
        if (Environment.GetEnvironmentVariable("FMC_FAKE_ART") is { Length: > 0 } art)
            File.Copy(art, _art, overwrite: true);
        else
            File.WriteAllBytes(_art, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));
        StartAudio();
        await _bus.ConnectAsync();
        _bus.AddMethodHandler(this);
        await _bus.RequestNameAsync($"org.mpris.MediaPlayer2.{_name}", RequestNameOptions.None);
        await _bus.RequestNameAsync($"org.mpris.MediaPlayer2.{_name}.instance{Environment.ProcessId}", RequestNameOptions.None);
    }

    /// <summary>A child process (pacat) plays a tone while Playing, and silence while Paused: the stream stays.</summary>
    private void StartAudio()
    {
        var psi = new ProcessStartInfo("pacat", "--playback --raw --format=s16le --rate=8000 --channels=2 --client-name=FakeMprisPlayer --stream-name=Tone --latency-msec=200")
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        _pacat = Process.Start(psi)!;
        var stdin = _pacat.StandardInput.BaseStream;
        new Thread(() =>
        {
            var tone = new byte[8000 / 10 * 4];
            var silence = new byte[tone.Length];
            for (var i = 0; i < tone.Length / 4; i++)
            {
                var v = (short)(1500 * Math.Sin(2 * Math.PI * 440 * i / 8000));
                BitConverter.TryWriteBytes(tone.AsSpan(i * 4), v);
                BitConverter.TryWriteBytes(tone.AsSpan(i * 4 + 2), v);
            }

            try
            {
                while (!_stop)
                {
                    stdin.Write(_status == "Playing" ? tone : silence);
                    stdin.Flush();
                    Thread.Sleep(95);
                }
            }
            catch (IOException)
            {
            }
        }) { IsBackground = true }.Start();
    }

    public void SetStatus(string status)
    {
        lock (_gate)
        {
            _positionUs = CurrentPosition();
            _since = DateTime.UtcNow;
            _status = status;
        }

        EmitChanged(("PlaybackStatus", status));
    }

    private long CurrentPosition() => _status == "Playing" ? _positionUs + (long)(DateTime.UtcNow - _since).TotalMicroseconds : _positionUs;

    private Dict<string, VariantValue> Metadata()
    {
        var md = new Dict<string, VariantValue>
        {
            { "mpris:trackid", VariantValue.ObjectPath(new ObjectPath($"/org/fmc/track/{_track}")) },
            { "xesam:title", VariantValue.String(_track == 1 ? Env("FMC_FAKE_TITLE", "Track 1") : $"Track {_track}") },
            { "xesam:artist", VariantValue.Array(Env("FMC_FAKE_ARTIST", "FMC Tests") is { Length: > 0 } artist ? new[] { artist } : Array.Empty<string>()) },
            { "mpris:length", VariantValue.Int64(LengthUs) },
            { "mpris:artUrl", VariantValue.String(new Uri(_art).AbsoluteUri) },
        };
        return md;
    }

    private Dictionary<string, VariantValue> Properties(string iface)
    {
        lock (_gate)
        {
            return iface == Root
                ? new Dictionary<string, VariantValue>
                {
                    ["Identity"] = VariantValue.String(Env("FMC_FAKE_IDENTITY", "Fake Player")),
                    ["DesktopEntry"] = VariantValue.String(Env("FMC_FAKE_DESKTOP", "fmc-fake-player")),
                    ["CanQuit"] = VariantValue.Bool(false),
                    ["CanRaise"] = VariantValue.Bool(false),
                    ["HasTrackList"] = VariantValue.Bool(false),
                }
                : new Dictionary<string, VariantValue>
                {
                    ["PlaybackStatus"] = VariantValue.String(_status),
                    ["Metadata"] = Metadata(),
                    ["Position"] = VariantValue.Int64(CurrentPosition()),
                    ["Rate"] = VariantValue.Double(1.0),
                    ["CanPlay"] = VariantValue.Bool(true),
                    ["CanPause"] = VariantValue.Bool(true),
                    ["CanGoNext"] = VariantValue.Bool(_track < 3),
                    ["CanGoPrevious"] = VariantValue.Bool(_track > 1 || CanAlwaysGoPrevious),
                    ["CanSeek"] = VariantValue.Bool(true),
                    ["CanControl"] = VariantValue.Bool(true),
                };
        }
    }

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        try
        {
            return Handle(context);
        }
        catch (Exception ex)
        {
            // Tmds.DBus drops the connection on an exception: say why, and answer with an error instead.
            Console.Error.WriteLine($"FakeMprisPlayer: {context.Request.MemberAsString}: {ex}");
            if (!context.ReplySent && !context.NoReplyExpected)
                context.ReplyError("org.fmc.Error", ex.Message);
            return ValueTask.CompletedTask;
        }
    }

    private ValueTask Handle(MethodContext context)
    {
        var request = context.Request;
        var iface = request.InterfaceAsString;
        var member = request.MemberAsString;
        if (iface == "org.freedesktop.DBus.Properties")
        {
            var reader = request.GetBodyReader();
            var target = reader.ReadString();
            if (member == "GetAll")
            {
                using var w = context.CreateReplyWriter("a{sv}");
                w.WriteDictionary(Properties(target));
                context.Reply(w.CreateMessage());
            }
            else if (member == "Get" && Properties(target).TryGetValue(reader.ReadString(), out var value))
            {
                using var w = context.CreateReplyWriter("v");
                w.WriteVariant(value);
                context.Reply(w.CreateMessage());
            }
            else
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", "No such property");
            }

            return ValueTask.CompletedTask;
        }

        if (iface != PlayerIface)
        {
            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }

        Console.WriteLine($"{{\"call\":\"{member}\"}}");
        switch (member)
        {
            case "PlayPause":
                SetStatus(_status == "Playing" ? "Paused" : "Playing");
                break;
            case "Play":
                SetStatus("Playing");
                break;
            case "Pause":
                SetStatus("Paused");
                break;
            case "Next" or "Previous":
                lock (_gate)
                {
                    _track = Math.Clamp(_track + (member == "Next" ? 1 : -1), 1, 3);
                    _positionUs = 0;
                    _since = DateTime.UtcNow;
                }

                EmitChanged(("Metadata", Metadata()), ("CanGoNext", VariantValue.Bool(_track < 3)), ("CanGoPrevious", VariantValue.Bool(_track > 1 || CanAlwaysGoPrevious)));
                break;
            case "SetPosition":
            {
                var reader = request.GetBodyReader();
                var track = reader.ReadObjectPathAsString();
                var position = reader.ReadInt64();
                if (track == $"/org/fmc/track/{_track}" && position >= 0 && position <= LengthUs)
                    Seeked(position);
                break;
            }

            case "Seek":
                Seeked(Math.Clamp(CurrentPosition() + request.GetBodyReader().ReadInt64(), 0, LengthUs));
                break;
            default:
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
        }

        if (!context.NoReplyExpected)
        {
            using var w = context.CreateReplyWriter(null);
            context.Reply(w.CreateMessage());
        }

        return ValueTask.CompletedTask;
    }

    private void Seeked(long positionUs)
    {
        lock (_gate)
        {
            _positionUs = positionUs;
            _since = DateTime.UtcNow;
        }

        using var w = _bus.GetMessageWriter();
        w.WriteSignalHeader(null, Path, PlayerIface, "Seeked", "x");
        w.WriteInt64(positionUs);
        _bus.TrySendMessage(w.CreateMessage());
    }

    private void EmitChanged(params (string Name, VariantValue Value)[] changes)
    {
        using var w = _bus.GetMessageWriter();
        w.WriteSignalHeader(null, Path, "org.freedesktop.DBus.Properties", "PropertiesChanged", "sa{sv}as");
        w.WriteString(PlayerIface);
        w.WriteDictionary(changes.Select(c => new KeyValuePair<string, VariantValue>(c.Name, c.Value)));
        w.WriteArray(Array.Empty<string>());
        _bus.TrySendMessage(w.CreateMessage());
    }

    public void Dispose()
    {
        _stop = true;
        try
        {
            _pacat?.Kill();
        }
        catch (InvalidOperationException)
        {
        }

        _bus.Dispose();
        File.Delete(_art);
    }
}
