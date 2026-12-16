#!/bin/sh
# Starts an installed build of the widget on a private X server and checks it comes up and quits cleanly.
# Runs inside each distro container of tests/packaging/distros.sh (POSIX sh, no bash).
#
#   check-installed.sh COMMAND [EXPECTED_VERSION]
#
# Needs Xvfb; uses dbus-run-session when there is one (the widget works without a session bus, with fewer sources).
set -eu
app="$1" expected="${2:-}"
version="$("$app" --version)"
echo "version: $version"
[ -z "$expected" ] || [ "$version" = "$expected" ] || { echo "FAIL expected $expected"; exit 1; }

export HOME="$(mktemp -d)" AVALONIA_TELEMETRY_OPTOUT=1 FMC_SHORTCUT=none
unset XDG_CONFIG_HOME XDG_STATE_HOME
Xvfb :7 -screen 0 1280x800x24 -nolisten tcp >/dev/null 2>&1 &
xvfb=$!
export DISPLAY=:7
sleep 2
log="$HOME/.local/state/FloatingMediaController/app.log"
run() {
  if command -v dbus-run-session >/dev/null 2>&1; then dbus-run-session -- "$@"; else "$@"; fi
}
run sh -c "\"$app\" & app=\$!; i=0; while [ \$i -lt 100 ] && ! grep -q 'Widget window shown' '$log' 2>/dev/null; do sleep 0.2; i=\$((i+1)); done; sleep 1; \"$app\" --quit; wait \$app" \
  >"$HOME/out.txt" 2>&1 || true
kill $xvfb 2>/dev/null || true
if grep -q 'Widget window shown' "$log" 2>/dev/null && grep -q 'Exited' "$log"; then
  grep -E 'Desktop:|Audio:|Widget window shown|Exited' "$log" | sed 's/^/  /'
  echo "PASS started and quit"
else
  echo "FAIL the widget did not start and quit cleanly"
  cat "$HOME/out.txt" "$log" 2>/dev/null | tail -30
  exit 1
fi
