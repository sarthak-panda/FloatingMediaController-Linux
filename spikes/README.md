# Phase 0 spikes

Throwaway prototypes that answered "will this work on Linux?" before any real code was written. Results: [../docs/phase0-findings.md](../docs/phase0-findings.md).

They are kept so the checks can be rerun, for example on a new GNOME or Avalonia release. The real app does not build on them directly; Phase 2 and 3 rewrite them properly.

| Folder | What it checks |
|---|---|
| `AudioProbe/` | MPRIS over D-Bus (Tmds.DBus.Protocol), PulseAudio/PipeWire through libpulse P/Invoke, player↔stream matching, tray and GlobalShortcuts portal detection |
| `WindowSpike/` | Avalonia 12 borderless transparent always-on-top window, position, drag, WM_CLASS + UTILITY type, compositor/WM detection, tray icon, NativeAOT |
| `scripts/` | Headless harness: PipeWire + VLC + paplay; X11 (Xvfb, Openbox + picom); Sway, Mutter (GNOME) and KWin (KDE) with XWayland; a stand-in tray watcher; idle CPU and memory |

The scripts expect the published binaries under `/opt/fmc-*` and a `tester` user; `scripts/setup.sh` prepares both.
