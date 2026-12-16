using System.Runtime.InteropServices;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Platform;

/// <summary>
/// The global shortcut on X11 sessions: a passive key grab on the root window (XGrabKey), through XCB on its own
/// connection. XCB reports a failed grab (another app holds the key) on the request itself, without touching the
/// process-wide Xlib error handler that Avalonia's X11 backend owns.
/// </summary>
/// <remarks>
/// Only for X11 sessions. Under XWayland a root-window grab sees keys only while an X11 window has focus, so on
/// Wayland the portal or the --toggle command is used instead.
/// </remarks>
internal sealed unsafe class XcbHotkey : IGlobalShortcut
{
    private const string Lib = "libxcb.so.1";

    private readonly IntPtr _c;
    private readonly uint _root;
    private readonly int _wakeRead, _wakeWrite;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private readonly ushort _ctrl = 4, _shift = 1, _lock = 2;
    private readonly ushort _alt, _super, _numLock;
    private (byte Keycode, ushort Modifiers)? _grabbed;
    private volatile bool _disposed;
    private uint _lastRelease;

    private XcbHotkey(IntPtr c, uint root, (ushort Alt, ushort Super, ushort NumLock) masks, int wakeRead, int wakeWrite)
    {
        _c = c;
        _root = root;
        (_alt, _super, _numLock) = masks;
        _wakeRead = wakeRead;
        _wakeWrite = wakeWrite;
        _thread = new Thread(EventLoop) { IsBackground = true, Name = "X11 shortcut" };
        _thread.Start();
    }

    public string Name => "X11 key grab";

    public bool ChoosesKeyItself => true;

    public string? ActiveTrigger => null;

    public event Action? Pressed;

    public event Action? Changed { add { } remove { } }

    /// <summary>Connects to $DISPLAY; null when there is no X server or libxcb.</summary>
    public static XcbHotkey? TryCreate()
    {
        // Passed explicitly: .NET keeps its own copy of the environment, so libxcb's getenv may not see a change.
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrEmpty(display))
            return null;

