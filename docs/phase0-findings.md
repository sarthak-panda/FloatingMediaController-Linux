# Phase 0 findings

*Run on 15 December 2026 in an Ubuntu 24.04 container: headless compositors, no GPU, no real sound card. To rerun everything, see [the spike scripts](../spikes/scripts).*

**Verdict: no blockers. The plan holds.** Every risky assumption that could be checked headlessly was confirmed. There were two surprises, both with a clean fix:

- Sway ignores the position the app asks for.
- VLC publishes itself twice on MPRIS.

Three items still need real hardware or newer desktops (see the end of this page).

![Windows (left, from the main README) and the Linux port (right), same made-up content, both at 2× scale](phase0/windows-vs-linux.png)

*Left: the Windows app. Right: the Avalonia port on Linux (X11 + compositor), rendered by `spikes/scripts/compare.sh`.*

## 1. Audio and media (`spikes/AudioProbe`)

Test setup: PipeWire 1.0.5 + WirePlumber + pipewire-pulse, two virtual outputs ("Speakers", "Headphones"), VLC 3.0.20 playing over MPRIS, and `paplay` as an app without media controls.

| Check | Result |
|---|---|
| List MPRIS players with status, position, length, track id, and can-next/prev/seek | ✅ |
| Play / Pause through MPRIS | ✅ status changes within ~1 s; the PulseAudio stream turns **corked** while paused |
| Seek (`SetPosition` with the track id) | ✅ asked for 42 s, read back 43.1 s one second later |
| Per-app volume through **libpulse** (P/Invoke, works on PipeWire) | ✅ |
| **Balance kept** when changing volume | ✅ a stream at 80 %/40 % set to 50 % became 50 %/25 %, like `ChannelSessionVolume` on Windows |
| Per-app mute | ✅ |
| Move one app to another output device | ✅ |
| Default output and master volume | ✅ `server=PulseAudio (on PipeWire 1.0.5)`, default sink listed |
| **Matching** MPRIS player ↔ audio stream | ✅ by PID (`GetConnectionUnixProcessID` = `application.process.id`) |
| **Event-driven** (no polling) | ✅ `PropertiesChanged`, `Seeked`, `NameOwnerChanged` and PulseAudio subscribe events all arrived, each within milliseconds of the action |

**Surprises and decisions:**

1. **VLC registers two MPRIS names** (`…vlc` and `…vlc.instance2889`) over two D-Bus connections. Every signal therefore arrives twice. **Deduplicate players by PID** (keeping the shortest name), otherwise VLC shows two rows. Chrome and Firefox register one name per instance, so the same rule covers them.
2. `paplay` reports `application.process.binary = pacat`. Binary names in PulseAudio aren't always the program the user started, so **matching keeps PID as the first key**.
3. When a stream's volume changes, VLC also reports it on MPRIS `Volume`. The widget must take the volume from **one** source (PulseAudio) and ignore MPRIS `Volume`, or the slider jitters.
4. A paused player's stream stays in the list as `corked`. That matches the Windows "session inactive" state, and the "apps without media controls appear after 1.5 s of sound" rule can use it directly.
5. Slider ↔ volume: use **percent of `PA_VOLUME_NORM`** (the scale pavucontrol, GNOME and KDE show), not `pa_sw_volume_from_linear`.

## 2. Window (`spikes/WindowSpike`, Avalonia 12.2.1)

The spike window is borderless, transparent, always on top and kept out of the taskbar. It asks for position **1200,80**, sets `WM_CLASS=FloatingMediaController` and window type `UTILITY` through a few Xlib calls, and reports what it got.

| Desktop (how tested) | Session | Saved position | Always on top | Transparency | Notes |
|---|---|---|---|---|---|
| X11, no window manager (Xvfb) | X11 | ✅ 1200,80 | ✅ `_NET_WM_STATE_ABOVE` | ⚪ none: no compositor. Detected via `_NET_WM_CM_S0`; corners stay square | fallback works as planned |
| **X11 Openbox + picom** (≈ XFCE, MATE, Cinnamon, i3+picom) | X11 | ✅ | ✅ | ✅ | **drag works**: moved exactly 300 px left and 198 px down |
| **GNOME: Mutter 46.2** headless | Wayland + XWayland | ✅ **1200,80 honoured** | ✅ stayed above a focused xterm | ✅ | the plan's biggest open risk: **passed** |
| **KDE: KWin 5.27** virtual | Wayland + XWayland | ✅ | ✅ (`ABOVE` + `STAYS_ON_TOP`) | ✅ | Plasma 6 (KWin 6) still to check on real hardware |
| **Sway 1.9** headless | Wayland + XWayland | ❌ centred, request ignored (even when asked again after mapping) → ✅ **via Sway IPC** `move position 1200 80, sticky enable` | ✅ floats **without any rule** thanks to the `UTILITY` type | ✅ | Sway doesn't let XWayland clients place themselves |

**Decisions from these results:**

