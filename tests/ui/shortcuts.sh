#!/usr/bin/env bash
# The global shortcut, end to end, with the real widget:
#
#   tests/integration/session.sh tests/ui/shortcuts.sh
#
# 1. X11 key grab: under Xvfb, Ctrl+Alt+M typed with xdotool reaches the widget (once per press, auto-repeat
#    ignored), also with Num Lock on.
# 2. GlobalShortcuts portal (when xdg-desktop-portal-kde is installed): the widget opens a session with the
#    real KDE backend and binds Ctrl+Alt+M; the portal's Activated signal for that session reaches it, while
#    another shortcut id or another app's session does not. (A real key press through kglobalaccel needs a
#    full Plasma session; that part is checked by hand.)
#
# Needs: Xvfb, openbox, xdotool, gdbus, dotnet; for 2, xdg-desktop-portal and xdg-desktop-portal-kde.
# FMC_APP=/path/to/binary tests a published build (NativeAOT, AppImage) in place of the Release build.
set -euo pipefail
export AVALONIA_TELEMETRY_OPTOUT=1
root="$(cd "$(dirname "$0")/../.." && pwd)"
[ -n "${FMC_APP:-}" ] || dotnet build "$root/src/FloatingMediaController.Linux" -c Release -v q -nologo >/dev/null
app="${FMC_APP:-$root/src/FloatingMediaController.Linux/bin/Release/net10.0/FloatingMediaController.Linux}"
log="$XDG_STATE_HOME/FloatingMediaController/app.log"
failures=0

Xvfb :52 -screen 0 1280x800x24 -nolisten tcp >/dev/null 2>&1 &
export DISPLAY=:52
for _ in $(seq 1 50); do xdpyinfo >/dev/null 2>&1 && break; sleep 0.1; done
openbox >/dev/null 2>&1 &
sleep 0.5
# For the services the bus starts: xdg-desktop-portal picks its backends from XDG_CURRENT_DESKTOP when it
# first starts (Avalonia may start it early, for its settings), and kglobalaccel needs the X server.
dbus-update-activation-environment DISPLAY XDG_CURRENT_DESKTOP=KDE QT_QPA_PLATFORM=xcb

check() { # description, expected count, pattern
  local got
  got=$(grep -c -- "$3" "$log" || true)
  if [ "$got" -eq "$2" ]; then echo "  PASS  $1"; else echo "  FAIL  $1 (saw $got, expected $2)"; failures=$((failures + 1)); fi
}

start_app() {
  : >"$log" 2>/dev/null || true
  "$@" "$app" >/dev/null 2>&1 &
  app_pid=$!
  for _ in $(seq 1 150); do grep -q "Global shortcut:" "$log" 2>/dev/null && break; sleep 0.1; done
}

stop_app() {
  "$app" --quit || true
  wait "$app_pid" 2>/dev/null || true
}

echo "X11 key grab"
start_app env FMC_SHORTCUT=x11
check "the grab is active" 1 "Global shortcut: X11 key grab; Active everywhere: Ctrl+Alt+M"
xdotool key ctrl+alt+m; sleep 0.6
xdotool key Num_Lock; xdotool key ctrl+alt+m; xdotool key Num_Lock; sleep 0.6
xdotool keydown ctrl+alt+m; sleep 1.2; xdotool keyup m alt ctrl; sleep 0.6 # held: auto-repeat must count once
xdotool key ctrl+alt+n; sleep 0.4 # another key: nothing
check "three presses reach the widget (Num Lock and auto-repeat included)" 3 "Shortcut pressed"
stop_app

kde_portal=$(ls /usr/libexec/xdg-desktop-portal-kde /usr/lib/*/libexec/xdg-desktop-portal-kde 2>/dev/null | head -1 || true)
if [ -n "$kde_portal" ]; then
  echo "GlobalShortcuts portal (KDE backend)"
  start_app env XDG_CURRENT_DESKTOP=KDE
  check "the portal session is open and the shortcut bound" 1 "Global shortcut: GlobalShortcuts portal v[0-9]*; Active everywhere: Ctrl+Alt+M"
  session=$(sed -n 's/.*GlobalShortcuts session //p' "$log" | head -1)
  emit() {
    gdbus emit --session --object-path /org/freedesktop/portal/desktop --signal org.freedesktop.portal.GlobalShortcuts.Activated \
      "objectpath '$1'" "'$2'" "uint64 0" "@a{sv} {}"
    sleep 0.5
  }
  emit "$session" toggle-widget
  emit "$session" another-shortcut
  emit "/org/freedesktop/portal/desktop/session/1_999/someone_else" toggle-widget
  check "only the widget's own shortcut acts" 1 "Shortcut pressed"
  stop_app
else
  echo "GlobalShortcuts portal: skipped (no xdg-desktop-portal-kde)"
fi

[ "$failures" -eq 0 ] || { echo "$failures check(s) failed; log: $log" >&2; cat "$log" >&2; exit 1; }
