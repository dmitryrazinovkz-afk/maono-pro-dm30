"""Opt-in, payload-free audit wrapper for an existing DeviceController transport.

Import/construct never opens HID. Forward every report unchanged, exactly once.
The wrapper does not filter, retry, accept a rejected reply or change a parser.
Only bounded structural metadata for a reply rejected in its current phase is
retained. It never retains/serializes report bytes, values, paths or USB serials.
"""
from collections import deque
import copy
import json
from pathlib import Path

from host.device_settings import SETTINGS, SettingsError, parse_parameter_report, parse_write_ack
from host.equalizer import EQ_REGISTERS
from host.protocol import checksum16, parse_capability_response, unwrap_hid_report
from host.rgb_session import _is_parameter_notification, parse_version_response

AUDITED_NOTIFICATIONS = frozenset(spec.register for spec in SETTINGS.values()) | set(EQ_REGISTERS) | {0x2034, 0x2035}


def structural_summary(report, *, phase, reason):
    """Extract headers/validity only; checksum numbers do not include payload."""
    is_bytes = type(report) is bytes
    length = len(report) if is_bytes else None
    enough = is_bytes and length >= 6
    size = int.from_bytes(report[2:4], 'little') if enough else None
    bounded = enough and 7 <= size <= 63 and length >= 1 + size
    packet = report[1:1 + size] if bounded else None
    expected = checksum16(packet[:-2]) if packet is not None else None
    actual = int.from_bytes(packet[-2:], 'little') if packet is not None else None
    return {'phase': phase, 'reason': reason, 'report_length': length,
            'report_id': report[0] if is_bytes and length else None,
            'c4_marker_valid': enough and report[1] == 0xC4,
            'declared_size': size, 'route': report[4] if enough else None,
            'opcode': report[5] if enough else None,
            'parameter_size_valid': bounded and 11 <= size <= 63 and (size - 7) % 4 == 0,
            'padding_valid': not any(report[1 + size:]) if bounded else None,
            'expected_checksum': expected, 'checksum_valid': actual == expected if bounded else None}


class RejectedReportAuditTransport:
    """Wrap the ONE existing transport; no extra handle, thread or I/O request.

    on_rejection receives only a detached structural summary. Callback failure
    never changes device/control behavior. The optional save() writes metadata
    only when called explicitly; the constructor has no default output file.
    """
    def __init__(self, inner, *, on_rejection=None, max_summaries=4):
        if type(max_summaries) is not int or not 1 <= max_summaries <= 16:
            raise ValueError('Audit is limited to 1..16 rejected summaries')
        if on_rejection is not None and not callable(on_rejection):
            raise ValueError('on_rejection must be callable')
        self._inner = inner
        self.mock_only = getattr(inner, 'mock_only', False)
        self._on_rejection = on_rejection
        self._summaries = deque(maxlen=max_summaries)
        self._phase = 'idle'
        self._registers = ()
        self.rejected_count = 0
        self.callback_failed = False

    def open(self):
        self._inner.open()
        return self

    def close(self):
        return self._inner.close()

    def write_report(self, report):
        result = self._inner.write_report(report)
        # Only observe successfully submitted, structurally valid requests.
        if type(report) is not bytes or len(report) != 64 or report[:2] != b'\x4B\xC4':
            return result
        size = int.from_bytes(report[2:4], 'little')
        if not 7 <= size <= 63 or report[4] != 0 or any(report[1 + size:]):
            return result
        packet = report[1:1 + size]
        if int.from_bytes(packet[-2:], 'little') != checksum16(packet[:-2]):
            return result
        opcode = report[5]
        if opcode == 4:
            self._phase = 'parameter'
            self._registers = tuple(int.from_bytes(report[offset:offset + 2], 'little')
                                    for offset in range(6, size - 1, 2))
        elif opcode == 3:
            self._phase, self._registers = 'write_ack', ()
        elif opcode == 0x7A:
            self._phase, self._registers = 'version', ()
        elif opcode == 0 and report[6:12] == b'DRGB\x01\x00':
            self._phase, self._registers = 'capabilities', ()
        # Frames and DISABLE do not change the reply phase or add a read.
        return result

    @staticmethod
    def _check_notification(values):
        if not set(values) <= AUDITED_NOTIFICATIONS:
            raise SettingsError('Unaudited parameter notification')

    def _validate_current_phase(self, report):
        if self._phase == 'parameter':
            opcode, values = parse_parameter_report(report, allowed_identity=self._registers)
            if opcode == 4:
                if set(values) != set(self._registers):
                    raise SettingsError('Read response does not match the requested registers')
                self._phase = 'idle'
            else:
                self._check_notification(values)
        elif self._phase == 'write_ack':
            if type(report) is bytes and len(report) == 64 and report[:2] == b'\x4B\xC4' and report[5] == 3:
                _, values = parse_parameter_report(report)
                self._check_notification(values)
            else:
                parse_write_ack(report)
                self._phase = 'idle'
        elif self._phase in ('version', 'capabilities'):
            if _is_parameter_notification(report):
                return
            if self._phase == 'version':
                parse_version_response(report)
            else:
                parse_capability_response(unwrap_hid_report(report))
            self._phase = 'idle'

    def read_report(self, timeout_ms=1000):
        report = self._inner.read_report(timeout_ms)
        phase = self._phase
        try:
            self._validate_current_phase(report)
        except (ValueError, TypeError, IndexError) as error:
            summary = structural_summary(report, phase=phase, reason=str(error)[:200])
            self._summaries.append(summary)
            self.rejected_count += 1
            if self._on_rejection is not None:
                try:
                    self._on_rejection(copy.deepcopy(summary))
                except Exception:
                    self.callback_failed = True
        return report  # The owning production parser still decides, unchanged.

    def snapshot(self):
        return {'scope': 'Opt-in rejected HID structural metadata only',
                'rejected_count': self.rejected_count,
                'callback_failed': self.callback_failed,
                'rejections': copy.deepcopy(list(self._summaries)),
                'payload_included': False, 'serial_number_included': False,
                'extra_device_requests': 0, 'automatic_retries': 0}

    def save(self, path):
        """Explicit metadata-file write; never a report capture or native call."""
        target = Path(path)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(self.snapshot(), ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
