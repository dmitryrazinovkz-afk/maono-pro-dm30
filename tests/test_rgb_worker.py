"""Memory-only worker lifecycle/scheduler checks; no native adapter or device."""
from pathlib import Path
import io
import json
import sys
import threading
import unittest

PROJECT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PROJECT))
from host.effects import render_preview_rgb
from host.profiles import Profile
from host.protocol import (build_capability_response, checksum16, decode_request,
                           unwrap_hid_report, wrap_hid_output)
from host.rgb_session import VERSION_QUERY, initial_test_profile
from host.rgb_worker import LiveRgbWorker


def version_response(version=(1, 2, 9)):
    prefix = bytes((0xC4, 11, 0, 0, 0x7A, *version, 0x89))
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def notification():
    prefix = bytes.fromhex("C4 0B 00 00 03 34 20 33 06")
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def kind(report):
    return "version" if report == VERSION_QUERY else decode_request(unwrap_hid_report(report))["command"]


class Clock:
    def __init__(self):
        self.value = 0.0

    def now(self):
        return self.value

    def wait(self, seconds):
        self.value += seconds
        return False


class MemoryTransport:
    mock_only = True

    def __init__(self, clock, replies=None, *, fail_kind=None, fail_frame=1,
                 latency=0, close_error=False):
        self.clock = clock
        self.replies = list(replies if replies is not None else
                            [version_response(), wrap_hid_output(build_capability_response())])
        self.fail_kind, self.fail_frame = fail_kind, fail_frame
        self.latency, self.close_error = latency, close_error
        self.writes, self.calls, self.frame_times = [], [], []
        self.opens = self.closes = self.frames = 0
        self.on_open = self.on_frame = None
        self.closed = threading.Event()

    def mark(self, operation):
        self.calls.append((operation, threading.get_ident()))

    def open(self):
        self.mark("open")
        self.opens += 1
        if self.on_open:
            self.on_open()

    def write_report(self, report):
        self.mark("write")
        command = kind(report)
        self.writes.append(report)
        if command == "frame":
            self.frames += 1
            self.frame_times.append(self.clock.now())
        if command == self.fail_kind and (command != "frame" or self.frames == self.fail_frame):
            raise OSError("Injected native write failure")
        if command == "frame":
            self.clock.value += self.latency
            if self.on_frame:
                self.on_frame(self.frames)

    def read_report(self, timeout_ms):
        self.mark("read")
        assert timeout_ms == 1000
        if not self.replies:
            raise TimeoutError("Injected missing reply")
        reply = self.replies.pop(0)
        if isinstance(reply, BaseException):
            raise reply
        return reply

    def close(self):
        self.mark("close")
        self.closes += 1
        self.closed.set()
        if self.close_error:
            raise OSError("Injected close failure")


