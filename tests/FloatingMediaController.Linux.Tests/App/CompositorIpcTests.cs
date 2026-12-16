using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using FloatingMediaController.Platform;
using FloatingMediaController.Tests.Linux;
using Xunit;

namespace FloatingMediaController.Tests.App;

/// <summary>A Unix socket server that answers each connection with a function of what it received.</summary>
internal sealed class FakeSocketServer : IDisposable
{
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly CancellationTokenSource _stop = new();

    public FakeSocketServer(string path, Func<Socket, Task> serve)
    {
        Path = path;
        _listener.Bind(new UnixDomainSocketEndPoint(path));
        _listener.Listen();
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(_stop.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                        await serve(client);
                });
            }
        });
    }

    public string Path { get; }

    public static async Task<byte[]> ReadAsync(Socket s, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
            read += await s.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None);
        return buffer;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
    }
}

public class CompositorIpcTests
{
    private const int Pid = 4242;
    private const string Title = "Floating Media Controller";

    [Fact]
    public async Task Sway_FindsTheWidgetNotTheSettingsWindow_AndPlacesIt()
    {
        using var dir = new TempDir();
        var commands = new List<string>();
        var tree = $$"""
            {"id":1,"type":"root","nodes":[{"id":2,"type":"output","nodes":[{"id":3,"type":"workspace","nodes":[
              {"id":5,"type":"con","name":"xterm","pid":99}],
             "floating_nodes":[
              {"id":6,"type":"floating_con","name":"Floating Media Controller settings","pid":{{Pid}}},
              {"id":7,"type":"floating_con","name":"{{Title}}","pid":{{Pid}}}]}]}]}
            """;
        using var server = new FakeSocketServer(Path.Combine(dir.Path, "sway.sock"), async s =>
        {
            var header = await FakeSocketServer.ReadAsync(s, 14);
            Assert.Equal("i3-ipc", Encoding.ASCII.GetString(header, 0, 6));
            var body = Encoding.UTF8.GetString(await FakeSocketServer.ReadAsync(s, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6))));
            var type = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(10));
            string reply;
            if (type == 4)
                reply = tree;
            else
            {
                lock (commands)
                    commands.Add(body);
                reply = "[{\"success\":true}]";
            }

            await s.SendAsync(SwayIpc.Frame(type, reply), SocketFlags.None);
        });

        var ipc = new SwayIpc(server.Path, "Sway");
        Assert.True(await ipc.PlaceAsync(Pid, Title, 1200, 80, pinned: true));
        Assert.True(await ipc.SetPinnedAsync(Pid, Title, pinned: false));
        Assert.False(await ipc.PlaceAsync(Pid + 1, Title, 1, 1, true)); // not our window: nothing sent
        Assert.Equal(new[]
        {
            "[con_id=7] floating enable, border none, sticky enable, move absolute position 1200 80",
            "[con_id=7] sticky disable",
        }, commands);
    }

    [Fact]
    public async Task Hyprland_FloatsMovesAndPinsInOneBatch()
    {
        using var dir = new TempDir();
        var requests = new List<string>();
        var pinned = false;
        using var server = new FakeSocketServer(Path.Combine(dir.Path, ".socket.sock"), async s =>
        {
            var buffer = new byte[4096];
            var request = Encoding.UTF8.GetString(buffer, 0, await s.ReceiveAsync(buffer, SocketFlags.None));
            lock (requests)
                requests.Add(request);
            var reply = request == "j/clients"
                ? "[{\"address\":\"0xabc\",\"pid\":" + Pid + ",\"title\":\"" + Title + " settings\",\"floating\":true,\"pinned\":false}," +
                  "{\"address\":\"0x5f1\",\"pid\":" + Pid + ",\"title\":\"" + Title + "\",\"floating\":false,\"pinned\":" + (pinned ? "true" : "false") + "}]"
                : string.Concat(Enumerable.Repeat("ok", request.Split(';').Length));
            if (request.Contains("dispatch pin"))
                pinned = !pinned;
            await s.SendAsync(Encoding.UTF8.GetBytes(reply), SocketFlags.None);
            s.Shutdown(SocketShutdown.Both); // Hyprland closes after answering
        });

        var ipc = new HyprlandIpc(server.Path);
        Assert.True(await ipc.PlaceAsync(Pid, Title, 1200, 80, pinned: true));
        Assert.True(await ipc.SetPinnedAsync(Pid, Title, pinned: true)); // already pinned: pin toggles, so nothing is sent
        Assert.True(await ipc.SetPinnedAsync(Pid, Title, pinned: false));
        Assert.Equal(new[]
        {
            "j/clients",
            "[[BATCH]]dispatch setfloating address:0x5f1;dispatch movewindowpixel exact 1200 80,address:0x5f1;dispatch pin address:0x5f1",
            "j/clients",
            "j/clients",
            "[[BATCH]]dispatch pin address:0x5f1",
        }, requests);
    }

    [Fact]
    public void Hyprland_SocketIsUnderTheRuntimeDirectory()
    {
        var env = new Dictionary<string, string?> { ["HYPRLAND_INSTANCE_SIGNATURE"] = "sig", ["XDG_RUNTIME_DIR"] = "/run/user/1000" };
        Assert.Equal("/run/user/1000/hypr/sig/.socket.sock", HyprlandIpc.SocketPath(k => env.GetValueOrDefault(k)));
        Assert.Null(HyprlandIpc.SocketPath(_ => null));
    }

    [Fact]
    public async Task Niri_MovesTheWindowToFloatingAndPlacesIt()
    {
        using var dir = new TempDir();
        var requests = new List<string>();
        using var server = new FakeSocketServer(Path.Combine(dir.Path, "niri.sock"), async s =>
        {
            var buffer = new byte[4096];
            var request = Encoding.UTF8.GetString(buffer, 0, await s.ReceiveAsync(buffer, SocketFlags.None)).TrimEnd('\n');
            lock (requests)
                requests.Add(request);
            var reply = request == "\"Windows\""
                ? "{\"Ok\":{\"Windows\":[{\"id\":31,\"title\":\"" + Title + "\",\"pid\":" + Pid + ",\"is_floating\":false}]}}"
                : "{\"Ok\":\"Handled\"}";
            await s.SendAsync(Encoding.UTF8.GetBytes(reply + "\n"), SocketFlags.None);
        });

        var ipc = new NiriIpc(server.Path);
        Assert.True(await ipc.PlaceAsync(Pid, Title, 1200, 80, pinned: true));
        Assert.Equal(new[]
        {
            "\"Windows\"",
            "{\"Action\":{\"MoveWindowToFloating\":{\"id\":31}}}",
            "{\"Action\":{\"MoveFloatingWindow\":{\"id\":31,\"x\":{\"SetFixed\":1200.0},\"y\":{\"SetFixed\":80.0}}}}",
        }, requests);
    }

    [Theory]
    [InlineData("SWAYSOCK", "/run/sway.sock", "sway", "Sway IPC")]
    [InlineData("I3SOCK", "/run/i3.sock", "i3", "i3 IPC")]
    [InlineData("NIRI_SOCKET", "/run/niri.sock", "niri", "niri IPC")]
    public void Create_PicksTheCompositorsClient(string variable, string value, string compositor, string name)
    {
        var desktop = new DesktopEnvironment("wayland", "unknown", compositor, true);
        Assert.Equal(name, CompositorIpc.Create(desktop, k => k == variable ? value : null)?.Name);
        Assert.Null(CompositorIpc.Create(new DesktopEnvironment("wayland", "GNOME", null, true), _ => null));
    }
}
