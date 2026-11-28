"""Offline-only DM30 Custom Ring v1 packet codec. No transport or device I/O.

This protocol targets the hash-locked experimental MCU 1.2.9 patch only. A
capability request is a no-op on the inspected stock 1.2.9 opcode-0 stub; this
does not establish its behavior on the connected 1.0.6 firmware.
"""
from __future__ import annotations

from dataclasses import asdict, dataclass
from typing import Sequence

MAGIC = b"DRGB"
PROTOCOL_VERSION = 1
OPCODE = 0
ROUTE = 0
CUSTOM_MODE = 8
LED_COUNT = 6
RGB_BYTES = LED_COUNT * 3
HID_REPORT_ID = 0x4B
HID_REPORT_LENGTH = 64
MAX_C4_LENGTH = 63
SUB_CAPABILITIES = 0
SUB_FRAME = 1
SUB_DISABLE = 2
SUB_CAPABILITIES_RESPONSE = 0x80
CAPABILITY_FLAGS = 0x07  # raw RGB, volatile state, timeout-to-stock
MAX_FRAME_RATE = 30
TIMEOUT_MS = 1000
PATCH_REVISION = 1
TARGET_MCU_VERSION = (1, 2, 9)


class ProtocolError(ValueError):
    """A packet is outside the fixed private protocol contract."""


@dataclass(frozen=True)
class Capabilities:
    protocol_version: int
    custom_mode: int
    led_count: int
    flags: int
    max_frame_rate: int
    target_mcu_version: tuple[int, int, int]
    patch_revision: int
    timeout_ms: int

    def as_dict(self) -> dict:
        return asdict(self)


def checksum16(prefix: bytes) -> int:
    """C4 checksum: unsigned 16-bit negative of the preceding byte sum."""
    return (-sum(prefix)) & 0xFFFF


def _build(payload: bytes) -> bytes:
    total = len(payload) + 7
    if not 7 <= total <= MAX_C4_LENGTH:
        raise ProtocolError("C4 frame exceeds the single-report bound")
    prefix = bytes((0xC4, total & 0xFF, total >> 8, ROUTE, OPCODE)) + payload
    return prefix + checksum16(prefix).to_bytes(2, "little")


def build_capability_request() -> bytes:
    return _build(MAGIC + bytes((PROTOCOL_VERSION, SUB_CAPABILITIES)))


def _rgb_bytes(colors: bytes | bytearray | Sequence[Sequence[int]]) -> bytes:
    if isinstance(colors, (bytes, bytearray)):
        rgb = bytes(colors)
    else:
        triples = list(colors)
        if len(triples) != LED_COUNT:
            raise ProtocolError("Exactly six RGB triplets are required")
        values: list[int] = []
        for triple in triples:
            channels = list(triple)
            if len(channels) != 3:
                raise ProtocolError("Each color must contain R, G and B")
            if any(type(x) is not int or not 0 <= x <= 255 for x in channels):
                raise ProtocolError("RGB channels must be integers from 0 through 255")
            values.extend(channels)
        rgb = bytes(values)
    if len(rgb) != RGB_BYTES:
        raise ProtocolError("A raw frame must contain exactly 18 RGB bytes")
    return rgb


def build_frame_request(colors: bytes | bytearray | Sequence[Sequence[int]], *,
                        enable: bool = True) -> bytes:
    """Encode six ring colors; enable=False explicitly returns to stock mode."""
    if type(enable) is not bool:
        raise ProtocolError("enable must be a bool")
    rgb = _rgb_bytes(colors)
    if not enable:
        return build_disable_request()
    return _build(MAGIC + bytes((PROTOCOL_VERSION, SUB_FRAME, CUSTOM_MODE, LED_COUNT)) + rgb)


def build_disable_request() -> bytes:
    return _build(MAGIC + bytes((PROTOCOL_VERSION, SUB_DISABLE)))


def wrap_hid_output(frame: bytes) -> bytes:
    """Construct bytes for review only; this function cannot open or write HID."""
    _decode_c4(frame)
    return bytes((HID_REPORT_ID,)) + frame + bytes(HID_REPORT_LENGTH - 1 - len(frame))


def unwrap_hid_report(report: bytes) -> bytes:
    if len(report) != HID_REPORT_LENGTH or report[0] != HID_REPORT_ID:
        raise ProtocolError("Expected one 64-byte report with ID 0x4B")
    total = int.from_bytes(report[2:4], "little")
    if not 7 <= total <= MAX_C4_LENGTH:
        raise ProtocolError("Invalid embedded C4 length")
    if any(report[1 + total:]):
        raise ProtocolError("HID padding must be zero")
    frame = report[1:1 + total]
    _decode_c4(frame)
    return frame


def _decode_c4(frame: bytes) -> bytes:
    if not isinstance(frame, bytes):
        raise ProtocolError("A C4 frame must be immutable bytes")
    if not 7 <= len(frame) <= MAX_C4_LENGTH or frame[0] != 0xC4:
        raise ProtocolError("Invalid C4 marker or bounded length")
    if int.from_bytes(frame[1:3], "little") != len(frame):
        raise ProtocolError("Declared C4 length does not match the frame")
    if frame[3] != ROUTE or frame[4] != OPCODE:
        raise ProtocolError("Only route zero and exact opcode zero are supported")
    if int.from_bytes(frame[-2:], "little") != checksum16(frame[:-2]):
        raise ProtocolError("C4 checksum mismatch")
    return frame[5:-2]


def decode_request(frame: bytes) -> dict:
    payload = _decode_c4(frame)
    if len(payload) < 6 or payload[:4] != MAGIC or payload[4] != PROTOCOL_VERSION:
        raise ProtocolError("Private magic or protocol version mismatch")
    subcommand = payload[5]
    if subcommand == SUB_CAPABILITIES and len(payload) == 6:
        return {"command": "capabilities", "subcommand": subcommand}
    if subcommand == SUB_DISABLE and len(payload) == 6:
        return {"command": "disable", "subcommand": subcommand}
    if subcommand == SUB_FRAME and len(payload) == 26:
        if payload[6:8] != bytes((CUSTOM_MODE, LED_COUNT)):
            raise ProtocolError("Raw frame requires mode 8 and exactly six LEDs")
        rgb = payload[8:]
        return {"command": "frame", "subcommand": subcommand, "mode": CUSTOM_MODE,
                "count": LED_COUNT, "rgb": [list(rgb[i:i + 3]) for i in range(0, RGB_BYTES, 3)]}
    raise ProtocolError("Unsupported subcommand or non-exact payload length")


def build_capability_response() -> bytes:
    """Offline fixture matching the patched firmware's fixed response."""
    payload = (MAGIC + bytes((PROTOCOL_VERSION, SUB_CAPABILITIES_RESPONSE,
                             CUSTOM_MODE, LED_COUNT, CAPABILITY_FLAGS, MAX_FRAME_RATE,
                             *TARGET_MCU_VERSION, PATCH_REVISION))
               + TIMEOUT_MS.to_bytes(2, "little"))
    return _build(payload)


def parse_capability_response(frame: bytes) -> Capabilities:
    payload = _decode_c4(frame)
    expected = build_capability_response()[5:-2]
    if payload != expected:
        raise ProtocolError("Capability response is not this exact supported patch")
    return Capabilities(payload[4], payload[6], payload[7], payload[8], payload[9],
                        tuple(payload[10:13]), payload[13],
                        int.from_bytes(payload[14:16], "little"))
