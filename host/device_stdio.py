"""Owned-child JSON-lines bridge for the native Windows UI; no HTTP listener.

Only an explicit application run starts discovery and a single HID owner.
Profile storage stays on the PC. No update endpoint or updater is exposed.
"""
from __future__ import annotations

import json
from pathlib import Path
import sys
import threading
import time

try:
    from .device_discovery import discover_device_paths, select_device
    from .device_controller import DeviceController
    from .effects import render_preview_rgb
    from .profiles import Profile, ProfileStore
    from .rgb_session import _native_factory
except ImportError:
    from device_discovery import discover_device_paths, select_device
    from device_controller import DeviceController
    from effects import render_preview_rgb
    from profiles import Profile, ProfileStore
    from rgb_session import _native_factory

PROJECT = Path(__file__).resolve().parents[1]
MAX_LINE = 16384


def _default_controller_factory():
    # Descriptor validation is a local explicit gate, not a device probe.
    try:
        from .frame_v2_adapter import (load_known_firmware, DESCRIPTOR_NAME,
                                      SequenceCounter, frame_v2_factory)
    except ImportError:
        from frame_v2_adapter import (load_known_firmware, DESCRIPTOR_NAME,
                                     SequenceCounter, frame_v2_factory)
    known = load_known_firmware(PROJECT / "logs" / DESCRIPTOR_NAME)
    sequence = SequenceCounter() if known is not None else None
    # Check once in DeviceSession construction, never in the HID/frame loop.
    wrapper = None
    try:
        enabled = (PROJECT / "logs/rgb-frame-trace.enabled").is_file()
    except OSError:
        enabled = False
    if enabled:
        try:
            try:
                from .rgb_transport_trace import traced_factory
            except ImportError:
                from rgb_transport_trace import traced_factory
            wrapper = traced_factory
        except Exception:
            pass  # Optional diagnostics must not prevent normal control.

    def construct(path, profile):
        transport = _native_factory(path)
        if wrapper is not None:
            transport = wrapper(transport, PROJECT / "logs/rgb-frame-trace.jsonl")
        if known is not None:
            # Outer adapter transforms before the inner trace/native write.
            # Trace therefore records the actual v2 wire bytes, never v1 intent.
            transport = frame_v2_factory(transport, sequence)
        return DeviceController(transport, profile)
    return construct


