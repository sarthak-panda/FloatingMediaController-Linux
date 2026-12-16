#!/usr/bin/env bash
# Fetches the packaging tools build.sh needs, at pinned versions, into DIR (default: .tools) and prints the
# PATH line to use:   eval "$(packaging/linux/tools.sh)"
#
# nfpm (deb, rpm) is built from its Go module; appimagetool and the AppImage type-2 runtime come from their
# GitHub releases (the runtime for the machine this runs on, which is the AppImage's architecture).
set -euo pipefail
dir="${1:-$(cd "$(dirname "$0")/../.." && pwd)/.tools}"
nfpm_version=v2.49.2
appimagetool_release=continuous
machine="$(uname -m)"
mkdir -p "$dir/bin"
if [ ! -x "$dir/bin/nfpm" ]; then
  GOBIN="$dir/bin" go install "github.com/goreleaser/nfpm/v2/cmd/nfpm@$nfpm_version" >&2
fi
if [ ! -x "$dir/bin/appimagetool" ]; then
  curl -fsSL -o "$dir/bin/appimagetool" \
    "https://github.com/AppImage/appimagetool/releases/download/$appimagetool_release/appimagetool-$machine.AppImage"
  chmod +x "$dir/bin/appimagetool"
fi
if [ ! -f "$dir/runtime-$machine" ]; then
  curl -fsSL -o "$dir/runtime-$machine" \
    "https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-$machine"
fi
echo "export PATH=\"$dir/bin:\$PATH\" APPIMAGE_RUNTIME=\"$dir/runtime-$machine\" APPIMAGE_EXTRACT_AND_RUN=1"
