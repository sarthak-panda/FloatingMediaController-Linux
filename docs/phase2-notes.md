# Phase 2: the Linux services

Phase 2 turns the Phase 0 probes into the services the app will use. They live in `src/FloatingMediaController.Linux.Core`, beside the code shared with the main repository. There is still no UI: that is Phase 3.

## What there is

| Windows (main repository) | Linux (this repository) | Same API? |
|---|---|---|
| `MediaSessionService` (GSMTC) | `Services/MprisMediaSource.cs` (MPRIS2 over D-Bus) | Yes: `SessionsUpdated`, `InitializeAsync`, `RefreshAsync`, `TogglePlayPauseAsync`, `PauseAsync`, `SkipAsync`, `SeekAsync`. Added: `PlayersUpdated` (with PID, sandbox, `.desktop` id), `RefreshPositionsAsync` |
| `AudioMixerService` (Core Audio) | `Services/PulseAudioMixer.cs` (libpulse: PulseAudio and PipeWire) | Yes: `AudioUpdated`, `OutputChanged`, `DevicesChanged`, `Start`, `Refresh`, `SetVolume`, `SetMute`, `SetOutputVolume`, `SetOutputMute`, `RestoreOutput`. Added: `Status`/`StatusChanged`, `SetDefaultOutput` |
| `Interop/AudioRouting.cs` (per-app device) | `PulseAudioMixer.GetAppDevice` / `SetAppDevice` | Same idea |
| `AppMatcher` (AUMID ↔ process) | `Services/StreamMatcher.cs` | Linux rules (below) |
| `IconService`, exe descriptions | `Platform/DesktopEntries.cs`, `Platform/IconTheme.cs` | Linux sources |
| Named mutex | `Platform/SingleInstance.cs`, with `show`, `toggle`, `quit` | Plus `--toggle` |
| `%LOCALAPPDATA%` | `Platform/XdgPaths.cs` | — |
| `PlayerCommander` (UI Automation) | Not needed: Linux players speak MPRIS | — |

The records the view model reads are the Windows ones: `MediaSessionSnapshot`, `MediaTimeline`, `OutputDevice`, `OutputDevices` and `SystemOutput` are copied from the main repository by `scripts/sync-upstream.py`. `AudioSessionSnapshot` keeps the Windows record's first eight fields. Linux names are mapped to the names the shared catalog knows (`firefox-bin` → `firefox`, `signal-desktop` → `signal`, `teams-for-linux` → `msteams`). That way `AppIdentity`, `AudioSourceCatalog` and `BrowserIdentity` work unchanged.

### Matching players to their sound

`StreamMatcher` tries these in order; the first that finds a stream wins:

1. **Same process or a child of it.** Chrome's audio comes from a child of the process that owns its MPRIS name.
2. **Same Flatpak or Snap app**, from the process's cgroup (`app-flatpak-<id>-….scope`) or the stream's `pipewire.access.portal.app_id`. A Flatpak app's MPRIS connection belongs to its D-Bus proxy, not to the app.
3. **The `.desktop` id**, compared with the stream's icon or app name (`org.gnome.Rhythmbox3`). Generic ids such as `com.spotify.Client` → "client" are never used.
4. **The program name.**

## How it was tested

- **134 unit tests**: the 76 from Phase 1 and 58 new ones. The new ones cover names, `/proc` and cgroups, the volume arithmetic, the matcher with fixtures (Chrome, Firefox, Flatpak Spotify behind its proxy, Rhythmbox, VLC), `.desktop` parsing (Flatpak, Snap, `env`, `Hidden`, `NoDisplay`, localized names), icon lookup, single instance and artwork loading.
- **15 integration tests against real servers.** `tests/integration/session.sh` starts a private D-Bus session, a sound server and two null sinks ("Speakers", "Headphones"). `tests/FakeMprisPlayer` is a scripted MPRIS player that plays a tone through a `pacat` child process and registers two bus names, as VLC does. The tests check:
  - the player is listed once, with its title, artist, artwork, duration and PID;
  - play/pause, next, seek, Pause, and changes made in the player itself;
  - the player disappears when it quits;
  - its stream is found through its child process;
  - volume, with the balance kept (80 %/40 % → 50 % gives 50 %/25 %, checked with `pactl`);
  - mute, and changes made with `pactl` arriving as events;
  - master volume, mute and restore;
  - moving a stream to another device, which the server then remembers for the app;
  - the default device;
  - module streams (loopback) are not shown as apps;
  - with no server, nothing is reported and nothing fails;
  - after a server restart, it reconnects by itself.

