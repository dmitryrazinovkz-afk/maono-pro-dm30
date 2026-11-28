"""Single-owner volatile DM30 RGB stream; no firmware or stock-register writes.

Construction and import never open a device. An explicit start creates one
owner thread, which opens, probes, streams and closes its injected transport.
Profile brightness scales outgoing colors once; the existing hardware scalar
is not read or changed. This worker never reconnects after a stop or failure.
"""
from __future__ import annotations

import copy
import math
import threading
import time

try:
    from .effects import render_preview_rgb
    from .profiles import Profile
    from .protocol import (build_capability_request, build_disable_request,
                           build_frame_request, parse_capability_response,
                           unwrap_hid_report, wrap_hid_output)
    from .rgb_session import (FRAME_INTERVAL, FRAME_RATE,
                              VERSION_QUERY, RgbSessionError,
                              _read_handshake_reply, parse_version_response)
except ImportError:
    from effects import render_preview_rgb
    from profiles import Profile
    from protocol import (build_capability_request, build_disable_request,
                          build_frame_request, parse_capability_response,
                          unwrap_hid_report, wrap_hid_output)
    from rgb_session import (FRAME_INTERVAL, FRAME_RATE,
                             VERSION_QUERY, RgbSessionError,
                             _read_handshake_reply, parse_version_response)


class _StopRequested(Exception):
    pass


def _validated_profile(profile):
    if not isinstance(profile, Profile):
        raise TypeError("A validated Profile is required")
    return Profile.from_dict(profile.to_dict())


