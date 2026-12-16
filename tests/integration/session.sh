#!/usr/bin/env bash
# Runs a command inside a private, headless desktop-audio session:
#   a D-Bus session bus, a sound server and two null sinks ("Speakers", the default, and "Headphones").
#
#   tests/integration/session.sh <command> [args…]
#
# FMC_AUDIO=pipewire (default: PipeWire + WirePlumber + pipewire-pulse) or FMC_AUDIO=pulseaudio.
# Nothing outside the session is touched: its runtime, state and config directories are fresh temporary
# ones (WirePlumber and PulseAudio remember per-app devices and volumes there).
set -euo pipefail

if [ -z "${FMC_IN_SESSION:-}" ]; then
  exec env FMC_IN_SESSION=1 dbus-run-session -- "$0" "$@"
fi

session_root="$(mktemp -d)"
export XDG_RUNTIME_DIR="$session_root/runtime" XDG_STATE_HOME="$session_root/state" XDG_CONFIG_HOME="$session_root/config"
mkdir -p "$XDG_RUNTIME_DIR" "$XDG_STATE_HOME" "$XDG_CONFIG_HOME"
chmod 700 "$session_root" "$XDG_RUNTIME_DIR"
logs="$session_root/logs"
mkdir -p "$logs"
unset PULSE_SERVER PULSE_COOKIE
# Services the bus starts on demand (portals, kglobalaccel…) get the bus's environment, not ours: give them
# this session's directories, so they stay inside it and the cleanup below finds them. A test that starts an
# X server passes DISPLAY the same way.
dbus-update-activation-environment XDG_RUNTIME_DIR XDG_STATE_HOME XDG_CONFIG_HOME 2>/dev/null || true

cleanup() {
  # Every process started in the session, however deep (a test may restart a server): they all carry
  # this session's XDG_RUNTIME_DIR in their environment.
  local pids=() p
  for p in /proc/[0-9]*; do
    [ "${p#/proc/}" = "$$" ] && continue
    { tr '\0' '\n' <"$p/environ"; } 2>/dev/null | grep -qxF "XDG_RUNTIME_DIR=$XDG_RUNTIME_DIR" && pids+=("${p#/proc/}")
  done
  [ ${#pids[@]} -gt 0 ] && kill "${pids[@]}" 2>/dev/null
  wait 2>/dev/null || true
  rm -rf "$session_root"
}
trap cleanup EXIT

case "${FMC_AUDIO:-pipewire}" in
  pipewire)
    pipewire >"$logs/pipewire.log" 2>&1 &
    sleep 0.5
    wireplumber >"$logs/wireplumber.log" 2>&1 &
    pipewire-pulse >"$logs/pipewire-pulse.log" 2>&1 &
    ;;
  pulseaudio)
    pulseaudio --daemonize=no --exit-idle-time=-1 --disallow-exit --log-target=stderr -n \
      --load="module-native-protocol-unix" --load="module-stream-restore" \
      --load="module-always-sink" >"$logs/pulseaudio.log" 2>&1 &
    ;;
  *) echo "FMC_AUDIO must be pipewire or pulseaudio" >&2; exit 2 ;;
esac

for _ in $(seq 1 100); do
  pactl info >/dev/null 2>&1 && break
  sleep 0.1
done
if ! pactl info >/dev/null 2>&1; then
  echo "The sound server did not start:" >&2
  tail -n 20 "$logs"/*.log >&2
  exit 1
fi

pactl load-module module-null-sink sink_name=speakers sink_properties=device.description=Speakers >/dev/null
pactl load-module module-null-sink sink_name=headphones sink_properties=device.description=Headphones >/dev/null
for _ in $(seq 1 50); do
  pactl list short sinks | grep -q headphones && break
  sleep 0.1
done
pactl set-default-sink speakers
echo "session: $(pactl info | sed -n 's/^Server Name: //p'), sinks: $(pactl list short sinks | awk '{print $2}' | tr '\n' ' ')" >&2

set +e
"$@"
status=$?
set -e
if [ "$status" -ne 0 ] && [ -n "${FMC_SHOW_LOGS:-}" ]; then tail -n 30 "$logs"/*.log >&2; fi
exit "$status"
