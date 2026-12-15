#!/usr/bin/env bash
# Runs the extension compatibility test against the extension at the upstream commit pinned in
# shared/upstream.json (the same commit the shared bridge code comes from). The extension is fetched,
# never copied into this repository. EXTENSION_REF=main (or a tag) tests another upstream ref instead;
# EXTENSION=/path/to/extension tests a local checkout.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
dotnet build "$root/tests/BridgeHost" -c Release -nologo -v quiet >/dev/null
if [ -z "${EXTENSION:-}" ]; then
  work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT
  repo="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["repository"])' "$root/shared/upstream.json")"
  commit="${EXTENSION_REF:-$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["commit"])' "$root/shared/upstream.json")}"
  git -C "$work" init -q
  git -C "$work" remote add origin "$repo"
  git -C "$work" fetch -q --depth 1 --filter=blob:none origin "$commit"
  git -C "$work" sparse-checkout set --no-cone /extension/
  git -C "$work" checkout -q FETCH_HEAD
  export EXTENSION="$work/extension"
  echo "Extension from $repo at $(git -C "$work" rev-parse --short=12 HEAD) (${commit:0:40})"
fi
node "$root/tests/extension-compat/compat-test.mjs"
