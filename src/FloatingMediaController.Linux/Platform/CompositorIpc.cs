using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Platform;

/// <summary>
/// Placement through a tiling compositor's own IPC socket (plan §6.3, "compositor IPC first, rules second").
/// Sway, i3, Hyprland and niri ignore where an XWayland window asks to be, and have no "always on top" an app
/// can request; their IPC can float, place and pin a window. The widget finds its window by process id and
/// title, so the Settings window (same process) is left alone.
/// </summary>
internal abstract class CompositorIpc
{
    public abstract string Name { get; }

    /// <summary>Floats the window, moves it to <paramref name="position"/> (when given) and pins it or not.</summary>
    public abstract Task<bool> PlaceAsync(int pid, string title, int? x, int? y, bool pinned);

    /// <summary>Pins (sticky on every workspace, above other windows where the compositor has that) or unpins.</summary>
    public abstract Task<bool> SetPinnedAsync(int pid, string title, bool pinned);

    public static CompositorIpc? Create(DesktopEnvironment desktop, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        try
        {
            return desktop.Compositor switch
            {
                "sway" when env("SWAYSOCK") is { Length: > 0 } s => new SwayIpc(s, "Sway"),
                "i3" when env("I3SOCK") is { Length: > 0 } s => new SwayIpc(s, "i3"),
                "hyprland" when HyprlandIpc.SocketPath(env) is { } s => new HyprlandIpc(s),
                "niri" when env("NIRI_SOCKET") is { Length: > 0 } s => new NiriIpc(s),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Compositor IPC");
            return null;
        }
    }

    protected static async Task<Socket> ConnectAsync(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    protected static async Task ReadExactlyAsync(Socket socket, Memory<byte> buffer)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await socket.ReceiveAsync(buffer[read..], SocketFlags.None, cts.Token).ConfigureAwait(false);
            if (n == 0)
                throw new IOException("The compositor closed the IPC socket.");
            read += n;
        }
    }

    protected static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Sway and i3: the i3 IPC protocol ("i3-ipc", length, type, JSON payload).</summary>
internal sealed class SwayIpc(string socketPath, string name) : CompositorIpc
{
    private const int RunCommand = 0;
    private const int GetTree = 4;

    public override string Name => name + " IPC";

    public override async Task<bool> PlaceAsync(int pid, string title, int? x, int? y, bool pinned)
    {
        if (await FindAsync(pid, title).ConfigureAwait(false) is not { } id)
            return false;

        // UTILITY windows float by themselves on Sway and i3; saying so again costs nothing and covers configs that tile them.
        var command = $"[con_id={id}] floating enable, border none, sticky {(pinned ? "enable" : "disable")}";
        if (x is { } px && y is { } py)
            command += $", move absolute position {Num(px)} {Num(py)}";
        return await CommandAsync(command).ConfigureAwait(false);
    }

    public override async Task<bool> SetPinnedAsync(int pid, string title, bool pinned) =>
        await FindAsync(pid, title).ConfigureAwait(false) is { } id &&
        await CommandAsync($"[con_id={id}] sticky {(pinned ? "enable" : "disable")}").ConfigureAwait(false);

    /// <summary>The container id of the window with this process id and title.</summary>
    private async Task<long?> FindAsync(int pid, string title)
    {
        using var tree = JsonDocument.Parse(await RequestAsync(GetTree, string.Empty).ConfigureAwait(false));
        return Find(tree.RootElement, pid, title);
    }

    internal static long? Find(JsonElement node, int pid, string title)
    {
        if (node.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.GetInt32() == pid &&
            node.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == title)
            return node.GetProperty("id").GetInt64();

        foreach (var list in new[] { "nodes", "floating_nodes" })
        {
            if (!node.TryGetProperty(list, out var children))
                continue;
            foreach (var child in children.EnumerateArray())
            {
                if (Find(child, pid, title) is { } id)
                    return id;
            }
        }

        return null;
    }

