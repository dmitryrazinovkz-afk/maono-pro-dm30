"""Memory-only HID reject diagnosis. No native adapter, audio or device I/O."""
from pathlib import Path
import json
import sys
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))
from diagnostics.hid_reject_summary import RejectedReportAuditTransport, structural_summary
from host.device_controller import DeviceController
from host.device_settings import build_read_request, build_setting_request, parse_parameter_report, SettingsError
from host.profiles import Profile
from host.protocol import build_capability_request, build_capability_response, checksum16, wrap_hid_output
from host.rgb_session import VERSION_QUERY
from test_device_controller import MemoryTransport, packet_kind, reply, version_response, wait_for, write_ack


class DirectTransport:
    mock_only = True
    def __init__(self, reports):
        self.reports = list(reports)
        self.calls = []
    def open(self): self.calls.append('open')
    def close(self): self.calls.append('close')
    def write_report(self, report): self.calls.append(('write', report))
    def read_report(self, timeout_ms):
        self.calls.append(('read', timeout_ms))
        return self.reports.pop(0)


def corrupted_checksum(report):
    data = bytearray(report)
    data[int.from_bytes(data[2:4], 'little')] ^= 1
    return bytes(data)


class RejectDiagnosticsTests(unittest.TestCase):
    def test_query_phase_distinguishes_opcode_route_and_checksum_without_relaxing_parser(self):
        route = bytearray(reply(3, {0x2034: 1700}))
        route[4] = 1
        size = int.from_bytes(route[2:4], 'little')
        route[size - 1:size + 1] = checksum16(route[1:size - 1]).to_bytes(2, 'little')
        cases = [(version_response(), 0x7A, True, 0),
                 (wrap_hid_output(build_capability_response()), 0, True, 0),
                 (bytes(route), 3, True, 1),
                 (corrupted_checksum(reply(3, {0x2034: 1700})), 3, False, 0)]
        for report, opcode, valid_checksum, route_value in cases:
            with self.subTest(opcode=opcode, crc=valid_checksum, route=route_value):
                inner = DirectTransport([report])
                wrapper = RejectedReportAuditTransport(inner)
                request = build_read_request([0x2023])
                wrapper.open(); wrapper.write_report(request)
                actual = wrapper.read_report(431)
                self.assertIs(actual, report)
                with self.assertRaisesRegex(SettingsError, 'route/opcode/checksum'):
                    parse_parameter_report(actual)
                summary = wrapper.snapshot()['rejections'][0]
                self.assertEqual(summary['phase'], 'parameter')
                self.assertEqual(summary['opcode'], opcode)
                self.assertEqual(summary['route'], route_value)
                self.assertEqual(summary['checksum_valid'], valid_checksum)
                self.assertTrue(summary['parameter_size_valid'])
                self.assertTrue(summary['padding_valid'])
                self.assertEqual(inner.calls, ['open', ('write', request), ('read', 431)])
                wrapper.close(); self.assertEqual(inner.calls[-1], 'close')

    def test_short_ack_is_a_different_size_failure_not_evidence_of_crc(self):
        report = write_ack()
        wrapper = RejectedReportAuditTransport(DirectTransport([report]))
        wrapper.write_report(build_read_request([0x2023]))
        self.assertEqual(wrapper.read_report(), report)
        item = wrapper.snapshot()['rejections'][0]
        self.assertIn('size or padding', item['reason'])
        self.assertEqual(item['declared_size'], 9)
        self.assertFalse(item['parameter_size_valid'])
        self.assertTrue(item['checksum_valid'])

    def test_valid_telemetry_handshake_and_ack_are_not_logged(self):
        meter = reply(3, {0x2034: 1700})
        reports = [meter, version_response(), meter, wrap_hid_output(build_capability_response()),
                   meter, reply(4, {0x2023: 78}), meter, write_ack()]
        inner = DirectTransport(reports)
        wrapper = RejectedReportAuditTransport(inner)
        for request, read_count in ((VERSION_QUERY, 2), (wrap_hid_output(build_capability_request()), 2),
                                    (build_read_request([0x2023]), 2), (build_setting_request('gain', 78), 2)):
            wrapper.write_report(request)
            for _ in range(read_count): wrapper.read_report()
        self.assertEqual(wrapper.snapshot()['rejected_count'], 0)
        self.assertEqual(len(inner.calls), 12)

    def test_real_controller_with_one_corrupt_meter_report_fails_control_once_without_parameter_write(self):
        class BrokenMeterTransport(MemoryTransport):
            def write_report(self, report):
                super().write_report(report)
                if packet_kind(report) == 'query' and self.query_count == 1:
                    self.replies.insert(0, corrupted_checksum(reply(3, {0x2034: 1700})))
        inner = BrokenMeterTransport()
        wrapper = RejectedReportAuditTransport(inner)
        controller = DeviceController(lambda: wrapper, Profile(mode=8))
        try:
            controller.start()
            wait_for(lambda: controller.snapshot()['status'] == 'error')
            self.assertIn('route/opcode/checksum', controller.snapshot()['error'])
            self.assertFalse(controller.settings_snapshot()['ready'])
            self.assertTrue(controller.stop(2))
            kinds = [packet_kind(report) for report in inner.writes]
            self.assertEqual(kinds.count('query'), 1)
            self.assertEqual(kinds.count('disable'), 1)
            self.assertNotIn('set', kinds)
            self.assertEqual(wrapper.snapshot()['rejected_count'], 1)
            self.assertFalse(wrapper.snapshot()['rejections'][0]['checksum_valid'])
            self.assertTrue(inner.closed)
            self.assertFalse(any(name.endswith('windows_hid') for name in sys.modules))
        finally:
            controller.stop(2)

    def test_summary_never_contains_raw_payload_or_identity_serial_and_is_bounded(self):
        secret = b'PRIVATE1234567'
        values = {register: int.from_bytes(secret[index * 2:index * 2 + 2], 'little')
                  for index, register in enumerate(range(0x001E, 0x0025))}
        report = corrupted_checksum(reply(4, values))
        summary = structural_summary(report, phase='parameter', reason='checksum rejected')
        rendered = json.dumps(summary)
        self.assertNotIn(secret.decode(), rendered)
        self.assertNotIn(report.hex(), rendered)
        for forbidden in ('payload', 'values', 'serial', 'report_hex', 'raw'):
            self.assertFalse(any(forbidden in key for key in summary))
        wrapper = RejectedReportAuditTransport(DirectTransport([report] * 20), max_summaries=2)
        wrapper.write_report(build_read_request([0x2023]))
        for _ in range(20): wrapper.read_report()
        self.assertEqual(wrapper.snapshot()['rejected_count'], 20)
        self.assertEqual(len(wrapper.snapshot()['rejections']), 2)
        detached = wrapper.snapshot(); detached['rejections'][0]['opcode'] = 999
        self.assertNotEqual(wrapper.snapshot()['rejections'][0]['opcode'], 999)

    def test_callback_failure_cannot_change_or_swallow_report(self):
        report = corrupted_checksum(reply(3, {0x2034: 1700}))
        def broken_callback(_): raise RuntimeError('fixture only')
        wrapper = RejectedReportAuditTransport(DirectTransport([report]), on_rejection=broken_callback)
        wrapper.write_report(build_read_request([0x2023]))
        self.assertIs(wrapper.read_report(), report)
        self.assertTrue(wrapper.snapshot()['callback_failed'])
        with self.assertRaises(SettingsError): parse_parameter_report(report)


if __name__ == '__main__':
    unittest.main(verbosity=2)
