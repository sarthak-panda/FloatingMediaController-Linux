#!/usr/bin/env bash
# Runs the real widget on headless desktops and checks the Phase 4 matrix (plan §6.2): it floats, stays on
# top of a focused window, comes back where it was, and finds the tray and shortcut the desktop offers.
#
#   tests/integration/session.sh tests/ui/compositors.sh OUT_DIR [x11|mutter|kwin|kwinx11|sway …]
#
# x11:    Xvfb + openbox + picom, with a stand-in tray watcher (StatusNotifierWatcher), as XFCE/MATE/Cinnamon.
# mutter: mutter --headless (GNOME Shell's compositor) with XWayland.
# kwin:   kwin_wayland --virtual with XWayland (KDE Plasma's compositor).
# kwinx11: kwin_x11 on Xvfb with its blur effect: acrylic glass and the blur region.
# sway:   sway on the headless wlroots backend, with XWayland (placement through Sway's IPC).
# A desktop whose compositor is not installed is skipped. Each writes OUT_DIR/NAME.png and NAME.log.
# FMC_APP=/path/to/binary tests a published build (NativeAOT, AppImage) in place of the Release build.
set -uo pipefail
export AVALONIA_TELEMETRY_OPTOUT=1
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
app="${FMC_APP:-$root/src/FloatingMediaController.Linux/bin/Release/net10.0/FloatingMediaController.Linux}"
X=1200 Y=80

# ---------------------------------------------------------------- inside a desktop: start, look, quit
if [ "${1:-}" = --inner ]; then
  name=$2 out=$3
  log="$XDG_STATE_HOME/FloatingMediaController/app.log"
  "$app" >"$out/$name.stdout" 2>&1 &
  for _ in $(seq 1 200); do grep -q "Global shortcut:" "$log" 2>/dev/null && break; sleep 0.1; done
  sleep 2
  # A normal window, focused: the widget must stay above it.
  xterm -geometry 120x40+0+0 >/dev/null 2>&1 &
  sleep 2
  xdotool search --class xterm 2>/dev/null | head -1 | xargs -r -I{} xdotool windowactivate {} 2>/dev/null
  sleep 1
  w=$(xdotool search --name '^Floating Media Controller$' 2>/dev/null | head -1)
  {
    echo "window=$w"
    xprop -id "$w" _NET_WM_STATE WM_CLASS _NET_WM_WINDOW_TYPE 2>/dev/null
    xwininfo -id "$w" 2>/dev/null | grep -E "Absolute upper-left"
    [ -n "${FMC_BLUR_CHECK:-}" ] && xprop -id "$w" _KDE_NET_WM_BLUR_BEHIND_REGION | cut -c1-90
    echo "stacking:$(for s in $(xprop -root _NET_CLIENT_LIST_STACKING 2>/dev/null | grep -o '0x[0-9a-f]*'); do
      printf ' %s' "$(xprop -id "$s" WM_CLASS 2>/dev/null | sed 's/.*, "\(.*\)"/\1/')"; done)"
  } >"$out/$name.x11"
  if [ -n "${SWAYSOCK:-}" ]; then
    swaymsg -t get_tree | python3 -c "
import json, sys
def walk(n):
    for c in n.get('nodes', []) + n.get('floating_nodes', []): yield from walk(c)
    if n.get('type') in ('con', 'floating_con') and n.get('name') == 'Floating Media Controller': yield n
