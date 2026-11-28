"""One-owner DM30 controls, RGB and explicitly confirmed fixed factory reset.

Only an injected inert transport is constructed. Every native operation stays
on the owner's thread. Ordinary settings are read before setters are enabled,
and a user setter requires an exact ACK then correlated readback, never retried.
No firmware, update discovery or bootloader commands are implemented.
"""
from __future__ import annotations

from collections import OrderedDict, deque
import copy
import math
from pathlib import Path
import threading
import time

try:
    from .device_settings import (SETTINGS, IDENTITY_REGISTERS, PROCESSING_MODE_DEFAULTS, SettingsError,
                                  build_identity_read_request, decode_identity, build_read_request,
                                  build_factory_reset_request, decode_meter,
                                  build_setting_request,
                                  parse_parameter_report, parse_write_ack,
                                  validate_catalog)
    from .effects import render_preview_rgb
    from .equalizer import (EQ_REGISTERS, EQUALIZER_FIELDS, APPLY_DELAY_SECONDS,
                            SELECTOR_REGISTER, build_equalizer_reports,
                            expected_equalizer_registers, decode_equalizer,
                            equalizer_metadata, validate_equalizer)
    from .protocol import (build_capability_request, build_disable_request,
                           build_frame_request, parse_capability_response,
                           unwrap_hid_report, wrap_hid_output)
    from .rgb_session import (FRAME_INTERVAL,
                              REPLY_TIMEOUT_MS, VERSION_QUERY, RgbSessionError,
                              _read_handshake_reply, parse_version_response)
    from .rgb_worker import LiveRgbWorker
    from .rgb_diagnostics import RgbDiagnostics, settings_reason_code
except ImportError:
    from device_settings import (SETTINGS, IDENTITY_REGISTERS, PROCESSING_MODE_DEFAULTS, SettingsError,
                                 build_identity_read_request, decode_identity, build_read_request,
                                 build_factory_reset_request, decode_meter,
                                 build_setting_request,
                                 parse_parameter_report, parse_write_ack,
                                 validate_catalog)
    from effects import render_preview_rgb
    from equalizer import (EQ_REGISTERS, EQUALIZER_FIELDS, APPLY_DELAY_SECONDS,
                           SELECTOR_REGISTER, build_equalizer_reports,
                           expected_equalizer_registers, decode_equalizer,
                           equalizer_metadata, validate_equalizer)
    from protocol import (build_capability_request, build_disable_request,
                          build_frame_request, parse_capability_response,
                          unwrap_hid_report, wrap_hid_output)
    from rgb_session import (FRAME_INTERVAL,
                             REPLY_TIMEOUT_MS, VERSION_QUERY, RgbSessionError,
                             _read_handshake_reply, parse_version_response)
    from rgb_worker import LiveRgbWorker
    from rgb_diagnostics import RgbDiagnostics, settings_reason_code

MAX_QUEUED_COMMANDS = 32
MAX_RECENT_COMMANDS = 64
MAX_PARAMETER_NOTIFICATIONS = 128
PARAMETER_REPLY_SECONDS = 1.5


