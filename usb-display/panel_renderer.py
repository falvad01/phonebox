"""Headless Microsoft Edge CDP renderer for the PhoneBox web panel."""

from __future__ import annotations

import base64
import hashlib
import io
import json
import logging
import os
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request
from typing import Optional

from PIL import Image

LOG = logging.getLogger("usb_display.panel")

EDGE_CANDIDATES = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Google\Chrome\Application\chrome.exe",
    r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
]


def find_browser_executable() -> Optional[str]:
    for path in EDGE_CANDIDATES:
        if os.path.isfile(path):
            return path
    for name in ("msedge", "google-chrome", "chromium", "chromium-browser"):
        found = shutil.which(name)
        if found:
            return found
    return None


def _find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


class _SimpleWebSocket:
    """Minimal RFC 6455 WebSocket client over localhost TCP for CDP."""

    def __init__(self, ws_url: str, timeout: float = 10.0) -> None:
        parsed = urllib.parse.urlparse(ws_url)
        host = parsed.hostname or "127.0.0.1"
        port = parsed.port or 80
        path = parsed.path or "/"
        if parsed.query:
            path = f"{path}?{parsed.query}"

        self.sock = socket.create_connection((host, port), timeout=timeout)
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            f"GET {path} HTTP/1.1\r\n"
            f"Host: {host}:{port}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Version: 13\r\n\r\n"
        )
        self.sock.sendall(req.encode("ascii"))

        buf = b""
        while b"\r\n\r\n" not in buf:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("WebSocket handshake failed")
            buf += chunk

        header_end = buf.index(b"\r\n\r\n") + 4
        headers = buf[:header_end].decode("latin1")
        if "101 " not in headers.splitlines()[0]:
            raise ConnectionError(f"WebSocket upgrade rejected: {headers.splitlines()[0]}")
        self._leftover = buf[header_end:]

    def _recv_exact(self, n: int) -> bytes:
        chunks = []
        remaining = n
        if self._leftover:
            take = min(len(self._leftover), remaining)
            chunks.append(self._leftover[:take])
            self._leftover = self._leftover[take:]
            remaining -= take
        while remaining > 0:
            chunk = self.sock.recv(remaining)
            if not chunk:
                raise ConnectionError("WebSocket closed")
            chunks.append(chunk)
            remaining -= len(chunk)
        return b"".join(chunks)

    def send_text(self, text: str) -> None:
        data = text.encode("utf-8")
        mask = os.urandom(4)
        header = bytearray([0x81])
        length = len(data)
        if length < 126:
            header.append(0x80 | length)
        elif length < 65536:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", length))
        header.extend(mask)
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(data))
        self.sock.sendall(bytes(header) + masked)

    def recv_text(self) -> str:
        fragments = []
        while True:
            b1, b2 = self._recv_exact(2)
            fin = (b1 & 0x80) != 0
            opcode = b1 & 0x0F
            masked = (b2 & 0x80) != 0
            length = b2 & 0x7F
            if length == 126:
                (length,) = struct.unpack("!H", self._recv_exact(2))
            elif length == 127:
                (length,) = struct.unpack("!Q", self._recv_exact(8))
            mask = self._recv_exact(4) if masked else None
            payload = self._recv_exact(length)
            if mask:
                payload = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))

            if opcode == 0x8:  # close
                raise ConnectionError("WebSocket closed by peer")
            if opcode == 0x9:  # ping
                continue
            if opcode in (0x1, 0x2, 0x0):
                fragments.append(payload)
                if fin:
                    return b"".join(fragments).decode("utf-8")

    def close(self) -> None:
        try:
            self.sock.close()
        except Exception:
            pass


