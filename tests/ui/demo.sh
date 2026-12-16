#!/usr/bin/env bash
# Runs the real widget against scripted sources and takes screenshots, to compare with the Windows
# screenshots in the main repository (docs/images/hero.png, settings.png, themes.png).
#
#   tests/integration/session.sh tests/ui/demo.sh OUT_DIR [THEME…]
#
# Inside the private session (D-Bus + sound server + two null sinks) it starts an X server (Xvfb) with
# openbox and picom, then the sources of the Windows hero image: a browser tab (a scripted extension
# client), two MPRIS players with their own audio streams, and a call (a stream with media.role=phone).
# For each theme (default: all 7) it shows the widget at 2x; for the first it also opens Settings (top and
# scrolled to the end) and collapses to the pill. It fails if a source is missing from the widget's log or
# the app does not exit cleanly on --quit.
#
# Needs: Xvfb, xdpyinfo, openbox, picom, hsetroot, xdotool, ImageMagick (import, convert), pacat, python3, dotnet.
# FMC_DEMO_SCALE (default 2), FMC_DEMO_KEEP=1 leaves the last widget running for a manual look.
# FMC_APP=/path/to/binary tests a published build (NativeAOT, AppImage) in place of the Release build.
set -euo pipefail
export AVALONIA_TELEMETRY_OPTOUT=1
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
out="$(mkdir -p "$1" && cd "$1" && pwd)"; shift
themes=("$@"); [ ${#themes[@]} -gt 0 ] || themes=(Midnight Ocean Forest Sunset Rose Violet Light)
scale="${FMC_DEMO_SCALE:-2}"
assets="$here/assets"
work="$(mktemp -d)"
export XDG_DATA_HOME="$work/data" XDG_DATA_DIRS="$work/data:/usr/share"
mkdir -p "$XDG_DATA_HOME/applications"

[ -n "${FMC_APP:-}" ] || dotnet build "$root/src/FloatingMediaController.Linux" -c Release -v q -nologo >/dev/null
dotnet build "$root/tests/FakeMprisPlayer" -c Release -v q -nologo >/dev/null
app="${FMC_APP:-$root/src/FloatingMediaController.Linux/bin/Release/net10.0/FloatingMediaController.Linux}"
fake="$root/tests/FakeMprisPlayer/bin/Release/net10.0/FakeMprisPlayer"

# .desktop entries, so the players get their names' icons, as Windows shows the apps' own icons.
desktop() { # id name icon
  printf '[Desktop Entry]\nType=Application\nName=%s\nExec=%s\nIcon=%s\n' "$2" "$1" "$3" >"$XDG_DATA_HOME/applications/$1.desktop"
}
desktop spotify Spotify "$assets/badge-spotify.png"
desktop org.gnome.Totem "Media Player" "$assets/badge-player.png"

display=:47
Xvfb $display -screen 0 1640x1010x24 -nolisten tcp >/dev/null 2>&1 &
export DISPLAY=$display
for _ in $(seq 1 50); do xdpyinfo >/dev/null 2>&1 && break; sleep 0.1; done
hsetroot -add '#3b2a5c' -add '#1f2b55' -add '#223a7a' -gradient 160 >/dev/null
openbox >/dev/null 2>&1 &
sleep 0.5
picom --backend xrender >/dev/null 2>&1 &
sleep 0.5

# --- sources -------------------------------------------------------------------------------------------
pactl set-sink-volume speakers 70%
# A call: Zoom's audio, marked as a call the way call apps mark it (media.role=phone).
python3 -c "
import math, struct, sys, time
tone = b''.join(struct.pack('<hh', v, v) for v in (int(1200*math.sin(2*math.pi*330*i/8000)) for i in range(800)))
while True:
    sys.stdout.buffer.write(tone); sys.stdout.flush(); time.sleep(0.095)
" | pacat --playback --raw --format=s16le --rate=8000 --channels=2 --client-name=Zoom \
      --property=media.role=phone --property=application.icon_name="$assets/app-zoom.png" >/dev/null 2>&1 &

cat >"$work/tabs.json" <<EOF
[{"tabId": 1, "title": "Rainy Window Lo-Fi Mix", "url": "https://www.youtube.com/watch?v=demo",
  "favIconFile": "$assets/badge-youtube.png", "artworkFile": "$assets/rainy.png",
  "paused": false, "volume": 0.62, "muted": false, "duration": 5400, "position": 1423}]
EOF

# Sets each stream's level as in the hero image, once the streams exist.
set_levels() {
  for _ in $(seq 1 50); do
    [ "$(pactl list short sink-inputs | wc -l)" -ge 3 ] && break
    sleep 0.1
  done
  pactl -f json list sink-inputs | python3 -c "
import json, subprocess, sys
levels = {'Zoom': 74}
order = []
for s in json.load(sys.stdin):
    props = s['properties']
    pid = int(props.get('application.process.id', 0) or 0)
    name = props.get('application.name', '')
    order.append((s['index'], name, pid))
spotify = int(open('$work/spotify.pid').read()); totem = int(open('$work/totem.pid').read())
def parent(p):
    try: return int(open(f'/proc/{p}/stat').read().rsplit(')', 1)[1].split()[1])
    except Exception: return 0
for index, name, pid in order:
    level = levels.get(name) or (85 if parent(pid) == spotify else 100 if parent(pid) == totem else None)
    if level: subprocess.run(['pactl', 'set-sink-input-volume', str(index), f'{level}%'])
"
}
# The players start once the extension has connected, so the rows come in the hero's order: rows are
# listed in the order their sources appear, and in the hero the browser tab came first.
start_players() {
  # The fake players quit when their stdin closes, so it is left open.
  FMC_FAKE_IDENTITY=Spotify FMC_FAKE_DESKTOP=spotify FMC_FAKE_TITLE="Paper Lanterns" FMC_FAKE_ARTIST="The Quiet Harbour" \
  FMC_FAKE_ART="$assets/lanterns.png" FMC_FAKE_LENGTH=214 FMC_FAKE_POSITION=58 FMC_FAKE_STATUS=Paused FMC_FAKE_CAN_PREVIOUS=1 \
    "$fake" spotify < <(sleep infinity) >"$work/spotify.log" 2>&1 &
  FMC_FAKE_IDENTITY="Media Player" FMC_FAKE_DESKTOP=org.gnome.Totem FMC_FAKE_TITLE="Holiday by the sea" FMC_FAKE_ARTIST="" \
  FMC_FAKE_ART="$assets/holiday.png" FMC_FAKE_LENGTH=2710 FMC_FAKE_POSITION=611 FMC_FAKE_STATUS=Paused \
    "$fake" totem < <(sleep infinity) >"$work/totem.log" 2>&1 &
  for _ in $(seq 1 50); do grep -q ready "$work/spotify.log" && grep -q ready "$work/totem.log" && break; sleep 0.1; done
  sed -n 's/.*"ready":\([0-9]*\).*/\1/p' "$work/spotify.log" >"$work/spotify.pid"
  sed -n 's/.*"ready":\([0-9]*\).*/\1/p' "$work/totem.log" >"$work/totem.pid"
  set_levels
}
stop_players() {
  kill "$(cat "$work/spotify.pid")" "$(cat "$work/totem.pid")" 2>/dev/null || true
  sleep 0.3
}

# --- the widget, once per theme ----------------------------------------------------------------------
px() { python3 -c "print(round($1 * $scale))"; }
window_geometry() { xdotool search --sync --onlyvisible --class FloatingMediaController | head -1; }

for theme in "${themes[@]}"; do
  mkdir -p "$XDG_CONFIG_HOME/FloatingMediaController"
  cat >"$XDG_CONFIG_HOME/FloatingMediaController/settings.json" <<EOF
{ "WindowX": $(px 427), "WindowY": $(px 27), "Theme": "$theme", "IsPinned": true, "ShowThumbnails": true, "CloseToTray": true }
EOF
  AVALONIA_GLOBAL_SCALE_FACTOR=$scale "$app" >"$work/app-$theme.log" 2>&1 &
  app_pid=$!
  python3 "$here/fake-extension.py" "$work/tabs.json" --browser Edge >"$work/extension-$theme.log" 2>&1 &
  ext_pid=$!
  for _ in $(seq 1 50); do grep -q ready "$work/extension-$theme.log" && break; sleep 0.1; done
  start_players
  win=$(window_geometry)
  sleep 4
  eval "$(xdotool getwindowgeometry --shell "$win")"
  import -window root "$out/panel-$theme.png"
  convert "$out/panel-$theme.png" -crop "${WIDTH}x${HEIGHT}+${X}+${Y}" +repage "$out/widget-$theme.png"

  if [ "$theme" = "${themes[0]}" ]; then
    # Settings: the gear in the header (first header button).
    xdotool mousemove $((X + $(px 10) + $(px 348) - $(px 6) - $(px 28) * 7 + $(px 14))) $((Y + $(px 10) + $(px 6) + $(px 14))) click 1
    sleep 1.5
    import -window root "$out/settings-$theme.png"
    # The settings scroll on a short screen: the end of them, with the shortcut command.
    xdotool mousemove $(px 200) $(px 300) click --repeat 10 5
    sleep 0.8
    import -window root "$out/settings-end-$theme.png"
    xdotool key Escape
    sleep 0.5
    # Collapse to the pill (fifth header button).
    xdotool mousemove $((X + $(px 10) + $(px 348) - $(px 6) - $(px 28) * 3 + $(px 14))) $((Y + $(px 10) + $(px 6) + $(px 14))) click 1
    sleep 1.5
    import -window root "$out/pill-$theme.png"
    eval "$(xdotool getwindowgeometry --shell "$win")"
    convert "$out/pill-$theme.png" -crop "${WIDTH}x${HEIGHT}+${X}+${Y}" +repage "$out/pill-widget-$theme.png"
    # A command back to the extension: the widget menu's "Refresh the list" (second item; the menu opens at the
    # pointer) sends requestSnapshot, checked below. This is the bridge's send path, which NativeAOT builds
    # must keep working (src/FloatingMediaController.Linux.Core/AotSuppressions.cs).
    xdotool mousemove $((X + WIDTH / 2)) $((Y + HEIGHT / 2)) click 3
    sleep 1
    xdotool mousemove_relative $(px 70) $(px 45) click 1
    sleep 1
    xdotool mousemove 5 5 # off the widget, so no hover or tooltip shows in the next themes
  fi

  if [ -n "${FMC_DEMO_KEEP:-}" ] && [ "$theme" = "${themes[-1]}" ]; then
    echo "widget left running on $DISPLAY (pid $app_pid)"; wait "$app_pid"
  fi
  "$app" --quit || true
  wait "$app_pid" 2>/dev/null || true
  kill "$ext_pid" 2>/dev/null || true
  wait "$ext_pid" 2>/dev/null || true
  stop_players
done

cp "$work"/*.log "$out/" 2>/dev/null || true
cp "$XDG_STATE_HOME/FloatingMediaController/app.log" "$out/app.log" 2>/dev/null || true
# What the screenshots cannot show by themselves: every source reached the widget, every run exited cleanly.
log="$out/app.log"
grep -q "MPRIS players: .*spotify.*totem" "$log" || { echo "the MPRIS players never reached the widget" >&2; exit 1; }
grep -q "Browser extension connected" "$log" || { echo "the extension never connected" >&2; exit 1; }
grep -q '"requestSnapshot"' "$out/extension-${themes[0]}.log" || { echo "the extension never got a command from the widget" >&2; exit 1; }
[ "$(grep -c '\[INFO\] Exited' "$log")" -eq ${#themes[@]} ] || { echo "the widget did not exit cleanly every time" >&2; exit 1; }
echo "screenshots in $out"
