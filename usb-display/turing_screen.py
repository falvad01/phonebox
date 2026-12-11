"""Driver for Turing Smart Screen / TURZX 3.5" IPS USB displays (VID_1A86:PID_5722, Rev A)."""

from __future__ import annotations

import logging
import time
from typing import Optional

import numpy as np
from PIL import Image
import serial
import serial.tools.list_ports

LOG = logging.getLogger("usb_display.screen")

NATIVE_WIDTH = 320
NATIVE_HEIGHT = 480
TILE_SIZE = 16

CMD_RESET = 101
CMD_CLEAR = 102
CMD_TO_BLACK = 103
CMD_SCREEN_OFF = 108
CMD_SCREEN_ON = 109
CMD_SET_BRIGHTNESS = 110
CMD_DISPLAY_BITMAP = 197
CMD_HELLO = bytes([69, 69, 69, 69, 69, 69])

ORIENTATIONS = ("landscape", "landscape_flip", "portrait", "portrait_flip")


def find_turing_port() -> Optional[str]:
    """Return the COM / tty device path for a connected Turing 3.5\" USB screen."""
    for port in serial.tools.list_ports.comports():
        hwid = (port.hwid or "").upper()
        serial_num = (port.serial_number or "").upper()
        if ("1A86" in hwid and "5722" in hwid) or "USB35INCHIPSV2" in serial_num or "USB35INCHIPSV2" in hwid:
            return port.device
    return None


def _cmd_packet(cmd: int, x: int = 0, y: int = 0, ex: int = 0, ey: int = 0) -> bytes:
    buf = bytearray(6)
    buf[0] = (x >> 2) & 0xFF
    buf[1] = (((x & 3) << 6) + (y >> 4)) & 0xFF
    buf[2] = (((y & 15) << 4) + (ex >> 6)) & 0xFF
    buf[3] = (((ex & 63) << 2) + (ey >> 8)) & 0xFF
    buf[4] = ey & 0xFF
    buf[5] = cmd & 0xFF
    return bytes(buf)


def rgb_image_to_rgb565(image: Image.Image, orientation: str = "landscape") -> np.ndarray:
    """Resize/rotate an image to native 320x480 and return a (480, 320) little-endian uint16 RGB565 array."""
    if orientation == "landscape":
        target_size = (NATIVE_HEIGHT, NATIVE_WIDTH)
        img = image.convert("RGB").resize(target_size, Image.Resampling.BILINEAR)
        img = img.transpose(Image.Transpose.ROTATE_90)
    elif orientation == "landscape_flip":
        target_size = (NATIVE_HEIGHT, NATIVE_WIDTH)
        img = image.convert("RGB").resize(target_size, Image.Resampling.BILINEAR)
        img = img.transpose(Image.Transpose.ROTATE_270)
    elif orientation == "portrait_flip":
        target_size = (NATIVE_WIDTH, NATIVE_HEIGHT)
        img = image.convert("RGB").resize(target_size, Image.Resampling.BILINEAR)
        img = img.transpose(Image.Transpose.ROTATE_180)
    else:
        target_size = (NATIVE_WIDTH, NATIVE_HEIGHT)
        img = image.convert("RGB").resize(target_size, Image.Resampling.BILINEAR)

    arr = np.asarray(img, dtype=np.uint16)
    r = (arr[:, :, 0] >> 3) << 11
    g = (arr[:, :, 1] >> 2) << 5
    b = arr[:, :, 2] >> 3
    return (r | g | b).astype("<u2")


