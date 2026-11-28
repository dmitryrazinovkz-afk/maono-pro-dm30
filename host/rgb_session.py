"""Bounded experimental volatile RGB control; never an installer.

Importing this module performs no device I/O and imports no native adapter.
Only an explicitly invoked CLI command constructs the Windows transport. An
injected factory must construct an inert transport; open() is called here.
Version7A and exact DRGB capabilities must succeed before any RGB frame. Every
preview attempts the private DISABLE once on a clean exit, or after a local
non-I/O failure when frames were attempted and the transport remains usable.
Probe sends only version/CAPS. I/O errors close without further requests and
rely on the firmware's unmeasured timeout fallback. No retry/reset/NVM exists.
"""
from pathlib import Path
import argparse
import json
import math
import time

try:
    from .effects import render_rgb
    from .profiles import Profile, ProfileStore
    from .protocol import (TARGET_MCU_VERSION, checksum16, build_capability_request,
                           build_disable_request, build_frame_request,
                           parse_capability_response, unwrap_hid_report,
                           wrap_hid_output)
except ImportError:
    from effects import render_rgb
    from profiles import Profile, ProfileStore
    from protocol import (TARGET_MCU_VERSION, checksum16, build_capability_request,
                          build_disable_request, build_frame_request,
                          parse_capability_response, unwrap_hid_report,
                          wrap_hid_output)

VERSION_QUERY = bytes.fromhex("4B C4 08 00 00 7A 00 BA FE") + bytes(55)
FRAME_RATE = 20
FRAME_INTERVAL = 1 / FRAME_RATE
MAX_PREVIEW_SECONDS = 60
REPLY_TIMEOUT_MS = 1000
MAX_STATUS_NOTIFICATIONS = 128
HANDSHAKE_REPLY_SECONDS = 1.5


class RgbSessionError(ValueError):
    pass


def initial_test_profile():
    """Six raw colors: three blue, three purple; brightness is not pre-scaled."""
    return Profile(mode=8, color_a="#0088FF", color_b="#7B2CFF",
                   effect="split", speed=1.0, brightness=100)


def parse_version_response(report):
    """Exact audited MCU1.2.9 response, including profile byte0x89 and padding."""
    if type(report) is not bytes or len(report) != 64 or report[:2] != b"\x4B\xC4":
        raise RgbSessionError("Expected one complete64-byte4B/C4 version response")
    size = int.from_bytes(report[2:4], "little")
    if size != 11 or any(report[1 + size:]):
        raise RgbSessionError("Unexpected version response length or padding")
    packet = report[1:1 + size]
    if (packet[3:5] != b"\x00\x7A" or packet[8] != 0x89
            or int.from_bytes(packet[-2:], "little") != checksum16(packet[:-2])):
        raise RgbSessionError("Unexpected version response route/opcode/profile/checksum")
    version = tuple(packet[5:8])
    if version != TARGET_MCU_VERSION:
        raise RgbSessionError("RGB session requires the compiled MCU1.2.9 version")
    return version


def _is_parameter_notification(report):
    """Only the exact stock2034/2035 notifications observed on the device.

    These are replies/notifications, never commands emitted by this client.
    Everything else still goes through the exact expected-response parser.
    """
    return (type(report) is bytes and len(report) == 64
            and report[:6] == bytes.fromhex("4B C4 0B 00 00 03")
            and int.from_bytes(report[6:8], "little") in (0x2034, 0x2035)
            and int.from_bytes(report[10:12], "little") == checksum16(report[1:10])
            and not any(report[12:]))


def _read_handshake_reply(read, monotonic, on_notification):
    """Drain exact meter notifications within one count/time bound; no resend."""
    deadline = monotonic() + HANDSHAKE_REPLY_SECONDS
    for skipped in range(MAX_STATUS_NOTIFICATIONS + 1):
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise RgbSessionError("Handshake reply deadline expired; no command retried")
        timeout_ms = max(1, min(REPLY_TIMEOUT_MS, math.ceil(remaining * 1000)))
        report = read(timeout_ms)
        if monotonic() >= deadline:
            raise RgbSessionError("Handshake reply deadline expired; no command retried")
        if not _is_parameter_notification(report):
            return report
        if skipped == MAX_STATUS_NOTIFICATIONS:
            raise RgbSessionError("Too many pending2034/2035 notifications; no command retried")
        on_notification(report)
    raise AssertionError("Bounded handshake reply loop exhausted")


