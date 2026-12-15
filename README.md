# Floating Media Controller for Linux

The Linux version of [Floating Media Controller](https://github.com/sarthak-panda/FloatingMediaController): one small always-on-top window to pause, skip and set the volume of each browser tab and app on its own.

> **Status: early development (Phase 0 done).** There is nothing to download yet. The Windows app lives in the [main repository](https://github.com/sarthak-panda/FloatingMediaController).

## Browser extension

Linux uses **the same extension** as Windows. Nothing here needs to be built:

| Your browser | Get it from |
|---|---|
| Chrome, Edge, Brave, Opera, Vivaldi, Chromium | [Chrome Web Store](https://chromewebstore.google.com/detail/floating-media-controller/ednfbmchhojhghkfbijfmfldjkbhbofb) |
| Firefox 140 or later | [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/float-media-controller-bridge/) |

The extension's source, and how to load it unpacked, are in the main repository: [`extension/`](https://github.com/sarthak-panda/FloatingMediaController/tree/main/extension) and its [development guide](https://github.com/sarthak-panda/FloatingMediaController/blob/main/docs/development.md#load-the-extension-from-source). Bugs in the extension belong in the [main repository's issues](https://github.com/sarthak-panda/FloatingMediaController/issues).

## Plan and progress

- [Port plan](docs/linux-port-plan.md): architecture, the Windows→Linux mapping, desktop support matrix, packaging, phases.
- [Phase 0 findings](docs/phase0-findings.md): what has been verified on GNOME (Mutter), KDE (KWin), Sway and X11, and what is left.

| Phase | |
|---|---|
| 0. Risk spike: window, audio, MPRIS, tray, footprint | ✅ done |
| 1. Repository and code shared with the main repository | next |
| 2. Linux services (MPRIS, PulseAudio/PipeWire) | |
| 3. Avalonia UI | |
| 4. Desktop integration (positioning, shortcuts, tray, autostart) | |
| 5. Packaging (AppImage, deb, rpm, AUR) and CI | |
| 6. Public beta | |

## Phase 0 prototypes

- [`spikes/AudioProbe`](spikes/AudioProbe): lists MPRIS players and PulseAudio/PipeWire streams, matches them, and sends play/pause, seek, volume, mute and move commands. It also reports tray and global-shortcut support. Run `dotnet run --project spikes/AudioProbe -- report`.
- [`spikes/WindowSpike`](spikes/WindowSpike): the widget's window in Avalonia 12, with transparency, always-on-top, position restore, drag, the tray icon and the Fluent icon font.
- [`spikes/scripts`](spikes/scripts): the headless test harness. `setup.sh` (as root, Ubuntu 24.04) then `run-all.sh`.

Building needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Avalonia's build tooling sends anonymous telemetry unless `AVALONIA_TELEMETRY_OPTOUT=1` is set.
