using FloatingMediaController.Interop;
using FloatingMediaController.Platform;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests.Linux;

public class LinuxNamesTests
{
    [Theory]
    [InlineData("/usr/lib/firefox/firefox", "firefox")]
    [InlineData("/usr/lib/firefox-esr/firefox-esr", "firefox")]
    [InlineData("/opt/google/chrome/chrome", "chrome")]
    [InlineData("google-chrome-stable", "chrome")]
    [InlineData("/usr/lib/chromium/chromium", "chromium")]
    [InlineData("chromium-browser", "chromium")]
    [InlineData("/opt/vivaldi/vivaldi-bin", "vivaldi")]
    [InlineData("/opt/microsoft/msedge/msedge", "msedge")]
    [InlineData("/usr/bin/signal-desktop", "signal")]
    [InlineData("telegram-desktop", "telegram")]
    [InlineData("teams-for-linux", "msteams")]
    [InlineData("/usr/bin/VLC", "vlc")]
    [InlineData("/snap/firefox/4848/usr/lib/firefox/firefox", "firefox")]
    [InlineData("/usr/bin/qemu-system-x86_64", "qemu-system-x86_64")]
    public void Normalize_MapsLinuxNamesToCatalogNames(string exe, string expected) =>
        Assert.Equal(expected, LinuxNames.Normalize(exe));

    [Fact]
    public void Normalize_WineUsesTheWindowsProgram() =>
        Assert.Equal("Game", LinuxNames.Normalize("/usr/bin/wine64-preloader", "Game.exe"), ignoreCase: true);

    [Fact]
    public void Normalize_InterpreterUsesCommOrAppName()
    {
        Assert.Equal("quodlibet", LinuxNames.Normalize("/usr/bin/python3.12", "quodlibet"));
        Assert.Equal("lollypop", LinuxNames.Normalize("/usr/bin/python3", "python3", "Lollypop"));
        Assert.Equal("element", LinuxNames.Normalize("/usr/lib/electron37/electron", "electron", "Element"));
    }

    [Fact]
    public void Normalize_SignalDesktopIsACallApp() =>
        Assert.Equal(SourceCategory.Call, AudioSourceCatalog.Classify(LinuxNames.Normalize("/opt/Signal/signal-desktop"), null).Category);

    [Fact]
    public void BrowserProcesses_ChromeCoversChromium()
    {
        Assert.Contains("chromium", LinuxNames.BrowserProcesses("Chrome"));
        Assert.Contains("chrome", LinuxNames.BrowserProcesses("Chrome"));
        Assert.Empty(LinuxNames.BrowserProcesses("Unknown"));
    }
}

public class ProcFsTests
{
    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-flatpak-com.spotify.Client-12345.scope", "com.spotify.Client")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-flatpak-org.mozilla.firefox-8.scope\n", "org.mozilla.firefox")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/snap.firefox.firefox-1f2e3d4c.scope", "snap.firefox")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-firefox-4321.scope", null)]
    [InlineData("0::/init.scope", null)]
    [InlineData(null, null)]
    public void SandboxAppId_FromCgroup(string? cgroup, string? expected) => Assert.Equal(expected, ProcFs.SandboxAppId(cgroup));

    [Fact]
    public void Get_ReadsThisProcess()
    {
        var me = ProcFs.Instance.Get((uint)Environment.ProcessId);
        Assert.NotNull(me);
        Assert.True(me!.ParentPid > 0);
        Assert.False(string.IsNullOrEmpty(me.Exe));
        Assert.Null(ProcFs.Instance.Get(0));
    }

    [Fact]
    public void IsSameOrDescendant_WalksUp()
    {
        var tree = new FakeTree().Add(100, 1, "/opt/google/chrome/chrome").Add(150, 100, "/opt/google/chrome/chrome").Add(160, 150, "/opt/google/chrome/chrome").Add(200, 1, "/usr/bin/vlc");
        Assert.True(tree.IsSameOrDescendant(160, 100));
        Assert.True(tree.IsSameOrDescendant(100, 100));
        Assert.False(tree.IsSameOrDescendant(200, 100));
        Assert.False(tree.IsSameOrDescendant(100, 160));
        Assert.False(tree.IsSameOrDescendant(999, 100));
    }

    [Fact]
    public void IsSameOrDescendant_RealChildProcess()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "5") { UseShellExecute = false })!;
        try
        {
            Assert.True(ProcFs.Instance.IsSameOrDescendant((uint)child.Id, (uint)Environment.ProcessId));
            Assert.False(ProcFs.Instance.IsSameOrDescendant((uint)Environment.ProcessId, (uint)child.Id));
        }
        finally
        {
            child.Kill();
        }
    }
}

public unsafe class PulseVolumeTests
{
    private static PaCVolume Volume(params double[] percents)
    {
        var v = new PaCVolume { Channels = (byte)percents.Length };
        for (var i = 0; i < percents.Length; i++)
            v.Values[i] = (uint)Math.Round(percents[i] / 100 * Pa.VolumeNorm);
        return v;
    }

    private static double Percent(PaCVolume v, int channel) => Math.Round(v.Values[channel] * 100.0 / Pa.VolumeNorm, 1);

    [Fact]
    public void Scaled_KeepsTheBalance()
    {
        // Verified on PipeWire in Phase 0: 80 %/40 % set to 50 % gives 50 %/25 %.
        var v = Pa.Scaled(Volume(80, 40), 0.5);
        Assert.Equal(50, Percent(v, 0));
        Assert.Equal(25, Percent(v, 1));
    }

    [Fact]
    public void Scaled_FromSilenceSetsEveryChannel()
    {
        var v = Pa.Scaled(Volume(0, 0), 0.3);
        Assert.Equal(30, Percent(v, 0));
        Assert.Equal(30, Percent(v, 1));
    }

    [Fact]
    public void Scaled_ToZeroAndClamped()
    {
        Assert.Equal(0, Percent(Pa.Scaled(Volume(70, 35), 0), 1));
        Assert.Equal(100, Percent(Pa.Scaled(Volume(50, 50), 1.7), 0));
    }

    [Fact]
    public void ToLevel_BoostedShowsAsFull()
    {
        Assert.Equal(1f, Pa.ToLevel(Pa.VolumeNorm * 3 / 2));
        Assert.Equal(0.5f, Pa.ToLevel(Pa.VolumeNorm / 2), 3);
    }
}
