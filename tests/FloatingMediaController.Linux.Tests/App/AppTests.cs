using System.Text.Json;
using Avalonia.Media;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using FloatingMediaController.Tests.Linux;
using FloatingMediaController.ViewModels;
using Xunit;

namespace FloatingMediaController.Tests.App;

public class DesktopEnvironmentTests
{
    private static DesktopEnvironment Detect(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value);
        return DesktopEnvironment.Detect(name => map.GetValueOrDefault(name));
    }

    [Fact]
    public void GnomeOnWayland_WithXWayland()
    {
        var d = Detect(("XDG_SESSION_TYPE", "wayland"), ("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0"), ("XDG_CURRENT_DESKTOP", "ubuntu:GNOME"));
        Assert.Equal("wayland", d.SessionType);
        Assert.True(d.XWayland);
        Assert.True(d.Is("GNOME"));
        Assert.False(d.IsTiling);
    }

    [Theory]
    [InlineData("HYPRLAND_INSTANCE_SIGNATURE", "hyprland")]
    [InlineData("SWAYSOCK", "sway")]
    [InlineData("NIRI_SOCKET", "niri")]
    [InlineData("I3SOCK", "i3")]
    public void TilingCompositors_AreRecognised(string variable, string compositor)
    {
        var d = Detect((variable, "x"), ("WAYLAND_DISPLAY", "wayland-1"));
        Assert.Equal(compositor, d.Compositor);
        Assert.True(d.IsTiling);
        var caps = new PlatformCapabilities(d, hasTray: true, hasCompositor: true);
        Assert.False(caps.CanMinimize);
        Assert.False(caps.CanAutostart);
    }

    [Fact]
    public void PlainX11_FromDisplayOnly()
    {
        var d = Detect(("DISPLAY", ":1"), ("DESKTOP_SESSION", "xfce"));
        Assert.Equal("x11", d.SessionType);
        Assert.Equal("xfce", d.Desktop);
        Assert.False(d.XWayland);
        var caps = new PlatformCapabilities(d, hasTray: false, hasCompositor: false);
        Assert.True(caps.CanMinimize);
        Assert.True(caps.CanAutostart);
    }
}

public class XdgAutostartTests
{
    [Theory]
    [InlineData("/usr/bin/floating-media-controller", "/usr/bin/floating-media-controller")]
    [InlineData("/home/a b/app", "\"/home/a b/app\"")]
    [InlineData("/opt/$x/100%", "\"/opt/\\\\$x/100%%\"")]
    [InlineData("/opt/a\"b", "\"/opt/a\\\\\"b\"")]
    public void Quote_FollowsTheDesktopEntrySpec(string path, string expected) => Assert.Equal(expected, XdgAutostart.Quote(path));

    [Fact]
    public void Executable_IsTheAppImage_WhenRunFromOne()
    {
        var env = new Dictionary<string, string?> { ["APPIMAGE"] = "/home/me/fmc.AppImage", ["PATH"] = "/usr/bin" };
        Assert.Equal("/home/me/fmc.AppImage", XdgAutostart.Executable(k => env.GetValueOrDefault(k), "/tmp/.mount_x/usr/bin/app"));
    }

    [Fact]
    public void Executable_IsTheCommandName_WhenPathLinksToThisBinary()
    {
        // As the deb, rpm and AUR packages install it: /usr/bin/floating-media-controller → ../lib/…/floating-media-controller.
        using var dir = new TempDir();
        var binary = dir.Touch("lib/floating-media-controller/floating-media-controller");
        Directory.CreateDirectory(Path.Combine(dir.Path, "bin"));
        File.CreateSymbolicLink(Path.Combine(dir.Path, "bin", XdgAutostart.CommandName), "../lib/floating-media-controller/floating-media-controller");
        var env = new Dictionary<string, string?> { ["PATH"] = "/nonexistent:" + Path.Combine(dir.Path, "bin") };

        Assert.Equal(XdgAutostart.CommandName, XdgAutostart.Executable(k => env.GetValueOrDefault(k), binary));
    }

    [Fact]
    public void Executable_IsThePath_WhenTheCommandOnPathIsAnotherBinary()
    {
        using var dir = new TempDir();
        var binary = dir.Touch("unpacked/floating-media-controller");
        dir.Touch("bin/" + XdgAutostart.CommandName); // an installed package, while running an unpacked tarball
        var env = new Dictionary<string, string?> { ["PATH"] = Path.Combine(dir.Path, "bin") };

        Assert.Equal(binary, XdgAutostart.Executable(k => env.GetValueOrDefault(k), binary));
    }

    [Fact]
    public void Entry_UsesTheInstalledIcon() =>
        Assert.Contains("Icon=io.github.sarthak_panda.FloatingMediaController\n", XdgAutostart.Entry("x"));

    [Fact]
    public void SetEnabled_WritesAndRemovesTheEntry()
    {
        using var dir = new TempDir();
        Assert.False(XdgAutostart.IsEnabled(dir.Path));

        XdgAutostart.SetEnabled(true, "/home/me/My Apps/fmc.AppImage", dir.Path);
        Assert.True(XdgAutostart.IsEnabled(dir.Path));
        var text = File.ReadAllText(XdgAutostart.FilePath(dir.Path));
        Assert.Contains("Exec=\"/home/me/My Apps/fmc.AppImage\"\n", text);
        Assert.StartsWith("[Desktop Entry]\n", text);

        XdgAutostart.SetEnabled(false, configHome: dir.Path);
        Assert.False(File.Exists(XdgAutostart.FilePath(dir.Path)));
    }

