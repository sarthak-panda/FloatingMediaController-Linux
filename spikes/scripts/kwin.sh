#!/bin/bash
OUT=$2
export XDG_RUNTIME_DIR=/tmp/xdg-$(id -un)-kwin; rm -rf $XDG_RUNTIME_DIR; mkdir -m 700 -p $XDG_RUNTIME_DIR
export XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true QT_QPA_PLATFORM=offscreen KWIN_COMPOSE=Q
INNER=$XDG_RUNTIME_DIR/inner.sh
sed "s|\$OUT|$OUT|g; s|\$1|$1|g" /opt/fmc-window/inner-common.sh > $INNER; chmod +x $INNER
timeout 45 /opt/kwin_wayland --virtual --xwayland --width 1600 --height 900 --exit-with-session $INNER >$OUT/$1-kwin.log 2>&1
grep -E "inner|app sees|stacking|^   |_NET|WM_CLASS|Absolute|Width|Height|rror" $OUT/$1-kwin.log | grep -v "^$" | head -30
