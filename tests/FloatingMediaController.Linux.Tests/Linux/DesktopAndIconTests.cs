using FloatingMediaController.Platform;
using Xunit;

namespace FloatingMediaController.Tests.Linux;

public class DesktopEntriesTests
{
    private static DesktopEntries Load(TempDir user, TempDir system, string locale = "de_DE.UTF-8") =>
        new(() => new[] { user.Path, system.Path }, locale);

    [Fact]
    public void FindsByIdProgramWmClassAndSandbox()
    {
        using var user = new TempDir();
        using var system = new TempDir();
        system.Write("applications/vlc.desktop", "[Desktop Entry]\nType=Application\nName=VLC media player\nName[de]=VLC Media-Player\nIcon=vlc\nExec=/usr/bin/vlc --started-from-file %U\n");
        system.Write("applications/com.spotify.Client.desktop", "[Desktop Entry]\nType=Application\nName=Spotify\nIcon=com.spotify.Client\nExec=/usr/bin/flatpak run --branch=stable --arch=x86_64 --command=spotify --file-forwarding com.spotify.Client @@u %U @@\nX-Flatpak=com.spotify.Client\n");
        system.Write("applications/firefox_firefox.desktop", "[Desktop Entry]\nType=Application\nName=Firefox Web Browser\nIcon=/snap/firefox/current/default256.png\nExec=env BAMF_DESKTOP_FILE_HINT=/var/lib/snapd/desktop/applications/firefox_firefox.desktop /snap/bin/firefox %u\nX-SnapInstanceName=firefox\nStartupWMClass=firefox_firefox\n");
        system.Write("applications/org.gnome.Rhythmbox3.desktop", "[Desktop Entry]\nName=Rhythmbox\nIcon=org.gnome.Rhythmbox3\nExec=rhythmbox %U\n[Desktop Action Play]\nName=Play\nExec=rhythmbox-client --play\n");

        var entries = Load(user, system);
        Assert.Equal("VLC Media-Player", entries.Find(desktopId: "vlc")!.Name);
        Assert.Equal("vlc", entries.Find(programName: "/usr/bin/vlc")?.Id);
        Assert.Equal("Spotify", entries.Find(sandboxAppId: "com.spotify.Client")!.Name);
        Assert.Equal("spotify", entries.Find(sandboxAppId: "com.spotify.Client")!.Program);
        Assert.Equal("firefox_firefox", entries.Find(sandboxAppId: "snap.firefox")!.Id);
        Assert.Equal("firefox_firefox", entries.Find(wmClass: "firefox_firefox")!.Id);
        Assert.Equal("Rhythmbox", entries.Find(desktopId: "org.gnome.Rhythmbox3.desktop")!.Name); // actions' Name ignored
        Assert.Null(entries.Find(desktopId: "nope", programName: "nope"));
    }

    [Fact]
    public void UserEntriesWin_HiddenDeletes_NoDisplayOnlyById()
    {
        using var user = new TempDir();
        using var system = new TempDir();
        system.Write("applications/mpv.desktop", "[Desktop Entry]\nType=Application\nName=mpv Media Player\nExec=mpv %U\n");
        user.Write("applications/mpv.desktop", "[Desktop Entry]\nType=Application\nName=My mpv\nExec=mpv %U\n");
        system.Write("applications/totem.desktop", "[Desktop Entry]\nType=Application\nName=Videos\nExec=totem\n");
        user.Write("applications/totem.desktop", "[Desktop Entry]\nHidden=true\n");
        system.Write("applications/helper.desktop", "[Desktop Entry]\nType=Application\nName=Helper\nExec=vlc-helper\nNoDisplay=true\n");
        system.Write("applications/kde4/kmix.desktop", "[Desktop Entry]\nType=Application\nName=KMix\nExec=kmix\n");
        system.Write("applications/link.desktop", "[Desktop Entry]\nType=Link\nName=A link\nURL=https://example.org\n");

        var entries = Load(user, system, "C");
        Assert.Equal("My mpv", entries.Find(desktopId: "mpv")!.Name);
        Assert.Null(entries.Find(desktopId: "totem"));
        Assert.NotNull(entries.Find(desktopId: "helper"));
        Assert.Null(entries.Find(programName: "vlc-helper"));
        Assert.Equal("KMix", entries.Find(desktopId: "kde4-kmix")!.Name);
        Assert.Null(entries.Find(desktopId: "link"));
    }