class PanelRenderer:
    """Renders PhoneBox's /panel/ web UI in headless Edge/Chrome and captures PIL images."""

    def __init__(self, url: str, width: int = 480, height: int = 320) -> None:
        self.url = url
        self.width = width
        self.height = height
        self._proc: Optional[subprocess.Popen] = None
        self._user_data_dir: Optional[str] = None
        self._ws: Optional[_SimpleWebSocket] = None
        self._msg_id = 0

    def start(self) -> None:
        exe = find_browser_executable()
        if not exe:
            raise RuntimeError("Microsoft Edge or Chrome was not found.")

        port = _find_free_port()
        self._user_data_dir = tempfile.mkdtemp(prefix="phonebox_usb_edge_")
        args = [
            exe,
            "--headless=new",
            "--disable-gpu",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding",
            "--disable-backgrounding-occluded-windows",
            "--disable-features=CalculateNativeWinOcclusion",
            f"--remote-debugging-port={port}",
            f"--user-data-dir={self._user_data_dir}",
            f"--window-size={self.width},{self.height}",
            self.url,
        ]
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        self._proc = subprocess.Popen(
            args,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=creationflags,
        )

        ws_url = None
        deadline = time.monotonic() + 12.0
        while time.monotonic() < deadline:
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/list", timeout=1.0) as resp:
                    pages = json.loads(resp.read().decode("utf-8"))
                for page in pages:
                    if page.get("type") == "page" and page.get("webSocketDebuggerUrl"):
                        ws_url = page["webSocketDebuggerUrl"]
                        break
                if ws_url:
                    break
            except Exception:
                time.sleep(0.2)

        if not ws_url:
            self.stop()
            raise RuntimeError("Timed out waiting for headless Edge DevTools endpoint.")

        self._ws = _SimpleWebSocket(ws_url, timeout=10.0)
        self._cdp("Page.enable")
        try:
            self._cdp("Emulation.setFocusEmulationEnabled", {"enabled": True})
        except Exception:
            pass
        vis_script = (
            "try {"
            " Object.defineProperty(document, 'hidden', { get: () => false, configurable: true });"
            " Object.defineProperty(document, 'visibilityState', { get: () => 'visible', configurable: true });"
            " document.dispatchEvent(new Event('visibilitychange'));"
            "} catch (_) {}"
        )
        try:
            self._cdp("Page.addScriptToEvaluateOnNewDocument", {"source": vis_script})
            self._cdp("Runtime.evaluate", {"expression": vis_script})
        except Exception:
            pass
        self.set_viewport(self.width, self.height)
        LOG.info("Headless Edge rendering %s at %dx%d", self.url, self.width, self.height)

    def _cdp(self, method: str, params: Optional[dict] = None) -> dict:
        if not self._ws:
            raise RuntimeError("PanelRenderer is not started")
        self._msg_id += 1
        req_id = self._msg_id
        self._ws.send_text(json.dumps({"id": req_id, "method": method, "params": params or {}}))
        while True:
            msg = json.loads(self._ws.recv_text())
            if msg.get("id") == req_id:
                if "error" in msg:
                    raise RuntimeError(f"CDP {method} failed: {msg['error']}")
                return msg.get("result", {})

    def set_viewport(self, width: int, height: int) -> None:
        self.width = width
        self.height = height
        if self._ws:
            self._cdp(
                "Emulation.setDeviceMetricsOverride",
                {
                    "width": width,
                    "height": height,
                    "deviceScaleFactor": 1,
                    "mobile": True,
                },
            )

    def navigate(self, url: str) -> None:
        self.url = url
        if self._ws:
            self._cdp("Page.navigate", {"url": url})

    def capture(self) -> Image.Image:
        res = self._cdp("Page.captureScreenshot", {"format": "png", "fromSurface": True})
        raw = base64.b64decode(res["data"])
        return Image.open(io.BytesIO(raw)).convert("RGB")

    def stop(self) -> None:
        if self._ws:
            self._ws.close()
            self._ws = None
        if self._proc:
            try:
                self._proc.terminate()
                self._proc.wait(timeout=3)
            except Exception:
                try:
                    self._proc.kill()
                except Exception:
                    pass
            self._proc = None
        if self._user_data_dir:
            shutil.rmtree(self._user_data_dir, ignore_errors=True)
            self._user_data_dir = None