class DeviceController(LiveRgbWorker):
    """RGB-compatible worker plus asynchronous, strictly named settings jobs.

    submit_setting(name,value), refresh_settings() return integer job IDs.
    command_status(id) returns a detached pending/running/applied/mismatch/error
    record. settings_snapshot() is cached and never performs native I/O.
    """

    def __init__(self, factory, initial_profile, *, perf_counter=time.perf_counter,
                 wait=None, catalog=None, refresh_interval=1.0, diagnostic_path=None):
        super().__init__(factory, initial_profile, perf_counter=perf_counter)
        if (type(refresh_interval) not in (int, float) or not math.isfinite(refresh_interval)
                or not 0.25 <= refresh_interval <= 10):
            raise ValueError("refresh_interval must be a finite number from0.25 through10")
        self._refresh_interval = float(refresh_interval)
        self._catalog = validate_catalog(SETTINGS if catalog is None else catalog)
        self._by_register = {spec.register: spec for spec in self._catalog.values()}
        self._commands = deque()
        self._results = OrderedDict()
        self._next_command = 1
        self._settings_ready = False
        self._settings = {}
        self._raw_settings = {}
        self._settings_error = None
        self._value_errors = {}
        self._telemetry_raw = {}
        self._identity = {}
        self._meter = None
        self._equalizer = None
        self._wake = threading.Event()
        self._command_wait = self._wake.wait if wait is None else wait
        if not callable(self._command_wait):
            raise TypeError("wait must be callable")
        self._state.update(controller="DM30 ordinary settings and custom RGB",
                           settings_ready=False, setting_writes_submitted=0,
                           parameter_queries_submitted=0, last_parameter_notifications=[],
                           write_acks_verified=0, last_write_ack_hex=None,
                           factory_reset_attempted=False, factory_reset_submitted=False,
                           requires_reconnect=False)
        self._diagnostics = RgbDiagnostics(
            diagnostic_path or Path(__file__).resolve().parents[1] /
            "logs/rgb-diagnostics.jsonl", clock=perf_counter)

    def snapshot(self):
        result = super().snapshot()
        result["diagnostics"] = self._diagnostics.snapshot()
        return result

    def settings_snapshot(self):
        with self._lock:
            return {"ready": self._settings_ready,
                    "settings": copy.deepcopy(self._settings),
                    "supported": list(self._catalog) + list(equalizer_metadata()) + ["factory_reset"],
                    "ranges": {**{name: spec.metadata() for name, spec in self._catalog.items()},
                               **equalizer_metadata()},
                    "raw_values": {f"{register:04X}": value for register, value in self._raw_settings.items()},
                    "value_errors": copy.deepcopy(self._value_errors),
                    "telemetry_raw": copy.deepcopy(self._telemetry_raw),
                    "identity": copy.deepcopy(self._identity),
                    "equalizer": copy.deepcopy(self._equalizer),
                    "meter": ({**copy.deepcopy(self._meter),
                               "enabled": self._settings.get("level_show")} if self._meter else None),
                    "last_error": self._settings_error}

    def _enqueue(self, operation, name=None, value=None):
        with self._lock:
            if not self._started or self._stop.is_set() or self._state["status"] in ("error", "stopped"):
                raise SettingsError("Device controller is not running")
            if operation != "refresh" and not self._settings_ready:
                raise SettingsError("Wait for the initial read-only settings snapshot")
            if len(self._commands) >= MAX_QUEUED_COMMANDS:
                raise SettingsError("Device command queue is full")
            identifier = self._next_command
            self._next_command += 1
            job = {"id": identifier, "operation": operation, "status": "pending",
                   "name": name, "value": value, "write_attempted": False,
                   "write_submitted": False, "ack_verified": False,
                   "readback_verified": False, "device_state_uncertain": False,
                   "error": None}
            self._results[identifier] = job
            self._commands.append(identifier)
            # Retain all pending jobs; evict only already completed records.
            for key in list(self._results):
                if len(self._results) <= MAX_RECENT_COMMANDS:
                    break
                if self._results[key]["status"] not in ("pending", "running"):
                    del self._results[key]
            self._wake.set()
            return identifier

    def submit_setting(self, name, value):
        # Validate before enqueueing or waking the owner.
        build_setting_request(name, value, catalog=self._catalog)
        if name == "processing_mode":
            return self.submit_processing_mode(value)
        return self._enqueue("set", name, value)

    def submit_processing_mode(self, mode):
        build_setting_request("processing_mode", mode, catalog=self._catalog)
        return self._enqueue("processing_mode", "processing_mode", mode)

    def submit_equalizer(self, values):
        validated = validate_equalizer(values)
        with self._lock:
            if self._equalizer is None:
                raise SettingsError("Read the complete current equalizer state before applying changes")
        return self._enqueue("equalizer", "equalizer", validated)

    def refresh_settings(self):
        return self._enqueue("refresh")

    def submit_factory_reset(self, *, confirmed=False):
        build_factory_reset_request(confirmed=confirmed)
        return self._enqueue("factory_reset", "factory_reset")

    def command_status(self, identifier):
        if type(identifier) is not int or identifier < 1:
            raise SettingsError("A positive integer command ID is required")
        with self._lock:
            if identifier not in self._results:
                raise SettingsError("Unknown or expired command ID")
            return copy.deepcopy(self._results[identifier])

    def stop(self, timeout=3):
        self._wake.set()
        closed = super().stop(timeout)
        if closed:
            # External teardown may briefly drain diagnostics; never blocks owner IO.
            self._diagnostics.wait_closed(min(0.1, float(timeout)))
        return closed

    def _run(self):
        transport = None
        usable = False
        frames_attempted = 0
        previous_clock = None
        error_text = None
        active_job = None
        start = None
        due = None
        next_refresh = None
        reset_submitted = False
        last_frame_submitted = None
        phase = "starting"
        error_type = None
        error_reason = None
        self._diagnostics.start()
        self._diagnostics.emit("session_start", phase=phase,
                               frame_gap_threshold_ms=200, io_threshold_ms=150)

        class StopRequested(Exception):
            pass

        class FactoryResetSubmitted(Exception):
            pass

        def check_stop():
            if self._stop.is_set():
                raise StopRequested()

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
            started = self._clock()
            success = False
            try:
                transport.write_report(report)
                success = True
            except BaseException as error:
                usable = False
                self._diagnostics.emit("io_error", phase=phase, operation="write",
                                       error_type=type(error).__name__)
                raise
            finally:
                elapsed = self._clock() - started
                if elapsed > 0.150:
                    self._diagnostics.emit("slow_io", phase=phase, operation="write",
                                           duration_ms=elapsed * 1000, success=success)
            increment("reports_submitted")

        def read(timeout_ms=REPLY_TIMEOUT_MS):
            nonlocal usable
            check_stop()
            started = self._clock()
            success = False
            try:
                report = transport.read_report(timeout_ms)
                success = True
                return report
            except BaseException as error:
                usable = False
                self._diagnostics.emit("io_error", phase=phase, operation="read",
                                       error_type=type(error).__name__)
                raise
            finally:
                elapsed = self._clock() - started
                if elapsed > 0.150:
                    self._diagnostics.emit("slow_io", phase=phase, operation="read",
                                           duration_ms=elapsed * 1000, success=success)

        def gate_reply():
            return _read_handshake_reply(read, now,
                lambda report: increment("ignored_status_reports"))

        def cache_values(values):
            decoded = {}
            value_errors = {}
            for register, raw in values.items():
                spec = self._by_register.get(register)
                if spec is not None:
                    try:
                        decoded[spec.name] = spec.decode(raw)
                    except SettingsError as error:
                        # A saved vendor custom mode can be outside the small
                        # write allowlist. Preserve its raw value without
                        # selecting/reapplying an invented replacement.
                        decoded[spec.name] = None
                        value_errors[spec.name] = str(error)
                elif register not in (0x2034, 0x2035) and register not in EQ_REGISTERS:
                    raise SettingsError("Unaudited parameter notification")
            with self._lock:
                self._settings.update(decoded)
                self._telemetry_raw.update({f"{register:04X}": value for register, value in values.items()
                                            if register == 0x2034})
                if 0x2034 in values:
                    self._meter = decode_meter(values[0x2034])
                for name in decoded:
                    self._value_errors.pop(name, None)
                self._value_errors.update(value_errors)
                self._raw_settings.update({register: value for register, value in values.items()
                                           if register in self._by_register or register in EQ_REGISTERS})
                if set(EQ_REGISTERS) <= set(self._raw_settings):
                    equalizer = decode_equalizer(self._raw_settings)
                    self._equalizer = equalizer
                    self._settings.update(equalizer["settings"])
                    for name in EQUALIZER_FIELDS:
                        self._value_errors.pop(name, None)
                    self._value_errors.update(equalizer["value_errors"])
                    preset = equalizer["preset"]
                    self._settings["eq_preset"] = preset if preset in (0, 1, 2, 3) else None
                    if preset in (0, 1, 2, 3, 4):
                        self._value_errors.pop("eq_preset", None)

        def query(registers, *, identity=False):
            check_stop()
            write(build_identity_read_request(registers) if identity else
                  build_read_request(registers, catalog=self._catalog, include_equalizer=True))
            increment("parameter_queries_submitted")
            reply_deadline = now() + PARAMETER_REPLY_SECONDS
            for skipped in range(MAX_PARAMETER_NOTIFICATIONS + 1):
                remaining = reply_deadline - now()
                if remaining <= 0:
                    raise SettingsError("Parameter reply deadline expired; no query retry")
                timeout_ms = max(1, min(REPLY_TIMEOUT_MS, math.ceil(remaining * 1000)))
                opcode, values = parse_parameter_report(read(timeout_ms), allowed_identity=registers if identity else ())
                if opcode == 4:
                    if set(values) != set(registers):
                        raise SettingsError("Read response does not match the requested registers")
                    if not identity:
                        cache_values(values)
                    return values
                cache_values(values)
                with self._lock:
                    recent = self._state["last_parameter_notifications"]
                    recent.append({f"{register:04X}": value for register, value in values.items()})
                    del recent[:-4]
                if skipped == MAX_PARAMETER_NOTIFICATIONS:
                    raise SettingsError("Too many parameter notifications before read response")
                increment("ignored_status_reports")
                # Enabled level telemetry can queue dozens of valid2034/2035
                # reports between polls. Drain it within one bounded query,
                # maintaining RGB TTL without repeating the request.
                if now() >= due:
                    emit_frame()
            raise AssertionError("Bounded parameter reply exhausted")

        def await_write_ack():
            """Drain only proved notifications before the one expected ACK."""
            reply_deadline = now() + PARAMETER_REPLY_SECONDS
            for skipped in range(MAX_PARAMETER_NOTIFICATIONS + 1):
                remaining = reply_deadline - now()
                if remaining <= 0:
                    raise SettingsError("Write acknowledgement deadline expired; no retry")
                report = read(max(1, min(REPLY_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if len(report) == 64 and report[:2] == b"\x4B\xC4" and report[5] == 3:
                    opcode, values = parse_parameter_report(report)
                    cache_values(values)
                    with self._lock:
                        recent = self._state["last_parameter_notifications"]
                        recent.append({f"{register:04X}": value for register, value in values.items()})
                        del recent[:-4]
                    if skipped == MAX_PARAMETER_NOTIFICATIONS:
                        raise SettingsError("Too many parameter notifications before write acknowledgement")
                    increment("ignored_status_reports")
                    if now() >= due:
                        emit_frame()
                    continue
                parse_write_ack(report)
                increment("write_acks_verified")
                self._set(last_write_ack_hex=report.hex())
                return
            raise AssertionError("Bounded write acknowledgement loop exhausted")

        def emit_frame():
            nonlocal frames_attempted, due, last_frame_submitted
            current = now()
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
            completed = now()
            if last_frame_submitted is not None and completed - last_frame_submitted > 0.200:
                self._diagnostics.emit("frame_gap", qpc=completed, phase=phase,
                                       gap_ms=(completed - last_frame_submitted) * 1000,
                                       frames_submitted=self._state["frames_submitted"])
            if last_frame_submitted is None:
                self._diagnostics.emit("first_frame", qpc=completed, phase=phase)
            last_frame_submitted = completed
            due = completed + FRAME_INTERVAL

        def refresh():
            nonlocal next_refresh
            registers = list(dict.fromkeys((*self._by_register, *EQ_REGISTERS)))
            for offset in range(0, len(registers), 12):
                query(registers[offset:offset + 12])
                if now() >= due:
                    emit_frame()
            with self._lock:
                self._settings_ready = True
                self._settings_error = None
                self._state["settings_ready"] = True
            next_refresh = now() + self._refresh_interval

        def perform_job(identifier):
            nonlocal reset_submitted
            with self._lock:
                job = self._results[identifier]
                job["status"] = "running"
            if job["operation"] == "refresh":
                refresh()
                with self._lock:
                    job["status"] = "applied"
                return
            if job["operation"] == "equalizer":
                expected = expected_equalizer_registers(job["value"])
                reports = build_equalizer_reports(job["value"])
                with self._lock:
                    job.update(previous_raw={f"{register:04X}": self._raw_settings[register]
                                             for register in EQ_REGISTERS},
                               write_attempted=True, device_state_uncertain=True,
                               acks_verified=0, reports_submitted=0)
                for index, report in enumerate(reports):
                    check_stop()
                    write(report)
                    increment("setting_writes_submitted")
                    with self._lock:
                        job["write_submitted"] = True
                        job["reports_submitted"] += 1
                    await_write_ack()
                    with self._lock:
                        job["acks_verified"] += 1
                    if index == 0:
                        deadline = now() + APPLY_DELAY_SECONDS
                        while now() < deadline:
                            check_stop()
                            if now() >= due:
                                emit_frame()
                            else:
                                self._command_wait(max(0, min(due, deadline) - now()))
                                self._wake.clear()
                with self._lock:
                    job["ack_verified"] = True
                actual_values = {}
                registers = list(EQ_REGISTERS)
                for offset in range(0, len(registers), 12):
                    actual_values.update(query(registers[offset:offset + 12]))
                    if now() >= due:
                        emit_frame()
                with self._lock:
                    matched = actual_values == expected
                    job.update(status="applied" if matched else "mismatch",
                               actual=decode_equalizer(actual_values)["settings"],
                               expected_raw={f"{register:04X}": value for register, value in expected.items()},
                               actual_raw={f"{register:04X}": value for register, value in actual_values.items()},
                               readback_verified=True, device_state_uncertain=False)
                    if not matched:
                        job["error"] = "Equalizer readback differs; no retry or rollback was attempted"
                return
            if job["operation"] == "processing_mode":
                values = [("processing_mode", job["value"]), *PROCESSING_MODE_DEFAULTS]
                if job["value"] == 0:
                    # Read the current selected tone before any mode write.
                    # The official Standard transition reapplies this tone.
                    tone_raw = query([self._catalog["tone"].register])
                    tone = self._catalog["tone"].decode(tone_raw[self._catalog["tone"].register])
                    values.append(("tone", tone))
                registers = [self._catalog[name].register for name, value in values]
                previous_raw = query(registers)
                if previous_raw[self._catalog["processing_mode"].register] == job["value"]:
                    with self._lock:
                        job.update(status="applied", actual=job["value"], no_change=True,
                                   readback_verified=True, device_state_uncertain=False)
                    return
                expected = {self._catalog[name].register: self._catalog[name].encode(value)
                            for name, value in values}
                with self._lock:
                    job.update(previous_raw={f"{register:04X}": value for register, value in previous_raw.items()},
                               affected_names=[name for name, value in values],
                               write_attempted=True, device_state_uncertain=True,
                               reports_submitted=0, acks_verified=0)
                for name, value in values:
                    check_stop()
                    write(build_setting_request(name, value, catalog=self._catalog))
                    increment("setting_writes_submitted")
                    with self._lock:
                        job["write_submitted"] = True
                        job["reports_submitted"] += 1
                    await_write_ack()
                    with self._lock:
                        job["acks_verified"] += 1
                    if now() >= due:
                        emit_frame()
                with self._lock:
                    job["ack_verified"] = True
                actual_values = query(registers)
                with self._lock:
                    matched = actual_values == expected
                    job.update(status="applied" if matched else "mismatch", actual=self._settings["processing_mode"],
                               expected_raw={f"{register:04X}": value for register, value in expected.items()},
                               actual_raw={f"{register:04X}": value for register, value in actual_values.items()},
                               readback_verified=True, device_state_uncertain=False)
                    if not matched:
                        job["error"] = "Processing-mode readback differs; no retry or rollback was attempted"
                return
            if job["operation"] == "factory_reset":
                check_stop()
                # Stop volatile lighting before the reset. No RGB frame,
                # readback, retry or restoration is sent after this command.
                if frames_attempted:
                    self._set(disable_attempted=True)
                    write(wrap_hid_output(build_disable_request()))
                    self._set(disable_submitted=True)
                self._set(factory_reset_attempted=True)
                write(build_factory_reset_request(confirmed=True))
                reset_submitted = True
                self._set(factory_reset_submitted=True, requires_reconnect=True)
                with self._lock:
                    job.update(status="submitted", write_submitted=True, requires_reconnect=True,
                               completion_verified=False,
                               message="Factory reset submitted; disconnect and reconnect the microphone")
                self._stop.set()
                raise FactoryResetSubmitted()
            spec = self._catalog[job["name"]]
            expected_raw = spec.encode(job["value"])
            report = build_setting_request(job["name"], job["value"], catalog=self._catalog)
            check_stop()
            with self._lock:
                job.update(previous_value=self._settings.get(job["name"]),
                           write_attempted=True, device_state_uncertain=True)
            write(report)
            increment("setting_writes_submitted")
            with self._lock:
                job["write_submitted"] = True
            await_write_ack()
            with self._lock:
                job["ack_verified"] = True
            values = query([spec.register])
            actual = spec.decode(values[spec.register])
            matched = spec.matches_readback(values[spec.register], job["value"])
            with self._lock:
                job.update(status="applied" if matched else "mismatch",
                           actual=actual, expected_raw=expected_raw, actual_raw=values[spec.register],
                           readback_verified=True, device_state_uncertain=False)
                if job["status"] == "mismatch":
                    job["error"] = "Device readback differs; no retry or rollback was attempted"

        try:
            check_stop()
            transport = self._factory()
            check_stop()
            self._set(transport_open_attempted=True)
            transport.open()
            usable = True
            phase = "handshake"
            check_stop()
            write(VERSION_QUERY)
            version = parse_version_response(gate_reply())
            self._set(version_response_verified=True, compiled_version=list(version))
            check_stop()
            write(wrap_hid_output(build_capability_request()))
            capabilities = parse_capability_response(unwrap_hid_report(gate_reply()))
            self._set(capability_response_verified=True, capabilities=capabilities.as_dict())
            start = now()
            phase = "initial_read"
            emit_frame()
            refresh()  # Read only; never reapply remembered mic settings.
            identity_values = {}
            for offset in range(0, len(IDENTITY_REGISTERS), 12):
                identity_values.update(query(list(IDENTITY_REGISTERS[offset:offset + 12]), identity=True))
                if now() >= due:
                    emit_frame()
            with self._lock:
                self._identity = decode_identity(identity_values)
            phase = "streaming"
            while True:
                check_stop()
                current = now()
                if current >= due:
                    emit_frame()
                    continue
                with self._lock:
                    active_job = self._commands.popleft() if self._commands else None
                if active_job is not None:
                    phase = "settings_job"
                    perform_job(active_job)
                    phase = "streaming"
                    active_job = None
                    continue
                if current >= next_refresh:
                    phase = "refresh"
                    refresh()
                    phase = "streaming"
                    continue
                self._wake.clear()
                # Check after clearing so a just-enqueued job cannot lose its
                # wakeup. A wake is allowed without any QPC time advancing.
                with self._lock:
                    pending = bool(self._commands)
                if not pending:
                    self._command_wait(max(0, min(due, next_refresh) - now()))
        except StopRequested:
            pass
        except FactoryResetSubmitted:
            pass
        except BaseException as error:
            error_type = type(error).__name__
            error_text = f"{type(error).__name__}: {error}"
            error_reason = settings_reason_code(error)
            self._diagnostics.emit("controller_error", phase=phase, error_type=error_type,
                                   reason_code=error_reason)
        finally:
            phase = "shutdown"
            if transport is not None:
                if frames_attempted and usable and not self._state["disable_attempted"]:
                    self._set(disable_attempted=True)
                    try:
                        write(wrap_hid_output(build_disable_request()))
                        self._set(disable_submitted=True)
                    except BaseException as error:
                        error_type = error_type or type(error).__name__
                        self._diagnostics.emit("shutdown_error", phase=phase,
                                               operation="disable", error_type=type(error).__name__)
                        error_text = error_text or f"Disable {type(error).__name__}: {error}"
                self._set(close_attempted=True)
                try:
                    transport.close()
                    self._set(closed=True)
                except BaseException as error:
                    error_type = error_type or type(error).__name__
                    self._diagnostics.emit("shutdown_error", phase=phase,
                                           operation="close", error_type=type(error).__name__)
                    error_text = error_text or f"Close {type(error).__name__}: {error}"
            with self._lock:
                for job in self._results.values():
                    if job["status"] in ("pending", "running"):
                        job.update(status="error", error=error_text or "Controller stopped before command completion")
                        if job["operation"] == "set" and job["write_attempted"] and not job["readback_verified"]:
                            # The write may have taken effect even if ACK/read
                            # failed. Never expose the old cached value as a
                            # restoration/current-state proof.
                            self._settings[job["name"]] = None
                            self._raw_settings.pop(self._catalog[job["name"]].register, None)
                            self._value_errors[job["name"]] = "Unverified state after attempted write; reconnect and read fresh"
                        if (job["write_attempted"] and not job["readback_verified"]
                                and (job["operation"] == "equalizer" or job["name"] == "eq_preset")):
                            self._equalizer = None
                            for name in (*EQUALIZER_FIELDS, "eq_preset"):
                                self._settings[name] = None
                                self._value_errors[name] = "Unverified EQ state after attempted write; reconnect and read fresh"
                            for register in EQ_REGISTERS:
                                self._raw_settings.pop(register, None)
                        if job["operation"] == "processing_mode" and job["write_attempted"] and not job["readback_verified"]:
                            for name in job["affected_names"]:
                                self._settings[name] = None
                                self._raw_settings.pop(self._catalog[name].register, None)
                                self._value_errors[name] = "Unverified state after processing-mode transition; reconnect and read fresh"
                self._commands.clear()
                self._settings_ready = False
                self._settings_error = ("Factory reset submitted; reconnect the microphone"
                                        if reset_submitted else error_text)
                self._state.update(settings_ready=False,
                                   timeout_fallback_expected_but_not_observed=bool(
                                       frames_attempted and not self._state["disable_submitted"]),
                                   status="error" if error_text else "stopped", error=error_text)
            self._diagnostics.emit("session_end", phase=phase, error_type=error_type,
                                   reason_code=error_reason,
                                   stop_requested=self._stop.is_set(),
                                   frames_submitted=self._state["frames_submitted"],
                                   disable_submitted=self._state["disable_submitted"],
                                   closed=self._state["closed"], success=not bool(error_text))
            self._diagnostics.close()
