#!/bin/bash
OUT=$1; export DISPLAY=:9
Xvfb :9 -screen 0 1280x800x24 >/dev/null 2>&1 & sleep 1
/usr/bin/python3.12 /opt/fmc-window/fake_watcher.py & sleep 1
/opt/fmc-window/WindowSpike --exit-after 4 >$OUT/tray.log 2>&1
sleep 0.5; kill %1 %2 2>/dev/null
