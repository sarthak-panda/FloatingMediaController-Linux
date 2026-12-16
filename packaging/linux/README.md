# Linux packaging

Everything a release contains is built by [`build.sh`](build.sh) from one NativeAOT binary, staged in the same
layout for every format:

| Path | What |
|---|---|
| `/usr/lib/floating-media-controller/` | `floating-media-controller` (the app, NativeAOT), `libSkiaSharp.so`, `libHarfBuzzSharp.so` |
| `/usr/bin/floating-media-controller` | link to the app |
| `/usr/share/applications/io.github.sarthak_panda.FloatingMediaController.desktop` | [menu entry](io.github.sarthak_panda.FloatingMediaController.desktop), with *Show or Hide* and *Quit* actions |
| `/usr/share/metainfo/io.github.sarthak_panda.FloatingMediaController.metainfo.xml` | [AppStream](io.github.sarthak_panda.FloatingMediaController.metainfo.xml) (software centres) |
| `/usr/share/icons/hicolor/…/apps/io.github.sarthak_panda.FloatingMediaController.{png,svg}` | [icons](icons/), 16–512 px and SVG |
| `/usr/share/doc/floating-media-controller/` | the [license](../../LICENSE) (MIT), [third-party notices](THIRD-PARTY-NOTICES.md) and font licenses |

The desktop file's name is the app id the global-shortcut portal is told (`AppInfo.Id`), so the desktop shows the
app's name and icon beside its shortcut.

```bash
eval "$(packaging/linux/tools.sh)"
```

```bash
packaging/linux/build.sh --version 0.6.0 --arch x64
```

`tools.sh` fetches pinned nfpm and appimagetool into `.tools/`; `build.sh` needs `dotnet` 10, `clang` and the zlib
headers. Its options: `--formats "tar appimage deb rpm"`, `--out DIR`, `--publish-dir DIR` (reuse a publish
output). The binary needs the glibc of the system it was built on: release builds run on Ubuntu 22.04, so it needs
2.34; `FMC_MAX_GLIBC=2.34` makes a newer requirement an error.

| File | Made by |
|---|---|
| [`nfpm.yaml`](nfpm.yaml) | deb and rpm metadata and dependencies (the rpm requires libraries, not package names, so it installs on Fedora and openSUSE alike) |
| [`install.sh`](install.sh) | the tarball's installer: `~/.local` or `/usr/local`, and `--uninstall` |
| [`aur/PKGBUILD.in`](aur/PKGBUILD.in), [`aur/pkgbuild.sh`](aur/pkgbuild.sh) | the AUR package `floating-media-controller-bin` (PKGBUILD and .SRCINFO) from the release tarballs |
| [`compositor-rules/`](compositor-rules/) | optional window rules and binds for Sway, i3, Hyprland and niri |

## Making a release

1. Set `<Version>` in `src/FloatingMediaController.Linux/FloatingMediaController.Linux.csproj` and add a `<release>`
   to the metainfo file.
2. Start it, either way:
   - on GitHub: **Actions → Release → Run workflow**, pick the branch (normally `main`) and type the version
     (`0.6.0`). The tag `v0.6.0` is created on that commit when the release is published; if the tag already
     exists, that tag is rebuilt and the release's files are replaced. From a terminal:
     `gh workflow run release.yml -f version=0.6.0`;
   - or tag and push: `git tag v0.6.0 && git push origin v0.6.0`.
3. [`.github/workflows/release.yml`](../../.github/workflows/release.yml) builds x64 and arm64, installs the x64
   packages on eight distros ([`tests/packaging/distros.sh`](../../tests/packaging/distros.sh)), publishes the
   GitHub release with `SHA256SUMS`, and pushes the AUR package when the `AUR_SSH_KEY` secret is set (otherwise
   the PKGBUILD and .SRCINFO are left as a workflow artifact).
