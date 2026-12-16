using Avalonia.Input;

namespace FloatingMediaController.Infrastructure;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Super = 8,
}

/// <summary>
/// A global keyboard shortcut such as Ctrl+Alt+M, as stored in settings.json: the main repository's format, so a
/// settings file means the same on both. "Win" is read as Super (and written as Super).
/// </summary>
public readonly record struct Hotkey(HotkeyModifiers Modifiers, string Key)
{
    public const string Default = "Ctrl+Alt+M";

    /// <summary>The X11 keysym of the key.</summary>
    public uint Keysym => Keys.TryGetValue(Key, out var k) ? k.Keysym : 0;

    /// <summary>
    /// The trigger in the XDG shortcuts format the GlobalShortcuts portal takes as preferred_trigger:
    /// "CTRL+ALT+m" (modifiers, then the xkb keysym name).
    /// </summary>
    public string PortalTrigger
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("CTRL");
            if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("ALT");
            if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("SHIFT");
            if (Modifiers.HasFlag(HotkeyModifiers.Super)) parts.Add("LOGO");
            parts.Add(Keys.TryGetValue(Key, out var k) ? k.XkbName : Key);
            return string.Join("+", parts);
        }
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Super)) parts.Add("Super");
        parts.Add(Key);
        return string.Join("+", parts);
    }

    /// <summary>Parses "Ctrl+Alt+M" (case-insensitive). Null for empty or unknown text.</summary>
    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var mods = HotkeyModifiers.None;
        string? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= HotkeyModifiers.Ctrl; break;
                case "alt": mods |= HotkeyModifiers.Alt; break;
                case "shift": mods |= HotkeyModifiers.Shift; break;
                case "win" or "windows" or "super" or "meta" or "logo": mods |= HotkeyModifiers.Super; break;
                default:
                    if (key is not null || CanonicalKey(raw) is not { } k)
                        return null;
                    key = k;
                    break;
            }
        }

        return key is null ? null : new Hotkey(mods, key);
    }

    /// <summary>
    /// Why this combination can't be a global shortcut, or null if it can. As on Windows, a plain key (or
    /// Shift+key) would swallow ordinary typing in every app, so Ctrl, Alt or Super is required, except for
    /// F13–F24 and the media keys.
    /// </summary>
    public string? Validate()
    {
        if (!Keys.ContainsKey(Key))
            return $"{Key} can't be used in a shortcut.";

        var hasCore = (Modifiers & (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Super)) != 0;
        if (!hasCore && !IsStandaloneKey(Key))
            return "Use Ctrl, Alt or Super with the key, so the shortcut doesn't block normal typing.";

        if (Key == "Tab" && Modifiers == HotkeyModifiers.Alt ||
            Key == "Delete" && Modifiers == (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt) ||
            Key is "Backspace" && Modifiers == (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt) ||
            Key.StartsWith('F') && Key.Length <= 3 && Modifiers == (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt) && int.TryParse(Key[1..], out var n) && n <= 12)
            return $"{this} is reserved by the desktop.";

        return null;
    }

    /// <summary>A key press in the settings panel, as a shortcut; null for keys a shortcut can't use.</summary>
    public static Hotkey? FromKeyPress(Key key, KeyModifiers modifiers)
    {
        var name = KeyName(key);
        if (name is null)
            return null;

        var mods = HotkeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) mods |= HotkeyModifiers.Ctrl;
        if (modifiers.HasFlag(KeyModifiers.Alt)) mods |= HotkeyModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Shift)) mods |= HotkeyModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Meta)) mods |= HotkeyModifiers.Super;
        return new Hotkey(mods, name);
    }

    /// <summary>The modifiers held, as text for the settings panel while recording ("Ctrl+Alt+").</summary>
    public static string HeldText(KeyModifiers modifiers) =>
        (modifiers.HasFlag(KeyModifiers.Control) ? "Ctrl+" : "") + (modifiers.HasFlag(KeyModifiers.Alt) ? "Alt+" : "") +
        (modifiers.HasFlag(KeyModifiers.Shift) ? "Shift+" : "") + (modifiers.HasFlag(KeyModifiers.Meta) ? "Super+" : "");

    public static bool IsModifierKey(Key key) => key is Avalonia.Input.Key.LeftCtrl or Avalonia.Input.Key.RightCtrl or
        Avalonia.Input.Key.LeftAlt or Avalonia.Input.Key.RightAlt or Avalonia.Input.Key.LeftShift or Avalonia.Input.Key.RightShift or
        Avalonia.Input.Key.LWin or Avalonia.Input.Key.RWin or Avalonia.Input.Key.System;

    private static bool IsStandaloneKey(string key) =>
        key.StartsWith("Media", StringComparison.Ordinal) || key.StartsWith("Volume", StringComparison.Ordinal) ||
        key.StartsWith('F') && int.TryParse(key[1..], out var n) && n is >= 13 and <= 24;

    /// <summary>The shortcut name of an Avalonia key (the same names the Windows app writes), or null.</summary>
    internal static string? KeyName(Key key) => key switch
    {
        >= Avalonia.Input.Key.A and <= Avalonia.Input.Key.Z => ((char)('A' + (key - Avalonia.Input.Key.A))).ToString(),
        >= Avalonia.Input.Key.D0 and <= Avalonia.Input.Key.D9 => ((char)('0' + (key - Avalonia.Input.Key.D0))).ToString(),
        >= Avalonia.Input.Key.NumPad0 and <= Avalonia.Input.Key.NumPad9 => "Num" + (key - Avalonia.Input.Key.NumPad0),
        >= Avalonia.Input.Key.F1 and <= Avalonia.Input.Key.F24 => "F" + (key - Avalonia.Input.Key.F1 + 1),
        Avalonia.Input.Key.OemPlus => "Plus",
        Avalonia.Input.Key.OemMinus => "Minus",
        Avalonia.Input.Key.OemComma => "Comma",
        Avalonia.Input.Key.OemPeriod => "Period",
        Avalonia.Input.Key.OemQuestion => "Slash",
        Avalonia.Input.Key.OemTilde => "Backtick",
        Avalonia.Input.Key.OemPipe or Avalonia.Input.Key.OemBackslash => "Backslash",
        Avalonia.Input.Key.PageDown => "PageDown",
        Avalonia.Input.Key.PageUp => "PageUp",
        Avalonia.Input.Key.Enter => "Enter",
        Avalonia.Input.Key.Space => "Space",
        Avalonia.Input.Key.Tab => "Tab",
        Avalonia.Input.Key.Back => "Backspace",
        Avalonia.Input.Key.Insert => "Insert",
        Avalonia.Input.Key.Delete => "Delete",
        Avalonia.Input.Key.Home => "Home",
        Avalonia.Input.Key.End => "End",
        Avalonia.Input.Key.Up => "Up",
        Avalonia.Input.Key.Down => "Down",
        Avalonia.Input.Key.Left => "Left",
        Avalonia.Input.Key.Right => "Right",
        Avalonia.Input.Key.Pause => "Pause",
        Avalonia.Input.Key.MediaPlayPause => "MediaPlayPause",
        Avalonia.Input.Key.MediaNextTrack => "MediaNextTrack",
        Avalonia.Input.Key.MediaPreviousTrack => "MediaPreviousTrack",
        Avalonia.Input.Key.MediaStop => "MediaStop",
        Avalonia.Input.Key.VolumeMute => "VolumeMute",
        _ => null,
    };

    private static string? CanonicalKey(string text)
    {
        if (Keys.ContainsKey(text))
            return Keys.Keys.First(k => string.Equals(k, text, StringComparison.OrdinalIgnoreCase));

        // Windows names for the same keys (Key.Next, Key.Return, Key.Back, Key.D5…).
        return text.ToLowerInvariant() switch
        {
            "next" => "PageDown",
            "prior" => "PageUp",
            "return" => "Enter",
            "back" => "Backspace",
            "oem2" => "Slash",
            "oem3" => "Backtick",
            "oem5" => "Backslash",
            "oemplus" => "Plus",
            "oemminus" => "Minus",
            "oemcomma" => "Comma",
            "oemperiod" => "Period",
            "numpad0" or "numpad1" or "numpad2" or "numpad3" or "numpad4" or "numpad5" or "numpad6" or "numpad7" or "numpad8" or "numpad9" => "Num" + text[^1],
            _ when text.Length == 2 && (text[0] is 'd' or 'D') && char.IsDigit(text[1]) => text[1].ToString(),
            _ => null,
        };
    }

    /// <summary>Every key a shortcut can use: its name, X11 keysym and xkb keysym name.</summary>
    private static readonly Dictionary<string, (uint Keysym, string XkbName)> Keys = BuildKeys();

    private static Dictionary<string, (uint, string)> BuildKeys()
    {
        var keys = new Dictionary<string, (uint, string)>(StringComparer.OrdinalIgnoreCase);
        for (var c = 'A'; c <= 'Z'; c++)
            keys[c.ToString()] = ((uint)char.ToLowerInvariant(c), char.ToLowerInvariant(c).ToString());
        for (var d = 0; d <= 9; d++)
        {
            keys[d.ToString()] = ((uint)('0' + d), d.ToString());
            keys["Num" + d] = (0xFFB0u + (uint)d, "KP_" + d);
        }

        for (var f = 1; f <= 24; f++)
            keys["F" + f] = (0xFFBDu + (uint)f, "F" + f);

        keys["Plus"] = (0x3D, "equal"); // the key with + on it, as on Windows (VK_OEM_PLUS)
        keys["Minus"] = (0x2D, "minus");
        keys["Comma"] = (0x2C, "comma");
        keys["Period"] = (0x2E, "period");
        keys["Slash"] = (0x2F, "slash");
        keys["Backtick"] = (0x60, "grave");
        keys["Backslash"] = (0x5C, "backslash");
        keys["Space"] = (0x20, "space");
        keys["Enter"] = (0xFF0D, "Return");
        keys["Tab"] = (0xFF09, "Tab");
        keys["Backspace"] = (0xFF08, "BackSpace");
        keys["Insert"] = (0xFF63, "Insert");
        keys["Delete"] = (0xFFFF, "Delete");
        keys["Home"] = (0xFF50, "Home");
        keys["End"] = (0xFF57, "End");
        keys["PageUp"] = (0xFF55, "Prior");
        keys["PageDown"] = (0xFF56, "Next");
        keys["Left"] = (0xFF51, "Left");
        keys["Up"] = (0xFF52, "Up");
        keys["Right"] = (0xFF53, "Right");
        keys["Down"] = (0xFF54, "Down");
        keys["Pause"] = (0xFF13, "Pause");
        keys["MediaPlayPause"] = (0x1008FF14, "XF86AudioPlay");
        keys["MediaNextTrack"] = (0x1008FF17, "XF86AudioNext");
        keys["MediaPreviousTrack"] = (0x1008FF16, "XF86AudioPrev");
        keys["MediaStop"] = (0x1008FF15, "XF86AudioStop");
        keys["VolumeMute"] = (0x1008FF12, "XF86AudioMute");
        return keys;
    }
}
