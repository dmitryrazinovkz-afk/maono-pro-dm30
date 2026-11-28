"""In-memory single-owner device settings/RGB checks. Never imports native HID."""
from pathlib import Path
import io
import json
import sys
import threading
import time
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from host.device_settings import (SETTINGS, SettingsError, SettingSpec,
                                   build_read_request, build_setting_request,
                                   parse_parameter_report, IDENTITY_REGISTERS,
                                   build_identity_read_request, decode_identity,
                                   build_factory_reset_request, decode_meter, parse_write_ack,
                                   PROCESSING_MODE_DEFAULTS)
from host.device_controller import DeviceController
from host.profiles import Profile
from host.protocol import build_capability_response, checksum16, wrap_hid_output
from host.rgb_session import VERSION_QUERY
from host.equalizer import (EQUALIZER_FIELDS, EQ_REGISTERS, GAIN_KEYS,
                            expected_equalizer_registers, build_equalizer_reports)


def reply(opcode, values):
    payload = b"".join(register.to_bytes(2, "little") + value.to_bytes(2, "little")
                       for register, value in values.items())
    prefix = bytes((0xC4, 7 + len(payload), 0, 0, opcode)) + payload
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def write_ack(status=0):
    prefix = bytes.fromhex("C4 09 00 00 02") + status.to_bytes(2, "little")
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def version_response(version=(1, 2, 9)):
    prefix = bytes((0xC4, 11, 0, 0, 0x7A, *version, 0x89))
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def packet_kind(report):
    if report == VERSION_QUERY:
        return "version"
    if report[5] in (3, 4):
        if report[5] == 3 and report[6:10] == bytes.fromhex("0A 10 01 00"):
            return "reset"
        return "set" if report[5] == 3 else "query"
    return {0: "capabilities", 1: "frame", 2: "disable"}[report[11]]