class LiveRgbWorker:
    """One non-restartable stream, with atomic latest-profile replacement.

    start() is asynchronous and returns False after any prior start/stop.
    update() accepts only a strictly newer nonnegative integer revision, even
    after stop/error to retain desired PC state; it never restarts the stream.
    stop() returns True only after the owner has closed its transport; False
    means it is still stopping, so callers must not start another controller.
    Native cancellation may outlast the join timeout. snapshot() is detached
    JSON-compatible state and does not expose tokens or the native device path.
    Optional clock/wait injection exists for in-memory scheduling tests only.
    """

    def __init__(self, factory, initial_profile, *, perf_counter=time.perf_counter,
                 wait=None):
        if not callable(factory) or not callable(perf_counter):
            raise TypeError("Transport factory and clock must be callable")
        if wait is not None and not callable(wait):
            raise TypeError("wait must be callable")
        self._profile = _validated_profile(initial_profile)
        self._factory, self._clock = factory, perf_counter
        self._lock = threading.RLock()
        self._stop = threading.Event()
        self._wait = self._stop.wait if wait is None else wait
        self._thread = None
        self._started = False
        self._state = {
            "status": "stopped", "revision": 0, "applied_revision": None,
            "frames_submitted": 0, "frames_attempted": 0,
            "reports_submitted": 0, "reports_attempted": 0,
            "version_response_verified": False,
            "capability_response_verified": False, "capabilities": None,
            "ignored_status_reports": 0, "error": None,
            "disable_attempted": False, "disable_submitted": False,
            "close_attempted": False, "closed": False,
            "transport_open_attempted": False,
            "automatic_retries": 0, "frame_rate_limit": FRAME_RATE,
            "software_profile_brightness": True,
            "stock_brightness_managed": False,
            "timeout_fallback_expected_but_not_observed": False,
        }

    def snapshot(self):
        with self._lock:
            return copy.deepcopy(self._state)

    def _set(self, **values):
        with self._lock:
            self._state.update(values)

    def start(self):
        with self._lock:
            if self._started or self._stop.is_set():
                return False
            self._started = True
            self._state["status"] = "connecting"
            self._thread = threading.Thread(target=self._run,
                                            name="DM30-RGB-owner", daemon=True)
            try:
                self._thread.start()
            except BaseException as error:
                self._state.update(status="error", error=f"{type(error).__name__}: {error}")
                raise
            return True

    def update(self, profile, revision):
        validated = _validated_profile(profile)
        if type(revision) is not int or revision < 0:
            raise ValueError("revision must be a nonnegative integer")
        with self._lock:
            if revision <= self._state["revision"]:
                return False
            self._profile = validated
            self._state["revision"] = revision
            return True

    def stop(self, timeout=3):
        if (type(timeout) not in (int, float) or not math.isfinite(timeout)
                or not 0 <= timeout <= 30):
            raise ValueError("stop timeout must be a finite number from0 through30")
        with self._lock:
            self._stop.set()
            thread = self._thread
            if thread is not None and thread.is_alive() and self._state["status"] != "error":
                self._state["status"] = "stopping"
        if thread is None:
            return True
        if thread is threading.current_thread():
            return False
        thread.join(float(timeout))
        return not thread.is_alive()

    def _run(self):
        transport = None
        usable = False
        frames_attempted = 0
        previous_clock = None
        error_text = None

        def check_stop():
            if self._stop.is_set():
                raise _StopRequested()

        def now():
            nonlocal previous_clock
            value = self._clock()
            if type(value) not in (int, float) or not math.isfinite(value):
                raise RgbSessionError("QPC clock must return finite numbers")
            value = float(value)
            if previous_clock is not None and value < previous_clock:
                raise RgbSessionError("QPC clock moved backwards")
            previous_clock = value
            return value

        def increment(key):
            with self._lock:
                self._state[key] += 1

        def write(report):
            nonlocal usable
            increment("reports_attempted")
            try:
                transport.write_report(report)
            except BaseException:
                usable = False
                raise
            increment("reports_submitted")

        def read(timeout_ms):
            nonlocal usable
            check_stop()
            try:
                return transport.read_report(timeout_ms)
            except BaseException:
                usable = False
                raise

        def expected_reply():
            return _read_handshake_reply(read, now,
                lambda report: increment("ignored_status_reports"))

        try:
            check_stop()
            transport = self._factory()
            check_stop()
            self._set(transport_open_attempted=True)
            transport.open()
            usable = True
            check_stop()
            write(VERSION_QUERY)
            version = parse_version_response(expected_reply())
            self._set(version_response_verified=True, compiled_version=list(version))
            check_stop()
            write(wrap_hid_output(build_capability_request()))
            capabilities = parse_capability_response(unwrap_hid_report(expected_reply()))
            self._set(capability_response_verified=True, capabilities=capabilities.as_dict())
            start = now()
            due = start
            while True:
                check_stop()
                current = now()
                if current < due:
                    interrupted = self._wait(due - current)
                    check_stop()
                    if interrupted:
                        raise _StopRequested()
                    if now() <= current:
                        raise RgbSessionError("QPC clock did not advance after wait")
                    continue
                with self._lock:
                    profile, revision = self._profile, self._state["revision"]
                frame = wrap_hid_output(build_frame_request(render_preview_rgb(profile, current - start)))
                check_stop()
                frames_attempted += 1
                increment("frames_attempted")
                write(frame)
                with self._lock:
                    self._state["frames_submitted"] += 1
                    self._state["applied_revision"] = revision
                    if not self._stop.is_set():
                        self._state["status"] = "connected"
                # Schedule from completion: a slow native write never causes
                # back-to-back catch-up frames or exceeds the20fps limit.
                due = now() + FRAME_INTERVAL
        except _StopRequested:
            pass
        except BaseException as error:
            error_text = f"{type(error).__name__}: {error}"
        finally:
            if transport is not None:
                if frames_attempted and usable:
                    self._set(disable_attempted=True)
                    try:
                        write(wrap_hid_output(build_disable_request()))
                        self._set(disable_submitted=True)
                    except BaseException as error:
                        error_text = error_text or f"Disable {type(error).__name__}: {error}"
                self._set(close_attempted=True)
                try:
                    transport.close()
                    self._set(closed=True)
                except BaseException as error:
                    error_text = error_text or f"Close {type(error).__name__}: {error}"
            with self._lock:
                self._state["timeout_fallback_expected_but_not_observed"] = bool(
                    frames_attempted and not self._state["disable_submitted"])
                self._state["status"] = "error" if error_text else "stopped"
                self._state["error"] = error_text
