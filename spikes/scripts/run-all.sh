#!/bin/bash
# Reruns every Phase 0 check. Results land in /opt/fmc-out (JSON reports, logs, screenshots).
as() { timeout 120 runuser -u tester -- env HOME=/home/tester dbus-run-session -- "$@" 2>/dev/null; }
mkdir -p /tmp/xdg-tester && chown tester /tmp/xdg-tester && chmod 700 /tmp/xdg-tester
echo "### Audio: MPRIS + PulseAudio/PipeWire";   as env XDG_RUNTIME_DIR=/tmp/xdg-tester /opt/fmc-probe/session.sh
echo "### X11, no window manager";               as /opt/fmc-window/x11test.sh x11-nowm none /opt/fmc-out
echo "### X11, Openbox + picom";                 as /opt/fmc-window/x11test.sh x11-openbox-picom wm /opt/fmc-out
echo "### Sway (XWayland), no rules";            as /opt/fmc-window/swaytest.sh sway-norules none /opt/fmc-out
echo "### Sway (XWayland), positioned over IPC"; as /opt/fmc-window/swaytest.sh sway-ipc ipc /opt/fmc-out
echo "### GNOME Mutter (XWayland)";              as /opt/fmc-window/mutter.sh gnome /opt/fmc-out
echo "### KDE KWin (XWayland)";                  as /opt/fmc-window/kwin.sh kde /opt/fmc-out; cat /opt/fmc-out/kde-inner.txt
echo "### Tray (StatusNotifierItem)";            as /opt/fmc-window/traytest.sh /opt/fmc-out
echo "### Footprint, JIT";                       as /opt/fmc-window/footprint.sh
echo "### Footprint, NativeAOT";                 as bash -c "sed 's|/opt/fmc-window/WindowSpike|/opt/fmc-window-aot/WindowSpike|' /opt/fmc-window/footprint.sh | bash"
