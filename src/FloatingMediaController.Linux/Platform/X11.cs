using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace FloatingMediaController.Platform;

/// <summary>
/// The few X11 calls Avalonia doesn't expose: WM_CLASS, the window type, and compositor and WM detection.
/// Works on X11 sessions and, through XWayland, on Wayland sessions.
/// </summary>
internal static unsafe partial class X11
{
    private const string Lib = "libX11.so.6";

    [StructLayout(LayoutKind.Sequential)]
    private struct XClassHint { public IntPtr ResName; public IntPtr ResClass; }

    [LibraryImport(Lib)] private static partial IntPtr XOpenDisplay(IntPtr name);
    [LibraryImport(Lib)] private static partial int XCloseDisplay(IntPtr d);
    [LibraryImport(Lib)] private static partial int XFlush(IntPtr d);
    [LibraryImport(Lib)] private static partial int XDefaultScreen(IntPtr d);
    [LibraryImport(Lib)] private static partial IntPtr XRootWindow(IntPtr d, int screen);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial IntPtr XInternAtom(IntPtr d, string name, int onlyIfExists);
    [LibraryImport(Lib)] private static partial IntPtr XGetSelectionOwner(IntPtr d, IntPtr atom);
    [LibraryImport(Lib)] private static partial int XSetClassHint(IntPtr d, IntPtr w, XClassHint* hint);
    [LibraryImport(Lib)] private static partial int XChangeProperty(IntPtr d, IntPtr w, IntPtr property, IntPtr type, int format, int mode, IntPtr* data, int n);
    [LibraryImport(Lib)] private static partial int XGetWindowProperty(IntPtr d, IntPtr w, IntPtr property, nint offset, nint length, int delete, IntPtr reqType,
        out IntPtr actualType, out int actualFormat, out nint nitems, out nint bytesAfter, out IntPtr prop);
    [LibraryImport(Lib)] private static partial int XFree(IntPtr data);

    private const int PropModeReplace = 0;
    private static readonly IntPtr XA_ATOM = 4, XA_WINDOW = 33;

    public static string? TrySetup(IPlatformHandle? handle, string resName, string resClass)
    {
        if (handle == null || handle.HandleDescriptor != "XID") return $"not an X11 window ({handle?.HandleDescriptor ?? "no handle"})";
        var d = XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return "XOpenDisplay failed";
        try
        {
            var name = Marshal.StringToHGlobalAnsi(resName);
            var cls = Marshal.StringToHGlobalAnsi(resClass);
            var hint = new XClassHint { ResName = name, ResClass = cls };
            XSetClassHint(d, handle.Handle, &hint);
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(cls);

            // UTILITY: a small persistent tool window. i3 and Sway float it automatically;
            // other WMs keep it out of Alt+Tab when combined with skip-taskbar.
            var type = XInternAtom(d, "_NET_WM_WINDOW_TYPE_UTILITY", 0);
            XChangeProperty(d, handle.Handle, XInternAtom(d, "_NET_WM_WINDOW_TYPE", 0), XA_ATOM, 32, PropModeReplace, &type, 1);
            XFlush(d);
            return $"WM_CLASS={resName}/{resClass}, type=UTILITY";
        }
        finally { XCloseDisplay(d); }
    }

    /// <summary>A compositing manager owns _NET_WM_CM_S{screen}; without one, transparent pixels draw black.</summary>
    public static bool? HasCompositor()
    {
        var d = XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return null;
        try { return XGetSelectionOwner(d, XInternAtom(d, $"_NET_WM_CM_S{XDefaultScreen(d)}", 0)) != IntPtr.Zero; }
        finally { XCloseDisplay(d); }
    }

    /// <summary>The EWMH window manager name, read from the _NET_SUPPORTING_WM_CHECK window.</summary>
    public static string? WindowManagerName()
    {
        var d = XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return null;
        try
        {
            var root = XRootWindow(d, XDefaultScreen(d));
            if (XGetWindowProperty(d, root, XInternAtom(d, "_NET_SUPPORTING_WM_CHECK", 0), 0, 1, 0, XA_WINDOW,
                    out _, out _, out var n, out _, out var p) != 0 || n == 0) return "none";
            var wmWindow = *(IntPtr*)p;
            XFree(p);
            if (XGetWindowProperty(d, wmWindow, XInternAtom(d, "_NET_WM_NAME", 0), 0, 64, 0, XInternAtom(d, "UTF8_STRING", 0),
                    out _, out _, out var len, out _, out var name) != 0 || len == 0) return "unnamed";
            var s = Marshal.PtrToStringUTF8(name, (int)len);
            XFree(name);
            return s;
        }
        finally { XCloseDisplay(d); }
    }
}