class TuringScreen:
    """Manages serial communication and differential tile updates for a 3.5\" Turing Smart Screen."""

    def __init__(self, port: Optional[str] = None, baudrate: int = 115200) -> None:
        self.requested_port = port
        self.baudrate = baudrate
        self._ser: Optional[serial.Serial] = None
        self._prev_frame: Optional[np.ndarray] = None
        self.port_name: Optional[str] = None

    @property
    def connected(self) -> bool:
        return self._ser is not None and self._ser.is_open

    def connect(self) -> str:
        port = self.requested_port or find_turing_port()
        if not port:
            raise RuntimeError("No Turing Smart Screen (VID_1A86:PID_5722) found.")

        self.close()
        ser = serial.Serial(port, self.baudrate, timeout=1, write_timeout=2, rtscts=True)
        ser.write(CMD_HELLO)
        ser.flush()
        time.sleep(0.15)
        resp = ser.read(16)
        LOG.info("Connected to %s (HELLO response: %s)", port, resp.hex() if resp else "none")
        self._ser = ser
        self.port_name = port
        self._prev_frame = None
        self.screen_on()
        return port

    def close(self) -> None:
        if self._ser is not None:
            try:
                self._ser.close()
            except Exception:
                pass
            self._ser = None
        self._prev_frame = None

    def invalidate_cache(self) -> None:
        self._prev_frame = None

    def screen_on(self) -> None:
        if self._ser:
            self._ser.write(_cmd_packet(CMD_SCREEN_ON))
            self._ser.flush()

    def screen_off(self) -> None:
        if self._ser:
            self._ser.write(_cmd_packet(CMD_SCREEN_OFF))
            self._ser.flush()

    def clear(self) -> None:
        if self._ser:
            self._ser.write(_cmd_packet(CMD_TO_BLACK))
            self._ser.flush()
            self._prev_frame = None

    def set_brightness(self, percent: int) -> None:
        if not self._ser:
            return
        clamped = max(0, min(100, int(percent)))
        # Rev A hardware: 0 = brightest, 255 = darkest
        hw_level = int(round(255 - (clamped / 100.0) * 255))
        self._ser.write(_cmd_packet(CMD_SET_BRIGHTNESS, x=hw_level))
        self._ser.flush()

    def _send_rect(self, x: int, y: int, w: int, h: int, region: np.ndarray) -> None:
        assert self._ser is not None
        self._ser.write(_cmd_packet(CMD_DISPLAY_BITMAP, x, y, x + w - 1, y + h - 1))
        payload = np.ascontiguousarray(region).tobytes()
        chunk_size = NATIVE_WIDTH * 8
        for offset in range(0, len(payload), chunk_size):
            self._ser.write(payload[offset : offset + chunk_size])

    def display_image(self, image: Image.Image, orientation: str = "landscape", force_full: bool = False) -> int:
        """Push an image to the screen using 16x16 differential tile updates. Returns bytes written."""
        if not self._ser:
            raise RuntimeError("Serial port is not open")

        frame = rgb_image_to_rgb565(image, orientation=orientation)

        try:
            if force_full or self._prev_frame is None:
                self._send_rect(0, 0, NATIVE_WIDTH, NATIVE_HEIGHT, frame)
                self._ser.flush()
                self._prev_frame = frame
                return frame.nbytes

            rows_tiles = NATIVE_HEIGHT // TILE_SIZE  # 30
            cols_tiles = NATIVE_WIDTH // TILE_SIZE   # 20
            diff = frame != self._prev_frame
            dirty = diff.reshape(rows_tiles, TILE_SIZE, cols_tiles, TILE_SIZE).any(axis=(1, 3))
            dirty_count = int(dirty.sum())

            if dirty_count == 0:
                return 0

            if dirty_count > (rows_tiles * cols_tiles * 0.65):
                self._send_rect(0, 0, NATIVE_WIDTH, NATIVE_HEIGHT, frame)
                self._ser.flush()
                self._prev_frame = frame
                return frame.nbytes

            bytes_sent = 0
            for ty in range(rows_tiles):
                row = dirty[ty]
                if not row.any():
                    continue
                tx = 0
                while tx < cols_tiles:
                    if not row[tx]:
                        tx += 1
                        continue
                    start_tx = tx
                    while tx < cols_tiles and row[tx]:
                        tx += 1
                    x = start_tx * TILE_SIZE
                    y = ty * TILE_SIZE
                    w = (tx - start_tx) * TILE_SIZE
                    h = TILE_SIZE
                    self._send_rect(x, y, w, h, frame[y : y + h, x : x + w])
                    bytes_sent += w * h * 2

            self._ser.flush()
            self._prev_frame = frame
            return bytes_sent
        except (serial.SerialException, OSError):
            self.close()
            raise