All pass with **PipeWire 1.0** (pipewire-pulse) and with **PulseAudio 16**. CI runs both.

```bash
tests/integration/session.sh dotnet test tests/FloatingMediaController.Linux.IntegrationTests -c Release
```

```bash
FMC_AUDIO=pulseaudio tests/integration/session.sh dotnet test tests/FloatingMediaController.Linux.IntegrationTests -c Release
```

## Found on the way

Each of these would have been a bug on users' machines.

1. **Tmds.DBus.Protocol 0.94 writes the match key `arg0namespace` as `arg0Namespace`**, which dbus-daemon rejects. 0.94 is the version Avalonia 12 is built against, so Core uses it too. The Phase 0 probe used 0.95, where this is fixed. The `NameOwnerChanged` subscription now has no argument filter and filters in code.
2. **Tmds.DBus completes awaits on its message-reading thread.** A caller that blocks after awaiting a D-Bus call stops all D-Bus traffic. The public methods of `MprisMediaSource` now finish on the thread pool.
3. **PulseAudio gives ordinary app streams an owner module** (the native protocol's); PipeWire gives none. Leaving out "streams made by modules" by owner module hid every app on PulseAudio. The test is now whether the stream has a client.
4. **`pipewire.sec.pid` is not available through pipewire-pulse 1.0.** The trustworthy PID was expected there. So a stream's claimed `application.process.id` is trusted only when the process with that PID here runs the same program. Inside a Flatpak sandbox that PID is from another namespace. Unverified PIDs are never used to walk the process tree.
5. **.NET reports FIFOs and devices as ordinary files.** A player could point its `mpris:artUrl` at a FIFO, and reading it would block forever. Local artwork is now read only from regular files (checked with `statx`), with a size limit and an image check.
6. **WirePlumber and PulseAudio store per-app devices and volumes under `~/.local/state` and `~/.config`.** The test session now isolates those too, so tests never change the user's settings.

## For Phase 3 (the view model)

The main repository's `MainViewModel.Rebuild` needs these Linux changes. Everything else ports as is.

- Match media to audio with `StreamMatcher.Match(player, audio, ProcFs.Instance)` (from `PlayersUpdated`) in place of `AppMatcher.Matches`.
- Hide a browser's own player with `StreamMatcher.IsCoveredByExtension`. It knows Chromium reports itself as "Chrome".
- Find a tab's browser streams with `StreamMatcher.BrowserStreams(tab.Browser, audio)`.
- Show calls: `AudioSessionSnapshot.IsCall` (`media.role = phone`), as well as the process list.
- Names: the player's MPRIS `Identity`, else `DesktopEntries.Find(...)`, else `AppIdentity.DisplayName`.
- Icons: `IconTheme.Find(entry.Icon, size)` returns a path. SVG icons need Svg.Skia (Avalonia has it as a package).
- Output device per app: `PulseAudioMixer.GetAppDevice` / `SetAppDevice` in place of `AudioRouting`.
- Position: call `RefreshPositionsAsync` every few seconds while the widget is visible. MPRIS signals only jumps.
- `MixerStatus.NoLibrary` / `NoServer`: show the one-line notice ("No per-app volume: …").
- Drop `PlayerCommander` and `MemoryTrimmer`.