def _duration(value):
    if type(value) not in (int, float):
        raise RgbSessionError("Duration must be a finite number in(0,60]")
    try:
        result = float(value)
    except OverflowError as error:
        raise RgbSessionError("Duration must be finite") from error
    if not math.isfinite(result) or not 0 < result <= MAX_PREVIEW_SECONDS:
        raise RgbSessionError("Duration must be a finite number in(0,60]")
    return result


def _profile(value):
    if not isinstance(value, Profile):
        raise RgbSessionError("A validated Profile is required")
    # This first controller has no stock-register2037 setter. Requiring100
    # avoids silently pretending that the profile scalar controls hardware.
    if value.mode != 8 or value.brightness != 100:
        raise RgbSessionError("Preview requires custom mode8 and raw profile brightness100; stock brightness is unmanaged")
    return Profile.from_dict(value.to_dict())


class RgbSession:
    def __init__(self, transport_factory, *, monotonic, sleep):
        if not all(callable(x) for x in (transport_factory, monotonic, sleep)):
            raise TypeError("Transport factory, clock and sleeper must be callable")
        self._factory, self._clock, self._sleep = transport_factory, monotonic, sleep

    def probe(self):
        """Query exact version/CAPS and close; no frame or disable is sent."""
        return self._run(None, None)

    def preview(self, profile, duration_seconds=10):
        # All input validation precedes transport construction and opening.
        validated = _profile(profile)
        duration = _duration(duration_seconds)
        return self._run(validated, duration)

    def _run(self, profile, duration):
        result = {
            "scope": "Experimental volatile RGB control; no firmware/NVM commands",
            "operation": "probe" if profile is None else "preview",
            "completed": False, "version_response_verified": False,
            "capability_response_verified": False, "frames_submitted": 0,
            "frames_attempted": 0,
            "reports_attempted": 0, "reports_submitted": 0,
            "transport_open_attempted": False, "transport_is_explicit_mock": False,
            "disable_attempted": False, "disable_submitted": False,
            "ignored_status_reports": [],
            "close_attempted": False, "automatic_retries": 0,
            "brightness_managed": False, "stock_brightness_read": False,
            "wire_colors_unscaled": True, "frame_rate_limit": FRAME_RATE,
            "requested_duration_seconds": duration,
            "firmware_contents_verified": False, "visual_colors_verified": False,
            "timeout_fallback_expected_but_not_observed": False,
        }
        transport = None
        transport_usable = False
        clock_previous = None

        def now():
            nonlocal clock_previous
            value = self._clock()
            if type(value) not in (int, float) or not math.isfinite(value):
                raise RgbSessionError("Monotonic clock must return finite numbers")
            value = float(value)
            if clock_previous is not None and value < clock_previous:
                raise RgbSessionError("Monotonic clock moved backwards")
            clock_previous = value
            return value

        def write(report):
            nonlocal transport_usable
            result["reports_attempted"] += 1
            try:
                transport.write_report(report)
            except BaseException:
                transport_usable = False
                raise
            result["reports_submitted"] += 1

        def read(timeout_ms):
            nonlocal transport_usable
            try:
                return transport.read_report(timeout_ms)
            except BaseException:
                transport_usable = False
                raise

        def expected_reply():
            return _read_handshake_reply(read, now,
                lambda report: result["ignored_status_reports"].append(report.hex()))

        try:
            transport = self._factory()
            result["transport_is_explicit_mock"] = getattr(transport, "mock_only", False) is True
            result["transport_open_attempted"] = True
            transport.open()
            transport_usable = True
            write(VERSION_QUERY)
            version_report = expected_reply()
            result["version_report_hex"] = version_report.hex()
            version = parse_version_response(version_report)
            result["compiled_version"] = list(version)
            result["version_response_verified"] = True
            write(wrap_hid_output(build_capability_request()))
            capability_report = expected_reply()
            result["capability_report_hex"] = capability_report.hex()
            capabilities = parse_capability_response(unwrap_hid_report(capability_report))
            result["capabilities"] = capabilities.as_dict()
            result["capability_response_verified"] = True
            if profile is not None:
                start = now()
                deadline = start + duration
                due = start
                frame_bound = math.ceil(duration * FRAME_RATE)
                while result["frames_submitted"] < frame_bound:
                    current = now()
                    if current >= deadline:
                        break
                    if current < due:
                        self._sleep(min(due - current, deadline - current))
                        if now() <= current:
                            raise RgbSessionError("Clock did not advance after sleep")
                        continue
                    frame = wrap_hid_output(build_frame_request(render_rgb(profile, current - start)))
                    result["frames_attempted"] += 1
                    write(frame)
                    result["frames_submitted"] += 1
                    # Pace from completion, so slow writes never produce a
                    # catch-up burst. A blocking write can finish after the
                    # deadline; no new frame starts at/after the deadline.
                    due = now() + FRAME_INTERVAL
                result["stream_elapsed_seconds"] = max(0.0, now() - start)
            result["completed"] = True
        except KeyboardInterrupt:
            result["interrupted"] = True
            result["error"] = "Interrupted; no retry or reconnection"
        except Exception as error:
            result["error"] = f"{type(error).__name__}: {error}"
        finally:
            if transport is not None:
                if (profile is not None and result["capability_response_verified"] and transport_usable
                        and (result["completed"] or result["frames_attempted"])):
                    result["disable_attempted"] = True
                    try:
                        write(wrap_hid_output(build_disable_request()))
                        result["disable_submitted"] = True
                    except (Exception, KeyboardInterrupt) as error:
                        result["completed"] = False
                        result["disable_error"] = f"{type(error).__name__}: {error}"
                        if isinstance(error, KeyboardInterrupt):
                            result["interrupted"] = True
                if result["frames_attempted"] and not result["disable_submitted"]:
                    result["timeout_fallback_expected_but_not_observed"] = True
                result["close_attempted"] = True
                try:
                    transport.close()
                except (Exception, KeyboardInterrupt) as error:
                    result["completed"] = False
                    result["close_error"] = f"{type(error).__name__}: {error}"
                    if isinstance(error, KeyboardInterrupt):
                        result["interrupted"] = True
        return result


