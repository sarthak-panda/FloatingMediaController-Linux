using FloatingMediaController.Platform;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests.Linux;

public class SingleInstanceTests
{
    [Fact]
    public async Task SecondLaunchPassesItsCommand()
    {
        using var dir = new TempDir();
        using var first = SingleInstance.TryAcquire(dir.Path);
        Assert.NotNull(first);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first!.CommandReceived += c => received.TrySetResult(c);

        Assert.Null(SingleInstance.TryAcquire(dir.Path));
        Assert.True(await SingleInstance.SendAsync(SingleInstance.Toggle, dir.Path));
        Assert.Equal(SingleInstance.Toggle, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir.Path));
    }

    [Fact]
    public async Task AfterExit_TheNextLaunchTakesOver()
    {
        using var dir = new TempDir();
        SingleInstance.TryAcquire(dir.Path)!.Dispose();
        Assert.False(await SingleInstance.SendAsync(SingleInstance.Show, dir.Path, TimeSpan.FromMilliseconds(300)));
        dir.Touch("instance.sock"); // a crashed copy's leftover socket file
        using var next = SingleInstance.TryAcquire(dir.Path);
        Assert.NotNull(next);
        Assert.True(await SingleInstance.SendAsync(SingleInstance.Show, dir.Path));
    }

    [Fact]
    public async Task UnknownCommandsAreRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() => SingleInstance.SendAsync("rm -rf"));
}

public class ArtworkTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");

    [Fact]
    public async Task DataAndFileUrls()
    {
        Assert.Equal(Png, await Artwork.LoadAsync("data:image/png;base64," + Convert.ToBase64String(Png)));

        using var dir = new TempDir();
        var png = Path.Combine(dir.Path, "cover art.png");
        File.WriteAllBytes(png, Png);
        Assert.Equal(Png, await Artwork.LoadAsync(new Uri(png).AbsoluteUri));

        var text = dir.Write("notes.png", "not really an image, just text pretending to be one");
        Assert.Null(await Artwork.LoadAsync(new Uri(text).AbsoluteUri));
        Assert.Null(await Artwork.LoadAsync(new Uri(Path.Combine(dir.Path, "missing.png")).AbsoluteUri));
    }

    [Fact]
    public async Task OtherSchemesAndBadInput()
    {
        Assert.Null(await Artwork.LoadAsync(null));
        Assert.Null(await Artwork.LoadAsync("ftp://example.org/a.png"));
        Assert.Null(await Artwork.LoadAsync("data:image/png,rawnotbase64"));
        Assert.Null(await Artwork.LoadAsync("file:///dev/zero"));
    }

    [Fact]
    public async Task FifosAndDevicesAreNeverRead()
    {
        // .NET reports both as ordinary files; reading a FIFO would block, /dev/zero would never end.
        using var dir = new TempDir();
        var fifo = Path.Combine(dir.Path, "cover.png");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", fifo)!)
            await mkfifo.WaitForExitAsync();
        Assert.False(Interop.LibC.IsRegularFile(fifo, out _));
        Assert.False(Interop.LibC.IsRegularFile("/dev/zero", out _));
        Assert.False(Interop.LibC.IsRegularFile(dir.Path, out _));
        Assert.True(Interop.LibC.IsRegularFile(dir.Write("x.png", "12345"), out var size));
        Assert.Equal(5, size);

        var load = Artwork.LoadAsync(new Uri(fifo).AbsoluteUri);
        Assert.Same(load, await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Null(await load);
    }

    [Fact]
    public void IsImage_BySignature()
    {
        Assert.True(Artwork.IsImage(Png));
        Assert.True(Artwork.IsImage(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.False(Artwork.IsImage("<svg xmlns=…></svg>"u8));
    }
}
