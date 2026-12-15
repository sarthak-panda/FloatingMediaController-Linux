using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Interop;
using FloatingMediaController.Platform;

namespace FloatingMediaController.Services;

/// <summary>
/// One app's audio stream (a PulseAudio "sink input"), the Linux counterpart of a Windows audio session.
/// The first eight fields match the Windows app's AudioSessionSnapshot, so its view model ports unchanged.
/// </summary>
/// <param name="ProcessName">The catalog name (<see cref="LinuxNames.Normalize"/>): "firefox", "chrome", "vlc".</param>
/// <param name="SandboxAppId">Flatpak app id or "snap.&lt;name&gt;", when sandboxed.</param>
/// <param name="ProcessVerified">False when the stream's PID could not be trusted (PulseAudio without PipeWire,
/// sandboxed client): the PID then only identifies the stream, and matching does not walk its process tree.</param>
public sealed record AudioSessionSnapshot(
    string Id,
    uint ProcessId,
    string ProcessName,
    string? SandboxAppId,
    string? ExePath,
    float Volume,
    bool IsMuted,
    bool IsActive,
    string? AppName = null,
    string? IconName = null,
    string? MediaRole = null,
    string? DeviceId = null,
    bool ProcessVerified = true)
{
    /// <summary>Call and meeting audio: PipeWire and PulseAudio tag it with media.role "phone".</summary>
    public bool IsCall => string.Equals(MediaRole, "phone", StringComparison.OrdinalIgnoreCase);
}

public enum MixerStatus
{
    /// <summary>Connecting for the first time.</summary>
    Starting,

    /// <summary>Connected to PulseAudio or PipeWire (pipewire-pulse).</summary>
    Ready,

    /// <summary>No sound server answers; retrying in the background.</summary>
    NoServer,

    /// <summary>libpulse.so.0 is not installed: no per-app volume, everything else works.</summary>
    NoLibrary,
}

/// <summary>
/// Per-app volume, output devices and the master volume through libpulse, the Linux counterpart of the
/// Windows AudioMixerService (same events and commands). Works with PulseAudio and with PipeWire.
/// <para>
/// Threading: every libpulse call is made from one worker thread, which waits for each operation on the
/// threaded main loop. libpulse's own thread only records events and posts work to the worker. Events are
/// raised on the worker thread. Nothing polls: changes arrive through pa_context_subscribe.
/// </para>
/// </summary>
public sealed unsafe class PulseAudioMixer : IDisposable
{
    private const uint InvalidIndex = uint.MaxValue;
    private static readonly int[] RetrySeconds = { 1, 2, 4, 8, 15, 30 };

    private readonly string? _server;
    private readonly IProcessTree _processes;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private GCHandle _self;

    // Worker thread only.
    private IntPtr _loop;
    private IntPtr _context;
    private int _retry;
    private Timer? _retryTimer;
    private readonly Dictionary<uint, StreamEntry> _streams = new();
    private readonly Dictionary<uint, (float? Level, bool? Muted)> _wanted = new(); // per process, set from the widget
    private Dictionary<uint, SinkEntry> _sinks = new();
    private string? _defaultSink;
    private SystemOutput? _lastOutput;
    private OutputDevices? _lastDevices;
    private bool _everNotified;

    // Filled by libpulse callbacks while the worker waits for the operation.
    private List<StreamEntry>? _pendingStreams;
    private List<SinkEntry>? _pendingSinks;
    private string? _pendingDefault;
    private int _lastSuccess;

    private int _reloadQueued;
    private volatile IReadOnlyList<AudioSessionSnapshot> _snapshot = Array.Empty<AudioSessionSnapshot>();
    private volatile MixerStatus _status = MixerStatus.Starting;
    private volatile bool _disposed;

    /// <param name="server">A server address ("unix:/run/user/1000/pulse/native"); null for the default.</param>
    public PulseAudioMixer(string? server = null)
        : this(server, null)
    {
    }

    internal PulseAudioMixer(string? server, IProcessTree? processes)
    {
        _server = server;
        _processes = processes ?? ProcFs.Instance;
        _thread = new Thread(RunWorker) { IsBackground = true, Name = "FMC.Pulse" };
    }

    /// <summary>Raised on the audio worker thread with every stream, after any change.</summary>
    public event Action<IReadOnlyList<AudioSessionSnapshot>>? AudioUpdated;

