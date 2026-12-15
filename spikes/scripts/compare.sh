#!/bin/bash
# Renders the widget at 2x over a gradient like the Windows README image, for a side-by-side comparison.
OUT=$1; export DISPLAY=:6
Xvfb :6 -screen 0 1640x1010x24 >/dev/null 2>&1 & sleep 1
hsetroot -add '#3b2a5c' -add '#1f2b55' -add '#223a7a' -gradient 160
openbox >/dev/null 2>&1 & sleep 0.5; picom --backend xrender >/dev/null 2>&1 & sleep 0.5
AVALONIA_GLOBAL_SCALE_FACTOR=2 /opt/fmc-window/WindowSpike --x 855 --y 53 >$OUT/compare.log 2>&1 &
sleep 5
# hover the second row so the hover plate shows too
xdotool mousemove 1300 470; sleep 0.6
import -window root $OUT/compare.png
