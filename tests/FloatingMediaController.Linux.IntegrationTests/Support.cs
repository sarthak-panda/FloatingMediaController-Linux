using System.Diagnostics;
using System.Text.Json;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FloatingMediaController.IntegrationTests;

/// <summary>A test that needs the session from tests/integration/session.sh; skipped elsewhere.</summary>
public sealed class SessionFactAttribute : FactAttribute
{
    public SessionFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FMC_IN_SESSION") != "1")
            Skip = "Needs a D-Bus and sound-server session: run inside tests/integration/session.sh";
    }
}

internal static class Wait
{
    public static async Task<T> For<T>(Func<T?> probe, string what, double seconds = 10) where T : class
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (probe() is { } value)
                return value;
            if (DateTime.UtcNow > end)
                throw new TimeoutException($"Timed out after {seconds} s waiting for: {what}");
            await Task.Delay(50);
        }
    }

    public static async Task Until(Func<bool> condition, string what, double seconds = 10) =>
        await For(() => condition() ? "ok" : null, what, seconds);
}

internal static class Pactl
{
    public static string Run(params string[] args)
    {
        var psi = new ProcessStartInfo("pactl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"pactl {string.Join(' ', args)}: {error}");
        return output;
    }

    /// <summary>The "Volume:" percentages and the "Mute:" line of one sink input, from pactl's own report.</summary>
    public static (int[] Percent, bool Muted) SinkInput(uint index)
    {
        var block = Run("list", "sink-inputs").Split("Sink Input #").FirstOrDefault(b => b.StartsWith(index + "\n", StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"no sink input #{index}");
        return (Percents(block), block.Contains("Mute: yes", StringComparison.Ordinal));
    }

    public static (int[] Percent, bool Muted) Sink(string name) =>
        (Percents(Run("get-sink-volume", name)), Run("get-sink-mute", name).Contains("yes", StringComparison.Ordinal));

    private static int[] Percents(string text)
    {
        var line = text.Split('\n').First(l => l.TrimStart().StartsWith("Volume:", StringComparison.Ordinal));
        return System.Text.RegularExpressions.Regex.Matches(line, @"(\d+)%").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
    }
}

/// <summary>tests/FakeMprisPlayer, as a child process.</summary>
internal sealed class FakePlayer : IDisposable
{
    private readonly Process _process;
    private readonly List<string> _calls = new();
    private readonly TaskCompletionSource<uint> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private FakePlayer(string name)
    {
        // The apphost, not "dotnet FakeMprisPlayer.dll": the process name is then FakeMprisPlayer.
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "FakeMprisPlayer"), name)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        _process = new Process { StartInfo = psi };
        _process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            using var doc = JsonDocument.Parse(e.Data);
            if (doc.RootElement.TryGetProperty("ready", out var pid))
                _ready.TrySetResult(pid.GetUInt32());
            else if (doc.RootElement.TryGetProperty("call", out var call))
            {
                lock (_calls)
                    _calls.Add(call.GetString()!);
            }
        };
    }

    public uint Pid { get; private set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
                return _calls.ToList();
        }
    }

    public static async Task<FakePlayer> StartAsync(string name = "fmcfake")
    {
        var player = new FakePlayer(name);
        player._process.Start();
        player._process.BeginOutputReadLine();
        player.Pid = await player._ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
        return player;
    }

    public void Send(string line)
    {
        _process.StandardInput.WriteLine(line);
        _process.StandardInput.Flush();
    }

    public void Dispose()
    {
        try
        {
            Send("quit");
            if (!_process.WaitForExit(3000))
                _process.Kill(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
        }

        _process.Dispose();
    }
}
