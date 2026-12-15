#!/bin/bash
# Prepares an Ubuntu 24.04 machine or container (as root) to rerun the Phase 0 checks headlessly.
# Everything runs as an unprivileged "tester" user because VLC refuses to run as root.
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
export DEBIAN_FRONTEND=noninteractive AVALONIA_TELEMETRY_OPTOUT=1
apt-get update -qq
apt-get install -y -qq dotnet-sdk-10.0 pipewire pipewire-pulse wireplumber pulseaudio-utils libpulse0 \
  vlc-bin vlc-plugin-base xvfb xdotool x11-utils x11-apps x11-xserver-utils hsetroot imagemagick \
  openbox picom sway xwayland foot xterm grim mutter kwin-wayland python3-gi clang zlib1g-dev
id tester >/dev/null 2>&1 || useradd -m tester
mkdir -p /opt/fmc-out && chmod 777 /opt/fmc-out
dotnet publish "$HERE/../AudioProbe" -c Release -o /opt/fmc-probe
dotnet publish "$HERE/../WindowSpike" -c Release -o /opt/fmc-window
dotnet publish "$HERE/../WindowSpike" -c Release -r linux-x64 -p:PublishAot=true -o /opt/fmc-window-aot
python3 - <<'PY'
import wave, struct, math
for name, f in [('/opt/fmc-probe/tone.wav', 440), ('/opt/fmc-probe/beep.wav', 660)]:
    w = wave.open(name, 'wb'); w.setnchannels(2); w.setsampwidth(2); w.setframerate(44100)
    second = b''.join(struct.pack('<hh', int(3000*math.sin(2*math.pi*f*i/44100)), int(1500*math.sin(2*math.pi*f*i/44100))) for i in range(44100))
    for _ in range(120): w.writeframes(second)
    w.close()
PY
cp "$HERE"/*.sh "$HERE"/*.py /opt/fmc-window/ && cp "$HERE/audio-session.sh" /opt/fmc-probe/session.sh
# kwin_wayland carries file capabilities a container may refuse; a plain copy has none.
cp /usr/bin/kwin_wayland /opt/kwin_wayland
chmod -R a+rX /opt/fmc-probe /opt/fmc-window /opt/fmc-window-aot /opt/kwin_wayland
echo "ready: run $HERE/run-all.sh"
