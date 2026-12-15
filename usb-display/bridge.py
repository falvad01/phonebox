"""PhoneBox USB Display Bridge for Turing Smart Screen / TURZX 3.5" (VID_1A86:PID_5722)."""

from __future__ import annotations

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import logging
import os
import signal
import sys
import threading
import time
from typing import Any, Dict, Optional

from monitor_capture import MonitorCapture, list_monitors
from panel_renderer import PanelRenderer
from turing_screen import NATIVE_HEIGHT, NATIVE_WIDTH, ORIENTATIONS, TuringScreen, find_turing_port

LOG = logging.getLogger("usb_display")

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_CONFIG_PATH = os.path.join(HERE, "config.json")

DEFAULT_CONFIG: Dict[str, Any] = {
    "mode": "panel",  # "panel" or "monitor"
    "port": "",
    "orientation": "landscape",
    "brightness": 85,
    "fps": 4,
    "agent_url": "http://127.0.0.1:8765",
    "device_id": "usbscreen",
    "monitor_index": 1,
    "scale_mode": "fit",
    "screen_enabled": True,
    "control_port": 8766,
}


def target_dimensions(orientation: str) -> tuple[int, int]:
    if orientation in ("landscape", "landscape_flip"):
        return (NATIVE_HEIGHT, NATIVE_WIDTH)  # 480x320
    return (NATIVE_WIDTH, NATIVE_HEIGHT)  # 320x480


class UsbDisplayBridge:
    def __init__(self, config_path: str = DEFAULT_CONFIG_PATH) -> None:
        self.config_path = config_path
        self.lock = threading.RLock()
        self.config: Dict[str, Any] = dict(DEFAULT_CONFIG)
        self._load_config()

        self.screen = TuringScreen(port=self.config.get("port") or None)
        self._panel: Optional[PanelRenderer] = None
        self._monitor: Optional[MonitorCapture] = None
        self._stop_event = threading.Event()
        self._force_full = True
        self._needs_renderer_reset = True

        self.status: Dict[str, Any] = {
            "connected": False,
            "port": None,
            "last_error": None,
            "last_bytes": 0,
            "fps_actual": 0.0,
            "frames_sent": 0,
        }

    def _load_config(self) -> None:
        if os.path.isfile(self.config_path):
            try:
                with open(self.config_path, "r", encoding="utf-8") as fh:
                    loaded = json.load(fh)
                if isinstance(loaded, dict):
                    self.config.update(loaded)
            except Exception as exc:
                LOG.warning("Failed to load %s: %s", self.config_path, exc)

    def save_config(self) -> None:
        with self.lock:
            with open(self.config_path, "w", encoding="utf-8") as fh:
                json.dump(self.config, fh, indent=2)

    def update_config(self, patch: Dict[str, Any]) -> Dict[str, Any]:
        with self.lock:
            prev_mode = self.config["mode"]
            prev_orient = self.config["orientation"]
            prev_url = self._panel_url()
            prev_bright = self.config["brightness"]
            prev_enabled = self.config["screen_enabled"]
            prev_port = self.config["port"]

            for key in DEFAULT_CONFIG:
                if key in patch:
                    self.config[key] = patch[key]

            if self.config["orientation"] not in ORIENTATIONS:
                self.config["orientation"] = "landscape"
            self.config["brightness"] = max(0, min(100, int(self.config["brightness"])))
            self.config["fps"] = max(1, min(15, int(self.config["fps"])))
            self.config["monitor_index"] = max(0, int(self.config["monitor_index"]))
            if self.config["mode"] not in ("panel", "monitor"):
                self.config["mode"] = "panel"

            if self.config["port"] != prev_port:
                self.screen.requested_port = self.config["port"] or None
                self.screen.close()

            if self.screen.connected:
                if self.config["brightness"] != prev_bright:
                    self.screen.set_brightness(self.config["brightness"])
                if self.config["screen_enabled"] != prev_enabled:
                    if self.config["screen_enabled"]:
                        self.screen.screen_on()
                        self._force_full = True
                    else:
                        self.screen.screen_off()

            if (
                self.config["mode"] != prev_mode
                or self.config["orientation"] != prev_orient
                or self._panel_url() != prev_url
            ):
                self._needs_renderer_reset = True
                self._force_full = True

            self.save_config()
            return dict(self.config)

    def _panel_url(self) -> str:
        base = str(self.config["agent_url"]).rstrip("/")
        dev = str(self.config.get("device_id") or "usbscreen").strip()
        if dev:
            return f"{base}/panel/?device={dev}"
        return f"{base}/panel/"

    def force_redraw(self) -> None:
        with self.lock:
            self._force_full = True
            self.screen.invalidate_cache()

    def _stop_renderers(self) -> None:
        if self._panel is not None:
            self._panel.stop()
            self._panel = None
        if self._monitor is not None:
            self._monitor.close()
            self._monitor = None

    def _ensure_renderer(self) -> None:
        with self.lock:
            mode = self.config["mode"]
            orient = self.config["orientation"]
            w, h = target_dimensions(orient)
            url = self._panel_url()

            if self._needs_renderer_reset:
                self._stop_renderers()
                self._needs_renderer_reset = False

            if mode == "panel":
                if self._panel is None:
                    renderer = PanelRenderer(url=url, width=w, height=h)
                    renderer.start()
                    self._panel = renderer
            else:
                if self._monitor is None:
                    self._monitor = MonitorCapture()

    def run_loop(self) -> None:
        LOG.info("Starting PhoneBox USB Display Bridge...")
        frame_times: list[float] = []

        while not self._stop_event.is_set():
            t0 = time.monotonic()
            with self.lock:
                enabled = bool(self.config["screen_enabled"])
                mode = self.config["mode"]
                orient = self.config["orientation"]
                fps = int(self.config["fps"])
                mon_idx = int(self.config["monitor_index"])
                scale_mode = str(self.config["scale_mode"])
                brightness = int(self.config["brightness"])
                force_full = self._force_full
                self._force_full = False

            if not enabled:
                time.sleep(0.25)
                continue

            try:
                if not self.screen.connected:
                    port = self.screen.connect()
                    self.screen.set_brightness(brightness)
                    self.status["connected"] = True
                    self.status["port"] = port
                    self.status["last_error"] = None
                    force_full = True

                self._ensure_renderer()
                w, h = target_dimensions(orient)

                if mode == "panel":
                    assert self._panel is not None
                    img = self._panel.capture()
                else:
                    assert self._monitor is not None
                    img = self._monitor.capture(mon_idx, (w, h), scale_mode=scale_mode)

                sent = self.screen.display_image(img, orientation=orient, force_full=force_full)
                now = time.monotonic()
                frame_times.append(now)
                frame_times = [t for t in frame_times if now - t <= 2.0]
                self.status["last_bytes"] = sent
                self.status["frames_sent"] += 1
                self.status["fps_actual"] = round(len(frame_times) / 2.0, 1)
                self.status["last_error"] = None

            except Exception as exc:
                LOG.warning("Bridge loop error: %s", exc)
                self.status["last_error"] = str(exc)
                err_name = type(exc).__name__
                err_msg = str(exc)
                is_serial_err = "Serial" in err_name or "WriteFile" in err_msg or "ClearCommError" in err_msg
                if is_serial_err:
                    self.screen.close()
                    self.status["connected"] = False
                    self._force_full = True
                else:
                    self._needs_renderer_reset = True
                time.sleep(1.0)
                continue

            elapsed = time.monotonic() - t0
            interval = 1.0 / max(1, fps)
            if elapsed < interval:
                time.sleep(interval - elapsed)

        self._stop_renderers()
        self.screen.close()
        LOG.info("USB Display Bridge stopped.")

    def stop(self) -> None:
        self._stop_event.set()