class LiveWorkerTests(unittest.TestCase):
    def make(self, *, profile=None, replies=None, wait=None, frames=3, **options):
        clock = Clock()
        transport = MemoryTransport(clock, replies, **options)
        factory_calls = []

        def factory():
            factory_calls.append(threading.get_ident())
            return transport

        worker = LiveRgbWorker(factory, profile or initial_test_profile(),
                               perf_counter=clock.now, wait=clock.wait if wait is None else wait)
        if frames:
            transport.on_frame = lambda count: worker.stop(0) if count == frames else None
        return worker, transport, clock, factory_calls

    def finish(self, worker, transport):
        self.assertTrue(transport.closed.wait(2), "Memory worker failed to close")
        self.assertTrue(worker.stop(2))
        return worker.snapshot()

    def test_import_and_construction_have_no_io_and_single_owner_lifecycle(self):
        worker, transport, _, calls = self.make()
        self.assertEqual((calls, transport.opens, transport.writes), ([], 0, []))
        self.assertFalse(any(name.endswith("windows_hid") for name in sys.modules))
        self.assertTrue(worker.start())
        state = self.finish(worker, transport)
        self.assertEqual(state["status"], "stopped")
        self.assertEqual(state["frames_submitted"], 3)
        self.assertTrue(state["disable_submitted"])
        self.assertEqual([kind(x) for x in transport.writes],
                         ["version", "capabilities", "frame", "frame", "frame", "disable"])
        owners = {ident for _, ident in transport.calls} | set(calls)
        self.assertEqual(len(owners), 1)
        self.assertNotIn(threading.get_ident(), owners)
        self.assertEqual((transport.opens, transport.closes), (1, 1))
        self.assertFalse(worker.start())
        self.assertTrue(worker.update(Profile(), 4))
        self.assertEqual(worker.snapshot()["revision"], 4)
        self.assertEqual(worker.snapshot()["frames_submitted"], 3)
        self.assertEqual((transport.opens, transport.closes), (1, 1))

    def test_exact_version_caps_gate_rejects_before_any_frame(self):
        for replies in ([version_response((1, 0, 6))], [bytes(64)],
                        [version_response(), bytes(64)],
                        [version_response(), TimeoutError("missing capabilities")]):
            with self.subTest(replies=replies):
                worker, transport, _, _ = self.make(replies=replies)
                worker.start()
                state = self.finish(worker, transport)
                self.assertEqual(state["status"], "error")
                self.assertEqual(state["frames_attempted"], 0)
                self.assertNotIn("disable", [kind(x) for x in transport.writes])

    def test_only_bounded_valid_notifications_are_skipped(self):
        worker, transport, _, _ = self.make(replies=[notification(), version_response(),
              notification(), wrap_hid_output(build_capability_response())])
        worker.start()
        state = self.finish(worker, transport)
        self.assertEqual(state["ignored_status_reports"], 2)
        self.assertTrue(state["capability_response_verified"])
        worker, transport, _, _ = self.make(replies=[notification()] * 129)
        worker.start()
        state = self.finish(worker, transport)
        self.assertEqual(state["status"], "error")
        self.assertEqual(state["ignored_status_reports"], 128)
        self.assertEqual([kind(x) for x in transport.writes], ["version"])

    def test_normal_pacing_and_slow_writes_do_not_catch_up(self):
        for latency in (0, 0.08):
            with self.subTest(latency=latency):
                worker, transport, _, _ = self.make(latency=latency, frames=5)
                worker.start()
                self.finish(worker, transport)
                gaps = [b - a for a, b in zip(transport.frame_times, transport.frame_times[1:])]
                self.assertTrue(all(gap >= 0.05 + latency - 1e-9 for gap in gaps))

    def test_latest_profile_replaces_atomically_and_ignores_stale_revision(self):
        worker, transport, _, _ = self.make(frames=0)
        newer = Profile(mode=8, color_a="#FF0000", color_b="#0000FF", brightness=40, effect="split")

        def on_frame(count):
            if count == 1:
                self.assertTrue(worker.update(newer, 2))
                self.assertFalse(worker.update(Profile(), 1))
                self.assertFalse(worker.update(Profile(), 2))
            if count == 2:
                worker.stop(0)

        transport.on_frame = on_frame
        worker.start()
        state = self.finish(worker, transport)
        self.assertEqual((state["revision"], state["applied_revision"]), (2, 2))
        frames = [decode_request(unwrap_hid_report(x))["rgb"] for x in transport.writes if kind(x) == "frame"]
        self.assertEqual(frames[1], render_preview_rgb(newer, 0.05))
        self.assertEqual(frames[1][0], [102, 0, 0])

    def test_all_stock_palette_and_custom_modes_use_only_private_frame_commands(self):
        for mode in range(9):
            with self.subTest(mode=mode):
                worker, transport, _, _ = self.make(profile=Profile(mode=mode), frames=1)
                worker.start()
                self.finish(worker, transport)
                frame = decode_request(unwrap_hid_report(transport.writes[2]))
                self.assertEqual(frame["rgb"], render_preview_rgb(Profile(mode=mode), 0))
                self.assertEqual([kind(x) for x in transport.writes], ["version", "capabilities", "frame", "disable"])

    def test_io_failure_does_not_send_disable_retry_or_reconnect(self):
        for failed_frame in (1, 2):
            with self.subTest(failed_frame=failed_frame):
                worker, transport, _, calls = self.make(fail_kind="frame", fail_frame=failed_frame)
                worker.start()
                state = self.finish(worker, transport)
                self.assertEqual(state["status"], "error")
                self.assertFalse(state["disable_attempted"])
                self.assertTrue(state["timeout_fallback_expected_but_not_observed"])
                self.assertEqual(len(calls), 1)
                self.assertNotIn("disable", [kind(x) for x in transport.writes])
                self.assertTrue(worker.update(Profile(), 5))
                self.assertEqual(worker.snapshot()["status"], "error")
                self.assertEqual((len(calls), transport.opens, transport.closes), (1, 1, 1))

    def test_local_clock_error_still_disables_once(self):
        worker, transport, _, _ = self.make(wait=lambda seconds: False, frames=0)
        worker.start()
        state = self.finish(worker, transport)
        self.assertEqual(state["status"], "error")
        self.assertIn("did not advance", state["error"])
        self.assertTrue(state["disable_submitted"])
        self.assertEqual([kind(x) for x in transport.writes].count("disable"), 1)

    def test_disable_and_close_errors_are_reported_without_second_attempt(self):
        for options in ({"fail_kind": "disable"}, {"close_error": True}):
            with self.subTest(options=options):
                worker, transport, _, _ = self.make(frames=1, **options)
                worker.start()
                state = self.finish(worker, transport)
                self.assertEqual(state["status"], "error")
                self.assertEqual([kind(x) for x in transport.writes].count("disable"), 1)
                self.assertEqual(transport.closes, 1)

    def test_stop_before_start_never_constructs_transport(self):
        worker, transport, _, calls = self.make()
        self.assertTrue(worker.stop())
        self.assertFalse(worker.start())
        self.assertEqual((calls, transport.opens), ([], 0))

    def test_stop_during_open_sends_no_probe_or_frame_and_closes_same_thread(self):
        worker, transport, _, _ = self.make()
        transport.on_open = lambda: worker.stop(0)
        worker.start()
        state = self.finish(worker, transport)
        self.assertEqual(state["status"], "stopped")
        self.assertEqual(transport.writes, [])
        self.assertFalse(state["disable_attempted"])

    def test_connected_status_only_after_first_frame_and_stop_timeout_is_honest(self):
        waiting, release = threading.Event(), threading.Event()

        def wait(seconds):
            waiting.set()
            release.wait(2)
            return False

        worker, transport, _, _ = self.make(wait=wait, frames=0)
        worker.start()
        try:
            self.assertTrue(waiting.wait(2))
            state = worker.snapshot()
            self.assertEqual(state["status"], "connected")
            self.assertEqual(state["frames_submitted"], 1)
            self.assertTrue(state["capability_response_verified"])
            self.assertFalse(worker.stop(0))
            self.assertEqual(worker.snapshot()["status"], "stopping")
        finally:
            release.set()
        state = self.finish(worker, transport)
        self.assertEqual(state["status"], "stopped")

    def test_update_and_snapshot_do_not_wait_on_blocking_native_open(self):
        opening, release = threading.Event(), threading.Event()
        worker, transport, _, _ = self.make(frames=1)

        def on_open():
            opening.set()
            release.wait(2)

        transport.on_open = on_open
        worker.start()
        try:
            self.assertTrue(opening.wait(2))
            self.assertEqual(worker.snapshot()["status"], "connecting")
            self.assertTrue(worker.update(Profile(mode=3), 1))
        finally:
            release.set()
        state = self.finish(worker, transport)
        self.assertEqual(state["applied_revision"], 1)

    def test_strict_validation_and_detached_snapshot(self):
        with self.assertRaises(TypeError):
            LiveRgbWorker(lambda: None, {})
        worker, _, _, _ = self.make()
        for revision in (True, -1, 1.0, "1"):
            with self.subTest(revision=revision), self.assertRaises(ValueError):
                worker.update(Profile(), revision)
        with self.assertRaises(TypeError):
            worker.update({}, 1)
        for timeout in (True, -1, 31, float("nan"), "3"):
            with self.subTest(timeout=timeout), self.assertRaises(ValueError):
                worker.stop(timeout)
        detached = worker.snapshot()
        detached["status"] = "fake"
        self.assertEqual(worker.snapshot()["status"], "stopped")
        json.dumps(worker.snapshot(), allow_nan=False)


if __name__ == "__main__":
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(LiveWorkerTests))
    report = {"scope": "IN-MEMORY persistent RGB worker checks only",
              "passed": result.wasSuccessful() and not result.skipped,
              "tests_run": result.testsRun, "skipped": len(result.skipped),
              "device_io": False,
              "native_adapter_imported": any(name.endswith("windows_hid") for name in sys.modules),
              "log": stream.getvalue()}
    Path(__file__).with_name("rgb-worker-tests.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(stream.getvalue())
    print(json.dumps({key: value for key, value in report.items() if key != "log"}, indent=2))
    raise SystemExit(0 if report["passed"] else 1)
