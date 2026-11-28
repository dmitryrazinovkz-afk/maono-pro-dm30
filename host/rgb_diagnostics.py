"""Bounded local RGB timing diagnostics. No device or audio APIs.

Only anomaly and session events are queued. Disk I/O belongs to a separate
daemon, never to the HID owner. Two files of <=128 KiB each bound disk usage.
"""
from __future__ import annotations

from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import queue
import threading
import time
import uuid

FILE_LIMIT = 128 * 1024
QUEUE_LIMIT = 128
MAX_RECORD_BYTES = 2048
ALLOWED_FIELDS = frozenset((
    "phase", "operation", "duration_ms", "gap_ms", "frames_submitted",
    "success", "error_type", "stop_requested", "disable_submitted",
    "closed", "frame_gap_threshold_ms", "io_threshold_ms", "reason_code"))

_SETTINGS_REASONS = {
    "Expected a complete64-byte4B/C4 parameter response": "packet_header",
    "Invalid parameter response size or padding": "packet_size_padding",
    "Invalid parameter response route/opcode/checksum": "packet_route_opcode_checksum",
    "Unexpected or duplicate main-bank parameter": "parameter_unexpected_duplicate",
    "Read response does not match the requested registers": "response_register_set_mismatch",
    "Parameter reply deadline expired; no query retry": "query_deadline",
    "Too many parameter notifications before read response": "notification_limit",
    "Unaudited parameter notification": "notification_unaudited",
}


def settings_reason_code(error):
    """Classify known static messages; never return arbitrary exception text."""
    if type(error).__name__ != "SettingsError":
        return None
    return _SETTINGS_REASONS.get(str(error), "settings_other")


# A retiring session may still drain while its replacement starts. Serialize
# append/rotation across diagnostic writers in this one owned bridge process.
_FILE_LOCK = threading.Lock()


class RgbDiagnostics:
    def __init__(self, path, *, clock=time.perf_counter):
        self.path = Path(path)
        self.clock = clock
        self.session = uuid.uuid4().hex[:12]
        self._queue = queue.Queue(QUEUE_LIMIT)
        self._thread = None
        self._closing = False
        self.dropped_events = 0
        self.write_errors = 0
        self.written_events = 0

    def start(self):
        if self._thread is not None:
            return
        try:
            self._thread = threading.Thread(target=self._writer,
                                            name="DM30-RGB-diagnostics", daemon=True)
            self._thread.start()
        except Exception:
            self._thread = None
            self.write_errors += 1

    def emit(self, event, *, qpc=None, **fields):
        # No exception text, serial, HID bytes, settings values or audio fields.
        try:
            if self._closing:
                return
            record = {"utc": datetime.now(timezone.utc).isoformat(timespec="milliseconds"),
                      "qpc_seconds": float(self.clock() if qpc is None else qpc),
                      "session": self.session, "pid": os.getpid(), "event": str(event)[:48]}
            for key, value in fields.items():
                if key not in ALLOWED_FIELDS:
                    continue
                if isinstance(value, str):
                    value = value[:96]
                elif isinstance(value, float):
                    if not math.isfinite(value):
                        continue
                    value = round(value, 3)
                elif value is not None and type(value) not in (int, bool):
                    continue
                record[key] = value
            if not math.isfinite(record["qpc_seconds"]):
                return
            data = (json.dumps(record, ensure_ascii=True, allow_nan=False,
                               separators=(",", ":")) + "\n").encode("utf-8")
            if len(data) > MAX_RECORD_BYTES:
                self.dropped_events += 1
                return
            self._queue.put_nowait(data)
        except queue.Full:
            self.dropped_events += 1
        except Exception:
            self.write_errors += 1

    def close(self):
        # Never join the disk thread on the HID owner, even on shutdown.
        self._closing = True
        try:
            self._queue.put_nowait(None)
        except queue.Full:
            try:
                self._queue.get_nowait()
                self.dropped_events += 1
                self._queue.put_nowait(None)
            except Exception:
                self.write_errors += 1

    def wait_closed(self, timeout=1):
        """Optional external test/teardown wait. Not called by the HID owner."""
        if self._thread is not None:
            self._thread.join(timeout)
        return self._thread is None or not self._thread.is_alive()

    def snapshot(self):
        return {"started": self._thread is not None,
                "dropped_events": self.dropped_events,
                "write_errors": self.write_errors,
                "written_events": self.written_events}

    def _append(self, data):
        with _FILE_LOCK:
            self._append_locked(data)

    def _append_locked(self, data):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        backup = self.path.with_name(self.path.name + ".1")
        # Each generation is bounded, including a pre-existing oversized file.
        if backup.exists() and backup.stat().st_size > FILE_LIMIT:
            backup.unlink()
        if self.path.exists():
            size = self.path.stat().st_size
            if size > FILE_LIMIT:
                # This is this diagnostic's dedicated file, never an app/profile.
                self.path.unlink()
            elif size + len(data) > FILE_LIMIT:
                self.path.replace(backup)
        with self.path.open("ab") as output:
            output.write(data)
        self.written_events += 1

    def _writer(self):
        while True:
            data = self._queue.get()
            if data is None:
                return
            try:
                self._append(data)
            except Exception:
                # A full disk or permission failure cannot stop RGB/audio.
                self.write_errors += 1