    [Theory]
    [InlineData("Hidden=true")]
    [InlineData("X-GNOME-Autostart-enabled=false")]
    public void SwitchedOffByTheDesktop_IsHonoured(string line)
    {
        using var dir = new TempDir();
        dir.Write("autostart/" + XdgAutostart.FileName, XdgAutostart.Entry("/usr/bin/fmc").Replace("X-GNOME-Autostart-enabled=true\n", "") + line + "\n");
        Assert.False(XdgAutostart.IsEnabled(dir.Path));
    }
}

public class ThemeAndSettingsTests
{
    [Fact]
    public void Themes_AreTheWindowsSeven()
    {
        Assert.Equal(new[] { "Midnight", "Ocean", "Forest", "Sunset", "Rose", "Violet", "Light" }, ThemeService.All.Select(t => t.Name));
        Assert.Equal("Midnight", ThemeService.Find("nope").Name);
        Assert.Equal("Rose", ThemeService.Find("rose").Name);
    }

    [Fact]
    public void BrushColors_MatchTheWindowsValues()
    {
        var midnight = ThemeService.BrushColors(ThemeService.Find("Midnight"));
        Assert.Equal(Color.FromArgb(0xCC, 0x18, 0x18, 0x1B), midnight["PanelBrush"]);
        Assert.Equal(Color.FromRgb(0x60, 0xCD, 0xFF), midnight["AccentBrush"]);
        Assert.Equal(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), midnight["PanelBorderBrush"]);

        var light = ThemeService.BrushColors(ThemeService.Find("Light"));
        Assert.Equal(0xE6, light["PanelBrush"].A);
        Assert.Equal(Colors.White, light["KnobBrush"]);
    }

    [Fact]
    public void BrushColors_AreOpaqueWithoutACompositor()
    {
        var colors = ThemeService.BrushColors(ThemeService.Find("Ocean"), translucent: false);
        Assert.Equal(0xFF, colors["PanelBrush"].A);
        Assert.Equal(0xFF, colors["MenuBrush"].A);
    }

    [Fact]
    public void Settings_RoundTripAndClamp()
    {
        using var dir = new TempDir();
        var fresh = SettingsService.Load(dir.Path);
        Assert.True(fresh.Current.IsPinned);
        Assert.Equal(47321, fresh.Current.BridgePort);
        Assert.Null(fresh.Current.CloseToTray);

        fresh.Current.Theme = "Violet";
        fresh.Current.Opacity = 0.7;
        fresh.Current.CloseToTray = false;
        fresh.Save();
        var again = SettingsService.Load(dir.Path);
        Assert.Equal("Violet", again.Current.Theme);
        Assert.Equal(0.7, again.Current.Opacity);
        Assert.False(again.Current.CloseToTray);

        dir.Write("settings.json", "{ \"BridgePort\": 80, \"Opacity\": 0.05, \"Theme\": \"Neon\" }");
        var clamped = SettingsService.Load(dir.Path).Current;
        Assert.Equal(47321, clamped.BridgePort);
        Assert.Equal(0.3, clamped.Opacity);
        Assert.Equal("Midnight", clamped.Theme);
    }

    [Fact]
    public void Settings_BrokenFile_GivesDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", "{ not json");
        Assert.Equal("Midnight", SettingsService.Load(dir.Path).Current.Theme);
    }
}

public class BridgeCommandTests
{
    [Fact]
    public void Command_HasTheWindowsShape()
    {
        var plain = MainViewModel.Command("pauseAll");
        Assert.Equal("{\"action\":\"pauseAll\"}", plain.GetRawText());

        var seek = MainViewModel.Command("seek", 42, w => w.WriteNumber("time", 12.5));
        Assert.Equal(JsonValueKind.Object, seek.ValueKind);
        Assert.Equal("seek", seek.GetProperty("action").GetString());
        Assert.Equal(42, seek.GetProperty("tabId").GetInt64());
        Assert.Equal(12.5, seek.GetProperty("time").GetDouble());
    }
}

public class TilingHintTests
{
    [Theory]
    [InlineData("hyprland", "exec-once = ")]
    [InlineData("sway", "exec ")]
    [InlineData("i3", "exec --no-startup-id ")]
    [InlineData("niri", "spawn-at-startup \"")]
    public void TilingCompositors_GetTheirAutostartLine(string compositor, string expected)
    {
        using var dir = new TempDir();
        var platform = new PlatformCapabilities(new DesktopEnvironment("wayland", "unknown", compositor, true), hasTray: true, hasCompositor: true);
        var vm = new MainViewModel(SettingsService.Load(dir.Path), platform);
        Assert.False(vm.CanAutostart);
        Assert.True(vm.HasAutostartHint);
        Assert.Contains(expected, vm.AutostartHint);
    }

    [Fact]
    public void FullDesktops_UseTheSwitch()
    {
        using var dir = new TempDir();
        var vm = new MainViewModel(SettingsService.Load(dir.Path), PlatformCapabilities.Unknown);
        Assert.True(vm.CanAutostart);
        Assert.False(vm.HasAutostartHint);
    }
}
