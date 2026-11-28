"""Memory-only regression for telemetry queued before one version/CAPS reply."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from host.device_controller import DeviceController
from host.protocol import build_capability_response, checksum16, wrap_hid_output
from host.rgb_session import RgbSession, VERSION_QUERY, initial_test_profile
from host.rgb_worker import LiveRgbWorker


def version_response():
    prefix = bytes.fromhex("C4 0B 00 00 7A 01 02 09 89")
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def notification(register=0x2034):
    prefix = bytes.fromhex("C4 0B 00 00 03") + register.to_bytes(2, "little") + b"\x33\x06"
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


class Clock:
    def __init__(self):
        self.value = 0.0

    def now(self):
        return self.value

    def wait(self, seconds):
        self.value += seconds
        return False


class Transport:
    mock_only = True

    def __init__(self, clock, queued, delays=()):
        self.clock, self.queued, self.delays = clock, queued, iter(delays)
        self.replies, self.writes, self.timeouts = [], [], []
        self.closed = False
        self.stop = lambda: None

    def open(self):
        pass

    def write_report(self, report):
        command = "version" if report == VERSION_QUERY else {
            0: "capabilities", 1: "frame", 2: "disable"}[report[11]]
        self.writes.append(command)
        if command in ("version", "capabilities"):
            expected = version_response() if command == "version" else wrap_hid_output(build_capability_response())
            self.replies.extend([*self.queued.get(command, ()), expected])
        elif command == "frame":
            self.stop()

    def read_report(self, timeout_ms):
        self.timeouts.append(timeout_ms)
        # Deliberately allow a late completion to check the absolute deadline
        # after read as well as the remaining-time timeout passed to a driver.
        self.clock.value += next(self.delays, 0)
        return self.replies.pop(0)

    def close(self):
        self.closed = True


class HandshakeNotificationsTests(unittest.TestCase):
    OWNERS = ("session", "worker", "controller")

    def run_owner(self, owner, queued, delays=()):
        clock = Clock()
        transport = Transport(clock, queued, delays)
        if owner == "session":
            result = RgbSession(lambda: transport, monotonic=clock.now, sleep=clock.wait).probe()
            success = result["completed"]
            ignored = len(result["ignored_status_reports"])
        else:
            cls = LiveRgbWorker if owner == "worker" else DeviceController
            worker = cls(lambda: transport, initial_test_profile(), perf_counter=clock.now, wait=clock.wait)
            transport.stop = lambda: worker.stop(0)
            self.assertTrue(worker.start())
            self.assertTrue(worker.stop(0) if transport.closed else self.join_owner(worker))
            result = worker.snapshot()
            success = result["capability_response_verified"] and result["frames_submitted"] == 1
            ignored = result["ignored_status_reports"]
        self.assertTrue(transport.closed)
        self.assertFalse(any(name.endswith("windows_hid") for name in sys.modules))
        return success, result, ignored, transport, clock

    @staticmethod
    def join_owner(worker):
        # Join the memory owner without requesting stop before its first frame.
        worker._thread.join(2)
        return not worker._thread.is_alive()

    def test_128_exact_notifications_before_each_reply_succeed_without_resends(self):
        burst = [notification(0x2034 if index % 2 == 0 else 0x2035) for index in range(128)]
        for owner in self.OWNERS:
            with self.subTest(owner=owner):
                success, result, ignored, transport, _ = self.run_owner(owner, {"version": burst, "capabilities": burst})
                self.assertTrue(success, result.get("error"))
                self.assertEqual(ignored, 256)
                self.assertEqual(transport.writes.count("version"), 1)
                self.assertEqual(transport.writes.count("capabilities"), 1)
                self.assertTrue(all(0 < timeout <= 1000 for timeout in transport.timeouts))

    def test_129_notifications_fail_closed_at_each_gate_without_resends(self):
        for owner in self.OWNERS:
            for gate in ("version", "capabilities"):
                with self.subTest(owner=owner, gate=gate):
                    success, result, ignored, transport, _ = self.run_owner(owner, {gate: [notification()] * 129})
                    self.assertFalse(success)
                    self.assertIn("Too many pending2034/2035", result["error"])
                    self.assertEqual(ignored, 128)
                    self.assertEqual(transport.writes, ["version"] if gate == "version" else ["version", "capabilities"])

    def test_crc_padding_unknown_register_and_route_are_never_ignored(self):
        crc = bytearray(notification()); crc[10] ^= 1
        padding = bytearray(notification()); padding[-1] = 1
        route = bytearray(notification()); route[4] = 1
        for owner in self.OWNERS:
            for malformed in (bytes(crc), bytes(padding), notification(0x2038), bytes(route)):
                with self.subTest(owner=owner, malformed=malformed.hex()):
                    success, result, ignored, transport, _ = self.run_owner(owner, {"version": [malformed]})
                    self.assertFalse(success)
                    self.assertEqual(ignored, 0)
                    self.assertEqual(transport.writes, ["version"])

    def test_remaining_timeouts_and_absolute_deadline_apply_to_each_gate(self):
        for owner in self.OWNERS:
            for gate in ("version", "capabilities"):
                with self.subTest(owner=owner, gate=gate):
                    # Before read4 only0.3s remains, then the late reply must
                    # be rejected even though far fewer than128 were drained.
                    delays = ([0] if gate == "capabilities" else []) + [0.4] * 4
                    success, result, ignored, transport, clock = self.run_owner(
                        owner, {gate: [notification()] * 3}, delays)
                    self.assertFalse(success)
                    self.assertIn("Handshake reply deadline expired", result["error"])
                    self.assertEqual(ignored, 3)
                    self.assertAlmostEqual(clock.value, 1.6)
                    timeouts = transport.timeouts[-4:]
                    self.assertEqual(timeouts[:2], [1000, 1000])
                    self.assertTrue(699 <= timeouts[2] <= 701)
                    self.assertTrue(299 <= timeouts[3] <= 301)
                    self.assertEqual(transport.writes, ["version"] if gate == "version" else ["version", "capabilities"])


if __name__ == "__main__":
    unittest.main()
