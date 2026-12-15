using System.Runtime.InteropServices;

namespace FloatingMediaController.Interop;

// Hand-written binding to the PulseAudio client library (libpulse.so.0). The same library talks to PulseAudio
// and to PipeWire (through pipewire-pulse), so it covers every mainstream distribution. Struct layouts follow
// <pulse/introspect.h>; only the leading fields that are read are declared, and these structs are only ever
// read through pointers that libpulse hands out, never allocated here (except PaCVolume).

[StructLayout(LayoutKind.Sequential)]
internal struct PaSampleSpec
{
    public int Format;
    public uint Rate;
    public byte Channels;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaChannelMap
{
    public byte Channels;
    public fixed int Map[32];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaCVolume
{
    public byte Channels;
    public fixed uint Values[32];
}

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
    // Later fields are not read.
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
    // Later fields are not read.
}

internal static unsafe partial class Pa
{
    private const string Lib = "libpulse.so.0";

    public const uint VolumeNorm = 0x10000;
    public const int ContextUnconnected = 0, ContextReady = 4, ContextFailed = 5, ContextTerminated = 6;
    public const int OperationRunning = 0;
    public const int ContextNoAutospawn = 1;
    public const uint MaskSink = 0x0001, MaskSinkInput = 0x0004, MaskServer = 0x0080;
    public const uint FacilityMask = 0x0F, FacilitySink = 0, FacilitySinkInput = 2, FacilityServer = 7;
    public const uint TypeMask = 0x30, TypeNew = 0x00, TypeChange = 0x10, TypeRemove = 0x20;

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

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int pa_context_connect(IntPtr c, string? server, int flags, IntPtr api);

    [LibraryImport(Lib)] public static partial void pa_context_disconnect(IntPtr c);
    [LibraryImport(Lib)] public static partial void pa_context_unref(IntPtr c);
    [LibraryImport(Lib)] public static partial int pa_context_get_state(IntPtr c);
    [LibraryImport(Lib)] public static partial int pa_context_errno(IntPtr c);
    [LibraryImport(Lib)] public static partial IntPtr pa_strerror(int error);
    [LibraryImport(Lib)] public static partial void pa_context_set_state_callback(IntPtr c, delegate* unmanaged<IntPtr, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial void pa_context_set_subscribe_callback(IntPtr c, delegate* unmanaged<IntPtr, uint, uint, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_subscribe(IntPtr c, uint mask, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_server_info(IntPtr c, delegate* unmanaged<IntPtr, PaServerInfo*, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_sink_info_list(IntPtr c, delegate* unmanaged<IntPtr, PaSinkInfo*, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_get_sink_input_info_list(IntPtr c, delegate* unmanaged<IntPtr, PaSinkInputInfo*, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib)] public static partial IntPtr pa_context_set_sink_input_volume(IntPtr c, uint idx, PaCVolume* volume, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);
    [LibraryImport(Lib)] public static partial IntPtr pa_context_set_sink_input_mute(IntPtr c, uint idx, int mute, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_context_move_sink_input_by_name(IntPtr c, uint idx, string sinkName, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_context_set_sink_volume_by_name(IntPtr c, string name, PaCVolume* volume, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_context_set_sink_mute_by_name(IntPtr c, string name, int mute, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_context_set_default_sink(IntPtr c, string name, delegate* unmanaged<IntPtr, int, IntPtr, void> cb, IntPtr userdata);

    [LibraryImport(Lib)] public static partial int pa_operation_get_state(IntPtr o);
    [LibraryImport(Lib)] public static partial void pa_operation_unref(IntPtr o);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr pa_proplist_gets(IntPtr p, string key);

    public static string? Str(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);

    public static string? Prop(IntPtr proplist, string key) => proplist == IntPtr.Zero ? null : Str(pa_proplist_gets(proplist, key));

    public static string Error(IntPtr context) => Str(pa_strerror(pa_context_errno(context))) ?? "unknown error";

    /// <summary>
    /// Slider (0–1) ↔ PulseAudio volume. pavucontrol, GNOME and KDE all show the "percent" scale where
    /// 100 % = PA_VOLUME_NORM, so the widget uses it too: the numbers match what users see elsewhere.
    /// </summary>
    public static uint FromLevel(double level) => (uint)Math.Round(Math.Clamp(level, 0, 1) * VolumeNorm);

    /// <summary>Above 100 % (boosted in pavucontrol) shows as 100 %.</summary>
    public static float ToLevel(uint volume) => (float)Math.Min(1.0, volume / (double)VolumeNorm);

    /// <summary>The loudest channel (pa_cvolume_max).</summary>
    public static uint Max(in PaCVolume v)
    {
        uint max = 0;
        for (var ch = 0; ch < Math.Min((int)v.Channels, 32); ch++)
            max = Math.Max(max, v.Values[ch]);
        return max;
    }

    /// <summary>
    /// A channel volume with its loudest channel at <paramref name="level"/> and the balance kept, like the
    /// Windows app's ChannelSessionVolume (the same arithmetic as pa_cvolume_scale). From all-silent, every
    /// channel gets the level.
    /// </summary>
    public static PaCVolume Scaled(PaCVolume current, double level)
    {
        var target = FromLevel(level);
        var channels = Math.Clamp((int)current.Channels, 1, 32);
        current.Channels = (byte)channels;
        var max = Max(current);
        for (var ch = 0; ch < channels; ch++)
            current.Values[ch] = max == 0 || target == 0 ? target : (uint)((ulong)current.Values[ch] * target / max);
        return current;
    }
}
