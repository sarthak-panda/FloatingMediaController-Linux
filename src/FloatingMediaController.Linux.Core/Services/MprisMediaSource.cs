using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using Tmds.DBus.Protocol;

namespace FloatingMediaController.Services;

/// <summary>
/// An MPRIS player: the shared <see cref="MediaSessionSnapshot"/> the view model shows, plus what Linux needs
/// to match it with its audio streams and to name it.
/// </summary>
/// <param name="BusName">The preferred well-known name, e.g. "org.mpris.MediaPlayer2.vlc".</param>
/// <param name="ProcessId">The bus connection's owner. For Flatpak apps this is the sandbox's D-Bus proxy.</param>
/// <param name="ProcessName">The owner's catalog name ("chrome", "vlc"), or null when it is only a D-Bus proxy.</param>
/// <param name="Identity">The player's own display name ("VLC media player", "Spotify").</param>
/// <param name="DesktopEntry">Its .desktop id without the extension ("vlc", "com.spotify.Client").</param>
public sealed record MprisPlayer(
    MediaSessionSnapshot Session,
    string BusName,
    string UniqueName,
    uint ProcessId,
    string? ProcessName,
    string? SandboxAppId,
    string? ExePath,
    string? Identity,
    string? DesktopEntry,
    string? ArtUrl);

/// <summary>
/// The media players on the session bus (MPRIS2), the Linux counterpart of the Windows MediaSessionService:
/// same events and commands. Event-driven: PropertiesChanged, Seeked and NameOwnerChanged.
/// </summary>
public sealed class MprisMediaSource : IDisposable
{
    internal const string Prefix = "org.mpris.MediaPlayer2.";
    private const string ObjectPath = "/org/mpris/MediaPlayer2";
    private const string RootInterface = "org.mpris.MediaPlayer2";
    private const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private readonly IProcessTree _processes;
    private readonly object _gate = new();
    private readonly Dictionary<string, Tracker> _byOwner = new(StringComparer.Ordinal); // unique name → player
    private DBusConnection? _bus;
    private string? _address;
    private int _notifyQueued;
    private int _generation;
    private volatile IReadOnlyList<MprisPlayer> _players = Array.Empty<MprisPlayer>();
    private volatile bool _disposed;

    public MprisMediaSource()
        : this(null)
    {
    }

    internal MprisMediaSource(IProcessTree? processes) => _processes = processes ?? ProcFs.Instance;

    /// <summary>Raised (coalesced, on a background thread) whenever any player changes.</summary>
    public event Action<IReadOnlyList<MediaSessionSnapshot>>? SessionsUpdated;

    /// <summary>The same moments as <see cref="SessionsUpdated"/>, with the Linux details of each player.</summary>
    public event Action<IReadOnlyList<MprisPlayer>>? PlayersUpdated;

    public IReadOnlyList<MprisPlayer> Players => _players;

    /// <summary>True once connected to the session bus.</summary>
    public bool IsAvailable => _bus is not null;

    /// <param name="address">A D-Bus address; null for the session bus ($DBUS_SESSION_BUS_ADDRESS).</param>
    public async Task InitializeAsync(string? address = null)
    {
        _address = address ?? DBusAddress.Session;
        if (_address is null)
        {
            Log.Info("No D-Bus session bus: no MPRIS players.");
            return;
        }

        var bus = new DBusConnection(_address);
        try
        {
            await bus.ConnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Connecting to the D-Bus session bus");
            bus.Dispose();
            return;
        }

        _bus = bus;
        try
        {
            await WatchAsync(bus).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            // Still list the players; changes then show only after a Refresh.
            Log.Error(ex, "Subscribing to MPRIS signals");
        }

        await ListAsync(bus).ConfigureAwait(false);
        await LeaveBusThread();
    }

    /// <summary>Forgets every player and lists them again.</summary>
    public async Task RefreshAsync()
    {
        if (_bus is not { } bus)
            return;
        lock (_gate)
        {
            _generation++;
            _byOwner.Clear();
        }

        await ListAsync(bus).ConfigureAwait(false);
        await LeaveBusThread();
    }

    public Task TogglePlayPauseAsync(string key) => CallAsync(key, "PlayPause");

