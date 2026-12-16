# Compositor rules (fallback)

On Sway, i3, Hyprland and niri the widget floats, places and pins itself through the compositor's IPC socket, so
**no rule is needed**. These rules are for setups where that can't work: the IPC socket isn't reachable from the
app (some sandboxes), or you want the compositor to do it before the widget's first frame.

The widget's X11 class is `FloatingMediaController` and its title is `Floating Media Controller`; the Settings
window has the same class and the title `Floating Media Controller settings`, so match the title as well when a
rule should leave Settings alone.

| Compositor | File | Add it to |
|---|---|---|
| Sway | [`sway.conf`](sway.conf) | `~/.config/sway/config` |
| i3 | [`i3.conf`](i3.conf) | `~/.config/i3/config` |
| Hyprland | [`hyprland.conf`](hyprland.conf) | `~/.config/hypr/hyprland.conf` |
| niri | [`niri.kdl`](niri.kdl) | `~/.config/niri/config.kdl` |

Each file also has the line that starts the widget with the session (these compositors don't read
`~/.config/autostart`), and a key binding for `--toggle`. Rule syntax changes between compositor versions,
Hyprland's most of all: each file says which versions it was written for.
