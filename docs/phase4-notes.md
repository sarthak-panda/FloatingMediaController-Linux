# Phase 4: desktop integration

Phase 4 connects the widget to each desktop: a real global shortcut, placement and pinning on tiling compositors,
glass on KDE, HiDPI, and checks of the real app on headless GNOME, KDE, Sway and X11 desktops.

![Sway: two tiled windows and the widget floating above them, where it was left](phase4/sway.png)

## Global shortcut

Settings › Global shortcut works as on Windows: a box showing the shortcut, **Change** (press the new keys),
**Clear**, and a status line. The default is still Ctrl+Alt+M, and saved Windows-style names (`Win+Alt+D5`,
`Ctrl+Alt+Next`) are read as before.

![Settings › Global shortcut, on X11](phase4/settings-shortcut.png)

The app tries each way of getting a shortcut in turn:

| Order | Backend | Where | How |
|---|---|---|---|
| 1 | XDG **GlobalShortcuts portal** (`Platform/PortalShortcut.cs`) | KDE Plasma 5.27+, GNOME 48+, Hyprland (with its portal) | `CreateSession` → `BindShortcuts` with the preferred trigger. The desktop has the last word: it may ask the user or choose another key. Settings shows what it picked ("your desktop's choice"), and on portal v2 a button opens the desktop's own shortcut settings |
| 2 | **X11 key grab** (`Platform/XcbHotkey.cs`) | Any X11 session (XFCE, MATE, Cinnamon, Budgie, i3, KDE/GNOME on X11) | `xcb_grab_key` on the root window on its own connection and thread, with the Caps Lock / Num Lock variants. A key already grabbed by another app is reported ("is already used by another app") and the old shortcut is kept |
| 3 | None | GNOME < 48 on Wayland, Sway, niri… | Settings shows the `--toggle` command with a Copy button and the desktop's own way to bind it (as in Phase 3). [Compositor rules](../packaging/linux/compositor-rules/) have ready-made binds |

`FMC_SHORTCUT=portal|x11|none` forces one, for testing and bug reports. The log says which one is in use:
`Global shortcut: X11 key grab; Active everywhere: Ctrl+Alt+M`.

What was found:

- **KDE 5.27 names the shortcut's group after the portal session token** when it cannot tell which app is
  asking (portal 1.18 sends an empty app id for unsandboxed apps). The token is therefore fixed
  (`floating_media_controller`), not per-process, or each launch would add a new entry to System Settings › Shortcuts.
- Newer portals (1.19+) let an unsandboxed app say who it is (`org.freedesktop.host.portal.Registry.Register`). The app
  does that with the id `io.github.sarthak_panda.FloatingMediaController`. **Phase 5 must install the `.desktop` file
  under that name**, so the desktop shows the app's name and icon next to its shortcut.
- `Activated` signals of other sessions and other shortcut ids are ignored (tested).
- X11 auto-repeat arrives as release + press with the same timestamp; those presses are dropped, so holding the
  keys does not toggle the widget over and over (tested with `xdotool`).
- While Settings records new keys, the X11 grab is released, so the current shortcut can be pressed again as the new one.

## Placement on tiling compositors

Tiling compositors ignore a window's own position request. On Sway, i3, Hyprland and niri the app now finds its own
window through the compositor's IPC socket and asks it to float, place and pin the widget (`Platform/CompositorIpc.cs`):

| Compositor | Socket | Commands |
|---|---|---|
| Sway, i3 | `$SWAYSOCK`, `$I3SOCK` (i3-ipc) | `GET_TREE`, then `[con_id=N] floating enable, border none, sticky enable, move absolute position X Y` |
| Hyprland | `$XDG_RUNTIME_DIR/hypr/$HYPRLAND_INSTANCE_SIGNATURE/.socket.sock` | `j/clients`, then a `[[BATCH]]` of `setfloating`, `movewindowpixel exact`, `pin` |
| niri | `$NIRI_SOCKET` (JSON lines) | `Windows`, then `MoveWindowToFloating` and `MoveFloatingWindow` (niri has no pin or sticky yet: "Always on top" does nothing there) |