    /// <summary>Raised when the default output's mute or volume changes (null: no output, or no sound server).</summary>
    public event Action<SystemOutput?>? OutputChanged;

    /// <summary>Raised when an output device comes or goes, or another becomes the default.</summary>
    public event Action<OutputDevices>? DevicesChanged;

    /// <summary>Raised when the connection to the sound server changes.</summary>
    public event Action<MixerStatus>? StatusChanged;

    public MixerStatus Status => _status;

    /// <summary>The streams as last reported.</summary>
    public IReadOnlyList<AudioSessionSnapshot> Snapshot => _snapshot;

    public void Start()
    {
        _self = GCHandle.Alloc(this);
        _thread.Start();
        Post(Connect);
    }

    /// <summary>Lists everything again (and reconnects at once if the server was gone). Levels set from the widget are kept.</summary>
    public void Refresh() => Post(() =>
    {
        if (_context == IntPtr.Zero && _status != MixerStatus.NoLibrary)
        {
            _retry = 0;
            Connect();
        }
        else
        {
            Reload();
        }
    });

    /// <summary>The default output's volume: what the keyboard's volume keys change.</summary>
    public void SetOutputVolume(float level) => Post(() =>
    {
        if (DefaultSink() is { } sink)
            SetSinkLevel(sink, level);
    });

    public void SetOutputMute(bool muted) => Post(() =>
    {
        if (DefaultSink() is { } sink)
            Run(() => Pa.pa_context_set_sink_mute_by_name(_context, sink.Name, muted ? 1 : 0, &OnSuccess, Handle));
    });

    /// <summary>Makes the default output audible again: unmutes it and, if its volume is 0, raises it to a quiet level.</summary>
    public void RestoreOutput(float levelIfZero) => Post(() =>
    {
        if (DefaultSink() is not { } sink)
            return;
        if (new SystemOutput(false, Pa.ToLevel(Pa.Max(sink.Volume))).IsVolumeZero)
            SetSinkLevel(sink, levelIfZero);
        Run(() => Pa.pa_context_set_sink_mute_by_name(_context, sink.Name, 0, &OnSuccess, Handle));
    });

    /// <summary>Makes <paramref name="deviceId"/> (a sink name) the default output.</summary>
    public void SetDefaultOutput(string deviceId) => Post(() =>
        Run(() => Pa.pa_context_set_default_sink(_context, deviceId, &OnSuccess, Handle)));

    /// <summary>Sets every stream of these processes to <paramref name="level"/> (0–1), keeping each one's balance.</summary>
    public void SetVolume(IReadOnlyCollection<uint> processIds, float level)
    {
        if (processIds.Count == 0)
            return;

        level = Math.Clamp(level, 0f, 1f);
        Post(() =>
        {
            foreach (var pid in processIds)
                _wanted[pid] = (level, _wanted.TryGetValue(pid, out var w) ? w.Muted : null);
            foreach (var stream in _streams.Values.Where(s => processIds.Contains(s.ProcessId)).ToList())
                SetStreamLevel(stream, level);
        });
    }

    public void SetMute(IReadOnlyCollection<uint> processIds, bool muted)
    {
        if (processIds.Count == 0)
            return;

        Post(() =>
        {
            foreach (var pid in processIds)
                _wanted[pid] = (_wanted.TryGetValue(pid, out var w) ? w.Level : null, muted);
            foreach (var stream in _streams.Values.Where(s => processIds.Contains(s.ProcessId)).ToList())
                SetStreamMute(stream.Index, muted);
        });
    }

    /// <summary>The output device the processes' first stream plays on (a sink name), if any.</summary>
    public string? GetAppDevice(IReadOnlyCollection<uint> processIds) =>
        _snapshot.FirstOrDefault(s => processIds.Contains(s.ProcessId))?.DeviceId;

