"""In-memory RGB session checks only: no adapter import/open or hardware I/O."""
from pathlib import Path
import contextlib
import io
import json
import sys
import unittest
import tempfile
from types import SimpleNamespace
from unittest.mock import patch

PROJECT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PROJECT))
from host import rgb_session as rgb_module
from host.rgb_session import (RgbSession, RgbSessionError, VERSION_QUERY,
                              initial_test_profile, main)
from host.profiles import Profile
from host.protocol import (build_capability_response, checksum16, decode_request,
                           unwrap_hid_report, wrap_hid_output)


def version_response(version=(1, 2, 9), profile=0x89):
    prefix = bytes((0xC4, 11, 0, 0, 0x7A, *version, profile))
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def parameter_notification(command=0x2034, value=0x0633):
    prefix = bytes.fromhex("C4 0B 00 00 03") + command.to_bytes(2, "little") + value.to_bytes(2, "little")
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def kind(report):
    if report == VERSION_QUERY:
        return "version"
    return decode_request(unwrap_hid_report(report))["command"]


class Clock:
    def __init__(self):
        self.value = 0.0
        self.sleeps = []

    def now(self):
        return self.value

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.value += seconds


class MemoryTransport:
    mock_only = True

    def __init__(self, clock, replies=None, *, fail_kind=None, fail_frame=1,
                 frame_latency=0, close_error=False):
        self.clock = clock
        self.replies = list(replies if replies is not None else
                            [version_response(), wrap_hid_output(build_capability_response())])
        self.fail_kind, self.fail_frame = fail_kind, fail_frame
        self.frame_latency, self.close_error = frame_latency, close_error
        self.opens = self.closes = self.reads = self.frame_attempts = 0
        self.writes = []
        self.frame_times = []

    def open(self):
        self.opens += 1

    def write_report(self, report):
        command = kind(report)
        self.writes.append(report)
        if command == "frame":
            self.frame_attempts += 1
            self.frame_times.append(self.clock.now())
        if command == self.fail_kind and (command != "frame" or self.frame_attempts == self.fail_frame):
            raise OSError("Injected write/disconnect")
        if command == "frame":
            self.clock.value += self.frame_latency

    def read_report(self, timeout_ms):
        assert timeout_ms == 1000
        self.reads += 1
        if not self.replies:
            raise TimeoutError("Injected missing response")
        response = self.replies.pop(0)
        if isinstance(response, BaseException):
            raise response
        return response

    def close(self):
        self.closes += 1
        if self.close_error:
            raise OSError("Injected close failure")


