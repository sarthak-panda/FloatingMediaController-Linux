// Extension compatibility test: the real browser extension (from the main repository) against the Linux
// build of the bridge (tests/BridgeHost, running the shared BrowserBridgeServer), in headless Chromium.
//
//   EXTENSION=/path/to/FloatingMediaController/extension node tests/extension-compat/compat-test.mjs
//
// Optional: BROWSER_PATH (a Chromium-based browser; default: Playwright's Chromium, then google-chrome),
//           BRIDGE_HOST (path to the built BridgeHost dll; default: the Release build in this repository).
//
// After every command it reads the page's own <audio> element, so a pass means the command really worked,
// not only that the extension said so. Same approach as tests/sites in the main repository.
import { spawn } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.join(HERE, "..", "..");
const EXTENSION = process.env.EXTENSION;
const WORK = fs.mkdtempSync(path.join(os.tmpdir(), "fmc-compat-"));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const fail = (m) => { console.error(m); process.exit(2); };

if (!EXTENSION || !fs.existsSync(path.join(EXTENSION, "manifest.json"))) fail("Set EXTENSION to the main repository's extension/ folder.");

const BROWSER = process.env.BROWSER_PATH || [
  ...fs.readdirSync("/opt/pw-browsers", { withFileTypes: true }).filter((d) => d.name.startsWith("chromium-"))
    .map((d) => `/opt/pw-browsers/${d.name}/chrome-linux64/chrome`),
  "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser",
].find((p) => fs.existsSync(p));
if (!BROWSER) fail("No Chromium found; set BROWSER_PATH.");
const HOST = process.env.BRIDGE_HOST || path.join(ROOT, "tests/BridgeHost/bin/Release/net10.0/BridgeHost.dll");
if (!fs.existsSync(HOST)) fail(`BridgeHost not built: dotnet build tests/BridgeHost -c Release (looked for ${HOST})`);

async function within(ms, condition) {
  const end = Date.now() + ms;
  do { const v = await condition(); if (v) return v; await sleep(200); } while (Date.now() < end);
  return null;
}

const freePort = () => new Promise((r) => { const s = net.createServer(); s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => r(p)); }); });

// ------------------------------------------------------------------ the Linux bridge
let state = { Tabs: [], ConnectedBrowsers: [] };
let hostReady;
const port = await freePort();
const host = spawn("dotnet", [HOST, String(port)], { stdio: ["pipe", "pipe", "inherit"] });
const listening = new Promise((r) => (hostReady = r));
readline.createInterface({ input: host.stdout }).on("line", (line) => {
  const msg = JSON.parse(line);
  if (msg.type === "listening") hostReady();
  if (msg.type === "state") state = msg.state;
  if (msg.type === "error") console.error("bridge host:", msg.message);
});
const send = (connectionId, payload) => host.stdin.write(JSON.stringify({ connectionId, payload }) + "\n");
await listening;

// ------------------------------------------------------------------ a local page with a 2-minute tone
function tone() {
  const rate = 8000, samples = rate * 120, wav = Buffer.alloc(44 + samples * 2);
  wav.write("RIFF", 0); wav.writeUInt32LE(36 + samples * 2, 4); wav.write("WAVEfmt ", 8);
  wav.writeUInt32LE(16, 16); wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(rate, 24);
  wav.writeUInt32LE(rate * 2, 28); wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write("data", 36); wav.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) wav.writeInt16LE(Math.round(800 * Math.sin((2 * Math.PI * 440 * i) / rate)), 44 + i * 2);
  return wav;
}
const WAV = tone();
const PAGE = `<!doctype html><title>Compat tone</title><audio id="a" src="/tone.wav" autoplay></audio>`;
const web = http.createServer((req, res) => {
  if (req.url === "/tone.wav") {
    // Range support: without it Chromium treats the media as unseekable.
    const m = /bytes=(\d+)-(\d*)/.exec(req.headers.range || "");
    if (!m) { res.writeHead(200, { "content-type": "audio/wav", "content-length": WAV.length, "accept-ranges": "bytes" }); return res.end(WAV); }
    const start = +m[1], end = m[2] ? Math.min(+m[2], WAV.length - 1) : WAV.length - 1;
    res.writeHead(206, { "content-type": "audio/wav", "content-length": end - start + 1, "accept-ranges": "bytes",
      "content-range": `bytes ${start}-${end}/${WAV.length}` });
    return res.end(WAV.subarray(start, end + 1));
  }
  res.writeHead(200, { "content-type": "text/html" }); res.end(PAGE);
});
const webPort = await new Promise((r) => web.listen(0, "127.0.0.1", () => r(web.address().port)));

// ------------------------------------------------------------------ the browser, with the real extension
const ext = path.join(WORK, "extension");
fs.cpSync(EXTENSION, ext, { recursive: true });
fs.rmSync(path.join(ext, "manifest.firefox.json"), { force: true });
const worker = path.join(ext, "background.js"), code = fs.readFileSync(worker, "utf8");
if (!code.includes("47321")) fail("background.js no longer contains the default port 47321: update this test.");
fs.writeFileSync(worker, code.replaceAll("47321", String(port)));
const version = JSON.parse(fs.readFileSync(path.join(ext, "manifest.json"), "utf8")).version;