CONTROL_HTML = """<!doctype html>
<html lang="es">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>PhoneBox USB Display</title>
<style>
  :root { color-scheme: dark; --bg:#0d1117; --card:#161b22; --border:#30363d; --text:#e6edf3; --muted:#8b949e; --accent:#2f81f7; --ok:#3fb950; --err:#f85149; }
  * { box-sizing: border-box; }
  body { margin:0; font-family: system-ui, -apple-system, sans-serif; background:var(--bg); color:var(--text); padding:24px; }
  .wrap { max-width:680px; margin:0 auto; display:grid; gap:16px; }
  .card { background:var(--card); border:1px solid var(--border); border-radius:12px; padding:18px; }
  h1 { margin:0 0 6px; font-size:20px; }
  .sub { color:var(--muted); font-size:13px; margin:0; }
  .status { display:flex; flex-wrap:wrap; gap:12px; align-items:center; font-size:13px; }
  .pill { padding:4px 10px; border-radius:999px; background:#21262d; border:1px solid var(--border); }
  .pill.ok { border-color:var(--ok); color:var(--ok); }
  .pill.err { border-color:var(--err); color:var(--err); }
  .grid { display:grid; grid-template-columns:1fr 1fr; gap:12px; }
  label { display:grid; gap:6px; font-size:13px; color:var(--muted); }
  select, input[type=text], input[type=number] {
    background:#0d1117; color:var(--text); border:1px solid var(--border); border-radius:8px; padding:8px 10px; font-size:14px;
  }
  input[type=range] { width:100%; }
  .row { display:flex; gap:10px; flex-wrap:wrap; margin-top:14px; }
  button, a.btn {
    cursor:pointer; border:1px solid var(--border); background:#21262d; color:var(--text);
    padding:9px 14px; border-radius:8px; font-size:13px; font-weight:600; text-decoration:none; display:inline-flex; align-items:center; gap:6px;
  }
  button.primary { background:var(--accent); border-color:var(--accent); color:#fff; }
  button:hover, a.btn:hover { filter:brightness(1.1); }
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <h1>PhoneBox USB Display</h1>
    <p class="sub">Adaptador para pantalla USB Turing / TURZX 3.5" (VID_1A86:PID_5722)</p>
    <div class="status" style="margin-top:12px">
      <span id="stConn" class="pill">Conectando...</span>
      <span id="stPort" class="pill">Puerto: -</span>
      <span id="stFps" class="pill">FPS: 0</span>
      <span id="stBytes" class="pill">Último envío: 0 B</span>
    </div>
    <p id="stErr" class="sub" style="color:var(--err);margin-top:8px" hidden></p>
  </div>

  <div class="card">
    <div class="grid">
      <label>Modo de pantalla
        <select id="mode">
          <option value="panel">Panel PhoneBox (Widgets y Stats)</option>
          <option value="monitor">Pantalla Extra (Espejo de Monitor PC)</option>
        </select>
      </label>

      <label>Orientación
        <select id="orientation">
          <option value="landscape">Horizontal (480×320)</option>
          <option value="landscape_flip">Horizontal invertida (480×320)</option>
          <option value="portrait">Vertical (320×480)</option>
          <option value="portrait_flip">Vertical invertida (320×480)</option>
        </select>
      </label>

      <label>Monitor a capturar (Modo Pantalla Extra)
        <select id="monitor_index"></select>
      </label>

      <label>Ajuste de imagen (Modo Pantalla Extra)
        <select id="scale_mode">
          <option value="fit">Encajar (sin recortar)</option>
          <option value="cover">Rellenar (recortar bordes)</option>
          <option value="stretch">Estirar</option>
        </select>
      </label>

      <label>Brillo (<span id="brightVal">85</span>%)
        <input id="brightness" type="range" min="0" max="100" value="85">
      </label>

      <label>FPS objetivo (1 - 15)
        <input id="fps" type="number" min="1" max="15" value="4">
      </label>

      <label>ID de dispositivo PhoneBox
        <input id="device_id" type="text" value="usbscreen">
      </label>

      <label>Puerto COM (vacío = auto)
        <input id="port" type="text" placeholder="Auto (COM9)">
      </label>
    </div>

    <div class="row">
      <button class="primary" onclick="save()">Guardar y aplicar</button>
      <button onclick="post('/api/redraw')">Forzar redibujado</button>
      <button id="toggleBtn" onclick="toggleScreen()">Apagar pantalla</button>
      <a class="btn" id="editorLink" href="http://127.0.0.1:8765" target="_blank">Abrir Editor PhoneBox</a>
    </div>
  </div>
</div>

<script>
let currentCfg = {};
async function refresh() {
  const res = await fetch('/api/status');
  const data = await res.json();
  currentCfg = data.config;
  const st = data.status;

  const conn = document.getElementById('stConn');
  conn.textContent = st.connected ? 'Pantalla conectada' : 'Desconectada';
  conn.className = 'pill ' + (st.connected ? 'ok' : 'err');
  document.getElementById('stPort').textContent = 'Puerto: ' + (st.port || '-');
  document.getElementById('stFps').textContent = 'FPS: ' + st.fps_actual;
  document.getElementById('stBytes').textContent = 'Último envío: ' + st.last_bytes + ' B';

  const errEl = document.getElementById('stErr');
  if (st.last_error) { errEl.hidden = false; errEl.textContent = st.last_error; }
  else { errEl.hidden = true; }

  const monSel = document.getElementById('monitor_index');
  if (monSel.options.length !== data.monitors.length) {
    monSel.innerHTML = '';
    for (const m of data.monitors) {
      const opt = document.createElement('option');
      opt.value = m.index;
      opt.textContent = `${m.index}: ${m.name} (${m.width}×${m.height})`;
      monSel.appendChild(opt);
    }
  }

  for (const k of ['mode','orientation','monitor_index','scale_mode','brightness','fps','device_id','port']) {
    const el = document.getElementById(k);
    if (document.activeElement !== el) el.value = currentCfg[k];
  }
  document.getElementById('brightVal').textContent = document.getElementById('brightness').value;
  document.getElementById('toggleBtn').textContent = currentCfg.screen_enabled ? 'Apagar pantalla' : 'Encender pantalla';
  document.getElementById('editorLink').href = currentCfg.agent_url || 'http://127.0.0.1:8765';
}

document.getElementById('brightness').addEventListener('input', (e) => {
  document.getElementById('brightVal').textContent = e.target.value;
});

async function save() {
  const payload = {
    mode: document.getElementById('mode').value,
    orientation: document.getElementById('orientation').value,
    monitor_index: Number(document.getElementById('monitor_index').value),
    scale_mode: document.getElementById('scale_mode').value,
    brightness: Number(document.getElementById('brightness').value),
    fps: Number(document.getElementById('fps').value),
    device_id: document.getElementById('device_id').value.trim() || 'usbscreen',
    port: document.getElementById('port').value.trim(),
  };
  await fetch('/api/config', { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(payload) });
  await refresh();
}

async function toggleScreen() {
  await fetch('/api/config', {
    method:'POST',
    headers:{'Content-Type':'application/json'},
    body:JSON.stringify({ screen_enabled: !currentCfg.screen_enabled })
  });
  await refresh();
}

async function post(url) {
  await fetch(url, { method:'POST' });
  await refresh();
}

refresh();
setInterval(refresh, 2000);
</script>
</body>
</html>
"""