- **Keep XWayland as the default on Wayland.** It gives saved position and always-on-top on GNOME and KDE with no user setup. Avalonia 12 has no native Wayland backend anyway.
- **Set the window type to `UTILITY`** (done in `X11.cs`). Tiling compositors float the widget on their own, so Sway and i3 need no user rule just to float it.
- **On Sway, i3, Hyprland and niri, the app positions itself over the compositor's IPC socket** (`SWAYSOCK`/`I3SOCK`, `HYPRLAND_INSTANCE_SIGNATURE` → `hyprctl dispatch movewindowpixel` / `pin`, `NIRI_SOCKET`). This replaces "please add a window rule" for most users. The documented rules stay as a fallback.
- **No compositor → opaque panel.** Avalonia reports `ActualTransparencyLevel = None`, which is enough to switch styles.

## 3. Looking the same as on Windows

The first window spike tested only window behaviour, and it looked plainer than the Windows widget. The spike now **ports `MainWindow.xaml` and `Themes/Styles.xaml` directly**: same layout, sizes, margins, Midnight brushes (computed as `ThemeService.BrushColors` does), icon buttons with hover plates, round accent play buttons, thin 4 px sliders with the 12 px knob, the bordered output-device picker, artwork with an app badge, the 12 px corners with a drop shadow, and the row hover fade. The screenshot above compares the result with the Windows README image.

What makes the difference:

| Windows | Linux replacement | Why |
|---|---|---|
| Segoe UI Variable | **Selawik** (Microsoft, SIL OFL), regular + semibold, bundled | Segoe may not be redistributed. Selawik is Microsoft's own metric-compatible open stand-in, so the text widths and the layout stay the same |
| Segoe Fluent Icons | **Fluent UI System Icons** (Microsoft, MIT), bundled | same design language; a code-point table maps each glyph (e.g. `E768→F605` play, `E769→F5A1` pause, `E892→F628` previous) |
| WPF `DropShadowEffect` | Avalonia `BoxShadow="0 3 18 0 #73000000"` | same blur and offset; needs a compositor (without one the panel is drawn opaque, as planned) |
| WPF storyboard on row hover | Avalonia `DoubleTransition` on `Opacity` | same 0.12–0.2 s fade |
| WPF default button border on the picker | explicit `#707070` 1 px border | WPF supplies it implicitly; Avalonia has to be told |

Remaining visible differences are small: Selawik's letter shapes (they are close to Segoe UI but not identical), and a few icons whose Fluent shapes differ slightly from Segoe's (the device icon especially). The real artwork and favicons will come from the media sources, as on Windows.

## 4. Tray, shortcuts, footprint

| Check | Result |
|---|---|
| **Tray icon** (StatusNotifierItem) | ✅ With a StatusNotifierWatcher on the bus (a stand-in for KDE, Waybar and GNOME's AppIndicator extension), Avalonia's `TrayIcon` registered and exposed its 32×32 icon, tooltip and menu ("Show widget", "Exit") over D-Bus. |
| **No tray** detection | ✅ The probe reports "no StatusNotifierWatcher" correctly, so "close hides to tray" can be turned off where it would make the widget unreachable. |
| **Global shortcut** detection | ✅ The probe tells apart "no portal", "portal without GlobalShortcuts" (`InvalidArgs`, as on Ubuntu 24.04 without a backend) and "GlobalShortcuts version N". ⚠️ **Not tested against a real backend** (needs GNOME 48+, Plasma 5.27+ or Hyprland's portal). |
| **Fonts** | ✅ See §3. The icon font is 2.9 MB and Selawik about 250 KB a weight, so **subset the icon font** to the ~40 glyphs used. |
| **Idle CPU** | ✅ 0.25 % (JIT), 0.00 % (NativeAOT) over 20 s |
| **Memory** (software rendering, which is the worst case) | JIT: 185 MB RSS, of which 55 MB is private. **NativeAOT: 133 MB RSS, 42 MB private.** Private memory is what Task Manager's default column shows on Windows, so the Windows target of "<45 MB" is met with AOT. Most of the rest is shared libraries (Skia, Mesa). |
| **NativeAOT** | ✅ Avalonia 12 + the window spike build and run AOT. Download: a **16 MB** `.tar.gz` (25 MB binary + Skia + HarfBuzz). Only warnings: reflection-based `System.Text.Json`, so use source-generated JSON in the real app. |

Other notes:

- Avalonia starts `xdg-desktop-portal` at launch, to read theme settings. That's harmless, but it is why portal warnings appear in logs on minimal systems.
- The `Avalonia.BuildServices` package sends build-time telemetry. Set `AVALONIA_TELEMETRY_OPTOUT=1` in CI and in the docs.

## 5. Still to verify on real machines (before or during Phase 4)

1. **GlobalShortcuts portal**: Ctrl+Alt+M on GNOME 48+ (Fedora, Ubuntu 25.04+), Plasma 6 and Hyprland.
2. **Plasma 6 / KWin 6** and **Hyprland**: Hyprland isn't packaged for Ubuntu 24.04, so it couldn't be run here. Check XWayland position, `pin` over IPC and blur.
3. **Real GPU, HiDPI (125 %, 150 %, 200 %) and multi-monitor** under GNOME and KDE, plus **COSMIC** (Pop!_OS 24.04).
4. **Browsers' own MPRIS entries** (Chrome, Firefox Snap, a Flatpak browser) next to the extension, to tune the deduplication.