"Always on top" in the widget's menu toggles the compositor's sticky/pin state. The window is matched by process id
and title (`Floating Media Controller`; Settings is `Floating Media Controller settings`).

For setups where the socket can't be reached, [`packaging/linux/compositor-rules/`](../packaging/linux/compositor-rules/)
has rules, the autostart line and a `--toggle` bind for each compositor. These compositors don't read
`~/.config/autostart`, so Settings shows the autostart line for the running compositor in place of "Start on login".

## Glass on KDE

Where KWin's blur effect runs, Settings › Appearance and the widget's menu offer **Acrylic glass background**, as on
Windows (off by default). KWin announces the effect with the `_KDE_NET_WM_BLUR_BEHIND_REGION` property on the root
window; the app then sets that property on its window to the rounded shape of the visible panel or pill (one strip per
pixel row in the corners), updated as the widget changes size, and draws the panel with the lighter acrylic tint.

![The pill with KWin's blur, over a white window](phase4/kwin-blur.png)

Text on the see-through windows and menus is now drawn with grey-scale anti-aliasing: sub-pixel text showed colour
fringes over light backgrounds and blur.

## HiDPI

Avalonia follows `Xft.dpi`, which GNOME, KDE, XFCE and Cinnamon set for X11 and XWayland apps: the widget at 96, 144
and 192 dpi (1×, 1.5×, 2×), same layout and sharp text. The blur region scales with it.

![1x, 1.5x and 2x](phase4/hidpi.png)

## Desktops checked

`tests/ui/compositors.sh` runs the real widget on headless desktops, inside the private session of
`tests/integration/session.sh`. On each it checks that the widget has its class and UTILITY type, comes back where it
was left (1200, 80), and stays above a focused normal window, then the parts each desktop adds:

| Desktop | Compositor | Checks beyond the above | Result |
|---|---|---|---|
| X11 (as XFCE, MATE, Cinnamon) | Xvfb + openbox + picom, a stand-in tray | Tray found; "Hide to the tray" (widget menu) registers the icon (title, menu "Show widget / Exit"); `--show` brings it back; X11 key grab active | ✅ all pass |
| GNOME on Wayland | `mutter --headless` + XWayland | No tray detected (stock GNOME); no shortcut API → `--toggle` offered | ✅ all pass |
| KDE Plasma on Wayland | `kwin_wayland --virtual` + XWayland | (no blur under KWin's software renderer) | ✅ all pass |
| KDE Plasma on X11 | `kwin_x11` with its blur effect | Blur detected, acrylic on, blur region on the window; key grab active | ✅ all pass |
| Sway | headless wlroots + XWayland, beside a tiled window | Floats, sticky, placed by Sway's IPC | ✅ all pass |

`tests/ui/shortcuts.sh` checks the two shortcut backends: the X11 grab under Xvfb (three presses, with Num Lock on and
a held key), and the portal with KDE 5.27's real backend (`xdg-desktop-portal-kde` + `kglobalaccel`): the session is
created, the shortcut bound, and only the widget's own `Activated` signal acts.

Unit tests (now 198) add the shortcut parser and rules, the view model's record / clear / refuse paths with a fake
backend, the real X11 grab on a private Xvfb, the exact bytes sent to Sway, Hyprland and niri sockets, and the blur
region shape.

## What still needs a real machine

These can't be reproduced headlessly here; they are listed for the beta testers (Phase 6):

- A real key press through the portal: KDE's `kglobalaccel` only registers the component in a full Plasma session;
  and GNOME 48+'s portal, not installed here.
- Hyprland and niri: their IPC commands are tested byte for byte against fake sockets, not against the compositors.
- KWin blur on Wayland (for XWayland windows) needs KWin's OpenGL compositing, which the virtual backend here lacks.
- GNOME with the AppIndicator extension (tray present); COSMIC; multi-monitor and mixed-DPI setups.
