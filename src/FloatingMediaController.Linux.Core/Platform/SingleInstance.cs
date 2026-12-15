using System.Net.Sockets;
using System.Text;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Platform;

/// <summary>
/// One copy of the app per user, the Linux counterpart of the Windows app's named mutex. A second launch
/// passes its command to the running copy and exits; that is also how <c>--toggle</c> works, for binding to
/// a key in the desktop's own shortcut settings (on Wayland, apps cannot grab keys themselves).
/// <para>
/// The running copy holds an exclusive lock on <c>instance.lock</c> (flock: released by the kernel when the
/// process dies, so a crash never leaves a stale claim) and listens on <c>instance.sock</c>, both in
/// $XDG_RUNTIME_DIR/FloatingMediaController, a directory only the user can open.
/// </para>
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    public const string Show = "show";
    public const string Toggle = "toggle";
    public const string Quit = "quit";

    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal) { Show, Toggle, Quit };

    private readonly FileStream _lock;
    private readonly Socket _listener;
    private readonly string _socketPath;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(FileStream lockFile, Socket listener, string socketPath)
    {
        _lock = lockFile;
        _listener = listener;
        _socketPath = socketPath;
        _ = AcceptLoopAsync();
    }

    /// <summary>A command from another launch: <see cref="Show"/>, <see cref="Toggle"/> or <see cref="Quit"/>. Raised on a pool thread.</summary>
    public event Action<string>? CommandReceived;

    /// <summary>The directory for the lock and the socket: $XDG_RUNTIME_DIR/FloatingMediaController, mode 0700.</summary>
    public static string DefaultDirectory()
    {
        var root = XdgPaths.RuntimeDir;
        if (root is null)
        {
            // No runtime dir (rare: a session without systemd-logind or elogind). The cache dir is private to the user too.
            root = XdgPaths.CacheHome;
        }

        return Path.Combine(root, XdgPaths.AppFolder);
    }

    /// <summary>
    /// Becomes the running copy, or returns null when another copy runs (then pass the command with <see cref="SendAsync"/>).
    /// </summary>
    public static SingleInstance? TryAcquire(string? directory = null)
    {
        directory ??= DefaultDirectory();
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        FileStream lockFile;
        try
        {
            // FileShare.None takes an exclusive flock on Unix: only one process can hold it.
            lockFile = new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null; // another copy holds it
        }

        var socketPath = Path.Combine(directory, "instance.sock");
        try
        {
            File.Delete(socketPath); // left by a copy that crashed; we hold the lock, so nobody else listens on it
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(4);
            return new SingleInstance(lockFile, listener, socketPath);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <summary>Passes <paramref name="command"/> to the running copy. False when none answers.</summary>
    public static async Task<bool> SendAsync(string command, string? directory = null, TimeSpan? timeout = null)
    {
        if (!Commands.Contains(command))
            throw new ArgumentException($"Unknown command '{command}'.", nameof(command));

        var socketPath = Path.Combine(directory ?? DefaultDirectory(), "instance.sock");
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        while (true)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).ConfigureAwait(false);
                await socket.SendAsync(Encoding.UTF8.GetBytes(command + "\n"), SocketFlags.None, cts.Token).ConfigureAwait(false);
                var reply = new byte[16];
                var read = await socket.ReceiveAsync(reply, SocketFlags.None, cts.Token).ConfigureAwait(false);
                return Encoding.UTF8.GetString(reply, 0, read).Trim() == "ok";
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                // The running copy may still be starting (it holds the lock before it listens): retry briefly.
                if (DateTime.UtcNow > deadline)
                    return false;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        try
        {
            File.Delete(_socketPath);
        }
        catch (IOException)
        {
            // Best effort.
        }

        _lock.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(Socket client)
    {
        using (client)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                var buffer = new byte[64];
                var length = 0;
                while (length < buffer.Length)
                {
                    var read = await client.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, cts.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    length += read;
                    if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0)
                        break;
                }

                var command = Encoding.UTF8.GetString(buffer, 0, length).Trim();
                var known = Commands.Contains(command);
                await client.SendAsync(Encoding.UTF8.GetBytes(known ? "ok\n" : "unknown\n"), SocketFlags.None, cts.Token).ConfigureAwait(false);
                if (known)
                    CommandReceived?.Invoke(command);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // A client that hung up or said nothing.
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Single-instance command");
            }
        }
    }
}