def _native_factory(device_path):
    prefix = "\\\\?\\hid#vid_352f&pid_0101&mi_03"
    if (type(device_path) is not str or not len(prefix) < len(device_path) <= 1024
            or "\0" in device_path or not device_path.lower().startswith(prefix)
            or device_path[len(prefix)] not in "&#"):
        raise RgbSessionError("Explicit originalDM30 interface03 HID path required")

    def construct():
        # Import only for an explicit CLI invocation. The adapter additionally
        # verifies actual VID/PID/report capabilities and acquires the RGB
        # session mutex. Maono Link must be closed before shared system-HID use.
        try:
            from .windows_hid import WindowsHidTransport
        except ImportError:
            from windows_hid import WindowsHidTransport
        return WindowsHidTransport(device_path, allow_system_shared_access=True)

    return construct


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    for command in ("probe", "preview"):
        action = sub.add_parser(command)
        action.add_argument("--device-path", required=True)
        action.add_argument("--report", type=Path)
        if command == "preview":
            action.add_argument("--profile", required=True, type=Path)
            action.add_argument("--seconds", type=float, default=10)
    args = parser.parse_args(argv)
    try:
        profile = None
        if args.command == "preview":
            if not args.profile.is_file():
                raise RgbSessionError("Explicit existing profile file required")
            if args.report and args.report.resolve() == args.profile.resolve():
                raise RgbSessionError("Report must not overwrite the input profile")
            profile = _profile(ProfileStore(args.profile).load())
            _duration(args.seconds)
        # This bundled Windows runtime uses coarse GetTickCount64 for
        # monotonic(); QPC is needed for the50ms frame scheduler.
        session = RgbSession(_native_factory(args.device_path), monotonic=time.perf_counter, sleep=time.sleep)
        result = session.probe() if profile is None else session.preview(profile, args.seconds)
        rendered = json.dumps(result, indent=2)
        print(rendered)
        if args.report:
            args.report.write_text(rendered + "\n", encoding="utf-8")
        return 0 if result["completed"] else 2
    except (OSError, ValueError) as error:
        print(json.dumps({"error": str(error), "device_io_performed_by_this_error_handler": False}))
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