    private async Task<bool> CommandAsync(string command)
    {
        using var reply = JsonDocument.Parse(await RequestAsync(RunCommand, command).ConfigureAwait(false));
        var ok = reply.RootElement.EnumerateArray().All(r => r.TryGetProperty("success", out var s) && s.GetBoolean());
        if (!ok)
            Log.Info($"{Name}: \"{command}\" → {reply.RootElement.GetRawText()}");
        return ok;
    }

    internal static byte[] Frame(int type, string payload)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var message = new byte[14 + body.Length];
        "i3-ipc"u8.CopyTo(message);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(6), body.Length);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(10), type);
        body.CopyTo(message, 14);
        return message;
    }

    private async Task<string> RequestAsync(int type, string payload)
    {
        using var socket = await ConnectAsync(socketPath).ConfigureAwait(false);
        await socket.SendAsync(Frame(type, payload), SocketFlags.None).ConfigureAwait(false);
        var header = new byte[14];
        await ReadExactlyAsync(socket, header).ConfigureAwait(false);
        if (!header.AsSpan(0, 6).SequenceEqual("i3-ipc"u8))
            throw new IOException("Not an i3 IPC reply.");
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6))];
        await ReadExactlyAsync(socket, body).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body);
    }
}

/// <summary>Hyprland: text requests on .socket.sock ("j/clients", "[[BATCH]]dispatch …").</summary>
internal sealed class HyprlandIpc(string socketPath) : CompositorIpc
{
    public override string Name => "Hyprland IPC";

    /// <summary>$XDG_RUNTIME_DIR/hypr/SIGNATURE/.socket.sock (Hyprland 0.40+), else /tmp/hypr/SIGNATURE/.socket.sock.</summary>
    internal static string? SocketPath(Func<string, string?> env)
    {
        if (env("HYPRLAND_INSTANCE_SIGNATURE") is not { Length: > 0 } signature)
            return null;
        var candidates = new[]
        {
            env("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? Path.Combine(runtime, "hypr", signature, ".socket.sock") : null,
            Path.Combine("/tmp/hypr", signature, ".socket.sock"),
        };
        return candidates.FirstOrDefault(c => c is not null && File.Exists(c)) ?? candidates.First(c => c is not null);
    }

    public override async Task<bool> PlaceAsync(int pid, string title, int? x, int? y, bool pinned)
    {
        if (await FindAsync(pid, title).ConfigureAwait(false) is not { } client)
            return false;

        var target = "address:" + client.Address;
        var commands = new List<string>();
        if (!client.Floating)
            commands.Add($"dispatch setfloating {target}");
        if (x is { } px && y is { } py)
            commands.Add($"dispatch movewindowpixel exact {Num(px)} {Num(py)},{target}");
        if (client.Pinned != pinned)
            commands.Add($"dispatch pin {target}"); // pin toggles
        return commands.Count == 0 || await BatchAsync(commands).ConfigureAwait(false);
    }

    public override async Task<bool> SetPinnedAsync(int pid, string title, bool pinned) =>
        await FindAsync(pid, title).ConfigureAwait(false) is { } client &&
        (client.Pinned == pinned || await BatchAsync([$"dispatch pin address:{client.Address}"]).ConfigureAwait(false));

    internal readonly record struct Client(string Address, bool Floating, bool Pinned);

    private async Task<Client?> FindAsync(int pid, string title) => Find(await RequestAsync("j/clients").ConfigureAwait(false), pid, title);

    internal static Client? Find(string clientsJson, int pid, string title)
    {
        using var clients = JsonDocument.Parse(clientsJson);
        foreach (var c in clients.RootElement.EnumerateArray())
        {
            if (c.GetProperty("pid").GetInt32() == pid && c.GetProperty("title").GetString() == title)
                return new Client(c.GetProperty("address").GetString()!, c.GetProperty("floating").GetBoolean(), c.GetProperty("pinned").GetBoolean());
        }

        return null;
    }

    internal static string Batch(IEnumerable<string> commands) => "[[BATCH]]" + string.Join(";", commands);

    private async Task<bool> BatchAsync(IEnumerable<string> commands)
    {
        var request = Batch(commands);
        var reply = await RequestAsync(request).ConfigureAwait(false);
        // One "ok" per command, run together.
        var ok = reply.Replace("ok", string.Empty, StringComparison.Ordinal).Trim().Length == 0;
        if (!ok)
            Log.Info($"Hyprland IPC: \"{request}\" → {reply}");
        return ok;
    }

    private async Task<string> RequestAsync(string request)
    {
        using var socket = await ConnectAsync(socketPath).ConfigureAwait(false);
        await socket.SendAsync(Encoding.UTF8.GetBytes(request), SocketFlags.None).ConfigureAwait(false);
        var reply = new MemoryStream();
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int n;
        while ((n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false)) > 0)
            reply.Write(buffer, 0, n); // Hyprland closes the connection after its answer
        return Encoding.UTF8.GetString(reply.ToArray());
    }
}