class MemoryTransport:
    mock_only = True

    def __init__(self, *, version=(1, 2, 9), bad_caps=False, fail=None,
                 mismatch=False, wrong_read_register=False, normalize_linkage=False,
                 notification_burst=0, read_delay=0, ack_status=0, ack_variant=None,
                 unexpected_read_ack=False, ack_failure_number=None):
        self.values = {spec.register: spec.encode(False if spec.kind == "bool" else spec.minimum)
                       for spec in SETTINGS.values() if not spec.read_only}
        self.values.update({0x2036: 1, 0x2037: 50, 0x2038: 6})
        self.values.update(expected_equalizer_registers({"eq_mode": 0, "eq_custom_enabled": False,
                                                       **{name: 0 for name in GAIN_KEYS}}))
        self.values.update(dict(zip((0x000B, 0x000C, 0x000D, 0x0010, 0x0011, 0x0012), (1, 2, 9, 7, 2, 0))))
        serial = b"DM30TEST00001\0"
        self.values.update({register: int.from_bytes(serial[2 * index:2 * index + 2], "little")
                            for index, register in enumerate(range(0x001E, 0x0025))})
        self.normalize_linkage = normalize_linkage
        self.notification_burst, self.read_delay = notification_burst, read_delay
        self.ack_status, self.ack_variant = ack_status, ack_variant
        self.ack_failure_number = ack_failure_number
        self.set_count = 0
        self.write_events = []
        self.unexpected_read_ack = unexpected_read_ack
        self.pending_ack = False
        self.version, self.bad_caps, self.fail = version, bad_caps, fail
        self.mismatch, self.wrong_read_register = mismatch, wrong_read_register
        self.writes, self.replies, self.operations = [], [], []
        self.closed = False
        self.query_count = 0
        self.frame_times = []
        self.read_gate = None

    def open(self):
        self.operations.append(("open", threading.get_ident()))

    def write_report(self, report):
        self.operations.append(("write", threading.get_ident()))
        kind = packet_kind(report)
        self.writes.append(report)
        self.write_events.append((kind, time.perf_counter(), report))
        if self.fail == kind:
            raise OSError("Injected device I/O failure")
        if kind == "version":
            self.replies.append(version_response(self.version))
        elif kind == "capabilities":
            self.replies.append(bytes(64) if self.bad_caps else wrap_hid_output(build_capability_response()))
        elif kind == "set":
            self.set_count += 1
            _, pairs = parse_parameter_report(report)
            if not self.mismatch:
                self.values.update(pairs)
                if self.normalize_linkage and 0x2039 in pairs:
                    self.values[0x2039] = pairs[0x2039] | 16
            # An exact parameter notification can precede the correlated read.
            self.replies.append(reply(3, pairs))
            fail_this_ack = self.ack_failure_number is None or self.set_count == self.ack_failure_number
            acknowledgement = bytearray(write_ack(self.ack_status if fail_this_ack else 0))
            if fail_this_ack and self.ack_variant == "padding": acknowledgement[-1] = 1
            elif fail_this_ack and self.ack_variant == "checksum": acknowledgement[9] ^= 1
            elif fail_this_ack and self.ack_variant == "missing": acknowledgement = None
            if acknowledgement is not None:
                self.replies.append(bytes(acknowledgement))
            self.pending_ack = True
        elif kind == "query":
            if self.pending_ack:
                raise AssertionError("A read query was sent before the setter ACK was consumed")
            self.query_count += 1
            size = int.from_bytes(report[2:4], "little")
            registers = [int.from_bytes(report[offset:offset + 2], "little")
                         for offset in range(6, size - 1, 2)]
            pairs = {register: self.values.get(register, 0) for register in registers}
            if self.wrong_read_register:
                pairs = {0x2089: 0}
            self.replies.extend(reply(3, {0x2034: 1500 + index}) for index in range(self.notification_burst))
            if self.unexpected_read_ack:
                self.replies.append(write_ack())
            self.replies.append(reply(4, pairs))
        elif kind == "frame":
            self.frame_times.append(time.perf_counter())

    def read_report(self, timeout_ms):
        self.operations.append(("read", threading.get_ident()))
        if self.read_gate is not None and self.query_count:
            self.read_gate.wait(2)
        if self.read_delay and self.query_count:
            time.sleep(self.read_delay)
        if not self.replies:
            raise TimeoutError("Missing in-memory response")
        report = self.replies.pop(0)
        if report[5] == 2:
            self.pending_ack = False
        return report

    def close(self):
        self.operations.append(("close", threading.get_ident()))
        self.closed = True


def wait_for(predicate, timeout=2):
    deadline = time.perf_counter() + timeout
    while not predicate():
        if time.perf_counter() >= deadline:
            raise AssertionError("Timed out waiting for in-memory controller")
        time.sleep(0.001)


