using FloatingMediaController.Platform;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.IntegrationTests;

/// <summary>PulseAudioMixer against a real sound server; pactl is the independent check.</summary>
public sealed class MixerTests : IAsyncLifetime
{
    private readonly PulseAudioMixer _mixer = new();
    private SystemOutput? _output;
    private OutputDevices? _devices;
    private FakePlayer _player = null!;

    public async Task InitializeAsync()
    {
        _mixer.OutputChanged += o => _output = o;
        _mixer.DevicesChanged += d => _devices = d;
        _mixer.Start();
        _player = await FakePlayer.StartAsync();
    }

    public Task DisposeAsync()
    {
        _player.Dispose();
        _mixer.Dispose();
        Pactl.Run("set-default-sink", "speakers");
        Pactl.Run("set-sink-volume", "speakers", "100%");
        Pactl.Run("set-sink-mute", "speakers", "0");
        return Task.CompletedTask;
    }

    /// <summary>The fake player's stream: it plays through a pacat child process.</summary>
    private Task<AudioSessionSnapshot> PlayerStream() => Wait.For(
        () => _mixer.Snapshot.FirstOrDefault(s => ProcFs.Instance.IsSameOrDescendant(s.ProcessId, _player.Pid)),
        "the fake player's stream");

    private static uint Index(AudioSessionSnapshot s) => uint.Parse(s.Id["pa:".Length..]);

    [SessionFact]
    public async Task ListsStreamsDevicesAndTheOutput()
    {
        var stream = await PlayerStream();
        Assert.Equal(MixerStatus.Ready, _mixer.Status);
        Assert.Equal("pacat", stream.ProcessName);
        Assert.True(stream.ProcessVerified);
        Assert.EndsWith("/pacat", stream.ExePath);
        Assert.Equal("FakeMprisPlayer", stream.AppName);
        Assert.Equal("speakers", stream.DeviceId);
        Assert.True(stream.IsActive);

        var devices = await Wait.For(() => _devices?.All.Count >= 2 ? _devices : null, "two output devices");
        Assert.Equal(new[] { "Headphones", "Speakers" }, devices.All.Select(d => d.Name));
        Assert.Equal("speakers", devices.DefaultId);
        Assert.NotNull(_output);
    }

    [SessionFact]
    public async Task SetVolume_KeepsTheBalance()
    {
        var stream = await PlayerStream();
        Pactl.Run("set-sink-input-volume", Index(stream).ToString(), "80%", "40%");
        await Wait.Until(() => _mixer.Snapshot.Any(s => s.Id == stream.Id && Math.Abs(s.Volume - 0.8f) < 0.01f), "the change made with pactl to arrive");

        _mixer.SetVolume(new[] { stream.ProcessId }, 0.5f);
        await Wait.Until(() => Pactl.SinkInput(Index(stream)).Percent.SequenceEqual(new[] { 50, 25 }), "pactl to show 50 % / 25 %");
        await Wait.Until(() => _mixer.Snapshot.Any(s => s.Id == stream.Id && Math.Abs(s.Volume - 0.5f) < 0.01f), "the snapshot to show 50 %");
    }

    [SessionFact]
    public async Task Mute_AndChangesMadeElsewhereArriveAsEvents()
    {
        var stream = await PlayerStream();
        _mixer.SetMute(new[] { stream.ProcessId }, true);
        await Wait.Until(() => Pactl.SinkInput(Index(stream)).Muted, "pactl to show the stream muted");
        await Wait.Until(() => _mixer.Snapshot.Any(s => s.Id == stream.Id && s.IsMuted), "the snapshot to show it muted");

        Pactl.Run("set-sink-input-mute", Index(stream).ToString(), "0");
        await Wait.Until(() => _mixer.Snapshot.Any(s => s.Id == stream.Id && !s.IsMuted), "the unmute made with pactl to arrive");
    }

    [SessionFact]
    public async Task OutputVolume_Mute_AndRestore()
    {
        await PlayerStream();
        _mixer.SetOutputVolume(0.3f);
        await Wait.Until(() => Pactl.Sink("speakers").Percent.All(p => p == 30), "the speakers at 30 %");
        await Wait.Until(() => _output is { Volume: > 0.29f and < 0.31f }, "OutputChanged with 30 %");

        _mixer.SetOutputMute(true);
        await Wait.Until(() => _output is { IsMuted: true, IsSilent: true }, "OutputChanged muted");

        Pactl.Run("set-sink-volume", "speakers", "0%");
        await Wait.Until(() => _output is { IsVolumeZero: true }, "the volume set to 0 with pactl to arrive");
        _mixer.RestoreOutput(0.2f);
        await Wait.Until(() => Pactl.Sink("speakers") is { Muted: false } s && s.Percent.All(p => p == 20), "the speakers unmuted at 20 %");
    }