    /// <summary>
    /// Moves every stream of these processes to <paramref name="deviceId"/>. PipeWire (WirePlumber) and
    /// PulseAudio (module-stream-restore) remember the choice for the app, as Windows does.
    /// </summary>
    public Task<bool> SetAppDevice(IReadOnlyCollection<uint> processIds, string deviceId)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
            {
                var ok = false;
                foreach (var stream in _streams.Values.Where(s => processIds.Contains(s.ProcessId)).ToList())
                {
                    Run(() => Pa.pa_context_move_sink_input_by_name(_context, stream.Index, deviceId, &OnSuccess, Handle));
                    ok |= _lastSuccess != 0;
                }

                done.TrySetResult(ok);
            }))
        {
            done.TrySetResult(false);
        }

        return done.Task;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _retryTimer?.Dispose();
        if (_thread.IsAlive)
        {
            _queue.Add(Teardown);
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(3));
        }

        if (_self.IsAllocated)
            _self.Free();
    }

    // ------------------------------------------------------------------ worker thread

    private IntPtr Handle => GCHandle.ToIntPtr(_self);

    private bool Post(Action action)
    {
        if (_disposed || _queue.IsAddingCompleted)
            return false;
        try
        {
            _queue.Add(action);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // completed meanwhile
        }
    }

    private void RunWorker()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Audio worker");
            }
        }
    }

    private void Connect()
    {
        if (_disposed || _context != IntPtr.Zero)
            return;

        try
        {
            if (_loop == IntPtr.Zero)
            {
                _loop = Pa.pa_threaded_mainloop_new();
                Pa.pa_threaded_mainloop_start(_loop);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Info($"libpulse.so.0 could not be loaded ({ex.Message}): no per-app volume.");
            SetStatus(MixerStatus.NoLibrary);
            NotifyGone();
            return;
        }

        Pa.pa_threaded_mainloop_lock(_loop);
        try
        {
            _context = Pa.pa_context_new(Pa.pa_threaded_mainloop_get_api(_loop), "Floating Media Controller");
            Pa.pa_context_set_state_callback(_context, &OnContextState, Handle);
            if (Pa.pa_context_connect(_context, _server, Pa.ContextNoAutospawn, IntPtr.Zero) < 0)
            {
                var error = Pa.Error(_context);
                Pa.pa_threaded_mainloop_unlock(_loop);
                Failed($"connect: {error}");
                return;
            }
        }
        catch
        {
            Pa.pa_threaded_mainloop_unlock(_loop);
            throw;
        }

        Pa.pa_threaded_mainloop_unlock(_loop);
        // OnContextState reports Ready or Failed.
    }

    private void OnState(IntPtr context, int state)
    {
        if (context != _context || _disposed)
            return; // an old context's last words

        if (state == Pa.ContextReady)
        {
            _retry = 0;
            Pa.pa_threaded_mainloop_lock(_loop);
            Pa.pa_context_set_subscribe_callback(_context, &OnSubscription, Handle);
            Pa.pa_threaded_mainloop_unlock(_loop);
            Run(() => Pa.pa_context_subscribe(_context, Pa.MaskSink | Pa.MaskSinkInput | Pa.MaskServer, &OnSuccess, Handle));
            SetStatus(MixerStatus.Ready);
            Reload();
        }
        else if (state is Pa.ContextFailed or Pa.ContextTerminated)
        {
            Pa.pa_threaded_mainloop_lock(_loop);
            var error = Pa.Error(_context);
            Pa.pa_threaded_mainloop_unlock(_loop);
            Failed(error);
        }
    }

    private void Failed(string why)
    {
        var first = _status != MixerStatus.NoServer;
        DropContext();
        if (first)
            Log.Info($"No PulseAudio/PipeWire sound server ({why}); retrying in the background.");
        SetStatus(MixerStatus.NoServer);
        NotifyGone();

        var delay = RetrySeconds[Math.Min(_retry++, RetrySeconds.Length - 1)];
        _retryTimer?.Dispose();
        _retryTimer = new Timer(_ => Post(Connect), null, TimeSpan.FromSeconds(delay), Timeout.InfiniteTimeSpan);
    }

    private void DropContext()
    {
        if (_context == IntPtr.Zero)
            return;
        Pa.pa_threaded_mainloop_lock(_loop);
        Pa.pa_context_set_subscribe_callback(_context, null, IntPtr.Zero);
        Pa.pa_context_set_state_callback(_context, null, IntPtr.Zero);
        Pa.pa_context_disconnect(_context);
        Pa.pa_context_unref(_context);
        Pa.pa_threaded_mainloop_unlock(_loop);
        _context = IntPtr.Zero;
        _streams.Clear();
        _sinks.Clear();
        _defaultSink = null;
    }

    private void Teardown()
    {
        DropContext();
        if (_loop != IntPtr.Zero)
        {
            Pa.pa_threaded_mainloop_stop(_loop);
            Pa.pa_threaded_mainloop_free(_loop);
            _loop = IntPtr.Zero;
        }
    }

    /// <summary>Starts an operation and waits for it on the main loop. False when it could not start.</summary>
    private bool Run(Func<IntPtr> start)
    {
        if (_context == IntPtr.Zero)
            return false;

        _lastSuccess = 0;
        Pa.pa_threaded_mainloop_lock(_loop);
        try
        {
            var op = start();
            if (op == IntPtr.Zero)
                return false;
            while (Pa.pa_operation_get_state(op) == Pa.OperationRunning)
                Pa.pa_threaded_mainloop_wait(_loop); // signalled by the operation's callback, or by a state change
            Pa.pa_operation_unref(op);
            return true;
        }
        finally
        {
            Pa.pa_threaded_mainloop_unlock(_loop);
        }
    }

    private void QueueReload()
    {
        if (Interlocked.Exchange(ref _reloadQueued, 1) == 0)
            Post(Reload);
    }

    /// <summary>Reads the server, the sinks and the streams, and reports what changed.</summary>
    private void Reload()
    {
        Volatile.Write(ref _reloadQueued, 0);
        if (_context == IntPtr.Zero)
            return;

        _pendingDefault = null;
        _pendingSinks = new List<SinkEntry>();
        _pendingStreams = new List<StreamEntry>();
        var ok = Run(() => Pa.pa_context_get_server_info(_context, &OnServerInfo, Handle)) &&
                 Run(() => Pa.pa_context_get_sink_info_list(_context, &OnSinkInfo, Handle)) &&
                 Run(() => Pa.pa_context_get_sink_input_info_list(_context, &OnSinkInputInfo, Handle));
        var sinks = _pendingSinks;
        var streams = _pendingStreams;
        _pendingSinks = null;
        _pendingStreams = null;
        if (!ok)
            return;

        _defaultSink = _pendingDefault;
        _sinks = sinks.ToDictionary(s => s.Index);

        var previous = _streams.Keys.ToHashSet();
        _streams.Clear();
        var facts = new Dictionary<uint, ProcessFacts?>();
        var snapshot = new List<AudioSessionSnapshot>(streams.Count);
        foreach (var raw in streams)
        {
            if (raw.Client == InvalidIndex)
                continue; // created by a module (loopback, combine-sink), not by an app. (Not OwnerModule:
                          // PulseAudio gives ordinary app streams the native-protocol module as their owner.)

            var stream = Describe(raw, facts);
            if (stream.ProcessId == (uint)Environment.ProcessId)
                continue;
            _streams[stream.Index] = stream;
            snapshot.Add(stream.Snapshot(_sinks.TryGetValue(stream.SinkIndex, out var sink) ? sink.Name : null));
        }

        // A level or mute set from the widget also applies to streams the app opens later (a new song, a new
        // tab playing), as on Windows.
        foreach (var stream in _streams.Values.Where(s => !previous.Contains(s.Index)).ToList())
        {
            if (!_wanted.TryGetValue(stream.ProcessId, out var wanted))
                continue;
            if (wanted.Level is { } level && Math.Abs(Pa.ToLevel(Pa.Max(stream.Volume)) - level) > 0.005f)
                SetStreamLevel(stream, level);
            if (wanted.Muted is { } muted && stream.Muted != muted)
                SetStreamMute(stream.Index, muted);
        }

        foreach (var pid in _wanted.Keys.Where(pid => _processes.Get(pid) is null).ToList())
            _wanted.Remove(pid); // the process is gone

        var devices = new OutputDevices(
            _sinks.Values.Select(s => new OutputDevice(s.Name, s.Description)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _defaultSink);
        if (_lastDevices is null || _lastDevices.DefaultId != devices.DefaultId || !_lastDevices.All.SequenceEqual(devices.All))
        {
            _lastDevices = devices;
            Raise(() => DevicesChanged?.Invoke(devices));
        }

        var output = DefaultSink() is { } d ? new SystemOutput(d.Muted, Pa.ToLevel(Pa.Max(d.Volume))) : null;
        if (output != _lastOutput || !_everNotified)
        {
            _lastOutput = output;
            Raise(() => OutputChanged?.Invoke(output));
        }

        if (!_everNotified || !snapshot.SequenceEqual(_snapshot))
        {
            _everNotified = true;
            _snapshot = snapshot;
            Raise(() => AudioUpdated?.Invoke(snapshot));
        }
    }

    private StreamEntry Describe(StreamEntry raw, Dictionary<uint, ProcessFacts?> cache)
    {
        // pipewire.sec.pid comes from the socket's credentials, where the server provides it (pipewire-pulse 1.0
        // does not). application.process.id is whatever the client says, which inside a Flatpak sandbox is a PID
        // in the sandbox's own namespace: it is only trusted when that process here runs the same program.
        var verified = raw.SecurePid is not null;
        var pid = raw.SecurePid ?? raw.ClaimedPid ?? 0;
        if (!cache.TryGetValue(pid, out var facts))
            cache[pid] = facts = _processes.Get(pid);

        if (facts is not null && !verified && raw.Binary is not null &&
            LinuxNames.Normalize(facts.Exe, facts.Comm) != LinuxNames.Normalize(raw.Binary) &&
            !string.Equals(facts.Comm, raw.Binary, StringComparison.OrdinalIgnoreCase))
        {
            facts = null; // the PID belongs to some other process here
        }

        return raw with
        {
            ProcessId = pid,
            ProcessVerified = facts is not null,
            ProcessName = LinuxNames.Normalize(facts?.Exe ?? raw.Binary, facts?.Comm, raw.AppName),
            ExePath = facts?.Exe,
            SandboxAppId = raw.PortalAppId ?? facts?.SandboxAppId,
        };
    }

    private SinkEntry? DefaultSink() =>
        _defaultSink is null ? null : _sinks.Values.FirstOrDefault(s => s.Name == _defaultSink);

    private void SetSinkLevel(SinkEntry sink, float level)
    {
        var volume = (PaCVolume*)NativeMemory.Alloc((nuint)sizeof(PaCVolume)); // libpulse copies it
        try
        {
            *volume = Pa.Scaled(sink.Volume, level);
            Run(() => Pa.pa_context_set_sink_volume_by_name(_context, sink.Name, volume, &OnSuccess, Handle));
        }
        finally
        {
            NativeMemory.Free(volume);
        }
    }

    private void SetStreamLevel(StreamEntry stream, float level)
    {
        var volume = (PaCVolume*)NativeMemory.Alloc((nuint)sizeof(PaCVolume));
        try
        {
            *volume = Pa.Scaled(stream.Volume, level);
            Run(() => Pa.pa_context_set_sink_input_volume(_context, stream.Index, volume, &OnSuccess, Handle));
            if (_lastSuccess != 0)
                stream.Volume = *volume;
        }
        finally
        {
            NativeMemory.Free(volume);
        }
    }

    private void SetStreamMute(uint index, bool muted) =>
        Run(() => Pa.pa_context_set_sink_input_mute(_context, index, muted ? 1 : 0, &OnSuccess, Handle));

    private void NotifyGone()
    {
        var hadAnything = _snapshot.Count > 0 || _lastOutput is not null || !_everNotified;
        _everNotified = true;
        _snapshot = Array.Empty<AudioSessionSnapshot>();
        _lastOutput = null;
        _lastDevices = new OutputDevices(Array.Empty<OutputDevice>(), null);
        if (!hadAnything)
            return;
        Raise(() => AudioUpdated?.Invoke(Array.Empty<AudioSessionSnapshot>()));
        Raise(() => OutputChanged?.Invoke(null));
        Raise(() => DevicesChanged?.Invoke(_lastDevices));
    }

    private void SetStatus(MixerStatus status)
    {
        if (_status == status)
            return;
        _status = status;
        Raise(() => StatusChanged?.Invoke(status));
    }

    private static void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Audio event handler");
        }
    }

    // ------------------------------------------------------------------ libpulse callbacks (libpulse's thread)

    private static PulseAudioMixer? From(IntPtr userdata) =>
        userdata == IntPtr.Zero ? null : GCHandle.FromIntPtr(userdata).Target as PulseAudioMixer;

    [UnmanagedCallersOnly]
    private static void OnContextState(IntPtr context, IntPtr userdata)
    {
        if (From(userdata) is not { } self)
            return;
        var state = Pa.pa_context_get_state(context);
        Pa.pa_threaded_mainloop_signal(self._loop, 0); // wakes an operation waiting on a context that just failed
        if (state is Pa.ContextReady or Pa.ContextFailed or Pa.ContextTerminated)
            self.Post(() => self.OnState(context, state));
    }

    [UnmanagedCallersOnly]
    private static void OnSubscription(IntPtr context, uint type, uint index, IntPtr userdata)
    {
        From(userdata)?.QueueReload();
    }

    [UnmanagedCallersOnly]
    private static void OnSuccess(IntPtr context, int success, IntPtr userdata)
    {
        if (From(userdata) is not { } self)
            return;
        self._lastSuccess = success;
        Pa.pa_threaded_mainloop_signal(self._loop, 0);
    }

    [UnmanagedCallersOnly]
    private static void OnServerInfo(IntPtr context, PaServerInfo* info, IntPtr userdata)
    {
        if (From(userdata) is not { } self)
            return;
        if (info != null)
            self._pendingDefault = Pa.Str(info->DefaultSinkName);
        Pa.pa_threaded_mainloop_signal(self._loop, 0);
    }

    [UnmanagedCallersOnly]
    private static void OnSinkInfo(IntPtr context, PaSinkInfo* info, int eol, IntPtr userdata)
    {
        if (From(userdata) is not { } self)
            return;
        if (eol == 0 && info != null)
        {
            var name = Pa.Str(info->Name) ?? string.Empty;
            self._pendingSinks?.Add(new SinkEntry(info->Index, name, Pa.Str(info->Description) ?? name, info->Volume, info->Mute != 0));
        }

        Pa.pa_threaded_mainloop_signal(self._loop, 0);
    }

    [UnmanagedCallersOnly]
    private static void OnSinkInputInfo(IntPtr context, PaSinkInputInfo* info, int eol, IntPtr userdata)
    {
        if (From(userdata) is not { } self)
            return;
        if (eol == 0 && info != null)
        {
            var p = info->Proplist;
            static uint? Pid(string? s) => uint.TryParse(s, out var v) && v > 0 ? v : null;
            var portal = Pa.Prop(p, "pipewire.access.portal.app_id");
            var snap = Pa.Prop(p, "pipewire.snap.id");
            self._pendingStreams?.Add(new StreamEntry
            {
                Index = info->Index,
                SinkIndex = info->Sink,
                Client = info->Client,
                Volume = info->Volume,
                Muted = info->Mute != 0,
                Corked = info->Corked != 0,
                SecurePid = Pid(Pa.Prop(p, "pipewire.sec.pid")),
                ClaimedPid = Pid(Pa.Prop(p, "application.process.id")),
                Binary = Pa.Prop(p, "application.process.binary"),
                AppName = Pa.Prop(p, "application.name"),
                IconName = Pa.Prop(p, "application.icon_name"),
                MediaRole = Pa.Prop(p, "media.role"),
                PortalAppId = !string.IsNullOrEmpty(portal) ? portal : !string.IsNullOrEmpty(snap) ? "snap." + snap : null,
            });
        }

        Pa.pa_threaded_mainloop_signal(self._loop, 0);
    }

    private sealed record SinkEntry(uint Index, string Name, string Description, PaCVolume Volume, bool Muted);

    private sealed record StreamEntry
    {
        public uint Index { get; init; }
        public uint SinkIndex { get; init; }
        public uint Client { get; init; }
        public PaCVolume Volume { get; set; }
        public bool Muted { get; init; }
        public bool Corked { get; init; }
        public uint? SecurePid { get; init; }
        public uint? ClaimedPid { get; init; }
        public string? Binary { get; init; }
        public string? AppName { get; init; }
        public string? IconName { get; init; }
        public string? MediaRole { get; init; }
        public string? PortalAppId { get; init; }

        // Filled by Describe.
        public uint ProcessId { get; init; }
        public bool ProcessVerified { get; init; }
        public string ProcessName { get; init; } = string.Empty;
        public string? ExePath { get; init; }
        public string? SandboxAppId { get; init; }

        public AudioSessionSnapshot Snapshot(string? device) => new(
            $"pa:{Index}", ProcessId, ProcessName, SandboxAppId, ExePath, Pa.ToLevel(Pa.Max(Volume)), Muted, !Corked,
            AppName, IconName, MediaRole, device, ProcessVerified);
    }
}
