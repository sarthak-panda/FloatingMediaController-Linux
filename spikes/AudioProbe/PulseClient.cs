using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AudioProbe;

internal sealed record PulseStream(
    uint Index, string? Name, uint SinkIndex, uint? ProcessId, string? Binary, string? AppName,
    string? IconName, string? Role, string? FlatpakId, double Level, bool Muted, bool Corked, int Channels);

internal sealed record PulseSink(uint Index, string Name, string Description, double Level, bool Muted);

internal sealed record PulseServer(string Name, string Version, string DefaultSink);

/// <summary>
/// Synchronous wrapper over pa_threaded_mainloop for the probe. Each query locks the loop,
/// starts the operation, and waits on the loop's condition until the operation finishes.
/// The real app will keep the same structure on a dedicated thread, driven by subscribe events.
/// </summary>
internal sealed unsafe class PulseClient : IDisposable
{
    private static PulseClient? s_current; // the probe uses one client; callbacks find it here
    private readonly IntPtr _loop;
    private readonly IntPtr _context;
    private readonly List<PulseStream> _streams = new();
    private readonly List<PulseSink> _sinks = new();
    private PulseServer? _server;
    private int _lastSuccess;

    public event Action<string, uint>? Event;

    private PulseClient(IntPtr loop, IntPtr context)
    {
        _loop = loop;
        _context = context;
    }

    public static PulseClient Connect(TimeSpan timeout)
    {
        var loop = Pa.pa_threaded_mainloop_new();
        var ctx = Pa.pa_context_new(Pa.pa_threaded_mainloop_get_api(loop), "Floating Media Controller probe");
        var client = new PulseClient(loop, ctx);
        s_current = client;
        Pa.pa_context_set_state_callback(ctx, &OnState, loop);
        if (Pa.pa_context_connect(ctx, IntPtr.Zero, 0, IntPtr.Zero) < 0)
            throw new InvalidOperationException("pa_context_connect failed");
        Pa.pa_threaded_mainloop_start(loop);

        var deadline = DateTime.UtcNow + timeout;
        Pa.pa_threaded_mainloop_lock(loop);
        try
        {
            while (true)
            {
                var state = Pa.pa_context_get_state(ctx);
                if (state == Pa.ContextReady) break;
                if (state is Pa.ContextFailed or Pa.ContextTerminated || DateTime.UtcNow > deadline)
                    throw new InvalidOperationException($"PulseAudio context state {state}: no PulseAudio or pipewire-pulse server");
                Pa.pa_threaded_mainloop_wait(loop);
            }
        }
        finally { Pa.pa_threaded_mainloop_unlock(loop); }
        return client;
    }

    [UnmanagedCallersOnly]
    private static void OnState(IntPtr c, IntPtr loop) => Pa.pa_threaded_mainloop_signal(loop, 0);

    private void Run(Func<IntPtr> start)
    {
        Pa.pa_threaded_mainloop_lock(_loop);
        try
        {
            var op = start();
            if (op == IntPtr.Zero) throw new InvalidOperationException("operation could not start");
            while (Pa.pa_operation_get_state(op) == Pa.OperationRunning)
                Pa.pa_threaded_mainloop_wait(_loop);
            Pa.pa_operation_unref(op);
        }
        finally { Pa.pa_threaded_mainloop_unlock(_loop); }
    }

    public PulseServer Server()
    {
        Run(() => Pa.pa_context_get_server_info(_context, &OnServer, _loop));
        return _server!;
    }

    [UnmanagedCallersOnly]
    private static void OnServer(IntPtr c, PaServerInfo* info, IntPtr loop)
    {
        if (info != null && s_current != null)
            s_current._server = new PulseServer(Pa.Str(info->ServerName) ?? "?", Pa.Str(info->ServerVersion) ?? "?", Pa.Str(info->DefaultSinkName) ?? "");
        Pa.pa_threaded_mainloop_signal(loop, 0);
    }

    public IReadOnlyList<PulseStream> Streams()
    {
        _streams.Clear();
        Run(() => Pa.pa_context_get_sink_input_info_list(_context, &OnSinkInput, _loop));
        return _streams.ToList();
    }

    [UnmanagedCallersOnly]
    private static void OnSinkInput(IntPtr c, PaSinkInputInfo* i, int eol, IntPtr loop)
    {
        if (eol == 0 && i != null && s_current != null)
        {
            var p = i->Proplist;
            uint? pid = uint.TryParse(Pa.Prop(p, "application.process.id"), out var v) ? v : null;
            var vol = i->Volume;
            s_current._streams.Add(new PulseStream(
                i->Index, Pa.Str(i->Name), i->Sink, pid,
                Pa.Prop(p, "application.process.binary"), Pa.Prop(p, "application.name"),
                Pa.Prop(p, "application.icon_name"), Pa.Prop(p, "media.role"),
                Pa.Prop(p, "pipewire.access.portal.app_id") ?? Pa.Prop(p, "application.flatpak.id"),
                Pa.ToSlider(Pa.pa_cvolume_max(&vol)), i->Mute != 0, i->Corked != 0, vol.Channels));
        }
        Pa.pa_threaded_mainloop_signal(loop, 0);
    }

