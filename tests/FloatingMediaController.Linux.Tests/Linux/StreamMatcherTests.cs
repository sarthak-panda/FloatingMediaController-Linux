using FloatingMediaController.Services;
using Xunit;
using static FloatingMediaController.Tests.Linux.Fixtures;

namespace FloatingMediaController.Tests.Linux;

/// <summary>Fixtures modeled on what real systems report (pactl list sink-inputs, busctl, /proc).</summary>
public class StreamMatcherTests
{
    [Fact]
    public void Chrome_AudioFromItsAudioServiceChild()
    {
        // Chrome's browser process owns the MPRIS name; its audio comes from the "audio service" utility process.
        var tree = new FakeTree().Add(4000, 1, "/opt/google/chrome/chrome").Add(4100, 4000, "/opt/google/chrome/chrome").Add(4200, 4100, "/opt/google/chrome/chrome")
            .Add(5000, 1, "/usr/bin/paplay");
        var streams = new[] { Stream(4200, "chrome"), Stream(5000, "paplay") };
        var matched = StreamMatcher.Match(Player("chromium.instance4000", 4000, "chrome", "chrome"), streams, tree);
        Assert.Equal(new uint[] { 4200 }, matched.Select(s => s.ProcessId));
    }

    [Fact]
    public void Firefox_SameProcess()
    {
        var tree = new FakeTree().Add(3000, 1, "/usr/lib/firefox/firefox");
        var matched = StreamMatcher.Match(Player("firefox.instance_1_23", 3000, "firefox", "firefox"), new[] { Stream(3000, "firefox") }, tree);
        Assert.Single(matched);
    }

    [Fact]
    public void FlatpakSpotify_MatchedThroughTheSandboxNotTheProxy()
    {
        // The MPRIS owner is the sandbox's xdg-dbus-proxy (ProcessName null); the stream carries the portal app id.
        var tree = new FakeTree().Add(6001, 6000, "/usr/bin/xdg-dbus-proxy", "com.spotify.Client").Add(6100, 6000, "/app/extra/share/spotify/spotify", "com.spotify.Client");
        var player = Player("spotify", 6001, null, "spotify", sandbox: "com.spotify.Client", desktop: "com.spotify.Client");
        var streams = new[] { Stream(6100, "spotify", sandbox: "com.spotify.Client"), Stream(7000, "spotify") };
        var matched = StreamMatcher.Match(player, streams, tree);
        Assert.Equal(new uint[] { 6100 }, matched.Select(s => s.ProcessId));
    }

    [Fact]
    public void Rhythmbox_ByDesktopId()
    {
        // No usable PID relation (unverified stream PID), but the icon name is the .desktop id.
        var player = Player("rhythmbox", 8000, "rhythmbox", "rhythmbox", desktop: "org.gnome.Rhythmbox3");
        var streams = new[] { Stream(42, "rhythmbox", icon: "org.gnome.Rhythmbox3", verified: false), Stream(43, "totem", icon: "org.gnome.Totem", verified: false) };
        var matched = StreamMatcher.Match(player, streams, new FakeTree());
        Assert.Equal(new uint[] { 42 }, matched.Select(s => s.ProcessId));
    }

    [Fact]
    public void ByProgramName_AsLastResort()
    {
        var matched = StreamMatcher.Match(Player("vlc", 9000, "vlc", "vlc"), new[] { Stream(9100, "vlc", verified: false), Stream(9200, "mpv", verified: false) }, new FakeTree());
        Assert.Equal(new uint[] { 9100 }, matched.Select(s => s.ProcessId));
    }

    [Fact]
    public void UnverifiedStreamPid_IsNotUsedForTheTree()
    {
        // Inside a sandbox, application.process.id is a PID in another namespace: it may be anything here.
        var tree = new FakeTree().Add(3000, 1, "/usr/lib/firefox/firefox");
        var matched = StreamMatcher.Match(Player("firefox", 3000, "firefox", "firefox"), new[] { Stream(3000, "spotify", verified: false) }, tree);
        Assert.Empty(matched);
    }

    [Fact]
    public void GenericDesktopIds_DoNotMatch()
    {
        Assert.Null(StreamMatcher.Key("com.spotify.Client"));
        Assert.Null(StreamMatcher.Key("org.example.App"));
        Assert.Equal("rhythmbox", StreamMatcher.Key("org.gnome.Rhythmbox3"));
        Assert.Equal("vlc", StreamMatcher.Key("vlc.desktop"));
        var player = Player("other", 1, "other", "other", desktop: "org.example.Client");
        Assert.Empty(StreamMatcher.Match(player, new[] { Stream(2, "something", icon: "com.spotify.Client", verified: false) }, new FakeTree()));
    }

    [Fact]
    public void ExtensionCoversChromiumAndFirefox()
    {
        Assert.True(StreamMatcher.IsCoveredByExtension(Player("chromium.instance1", 1, "chromium", "chromium"), new[] { "Chrome" }));
        Assert.True(StreamMatcher.IsCoveredByExtension(Player("firefox.instance_1_2", 1, "firefox", "firefox"), new[] { "Firefox" }));
        Assert.False(StreamMatcher.IsCoveredByExtension(Player("vlc", 1, "vlc", "vlc"), new[] { "Chrome", "Firefox" }));
        Assert.False(StreamMatcher.IsCoveredByExtension(Player("firefox.instance_1_2", 1, "firefox", "firefox"), new[] { "Chrome" }));
    }

    [Fact]
    public void BrowserStreams_ForATab()
    {
        var streams = new[] { Stream(1, "chromium"), Stream(2, "firefox"), Stream(3, "chrome") };
        Assert.Equal(new uint[] { 1, 3 }, StreamMatcher.BrowserStreams("Chrome", streams).Select(s => s.ProcessId));
        Assert.Equal(new uint[] { 2 }, StreamMatcher.BrowserStreams("Firefox", streams).Select(s => s.ProcessId));
    }
}
