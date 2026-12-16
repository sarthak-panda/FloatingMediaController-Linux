using Avalonia;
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
    [LibraryImport(Lib)] private static partial IntPtr XListProperties(IntPtr d, IntPtr w, out int count);
    [LibraryImport(Lib)] private static partial int XDeleteProperty(IntPtr d, IntPtr w, IntPtr property);

    private const int PropModeReplace = 0;
    private static readonly IntPtr XA_ATOM = 4, XA_CARDINAL = 6, XA_WINDOW = 33;
    private const string BlurRegion = "_KDE_NET_WM_BLUR_BEHIND_REGION";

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

    /// <summary>
    /// KWin's blur effect is running: like KWindowEffects, it is announced by the blur property being present
    /// on the root window. (KWin without OpenGL, as in headless sessions, has no blur.)
    /// </summary>
    public static bool BlurAvailable()
    {
        var d = XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return false;
        try
        {
            var atom = XInternAtom(d, BlurRegion, 1);
            if (atom == IntPtr.Zero) return false;
            var list = XListProperties(d, XRootWindow(d, XDefaultScreen(d)), out var count);
            if (list == IntPtr.Zero) return false;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    if (((IntPtr*)list)[i] == atom)
                        return true;
                }

                return false;
            }
            finally { XFree(list); }
        }
        finally { XCloseDisplay(d); }
    }

    /// <summary>
    /// Asks KWin to blur what is behind these rectangles of the window (window pixels); null or empty stops it.
    /// </summary>
    public static void SetBlurRegion(IPlatformHandle? handle, IReadOnlyList<PixelRect>? rects)
    {
        if (handle == null || handle.HandleDescriptor != "XID") return;
        var d = XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return;
        try
        {
            var atom = XInternAtom(d, BlurRegion, 0);
            if (rects is not { Count: > 0 })
            {
                XDeleteProperty(d, handle.Handle, atom);
            }
            else
            {
                // CARDINAL/32 data is passed as longs: x, y, width, height for each rectangle.
                var data = new IntPtr[rects.Count * 4];
                for (var i = 0; i < rects.Count; i++)
                {
                    data[i * 4] = rects[i].X;
                    data[i * 4 + 1] = rects[i].Y;
                    data[i * 4 + 2] = rects[i].Width;
                    data[i * 4 + 3] = rects[i].Height;
                }

                fixed (IntPtr* p = data)
                    XChangeProperty(d, handle.Handle, atom, XA_CARDINAL, 32, PropModeReplace, p, data.Length);
            }

            XFlush(d);
        }
        finally { XCloseDisplay(d); }
    }

    /// <summary>
    /// A rounded rectangle as horizontal strips, one per pixel row in the corners: KWin's blur region is a list of
    /// rectangles, so this is how the blur follows the panel's rounded corners.
    /// </summary>
    public static IReadOnlyList<PixelRect> RoundedRegion(PixelRect bounds, int radius)
    {
        radius = Math.Clamp(radius, 0, Math.Min(bounds.Width, bounds.Height) / 2);
        var rects = new List<PixelRect>();
        for (var row = 0; row < radius; row++)
        {
            var dy = radius - row - 0.5;
            var inset = (int)Math.Round(radius - Math.Sqrt(radius * radius - dy * dy));
            rects.Add(new PixelRect(bounds.X + inset, bounds.Y + row, bounds.Width - 2 * inset, 1));
            rects.Add(new PixelRect(bounds.X + inset, bounds.Bottom - row - 1, bounds.Width - 2 * inset, 1));
        }

        if (bounds.Height - 2 * radius > 0)
            rects.Add(new PixelRect(bounds.X, bounds.Y + radius, bounds.Width, bounds.Height - 2 * radius));
        return rects.OrderBy(r => r.Y).ToList();
    }
}
