using System.Diagnostics;
using Avalonia.Input;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using Xunit;

namespace FloatingMediaController.Tests.App;

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+M", "Ctrl+Alt+M", "CTRL+ALT+m")]
    [InlineData("ctrl + shift + f5", "Ctrl+Shift+F5", "CTRL+SHIFT+F5")]
    [InlineData("Win+Alt+Space", "Alt+Super+Space", "ALT+LOGO+space")]
    [InlineData("Ctrl+Alt+D5", "Ctrl+Alt+5", "CTRL+ALT+5")] // a Windows key name
    [InlineData("Ctrl+Alt+Next", "Ctrl+Alt+PageDown", "CTRL+ALT+Next")]
    [InlineData("Ctrl+Alt+NumPad3", "Ctrl+Alt+Num3", "CTRL+ALT+KP_3")]
    [InlineData("MediaPlayPause", "MediaPlayPause", "XF86AudioPlay")]
    public void Parse_ReadsTheWindowsFormat(string text, string normalized, string portal)
    {
        var hotkey = Hotkey.Parse(text);
        Assert.NotNull(hotkey);
        Assert.Equal(normalized, hotkey.Value.ToString());
        Assert.Equal(portal, hotkey.Value.PortalTrigger);
        Assert.Equal(hotkey, Hotkey.Parse(hotkey.Value.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+M+N")]
    [InlineData("Ctrl+Bogus")]
    public void Parse_RejectsWhatIsNotAShortcut(string text) => Assert.Null(Hotkey.Parse(text));

    [Fact]
    public void Keysyms_AreTheX11Ones()
    {
        Assert.Equal(0x6Du, Hotkey.Parse("Ctrl+Alt+M")!.Value.Keysym);
        Assert.Equal(0xFFBEu, Hotkey.Parse("Ctrl+F1")!.Value.Keysym);
        Assert.Equal(0xFFD5u, Hotkey.Parse("F24")!.Value.Keysym);
        Assert.Equal(0xFF0Du, Hotkey.Parse("Ctrl+Enter")!.Value.Keysym);
    }

    [Theory]
    [InlineData("Ctrl+Alt+M", null)]
    [InlineData("F13", null)]
    [InlineData("MediaPlayPause", null)]
    [InlineData("M", "Use Ctrl")]
    [InlineData("Shift+M", "Use Ctrl")]
    [InlineData("Alt+Tab", "reserved")]
    [InlineData("Ctrl+Alt+Delete", "reserved")]
    [InlineData("Ctrl+Alt+F2", "reserved")]
    public void Validate_KeepsTheWindowsRules(string text, string? problem)
    {
        var error = Hotkey.Parse(text)!.Value.Validate();
        if (problem is null)
            Assert.Null(error);
        else
            Assert.Contains(problem, error);
    }

    [Fact]
    public void FromKeyPress_UsesTheSameNames()
    {
        Assert.Equal("Ctrl+Alt+M", Hotkey.FromKeyPress(Key.M, KeyModifiers.Control | KeyModifiers.Alt).ToString());
        Assert.Equal("Shift+Super+7", Hotkey.FromKeyPress(Key.D7, KeyModifiers.Shift | KeyModifiers.Meta).ToString());
        Assert.Equal("Ctrl+F11", Hotkey.FromKeyPress(Key.F11, KeyModifiers.Control).ToString());
        Assert.Null(Hotkey.FromKeyPress(Key.CapsLock, KeyModifiers.Control));
        Assert.Equal("Ctrl+Alt+", Hotkey.HeldText(KeyModifiers.Control | KeyModifiers.Alt));
    }
}

/// <summary>The X11 key grab against a private Xvfb server; skipped where Xvfb (or xdotool, for key presses) is missing.</summary>
public sealed class XcbHotkeyTests : IDisposable
{
    private readonly Process? _xvfb;
    private readonly string? _previousDisplay = Environment.GetEnvironmentVariable("DISPLAY");
    private readonly string _display = ":" + (90 + Environment.ProcessId % 9);

    public XcbHotkeyTests()
    {
        if (OnPath("Xvfb") is not { } xvfb)
            return;
        _xvfb = Process.Start(new ProcessStartInfo(xvfb, $"{_display} -screen 0 640x480x24 -nolisten tcp") { RedirectStandardError = true, RedirectStandardOutput = true });
        for (var i = 0; i < 50 && !File.Exists($"/tmp/.X11-unix/X{_display[1..]}"); i++)
            Thread.Sleep(100);
    }

    [Fact]
    public async Task Grab_FiresOnce_AndASecondClientIsRefused()
    {
        if (_xvfb is null)
            return; // no Xvfb here

        Environment.SetEnvironmentVariable("DISPLAY", _display);
        // Xvfb takes a moment to accept connections.
        XcbHotkey? first = null;
        for (var i = 0; i < 50 && (first = XcbHotkey.TryCreate()) is null; i++)
            await Task.Delay(100);
        using var firstOwner = first;
        using var second = XcbHotkey.TryCreate();
        Assert.NotNull(first);
        Assert.NotNull(second);

        var key = Hotkey.Parse("Ctrl+Alt+M");
        Assert.Null(await first.SetAsync(key));
        Assert.Contains("already used", await second.SetAsync(key));
        Assert.Null(await second.SetAsync(Hotkey.Parse("Ctrl+Alt+N")));

        if (OnPath("xdotool") is not { } xdotool)
            return;

        var presses = 0;
        first.Pressed += () => Interlocked.Increment(ref presses);
        Run(xdotool, "key ctrl+alt+m");
        await WaitFor(() => presses == 1);

        // Num Lock on: still the same shortcut.
        Run(xdotool, "key Num_Lock");
        Run(xdotool, "key ctrl+alt+m");
        await WaitFor(() => presses == 2);
        Run(xdotool, "key Num_Lock");

        // Released: no longer fires.
        Assert.Null(await first.SetAsync(null));
        Run(xdotool, "key ctrl+alt+m");
        await Task.Delay(400);
        Assert.Equal(2, presses);
    }

    private void Run(string file, string args)
    {
        var p = Process.Start(new ProcessStartInfo(file, args) { Environment = { ["DISPLAY"] = _display } })!;
        p.WaitForExit();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 40 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    private static string? OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DISPLAY", _previousDisplay);
        if (_xvfb is { HasExited: false })
        {
            _xvfb.Kill();
            _xvfb.WaitForExit();
        }

        _xvfb?.Dispose();
    }
}
