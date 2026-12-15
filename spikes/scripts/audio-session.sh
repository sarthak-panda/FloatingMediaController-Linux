#!/bin/bash
# Runs inside dbus-run-session as the test user: audio stack, two players, then the probe checks.
P=/opt/fmc-probe/AudioProbe
pipewire >/tmp/fmc-pw.log 2>&1 &
sleep 1; wireplumber >/tmp/fmc-wp.log 2>&1 &
sleep 1; pipewire-pulse >/tmp/fmc-pwp.log 2>&1 &
sleep 2
pactl load-module module-null-sink sink_name=speakers sink_properties=device.description=Speakers >/dev/null
pactl load-module module-null-sink sink_name=headphones sink_properties=device.description=Headphones >/dev/null
pactl set-default-sink speakers
cvlc --intf dummy --control dbus --no-video /opt/fmc-probe/tone.wav >/tmp/fmc-vlc.log 2>&1 &
paplay /opt/fmc-probe/beep.wav &
sleep 3
step() { echo; echo "################ $*"; }
step "REPORT"; $P report
VLC=$($P report | grep -o '^org.mpris.MediaPlayer2.vlc[^ ]*' | head -1)
VS=$($P report | grep -E '^stream .*binary=vlc' | sed -E 's/^stream #([0-9]+).*/\1/' | head -1)
PS=$($P report | grep -E '^stream .*binary=pacat' | sed -E 's/^stream #([0-9]+).*/\1/' | head -1)
echo "vlc bus=$VLC vlcStream=$VS paplayStream=$PS"
( $P watch 9 > /tmp/fmc-watch.log 2>&1 ) & WATCH=$!
sleep 1.5
step "PAUSE via MPRIS"; $P mpris $VLC Pause; sleep 1; $P report | grep -E 'status=|^stream #'$VS
step "PLAY via MPRIS"; $P mpris $VLC Play; sleep 1; $P report | grep -E 'status='
step "SEEK to 42s"; $P seek $VLC 42; sleep 1; $P report | grep -E 'position='
step "UNBALANCED 80%/40% set by pactl, then widget sets 50%"; pactl set-sink-input-volume $VS 80% 40%; $P volume $VS 0.5; pactl list sink-inputs | grep -A14 "Sink Input #$VS" | grep -E '^\s+Volume'
step "MUTE paplay"; $P mute $PS on; pactl list sink-inputs | grep -A14 "Sink Input #$PS" | grep -E 'Mute'
step "MOVE vlc to headphones"; HP=$(pactl list short sinks | awk '$2=="headphones"{print $1}'); $P move $VS $HP; $P report | grep -E '^stream #'$VS
wait $WATCH
step "EVENTS seen by watch"; cat /tmp/fmc-watch.log
