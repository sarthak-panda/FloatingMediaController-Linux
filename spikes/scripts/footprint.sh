#!/bin/bash
export DISPLAY=:8
Xvfb :8 -screen 0 1600x900x24 >/dev/null 2>&1 & sleep 1; picom --backend xrender >/dev/null 2>&1 & sleep 1
/opt/fmc-window/WindowSpike --x 100 --y 100 >/dev/null 2>&1 & APP=$!
sleep 12
t0=$(awk '{print $14+$15}' /proc/$APP/stat); sleep 20; t1=$(awk '{print $14+$15}' /proc/$APP/stat)
echo "idle CPU over 20 s: $(python3 -c "print(f'{($t1-$t0)/100/20*100:.2f} %')")"
grep -E "VmRSS|RssAnon|RssFile" /proc/$APP/status
kill $APP