class RgbSessionTests(unittest.TestCase):
    def setup_session(self, replies=None, **options):
        clock = Clock()
        transport = MemoryTransport(clock, replies, **options)
        calls = []

        def factory():
            calls.append(1)
            return transport

        return RgbSession(factory, monotonic=clock.now, sleep=clock.sleep), transport, clock, calls

    def test_probe_only_exact_queries_and_close(self):
        session, transport, clock, _ = self.setup_session()
        result = session.probe()
        self.assertTrue(result["completed"])
        self.assertTrue(result["version_response_verified"])
        self.assertTrue(result["capability_response_verified"])
        self.assertEqual(result["capabilities"]["custom_mode"], 8)
        self.assertEqual([kind(x) for x in transport.writes], ["version", "capabilities"])
        self.assertEqual((transport.opens, transport.closes, clock.sleeps), (1, 1, []))
        self.assertFalse(result["disable_attempted"])
        self.assertFalse(result["firmware_contents_verified"])

    def test_cli_stream_survives_a_coarse_windows_monotonic_clock(self):
        clock = Clock()
        transport = MemoryTransport(clock)
        # Model the measured Windows runtime: monotonic ticks every15.625ms,
        # while its QPC timer advances at the requested sub-tick sleep interval.
        fake_time = SimpleNamespace(perf_counter=clock.now, sleep=clock.sleep,
                                    monotonic=lambda: int(clock.value / 0.015625) * 0.015625)
        with tempfile.TemporaryDirectory(prefix='rgb-clock-', dir=PROJECT / 'tests') as directory:
            folder = Path(directory).resolve()
            self.assertTrue(folder.is_relative_to((PROJECT / 'tests').resolve()))
            profile = folder / 'profile.json'
            profile.write_text(json.dumps(initial_test_profile().to_dict()), encoding='utf-8')
            output = io.StringIO()
            with patch.object(rgb_module, 'time', fake_time), \
                    patch.object(rgb_module, '_native_factory', lambda path: lambda: transport), \
                    contextlib.redirect_stdout(output):
                code = main(['preview', '--device-path', 'in-memory-only', '--profile', str(profile), '--seconds', '1'])
            result = json.loads(output.getvalue())
            self.assertEqual(code, 0)
            self.assertTrue(result['completed'])
            self.assertEqual(result['frames_submitted'], 20)
            self.assertTrue(result['disable_submitted'])

    def test_wrong_version_malformed_and_unrelated_reply_stop_before_caps(self):
        bad_padding = bytearray(version_response()); bad_padding[-1] = 1
        bad_checksum = bytearray(version_response()); bad_checksum[11] ^= 1
        for response in (version_response((1, 0, 6)), version_response(profile=0),
                         bytes(bad_padding), bytes(bad_checksum), bytes(64),
                         wrap_hid_output(build_capability_response())):
            with self.subTest(response=response.hex()):
                session, transport, _, _ = self.setup_session([response])
                result = session.preview(initial_test_profile(), 1)
                self.assertFalse(result["completed"])
                self.assertEqual(transport.writes, [VERSION_QUERY])
                self.assertEqual(transport.closes, 1)
                self.assertFalse(result["disable_attempted"])

    def test_probe_skips_only_valid_bounded_parameter_notifications(self):
        replies = [parameter_notification(), version_response(), parameter_notification(0x2035),
                   wrap_hid_output(build_capability_response())]
        session, transport, _, _ = self.setup_session(replies)
        result = session.probe()
        self.assertTrue(result["completed"])
        self.assertEqual(len(result["ignored_status_reports"]), 2)
        self.assertEqual([kind(x) for x in transport.writes], ["version", "capabilities"])
        self.assertEqual(result["frames_attempted"], 0)
        self.assertFalse(result["disable_attempted"])

    def test_bad_unknown_or_too_many_notifications_still_fail_closed(self):
        damaged = bytearray(parameter_notification()); damaged[10] ^= 1
        for replies in ([bytes(damaged)], [parameter_notification(0x2038)],
                        [parameter_notification()] * 129):
            with self.subTest(replies=len(replies)):
                session, transport, _, _ = self.setup_session(replies)
                result = session.probe()
                self.assertFalse(result["completed"])
                self.assertEqual(transport.writes, [VERSION_QUERY])
                self.assertEqual(result["frames_attempted"], 0)
                self.assertLessEqual(len(result["ignored_status_reports"]), 128)
                self.assertEqual(transport.closes, 1)

    def test_capability_timeout_or_wrong_response_never_sends_frame_or_disable(self):
        wrong_caps = bytearray(wrap_hid_output(build_capability_response())); wrong_caps[6] ^= 1
        bad_padding = bytearray(wrap_hid_output(build_capability_response())); bad_padding[-1] = 1
        for response in (TimeoutError("No CAPS"), bytes(wrong_caps), bytes(bad_padding), version_response()):
            with self.subTest(response=str(response)):
                session, transport, _, _ = self.setup_session([version_response(), response])
                result = session.preview(initial_test_profile(), 1)
                self.assertEqual([kind(x) for x in transport.writes], ["version", "capabilities"])
                self.assertFalse(result["capability_response_verified"])
                self.assertFalse(result["disable_attempted"])
                self.assertEqual(transport.closes, 1)

    def test_preview_twenty_fps_raw_colors_and_one_disable(self):
        session, transport, _, _ = self.setup_session()
        result = session.preview(initial_test_profile(), 1)
        self.assertTrue(result["completed"])
        self.assertEqual(result["frames_submitted"], 20)
        self.assertTrue(result["disable_submitted"])
        self.assertEqual([kind(x) for x in transport.writes],
                         ["version", "capabilities"] + ["frame"] * 20 + ["disable"])
        for report in transport.writes[2:-1]:
            colors = decode_request(unwrap_hid_report(report))["rgb"]
            self.assertEqual(colors, [[0, 136, 255]] * 3 + [[123, 44, 255]] * 3)
        self.assertTrue(all(b - a >= 0.05 - 1e-12 for a, b in zip(transport.frame_times, transport.frame_times[1:])))
        self.assertLess(transport.frame_times[-1], 1)
        self.assertFalse(result["brightness_managed"])
        self.assertFalse(result["stock_brightness_read"])
        self.assertEqual(transport.closes, 1)

    def test_sixty_second_frame_bound_and_slow_writes_never_catch_up(self):
        session, transport, _, _ = self.setup_session()
        result = session.preview(initial_test_profile(), 60)
        self.assertTrue(result["completed"])
        self.assertLessEqual(result["frames_submitted"], 1200)
        self.assertTrue(all(x < 60 for x in transport.frame_times))
        session, transport, _, _ = self.setup_session(frame_latency=0.08)
        result = session.preview(initial_test_profile(), 0.31)
        self.assertTrue(result["completed"])
        self.assertEqual(result["frames_submitted"], 3)
        self.assertTrue(all(b - a >= 0.13 - 1e-12 for a, b in zip(transport.frame_times, transport.frame_times[1:])))
        self.assertTrue(all(x < 0.31 for x in transport.frame_times))

    def test_io_failure_closes_without_extra_disable_or_retries(self):
        session, transport, _, _ = self.setup_session(fail_kind="frame", fail_frame=2)
        result = session.preview(initial_test_profile(), 1)
        self.assertFalse(result["completed"])
        self.assertEqual(result["frames_submitted"], 1)
        self.assertEqual(result["frames_attempted"], 2)
        self.assertEqual([kind(x) for x in transport.writes], ["version", "capabilities", "frame", "frame"])
        self.assertFalse(result["disable_attempted"])
        self.assertTrue(result["timeout_fallback_expected_but_not_observed"])
        self.assertEqual((result["automatic_retries"], transport.closes), (0, 1))

    def test_disable_failure_is_attempted_once_then_close(self):
        session, transport, _, _ = self.setup_session(fail_kind="disable")
        result = session.preview(initial_test_profile(), 0.1)
        self.assertFalse(result["completed"])
        self.assertTrue(result["disable_attempted"])
        self.assertFalse(result["disable_submitted"])
        self.assertEqual([kind(x) for x in transport.writes].count("disable"), 1)
        self.assertEqual(transport.closes, 1)
        self.assertTrue(result["timeout_fallback_expected_but_not_observed"])

    def test_invalid_inputs_rejected_before_factory(self):
        session, transport, _, calls = self.setup_session()
        for value in (True, False, 0, -1, 60.01, float("inf"), float("nan"), "10"):
            with self.subTest(duration=value), self.assertRaises(RgbSessionError):
                session.preview(initial_test_profile(), value)
        for profile in (None, Profile(), Profile(mode=8, brightness=50)):
            with self.assertRaises(RgbSessionError):
                session.preview(profile, 1)
        self.assertEqual((calls, transport.opens, transport.writes), ([], 0, []))

    def test_interrupt_during_disable_still_closes_without_retry(self):
        session, transport, _, _ = self.setup_session()
        original_write = transport.write_report

        def interrupted_disable(report):
            if kind(report) == "disable":
                transport.writes.append(report)
                raise KeyboardInterrupt()
            original_write(report)

        transport.write_report = interrupted_disable
        result = session.preview(initial_test_profile(), 0.1)
        self.assertFalse(result["completed"])
        self.assertTrue(result["interrupted"])
        self.assertEqual([kind(x) for x in transport.writes].count("disable"), 1)
        self.assertEqual(transport.closes, 1)
        self.assertTrue(result["timeout_fallback_expected_but_not_observed"])

    def test_local_clock_failure_after_frame_disables_once(self):
        session, transport, clock, _ = self.setup_session()
        session._sleep = lambda seconds: None
        result = session.preview(initial_test_profile(), 1)
        self.assertFalse(result["completed"])
        self.assertEqual(result["frames_submitted"], 1)
        self.assertTrue(result["disable_submitted"])
        self.assertEqual([kind(x) for x in transport.writes].count("disable"), 1)
        self.assertEqual(transport.closes, 1)

    def test_interrupt_after_frame_disables_once_and_close_error_reported(self):
        session, transport, _, _ = self.setup_session()

        def interrupt(seconds):
            raise KeyboardInterrupt()

        session._sleep = interrupt
        result = session.preview(initial_test_profile(), 1)
        self.assertFalse(result["completed"])
        self.assertTrue(result["interrupted"])
        self.assertTrue(result["disable_submitted"])
        self.assertEqual(transport.closes, 1)
        session, transport, _, _ = self.setup_session(close_error=True)
        result = session.probe()
        self.assertFalse(result["completed"])
        self.assertIn("close_error", result)
        self.assertEqual(transport.closes, 1)

    def test_cli_bad_path_does_not_import_adapter(self):
        before = {name for name in sys.modules if name.endswith("windows_hid")}
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(main(["probe", "--device-path", "not-a-device"]), 2)
        self.assertEqual({name for name in sys.modules if name.endswith("windows_hid")}, before)


if __name__ == "__main__":
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(RgbSessionTests))
    report = {"scope": "IN-MEMORY RGB CONTROLLER CHECKS ONLY; no native adapter or device",
              "passed": result.wasSuccessful() and not result.skipped,
              "tests_run": result.testsRun, "skipped": len(result.skipped),
              "device_io": False,
              "native_adapter_imported": any(name.endswith("windows_hid") for name in sys.modules),
              "firmware_installed": False, "log": stream.getvalue()}
    Path(__file__).with_name("rgb-session-tests.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(stream.getvalue())
    print(json.dumps({key: value for key, value in report.items() if key != "log"}, indent=2))
    raise SystemExit(0 if report["passed"] else 1)
