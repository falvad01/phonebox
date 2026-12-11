"""Windows / desktop monitor capture using mss for mirroring onto the USB screen."""

from __future__ import annotations

from typing import List, Tuple

import mss
from PIL import Image, ImageGrab, ImageOps


def list_monitors() -> List[dict]:
    """Return available monitors (index 1..N, where 0 is the combined virtual desktop)."""
    with mss.MSS() as sct:
        out = []
        for idx, mon in enumerate(sct.monitors):
            out.append(
                {
                    "index": idx,
                    "left": mon["left"],
                    "top": mon["top"],
                    "width": mon["width"],
                    "height": mon["height"],
                    "is_primary": bool(mon.get("is_primary", False)),
                    "name": mon.get("name") or ("All Monitors" if idx == 0 else f"Monitor {idx}"),
                }
            )
        return out


class MonitorCapture:
    """Captures a monitor and scales it to the target screen dimensions."""

    def __init__(self) -> None:
        self._sct = mss.MSS()

    def close(self) -> None:
        try:
            self._sct.close()
        except Exception:
            pass

    def capture(
        self,
        monitor_index: int,
        target_size: Tuple[int, int],
        scale_mode: str = "fit",
    ) -> Image.Image:
        monitors = self._sct.monitors
        if monitor_index < 0 or monitor_index >= len(monitors):
            monitor_index = 1 if len(monitors) > 1 else 0

        mon = monitors[monitor_index]
        try:
            raw = self._sct.grab(mon)
            img = Image.frombytes("RGB", raw.size, raw.bgra, "raw", "BGRX")
        except Exception:
            bbox = (mon["left"], mon["top"], mon["left"] + mon["width"], mon["top"] + mon["height"])
            img = ImageGrab.grab(bbox=bbox, all_screens=True).convert("RGB")

        if scale_mode == "stretch":
            return img.resize(target_size, Image.Resampling.BILINEAR)
        if scale_mode == "cover":
            return ImageOps.fit(img, target_size, method=Image.Resampling.BILINEAR)
        # default: fit (letterboxed on black)
        return ImageOps.pad(img, target_size, method=Image.Resampling.BILINEAR, color=(0, 0, 0))