/// <summary>niri: one JSON request and one JSON reply per line on $NIRI_SOCKET.</summary>
internal sealed class NiriIpc(string socketPath) : CompositorIpc
{
    public override string Name => "niri IPC";

    public override async Task<bool> PlaceAsync(int pid, string title, int? x, int? y, bool pinned)
    {
        if (await FindAsync(pid, title).ConfigureAwait(false) is not { } window)
            return false;

        if (!window.Floating && !await ActionAsync(MoveToFloating(window.Id)).ConfigureAwait(false))
            return false;
        // niri has no pin or sticky: a floating window already stays above the tiled ones.
        return x is not { } px || y is not { } py || await ActionAsync(MoveFloating(window.Id, px, py)).ConfigureAwait(false);
    }

    public override Task<bool> SetPinnedAsync(int pid, string title, bool pinned) => Task.FromResult(true);

    internal readonly record struct Window(long Id, bool Floating);

    private async Task<Window?> FindAsync(int pid, string title) => Find(await RequestAsync("\"Windows\"").ConfigureAwait(false), pid, title);

    internal static Window? Find(string reply, int pid, string title)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!doc.RootElement.TryGetProperty("Ok", out var ok) || !ok.TryGetProperty("Windows", out var windows))
            return null;
        foreach (var w in windows.EnumerateArray())
        {
            if (w.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.GetInt32() == pid &&
                w.TryGetProperty("title", out var t) && t.GetString() == title)
                return new Window(w.GetProperty("id").GetInt64(), w.TryGetProperty("is_floating", out var f) && f.GetBoolean());
        }

        return null;
    }

    internal static string MoveToFloating(long id) => $"{{\"Action\":{{\"MoveWindowToFloating\":{{\"id\":{id}}}}}}}";

    internal static string MoveFloating(long id, int x, int y) =>
        $"{{\"Action\":{{\"MoveFloatingWindow\":{{\"id\":{id},\"x\":{{\"SetFixed\":{Num(x)}.0}},\"y\":{{\"SetFixed\":{Num(y)}.0}}}}}}}}";

    private async Task<bool> ActionAsync(string request)
    {
        var reply = await RequestAsync(request).ConfigureAwait(false);
        var ok = reply.StartsWith("{\"Ok\"", StringComparison.Ordinal);
        if (!ok)
            Log.Info($"niri IPC: {request} → {reply}");
        return ok;
    }

    private async Task<string> RequestAsync(string request)
    {
        using var socket = await ConnectAsync(socketPath).ConfigureAwait(false);
        await socket.SendAsync(Encoding.UTF8.GetBytes(request + "\n"), SocketFlags.None).ConfigureAwait(false);
        var reply = new MemoryStream();
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (true)
        {
            var n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
            if (n == 0)
                break;
            reply.Write(buffer, 0, n);
            if (buffer.AsSpan(0, n).Contains((byte)'\n'))
                break;
        }

        return Encoding.UTF8.GetString(reply.ToArray()).TrimEnd('\n');
    }
}
