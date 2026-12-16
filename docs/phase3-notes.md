# Phase 3: the Avalonia UI

Phase 3 adds the app itself: `src/FloatingMediaController.Linux`, an Avalonia 12 port of the main repository's WPF window, pill and settings, on top of the Phase 2 services. The test was "side by side with the Windows screenshots":

![Windows and Linux, side by side](phase3/windows-vs-linux.png)

Left: `docs/images/hero.png` from the main repository. Right: the Linux widget, from `tests/ui/demo.sh` (Xvfb + openbox + picom, 2x) with the same sources: a YouTube tab in Edge, Spotify, a video player and a Zoom call. All seven themes, Settings and the pill:

![The seven themes](phase3/linux-themes.png)

![Settings, top and end](phase3/linux-settings.png) ![The pill](phase3/linux-pill.png)

## What there is

| Windows (main repository) | Linux (this repository) | Notes |
|---|---|---|
| `MainWindow.xaml` | `Views/MainWindow.axaml` | The same layout, sizes, margins and templates. Triggers become selector styles; storyboards become `Transitions` and an `Animation` (the glow); `DropShadowEffect` becomes `BoxShadow` |
| `SettingsWindow.xaml` | `Views/SettingsWindow.axaml` | Options the desktop cannot honour are hidden (below). Scrolls when the screen is shorter than the window |
| `Themes/Styles.xaml` | `Themes/Controls.axaml` (control themes, brushes, fonts), `Themes/Styles.axaml` (text styles) | Buttons, sliders, menu, toggle switch, theme swatch and overlay scroll bar ported one for one |
| `ViewModels/MainViewModel.cs` | `ViewModels/MainViewModel.cs` | The upstream file with the Phase 2 changes ([list](phase2-notes.md#for-phase-3-the-view-model)), all done |
| `ViewModels/SessionViewModel.cs` | `ViewModels/SessionViewModel.cs` | Upstream, with `IImage` in place of `ImageSource` |
| `ThemeService`, `SettingsService` | `Infrastructure/Themes.cs`, `Infrastructure/Settings.cs` | Same 7 themes and colours; same `settings.json` keys, in `~/.config/FloatingMediaController/`, through a source-generated serializer (NativeAOT) |
| `CommandManager`, `RelayCommand` | `Infrastructure/Mvvm.cs` | `RelayCommand.InvalidateAll()` stands in for `CommandManager.InvalidateRequerySuggested` |
| Startup registry key | `Platform/XdgAutostart.cs` | `~/.config/autostart/floating-media-controller.desktop`; Hidden=true or X-GNOME-Autostart-enabled=false written by the desktop's own startup settings is honoured |
| Notification-area icon | Avalonia `TrayIcon` (StatusNotifierItem) | Only where a tray host runs |
| Global shortcut | `--toggle`, shown in Settings with per-desktop instructions | Phase 4 registers it (GlobalShortcuts portal, X11 key grab): see [Phase 4 notes](phase4-notes.md) |

Bridge commands are built with `Utf8JsonWriter` (`MainViewModel.Command`) in place of anonymous objects, so NativeAOT needs no reflection; the JSON is the same.

## Fonts and icons

- **Text: Selawik** (Microsoft's OFL stand-in for Segoe UI, metric-compatible), regular and semibold, bundled unchanged. Its Reserved Font Name means the files must not be renamed or edited.
  - Semibold text uses the family name **"Selawik Semibold"** (`UiFontSemibold`, applied to every `TextBlock` with `FontWeight=SemiBold` by one style). That is the name Avalonia gives `selawksb.ttf`: its legacy family name (name ID 1) is "Selawik Semibold".
  - Selawik Semibold is a little heavier than Windows' Segoe UI Variable Semibold. That is the font, not faux bold: Avalonia picks the real 600-weight face with no simulation.
- **Icons: "FMC Icons"**, built by `scripts/build-icon-font.py`. It takes the 20 glyphs the UI uses from Fluent UI System Icons (MIT, tag 1.1.348) and places each at the code point the Windows app uses in Segoe Fluent Icons.
  - So every glyph in the ported XAML (`&#xE768;` for play, and so on) is unchanged.
  - The pin follows the Windows screenshots: an outline pin while pinned (E840) and a crossed-out pin otherwise (E718).
  - The script needs `fontTools`. The font is checked in (4 KB), so building the app does not run it.

## Capability-driven options

`Platform/DesktopEnvironment.cs` works out what the session can do once at start-up (`PlatformCapabilities`). Settings and menus hide what does not apply, rather than greying it out:

| Capability | How it is detected | What it changes |
|---|---|---|
| `HasTray` | `org.kde.StatusNotifierWatcher` has an owner on the session bus | "Close button hides to the notification area" and "Hide to tray" appear; without it, close exits, and Settings says how to bring the widget back |
| `HasCompositor` | X11 `_NET_WM_CM_S0` has an owner | Without one, the panel and menus are drawn opaque, with square corners |
| `CanMinimize` | Not on tiling compositors (Hyprland, Sway, niri, i3) | The minimize button and menu item; `--toggle` makes the widget glow there instead |
| `CanAutostart` | Not on tiling compositors (their own config starts apps) | "Start on login" |
| `CanBlur` | Phase 4: KWin's blur effect is running (`_KDE_NET_WM_BLUR_BEHIND_REGION` on the root window) | "Acrylic glass background". Shortcuts became a backend of their own in Phase 4 ([notes](phase4-notes.md)) |

The detected desktop is logged at start-up (`Desktop: session=wayland desktop=KDE; tray=True; compositor=True`).

## Other Linux changes

- **Output devices.** "Sound settings…" opens the desktop's own panel (GNOME Settings, KDE System Settings, `pavucontrol`, and others, whichever is installed). The system output menu sets the default sink.
- **Row names and icons** come from the player's MPRIS `Identity`, then its `.desktop` entry, then the shared `AppIdentity` names. For streams without a player: the `.desktop` entry, then the stream's own name. Icons come from the icon theme (PNG or SVG).
- **`--toggle`, `--show` and `--quit`** reach the running widget through the Phase 2 single-instance socket. `--toggle` does what the Windows hotkey does, with the same state rules.
- **Cleanup on exit** runs from the lifetime's `Exit` event. In Avalonia 12, `Shutdown()` does not raise `ShutdownRequested`: it is raised only when the session asks the app to end. Before the change, the services were never disposed and quitting could hang.

## How it was tested

- **Unit tests** (`tests/FloatingMediaController.Linux.Tests/App`):
  - desktop detection for GNOME, XFCE and the four tiling compositors, and the capabilities each gets;
  - the autostart entry and Exec quoting by the Desktop Entry spec;
  - the desktop switching autostart off;
  - the seven themes and their colours, opaque without a compositor;
  - settings round trip, clamping and a broken file;
  - the bridge command JSON.
- **`tests/ui/demo.sh`**, run inside `tests/integration/session.sh`, so it has its own D-Bus session and sound server. It runs the real widget under Xvfb + openbox + picom at 2x, against scripted sources:
  - `tests/ui/fake-extension.py`: a WebSocket client with an extension origin that sends the tab snapshot and applies the widget's commands;
  - two fake MPRIS players with their own streams;
  - a `media.role=phone` stream for the call.

  It screenshots every theme, then Settings (top and scrolled to the end) and the pill. It fails if a source never reaches the widget or the widget does not exit cleanly on `--quit`. CI runs it (`ui-demo` job) and keeps the screenshots as an artifact.

```bash
tests/integration/session.sh tests/ui/demo.sh /tmp/fmc-shots
```

Add theme names after the folder to take only those; `FMC_DEMO_KEEP=1` leaves the last widget running.

## Left for Phase 4

Done in Phase 4 except where noted in the [Phase 4 notes](phase4-notes.md).

- Registering the global shortcut (GlobalShortcuts portal on KDE and GNOME 48+, XGrabKey on X11), so Settings can show a shortcut box as on Windows.
- Blur behind the widget on KWin (`CanBlur`), and the "Acrylic glass background" option with it.
- Window placement and pinning through compositor IPC on Sway, Hyprland and niri, and the remaining checks on real machines (GNOME and KDE on Wayland, HiDPI, multi-monitor).
- The tray tooltip that explains hiding the first time: StatusNotifierItem hosts show no balloon, so the tooltip text carries it for now.
- A view-model test of `RebuildFrom` with Avalonia's headless platform. Today the demo covers that path end to end.
