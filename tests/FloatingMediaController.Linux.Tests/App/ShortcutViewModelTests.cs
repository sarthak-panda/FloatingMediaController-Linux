using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using FloatingMediaController.Tests.Linux;
using FloatingMediaController.ViewModels;
using Xunit;

namespace FloatingMediaController.Tests.App;

/// <summary>A shortcut backend that refuses some keys, as a desktop or another app would.</summary>
internal sealed class FakeShortcut(bool choosesKey) : IGlobalShortcut
{
    public HashSet<string> Taken { get; } = new();
    public List<string?> Calls { get; } = new();
    public string? Desktop { get; set; }
    public Hotkey? Bound { get; private set; }

    public string Name => "fake";
    public bool ChoosesKeyItself => choosesKey;
    public string? ActiveTrigger => Desktop;
    public event Action? Pressed { add { } remove { } }
    public event Action? Changed { add { } remove { } }

    public Task<string?> SetAsync(Hotkey? hotkey)
    {
        Calls.Add(hotkey?.ToString());
        if (hotkey is { } k && Taken.Contains(k.ToString()))
            return Task.FromResult<string?>($"{k} is already used by another app.");
        Bound = hotkey;
        return Task.FromResult<string?>(null);
    }

    public Task ConfigureAsync() => Task.CompletedTask;
    public void Dispose() { }
}

public class ShortcutViewModelTests
{
    private static (MainViewModel Vm, SettingsService Settings, TempDir Dir) Create(string hotkey = Hotkey.Default)
    {
        var dir = new TempDir();
        var settings = SettingsService.Load(dir.Path);
        settings.Current.Hotkey = hotkey;
        return (new MainViewModel(settings, PlatformCapabilities.Unknown), settings, dir);
    }

    [Fact]
    public async Task Attach_BindsTheSavedShortcut()
    {
        var (vm, _, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: true);
        await vm.AttachShortcutAsync(backend);
        Assert.True(vm.HasShortcut);
        Assert.Equal("Ctrl+Alt+M", backend.Bound.ToString());
        Assert.Equal("Active everywhere: Ctrl+Alt+M", vm.HotkeyStatus);
        Assert.False(vm.HotkeyFailed);
    }

    [Fact]
    public async Task Attach_ReportsABrokenSetting()
    {
        var (vm, _, dir) = Create("Ctrl+Bogus");
        using var _d = dir;
        await vm.AttachShortcutAsync(new FakeShortcut(true));
        Assert.True(vm.HotkeyFailed);
        Assert.Contains("not a valid shortcut", vm.HotkeyStatus);
    }

    [Fact]
    public async Task Recording_ReleasesTheGrab_AndATakenKeyKeepsThePreviousOne()
    {
        var (vm, settings, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: true);
        backend.Taken.Add("Ctrl+Alt+K");
        await vm.AttachShortcutAsync(backend);

        await vm.BeginHotkeyCaptureAsync();
        Assert.Null(backend.Bound); // released while recording, or pressing it would fire
        Assert.True(vm.IsRecordingHotkey);

        await vm.EndHotkeyCaptureAsync(Hotkey.Parse("Ctrl+Alt+K"));
        Assert.False(vm.IsRecordingHotkey);
        Assert.True(vm.HotkeyFailed);
        Assert.Contains("already used", vm.HotkeyStatus);
        Assert.Contains("Kept Ctrl+Alt+M", vm.HotkeyStatus);
        Assert.Equal("Ctrl+Alt+M", backend.Bound.ToString());
        Assert.Equal("Ctrl+Alt+M", settings.Current.Hotkey);
    }

    [Fact]
    public async Task Recording_AValidKey_IsSaved_AndCancelRestores()
    {
        var (vm, settings, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: true);
        await vm.AttachShortcutAsync(backend);

        await vm.BeginHotkeyCaptureAsync();
        await vm.EndHotkeyCaptureAsync(Hotkey.Parse("Ctrl+Shift+F9"));
        Assert.Equal("Ctrl+Shift+F9", settings.Current.Hotkey);
        Assert.Equal("Ctrl+Shift+F9", vm.HotkeyText);

        await vm.BeginHotkeyCaptureAsync();
        await vm.EndHotkeyCaptureAsync(null); // Esc
        Assert.Equal("Ctrl+Shift+F9", backend.Bound.ToString());
        Assert.False(vm.HotkeyFailed);
    }

    [Fact]
    public async Task InvalidKey_IsRefusedWithoutTouchingThePortal()
    {
        var (vm, settings, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: false);
        await vm.AttachShortcutAsync(backend);
        backend.Calls.Clear();

        await vm.BeginHotkeyCaptureAsync();
        await vm.EndHotkeyCaptureAsync(Hotkey.Parse("Shift+M"));
        Assert.Empty(backend.Calls); // the portal binding was never dropped, so nothing to put back
        Assert.True(vm.HotkeyFailed);
        Assert.Equal("Ctrl+Alt+M", settings.Current.Hotkey);
    }

    [Fact]
    public async Task Clear_UnbindsAndSaves()
    {
        var (vm, settings, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: true);
        await vm.AttachShortcutAsync(backend);
        Assert.True(await vm.TrySetHotkeyAsync(null));
        Assert.Null(backend.Bound);
        Assert.Equal(string.Empty, settings.Current.Hotkey);
        Assert.Equal("None", vm.HotkeyText);
        Assert.Equal("No shortcut set.", vm.HotkeyStatus);
    }

    [Fact]
    public async Task TheDesktopsChoice_IsShown()
    {
        var (vm, _, dir) = Create();
        using var _d = dir;
        var backend = new FakeShortcut(choosesKey: false) { Desktop = "Meta+Shift+P" };
        await vm.AttachShortcutAsync(backend);
        Assert.Equal("Meta+Shift+P", vm.HotkeyText);
        Assert.Contains("your desktop's choice", vm.HotkeyStatus);

        backend.Desktop = "Ctrl+Alt+M";
        await vm.TrySetHotkeyAsync(Hotkey.Parse("Ctrl+Alt+M"));
        Assert.Equal("Active everywhere: Ctrl+Alt+M", vm.HotkeyStatus);
    }

    [Fact]
    public async Task NoBackend_ShowsTheCommandInstead()
    {
        var (vm, _, dir) = Create();
        using var _d = dir;
        await vm.AttachShortcutAsync(null);
        Assert.False(vm.HasShortcut);
        Assert.EndsWith(" --toggle", vm.ToggleCommand);
    }
}