class DeviceSession:
    def __init__(self, profile_path=None, *, discover=discover_device_paths,
                 controller_factory=None, clock=time.perf_counter):
        self.store = ProfileStore(profile_path or PROJECT / "profiles/live.json")
        self.profile = self.store.load()
        self.saved_profile = self.profile if self.store.path.is_file() else None
        self._discover = discover
        self._factory = controller_factory or _default_controller_factory()
        self._clock = clock
        self._started_at = clock()
        self._lock = threading.RLock()
        self._controller = None
        self._starter = None
        self._cancel_start = threading.Event()
        self._revision = 0
        self._phase = "stopped"
        self._error = None

    def _controller_ref(self):
        with self._lock:
            return self._controller

    def settings(self):
        controller = self._controller_ref()
        if controller is not None:
            return controller.settings_snapshot()
        return {"ready": False, "settings": {}, "supported": [], "ranges": {},
                "raw_values": {}, "last_error": self._error}

    def state(self):
        with self._lock:
            controller = self._controller
            profile = self.profile
            saved = self.saved_profile == profile
            phase, error = self._phase, self._error
        if controller is not None:
            live = controller.snapshot()
            live["state"] = live.get("state", live.get("status", "error"))
        else:
            live = {"state": phase, "error": error, "frames_submitted": 0,
                    "capability_response_verified": False}
        settings = self.settings()
        return {"profile": profile.to_dict(), "saved": saved, "live": live,
                "frame": {"rgb": render_preview_rgb(profile, max(0, self._clock() - self._started_at))},
                "settings": settings.get("settings", {}),
                "supported": settings.get("supported", []),
                "ranges": settings.get("ranges", {}),
                "settings_ready": settings.get("ready", False),
                "settings_error": settings.get("last_error"),
                "meter": settings.get("meter"),
                "identity": settings.get("identity") or live.get("identity") or {"model": "DM30",
                    "mcu_version": live.get("compiled_version")}}

    def start(self):
        with self._lock:
            if self._starter is not None and self._starter.is_alive():
                return self.state()
            if self._controller is not None:
                status = self._controller.snapshot().get("status")
                if status in ("connecting", "connected"):
                    return self.state()
                if not self._controller.stop(timeout=0):
                    raise ValueError("Предыдущее подключение ещё завершает работу")
            self._controller = None
            self._phase, self._error = "connecting", None
            self._cancel_start = threading.Event()
            cancel = self._cancel_start

            def find_and_start():
                try:
                    deadline = self._clock() + 120
                    while not cancel.is_set():
                        path = select_device(self._discover())
                        if path is not None:
                            with self._lock:
                                if cancel.is_set():
                                    return
                                controller = self._factory(path, self.profile)
                                controller.update(self.profile, self._revision)
                                self._controller = controller
                                controller.start()
                            return
                        remaining = deadline - self._clock()
                        if remaining <= 0:
                            raise ValueError("DM30 не найден. Подключите USB и нажмите «Подключить».")
                        cancel.wait(min(3, remaining))
                except Exception as error:
                    with self._lock:
                        self._phase, self._error = "error", f"{type(error).__name__}: {error}"
                finally:
                    with self._lock:
                        if cancel.is_set() and self._controller is None:
                            self._phase = "stopped"

            self._starter = threading.Thread(target=find_and_start,
                                             name="DM30-native-discovery", daemon=True)
            self._starter.start()
        return self.state()

    def stop(self):
        with self._lock:
            self._cancel_start.set()
            starter, controller = self._starter, self._controller
        if starter is not None and starter is not threading.current_thread():
            starter.join(timeout=3)
        if controller is not None:
            controller.stop(timeout=3)
        with self._lock:
            if controller is None:
                self._phase = "stopped"
        return self.state()

    def preview(self, data, save=False):
        profile = Profile.from_dict(data)
        with self._lock:
            if save:
                self.store.save(profile)
                self.saved_profile = profile
            self.profile = profile
            self._revision += 1
            if self._controller is not None:
                self._controller.update(profile, self._revision)
        return self.state()

    def dispatch(self, method, params):
        if type(params) is not dict:
            raise ValueError("params must be an object")
        if method in ("state", "settings", "start", "stop", "reset", "shutdown", "refresh"):
            if params:
                raise ValueError("This action does not accept additional fields")
            if method == "state":
                return self.state()
            if method == "settings":
                return self.settings()
            if method == "start":
                return self.start()
            if method in ("stop", "shutdown"):
                return self.stop()
            if method == "reset":
                return self.preview(Profile().to_dict(), save=True)
            controller = self._controller_ref()
            if controller is None:
                raise ValueError("DM30 ещё не подключён")
            return {"job_id": controller.refresh_settings()}
        if method in ("preview", "save"):
            return self.preview(params, save=method == "save")
        if method == "set_setting":
            if set(params) != {"name", "value"} or type(params["name"]) is not str:
                raise ValueError("set_setting requires exactly name and value")
            controller = self._controller_ref()
            if controller is None:
                raise ValueError("DM30 ещё не подключён")
            return {"job_id": controller.submit_setting(params["name"], params["value"])}
        if method == "factory_reset":
            if set(params) != {"confirmed"} or params["confirmed"] is not True:
                raise ValueError("Factory reset requires explicit confirmation in the application")
            controller = self._controller_ref()
            if controller is None:
                raise ValueError("DM30 ещё не подключён")
            return {"job_id": controller.submit_factory_reset(confirmed=True)}
        if method == "set_equalizer":
            controller = self._controller_ref()
            if controller is None:
                raise ValueError("DM30 ещё не подключён")
            # The controller validates the exact logical EQ schema and builds
            # the two fixed vendor packets; arbitrary registers are not input.
            return {"job_id": controller.submit_equalizer(params)}
        if method == "job":
            if set(params) != {"id"} or type(params["id"]) is not int or params["id"] < 1:
                raise ValueError("job requires one positive integer id")
            controller = self._controller_ref()
            if controller is None:
                raise ValueError("DM30 ещё не подключён")
            job = controller.command_status(params["id"])
            job["done"] = job.get("status") in ("applied", "mismatch", "error", "submitted")
            return job
        raise ValueError("Unknown action; update and arbitrary-device commands are not available")


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON field")
        result[key] = value
    return result


def serve(session, input_stream, output_stream):
    while True:
        line = input_stream.readline(MAX_LINE + 1)
        if not line:
            break
        identifier = None
        shutdown = False
        try:
            if len(line) > MAX_LINE:
                while line and not line.endswith("\n"):
                    line = input_stream.readline(MAX_LINE + 1)
                raise ValueError("Request is too long")
            request = json.loads(line, object_pairs_hook=_unique_object,
                                 parse_constant=lambda value: (_ for _ in ()).throw(ValueError("Non-finite JSON number")))
            if type(request) is not dict or set(request) != {"id", "method", "params"}:
                raise ValueError("Request requires exactly id, method, params")
            identifier = request["id"]
            if type(identifier) is not int or not 1 <= identifier <= 2147483647:
                identifier = None
                raise ValueError("Invalid request identifier")
            if type(request["method"]) is not str:
                raise ValueError("Invalid method")
            result = session.dispatch(request["method"], request["params"])
            shutdown = request["method"] == "shutdown"
            response = {"id": identifier, "ok": True, "result": result}
        except Exception as error:
            response = {"id": identifier, "ok": False, "error": str(error)}
        output_stream.write(json.dumps(response, ensure_ascii=False, allow_nan=False) + "\n")
        output_stream.flush()
        if shutdown:
            break


def main():
    session = DeviceSession()
    try:
        session.start()
        serve(session, sys.stdin, sys.stdout)
    finally:
        session.stop()


if __name__ == "__main__":
    main()
