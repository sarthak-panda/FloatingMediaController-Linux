# Phase 5: packaging and CI

Phase 5 turns the app into release assets: one NativeAOT binary, packed as an AppImage, a deb, an rpm, a tarball
with an installer, and an AUR package, for x86-64 and ARM64. How to build them and make a release:
[packaging/linux/README.md](../packaging/linux/README.md).

| Asset | Size (x64) | For |
|---|---|---|
| `floating-media-controller-0.5.0-x86_64.AppImage` (+ `.zsync`) | 20 MB | any distro, no install; AppImageUpdate finds new releases |
| `floating-media-controller_0.5.0-1_amd64.deb` | 22 MB | Ubuntu, Debian, Mint, Pop!_OS… |
| `floating-media-controller-0.5.0-1.x86_64.rpm` | 23 MB | Fedora, openSUSE, RHEL 9 clones |
| `floating-media-controller-0.5.0-linux-x64.tar.gz` | 21 MB | by hand: `./install.sh` into `~/.local` or `/usr/local` |
| AUR `floating-media-controller-bin` | (the tarball) | Arch and its derivatives |

## NativeAOT

The release binary is compiled ahead of time (`dotnet publish -p:PublishAot=true`): no .NET runtime to install,
and against the Release (JIT) build on the same machine:

| | NativeAOT | JIT |
|---|---|---|
| Window on screen after start | 0.5 s | 1.5 s |
| Memory (RSS) after 5 s, nothing playing | 128 MB | 168 MB |

Two changes made it build and run:

- The bridge code shared with Windows (`Upstream/BrowserBridgeServer.cs`, never edited here) serializes its payloads
  with `JsonSerializer.Serialize<object>`, which NativeAOT flags. Every payload is a `JsonElement` built by the view
  model, whose converter needs no generated code, so the warning is suppressed for that one method
  (`Core/AotSuppressions.cs`, with the reason) and System.Text.Json's reflection fallback stays on.
  `tests/ui/demo.sh` now clicks *Refresh the list* and fails unless the extension receives the command, so every
  build, the AOT one included, proves the send path works.
- **Invariant globalization**: no ICU. Its package is named after its version (libicu72, libicu74…), so one deb or
  rpm could not depend on it. The app reads the locale from the environment and formats nothing by culture.

## What the packages hold

The same files in every format ([layout](../packaging/linux/README.md)): the app in
`/usr/lib/floating-media-controller` with a link in `/usr/bin`, the menu entry
`io.github.sarthak_panda.FloatingMediaController.desktop` (with *Show or Hide the Widget* and *Quit* actions), AppStream
metainfo, icons from 16 to 512 px plus SVG (the extension's icon, redrawn as SVG), the license and third-party notices.

- **Dependencies.** Avalonia loads the X11 libraries with `dlopen`, so `ldd` misses them; they are listed by hand.
  The deb names Debian packages; the rpm requires libraries (`libX11.so.6()(64bit)`…), so the same file installs
  on Fedora, RHEL 9 and openSUSE; the AUR package lists Arch packages.
- **The rpm owns only its own directories**, not shared ones such as `/usr/share/icons/hicolor`, so removing it
  removes `/usr/lib/floating-media-controller` and nothing else.
- **glibc.** The binary needs the glibc it was linked against: built on Ubuntu 24.04 that is 2.38 (`fmod`), which
  would shut out Ubuntu 22.04 and Debian 12. Release builds therefore run on Ubuntu 22.04 runners, giving 2.34, and
  `build.sh` fails a build that needs more (`FMC_MAX_GLIBC`).
- **The app names itself by how it was installed.** Autostart, the `--toggle` hint in Settings and the tiling
  compositor lines use the AppImage's path when run from one (`$APPIMAGE`), `floating-media-controller` when that
  command on `PATH` is this binary (deb, rpm, AUR), and the binary's path otherwise (an unpacked tarball). The
  tarball's installer writes the absolute path into its menu entry, as `~/.local/bin` is not on every desktop's PATH.

## Checked

On this machine (Ubuntu 24.04):

- The deb installed with `apt` (dependencies resolved), then the Phase 4 suites run against the installed
  `/usr/bin/floating-media-controller`: `tests/ui/compositors.sh` (X11 with tray, GNOME, KDE on Wayland and X11 with
  blur, Sway) and `tests/ui/shortcuts.sh` all pass.
- The AppImage (extract-and-run mode) passes the X11 and Sway desktop checks; its update information points at
  this repository's releases.
- The tarball's `install.sh` into a scratch home and `--uninstall` leaves no file behind.
- The rpm's metadata, requirements and file list (`rpm -qp`); the PKGBUILD's `package()` against the real tarball.
- `desktop-file-validate` and `appstreamcli validate` pass.

In CI (the `packages` job, and the release workflow): [`tests/packaging/distros.sh`](../tests/packaging/distros.sh)
installs each package in a clean container and starts the widget under Xvfb: the deb on Ubuntu 22.04, Debian 12 and
13; the rpm on Fedora, Rocky Linux 9 and openSUSE Tumbleweed; the AUR package's dependency list on Arch; the
AppImage on Ubuntu 22.04. Docker images could not be downloaded in this development session, so **these run for
the first time on GitHub**.

## Releases

Pushing a `v*` tag, or starting it by hand with a version (Actions → Release → Run workflow; it then creates the tag), runs [`release.yml`](../.github/workflows/release.yml): x64 and ARM64 builds on Ubuntu 22.04
runners, the distro installs, then a GitHub release with every asset and `SHA256SUMS`. The AUR package is pushed
when the repository has an `AUR_SSH_KEY` secret (an AUR account's SSH key); until then its PKGBUILD and .SRCINFO are
a workflow artifact, ready to upload by hand.

## Before the public beta

- **License: MIT** ([`LICENSE`](../LICENSE)), in every package (`/usr/share/doc/floating-media-controller/LICENSE`,
  and `/usr/share/licenses/` on Arch) and the AppStream metadata. The main repository has no license file of its
  own yet; the files vendored from it (`Upstream/`) are covered here by the same owner's choice.
- The first tagged release, and with it the first run of the ARM64 build and of the distro installs.
- The AUR account and `AUR_SSH_KEY` secret.
- Flathub stays Phase 7, as planned.
