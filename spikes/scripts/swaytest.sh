#!/bin/bash
# $1 label, $2 "rules" to add the documented for_window rule, $3 out dir
OUT=$3
export XDG_RUNTIME_DIR=/tmp/xdg-$(id -un)-sway; rm -rf $XDG_RUNTIME_DIR; mkdir -m 700 -p $XDG_RUNTIME_DIR
CFG=$XDG_RUNTIME_DIR/config
cat > $CFG <<CFG
output HEADLESS-1 resolution 1600x900 bg #2563eb solid_color
xwayland enable
CFG
[ "$2" = rules ] && echo 'for_window [class="FloatingMediaController"] floating enable, sticky enable, border none' >> $CFG
WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman sway -c $CFG >$OUT/$1-sway.log 2>&1 &
sleep 2
export SWAYSOCK=$(ls $XDG_RUNTIME_DIR/sway-ipc.*.sock | head -1)
export WAYLAND_DISPLAY=wayland-1
# a normal tiled window first, as on a real desktop: the widget must not get tiled next to it
swaymsg exec "foot || xterm" >/dev/null 2>&1
swaymsg "exec /opt/fmc-window/WindowSpike --x 1200 --y 80 --report $OUT/$1.json > $OUT/$1.log 2>&1" >/dev/null
sleep 5
[ "$2" = ipc ] && swaymsg "[class=\"FloatingMediaController\"] move position 1200 80, sticky enable" && sleep 1.5
swaymsg -t get_tree | python3 -c "
import json,sys
def walk(n,fl=False):
    for c in n.get('nodes',[]): yield from walk(c,False)
    for c in n.get('floating_nodes',[]): yield from walk(c,True)
    if n.get('type') in ('con','floating_con') and n.get('name') is not None: yield n,fl
for n,fl in walk(json.load(sys.stdin)):
    print(f\"  window '{n['name']}' shell={n.get('shell')} class={(n.get('window_properties') or {}).get('class')} floating={n['type']=='floating_con'} sticky={n.get('sticky')} rect={n['rect']['x']},{n['rect']['y']} {n['rect']['width']}x{n['rect']['height']}\")
"
grim $OUT/$1.png 2>/dev/null
python3 -c "import json;d=json.load(open('$OUT/$1.json'));print('  app sees:',{k:d[k] for k in ['windowing','requestedPosition','actualPosition','actualTransparency','topmost','x11Compositor','x11WindowManager']})"
swaymsg exit >/dev/null 2>&1
