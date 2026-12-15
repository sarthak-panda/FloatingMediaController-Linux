using FloatingMediaController.Platform;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.IntegrationTests;

/// <summary>MprisMediaSource against the fake MPRIS player on a real session bus.</summary>
public sealed class MprisTests : IAsyncLifetime
{
    private readonly MprisMediaSource _source = new();
    private FakePlayer _player = null!;

    public async Task InitializeAsync()
    {
        await _source.InitializeAsync();
        _player = await FakePlayer.StartAsync();
    }

    public Task DisposeAsync()
    {
        _player.Dispose();
        _source.Dispose();
        return Task.CompletedTask;
    }

    private MprisPlayer? Current => _source.Players.FirstOrDefault(p => p.ProcessId == _player.Pid);

    private Task<MprisPlayer> Player(Func<MprisPlayer, bool>? condition = null, string what = "the fake player") =>
        Wait.For(() => Current is { } p && (condition?.Invoke(p) ?? true) ? p : null, what);

    [SessionFact]
    public async Task ListsThePlayerOnce_WithItsDetails()
    {
        var p = await Player(p => p.Session.Thumbnail is not null, "the fake player with its artwork");
        // It owns two names, like VLC: one player, under the plain name.
        Assert.Single(_source.Players, x => x.ProcessId == _player.Pid);
        Assert.Equal("mpris:fmcfake", p.Session.Key);
        Assert.Equal("org.mpris.MediaPlayer2.fmcfake", p.BusName);
        Assert.Equal("fakemprisplayer", p.ProcessName);
        Assert.Equal("fakemprisplayer", p.Session.AppId);
        Assert.Equal("Fake Player", p.Identity);
        Assert.Equal("fmc-fake-player", p.DesktopEntry);
        Assert.Equal("Track 1", p.Session.Title);
        Assert.Equal("FMC Tests", p.Session.Artist);
        Assert.True(p.Session.IsPlaying);
        Assert.True(p.Session.CanPlayPause);
        Assert.True(p.Session.CanSkipNext);
        Assert.False(p.Session.CanSkipPrevious);
        Assert.Equal(TimeSpan.FromMinutes(2), p.Session.Timeline!.Duration);
        Assert.True(p.Session.Timeline.CanSeek);
        Assert.True(Artwork.IsImage(p.Session.Thumbnail));
    }

    [SessionFact]
    public async Task Commands()
    {
        var p = await Player();
        await _source.TogglePlayPauseAsync(p.Session.Key);
        await Player(x => !x.Session.IsPlaying, "paused");

        await _source.TogglePlayPauseAsync(p.Session.Key);
        await Player(x => x.Session.IsPlaying, "playing again");

        await _source.SkipAsync(p.Session.Key, next: true);
        p = await Player(x => x.Session.Title == "Track 2" && x.Session.CanSkipPrevious, "track 2");

        await _source.SeekAsync(p.Session.Key, TimeSpan.FromSeconds(61));
        await Player(x => x.Session.Timeline is { } t && Math.Abs((t.Position - TimeSpan.FromSeconds(61)).TotalSeconds) < 2, "the position at 61 s");

        await _source.PauseAsync(p.Session.Key);
        await Player(x => !x.Session.IsPlaying, "paused by Pause");
        Assert.Equal(new[] { "PlayPause", "PlayPause", "Next", "SetPosition", "Pause" }, _player.Calls);
    }

    [SessionFact]
    public async Task ChangesMadeInThePlayer_Arrive()
    {
        await Player();
        _player.Send("status Paused");
        await Player(x => !x.Session.IsPlaying, "the pause made in the player to arrive");
    }

    [SessionFact]
    public async Task APlayerThatQuits_IsRemoved()
    {
        await Player();
        _player.Dispose();
        await Wait.Until(() => Current is null, "the player to go");
    }

    [SessionFact]
    public async Task RefreshAndPositions()
    {
        await Player();
        await _source.RefreshAsync();
        await Player(what: "the player listed again after a refresh");
        await _source.RefreshPositionsAsync();
        Assert.True(Current!.Session.Timeline!.Position > TimeSpan.Zero);
    }
}

/// <summary>Phase 2's goal, end to end: a player and its sound are listed, matched, controlled and their volume set.</summary>
public sealed class EndToEndTests
{
    [SessionFact]
    public async Task PlayerAndItsStream_ListedMatchedControlledAndVolumeSet()
    {
        using var mixer = new PulseAudioMixer();
        using var source = new MprisMediaSource();
        mixer.Start();
        await source.InitializeAsync();
        using var fake = await FakePlayer.StartAsync("fmcendtoend");

        var player = await Wait.For(() => source.Players.FirstOrDefault(p => p.ProcessId == fake.Pid), "the player");
        var streams = await Wait.For(
            () => StreamMatcher.Match(player, mixer.Snapshot, ProcFs.Instance) is { Count: > 0 } m ? m : null,
            "the player's stream, matched through its child process");
        Assert.Single(streams);

        await source.TogglePlayPauseAsync(player.Session.Key);
        await Wait.Until(() => source.Players.Any(p => p.ProcessId == fake.Pid && !p.Session.IsPlaying), "paused");

        var pids = streams.Select(s => s.ProcessId).ToArray();
        mixer.SetVolume(pids, 0.35f);
        await Wait.Until(() => mixer.Snapshot.Any(s => pids.Contains(s.ProcessId) && Math.Abs(s.Volume - 0.35f) < 0.01f), "the stream at 35 %");
        mixer.SetMute(pids, true);
        await Wait.Until(() => mixer.Snapshot.Any(s => pids.Contains(s.ProcessId) && s.IsMuted), "the stream muted");
    }
}
