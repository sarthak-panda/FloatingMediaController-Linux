#!/usr/bin/env bash
# Writes the AUR package floating-media-controller-bin (PKGBUILD and .SRCINFO) for a release, from the
# tarballs packaging/linux/build.sh made:
#
#   packaging/linux/aur/pkgbuild.sh DIST_DIR VERSION OUT_DIR
#
# Each tarball found (linux-x64, linux-arm64) adds its architecture, download URL and checksum.
set -euo pipefail
dist="$1" version="${2#v}" out="$3"
here="$(cd "$(dirname "$0")" && pwd)"
url="https://github.com/sarthak-panda/FloatingMediaController-Linux/releases/download/v$version"
mkdir -p "$out"
python3 - "$here/PKGBUILD.in" "$dist" "$version" "$url" "$out" <<'PY'
import hashlib, os, re, sys
template, dist, version, url, out = sys.argv[1:]
arches, sources, srcinfo_arch = [], "", ""
for arch, machine in (("x64", "x86_64"), ("arm64", "aarch64")):
    name = f"floating-media-controller-{version}-linux-{arch}.tar.gz"
    path = os.path.join(dist, name)
    if not os.path.exists(path):
        continue
    digest = hashlib.sha256(open(path, "rb").read()).hexdigest()
    arches.append(machine)
    sources += f'source_{machine}=("{url}/{name}")\nsha256sums_{machine}=(\'{digest}\')\n'
    srcinfo_arch += f"\tsource_{machine} = {url}/{name}\n\tsha256sums_{machine} = {digest}\n"
if not arches:
    sys.exit(f"no tarballs for {version} in {dist}")

text = open(template).read()
text = text.replace("@VERSION@", version).replace("@ARCHES@", " ".join(f"'{a}'" for a in arches))
text = text.replace("@SOURCES@\n", sources)
open(os.path.join(out, "PKGBUILD"), "w").write(text)

# .SRCINFO, as makepkg --printsrcinfo writes it, from the PKGBUILD's simple assignments.
def values(key):
    m = re.search(rf"^{key}=\((.*?)\)$", text, re.M | re.S) or re.search(rf"^{key}=(.*)$", text, re.M)
    raw = m.group(1)
    return re.findall(r"'([^']*)'|\"([^\"]*)\"|(\S+)", raw) if "(" in m.group(0) else [(raw.strip("'\""), "", "")]
def flat(key):
    return ["".join(v) for v in values(key)]
pkgbase = flat("pkgname")[0]
lines = [f"pkgbase = {pkgbase}"]
lines += [f"\tpkgdesc = {flat('pkgdesc')[0]}", f"\tpkgver = {version}", f"\tpkgrel = {flat('pkgrel')[0]}",
          f"\turl = {flat('url')[0]}"]
lines += [f"\tarch = {a}" for a in arches]
lines += [f"\tlicense = {l}" for l in flat("license")]
lines += [f"\tdepends = {d}" for d in flat("depends")]
lines += [f"\toptdepends = {d}" for d in flat("optdepends")]
lines += [f"\tprovides = {d}" for d in flat("provides")]
lines += [f"\tconflicts = {d}" for d in flat("conflicts")]
lines += [f"\toptions = {d}" for d in flat("options")]
srcinfo = "\n".join(lines) + "\n" + srcinfo_arch + f"\npkgname = {pkgbase}\n"
open(os.path.join(out, ".SRCINFO"), "w").write(srcinfo)
PY