    public IReadOnlyList<PulseSink> Sinks()
    {
        _sinks.Clear();
        Run(() => Pa.pa_context_get_sink_info_list(_context, &OnSink, _loop));
        return _sinks.ToList();
    }

    [UnmanagedCallersOnly]
    private static void OnSink(IntPtr c, PaSinkInfo* i, int eol, IntPtr loop)
    {
        if (eol == 0 && i != null && s_current != null)
        {
            var vol = i->Volume;
            s_current._sinks.Add(new PulseSink(i->Index, Pa.Str(i->Name) ?? "", Pa.Str(i->Description) ?? "",
                Pa.ToSlider(Pa.pa_cvolume_max(&vol)), i->Mute != 0));
        }
        Pa.pa_threaded_mainloop_signal(loop, 0);
    }

    /// <summary>Sets a stream's level, keeping the balance between channels (like ChannelSessionVolume on Windows).</summary>
    public bool SetStreamLevel(uint index, double level)
    {
        // Read the current per-channel volume so the balance between channels is kept.
        s_raw.Clear();
        Run(() => Pa.pa_context_get_sink_input_info_list(_context, &OnSinkInputRaw, _loop));
        if (!s_raw.TryGetValue(index, out var current)) return false;

        var target = Pa.FromSlider(level);
        Pa.pa_cvolume_scale(&current, target); // scales so the loudest channel = target
        if (target == 0) for (int ch = 0; ch < current.Channels; ch++) current.Values[ch] = 0;
        var buffer = (IntPtr)NativeMemory.Alloc((nuint)sizeof(PaCVolume)); // libpulse copies it before returning
        try
        {
            *(PaCVolume*)buffer = current;
            Run(() => Pa.pa_context_set_sink_input_volume(_context, index, (PaCVolume*)buffer, &OnSuccess, _loop));
        }
        finally { NativeMemory.Free((void*)buffer); }
        return _lastSuccess != 0;
    }

    private static readonly Dictionary<uint, PaCVolume> s_raw = new();

    [UnmanagedCallersOnly]
    private static void OnSinkInputRaw(IntPtr c, PaSinkInputInfo* i, int eol, IntPtr loop)
    {
        if (eol == 0 && i != null) s_raw[i->Index] = i->Volume;
        Pa.pa_threaded_mainloop_signal(loop, 0);
    }

    public bool SetStreamMute(uint index, bool muted)
    {
        Run(() => Pa.pa_context_set_sink_input_mute(_context, index, muted ? 1 : 0, &OnSuccess, _loop));
        return _lastSuccess != 0;
    }

    public bool MoveStream(uint index, uint sinkIndex)
    {
        Run(() => Pa.pa_context_move_sink_input_by_index(_context, index, sinkIndex, &OnSuccess, _loop));
        return _lastSuccess != 0;
    }

    [UnmanagedCallersOnly]
    private static void OnSuccess(IntPtr c, int success, IntPtr loop)
    {
        if (s_current != null) s_current._lastSuccess = success;
        Pa.pa_threaded_mainloop_signal(loop, 0);
    }

    /// <summary>Subscribes to sink, stream and server changes. Events arrive on libpulse's thread.</summary>
    public void Subscribe()
    {
        Pa.pa_threaded_mainloop_lock(_loop);
        Pa.pa_context_set_subscribe_callback(_context, &OnEvent, IntPtr.Zero);
        Pa.pa_threaded_mainloop_unlock(_loop);
        Run(() => Pa.pa_context_subscribe(_context, Pa.MaskSink | Pa.MaskSinkInput | Pa.MaskServer, &OnSuccess, _loop));
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(IntPtr c, uint type, uint index, IntPtr userdata)
    {
        string facility = (type & 0x0F) switch { 0 => "sink", 2 => "sink-input", 7 => "server", var f => $"facility{f}" };
        string kind = (type & 0x30) switch { 0x00 => "new", 0x10 => "change", 0x20 => "remove", _ => "?" };
        s_current?.Event?.Invoke($"{facility} {kind}", index);
    }

    public void Dispose()
    {
        Pa.pa_threaded_mainloop_lock(_loop);
        Pa.pa_context_disconnect(_context);
        Pa.pa_context_unref(_context);
        Pa.pa_threaded_mainloop_unlock(_loop);
        Pa.pa_threaded_mainloop_stop(_loop);
        Pa.pa_threaded_mainloop_free(_loop);
        s_current = null;
    }
}