for n in walk(json.load(sys.stdin)):
    print(f\"sway: floating={n['type'] == 'floating_con'} sticky={n.get('sticky')} at={n['rect']['x']},{n['rect']['y']}\")
" >>"$out/$name.x11"
  fi
  if [ -n "${SWAYSOCK:-}" ] && command -v grim >/dev/null; then grim "$out/$name.png" 2>/dev/null
  else import -window root "$out/$name.png" 2>/dev/null; fi
  if [ -n "${FMC_TRAY_LOG:-}" ]; then
    # Hide to the tray from the widget's menu, as a user would; the icon appears only then. The menu opens at the
    # pointer: "Hide to the tray" is 167 px below it (keys do not reach a menu opened by an injected click).
    eval "$(xdotool getwindowgeometry --shell "$w")"
    xdotool mousemove $((X + WIDTH / 2)) $((Y + HEIGHT / 2)) click 3
    sleep 1
    import -window root "$out/$name-menu.png" 2>/dev/null
    xdotool mousemove_relative 70 167 click 1
    sleep 2
    echo "after hide: $(xwininfo -id "$w" | grep 'Map State')" >>"$out/$name.x11"
    "$app" --show >/dev/null 2>&1
    sleep 2
    echo "after --show: $(xwininfo -id "$w" | grep 'Map State')" >>"$out/$name.x11"
  fi
  "$app" --quit >/dev/null 2>&1
  sleep 2
  cp "$log" "$out/$name.log"
  [ -n "${SWAYSOCK:-}" ] && swaymsg exit >/dev/null 2>&1
  exit 0
fi

out="$(mkdir -p "$1" && cd "$1" && pwd)"; shift
desktops=("$@"); [ ${#desktops[@]} -gt 0 ] || desktops=(x11 mutter kwin kwinx11 sway)
[ -n "${FMC_APP:-}" ] || dotnet build "$root/src/FloatingMediaController.Linux" -c Release -v q -nologo >/dev/null || exit 1
for tool in xdotool xprop xwininfo xterm; do command -v $tool >/dev/null || { echo "needs $tool"; exit 1; }; done

failed=0
check() { # description, condition
  if eval "$2"; then echo "  PASS $1"; else echo "  FAIL $1"; failed=1; fi
}

# A fresh config and state for each desktop, with a saved position to come back to.
prepare() {
  export XDG_CONFIG_HOME="$(mktemp -d)" XDG_STATE_HOME="$(mktemp -d)"
  mkdir -p "$XDG_CONFIG_HOME/FloatingMediaController"
  echo "{ \"WindowX\": $X, \"WindowY\": $Y, \"IsPinned\": true }" >"$XDG_CONFIG_HOME/FloatingMediaController/settings.json"
  dbus-update-activation-environment XDG_CONFIG_HOME XDG_STATE_HOME 2>/dev/null || true
}

report() { # name: common checks on what the inner part saw
  local name=$1 f="$out/$1.x11" l="$out/$1.log"
  [ -s "$l" ] || { echo "  FAIL the widget did not start (see $out/$name.stdout)"; failed=1; return; }
  sed 's/^/    /' "$f"
  grep -E "Desktop:|Placement:|Global shortcut:|Tray" "$l" | sed 's/^[0-9: .-]*\[INFO\] /    log: /'
  check "class FloatingMediaController, UTILITY type" "grep -q 'FloatingMediaController' '$f' && grep -q UTILITY '$f'"
  check "came back where it was ($X,$Y)" "{ grep -qE 'upper-left X: +$X\$' '$f' && grep -qE 'upper-left Y: +$Y\$' '$f'; } || grep -q 'at=$X,$Y' '$f'"
}

on_top() { # name: above the focused xterm in the window manager's stacking order (top last)
  local f="$out/$1.x11"
  check "kept above (_NET_WM_STATE_ABOVE)" "grep -q _NET_WM_STATE_ABOVE '$f'"
  check "above the focused window" "grep stacking: '$f' | grep -qE 'XTerm.* FloatingMediaController *$'"
}

# ---------------------------------------------------------------- X11: openbox + picom + a tray
run_x11() {
  prepare
  Xvfb :63 -screen 0 1600x900x24 -nolisten tcp >/dev/null 2>&1 & local xvfb=$!
  export DISPLAY=:63
  for _ in $(seq 1 50); do xdpyinfo >/dev/null 2>&1 && break; sleep 0.1; done
  openbox >/dev/null 2>&1 & local wm=$!
  sleep 0.5
  picom --backend xrender >/dev/null 2>&1 & local cm=$!
  # The tray stand-in needs PyGObject: the first Python that has it (a newer python3 may come first on PATH).
  local py
  for py in python3 python3.12 python3.13 python3.11 /usr/bin/python3; do "$py" -c 'import gi' 2>/dev/null && break; done
  "$py" "$root/spikes/scripts/fake_watcher.py" >"$out/x11-tray.log" 2>&1 & local tray=$!
  for _ in $(seq 1 50); do grep -q 'watcher ready' "$out/x11-tray.log" && break; sleep 0.1; done
  XDG_SESSION_TYPE=x11 XDG_CURRENT_DESKTOP=XFCE FMC_TRAY_LOG=1 "$0" --inner x11 "$out"
  kill $tray $cm $wm $xvfb 2>/dev/null; wait $tray $cm $wm $xvfb 2>/dev/null
  report x11
  on_top x11
  check "found the tray" "grep -q 'tray=True' '$out/x11.log'"
  check "hid to the tray: its icon registered" "grep -q 'Map State: IsUnMapped' '$out/x11.x11' && grep -q RegisterStatusNotifierItem '$out/x11-tray.log'"
  check "came back from the tray (--show)" "grep -q 'after --show: .*IsViewable' '$out/x11.x11'"
  check "global shortcut: X11 key grab" "grep -q 'Global shortcut: X11 key grab' '$out/x11.log'"
}

# ---------------------------------------------------------------- GNOME: mutter
run_mutter() {
  command -v mutter >/dev/null || { echo "  SKIP mutter is not installed"; return; }
  prepare
  local rt; rt="$(mktemp -d)"; chmod 700 "$rt"
  XDG_RUNTIME_DIR=$rt XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=GNOME \
    timeout -k 5 60 mutter --headless --wayland --virtual-monitor 1600x900 -- "$0" --inner mutter "$out" >"$out/mutter-compositor.log" 2>&1
  report mutter
  on_top mutter
  check "no tray on stock GNOME: detected" "grep -q 'tray=False' '$out/mutter.log'"
  check "no shortcut API: --toggle shown instead" "grep -q 'Global shortcut: none' '$out/mutter.log'"
}

# ---------------------------------------------------------------- KDE: kwin_wayland
run_kwin() {
  local kwin=/opt/kwin_wayland; [ -x $kwin ] || kwin=$(command -v kwin_wayland) || { echo "  SKIP kwin_wayland is not installed"; return; }
  prepare
  local rt; rt="$(mktemp -d)"; chmod 700 "$rt"
  XDG_RUNTIME_DIR=$rt XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true QT_QPA_PLATFORM=offscreen KWIN_COMPOSE=Q \
    timeout -k 5 60 $kwin --virtual --xwayland --width 1600 --height 900 --exit-with-session "$0 --inner kwin $out" >"$out/kwin-compositor.log" 2>&1
  report kwin
  on_top kwin
}

# ---------------------------------------------------------------- KDE on X11: kwin_x11, with its blur effect
run_kwinx11() {
  command -v kwin_x11 >/dev/null || { echo "  SKIP kwin_x11 is not installed"; return; }
  prepare
  Xvfb :64 -screen 0 1600x900x24 -nolisten tcp +extension GLX >/dev/null 2>&1 & local xvfb=$!
  export DISPLAY=:64
  for _ in $(seq 1 50); do xdpyinfo >/dev/null 2>&1 && break; sleep 0.1; done
  # kglobalaccel and the other helpers KWin starts over D-Bus need the display, or they abort.
  dbus-update-activation-environment DISPLAY=:64 QT_QPA_PLATFORM=xcb XDG_CURRENT_DESKTOP=KDE >/dev/null 2>&1
  XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true QT_QPA_PLATFORM=xcb kwin_x11 --replace >"$out/kwinx11-compositor.log" 2>&1 & local wm=$!
  local managed=
  for _ in $(seq 1 200); do
    local check; check=$(xprop -root _NET_SUPPORTING_WM_CHECK 2>/dev/null | grep -o '0x[0-9a-f]*')
    if [ -n "$check" ] && xprop -id "$check" _NET_WM_NAME 2>/dev/null | grep -qi kwin; then managed=1; break; fi
    kill -0 $wm 2>/dev/null || break
    sleep 0.1
  done
  if [ -z "$managed" ]; then
    echo "  SKIP kwin_x11 did not become the window manager; its log ends:"
    tail -n 30 "$out/kwinx11-compositor.log" | sed 's/^/    /'
    kill $wm $xvfb 2>/dev/null; wait $wm $xvfb 2>/dev/null
    return
  fi
  # Plasma loads the blur effect by default; a bare kwin_x11 does not. With it, the app offers acrylic glass.
  for _ in $(seq 1 50); do
    gdbus call --session -d org.kde.KWin -o /Effects -m org.kde.kwin.Effects.loadEffect blur >/dev/null 2>&1
    xprop -root | grep -q _KDE_NET_WM_BLUR_BEHIND_REGION && break
    sleep 0.2
  done
  sed -i 's/{ /{ "AcrylicBackdrop": true, /' "$XDG_CONFIG_HOME/FloatingMediaController/settings.json"
  # A busy backdrop, so the blur shows in the screenshot.
  xterm -geometry 160x30+1000+40 -e 'yes "Floating Media Controller blur check 0123456789"' >/dev/null 2>&1 & local busy=$!
  sleep 1
  XDG_SESSION_TYPE=x11 XDG_CURRENT_DESKTOP=KDE FMC_BLUR_CHECK=1 "$0" --inner kwinx11 "$out"
  kill $busy 2>/dev/null
  kill $wm $xvfb 2>/dev/null; wait $wm $xvfb 2>/dev/null
  report kwinx11
  on_top kwinx11
  check "KWin blur found: acrylic glass offered" "grep -q 'blur=True' '$out/kwinx11.log' && grep -q 'Acrylic: on' '$out/kwinx11.log'"
  check "blur region set on the widget" "grep -q '_KDE_NET_WM_BLUR_BEHIND_REGION(CARDINAL) = [0-9]' '$out/kwinx11.x11'"
  check "global shortcut: portal or X11 key grab" "grep -qE 'Global shortcut: (X11 key grab|GlobalShortcuts portal)' '$out/kwinx11.log'"
}

# ---------------------------------------------------------------- Sway: IPC placement
run_sway() {
  command -v sway >/dev/null || { echo "  SKIP sway is not installed"; return; }
  prepare
  local rt; rt="$(mktemp -d)"; chmod 700 "$rt"
  printf 'output HEADLESS-1 resolution 1600x900 bg #2563eb solid_color\nxwayland enable\n' >"$rt/config"
  # A tiled window first, as on a real desktop: the widget must float, not tile next to it.
  printf 'exec xterm\nexec sleep 1 && %q --inner sway %q\n' "$0" "$out" >>"$rt/config"
  XDG_RUNTIME_DIR=$rt XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=sway WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman \
    timeout -k 5 60 sway -c "$rt/config" >"$out/sway-compositor.log" 2>&1
  report sway
  check "floating and sticky through Sway's IPC" "grep -q 'sway: floating=True sticky=True' '$out/sway.x11'"
  check "placed by Sway's IPC" "grep -q 'Placement: Sway IPC placed the widget' '$out/sway.log'"
}

for d in "${desktops[@]}"; do
  echo "== $d"
  "run_$d"
done
[ $failed -eq 0 ] && echo "all PASS" || echo "some checks FAILED"
exit $failed