def make_handler(bridge: UsbDisplayBridge):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: Any) -> None:
            return

        def _send_json(self, code: int, payload: Any) -> None:
            body = json.dumps(payload).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self) -> None:
            if self.path == "/" or self.path.startswith("/?"):
                body = CONTROL_HTML.encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return

            if self.path == "/api/status":
                with bridge.lock:
                    cfg = dict(bridge.config)
                    st = dict(bridge.status)
                self._send_json(200, {"config": cfg, "status": st, "monitors": list_monitors()})
                return

            self._send_json(404, {"error": "not found"})

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length") or 0)
            raw = self.rfile.read(length) if length > 0 else b"{}"
            if self.path == "/api/config":
                patch = json.loads(raw.decode("utf-8") or "{}")
                cfg = bridge.update_config(patch)
                self._send_json(200, {"config": cfg})
                return
            if self.path == "/api/redraw":
                bridge.force_redraw()
                self._send_json(200, {"ok": True})
                return
            self._send_json(404, {"error": "not found"})

    return Handler


def main() -> None:
    parser = argparse.ArgumentParser(description="PhoneBox USB Display Bridge")
    parser.add_argument("--mode", choices=["panel", "monitor"], help="Display mode")
    parser.add_argument("--port", help="Serial COM port (auto-detected if omitted)")
    parser.add_argument("--orientation", choices=ORIENTATIONS, help="Screen orientation")
    parser.add_argument("--brightness", type=int, help="Brightness 0-100")
    parser.add_argument("--fps", type=int, help="Target FPS 1-15")
    parser.add_argument("--monitor", type=int, help="Monitor index for monitor mode")
    parser.add_argument("--device", help="PhoneBox device id (default: usbscreen)")
    parser.add_argument("--probe", action="store_true", help="Detect screen port and exit")
    args = parser.parse_args()

    log_path = os.path.join(HERE, "bridge.log")
    logging.basicConfig(
        level=logging.INFO,
        format="[%(asctime)s] %(levelname)s %(name)s: %(message)s",
        handlers=[logging.StreamHandler(), logging.FileHandler(log_path, encoding="utf-8")],
    )

    if args.probe:
        port = find_turing_port()
        print(port or "NOT_FOUND")
        sys.exit(0 if port else 1)

    bridge = UsbDisplayBridge()
    patch: Dict[str, Any] = {}
    if args.mode:
        patch["mode"] = args.mode
    if args.port:
        patch["port"] = args.port
    if args.orientation:
        patch["orientation"] = args.orientation
    if args.brightness is not None:
        patch["brightness"] = args.brightness
    if args.fps is not None:
        patch["fps"] = args.fps
    if args.monitor is not None:
        patch["monitor_index"] = args.monitor
    if args.device:
        patch["device_id"] = args.device
    if patch:
        bridge.update_config(patch)

    control_port = int(bridge.config.get("control_port") or 8766)
    httpd = ThreadingHTTPServer(("127.0.0.1", control_port), make_handler(bridge))
    http_thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    http_thread.start()
    LOG.info("Control UI available at http://127.0.0.1:%d", control_port)

    def _shutdown(_signum, _frame):
        bridge.stop()

    signal.signal(signal.SIGINT, _shutdown)
    signal.signal(signal.SIGTERM, _shutdown)

    try:
        bridge.run_loop()
    finally:
        httpd.shutdown()
        httpd.server_close()


if __name__ == "__main__":
    main()
