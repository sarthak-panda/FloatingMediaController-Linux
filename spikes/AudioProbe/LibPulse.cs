using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AudioProbe;

// Minimal hand-written binding to the PulseAudio client library (libpulse.so.0).
// The same library talks to PulseAudio and to PipeWire through pipewire-pulse.
// Struct layouts follow <pulse/introspect.h>; only the leading fields we read are declared.

[StructLayout(LayoutKind.Sequential)]
internal struct PaSampleSpec { public int Format; public uint Rate; public byte Channels; }

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaChannelMap { public byte Channels; public fixed int Map[32]; }

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaCVolume { public byte Channels; public fixed uint Values[32]; }

[StructLayout(LayoutKind.Sequential)]
internal struct PaSinkInputInfo
{
    public uint Index;
    public IntPtr Name;
    public uint OwnerModule;
    public uint Client;
    public uint Sink;
    public PaSampleSpec SampleSpec;
    public PaChannelMap ChannelMap;
    public PaCVolume Volume;
    public ulong BufferUsec;
    public ulong SinkUsec;
    public IntPtr ResampleMethod;
    public IntPtr Driver;
    public int Mute;
    public IntPtr Proplist;
    public int Corked;
    public int HasVolume;
    public int VolumeWritable;
    public IntPtr Format;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PaSinkInfo
{
    public IntPtr Name;
    public uint Index;
    public IntPtr Description;
    public PaSampleSpec SampleSpec;
    public PaChannelMap ChannelMap;
    public uint OwnerModule;
    public PaCVolume Volume;
    public int Mute;
    // later fields are not read
}

[StructLayout(LayoutKind.Sequential)]
internal struct PaServerInfo
{
    public IntPtr UserName;
    public IntPtr HostName;
    public IntPtr ServerVersion;
    public IntPtr ServerName;
    public PaSampleSpec SampleSpec;
    public IntPtr DefaultSinkName;
    public IntPtr DefaultSourceName;
}

internal static unsafe partial class Pa
{
    private const string Lib = "libpulse.so.0";

    public const uint VolumeNorm = 0x10000;
    public const int ContextReady = 4, ContextFailed = 5, ContextTerminated = 6;
    public const int OperationRunning = 0;
    public const uint MaskSink = 0x0001, MaskSinkInput = 0x0004, MaskServer = 0x0080;

    [LibraryImport(Lib)] public static partial IntPtr pa_threaded_mainloop_new();
    [LibraryImport(Lib)] public static partial IntPtr pa_threaded_mainloop_get_api(IntPtr m);
    [LibraryImport(Lib)] public static partial int pa_threaded_mainloop_start(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_stop(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_free(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_lock(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_unlock(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_wait(IntPtr m);
    [LibraryImport(Lib)] public static partial void pa_threaded_mainloop_signal(IntPtr m, int waitForAccept);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_context_new(IntPtr api, string name);
    [LibraryImport(Lib)] public static partial int pa_context_connect(IntPtr c, IntPtr server, int flags, IntPtr api);
    [LibraryImport(Lib)] public static partial void pa_context_disconnect(IntPtr c);
    [LibraryImport(Lib)] public static partial void pa_context_unref(IntPtr c);
    [LibraryImport(Lib)] public static partial int pa_context_get_state(IntPtr c);
    [LibraryImport(Lib)] public static partial void pa_context_set_state_callback(IntPtr c, delegate* unmanaged<IntPtr, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_sink_input_info_list(IntPtr c, delegate* unmanaged<IntPtr, PaSinkInputInfo*, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_sink_info_list(IntPtr c, delegate* unmanaged<IntPtr, PaSinkInfo*, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_server_info(IntPtr c, delegate* unmanaged<IntPtr, PaServerInfo*, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_set_sink_input_volume(IntPtr c, uint idx, PaCVolume* volume, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_set_sink_input_mute(IntPtr c, uint idx, int mute, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_move_sink_input_by_index(IntPtr c, uint idx, uint sinkIdx, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_subscribe(IntPtr c, uint mask, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial void pa_context_set_subscribe_callback(IntPtr c, delegate* unmanaged<IntPtr, uint, uint, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib)] public static partial int pa_operation_get_state(IntPtr o);
    [LibraryImport(Lib)] public static partial void pa_operation_unref(IntPtr o);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_proplist_gets(IntPtr p, string key);

    [LibraryImport(Lib)] public static partial uint pa_cvolume_avg(PaCVolume* v);
    [LibraryImport(Lib)] public static partial uint pa_cvolume_max(PaCVolume* v);
    [LibraryImport(Lib)] public static partial PaCVolume* pa_cvolume_scale(PaCVolume* v, uint max);
    [LibraryImport(Lib)] public static partial double pa_sw_volume_to_linear(uint v);
    [LibraryImport(Lib)] public static partial uint pa_sw_volume_from_linear(double v);

    public static string? Str(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
    public static string? Prop(IntPtr proplist, string key) => Str(pa_proplist_gets(proplist, key));

    /// <summary>
    /// Slider position (0–1) ↔ PulseAudio volume. pavucontrol, GNOME and KDE all show the cubic
    /// "percent" scale where 100 % = PA_VOLUME_NORM, so the widget uses the same linear-in-percent
    /// mapping rather than pa_sw_volume_from_linear (which is amplitude).
    /// </summary>
    public static uint FromSlider(double level) => (uint)Math.Round(Math.Clamp(level, 0, 1.5) * VolumeNorm);
    public static double ToSlider(uint volume) => volume / (double)VolumeNorm;
}