class DeviceControllerTests(unittest.TestCase):
    def setUp(self):
        self.controllers = []

    def tearDown(self):
        for controller in self.controllers:
            controller.stop(2)

    def make(self, **options):
        transport = MemoryTransport(**options)
        controller = DeviceController(lambda: transport, Profile(mode=8, effect="split"))
        self.controllers.append(controller)
        return controller, transport

    def ready(self, controller):
        controller.start()
        wait_for(lambda: controller.settings_snapshot()["ready"] or controller.snapshot()["status"] == "error")
        self.assertTrue(controller.settings_snapshot()["ready"], controller.snapshot())

    def test_codec_allowlist_bounds_and_types_prevent_nonordinary_commands(self):
        for name, value in (("reset", 1), ("firmware", 1), (0x100A, 1),
                            ("rgb_brightness", True), ("rgb_brightness", -1),
                            ("rgb_brightness", 101), ("rgb_enabled", 1), ("rgb_mode", 8)):
            with self.subTest(name=name, value=value), self.assertRaises(SettingsError):
                build_setting_request(name, value)
        for registers in ([0x100A], [0x003D], [0x3000], [0x2037, 0x2037], []):
            with self.assertRaises(SettingsError):
                build_read_request(registers)
        self.assertEqual(parse_parameter_report(build_setting_request("rgb_brightness", 50)), (3, {0x2037: 50}))

    def test_signed_scaled_enum_spec_and_strict_packet_validation(self):
        signed = SettingSpec("threshold", 0x2070, -40, 0, signed=True)
        self.assertEqual(signed.encode(-20), 65516)
        self.assertEqual(signed.decode(65516), -20)
        scaled = SettingSpec("percent", 0x2022, 0, 100, scale_numerator=63, scale_denominator=100)
        self.assertEqual(scaled.encode(80), 50)
        self.assertEqual(scaled.decode(50), 79)
        enum = SettingSpec("preset", 0x203A, 0, 4, choices=(0, 2, 4))
        with self.assertRaises(SettingsError):
            enum.encode(3)
        for modification in ("padding", "checksum", "route", "opcode", "duplicate"):
            report = bytearray(reply(4, {0x2037: 50}))
            if modification == "padding": report[-1] = 1
            elif modification == "checksum": report[11] ^= 1
            elif modification == "route": report[4] = 1
            elif modification == "opcode": report[5] = 5
            else:
                prefix = bytes.fromhex("C4 0F 00 00 04 37 20 32 00 37 20 32 00")
                packet = prefix + checksum16(prefix).to_bytes(2, "little")
                report = bytearray(b"\x4B" + packet + bytes(63 - len(packet)))
            with self.subTest(modification=modification), self.assertRaises(SettingsError):
                parse_parameter_report(bytes(report))

    def test_initial_snapshot_is_readonly_and_every_native_call_has_one_owner(self):
        controller, transport = self.make()
        self.ready(controller)
        self.assertTrue(controller.stop(2))
        kinds = [packet_kind(report) for report in transport.writes]
        self.assertEqual(kinds[:3], ["version", "capabilities", "frame"])
        self.assertIn("query", kinds)
        self.assertNotIn("set", kinds)
        self.assertEqual(kinds.count("disable"), 1)
        owners = {identifier for operation, identifier in transport.operations}
        self.assertEqual(len(owners), 1)
        self.assertNotIn(threading.get_ident(), owners)
        self.assertTrue(transport.closed)

    def test_setter_waits_for_initial_snapshot_and_never_runs_on_calling_thread(self):
        controller, transport = self.make()
        with self.assertRaises(SettingsError):
            controller.submit_setting("rgb_brightness", 75)
        transport.read_gate = threading.Event()
        controller.start()
        wait_for(lambda: transport.query_count > 0)
        with self.assertRaises(SettingsError):
            controller.submit_setting("rgb_brightness", 75)
        transport.read_gate.set()
        wait_for(lambda: controller.settings_snapshot()["ready"])
        identifier = controller.submit_setting("rgb_brightness", 75)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual(job["status"], "applied")
        self.assertTrue(job["write_submitted"])
        self.assertTrue(job["ack_verified"])
        self.assertTrue(job["readback_verified"])
        self.assertFalse(job["device_state_uncertain"])
        self.assertEqual(controller.settings_snapshot()["settings"]["rgb_brightness"], 75)
        self.assertEqual(controller.snapshot()["setting_writes_submitted"], 1)
        self.assertEqual(len({identifier for operation, identifier in transport.operations}), 1)

    def test_version_or_capability_failure_never_sends_rgb_query_set_or_disable(self):
        for options in ({"version": (1, 0, 6)}, {"bad_caps": True}):
            controller, transport = self.make(**options)
            controller.start()
            wait_for(lambda: controller.snapshot()["status"] == "error")
            self.assertTrue(controller.stop(2))
            kinds = [packet_kind(report) for report in transport.writes]
            self.assertFalse(set(kinds) & {"frame", "query", "set", "disable"})
            self.assertTrue(transport.closed)

    def test_readback_mismatch_reports_actual_value_without_retry(self):
        controller, transport = self.make(mismatch=True)
        self.ready(controller)
        identifier = controller.submit_setting("rgb_brightness", 75)
        wait_for(lambda: controller.command_status(identifier)["status"] == "mismatch")
        job = controller.command_status(identifier)
        self.assertEqual((job["actual"], job["expected_raw"], job["actual_raw"]), (50, 75, 50))
        self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 1)
        self.assertEqual(controller.snapshot()["status"], "connected")

    def test_wrong_read_response_fails_closed_after_frame_and_disables_once(self):
        controller, transport = self.make(wrong_read_register=True)
        controller.start()
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        self.assertFalse(controller.settings_snapshot()["ready"])
        self.assertIn("does not match", controller.snapshot()["error"])
        self.assertEqual([packet_kind(report) for report in transport.writes].count("disable"), 1)

    def test_io_failure_does_not_send_disable_or_retry_and_finishes_pending_job(self):
        controller, transport = self.make()
        self.ready(controller)
        transport.fail = "set"
        identifier = controller.submit_setting("rgb_brightness", 75)
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        self.assertEqual(controller.command_status(identifier)["status"], "error")
        self.assertTrue(controller.command_status(identifier)["device_state_uncertain"])
        self.assertIsNone(controller.settings_snapshot()["settings"]["rgb_brightness"])
        self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 1)
        self.assertNotIn("disable", [packet_kind(report) for report in transport.writes])
        self.assertEqual(controller.snapshot()["automatic_retries"], 0)

    def test_refresh_and_snapshot_are_detached_and_do_not_write_parameters(self):
        controller, transport = self.make()
        self.ready(controller)
        initial_queries = transport.query_count
        identifier = controller.refresh_settings()
        wait_for(lambda: controller.command_status(identifier)["status"] == "applied")
        self.assertGreater(transport.query_count, initial_queries)
        state = controller.settings_snapshot()
        state["settings"].clear()
        self.assertTrue(controller.settings_snapshot()["settings"])
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_rgb_remains_paced_and_updates_profile_without_any_normal_setter(self):
        controller, transport = self.make()
        self.ready(controller)
        self.assertTrue(controller.update(Profile(mode=8, effect="gradient", brightness=75), 1))
        wait_for(lambda: len(transport.frame_times) >= 4)
        self.assertTrue(all(right - left >= 0.048 for left, right in zip(transport.frame_times, transport.frame_times[1:])))
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_readonly_poll_observes_physical_knob_without_reapplying_settings(self):
        transport = MemoryTransport()
        controller = DeviceController(lambda: transport, Profile(mode=8), refresh_interval=0.25)
        self.controllers.append(controller)
        self.ready(controller)
        transport.values[0x2023] = 81  # Simulate changing the physical gain knob.
        wait_for(lambda: controller.settings_snapshot()["settings"]["gain"] == 81)
        self.assertGreaterEqual(len(transport.frame_times), 3)
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_unmapped_saved_custom_eq_value_is_retained_without_default_write(self):
        controller, transport = self.make()
        transport.values[0x2025] = 0x55
        self.ready(controller)
        state = controller.settings_snapshot()
        self.assertIsNone(state["settings"]["eq_preset"])
        self.assertEqual(state["raw_values"]["2025"], 0x55)
        self.assertIn("eq_preset", state["value_errors"])
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_monitoring_and_linkage_use_audited_wire_values_and_readback_aliases(self):
        self.assertEqual(parse_parameter_report(build_setting_request("monitor", True)), (3, {0x2031: 2000}))
        self.assertEqual(parse_parameter_report(build_setting_request("monitor", False)), (3, {0x2031: 3000}))
        controller, transport = self.make(normalize_linkage=True)
        self.ready(controller)
        identifier = controller.submit_setting("lighting_linkage", True)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual((job["status"], job["expected_raw"], job["actual_raw"], job["actual"]),
                         ("applied", 1, 17, True))
        self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 1)

    def test_identity_queries_are_readonly_fixed_whitelist_and_decode_actual_schema(self):
        for registers in ([0x003D], [0x100A], [0x0000], [0x2031], [0x000B, 0x000B]):
            with self.assertRaises(SettingsError):
                build_identity_read_request(registers)
        controller, transport = self.make()
        self.ready(controller)
        wait_for(lambda: bool(controller.settings_snapshot()["identity"]))
        self.assertEqual(controller.settings_snapshot()["identity"],
                         {"model": "DM30", "mcu_version": "1.2.9", "dsp_version": "7.2.0",
                          "serial_number": "DM30TEST00001"})
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_meter_backlog_is_bounded_correlated_and_keeps_rgb_alive_without_query_retry(self):
        controller, transport = self.make(notification_burst=40, read_delay=0.002)
        self.ready(controller)
        wait_for(lambda: bool(controller.settings_snapshot()["identity"]))
        expected_queries = (len(set([spec.register for spec in SETTINGS.values()]) | set(EQ_REGISTERS)) + 11) // 12 + 2
        self.assertGreaterEqual(controller.snapshot()["ignored_status_reports"], 40 * expected_queries)
        self.assertEqual(transport.query_count, expected_queries)
        self.assertGreater(len(transport.frame_times), 3)
        self.assertTrue(all(right - left < 0.2 for left, right in zip(transport.frame_times, transport.frame_times[1:])))
        self.assertLessEqual(len(controller.snapshot()["last_parameter_notifications"]), 4)
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_excessive_meter_backlog_stops_without_repeating_query(self):
        controller, transport = self.make(notification_burst=140)
        controller.start()
        wait_for(lambda: controller.snapshot()["status"] == "error")
        controller.stop(2)
        self.assertIn("Too many parameter notifications", controller.snapshot()["error"])
        self.assertEqual(transport.query_count, 1)
        self.assertEqual([packet_kind(report) for report in transport.writes].count("disable"), 1)

    def test_meter_drain_has_overall_reply_deadline_even_below_count_limit(self):
        clock = [0.0]
        transport = MemoryTransport(notification_burst=100)
        ordinary_read = transport.read_report

        def delayed_read(timeout_ms):
            self.assertGreater(timeout_ms, 0)
            clock[0] += 0.03
            return ordinary_read(timeout_ms)

        transport.read_report = delayed_read
        controller = DeviceController(lambda: transport, Profile(mode=8), perf_counter=lambda: clock[0])
        self.controllers.append(controller)
        controller.start()
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        self.assertIn("reply deadline expired", controller.snapshot()["error"])
        self.assertLess(controller.snapshot()["ignored_status_reports"], 128)
        self.assertEqual(transport.query_count, 1)
        self.assertEqual([packet_kind(report) for report in transport.writes].count("disable"), 1)

    def test_level_toggle_polarity_and_vendor_meter_scale(self):
        self.assertEqual(parse_parameter_report(build_setting_request("level_show", True)), (3, {0x2089: 0}))
        self.assertEqual(parse_parameter_report(build_setting_request("level_show", False)), (3, {0x2089: 1}))
        self.assertTrue(SETTINGS["level_show"].decode(0))
        self.assertFalse(SETTINGS["level_show"].decode(1))
        self.assertEqual(decode_meter(2000)["level_db"], 0)
        self.assertEqual(decode_meter(2000)["normalized"], 1)
        self.assertEqual(decode_meter(1650)["level_db"], -35)
        self.assertEqual(decode_meter(1650)["normalized"], 0)
        self.assertEqual(decode_meter(1700)["normalized"], 5 / 35)
        self.assertEqual(decode_meter(1587)["level_db"], -41.3)
        for invalid in (True, -1, 65536, 1.5):
            with self.assertRaises(SettingsError):
                decode_meter(invalid)

    def test_factory_reset_requires_exact_confirmation_and_is_not_a_named_setting(self):
        controller, transport = self.make()
        for confirmation in (False, None, 1, "yes"):
            with self.assertRaises(SettingsError):
                controller.submit_factory_reset(confirmed=confirmation)
        with self.assertRaises(SettingsError):
            controller.submit_factory_reset(confirmed=True)  # Not connected/read yet.
        with self.assertRaises(SettingsError):
            build_setting_request("factory_reset", True)
        self.assertEqual(transport.writes, [])
        report = build_factory_reset_request(confirmed=True)
        self.assertEqual(report[:10], bytes.fromhex("4B C4 0B 00 00 03 0A 10 01 00"))
        self.assertEqual(len(report), 64)
        self.assertEqual(int.from_bytes(report[10:12], "little"), checksum16(report[1:10]))

    def test_confirmed_factory_reset_disables_once_then_only_reset_and_close(self):
        controller, transport = self.make()
        self.ready(controller)
        identifier = controller.submit_factory_reset(confirmed=True)
        wait_for(lambda: controller.snapshot()["closed"])
        self.assertTrue(controller.stop(2))
        kinds = [packet_kind(report) for report in transport.writes]
        self.assertEqual(kinds[-2:], ["disable", "reset"])
        self.assertEqual(kinds.count("disable"), 1)
        self.assertEqual(kinds.count("reset"), 1)
        self.assertNotIn("set", kinds)
        job = controller.command_status(identifier)
        self.assertEqual(job["status"], "submitted")
        self.assertTrue(job["requires_reconnect"])
        self.assertFalse(job["completion_verified"])
        self.assertTrue(controller.snapshot()["requires_reconnect"])
        self.assertFalse(controller.settings_snapshot()["ready"])

    def test_failed_disable_prevents_factory_reset_and_no_reset_retry(self):
        controller, transport = self.make()
        self.ready(controller)
        transport.fail = "disable"
        identifier = controller.submit_factory_reset(confirmed=True)
        wait_for(lambda: controller.snapshot()["closed"])
        self.assertEqual(controller.command_status(identifier)["status"], "error")
        self.assertNotIn("reset", [packet_kind(report) for report in transport.writes])
        self.assertEqual([packet_kind(report) for report in transport.writes].count("disable"), 1)

    def test_actual_short_write_ack_and_reject_negative_malformed_or_other_phase(self):
        actual = bytes.fromhex("4B C4 09 00 00 02 00 00 31 FF") + bytes(54)
        self.assertEqual(parse_write_ack(actual), 0)
        for value in (write_ack(1), reply(3, {0x2037: 50}), bytes(64), actual[:-1]):
            with self.assertRaises(SettingsError):
                parse_write_ack(value)
        for position in (4, 5, 9, 63):
            bad = bytearray(actual)
            bad[position] ^= 1
            with self.assertRaises(SettingsError):
                parse_write_ack(bytes(bad))

    def test_failed_ack_never_sends_readback_or_retries_and_invalidates_old_cache(self):
        for options in ({"ack_status": 1}, {"ack_variant": "padding"},
                        {"ack_variant": "checksum"}, {"ack_variant": "missing"}):
            controller, transport = self.make(**options)
            self.ready(controller)
            wait_for(lambda: bool(controller.settings_snapshot()["identity"]))
            queries_before = transport.query_count
            identifier = controller.submit_setting("gain", 79)
            wait_for(lambda: controller.snapshot()["status"] == "error")
            self.assertTrue(controller.stop(2))
            job = controller.command_status(identifier)
            self.assertEqual(job["status"], "error")
            self.assertTrue(job["write_attempted"])
            self.assertTrue(job["write_submitted"])
            self.assertFalse(job["ack_verified"])
            self.assertFalse(job["readback_verified"])
            self.assertTrue(job["device_state_uncertain"])
            self.assertIsNone(controller.settings_snapshot()["settings"]["gain"])
            self.assertNotIn("2023", controller.settings_snapshot()["raw_values"])
            self.assertEqual(transport.query_count, queries_before)
            self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 1)

    def test_unsolicited_short_ack_is_rejected_during_readonly_query(self):
        controller, transport = self.make(unexpected_read_ack=True)
        controller.start()
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        self.assertFalse(controller.settings_snapshot()["ready"])
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_equalizer_apply_requires_all_fields_and_prior_full_read(self):
        controller, transport = self.make()
        requested = {"eq_mode": 0, "eq_custom_enabled": True, **{name: 0 for name in GAIN_KEYS}}
        with self.assertRaises(SettingsError):
            controller.submit_equalizer(requested)
        self.ready(controller)
        for invalid in ({}, {**requested, "eq3_100": 121}, {**requested, "eq_custom_enabled": 1},
                        {**requested, "unknown": 1}):
            with self.assertRaises(ValueError):
                controller.submit_equalizer(invalid)
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])

    def test_equalizer_two_ack_phases_keep_rgb_and_verify_exact_full_readback(self):
        controller, transport = self.make()
        self.ready(controller)
        requested = {"eq_mode": 1, "eq_custom_enabled": True,
                     **{name: -120 + index * 20 for index, name in enumerate(GAIN_KEYS)}}
        untouched = {register: 987 for register in (0x203F, 0x2040, 0x2042, 0x2044, 0x206F)}
        transport.values.update(untouched)
        identifier = controller.submit_equalizer(requested)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual(job["status"], "applied", job)
        self.assertTrue(job["ack_verified"])
        self.assertEqual(job["acks_verified"], 2)
        self.assertTrue(job["readback_verified"])
        self.assertFalse(job["device_state_uncertain"])
        self.assertEqual({name: controller.settings_snapshot()["settings"][name] for name in EQUALIZER_FIELDS}, requested)
        self.assertIsNone(controller.settings_snapshot()["settings"]["eq_preset"])
        self.assertEqual({register: transport.values[register] for register in untouched}, untouched)
        writes = [event for event in transport.write_events if event[0] == "set"]
        self.assertEqual([event[2] for event in writes], list(build_equalizer_reports(requested)))
        self.assertGreaterEqual(writes[1][1] - writes[0][1], 0.5)
        frames_between = [event for event in transport.write_events if event[0] == "frame"
                          and writes[0][1] < event[1] < writes[1][1]]
        self.assertGreaterEqual(len(frames_between), 5)

    def test_second_eq_ack_failure_is_uncertain_without_readback_or_retry(self):
        controller, transport = self.make(ack_variant="checksum", ack_failure_number=2)
        self.ready(controller)
        wait_for(lambda: bool(controller.settings_snapshot()["identity"]))
        initial_queries = transport.query_count
        requested = {"eq_mode": 0, "eq_custom_enabled": True, **{name: 5 for name in GAIN_KEYS}}
        identifier = controller.submit_equalizer(requested)
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        job = controller.command_status(identifier)
        self.assertEqual((job["status"], job["acks_verified"], job["reports_submitted"]), ("error", 1, 2))
        self.assertFalse(job["readback_verified"])
        self.assertTrue(job["device_state_uncertain"])
        self.assertIsNone(controller.settings_snapshot()["equalizer"])
        self.assertTrue(all(controller.settings_snapshot()["settings"][name] is None for name in EQUALIZER_FIELDS))
        self.assertEqual(transport.query_count, initial_queries)
        self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 2)

    def test_stock_preset_matches_vendor_literal_and_keeps_custom_gain_words(self):
        controller, transport = self.make()
        baseline = {"eq_mode": 1, "eq_custom_enabled": True, **{name: index for index, name in enumerate(GAIN_KEYS)}}
        original_raw = expected_equalizer_registers(baseline)
        transport.values.update(original_raw)
        self.ready(controller)
        self.assertEqual(controller.settings_snapshot()["settings"]["eq_mode"], 1)
        identifier = controller.submit_setting("eq_preset", 2)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual(job["status"], "applied", job)
        self.assertEqual((job["actual"], job["expected_raw"], job["actual_raw"]), (2, 2, 2))
        self.assertEqual(transport.values[0x2025], 2)
        self.assertEqual(controller.settings_snapshot()["settings"]["eq_mode"], 0)
        for register in EQ_REGISTERS:
            if register != 0x2025:
                self.assertEqual(transport.values[register], original_raw[register])

    def test_processing_mode_advanced_matches_vendor_sequence_and_preserves_eq_tone_gain(self):
        controller, transport = self.make()
        transport.values.update({0x2035: 0, 0x2032: 2, 0x2023: 80,
                                 0x2026: 1, 0x2027: 1800, 0x202C: 1,
                                 0x202D: 1900, 0x203A: 1, 0x203B: 1300})
        original_eq = {register: transport.values[register] for register in EQ_REGISTERS}
        self.ready(controller)
        identifier = controller.submit_processing_mode(1)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual((job["status"], job["reports_submitted"], job["acks_verified"]), ("applied", 7, 7))
        writes = [parse_parameter_report(report)[1] for report in transport.writes if packet_kind(report) == "set"]
        self.assertEqual(writes, [{0x2035: 1}, {0x2026: 0}, {0x2027: 2000}, {0x202C: 0},
                                  {0x202D: 2000}, {0x203A: 0}, {0x203B: 1550}])
        self.assertTrue(job["ack_verified"])
        self.assertTrue(job["readback_verified"])
        self.assertFalse(job["device_state_uncertain"])
        self.assertEqual(job["previous_raw"]["2027"], 1800)
        self.assertEqual((transport.values[0x2032], transport.values[0x2023]), (2, 80))
        self.assertEqual({register: transport.values[register] for register in EQ_REGISTERS}, original_eq)

    def test_processing_mode_standard_reapplies_current_tone_after_six_defaults(self):
        controller, transport = self.make()
        transport.values.update({0x2035: 1, 0x2032: 3})
        self.ready(controller)
        identifier = controller.submit_setting("processing_mode", 0)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertEqual((job["status"], job["reports_submitted"], job["acks_verified"]), ("applied", 8, 8))
        writes = [parse_parameter_report(report)[1] for report in transport.writes if packet_kind(report) == "set"]
        self.assertEqual(writes[0], {0x2035: 0})
        self.assertEqual(writes[-1], {0x2032: 3})

    def test_same_mode_is_fresh_readonly_noop_without_resetting_advanced_values(self):
        controller, transport = self.make()
        transport.values.update({0x2035: 0, 0x2027: 1770, 0x203B: 1250})
        self.ready(controller)
        identifier = controller.submit_processing_mode(0)
        wait_for(lambda: controller.command_status(identifier)["status"] not in ("pending", "running"))
        job = controller.command_status(identifier)
        self.assertTrue(job["no_change"])
        self.assertTrue(job["readback_verified"])
        self.assertFalse(job["write_attempted"])
        self.assertNotIn("set", [packet_kind(report) for report in transport.writes])
        self.assertEqual((transport.values[0x2027], transport.values[0x203B]), (1770, 1250))

    def test_partial_mode_transition_invalidates_all_affected_cache_without_retry(self):
        controller, transport = self.make(ack_variant="checksum", ack_failure_number=3)
        self.ready(controller)
        identifier = controller.submit_processing_mode(1)
        wait_for(lambda: controller.snapshot()["status"] == "error")
        self.assertTrue(controller.stop(2))
        job = controller.command_status(identifier)
        self.assertEqual((job["status"], job["reports_submitted"], job["acks_verified"]), ("error", 3, 2))
        self.assertTrue(job["device_state_uncertain"])
        self.assertFalse(job["readback_verified"])
        self.assertEqual([packet_kind(report) for report in transport.writes].count("set"), 3)
        for name in ("processing_mode", *(name for name, value in PROCESSING_MODE_DEFAULTS)):
            self.assertIsNone(controller.settings_snapshot()["settings"][name])
        self.assertIsNotNone(controller.settings_snapshot()["settings"]["gain"])

    def test_stop_during_equalizer_phase_gap_prevents_second_write_and_marks_uncertain(self):
        controller, transport = self.make()
        self.ready(controller)
        requested = {"eq_mode": 0, "eq_custom_enabled": True, **{name: 5 for name in GAIN_KEYS}}
        identifier = controller.submit_equalizer(requested)
        wait_for(lambda: transport.set_count == 1 and not transport.pending_ack)
        self.assertTrue(controller.stop(2))
        self.assertEqual(transport.set_count, 1)
        self.assertEqual(controller.command_status(identifier)["status"], "error")
        self.assertTrue(controller.command_status(identifier)["device_state_uncertain"])
        self.assertFalse(controller.command_status(identifier)["readback_verified"])


if __name__ == "__main__":
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(DeviceControllerTests))
    report = {"scope": "In-memory unified controller/codec only; no native adapter or device",
              "passed": result.wasSuccessful() and not result.skipped, "tests_run": result.testsRun,
              "skipped": len(result.skipped), "device_io": False,
              "native_adapter_imported": any(name.endswith("windows_hid") for name in sys.modules),
              "log": stream.getvalue()}
    HERE.joinpath("device-controller-tests.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(stream.getvalue())
    print(json.dumps({key: value for key, value in report.items() if key != "log"}, indent=2))
    raise SystemExit(0 if report["passed"] else 1)
