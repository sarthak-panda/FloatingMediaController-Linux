# Floating Media Controller for Linux

The Linux version of [Floating Media Controller](https://github.com/sarthak-panda/FloatingMediaController): one small always-on-top window to pause, skip and set the volume of each browser tab and app on its own.

> **Status: public beta (Phase 6), from version 0.6.0.** Please try it and report what works and what doesn't: [how to help, and known limitations](docs/beta.md). The Windows app lives in the [main repository](https://github.com/sarthak-panda/FloatingMediaController).

## Install

From the [releases page](https://github.com/sarthak-panda/FloatingMediaController-Linux/releases), for x86-64 and ARM64. Any distro with glibc 2.34 or newer (Ubuntu 22.04, Debian 12, Fedora 35, RHEL 9 and later):

| Your system | Download | Install |
|---|---|---|
| Ubuntu, Debian, Linux Mint, Pop!_OS, elementary, Zorin | `floating-media-controller_VERSION-1_amd64.deb` | `sudo apt install ./floating-media-controller_*.deb` |
| Fedora, openSUSE, RHEL / Rocky / Alma 9 | `floating-media-controller-VERSION-1.x86_64.rpm` | `sudo dnf install ./floating-media-controller-*.rpm` (openSUSE: `sudo zypper install --allow-unsigned-rpm ./…rpm`) |
| Arch, Manjaro, EndeavourOS, CachyOS | AUR: `floating-media-controller-bin` | `yay -S floating-media-controller-bin` (or any AUR helper) |
| Anything else, no install | `floating-media-controller-VERSION-x86_64.AppImage` | `chmod +x` it and run it |
| By hand | `floating-media-controller-VERSION-linux-x64.tar.gz` | unpack, then `./install.sh` (into `~/.local`) or `sudo ./install.sh --system` |

On ARM64 the files end in `_arm64.deb`, `.aarch64.rpm`, `-aarch64.AppImage` and `-linux-arm64.tar.gz`.

Then start **Floating Media Controller** from your apps, add the [browser extension](#browser-extension), and turn on *Start on login* in its Settings. `SHA256SUMS` on each release lists every file's checksum.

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
- [Phase 1 notes](docs/phase1-notes.md): how code is shared with the main repository, and the extension compatibility test.
- [Phase 2 notes](docs/phase2-notes.md): the Linux services (MPRIS, PulseAudio/PipeWire, matching, icons), how they are tested, and what was found.
- [Phase 3 notes](docs/phase3-notes.md): the Avalonia UI, side by side with the Windows screenshots, and which options each desktop gets.
- [Phase 5 notes](docs/phase5-notes.md): the release build (NativeAOT), the packages, what each was checked on, and how a release is made.
- [Phase 4 notes](docs/phase4-notes.md): the global shortcut chain, compositor IPC and rules, KWin blur, HiDPI, and the headless desktop checks.

| Phase | |
|---|---|
| 0. Risk spike: window, audio, MPRIS, tray, footprint | ✅ done |
| 1. Repository and code shared with the main repository | ✅ done |
| 2. Linux services (MPRIS, PulseAudio/PipeWire) | ✅ done |
| 3. Avalonia UI | ✅ done |
| 4. Desktop integration (positioning, shortcuts, tray, autostart) | ✅ done |
| 5. Packaging (AppImage, deb, rpm, AUR) and CI | ✅ done |
| 6. Public beta | next |

![The Linux widget beside the Windows one](docs/phase3/windows-vs-linux.png)

## Running from source

```bash
dotnet run --project src/FloatingMediaController.Linux -c Release
```

The widget runs on X11 and, through XWayland, on Wayland desktops. Run it again with `--toggle`, `--show` or `--quit` to control the running widget. Where the desktop allows it (the GlobalShortcuts portal on KDE Plasma and GNOME 48+, or any X11 session), Settings registers a global shortcut (Ctrl+Alt+M by default); elsewhere bind `--toggle` to a key: [ready-made rules for Sway, i3, Hyprland and niri](packaging/linux/compositor-rules/).

## Building and testing

```bash
dotnet test FloatingMediaController.Linux.sln -c Release
```

```bash
python3 scripts/sync-upstream.py --check
```

```bash
tests/extension-compat/run.sh
```

```bash
tests/integration/session.sh dotnet test tests/FloatingMediaController.Linux.IntegrationTests -c Release
```

```bash
tests/integration/session.sh tests/ui/demo.sh /tmp/fmc-shots
```

```bash
packaging/linux/build.sh
```

1. The first runs the unit tests, including the main repository's bridge tests on Linux.
2. The second checks that the code shared with the main repository matches the pinned commit.
3. The third loads the real extension in headless Chromium against the Linux bridge (needs Node 18+).
4. The fourth runs the MPRIS and audio services against a real, private D-Bus session and sound server. It needs `dbus-run-session`, `pactl`/`pacat` and PipeWire (pipewire-pulse, WirePlumber); set `FMC_AUDIO=pulseaudio` to use PulseAudio instead. It changes nothing outside its temporary session.
5. The fifth runs the widget itself in the same kind of session, under Xvfb with openbox and picom, and takes screenshots of every theme, Settings and the pill (needs `Xvfb`, `xdpyinfo`, `openbox`, `picom`, `hsetroot`, `xdotool` and ImageMagick). `tests/ui/compositors.sh` and `tests/ui/shortcuts.sh` check the desktops and global shortcuts the same way ([Phase 4 notes](docs/phase4-notes.md)).
6. The sixth builds the release packages into `dist/` (NativeAOT; needs `clang`, and nfpm and appimagetool from `eval "$(packaging/linux/tools.sh)"`). `tests/packaging/distros.sh dist` installs them in clean distro containers and starts the widget in each (needs Docker). See [packaging/linux](packaging/linux/README.md).

Files under `Upstream/` folders come from the main repository and are never edited here: see [Phase 1 notes](docs/phase1-notes.md).

## Phase 0 prototypes

- [`spikes/AudioProbe`](spikes/AudioProbe): lists MPRIS players and PulseAudio/PipeWire streams, matches them, and sends play/pause, seek, volume, mute and move commands. It also reports tray and global-shortcut support. Run `dotnet run --project spikes/AudioProbe -- report`.
- [`spikes/WindowSpike`](spikes/WindowSpike): the widget's window in Avalonia 12, with transparency, always-on-top, position restore, drag, the tray icon and the Fluent icon font.
- [`spikes/scripts`](spikes/scripts): the headless test harness. `setup.sh` (as root, Ubuntu 24.04) then `run-all.sh`.

Building needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Avalonia's build tooling sends anonymous telemetry unless `AVALONIA_TELEMETRY_OPTOUT=1` is set.

## License

[MIT](LICENSE). Third-party components and fonts: [packaging/linux/THIRD-PARTY-NOTICES.md](packaging/linux/THIRD-PARTY-NOTICES.md).