const browser = spawn(BROWSER, ["--headless=new", `--user-data-dir=${path.join(WORK, "profile")}`, "--remote-debugging-pipe",
  "--enable-unsafe-extension-debugging", "--autoplay-policy=no-user-gesture-required", "--mute-audio", "--no-first-run",
  "--no-default-browser-check", "--disable-component-update", "--no-sandbox", "about:blank"], { stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"] });
let nextId = 1, buf = "";
const pending = new Map();
browser.stdio[4].setEncoding("utf8").on("data", (d) => {
  buf += d;
  for (let i; (i = buf.indexOf("\0")) >= 0; buf = buf.slice(i + 1)) {
    const msg = JSON.parse(buf.slice(0, i));
    if (msg.id) { pending.get(msg.id)?.(msg); pending.delete(msg.id); }
  }
});
const cdp = (method, params = {}, sessionId) => new Promise((resolve) => {
  const id = nextId++;
  pending.set(id, resolve);
  browser.stdio[3].write(JSON.stringify({ id, method, params, sessionId }) + "\0");
});

const results = [];
let exitCode = 0;
function check(name, ok, detail = "") {
  results.push(`${ok ? "PASS" : "FAIL"}  ${name}${detail ? `  (${detail})` : ""}`);
  if (!ok) exitCode = 1;
}

try {
  const loaded = await cdp("Extensions.loadUnpacked", { path: ext });
  if (loaded.error) throw new Error("extension not loaded: " + loaded.error.message);
  check(`extension ${version} connects to the Linux bridge`, !!(await within(30000, () => state.ConnectedBrowsers.length > 0)),
    state.ConnectedBrowsers.join(", "));

  const url = `http://127.0.0.1:${webPort}/`;
  const { result: { targetId } } = await cdp("Target.createTarget", { url });
  const { result: { sessionId } } = await cdp("Target.attachToTarget", { targetId, flatten: true });
  const audio = async () => (await cdp("Runtime.evaluate", { expression:
    "(() => { const a = document.getElementById('a'); return { paused: a.paused, time: a.currentTime, volume: a.volume, muted: a.muted }; })()",
    returnByValue: true }, sessionId)).result.result.value;

  const tab = await within(20000, () => state.Tabs.find((t) => t.Url.startsWith(url) && !t.Paused));
  check("the playing tab is listed", !!tab, tab ? `"${tab.Title}" in ${tab.Browser}` : "not listed within 20 s");
  if (!tab) throw new Error("no tab to control");
  const listed = () => state.Tabs.find((t) => t.TabId === tab.TabId);
  check("timeline reported", !!tab.Timeline && Math.round(tab.Timeline.Duration.split(":").reduce((a, b) => a * 60 + +b, 0)) === 120,
    tab.Timeline ? `duration ${tab.Timeline.Duration}` : "none");
  const command = (payload) => send(tab.ConnectionId, { tabId: tab.TabId, ...payload });

  command({ action: "pause" });
  check("pause", !!(await within(5000, async () => (await audio()).paused && listed()?.Paused)));

  command({ action: "play" });
  check("play", !!(await within(5000, async () => !(await audio()).paused && listed()?.Paused === false)));

  command({ action: "setVolume", volume: 0.3 });
  check("set volume to 30 %", !!(await within(5000, async () => Math.abs((await audio()).volume - 0.3) < 0.02)),
    `page volume ${(await audio()).volume}`);

  command({ action: "setMute", muted: true });
  check("mute", !!(await within(5000, async () => (await audio()).muted && listed()?.Muted)));
  command({ action: "setMute", muted: false });
  check("unmute", !!(await within(5000, async () => !(await audio()).muted)));

  command({ action: "seek", position: 61.5 });
  check("seek to 61.5 s", !!(await within(5000, async () => Math.abs((await audio()).time - 61.5) < 3)), `page at ${(await audio()).time.toFixed(1)} s`);

  command({ action: "togglePlay" });
  check("toggle play (pauses)", !!(await within(5000, async () => (await audio()).paused)));

  await cdp("Target.closeTarget", { targetId });
  check("a closed tab disappears", !!(await within(10000, () => !listed())));
} catch (e) {
  check("run", false, e.message);
} finally {
  console.log(`Extension ${version} ↔ Linux bridge, in ${path.basename(path.dirname(path.dirname(BROWSER))) || BROWSER}:`);
  results.forEach((r) => console.log("  " + r));
  const closed = new Promise((r) => browser.once("exit", r));
  browser.kill();
  await Promise.race([closed, sleep(5000)]);
  host.stdin.end();
  host.kill();
  web.close();
  try { fs.rmSync(WORK, { recursive: true, force: true, maxRetries: 5 }); } catch { /* a temp folder left behind is harmless */ }
  process.exit(exitCode);
}