    /// <summary>Pauses (for Pause all); players that cannot pause are left alone.</summary>
    public Task PauseAsync(string key) => Find(key) is { CanPause: true } ? CallAsync(key, "Pause") : Task.CompletedTask;

    public Task SkipAsync(string key, bool next) =>
        Find(key) is { } t && (next ? t.CanGoNext : t.CanGoPrevious) ? CallAsync(key, next ? "Next" : "Previous") : Task.CompletedTask;

    public async Task SeekAsync(string key, TimeSpan position)
    {
        if (_bus is not { } bus || Find(key) is not { CanSeek: true } t)
            return;

        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;

        try
        {
            if (t.TrackId is { } track && track != "/org/mpris/MediaPlayer2/TrackList/NoTrack")
            {
                await bus.CallMethodAsync(SetPositionMessage(bus, t.UniqueName, track, position)).ConfigureAwait(false);
            }
            else
            {
                // No track id: a relative seek from where the player is now.
                var now = await ReadPositionAsync(bus, t.UniqueName).ConfigureAwait(false) ?? t.Position;
                await bus.CallMethodAsync(SeekMessage(bus, t.UniqueName, position - now)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            Log.Info($"Seek on {t.BusName} failed: {ex.Message}");
        }

        await UpdatePositionAsync(t).ConfigureAwait(false);
        await LeaveBusThread();
    }

    /// <summary>
    /// Reads the position of every playing player again. MPRIS does not signal position (only jumps, via
    /// Seeked); the view model extrapolates, and calls this now and then to correct drift.
    /// </summary>
    public async Task RefreshPositionsAsync()
    {
        List<Tracker> playing;
        lock (_gate)
            playing = _byOwner.Values.Where(t => t.Status == "Playing").ToList();
        foreach (var t in playing)
            await UpdatePositionAsync(t).ConfigureAwait(false);
        await LeaveBusThread();
    }

    /// <summary>
    /// Tmds.DBus completes awaits on its message-reading thread. A caller that blocks after awaiting us would
    /// stop the bus, so public methods finish on the thread pool instead.
    /// </summary>
    private static async Task LeaveBusThread() => await Task.Yield();

    public void Dispose()
    {
        _disposed = true;
        _bus?.Dispose();
        _bus = null;
    }

    // ------------------------------------------------------------------ discovery

    private async Task WatchAsync(DBusConnection bus)
    {
        await bus.AddMatchAsync(
            // No Arg0Namespace filter: Tmds.DBus.Protocol 0.94 (the version Avalonia 12 uses) writes it as
            // "arg0Namespace", which dbus-daemon rejects. Name changes are rare; OnNameOwnerChanged filters.
            new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged" },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                return (Name: r.ReadString(), Old: r.ReadString(), New: r.ReadString());
            },
            n =>
            {
                if (n.HasValue)
                    OnNameOwnerChanged(n.Value.Name, n.Value.Old, n.Value.New);
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);

        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = PropertiesInterface, Member = "PropertiesChanged", Path = ObjectPath },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var iface = r.ReadString();
                var changed = r.ReadDictionaryOfStringToVariantValue();
                var invalidated = r.ReadArrayOfString();
                return (Sender: m.SenderAsString ?? string.Empty, Interface: iface, Changed: changed, Invalidated: invalidated);
            },
            n =>
            {
                if (n.HasValue)
                    OnPropertiesChanged(n.Value.Sender, n.Value.Interface, n.Value.Changed, n.Value.Invalidated);
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);

        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = PlayerInterface, Member = "Seeked", Path = ObjectPath },
            static (Message m, object? _) => (Sender: m.SenderAsString ?? string.Empty, Position: m.GetBodyReader().ReadInt64()),
            n =>
            {
                if (n.HasValue)
                    OnSeeked(n.Value.Sender, TimeSpan.FromMicroseconds(Math.Max(0, n.Value.Position)));
            },
            emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false);
    }

    private async Task ListAsync(DBusConnection bus)
    {
        int generation;
        lock (_gate)
            generation = _generation;

        string[] names;
        try
        {
            names = await bus.ListServicesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            Log.Error(ex, "ListNames");
            return;
        }

        foreach (var name in names.Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            try
            {
                var owner = await bus.CallMethodAsync(NameOwnerMessage(bus, name), static (Message m, object? _) => m.GetBodyReader().ReadString()).ConfigureAwait(false);
                AddName(name, owner, generation);
            }
            catch (DBusExceptionBase)
            {
                // Left in the meantime.
            }
        }

        QueueNotify();
    }

    private void OnNameOwnerChanged(string name, string oldOwner, string newOwner)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
            return;

        if (oldOwner.Length > 0)
        {
            lock (_gate)
            {
                if (_byOwner.TryGetValue(oldOwner, out var t))
                {
                    t.Names.Remove(name);
                    if (t.Names.Count == 0)
                        _byOwner.Remove(oldOwner);
                }
            }

            QueueNotify();
        }

        if (newOwner.Length > 0)
        {
            int generation;
            lock (_gate)
                generation = _generation;
            AddName(name, newOwner, generation);
        }
    }

    /// <summary>
    /// One player per bus connection: VLC, for one, registers both "vlc" and "vlc.instance&lt;pid&gt;".
    /// </summary>
    private void AddName(string name, string owner, int generation)
    {
        Tracker? created = null;
        lock (_gate)
        {
            if (generation != _generation)
                return;
            if (_byOwner.TryGetValue(owner, out var existing))
            {
                existing.Names.Add(name);
            }
            else
            {
                created = new Tracker(owner);
                created.Names.Add(name);
                _byOwner[owner] = created;
            }
        }

        if (created is not null)
            _ = LoadAsync(created);
        else
            QueueNotify();
    }

    private async Task LoadAsync(Tracker t)
    {
        if (_bus is not { } bus)
            return;

        try
        {
            var pid = await bus.CallMethodAsync(ProcessIdMessage(bus, t.UniqueName), static (Message m, object? _) => m.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
            var facts = _processes.Get(pid);
            Dictionary<string, VariantValue>? root = null;
            try
            {
                root = await bus.CallMethodAsync(GetAllMessage(bus, t.UniqueName, RootInterface), static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue()).ConfigureAwait(false);
            }
            catch (DBusExceptionBase)
            {
                // Optional for our purposes.
            }

            var player = await bus.CallMethodAsync(GetAllMessage(bus, t.UniqueName, PlayerInterface), static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue()).ConfigureAwait(false);
            var position = await ReadPositionAsync(bus, t.UniqueName).ConfigureAwait(false);

            lock (_gate)
            {
                t.ProcessId = pid;
                t.Facts = facts;
                if (root is not null)
                {
                    t.Identity = Str(root, "Identity");
                    t.DesktopEntry = Str(root, "DesktopEntry");
                }

                Apply(t, player);
                if (position is { } p)
                    t.SetPosition(p);
                t.Loaded = true;
            }

            LoadArtwork(t);
            QueueNotify();
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            // Gone already, or a broken player: leave it out.
            Log.Info($"MPRIS player {t.UniqueName} could not be read: {ex.Message}");
            lock (_gate)
            {
                if (_byOwner.TryGetValue(t.UniqueName, out var same) && same == t)
                    _byOwner.Remove(t.UniqueName);
            }

            QueueNotify();
        }
    }

    // ------------------------------------------------------------------ changes

    private void OnPropertiesChanged(string sender, string iface, Dictionary<string, VariantValue> changed, string[] invalidated)
    {
        Tracker? t;
        bool repositioned, refetch, artChanged;
        lock (_gate)
        {
            if (!_byOwner.TryGetValue(sender, out t) || !t.Loaded)
                return;

            if (iface == RootInterface)
            {
                if (Str(changed, "Identity") is { } identity)
                    t.Identity = identity;
                if (Str(changed, "DesktopEntry") is { } entry)
                    t.DesktopEntry = entry;
                refetch = false;
                repositioned = false;
                artChanged = false;
            }
            else if (iface == PlayerInterface)
            {
                var art = t.ArtUrl;
                Apply(t, changed);
                artChanged = t.ArtUrl != art;
                // Players report a new track or a play/pause, not the position that goes with it.
                repositioned = changed.ContainsKey("PlaybackStatus") || changed.ContainsKey("Metadata") || changed.ContainsKey("Rate");
                refetch = invalidated.Length > 0;
            }
            else
            {
                return;
            }
        }

        if (artChanged)
            LoadArtwork(t);
        if (refetch)
            _ = RefetchAsync(t);
        else if (repositioned)
            _ = UpdatePositionAsync(t);
        QueueNotify();
    }

    private void OnSeeked(string sender, TimeSpan position)
    {
        lock (_gate)
        {
            if (!_byOwner.TryGetValue(sender, out var t))
                return;
            t.SetPosition(position);
        }

        QueueNotify();
    }

    private async Task RefetchAsync(Tracker t)
    {
        if (_bus is not { } bus)
            return;
        try
        {
            var player = await bus.CallMethodAsync(GetAllMessage(bus, t.UniqueName, PlayerInterface), static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue()).ConfigureAwait(false);
            var art = t.ArtUrl;
            lock (_gate)
                Apply(t, player);
            if (t.ArtUrl != art)
                LoadArtwork(t);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            return;
        }

        await UpdatePositionAsync(t).ConfigureAwait(false);
    }

    private async Task UpdatePositionAsync(Tracker t)
    {
        if (_bus is not { } bus)
            return;
        var position = await ReadPositionAsync(bus, t.UniqueName).ConfigureAwait(false);
        if (position is null)
            return;
        lock (_gate)
            t.SetPosition(position.Value);
        QueueNotify();
    }

    private void LoadArtwork(Tracker t)
    {
        string? url;
        lock (_gate)
        {
            url = t.ArtUrl;
            if (url is null)
            {
                t.Thumbnail = null;
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            var bytes = await Artwork.LoadAsync(url).ConfigureAwait(false);
            lock (_gate)
            {
                if (t.ArtUrl != url)
                    return; // the track changed meanwhile
                t.Thumbnail = bytes;
            }

            QueueNotify();
        });
    }

    private static void Apply(Tracker t, Dictionary<string, VariantValue> p)
    {
        if (Str(p, "PlaybackStatus") is { } status)
            t.Status = status;
        if (Bool(p, "CanPlay") is { } canPlay)
            t.CanPlay = canPlay;
        if (Bool(p, "CanPause") is { } canPause)
            t.CanPause = canPause;
        if (Bool(p, "CanGoNext") is { } next)
            t.CanGoNext = next;
        if (Bool(p, "CanGoPrevious") is { } previous)
            t.CanGoPrevious = previous;
        if (Bool(p, "CanSeek") is { } seek)
            t.CanSeek = seek;
        if (Bool(p, "CanControl") is { } control)
            t.CanControl = control;
        if (p.TryGetValue("Rate", out var rate) && Unwrap(rate) is { Type: VariantValueType.Double } r)
            t.Rate = r.GetDouble();
        if (p.TryGetValue("Metadata", out var metadata))
            ApplyMetadata(t, Unwrap(metadata));
    }

    private static void ApplyMetadata(Tracker t, VariantValue md)
    {
        string? title = null, artist = null, album = null, art = null, track = null, url = null;
        TimeSpan length = TimeSpan.Zero;
        if (md.Type == VariantValueType.Dictionary)
        {
            for (var i = 0; i < md.Count; i++)
            {
                var (k, raw) = md.GetDictionaryEntry(i);
                var v = Unwrap(raw);
                switch (k.GetString())
                {
                    case "xesam:title" when v.Type == VariantValueType.String:
                        title = v.GetString();
                        break;
                    case "xesam:artist" or "xesam:albumArtist" when artist is null && v.Type == VariantValueType.Array && v.ItemType == VariantValueType.String:
                        artist = string.Join(", ", v.GetArray<string>().Where(a => a.Length > 0));
                        break;
                    case "xesam:artist" or "xesam:albumArtist" when artist is null && v.Type == VariantValueType.String:
                        artist = v.GetString();
                        break;
                    case "xesam:album" when v.Type == VariantValueType.String:
                        album = v.GetString();
                        break;
                    case "xesam:url" when v.Type == VariantValueType.String:
                        url = v.GetString();
                        break;
                    case "mpris:artUrl" when v.Type == VariantValueType.String:
                        art = v.GetString();
                        break;
                    case "mpris:trackid" when v.Type == VariantValueType.ObjectPath:
                        track = v.GetObjectPathAsString();
                        break;
                    case "mpris:trackid" when v.Type == VariantValueType.String:
                        track = v.GetString(); // some players send a string; SetPosition still wants it as a path
                        break;
                    case "mpris:length":
                        length = Time(v) ?? TimeSpan.Zero;
                        break;
                }
            }
        }

        // Untitled files: the file name, as the Windows widget shows for players without a title.
        if (string.IsNullOrWhiteSpace(title) && url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u))
            title = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(u.Segments.LastOrDefault() ?? string.Empty));

        t.Title = title ?? string.Empty;
        t.Artist = string.IsNullOrWhiteSpace(artist) ? album ?? string.Empty : artist;
        t.ArtUrl = string.IsNullOrWhiteSpace(art) ? null : art;
        t.TrackId = track is not null && track.StartsWith('/') ? track : null;
        t.Length = length;
    }

    // ------------------------------------------------------------------ snapshots

    private void QueueNotify()
    {
        if (Interlocked.Exchange(ref _notifyQueued, 1) == 0)
        {
            // Coalesce bursts (a track change sends several signals) into one update.
            _ = Task.Delay(40).ContinueWith(_ => Notify(), TaskScheduler.Default);
        }
    }

    private void Notify()
    {
        Volatile.Write(ref _notifyQueued, 0);
        if (_disposed)
            return;

        List<MprisPlayer> players;
        lock (_gate)
            players = _byOwner.Values.Where(t => t.Loaded).Select(t => t.ToPlayer()).OrderBy(p => p.Session.Key, StringComparer.Ordinal).ToList();

        _players = players;
        try
        {
            PlayersUpdated?.Invoke(players);
            SessionsUpdated?.Invoke(players.Select(p => p.Session).ToList());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "MPRIS event handler");
        }
    }

    private Tracker? Find(string key)
    {
        lock (_gate)
            return _byOwner.Values.FirstOrDefault(t => t.Key == key);
    }

    private async Task CallAsync(string key, string member)
    {
        if (_bus is not { } bus || Find(key) is not { } t)
            return;
        try
        {
            await bus.CallMethodAsync(PlayerCallMessage(bus, t.UniqueName, member)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            Log.Info($"{member} on {t.BusName} failed: {ex.Message}");
        }

        await LeaveBusThread();
    }

    private sealed class Tracker(string uniqueName)
    {
        public string UniqueName { get; } = uniqueName;

        public SortedSet<string> Names { get; } = new(StringComparer.Ordinal);

        public bool Loaded { get; set; }

        public uint ProcessId { get; set; }

        public ProcessFacts? Facts { get; set; }

        public string? Identity { get; set; }

        public string? DesktopEntry { get; set; }

        public string Status { get; set; } = "Stopped";

        public string Title { get; set; } = string.Empty;

        public string Artist { get; set; } = string.Empty;

        public string? ArtUrl { get; set; }

        public byte[]? Thumbnail { get; set; }

        public string? TrackId { get; set; }

        public TimeSpan Length { get; set; }

        public TimeSpan Position { get; private set; }

        public DateTimeOffset PositionAt { get; private set; } = DateTimeOffset.UtcNow;

        public double Rate { get; set; } = 1.0;

        public bool CanPlay { get; set; }

        public bool CanPause { get; set; }

        public bool CanGoNext { get; set; }

        public bool CanGoPrevious { get; set; }

        public bool CanSeek { get; set; }

        public bool CanControl { get; set; } = true;

        /// <summary>"org.mpris.MediaPlayer2.vlc" rather than "….vlc.instance1234": stable, and the plain name.</summary>
        public string BusName => Names.OrderBy(n => n.Contains(".instance", StringComparison.Ordinal)).ThenBy(n => n.Length).ThenBy(n => n, StringComparer.Ordinal).FirstOrDefault() ?? UniqueName;

        public string Key => "mpris:" + BusName[Prefix.Length..];

        public void SetPosition(TimeSpan position)
        {
            Position = position;
            PositionAt = DateTimeOffset.UtcNow;
        }

        public MprisPlayer ToPlayer()
        {
            // The owner may be xdg-dbus-proxy, for a Flatpak app: it says nothing about the app itself.
            var proxy = Facts?.Exe is { } exe && exe.EndsWith("/xdg-dbus-proxy", StringComparison.Ordinal);
            var processName = Facts is null || proxy ? null : LinuxNames.Normalize(Facts.Exe, Facts.Comm);
            var suffix = BusName[Prefix.Length..];
            var instance = suffix.IndexOf(".instance", StringComparison.Ordinal);
            var appId = processName ?? LinuxNames.Normalize(instance > 0 ? suffix[..instance] : suffix);

            var playing = Status == "Playing";
            var timeline = Length > TimeSpan.Zero
                ? new MediaTimeline(Clamp(Position, Length), Length, PositionAt, CanSeek && CanControl)
                : null;
            var session = new MediaSessionSnapshot(
                Key, appId, Title, Artist, playing,
                CanPlayPause: CanControl && (playing ? CanPause : CanPlay || CanPause),
                Thumbnail,
                CanSkipPrevious: CanControl && CanGoPrevious,
                CanSkipNext: CanControl && CanGoNext,
                Timeline: timeline);
            return new MprisPlayer(session, BusName, UniqueName, ProcessId, processName, Facts?.SandboxAppId, proxy ? null : Facts?.Exe,
                Identity, DesktopEntry, ArtUrl);
        }

        private static TimeSpan Clamp(TimeSpan position, TimeSpan length) => position > length ? length : position;
    }

    // ------------------------------------------------------------------ D-Bus messages

    private static async Task<TimeSpan?> ReadPositionAsync(DBusConnection bus, string destination)
    {
        try
        {
            return Time(await bus.CallMethodAsync(GetMessage(bus, destination, PlayerInterface, "Position"), static (Message m, object? _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            return null; // optional in MPRIS
        }
    }

    private static MessageBuffer NameOwnerMessage(DBusConnection bus, string name)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s");
        w.WriteString(name);
        return w.CreateMessage();
    }

    private static MessageBuffer ProcessIdMessage(DBusConnection bus, string name)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetConnectionUnixProcessID", "s");
        w.WriteString(name);
        return w.CreateMessage();
    }

    private static MessageBuffer GetAllMessage(DBusConnection bus, string destination, string iface)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination, ObjectPath, PropertiesInterface, "GetAll", "s");
        w.WriteString(iface);
        return w.CreateMessage();
    }

    private static MessageBuffer GetMessage(DBusConnection bus, string destination, string iface, string property)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination, ObjectPath, PropertiesInterface, "Get", "ss");
        w.WriteString(iface);
        w.WriteString(property);
        return w.CreateMessage();
    }

    private static MessageBuffer PlayerCallMessage(DBusConnection bus, string destination, string member)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination, ObjectPath, PlayerInterface, member);
        return w.CreateMessage();
    }

    private static MessageBuffer SetPositionMessage(DBusConnection bus, string destination, string trackId, TimeSpan position)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination, ObjectPath, PlayerInterface, "SetPosition", "ox");
        w.WriteObjectPath(trackId);
        w.WriteInt64((long)position.TotalMicroseconds);
        return w.CreateMessage();
    }

    private static MessageBuffer SeekMessage(DBusConnection bus, string destination, TimeSpan offset)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination, ObjectPath, PlayerInterface, "Seek", "x");
        w.WriteInt64((long)offset.TotalMicroseconds);
        return w.CreateMessage();
    }

    private static VariantValue Unwrap(VariantValue v) => v.Type == VariantValueType.Variant ? v.GetVariantValue() : v;

    private static string? Str(Dictionary<string, VariantValue> d, string key) =>
        d.TryGetValue(key, out var v) && Unwrap(v) is { Type: VariantValueType.String } s ? s.GetString() : null;

    private static bool? Bool(Dictionary<string, VariantValue> d, string key) =>
        d.TryGetValue(key, out var v) && Unwrap(v) is { Type: VariantValueType.Bool } b ? b.GetBool() : null;

    private static TimeSpan? Time(VariantValue v)
    {
        v = Unwrap(v);
        return v.Type switch
        {
            VariantValueType.Int64 => TimeSpan.FromMicroseconds(Math.Max(0, v.GetInt64())),
            VariantValueType.UInt64 => TimeSpan.FromMicroseconds(Math.Min(v.GetUInt64(), (ulong)long.MaxValue)),
            VariantValueType.Int32 => TimeSpan.FromMicroseconds(Math.Max(0, v.GetInt32())),
            VariantValueType.UInt32 => TimeSpan.FromMicroseconds(v.GetUInt32()),
            VariantValueType.Double => TimeSpan.FromMicroseconds(Math.Max(0, v.GetDouble())), // some players do
            _ => null,
        };
    }
}
