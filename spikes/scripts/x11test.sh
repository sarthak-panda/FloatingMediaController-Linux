#!/bin/bash
# $1 = label, $2 = "wm" to run openbox+picom
OUT=$3; export DISPLAY=:7
Xvfb :7 -screen 0 1600x900x24 >/dev/null 2>&1 & XV=$!; sleep 1
hsetroot -add '#1e3a8a' -add '#0ea5e9' -add '#f59e0b' -gradient 45
if [ "$2" = wm ]; then openbox >/dev/null 2>&1 & sleep 1; picom --backend xrender >/dev/null 2>&1 & sleep 1; fi
/opt/fmc-window/WindowSpike --x 1200 --y 80 --report $OUT/$1.json >$OUT/$1.log 2>&1 & APP=$!
sleep 4
W=$(xdotool search --class FloatingMediaController | head -1)
echo "window id: $W"
xprop -id $W WM_CLASS _NET_WM_WINDOW_TYPE _NET_WM_STATE 2>&1
if [ "$2" = wm ]; then
  # drag the header area 300px left and 200px down, like a user would
  xdotool mousemove 1230 95; sleep 0.3; xdotool mousedown 1; sleep 0.3; for i in 1 2 3 4 5 6; do xdotool mousemove_relative -- -50 33; sleep 0.1; done; xdotool mouseup 1; sleep 1
fi
import -window root $OUT/$1.png
sleep 1; cat $OUT/$1.json
kill $APP; sleep 0.5; pkill -u $(id -u) picom; pkill -u $(id -u) openbox; kill $XV