        IntPtr c;
        try
        {
            c = xcb_connect(display, out var screenNumber);
            if (c == IntPtr.Zero || xcb_connection_has_error(c) != 0)
            {
                if (c != IntPtr.Zero)
                    xcb_disconnect(c);
                return null;
            }

            var setup = xcb_get_setup(c);
            var it = xcb_setup_roots_iterator(setup);
            for (var i = 0; i < screenNumber && it.rem > 1; i++)
                xcb_screen_next(ref it);
            var root = *(uint*)it.data;

            var masks = ModifierMasks(c, setup);
            var fds = stackalloc int[2];
            if (pipe(fds) != 0)
            {
                xcb_disconnect(c);
                return null;
            }

            return new XcbHotkey(c, root, masks, fds[0], fds[1]);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Info("No libxcb: no X11 shortcut");
            return null;
        }
    }

    public Task<string?> SetAsync(Hotkey? hotkey)
    {
        lock (_gate)
        {
            if (_disposed)
                return Task.FromResult<string?>("Shortcuts are not available.");

            if (_grabbed is { } old)
            {
                foreach (var extra in LockVariants())
                    xcb_ungrab_key(_c, old.Keycode, _root, (ushort)(old.Modifiers | extra));
                xcb_flush(_c);
                _grabbed = null;
            }

            if (hotkey is not { } key)
                return Task.FromResult<string?>(null);

            var keycode = KeycodeOf(key.Keysym);
            if (keycode == 0)
                return Task.FromResult<string?>($"{key.Key} is not on this keyboard.");

            var mods = (ushort)((key.Modifiers.HasFlag(HotkeyModifiers.Ctrl) ? _ctrl : 0) | (key.Modifiers.HasFlag(HotkeyModifiers.Alt) ? _alt : 0) |
                                (key.Modifiers.HasFlag(HotkeyModifiers.Shift) ? _shift : 0) | (key.Modifiers.HasFlag(HotkeyModifiers.Super) ? _super : 0));

            // Grab with and without Caps Lock and Num Lock, so the shortcut works whichever are on.
            var cookies = LockVariants().Select(extra => xcb_grab_key_checked(_c, 1, _root, (ushort)(mods | extra), keycode, 1, 1)).ToList();
            var failed = false;
            foreach (var cookie in cookies)
            {
                var error = xcb_request_check(_c, cookie);
                if (error != IntPtr.Zero)
                {
                    failed = true;
                    free(error);
                }
            }

            if (failed)
            {
                foreach (var extra in LockVariants())
                    xcb_ungrab_key(_c, keycode, _root, (ushort)(mods | extra));
                xcb_flush(_c);
                return Task.FromResult<string?>($"{key} is already used by another app.");
            }

            xcb_flush(_c);
            _grabbed = (keycode, mods);
            Kick();
            return Task.FromResult<string?>(null);
        }
    }

    public Task ConfigureAsync() => Task.CompletedTask;

    private IEnumerable<ushort> LockVariants()
    {
        yield return 0;
        yield return _lock;
        if (_numLock != 0)
        {
            yield return _numLock;
            yield return (ushort)(_numLock | _lock);
        }
    }

    private void EventLoop()
    {
        var fd = xcb_get_file_descriptor(_c);
        var fds = stackalloc PollFd[2];
        var buffer = stackalloc byte[16];
        while (!_disposed)
        {
            // Drain first: a reply wait (SetAsync) can read events into XCB's queue without waking poll.
            lock (_gate)
            {
                if (xcb_connection_has_error(_c) != 0)
                {
                    Log.Info("X11 shortcut connection closed");
                    return;
                }

                IntPtr ev;
                while ((ev = xcb_poll_for_event(_c)) != IntPtr.Zero)
                {
                    var type = *(byte*)ev & 0x7F;
                    var keycode = *((byte*)ev + 1);
                    var time = *(uint*)((byte*)ev + 4);
                    free(ev);

                    if (type == 3) // KeyRelease
                    {
                        _lastRelease = time;
                    }
                    else if (type == 2 && _grabbed is { } g && keycode == g.Keycode)
                    {
                        // Auto-repeat sends release + press with the same time: only the first press counts.
                        if (time != _lastRelease)
                            ThreadPool.QueueUserWorkItem(_ => Pressed?.Invoke());
                    }
                }
            }

            fds[0] = new PollFd { fd = fd, events = 1 };
            fds[1] = new PollFd { fd = _wakeRead, events = 1 };
            if (poll(fds, 2, -1) < 0 && Marshal.GetLastPInvokeError() != 4) // EINTR
                return;
            if (fds[1].revents != 0)
                _ = read(_wakeRead, buffer, 16); // a kick: drain again (or stop, when disposed)
        }
    }

    private void Kick()
    {
        byte one = 1;
        _ = write(_wakeWrite, &one, 1);
    }

    private byte KeycodeOf(uint keysym)
    {
        var setup = xcb_get_setup(_c);
        byte min = *((byte*)setup + 34), max = *((byte*)setup + 35);
        var reply = xcb_get_keyboard_mapping_reply(_c, xcb_get_keyboard_mapping(_c, min, (byte)(max - min + 1)), IntPtr.Zero);
        if (reply == IntPtr.Zero)
            return 0;

        try
        {
            int perKeycode = *((byte*)reply + 1);
            var syms = (uint*)((byte*)reply + 32);
            for (var code = min; code <= max && code != 0; code++)
            {
                var start = (code - min) * perKeycode;
                // Only the first two levels: the key itself and with Shift (as XKeysymToKeycode effectively does).
                for (var level = 0; level < Math.Min(perKeycode, 2); level++)
                {
                    if (syms[start + level] == keysym)
                        return code;
                }

                if (code == 255)
                    break;
            }

            return 0;
        }
        finally
        {
            free(reply);
        }
    }

    /// <summary>Which ModN masks hold Alt, Super and Num Lock on this server (Mod1, Mod4, Mod2 almost everywhere).</summary>
    private static (ushort Alt, ushort Super, ushort NumLock) ModifierMasks(IntPtr c, IntPtr setup)
    {
        ushort alt = 8, super = 64, numLock = 16;
        byte min = *((byte*)setup + 34), max = *((byte*)setup + 35);
        var map = xcb_get_keyboard_mapping_reply(c, xcb_get_keyboard_mapping(c, min, (byte)(max - min + 1)), IntPtr.Zero);
        var mods = xcb_get_modifier_mapping_reply(c, xcb_get_modifier_mapping(c), IntPtr.Zero);
        try
        {
            if (map == IntPtr.Zero || mods == IntPtr.Zero)
                return (alt, super, numLock);

            int perKeycode = *((byte*)map + 1);
            var syms = (uint*)((byte*)map + 32);
            int perModifier = *((byte*)mods + 1);
            var codes = (byte*)mods + 32;
            ushort found(uint a, uint b)
            {
                for (var m = 3; m < 8; m++) // Mod1..Mod5
                {
                    for (var i = 0; i < perModifier; i++)
                    {
                        var code = codes[m * perModifier + i];
                        if (code < min || code > max)
                            continue;
                        for (var level = 0; level < perKeycode; level++)
                        {
                            var s = syms[(code - min) * perKeycode + level];
                            if (s == a || s == b)
                                return (ushort)(1 << m);
                        }
                    }
                }

                return 0;
            }

            var a = found(0xFFE9, 0xFFEA); // Alt_L, Alt_R
            var s = found(0xFFEB, 0xFFEC); // Super_L, Super_R
            var n = found(0xFF7F, 0xFF7F); // Num_Lock
            return (a != 0 ? a : alt, s != 0 ? s : super, n != 0 ? n : numLock);
        }
        finally
        {
            if (map != IntPtr.Zero)
                free(map);
            if (mods != IntPtr.Zero)
                free(mods);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _ = SetAsync(null);
        _disposed = true;
        Kick();
        _thread.Join(1000);
        lock (_gate)
            xcb_disconnect(_c);
        close(_wakeRead);
        close(_wakeWrite);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenIterator
    {
        public IntPtr data;
        public int rem;
        public int index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport(Lib)] private static extern IntPtr xcb_connect(string? display, out int screen);
    [DllImport(Lib)] private static extern int xcb_connection_has_error(IntPtr c);
    [DllImport(Lib)] private static extern void xcb_disconnect(IntPtr c);
    [DllImport(Lib)] private static extern IntPtr xcb_get_setup(IntPtr c);
    [DllImport(Lib)] private static extern ScreenIterator xcb_setup_roots_iterator(IntPtr setup);
    [DllImport(Lib)] private static extern void xcb_screen_next(ref ScreenIterator it);
    [DllImport(Lib)] private static extern uint xcb_get_keyboard_mapping(IntPtr c, byte first, byte count);
    [DllImport(Lib)] private static extern IntPtr xcb_get_keyboard_mapping_reply(IntPtr c, uint cookie, IntPtr error);
    [DllImport(Lib)] private static extern uint xcb_get_modifier_mapping(IntPtr c);
    [DllImport(Lib)] private static extern IntPtr xcb_get_modifier_mapping_reply(IntPtr c, uint cookie, IntPtr error);
    [DllImport(Lib)] private static extern uint xcb_grab_key_checked(IntPtr c, byte ownerEvents, uint window, ushort modifiers, byte key, byte pointerMode, byte keyboardMode);
    [DllImport(Lib)] private static extern uint xcb_ungrab_key(IntPtr c, byte key, uint window, ushort modifiers);
    [DllImport(Lib)] private static extern IntPtr xcb_request_check(IntPtr c, uint cookie);
    [DllImport(Lib)] private static extern int xcb_flush(IntPtr c);
    [DllImport(Lib)] private static extern int xcb_get_file_descriptor(IntPtr c);
    [DllImport(Lib)] private static extern IntPtr xcb_poll_for_event(IntPtr c);
    [DllImport("libc")] private static extern void free(IntPtr p);
    [DllImport("libc")] private static extern int pipe(int* fds);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* fds, ulong count, int timeout);
    [DllImport("libc")] private static extern nint write(int fd, void* buf, nuint count);
    [DllImport("libc")] private static extern nint read(int fd, void* buf, nuint count);
    [DllImport("libc")] private static extern int close(int fd);
}