    [SessionFact]
    public async Task AppDevice_AndDefaultDevice()
    {
        var stream = await PlayerStream();
        Assert.Equal("speakers", _mixer.GetAppDevice(new[] { stream.ProcessId }));

        Assert.True(await _mixer.SetAppDevice(new[] { stream.ProcessId }, "headphones"));
        await Wait.Until(() => _mixer.GetAppDevice(new[] { stream.ProcessId }) == "headphones", "the stream on the headphones");
        Assert.Contains("headphones", Pactl.Run("list", "short", "sinks").Split('\n')
            .First(l => l.StartsWith(Pactl.Run("list", "short", "sink-inputs").Split('\n').First(i => i.StartsWith(Index(stream) + "\t")).Split('\t')[1] + "\t")));

        // The sound server remembers the choice for the app, as Windows does: started again, it plays there.
        _player.Dispose();
        _player = await FakePlayer.StartAsync();
        var again = await PlayerStream();
        await Wait.Until(() => _mixer.GetAppDevice(new[] { again.ProcessId }) == "headphones", "the restarted player on the headphones");

        Assert.True(await _mixer.SetAppDevice(new[] { again.ProcessId }, "speakers")); // and back, for the other tests
        await Wait.Until(() => _mixer.GetAppDevice(new[] { again.ProcessId }) == "speakers", "the stream back on the speakers");

        _mixer.SetDefaultOutput("headphones");
        await Wait.Until(() => _devices?.DefaultId == "headphones", "DevicesChanged with the headphones as default");
        Assert.Equal("headphones", Pactl.Run("get-default-sink").Trim());
    }

    [SessionFact]
    public async Task StreamsMadeByModules_AreNotApps()
    {
        var stream = await PlayerStream();
        var module = Pactl.Run("load-module", "module-loopback").Trim();
        try
        {
            await Wait.Until(() => Pactl.Run("list", "short", "sink-inputs").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 2, "the loopback stream");
            await Task.Delay(300);
            Assert.All(_mixer.Snapshot, s => Assert.True(s.ProcessId != 0, $"a stream without a process was listed: {s}"));
            Assert.Contains(_mixer.Snapshot, s => s.Id == stream.Id);
        }
        finally
        {
            Pactl.Run("unload-module", module);
        }
    }

    [SessionFact]
    public async Task AStreamThatEnds_IsRemoved()
    {
        var stream = await PlayerStream();
        _player.Dispose();
        await Wait.Until(() => _mixer.Snapshot.All(s => s.Id != stream.Id), "the stream to go");
    }
}

public sealed class MixerWithoutServerTests
{
    [SessionFact]
    public async Task Reconnects_AfterTheServerRestarts()
    {
        if (Environment.GetEnvironmentVariable("FMC_AUDIO") == "pulseaudio")
            return; // a PulseAudio restart is not scriptable here: it would end the session's daemon

        using var mixer = new PulseAudioMixer();
        var statuses = new List<MixerStatus>();
        mixer.StatusChanged += s =>
        {
            lock (statuses)
                statuses.Add(s);
        };
        mixer.Start();
        await Wait.Until(() => mixer.Status == MixerStatus.Ready, "connected");

        System.Diagnostics.Process.Start("pkill", "-x pipewire-pulse")!.WaitForExit();
        await Wait.Until(() => mixer.Status == MixerStatus.NoServer, "the server gone");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pipewire-pulse") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true });

        await Wait.Until(() => mixer.Status == MixerStatus.Ready, "reconnected by itself", seconds: 20);
        using var player = await FakePlayer.StartAsync("fmcreconnect");
        await Wait.Until(() => mixer.Snapshot.Any(s => s.AppName == "FakeMprisPlayer"), "streams listed again");
        lock (statuses)
            Assert.Equal(new[] { MixerStatus.Ready, MixerStatus.NoServer, MixerStatus.Ready }, statuses.SkipWhile(s => s != MixerStatus.Ready));

        // The null sinks were loaded through the old pipewire-pulse and went with it: restore the session's.
        foreach (var (name, description) in new[] { ("speakers", "Speakers"), ("headphones", "Headphones") })
            Pactl.Run("load-module", "module-null-sink", $"sink_name={name}", $"sink_properties=device.description={description}");
        await Wait.Until(() => Pactl.Run("list", "short", "sinks").Contains("headphones", StringComparison.Ordinal), "the sinks back");
        Pactl.Run("set-default-sink", "speakers");
    }

    [SessionFact]
    public async Task NoServer_ReportsNothingAndKeepsRetrying()
    {
        using var mixer = new PulseAudioMixer("unix:/nonexistent/fmc/native");
        var output = new TaskCompletionSource<SystemOutput?>();
        var audio = new TaskCompletionSource<IReadOnlyList<AudioSessionSnapshot>>();
        mixer.OutputChanged += o => output.TrySetResult(o);
        mixer.AudioUpdated += a => audio.TrySetResult(a);
        mixer.Start();

        Assert.Null(await output.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(await audio.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(MixerStatus.NoServer, mixer.Status);

        // Commands while disconnected are ignored, not errors.
        mixer.SetVolume(new uint[] { 1 }, 0.5f);
        mixer.SetOutputMute(true);
        Assert.False(await mixer.SetAppDevice(new uint[] { 1 }, "speakers"));
    }
}
