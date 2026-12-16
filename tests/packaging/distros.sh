#!/usr/bin/env bash
# Installs the release packages in clean distro containers and starts the widget in each (check-installed.sh):
# the deb with apt, the rpm with dnf or zypper (dependencies resolved by the package manager), the AUR package's
# dependency list with pacman plus the tarball, and the AppImage on the oldest supported Ubuntu.
#
#   tests/packaging/distros.sh DIST_DIR [NAME…]
#
# NAME: ubuntu22 debian12 debian13 fedora rocky9 tumbleweed arch appimage (default: all). Needs Docker.
set -uo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
dist="$(cd "$1" && pwd)"; shift
names=("$@"); [ ${#names[@]} -gt 0 ] || names=(ubuntu22 debian12 debian13 fedora rocky9 tumbleweed arch appimage)
version="$(ls "$dist"/floating-media-controller-*-linux-x64.tar.gz | head -1 | sed -E 's/.*controller-(.*)-linux-x64.tar.gz/\1/')"
[ -n "$version" ] || { echo "no packages in $dist" >&2; exit 1; }

apt_deb='export DEBIAN_FRONTEND=noninteractive; apt-get update -qq && apt-get install -y -qq /dist/floating-media-controller_*_amd64.deb xvfb dbus >/dev/null'
declare -A image=(
  [ubuntu22]=ubuntu:22.04 [debian12]=debian:bookworm [debian13]=debian:trixie [fedora]=fedora:latest
  [rocky9]=rockylinux/rockylinux:9 [tumbleweed]=opensuse/tumbleweed [arch]=archlinux:latest [appimage]=ubuntu:22.04
)
declare -A setup=(
  [ubuntu22]="$apt_deb"
  [debian12]="$apt_deb"
  [debian13]="$apt_deb"
  [fedora]='dnf install -y -q /dist/floating-media-controller-*.x86_64.rpm xorg-x11-server-Xvfb dbus-daemon >/dev/null'
  [rocky9]='dnf install -y -q /dist/floating-media-controller-*.x86_64.rpm xorg-x11-server-Xvfb dbus-daemon >/dev/null'
  [tumbleweed]='zypper -q --non-interactive --no-gpg-checks install --allow-unsigned-rpm /dist/floating-media-controller-*.x86_64.rpm xorg-x11-server-Xvfb dbus-1 >/dev/null'
  # The AUR package: its depends=() from the PKGBUILD, then the files from the tarball, as package() copies them.
  [arch]='deps=$(sed -n "s/^depends=(\(.*\))$/\1/p" /dist/PKGBUILD); pacman -Syu --noconfirm --needed $deps xorg-server-xvfb dbus >/dev/null 2>&1 && tar -xzf /dist/floating-media-controller-*-linux-x64.tar.gz -C /tmp && cp -a /tmp/floating-media-controller-*/usr / '
  [appimage]='export DEBIAN_FRONTEND=noninteractive APPIMAGE_EXTRACT_AND_RUN=1; apt-get update -qq && apt-get install -y -qq xvfb dbus libfontconfig1 libx11-6 libx11-xcb1 libice6 libsm6 libxcursor1 libxext6 libxfixes3 libxi6 libxrandr2 libpulse0 >/dev/null'
)
declare -A command=([appimage]="/dist/floating-media-controller-$version-x86_64.AppImage")

failed=0
for name in "${names[@]}"; do
  echo "== $name (${image[$name]})"
  app="${command[$name]:-floating-media-controller}"
  if docker run --rm -v "$dist:/dist:ro" -v "$here:/test:ro" "${image[$name]}" \
       sh -c "${setup[$name]} && sh /test/check-installed.sh '$app' '$version'"; then
    :
  else
    echo "FAIL $name"; failed=1
  fi
done
[ $failed -eq 0 ] && echo "all PASS" || echo "some distros FAILED"
exit $failed
