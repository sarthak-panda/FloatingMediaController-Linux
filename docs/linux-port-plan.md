# Floating Media Controller: plan for a Linux version

*Based on `sarthak-panda/FloatingMediaController` (WPF on .NET 10, Manifest V3 extension, about 10k lines). Updated after Phase 0: see [phase0-findings.md](phase0-findings.md). Lives in its own repository, separate from the Windows app.*

---

## 1. Short answers

| Question | Answer |
|---|---|
| **Can the browser extension stay as it is?** | **Yes.** It has no Windows-specific code and talks to `ws://127.0.0.1:47321`, which works the same on Linux, including in Snap and Flatpak browsers. Users install it from the **same store listings**; this repository links to them and to the main repository. It holds **no copy** of the extension. |
| **Same UI?** | **Yes.** Avalonia (XAML/C#) reproduces the widget closely; see the screenshot in the Phase 0 findings. |
| **Separate repository?** | **Yes: `FloatingMediaController-Linux`.** The Linux work is large and experimental, so the main (Windows) repository is left untouched. The two are kept compatible through the documented bridge protocol (§3). |
| **Which distros and desktops?** | One self-contained build for Ubuntu, Pop!_OS, Fedora, Arch, Mint, Debian, openSUSE and others. Phase 0 confirmed it on GNOME (Mutter), KDE (KWin), Sway and X11; details in §6. |

> Terminology: GNOME, KDE Plasma, Hyprland, Sway and COSMIC are *desktop environments* or *compositors*. **Wayland** and **X11** are the *display protocols* underneath them. A "display manager" (GDM, SDDM) is only the login screen.

---

## 2. How the Windows pieces map to Linux

| Windows piece (file) | What it does | Linux replacement | Difficulty |
|---|---|---|---|
| WPF (`*.xaml`, `MainWindow.xaml.cs`, `ShellHost.cs`) | Borderless, transparent, always-on-top widget | **Avalonia 11/12** `.axaml`, FluentTheme plus the ported `Styles.xaml` | Medium |
| GSMTC (`MediaSessionService.cs`) | System media sessions: play/pause, next/previous, seek, metadata, timeline | **MPRIS2 over D-Bus** (`org.mpris.MediaPlayer2.*`) using `Tmds.DBus.Protocol` (Avalonia already depends on it) | Medium |
| Core Audio / WASAPI (`AudioMixerService.cs`, `Interop/CoreAudio.cs`, `AudioRouting.cs`) | Per-app volume and mute, output devices, master volume | **PulseAudio client API (`libpulse`) via P/Invoke**. It works on PulseAudio *and* PipeWire (`pipewire-pulse`), so it covers every mainstream distro | Medium–high |
| UI Automation / `WM_APPCOMMAND` (`PlayerCommander.cs`) | Control players that have no system media controls | **Mostly not needed.** VLC, mpv (with `mpv-mpris`), Celluloid, Rhythmbox, Elisa, Strawberry, Audacious and Spotify all speak MPRIS. Players without it get a volume-only row, like games do today | Drop it |
| AUMID / package lookup (`Identity.cs`) | Map a session to an app name and icon | MPRIS `DesktopEntry` / `Identity` → `.desktop` files; D-Bus `GetConnectionUnixProcessID` → `/proc/<pid>` ↔ Pulse `application.process.id` | Medium |
| `IconService.cs` | Exe and Store-app icons | freedesktop icon-theme lookup (`hicolor` plus the current theme, Flatpak and Snap export folders), SVG through `Svg.Skia` | Low |
| `Hotkey.cs` (`RegisterHotKey`) | Global shortcut | X11: `XGrabKey`. Wayland: **XDG portal `GlobalShortcuts`**. Everywhere: a `--toggle` command for the desktop's own shortcut settings | High (per desktop) |
| Notification-area icon (`ShellHost.cs`) | Hide to tray | Avalonia `TrayIcon` → **StatusNotifierItem** over D-Bus | Low, but GNOME has no tray (see §6) |
| `Backdrop.cs` (DWM acrylic) | Glass effect | KDE blur (Avalonia `AcrylicBlur`/`Blur` on KWin). Elsewhere hidden, or left to the compositor (Hyprland blur rules) | Low |
| `Taskbar.cs` | Taskbar button only while minimized | `ShowInTaskbar` toggle. Hidden on compositors without minimize (Hyprland, Sway) | Low |
| `StartupManager` (`HKCU\…\Run`) | Start with Windows | `~/.config/autostart/*.desktop` (XDG autostart). Flatpak: Background portal | Low |
| Mutex single instance (`App.xaml.cs`) | One copy only | Unix socket in `$XDG_RUNTIME_DIR`, which also carries `--toggle`/`--show` | Low |
| `%LOCALAPPDATA%` | `settings.json`, `app.log` | `$XDG_CONFIG_HOME/FloatingMediaController/settings.json`, `$XDG_STATE_HOME/FloatingMediaController/app.log` | Trivial |
| `MemoryTrimmer`, `MtaWorker` | Windows working-set trim, COM thread | Dropped; Pulse gets its own threaded main loop | Trivial |
| `BrowserBridgeServer.cs` | Loopback WebSocket server | **Unchanged.** It is plain `System.Net.Sockets` | None |
| `Segoe Fluent Icons` / `Segoe UI` fonts | Glyphs and text | Segoe may not be redistributed. Bundle **Fluent UI System Icons** (MIT) as the icon font and **Selawik** (Microsoft's OFL, metric-compatible stand-in for Segoe UI) as the UI font. Phase 0 showed the result matches the Windows look closely | Low, but touches every glyph |

### Linux-specific behaviour to keep in mind

- **Browser rows, deduplicated as on Windows.** Chrome and Firefox publish MPRIS players (`org.mpris.MediaPlayer2.chromium.instance<PID>`, `…firefox.instance_…`). When the extension for that browser is connected, hide those players, the way the widget hides the browser's GSMTC entry today. Match on the bus owner's PID and the browser process tree.
- **Calls.** Pulse/PipeWire streams carry `media.role = "phone"` for many call apps. Combine that with the existing process-name list (`zoom`, `discord`, `teams-for-linux`, `slack`, `signal-desktop`, `telegram-desktop`). Calls stay volume-only and are skipped by Pause all and Mute all, as now.
- **Linux equivalents for the "other apps" list.** Replace WSL and Hyper-V with Wine/Proton games (`wine*-preloader`, `steam`), VMs (`qemu-system-*`, `VirtualBoxVM`, GNOME Boxes), Waydroid.
- **No "communications device".** Linux has no such role, so that part of the output-device logic is dropped.
- **Per-app output device.** `pa_context_move_sink_input_by_index`. WirePlumber or `module-stream-restore` remembers the choice, like Windows does.
- **Possible extra (not a dependency):** browsers on Linux often open **one audio stream per tab or per player**. This could later allow real device routing per tab. Check it during Phase 0 before relying on it.

---

## 3. Repository and code structure

### Two repositories, one protocol

| | `FloatingMediaController` (main) | `FloatingMediaController-Linux` (this one) |
|---|---|---|
| Windows app (WPF) | ✅ unchanged | — |
| Browser extension (Chrome, Firefox) | ✅ the only source, published to the stores | links to the main repo and the store pages |
| Bridge protocol | ✅ defined in `docs/how-it-works.md#bridge-protocol` | **follows** it: no protocol changes made here alone |
| Linux app (Avalonia) | — | ✅ |

**Rules that keep them compatible:**

1. **The main repository owns the protocol.** If Linux ever needs a new message or field, it is added there first (to the extension and the Windows widget, in a backward-compatible way), then used here.
2. **Shared C# is vendored, not forked by hand.** Platform-neutral files are copied from a pinned upstream commit into `src/FloatingMediaController.Linux.Core/Upstream/` (and the tests that cover them into `tests/…/Upstream/`): `BrowserBridgeServer.cs`, `Identity.cs` (site names and matching rules) and the snapshot records. `shared/upstream.json` records the commit and the files; the few Linux changes are patches in `shared/patches/`. `scripts/sync-upstream.py` re-creates them, and CI fails if a vendored file differs from what the pinned commit plus the patches give. *(Done in Phase 1: see [phase1-notes.md](phase1-notes.md).)*
3. **A CI compatibility test** fetches the main repository's extension at the pinned commit (and, as an early warning, at `main`) and plays a test page in headless Chromium against the Linux bridge, reusing the main repository's `tests/sites` approach. Any extension change that breaks Linux shows up here, without touching the main repository. *(Done in Phase 1.)*
4. Version policy: the Linux app states which extension versions it supports (e.g. "extension ≥ 1.6"), and logs the version from the extension's `hello` message.

### Layout

```
FloatingMediaController-Linux/
  README.md                          download, extension links (→ main repo / stores), desktop notes
  docs/
    linux-port-plan.md               this plan
    phase0-findings.md               what was verified, how, and what is left
    phase1-notes.md                  the shared code: how it is vendored, results, upstream proposals
  spikes/                            Phase 0 prototypes (kept for reference and reruns)
    AudioProbe/                      MPRIS + libpulse + matching + tray/portal detection
    WindowSpike/                     Avalonia window: transparency, topmost, position, drag, tray
    scripts/                         headless test harness (X11, Sway, Mutter, KWin, tray, footprint)
  shared/upstream.json, shared/patches/   the pinned upstream commit, what is vendored, Linux patches
  scripts/sync-upstream.py           re-create / --check / --update the vendored files
  src/FloatingMediaController.Linux.Core/   everything below the UI (Phases 1–2)
    Upstream/                        vendored from the main repository: never edited by hand
    Infrastructure/Log.cs            the upstream Log API, writing to $XDG_STATE_HOME
    Services/                        MprisMediaSource, PulseAudioMixer, StreamMatcher, Artwork
    Platform/                        XdgPaths, ProcFs, LinuxNames, DesktopEntries, IconTheme, SingleInstance
    Interop/                         LibPulse (libpulse.so.0), LibC (statx)
  src/FloatingMediaController.Linux/ (Phase 3)   the Avalonia app, referencing Core
    Platform/DesktopEnvironment.cs, WindowPlacement.cs (EWMH + compositor IPC),
             GlobalShortcuts.cs, Tray.cs, XdgAutostart.cs, X11.cs
    ViewModels/                      ported from the main repository, WPF types replaced
    Views/  MainWindow.axaml, SettingsWindow.axaml, Themes/Styles.axaml
  tests/FloatingMediaController.Linux.Tests/   Upstream/ (vendored tests) + Linux/ (unit tests)
  tests/FloatingMediaController.Linux.IntegrationTests/   the services against a real bus and sound server
  tests/FakeMprisPlayer/             a scripted MPRIS player for those tests
  tests/integration/session.sh       private D-Bus session + PipeWire or PulseAudio + two null sinks
  tests/BridgeHost/                  the shared bridge in a console app, for the extension test
  tests/extension-compat/            the real extension in headless Chromium against the Linux bridge
  packaging/linux/                   .desktop, metainfo, icons, nfpm.yaml, AppImage, AUR, Flatpak, compositor rules
  .github/workflows/ci.yml
```

### Why not a Core project shared by both repositories?

(This repository has its own `Linux.Core` project, which holds the vendored files. That is different: the Windows app does not use it.) A `Core` project shared by both apps would need a refactor of the Windows app first. That is exactly the disruption this repository avoids. Vendoring about 1,500 lines of platform-neutral code, with an automated drift check, costs far less. If both apps later move to one UI (Avalonia also runs on Windows), the repositories can be merged then, deliberately.

### Alternatives considered

| Option | Why not (for now) |
|---|---|
| **Avalonia** ✅ | XAML/C#, reuses ViewModels and themes; NativeAOT, tray, transparency and XWayland all verified in Phase 0 |
| Uno Platform | Viable, but heavier, and further from WPF's desktop window model |
| GTK4 via GirCore + gtk4-layer-shell | Native Wayland, but a full UI rewrite, and GNOME has no layer-shell |
| Qt/QML, Rust + Tauri/GTK | Rewrite of everything, including the bridge |
| Electron | Fails the "<0.5 % CPU, <45 MB" goal |

---

## 4. The Linux services in more detail

### 4.1 MPRIS source (`MprisMediaSource`)

- On start: `ListNames` on the session bus, filtered on `org.mpris.MediaPlayer2.`. Watch `NameOwnerChanged` for players that appear and leave.
- Per player: read `PlaybackStatus`, `Metadata` (`xesam:title`, `xesam:artist`, `mpris:artUrl`, `mpris:length`, `mpris:trackid`), `Position`, `CanGoNext`, `CanGoPrevious`, `CanSeek`, `CanPlay`, `CanPause`. Subscribe to `PropertiesChanged` and `Seeked`.
- **Position is not signalled.** MPRIS only sends `Seeked`, so keep the existing approach: interpolate from the last position plus `Rate`, and re-read `Position` on `Seeked`, on play-state changes, and on the existing 1-second progress timer while visible.
- Commands: `PlayPause`, `Next`, `Previous`, `SetPosition(trackId, µs)`, falling back to a relative `Seek`.
- `mpris:artUrl` can be `file://`, `http(s)://` or `data:`. Allow `file://` **only** for MPRIS (players such as Spotify and Rhythmbox cache art locally) and keep the existing rejection of `file:` for extension-supplied artwork.
- Identity: `GetConnectionUnixProcessID(busName)` → PID → `/proc/<pid>/exe`, `comm`, `cgroup` (the cgroup reveals Flatpak and Snap app ids). Then `DesktopEntry` → `.desktop` → name and icon.

### 4.2 Audio (`PulseAudioMixer`)

- P/Invoke `libpulse.so.0` with `pa_threaded_mainloop` on its own thread, replacing `MtaWorker`. `pa_context_subscribe(SINK | SINK_INPUT | SERVER)` makes it event-driven, matching today's "almost no polling" design.
- Sink inputs = per-app streams. Use `application.process.id`, `application.process.binary`, `application.name`, `application.icon_name`, `media.role`, `pipewire.access.portal.app_id` (Flatpak). *(Phase 2: `pipewire.sec.pid` is not exposed by pipewire-pulse 1.0, so a claimed PID is trusted only when that process runs the same program; streams made by modules are recognized by having no client. See [phase2-notes.md](phase2-notes.md#found-on-the-way).)*
- Several streams per app (Chrome, Electron, games) are grouped by process tree into one row, as Windows groups sessions by process. Setting the volume applies to every stream in the group.
- Volume: `pa_cvolume` per channel, set proportionally to keep the balance (the same idea as the existing `ChannelSessionVolume`). Map the slider to percent of `PA_VOLUME_NORM` (the scale `pavucontrol` shows), so the numbers match what users see elsewhere. Verified in Phase 0: 80 %/40 % → 50 % gave 50 %/25 %.
- Master: default sink volume and mute → `SystemOutput`. "Linux muted" banner, same as the "Windows muted" banner.
- Devices: sinks, ignoring monitors. `pa_context_set_default_sink` and `move_sink_input`.
- **Why not native PipeWire?** `libpipewire` is more complex, and Ubuntu 22.04, Debian 11 and some others still run PulseAudio. `pipewire-pulse` is on every PipeWire distro. A PipeWire backend can be added behind `IAudioMixer` later if ever needed.
- Fallback when `libpulse.so.0` cannot be loaded: the app still runs, showing MPRIS and browser rows without per-app volume rows, plus a one-line notice.

### 4.3 Matching MPRIS players and browser tabs to audio streams

Reuse `AppMatcher` with Linux keys, in this order:
1. Same PID, or the stream's PID is a descendant of the MPRIS owner PID (browsers, Electron).
2. Same Flatpak/Snap app id (cgroup ↔ `pipewire.access.portal.app_id`).
3. `.desktop` id ↔ `application.icon_name` / `application.name` (normalized).
4. Binary name.

Unit-test this with fixture data captured from real systems, like the existing Opera GX and Store-app matching tests.

---

## 5. UI port (WPF → Avalonia)

1. **Styles first.** Port `Themes/Styles.xaml` (buttons, sliders, scrollbar, menus, tooltips) and `ThemeService`. All 7 themes keep their colours. The existing "every theme defines every brush the XAML uses" test is ported and runs against the `.axaml`.
2. **Main window.** `SystemDecorations="None"`, `TransparencyLevelHint="Transparent"`, `Topmost`, `CanResize="False"`, `SizeToContent`. Drag via `BeginMoveDrag`. Wheel-to-volume, seek bar, pill mode and the idle pill map one to one onto Avalonia controls and behaviours.
3. **Settings window.** A straight port. Options the current desktop cannot honour are **hidden, not greyed out**, driven by `IPlatformCapabilities` (acrylic, minimize to taskbar, close to tray when there is no tray).
4. **Glyphs and fonts.** Bundle Fluent UI System Icons (subset) and Selawik, and replace the Segoe code points with a mapping table (started in the window spike). Check the result in all 7 themes against Windows screenshots.
5. **Without a compositor** (bare X11 sessions, XFCE with compositing off): there is no translucency. Detect it (`_NET_WM_CM_S0`) and fall back to an opaque panel with square corners, so the widget never shows black corners.
6. **HiDPI and fractional scaling.** Avalonia follows `Xft.dpi` and the XWayland scale. Test 100 %, 125 %, 150 % and 200 %.

---

## 6. Desktop and compositor support

### 6.1 Window mode

- **Default: XWayland on Wayland, native X11 on X11.** Under XWayland, the app can set its own position, keep itself on top and restore its position, as on X11. On native Wayland (`xdg-shell`) an app may neither set nor read its position, which would break "comes back in the same place" and the floating-widget idea.
- **Optional later: a native `wlr-layer-shell` overlay mode** for compositors that support it (KDE, Hyprland, Sway, niri, river, COSMIC; *not* GNOME). This gives a true always-on-top overlay at fixed screen corners. It needs a native Wayland path, so plan it for when Avalonia's Wayland backend is usable, or as a small separate shell. Phase 6+.
- Set **`WM_CLASS` / app id `FloatingMediaController`** and window type **`_NET_WM_WINDOW_TYPE_UTILITY`** so tiling WMs can match it and many float it by default.

### 6.2 Feature matrix (✓ = verified headlessly with the real app, Phase 0 or 4; ◻ = needs a real machine)

Phase 4 checks: `tests/ui/compositors.sh` and `tests/ui/shortcuts.sh`, described in [phase4-notes.md](phase4-notes.md).

| Desktop (session) | Always on top | Position restore | Tray / hide to tray | Global shortcut | Glass |
|---|---|---|---|---|---|
| **GNOME** (Ubuntu, Fedora WS, Debian): Wayland | ✅ ✓ Mutter | ✅ ✓ via XWayland | ⚠️ only with the AppIndicator extension (on by default in Ubuntu) ◻. Absence detected ✓ | portal on GNOME 48+ ◻ (portal code ✓ with KDE's backend); otherwise `--toggle` shown ✓ | ❌ tinted only |
| GNOME on X11 (older releases; **GNOME 49+ and Fedora 43+ have no X11 session**) | ✅ ✓ (EWMH, as X11 below) | ✅ ✓ | ⚠️ as above | ✅ ✓ X11 key grab | ❌ |
| **KDE Plasma**: Wayland | ✅ ✓ KWin | ✅ ✓ | ✅ SNI ✓ (protocol) | portal ✓ session + bind with KDE 5.27's backend; a real key press ◻ (needs full Plasma) | ✅ KWin blur ◻ (needs KWin's OpenGL compositing) |
| KDE Plasma: X11 | ✅ ✓ kwin_x11 | ✅ ✓ | ✅ SNI ✓ | ✅ ✓ X11 key grab | ✅ ✓ KWin blur |
| **Hyprland** | ✅ via IPC `pin` (commands ✓ against a fake socket; compositor ◻) | ✅ via IPC `movewindowpixel` (same) | ✅ Waybar tray ◻ | portal ◻, or `bind = … exec, fmc --toggle` (shipped rules) | ✅ compositor blur (its own setting) |
| **Sway / i3** | ✅ ✓ floats (UTILITY type); sticky via IPC ✓ | ✅ ✓ **via IPC** ✓ | ✅ swaybar / Waybar ◻ | `bindsym … exec fmc --toggle` (shipped rules) ✓ offered | ❌ |
| **niri** | floats via IPC (commands ✓ against a fake socket; compositor ◻); no pin in niri | ✅ via IPC `MoveFloatingWindow` (same) | ✅ Waybar ◻ | `--toggle` bind (shipped rules) | ❌ |
| **COSMIC** (Pop!_OS 24.04) | expected ✅ ◻ | expected ✅ ◻ | ✅ SNI applet ◻ | `--toggle` via custom shortcut | ❌ |
| X11: Cinnamon, MATE, XFCE, Budgie | ✅ ✓ (Openbox+picom) | ✅ ✓ | ✅ ✓ icon registered, menu, `--show` | ✅ ✓ X11 key grab | ❌ (only with a compositor; fallback without one ✓) |

HiDPI: ✓ 1×, 1.5×, 2× through `Xft.dpi`. Mixed-DPI multi-monitor ◻.

### 6.3 What this needs in code

- **`DesktopEnvironment` detection:** `XDG_SESSION_TYPE`, `XDG_CURRENT_DESKTOP`, `WAYLAND_DISPLAY`, `HYPRLAND_INSTANCE_SIGNATURE`, `SWAYSOCK`, `NIRI_SOCKET`. Log it at start-up; it is the first thing to ask for in bug reports.
- **Global shortcut chain:** (1) the XDG portal `GlobalShortcuts`, if the portal reports it; (2) on X11 sessions, `XGrabKey`; (3) otherwise Settings shows *"Your desktop doesn't let apps set shortcuts. Bind this command instead:"* with `floating-media-controller --toggle` and a Copy button, plus a ready-made snippet for Hyprland, Sway or GNOME. The `--toggle` path keeps today's state rules (minimize, restore, glow on the pill).
- **Tray detection:** check for `org.kde.StatusNotifierWatcher` on the session bus. If it is absent, set the "close hides to tray" default to **off** and explain why in Settings. Otherwise ✕ would make the widget unreachable on stock Fedora GNOME.
- **Compositor IPC first, rules second.** On Sway/i3 (`SWAYSOCK`/`I3SOCK`), Hyprland (`HYPRLAND_INSTANCE_SIGNATURE`) and niri (`NIRI_SOCKET`) the app sends the move and pin commands itself. Phase 0 showed this works on Sway.
- **Shipped compositor rules** in `packaging/linux/compositor-rules/`, shown in the docs and offered as copyable text in Settings when a tiling compositor is detected. For example, Hyprland:
  ```
  windowrule = float, pin, noborder, noshadow, class:^(FloatingMediaController)$
  ```
  Sway:
  ```
  for_window [class="FloatingMediaController"] floating enable, sticky enable, border none
  ```
  Use the rule syntax of the compositor version being documented; Hyprland's has changed more than once.
- **Autostart:** `~/.config/autostart/floating-media-controller.desktop` (GNOME, KDE, XFCE, Cinnamon, MATE, Budgie, COSMIC). For Hyprland and Sway, show the `exec-once` / `exec` line to add instead. Respect `Hidden=true`, the way "switched off in Startup apps" is respected on Windows.

---

## 7. Phases

| # | Phase | Contents | Done when | Est. |
|---|---|---|---|---|
| 0 | **Risk spike** ✅ *done* | Avalonia window on X11, GNOME, KDE and Sway; MPRIS + libpulse probe; tray; footprint. See [phase0-findings.md](phase0-findings.md) | — | ✅ |
| 1 | **Repository and shared code** ✅ *done* | Vendor the platform-neutral files from the main repository (`shared/upstream.json`, sync script, drift check). Port the bridge stress tests and unit tests that cover the vendored code, so they run on Linux. Extension compatibility test. See [phase1-notes.md](phase1-notes.md) | — | ✅ |
| 2 | **Linux services** ✅ *done* | `MprisMediaSource` (one player per connection) and `PulseAudioMixer` (event-driven, reconnecting); matching; `.desktop` and icon-theme lookup; XDG paths; single instance + `--toggle`. Integration tests on PipeWire and PulseAudio. See [phase2-notes.md](phase2-notes.md) | — | ✅ |
| 3 | **Avalonia UI** ✅ *done* | Port the ViewModels; styles + the 7 themes, main window, pill, settings; subset icon font; capability-driven options. See [phase3-notes.md](phase3-notes.md) | — | ✅ |
| 4 | **Desktop integration** ✅ *done* | `WindowPlacement` (EWMH + Sway/Hyprland/niri IPC), shortcut chain, tray detection, autostart, no-compositor fallback, HiDPI; the remaining checks from the findings page on real machines. See [phase4-notes.md](phase4-notes.md) | Every row of §6.2 marked ✓ — done headlessly; the ◻ cells go to the beta testers (Phase 6) | ✅ |
| 5 | **Packaging and CI** ✅ *done* | NativeAOT release assets (§8), docs. See [phase5-notes.md](phase5-notes.md) | A `v*` tag produces AppImage, tar.gz, deb, rpm and AUR | ✅ |
| 6 | **Public beta** 🟡 *in progress* | "Linux (beta)" release: [v0.6.0](https://github.com/sarthak-panda/FloatingMediaController-Linux/releases/tag/v0.6.0), published 2026-12-16 (0.x versions are GitHub pre-releases); issue templates and [beta.md](beta.md) with known limitations; the main repository's README gets one line linking here (a small PR, whenever wanted) | Two weeks with no blocking issues on Ubuntu, Fedora, Arch + KDE and Arch + Hyprland | 2+ wks |
| 7 | Optional | Flatpak/Flathub, native Wayland layer-shell mode, PipeWire backend | — | — |

**From now to a public beta: about 11–13 weeks.**

---

## 8. Builds, packaging and distro coverage

### Binary

- `dotnet publish -r linux-x64` and `-r linux-arm64`, **self-contained**. Try **NativeAOT** (Avalonia supports it; `Tmds.DBus.Protocol` is AOT-friendly; the libpulse P/Invoke uses `LibraryImport`). NativeAOT means fast start, a small download and likely lower RAM than the WPF build.
- Runtime dependencies: `libpulse0`, `libX11`, `libxcb`, `libICE`, `libSM`, `libXcursor`, `libXext`, `libXfixes`, `libXi`, `libXrandr`, `libfontconfig`, a D-Bus session bus. All of these are on any desktop install. **Done in Phase 5:** NativeAOT with invariant globalization (no ICU), built on Ubuntu 22.04 so it needs glibc 2.34 at most ([phase5-notes.md](phase5-notes.md)).

### Release assets

| Asset | For | Tool |
|---|---|---|
| `…-linux-x64.AppImage`, `…-linux-arm64.AppImage` | Any distro, no install | `appimagetool` (runtime type 2, no FUSE 2 dependency) |
| `…-linux-x64.tar.gz` | Manual install, packagers | tar |
| `…_amd64.deb` | Ubuntu, Pop!_OS, Mint, Debian, elementary, Zorin | **nfpm** (one YAML for deb and rpm) |
| `…x86_64.rpm` | Fedora, openSUSE, RHEL clones | nfpm |
| AUR `floating-media-controller-bin` | Arch, Manjaro, EndeavourOS, CachyOS | `PKGBUILD` in `packaging/linux/aur`, published by a release job |
| Flathub (Phase 7) | Everything, sandboxed | Needs `--share=network` (loopback server), `--socket=pulseaudio`, `--talk-name=org.mpris.MediaPlayer2.*`, `--talk-name=org.kde.StatusNotifierWatcher`. **Note:** inside the sandbox, other apps' `/proc` entries are hidden, so app matching and icons are weaker. Ship it, but list it as the reduced option. |
| Snap | — | **Skip.** Strict confinement can't control other apps' MPRIS players without manual interface connections. |

Every package installs the `.desktop` file, the icons (hicolor plus a scalable SVG) and the AppStream `metainfo.xml`.

### Test matrix (VMs, e.g. with `quickemu` or GNOME Boxes)

| Distro | Desktop / session | Audio server |
|---|---|---|
| Ubuntu 24.04 LTS / 26.04 LTS | GNOME Wayland (+ X11 on 24.04) | PipeWire |
| Ubuntu 22.04 LTS | GNOME Wayland | **PulseAudio** (covers the non-PipeWire path) |
| Pop!_OS 24.04 | COSMIC | PipeWire |
| Fedora Workstation (latest) | GNOME Wayland only | PipeWire |
| Fedora KDE (latest) | Plasma 6 Wayland | PipeWire |
| Arch | Hyprland + Waybar, Sway, Plasma X11 | PipeWire |
| Linux Mint 22 | Cinnamon X11 | PipeWire |
| Debian 13 | GNOME / XFCE | PipeWire |

Browsers to test with the extension: Chrome (.deb/.rpm), Chromium, Firefox (Ubuntu's **Snap** and Fedora's RPM), Brave, Vivaldi, a Flatpak browser. The extension itself needs no changes, but the deduplication of each browser's MPRIS entry does need checking against every browser.

---

## 9. CI (`.github/workflows/ci.yml` in this repository)

- **Build and unit tests** on `ubuntu-latest`, including the vendored bridge tests, plus the **upstream drift check** (`scripts/sync-upstream.py --check`). *(In place since Phase 1.)*
- **Headless integration** *(in place since Phase 2)*: `tests/integration/session.sh` (`dbus-run-session` + PipeWire or PulseAudio with null sinks) and a scripted MPRIS player whose child plays through `pacat`; list, control, volume, mute, move and reconnect checks, on both sound servers. *Phase 3:* the real widget under Xvfb + Openbox + picom against scripted sources, all themes, Settings and the pill (`tests/ui/demo.sh`, screenshots kept as an artifact). Headless Sway and Mutter come with Phase 4.
- **Extension compatibility** *(in place since Phase 1)*: fetch the main repository's `extension/` at the pinned commit (must pass) and at `main` (warning only, and weekly), load it in headless Chromium, play a test page, and assert that the Linux bridge lists the tab and that play, pause, volume, mute and seek work.
- **Release**: NativeAOT `linux-x64` and `linux-arm64` → AppImage, tar.gz, deb, rpm, and an AUR push. Set `AVALONIA_TELEMETRY_OPTOUT=1` for every job.

---

## 10. The extension

- **No changes are needed for Linux.** This repository doesn't copy it. Its README links to the store pages and to the main repository's `extension/` for building from source.
- Later, as small optional PRs to the main repository (none needed for the beta): change the manifest description from "Windows widget" to "widget for Windows and Linux", and add a "Linux" link in the main README.
- Sleeping tabs, the YouTube adapter, call detection and the security checks (loopback only, extension origins only) behave the same on Linux, because the Linux app vendors the same bridge server.

---

## 11. Risks and open questions

| Risk | Impact | Mitigation |
|---|---|---|
| GNOME's handling of "always on top" or position for XWayland windows changes, or **XWayland becomes optional** | The widget behaves like a normal window | **Phase 0: passed on Mutter 46 and KWin 5.27.** Recheck on each new GNOME release in CI (Mutter headless). Keep the native-Wayland layer-shell plan ready (not GNOME). On GNOME, document a small GNOME Shell extension or "Always on top" from the window menu as the fallback |
| Hyprland and Sway need user config | A worse first experience | Floating works without rules (UTILITY type ✓). Position and pin go over compositor IPC (✓ on Sway). Rules only as a fallback |
| Matching misses in Flatpak and Snap apps | Duplicate rows, or rows without volume | cgroup / portal app-id matching; fixture tests captured from real systems; a "report this row" log line |
| Pulse volume curves differ from GNOME/KDE sliders | "My 50 % isn't their 50 %" | Use percent of `PA_VOLUME_NORM`, the scale `pavucontrol` and the desktop sliders show (as in the AudioProbe) |
| No tray on stock GNOME | Widget unreachable after ✕ | Detect the SNI watcher; ✕ exits when there is no tray; `--show` command |
| Segoe glyph licence | Can't ship Windows fonts | Fluent UI System Icons (MIT) |
| Two repositories drift apart | A feature lands on Windows only, or the protocol breaks | Vendored files with a drift check; the extension compatibility job in CI; the main repository owns the protocol |
| VLC and others register MPRIS twice (✓ seen in Phase 0) | Duplicate rows | Deduplicate players by PID |
| Wine/Proton games appear as `wine64-preloader` | Unclear row names | Read `application.name` and Steam's `SteamAppId` env from `/proc/<pid>/environ` (same user, so readable) to name them |

---

## 12. Next steps

1. ~~Create the GitHub repository and push this folder.~~ Done.
2. ~~Phase 1: the vendored bridge with its tests, and the extension test.~~ Done.
3. ~~Phase 2: the real services.~~ Done.
4. ~~Phase 3: the Avalonia UI and the view models.~~ Done.
5. Phase 4: desktop integration (the items are listed in [phase3-notes.md](phase3-notes.md#left-for-phase-4)).
6. Optional, whenever convenient: the small upstream changes listed in [phase1-notes.md](phase1-notes.md#changes-worth-proposing-upstream).
7. In parallel, whenever hardware is available: the four "still to verify" items in the findings.
