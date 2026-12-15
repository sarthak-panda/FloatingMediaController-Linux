# Phase 1: shared code with the main repository

Phase 1 sets up how code is shared with the [main repository](https://github.com/sarthak-panda/FloatingMediaController) without changing it, and proves the shared bridge works on Linux.

## What is shared, and how

`shared/upstream.json` pins one upstream commit, currently `9c6c7fd693aa` (the **v1.6.0** release), and lists what comes from it.

| Upstream | Here | How |
|---|---|---|
| `Services/BrowserBridgeServer.cs` | `src/FloatingMediaController.Linux.Core/Upstream/` | copied as is |
| `Services/Identity.cs` | same folder | copied, then `shared/patches/Identity.cs.patch` applied |
| `MediaSessionSnapshot`, `MediaTimeline` (from `MediaSessionService.cs`, which is Windows-only) | `Upstream/MediaSessionModels.cs` | only these two types are extracted |
| `tests/…/BridgeStressTests.cs`, `CoreLogicTests.cs` | `tests/FloatingMediaController.Linux.Tests/Upstream/` | copied as is |
| `SourceCatalogTests`, `ArtworkUrlTests`, `TitleTests` (from `FeatureTests.cs`) | `Upstream/FeatureTests.Portable.cs` | only these classes are extracted; the rest test WPF code |

`src/FloatingMediaController.Linux.Core/Infrastructure/Log.cs` replaces the upstream `Log` with the same API. It writes to `$XDG_STATE_HOME/FloatingMediaController/app.log`.

**Never edit a file under `Upstream/` by hand.** To change one, change it upstream (best) or add a patch under `shared/patches/`.

```bash
python3 scripts/sync-upstream.py            # re-create Upstream/ from the pinned commit
```

```bash
python3 scripts/sync-upstream.py --check    # exit 1 if any vendored file differs (CI runs this)
```

```bash
python3 scripts/sync-upstream.py --update v1.7.0   # move the pin to a tag, branch or commit, then re-sync
```

After `--update`, run the tests and the extension test (below). If a patch no longer applies, the script stops and changes nothing.

## Results

- **76 tests pass on Linux**, including all of the upstream bridge stress tests (`dotnet test -c Release`).
- **The real extension works with the Linux bridge.** `tests/extension-compat/run.sh` fetches `extension/` from the pinned commit, loads it in headless Chromium, and runs `tests/BridgeHost` (the shared `BrowserBridgeServer` in a console app). It plays a local test page and checks, on the page's own `<audio>` element: the extension connects, the tab is listed with its timeline, pause, play, volume, mute, unmute, seek, toggle, and a closed tab disappears. All 11 checks pass, for both the pinned commit and the current `main`.

```bash
tests/extension-compat/run.sh                     # the pinned commit
```

```bash
EXTENSION_REF=main tests/extension-compat/run.sh  # what is coming next
```

It needs Node 18+ and a Chromium-based browser (set `BROWSER_PATH` if it is not found).

## Changes worth proposing upstream

None of these are needed for the Linux build: each is handled here. Each one would make the shared code simpler to vendor. They are small, and none changes behaviour on Windows.

1. **`Identity.cs`: wrap the `AppInfo.GetFromAppUserModelId` block in `#if WINDOWS`.** `WINDOWS` is defined automatically for `net10.0-windows` targets, so the Windows build is unchanged.
2. **`Identity.cs`, `AppMatcher`: find the package folder by splitting the path on both `\` and `/`.** On Linux, `Path.GetDirectoryName` does not treat `\` as a separator, so `Matching_OperaGxAndStoreApps` fails. For Windows paths the result is the same.
3. **`BrowserBridgeServer.Send(int, object)`: take a typed command.** Today it serializes an anonymous object with reflection-based `JsonSerializer`, which NativeAOT does not support (warnings IL2026 and IL3050). Proposed: a `BridgeCommand` record (`Action`, `TabId?`, `Volume?`, `Muted?`, `Position?`) and a source-generated `JsonSerializerContext`, so the JSON on the wire stays the same. Until then this repository builds Core with `IL2026;IL3050` as warnings, not errors (see the Core `.csproj`). The Linux app will call `Send` with a `JsonElement` it builds through source-generated JSON, so the release build is not affected.
4. **Move `MediaSessionSnapshot` and `MediaTimeline` into their own file.** Then they can be copied, not extracted.

With 1, 2 and 4 accepted, `shared/patches/` would be empty and every shared file a plain copy.

## Not in Phase 1

- **Theme colours and site names** are still in XAML and C# that is mixed with WPF code. They move over in Phase 3, when the UI is ported.
- **Extension version policy**: the Linux app will log the extension's version from its `hello` message and state the supported range (from 1.6). That is app code, so it comes in Phase 2.
