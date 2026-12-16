#!/usr/bin/env bash
# Builds the Linux release assets: a NativeAOT binary, staged in the installed layout, then packed.
#
#   packaging/linux/build.sh [--version 0.5.0] [--arch x64|arm64] [--out dist] [--formats "tar appimage deb rpm"]
#                            [--publish-dir DIR]
#
# Assets (in --out):
#   floating-media-controller-VERSION-linux-ARCH.tar.gz   the files, with install.sh (~/.local or /usr/local)
#   floating-media-controller-VERSION-MACHINE.AppImage    one file for any distro (+ .zsync, for updaters)
#   floating-media-controller_VERSION-1_DEBARCH.deb       Debian, Ubuntu, Mint, Pop!_OS…   (nfpm)
#   floating-media-controller-VERSION-1.MACHINE.rpm       Fedora, openSUSE…                 (nfpm)
#   SHA256SUMS-ARCH
# The AUR PKGBUILD is made from the tarballs afterwards: packaging/linux/aur/pkgbuild.sh.
#
# Needs: dotnet (10), clang and zlib headers (NativeAOT), objdump; nfpm for deb/rpm; appimagetool for the AppImage
# (APPIMAGE_RUNTIME may name a pinned type-2 runtime file). packaging/linux/tools.sh fetches pinned nfpm and
# appimagetool. --publish-dir reuses an existing `dotnet publish` output instead of building.
#
# Layout (the same in every package):
#   /usr/lib/floating-media-controller/{floating-media-controller, libSkiaSharp.so, libHarfBuzzSharp.so}
#   /usr/bin/floating-media-controller -> ../lib/floating-media-controller/floating-media-controller
#   /usr/share/applications/io.github.sarthak_panda.FloatingMediaController.desktop
#   /usr/share/metainfo/io.github.sarthak_panda.FloatingMediaController.metainfo.xml
#   /usr/share/icons/hicolor/{16x16…512x512,scalable}/apps/io.github.sarthak_panda.FloatingMediaController.{png,svg}
#   /usr/share/doc/floating-media-controller/{LICENSE, THIRD-PARTY-NOTICES.md, font licenses}
set -euo pipefail
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
id=io.github.sarthak_panda.FloatingMediaController
name=floating-media-controller

version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/FloatingMediaController.Linux/FloatingMediaController.Linux.csproj")"
arch=x64
out="$root/dist"
formats="tar appimage deb rpm"
publish=""
while [ $# -gt 0 ]; do
  case "$1" in
    --version) version="${2#v}"; shift 2 ;;
    --arch) arch="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --formats) formats="$2"; shift 2 ;;
    --publish-dir) publish="$2"; shift 2 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
done
case "$arch" in
  x64) machine=x86_64; debarch=amd64 ;;
  arm64) machine=aarch64; debarch=arm64 ;;
  *) echo "--arch must be x64 or arm64" >&2; exit 2 ;;
esac
want() { [[ " $formats " == *" $1 "* ]]; }
mkdir -p "$out"; out="$(cd "$out" && pwd)"
work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT

# ------------------------------------------------------------------ binary
if [ -z "$publish" ]; then
  publish="$work/publish"
  echo "Publishing $version for linux-$arch (NativeAOT)…"
  dotnet publish "$root/src/FloatingMediaController.Linux" -c Release -r "linux-$arch" -p:PublishAot=true \
    -p:Version="$version" -o "$publish" -v q -nologo
fi
built="$("$publish/FloatingMediaController.Linux" --version 2>/dev/null || true)"
[ -z "$built" ] || [ "$arch" != x64 ] || [ "$built" = "$version" ] || { echo "the binary says $built, not $version" >&2; exit 1; }

# ------------------------------------------------------------------ glibc
# The binary needs the glibc it was linked against, or newer. Built on Ubuntu 22.04 that is 2.34 (Ubuntu 22.04,
# Debian 12, Fedora 35, RHEL 9 and later); built on a newer system it can be more (fmod@GLIBC_2.38 on Ubuntu 24.04).
# FMC_MAX_GLIBC (CI: 2.34) turns a higher requirement into an error.
needs="$(for f in "$publish/FloatingMediaController.Linux" "$publish"/lib*.so; do objdump -T "$f"; done 2>/dev/null \
  | grep -oE 'GLIBC_[0-9]+\.[0-9]+' | sed 's/GLIBC_//' | sort -Vu | tail -1)"
echo "Needs glibc ${needs:-?}"
if [ -n "${FMC_MAX_GLIBC:-}" ] && [ -n "$needs" ] && [ "$(printf '%s\n' "$needs" "$FMC_MAX_GLIBC" | sort -V | tail -1)" != "$FMC_MAX_GLIBC" ]; then
  echo "the binary needs glibc $needs, more than FMC_MAX_GLIBC=$FMC_MAX_GLIBC: build on an older system" >&2
  exit 1
fi

