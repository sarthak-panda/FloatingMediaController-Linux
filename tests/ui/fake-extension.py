#!/usr/bin/env python3
"""A scripted stand-in for the browser extension, for UI demos and tests: connects to the widget's bridge
(ws://127.0.0.1:PORT) with an extension origin, says hello, sends a snapshot of tabs read from a JSON file, and
prints every command the widget sends back as one JSON line ({"action":"togglePlay","tabId":1}).

    fake-extension.py TABS.json [--port 47321] [--browser Firefox]

TABS.json is a list of tab objects in the extension's format (tabId, title, url, favIconUrl, paused, volume,
muted, duration, position, canPrevious, canNext, artwork, kind). "artworkFile" and "favIconFile" are read and
sent as data: URLs. Commands change the tabs as the real extension would (togglePlay, setVolume, setMute,
pause), so the widget shows the result. The real extension is covered by tests/extension-compat.
"""
import argparse
import base64
import json
import os
import socket
import struct
import sys
import time


def data_url(path):
    with open(path, "rb") as f:
        return "data:image/png;base64," + base64.b64encode(f.read()).decode()


def send(sock, text):
    payload = text.encode()
    header = bytearray([0x81])
    mask = os.urandom(4)
    n = len(payload)
    if n < 126:
        header.append(0x80 | n)
    elif n < 65536:
        header.append(0x80 | 126)
        header += struct.pack(">H", n)
    else:
        header.append(0x80 | 127)
        header += struct.pack(">Q", n)
    sock.sendall(bytes(header) + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(payload)))


def recv_exact(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            raise ConnectionError("closed")
        data += chunk
    return data


def recv(sock):
    b1, b2 = recv_exact(sock, 2)
    n = b2 & 0x7F
    if n == 126:
        n = struct.unpack(">H", recv_exact(sock, 2))[0]
    elif n == 127:
        n = struct.unpack(">Q", recv_exact(sock, 8))[0]
    payload = recv_exact(sock, n)
    return b1 & 0x0F, payload


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("tabs")
    ap.add_argument("--port", type=int, default=47321)
    ap.add_argument("--browser", default="Firefox")
    args = ap.parse_args()

    with open(args.tabs) as f:
        tabs = json.load(f)
    base = os.path.dirname(os.path.abspath(args.tabs))
    for tab in tabs:
        for key, target in (("artworkFile", "artwork"), ("favIconFile", "favIconUrl")):
            if key in tab:
                tab[target] = data_url(os.path.join(base, tab.pop(key)))

    for _ in range(100):
        try:
            sock = socket.create_connection(("127.0.0.1", args.port), timeout=1)
            break
        except OSError:
            time.sleep(0.2)
    else:
        sys.exit("bridge not reachable")

    key = base64.b64encode(os.urandom(16)).decode()
    sock.sendall((f"GET / HTTP/1.1\r\nHost: 127.0.0.1:{args.port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                  f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n"
                  f"Origin: moz-extension://fmc-fake-extension\r\n\r\n").encode())
    response = b""
    while b"\r\n\r\n" not in response:
        response += sock.recv(1024)
    if b" 101 " not in response.split(b"\r\n")[0]:
        sys.exit("handshake refused: " + response.split(b"\r\n")[0].decode())
    sock.settimeout(None)

    def snapshot():
        send(sock, json.dumps({"type": "snapshot", "tabs": tabs}))

    send(sock, json.dumps({"type": "hello", "browser": args.browser, "version": "1.6.0"}))
    snapshot()
    print(json.dumps({"ready": True}), flush=True)

    while True:
        op, payload = recv(sock)
        if op == 8:
            break
        if op != 1:
            continue
        command = json.loads(payload)
        print(json.dumps(command), flush=True)
        tab = next((t for t in tabs if t.get("tabId") == command.get("tabId")), None)
        action = command.get("action")
        if tab is not None:
            if action == "togglePlay":
                tab["paused"] = not tab.get("paused", True)
            elif action == "pause":
                tab["paused"] = True
            elif action == "setVolume":
                tab["volume"] = command.get("volume", 1)
            elif action == "setMute":
                tab["muted"] = command.get("muted", False)
            elif action == "seek":
                tab["position"] = command.get("position", 0)
            send(sock, json.dumps({"type": "tab", "tab": tab}))
        elif action in ("requestSnapshot", "refresh"):
            snapshot()


if __name__ == "__main__":
    main()