    [Theory]
    [InlineData("env FOO=1 BAR=2 /usr/bin/vlc %U", "vlc", null)]
    [InlineData("\"/opt/My App/myapp\" --flag", "myapp", null)]
    [InlineData("/usr/bin/flatpak run --command=lollypop org.gnome.Lollypop", "lollypop", "org.gnome.Lollypop")]
    [InlineData("flatpak run org.videolan.VLC", null, "org.videolan.VLC")]
    [InlineData("/usr/bin/snap run spotify %U", "spotify", "snap.spotify")]
    public void Program_FromExec(string exec, string? program, string? sandbox) =>
        Assert.Equal((program, sandbox), DesktopEntries.Program(exec));
}

public class IconThemeTests
{
    private const string Hicolor = "[Icon Theme]\nName=Hicolor\nDirectories=16x16/apps,48x48/apps,256x256/apps,scalable/apps,48x48/actions\n" +
        "[16x16/apps]\nSize=16\nContext=Applications\nType=Threshold\n[48x48/apps]\nSize=48\nContext=Applications\nType=Threshold\n" +
        "[256x256/apps]\nSize=256\nContext=Applications\nType=Threshold\n[scalable/apps]\nSize=128\nMinSize=8\nMaxSize=512\nContext=Applications\nType=Scalable\n" +
        "[48x48/actions]\nSize=48\nContext=Actions\nType=Threshold\n";

    [Fact]
    public void ExactThenClosestSize()
    {
        using var icons = new TempDir();
        icons.Write("hicolor/index.theme", Hicolor);
        var s16 = icons.Touch("hicolor/16x16/apps/vlc.png");
        var s48 = icons.Touch("hicolor/48x48/apps/vlc.png");
        var s256 = icons.Touch("hicolor/256x256/apps/big.png");
        var theme = new IconTheme(new[] { icons.Path }, "hicolor");
        Assert.Equal(s48, theme.Find("vlc", 48));
        Assert.Equal(s48, theme.Find("vlc", 50)); // within the threshold of 48
        Assert.Equal(s16, theme.Find("vlc", 16));
        Assert.Equal(s16, theme.Find("vlc", 20)); // closest
        Assert.Equal(s256, theme.Find("big", 32)); // only one there
    }

    [Fact]
    public void ScalableSvg_AndActionsAreNotAppIcons()
    {
        using var icons = new TempDir();
        icons.Write("hicolor/index.theme", Hicolor);
        var svg = icons.Touch("hicolor/scalable/apps/org.gnome.Rhythmbox3.svg");
        icons.Touch("hicolor/48x48/actions/media-playback-start.png");
        var theme = new IconTheme(new[] { icons.Path }, "hicolor");
        Assert.Equal(svg, theme.Find("org.gnome.Rhythmbox3", 32));
        Assert.Null(theme.Find("media-playback-start", 48));
    }

    [Fact]
    public void CurrentThemeFirst_ThenInherited_ThenHicolor_ThenPixmaps()
    {
        using var icons = new TempDir();
        using var pixmaps = new TempDir();
        icons.Write("hicolor/index.theme", Hicolor);
        icons.Write("Papirus/index.theme", "[Icon Theme]\nName=Papirus\nInherits=breeze\nDirectories=48x48/apps\n[48x48/apps]\nSize=48\nContext=Applications\nType=Fixed\n");
        icons.Write("breeze/index.theme", "[Icon Theme]\nName=Breeze\nDirectories=apps/48\n[apps/48]\nSize=48\nContext=Applications\nType=Fixed\n");
        var themed = icons.Touch("Papirus/48x48/apps/vlc.svg");
        icons.Touch("hicolor/48x48/apps/vlc.png");
        var inherited = icons.Touch("breeze/apps/48/elisa.svg");
        var fallback = icons.Touch("hicolor/48x48/apps/spotify.png");
        var pixmap = pixmaps.Touch("oldapp.png");
        var theme = new IconTheme(new[] { icons.Path, pixmaps.Path }, "Papirus");
        Assert.Equal(themed, theme.Find("vlc", 48));
        Assert.Equal(inherited, theme.Find("elisa", 48));
        Assert.Equal(fallback, theme.Find("spotify", 48));
        Assert.Equal(pixmap, theme.Find("oldapp.png", 48)); // a wrongly included extension is ignored
        Assert.Null(theme.Find("missing", 48));
    }

    [Fact]
    public void AbsolutePath()
    {
        using var dir = new TempDir();
        var file = dir.Touch("icon.png");
        var theme = new IconTheme(Array.Empty<string>(), "hicolor");
        Assert.Equal(file, theme.Find(file));
        Assert.Null(theme.Find(Path.Combine(dir.Path, "missing.png")));
    }
}