# ------------------------------------------------------------------ staged tree
stage="$work/stage"
lib="$stage/usr/lib/$name"
share="$stage/usr/share"
install -d "$lib" "$stage/usr/bin" "$share/applications" "$share/metainfo" "$share/doc/$name" "$share/icons/hicolor/scalable/apps"
install -m 755 "$publish/FloatingMediaController.Linux" "$lib/$name"
install -m 755 "$publish/libSkiaSharp.so" "$publish/libHarfBuzzSharp.so" "$lib/"
ln -s "../lib/$name/$name" "$stage/usr/bin/$name"
install -m 644 "$here/$id.desktop" "$share/applications/"
sed "s/<release version=\"[^\"]*\"/<release version=\"$version\"/" "$here/$id.metainfo.xml" >"$share/metainfo/$id.metainfo.xml"
for dir in "$here"/icons/*x*/; do
  size="$(basename "$dir")"
  install -Dm 644 "$dir/$id.png" "$share/icons/hicolor/$size/apps/$id.png"
done
install -m 644 "$here/icons/$id.svg" "$share/icons/hicolor/scalable/apps/"
install -m 644 "$root/LICENSE" "$here/THIRD-PARTY-NOTICES.md" "$root"/src/FloatingMediaController.Linux/Assets/Fonts/*.txt "$share/doc/$name/"
[ -s "$lib/$name" ] || { echo "no binary in $publish" >&2; exit 1; }
find "$stage" -exec touch -h -d "@${SOURCE_DATE_EPOCH:-$(git -C "$root" log -1 --format=%ct 2>/dev/null || date +%s)}" {} +

assets=()

# ------------------------------------------------------------------ tar.gz
if want tar; then
  base="$name-$version-linux-$arch"
  mkdir -p "$work/tar/$base"
  cp -a "$stage/usr" "$work/tar/$base/"
  install -m 755 "$here/install.sh" "$work/tar/$base/install.sh"
  tar -C "$work/tar" --owner=0 --group=0 --numeric-owner -czf "$out/$base.tar.gz" "$base"
  assets+=("$base.tar.gz")
fi

# ------------------------------------------------------------------ AppImage
if want appimage; then
  command -v appimagetool >/dev/null || { echo "appimagetool is not on PATH (packaging/linux/tools.sh)" >&2; exit 1; }
  appdir="$work/AppDir"
  cp -a "$stage" "$appdir"
  ln -s "usr/bin/$name" "$appdir/AppRun"
  cp "$here/$id.desktop" "$appdir/$id.desktop"
  cp "$here/icons/256x256/$id.png" "$appdir/$id.png"
  ln -s "$id.png" "$appdir/.DirIcon"
  image="$name-$version-$machine.AppImage"
  runtime=(); [ -n "${APPIMAGE_RUNTIME:-}" ] && runtime=(--runtime-file "$APPIMAGE_RUNTIME")
  # Update information: AppImageUpdate and appimaged find newer releases through the .zsync file.
  update="gh-releases-zsync|sarthak-panda|FloatingMediaController-Linux|latest|$name-*-$machine.AppImage.zsync"
  (cd "$out" && ARCH="$machine" APPIMAGE_EXTRACT_AND_RUN=1 appimagetool --no-appstream "${runtime[@]}" -u "$update" "$appdir" "$out/$image" >"$work/appimagetool.log" 2>&1) \
    || { cat "$work/appimagetool.log" >&2; exit 1; }
  assets+=("$image")
  [ -f "$out/$image.zsync" ] && assets+=("$image.zsync")
fi

# ------------------------------------------------------------------ deb, rpm
for format in deb rpm; do
  want "$format" || continue
  command -v nfpm >/dev/null || { echo "nfpm is not on PATH (packaging/linux/tools.sh)" >&2; exit 1; }
  case "$format" in
    deb) file="${name}_${version}-1_${debarch}.deb"; nfpm_arch=$debarch ;;
    rpm) file="$name-$version-1.$machine.rpm"; nfpm_arch=$machine ;;
  esac
  sed -e "s|\${VERSION}|$version|g" -e "s|\${NFPM_ARCH}|$nfpm_arch|g" -e "s|\${STAGE}|$stage|g" "$here/nfpm.yaml" >"$work/nfpm-$format.yaml"
  {
    echo "contents:"
    for d in "/usr/lib/$name" "/usr/share/doc/$name"; do
      printf '  - dst: %s\n    type: dir\n    file_info: {mode: 0755}\n' "$d"
    done
    printf '  - src: ../lib/%s/%s\n    dst: /usr/bin/%s\n    type: symlink\n' "$name" "$name" "$name"
    (cd "$stage" && find usr -type f | sort) | while read -r f; do
      printf '  - src: %s\n    dst: /%s\n    file_info: {mode: 0%s}\n' "$stage/$f" "$f" "$(stat -c %a "$stage/$f")"
    done
  } >>"$work/nfpm-$format.yaml"
  nfpm package -f "$work/nfpm-$format.yaml" -p "$format" -t "$out/$file" >/dev/null
  assets+=("$file")
done

(cd "$out" && sha256sum "${assets[@]}" >"SHA256SUMS-$arch")
printf '%s\n' "${assets[@]/#/$out/}"
