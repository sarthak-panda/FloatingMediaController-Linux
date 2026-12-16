# Linux beta

The Linux port is in public beta from version 0.6.0. It runs the same widget as on Windows and talks to the same
browser extension, which you install from the [main repository](https://github.com/sarthak-panda/FloatingMediaController).

The beta ends once two weeks pass with no blocking issue on each of these four setups:

| Setup | Status |
|---|---|
| Ubuntu (GNOME, Wayland) | waiting for reports |
| Fedora (GNOME, Wayland) | waiting for reports |
| Arch + KDE Plasma | waiting for reports |
| Arch + Hyprland | waiting for reports |

Reports from any other distribution or desktop help too.

## How to help

1. Install a release ([README](../README.md#install)) and the browser extension.
2. Use it for a few days with your usual players, browsers and desktop.
3. Open an issue:
   - **Bug report** for anything wrong. Include the `Desktop:` line from `~/.local/state/FloatingMediaController/app.log`.
     A blocking issue is one that leaves the widget unusable on that setup.
   - **Works for me** when it works, so the table above and the support matrix can be filled in.

These are the checks the headless tests could not do, so they are the most useful reports:

- a real key press on the GlobalShortcuts portal: KDE Plasma (Wayland), GNOME 48+, Hyprland;
- Hyprland and niri themselves (placement and pinning go through their IPC; tested against fake sockets only);
- KWin blur on Wayland ("Acrylic glass");
- GNOME with the AppIndicator extension (tray present), COSMIC;
- several monitors, and monitors with different scaling.

## Known limitations

- **XWayland.** On Wayland the widget is an X11 window through XWayland, as Avalonia's Wayland backend isn't ready yet.
  Desktops without XWayland are not supported.
- **GNOME on Wayland:** no global shortcut API before GNOME 48: Settings shows the `--toggle` command to bind in
  GNOME's keyboard settings. No tray without the AppIndicator extension (Ubuntu has it on); closing then quits rather
  than hiding. No glass: GNOME has no blur for other apps' windows.
- **Tiling compositors** (Sway, i3, Hyprland, niri): no minimize (`--toggle` makes the widget glow instead), and no
  "Start on login": add the `exec` line from [compositor-rules](../packaging/linux/compositor-rules/) to your config.
  niri has no "pin to all workspaces".
- **Acrylic glass** is KDE only (KWin's blur effect). Hyprland blurs through its own settings.
- **The desktop picks the shortcut.** With the portal, KDE or GNOME may ask you or choose another key; Settings shows
  what it chose.
- **Without a compositor** (a bare X11 window manager) the widget is drawn opaque with square corners.
- **x86-64 and ARM64** only, glibc 2.34 or newer (Ubuntu 22.04, Debian 12, Fedora 35, RHEL 9 and later). No Flatpak
  or Snap yet: their sandboxes would need extra permissions for the browser bridge and the sound server.
