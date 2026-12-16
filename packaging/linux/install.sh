#!/bin/sh
# Installs Floating Media Controller from this folder (the release tarball).
#
#   ./install.sh                  for you only: ~/.local (no root needed)
#   sudo ./install.sh --system    for everyone: /usr/local
#   ./install.sh --uninstall      (add --system for /usr/local)
#
# ~/.local/bin must be on PATH for the floating-media-controller command (it is on most distros).
set -eu
here="$(cd "$(dirname "$0")" && pwd)"
name=floating-media-controller
id=io.github.sarthak_panda.FloatingMediaController
prefix="$HOME/.local"
uninstall=false
for arg in "$@"; do
  case "$arg" in
    --system) prefix=/usr/local ;;
    --prefix=*) prefix="${arg#--prefix=}" ;;
    --uninstall) uninstall=true ;;
    -h|--help) sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown option: $arg" >&2; exit 2 ;;
  esac
done

files="lib/$name bin/$name share/applications/$id.desktop share/metainfo/$id.metainfo.xml share/doc/$name"
icons="$(cd "$here/usr/share/icons" && find hicolor -type f)"

if $uninstall; then
  for f in $files; do rm -rf "${prefix:?}/$f"; done
  for f in $icons; do rm -f "$prefix/share/icons/$f"; done
  echo "Removed from $prefix"
else
  mkdir -p "$prefix/lib" "$prefix/bin" "$prefix/share"
  rm -rf "${prefix:?}/lib/$name"
  cp -R "$here/usr/lib/$name" "$prefix/lib/"
  ln -sf "../lib/$name/$name" "$prefix/bin/$name"
  (cd "$here/usr" && find share -type f) | while read -r f; do
    mkdir -p "$prefix/$(dirname "$f")"
    cp "$here/usr/$f" "$prefix/$f"
  done
  # The menu entry runs the installed binary by path: ~/.local/bin is not on every desktop session's PATH.
  sed -i "s|^Exec=$name|Exec=$prefix/bin/$name|" "$prefix/share/applications/$id.desktop"
  echo "Installed in $prefix: run $name, or find Floating Media Controller in your apps."
fi

# Refresh the icon cache only where one already exists (as in /usr/local on some distros): a new cache in
# ~/.local would go stale when other apps add icons there, and hide them.
if [ -f "$prefix/share/icons/hicolor/icon-theme.cache" ] && command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t "$prefix/share/icons/hicolor" 2>/dev/null || true
fi
