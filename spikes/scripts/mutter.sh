#!/bin/bash
OUT=$2
export XDG_RUNTIME_DIR=/tmp/xdg-$(id -un)-mutter; rm -rf $XDG_RUNTIME_DIR; mkdir -m 700 -p $XDG_RUNTIME_DIR
export XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=GNOME
cat > $XDG_RUNTIME_DIR/inner.sh <<IN
#!/bin/bash
echo "inner DISPLAY=\$DISPLAY WAYLAND_DISPLAY=\$WAYLAND_DISPLAY"
/opt/fmc-window/WindowSpike --x 1200 --y 80 --report $OUT/$1.json > $OUT/$1.log 2>&1 &
sleep 6
W=\$(xdotool search --class FloatingMediaController | head -1)
xprop -id \$W _NET_WM_STATE _NET_WM_WINDOW_TYPE WM_CLASS
xwininfo -id \$W | grep -E "Absolute|Width|Height"
# open a normal window and focus it: the widget must stay above it
xterm -geometry 200x60+0+0 & sleep 2
xdotool search --class xterm | head -1 | xargs -I{} xdotool windowactivate {} 2>/dev/null; sleep 1
echo "stacking (bottom→top):"; for w in \$(xprop -root _NET_CLIENT_LIST_STACKING | grep -o '0x[0-9a-f]*'); do echo "   \$(xprop -id \$w WM_CLASS | cut -d= -f2)"; done
python3 -c "import json;d=json.load(open('$OUT/$1.json'));print('app sees:',{k:d[k] for k in ['windowing','requestedPosition','actualPosition','actualTransparency','topmost','x11Compositor','x11WindowManager']})"
xwd -root -silent | convert xwd:- $OUT/$1.png
IN
chmod +x $XDG_RUNTIME_DIR/inner.sh
timeout 40 mutter --headless --wayland --virtual-monitor 1600x900 -- $XDG_RUNTIME_DIR/inner.sh >$OUT/$1-mutter.log 2>&1
grep -E "inner|app sees|stacking|^   |_NET|WM_CLASS|Absolute|Width|Height" $OUT/$1-mutter.log
