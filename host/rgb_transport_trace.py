"""Opt-in, bounded local transport trace. No native APIs or device requests.

Trace creation does not open a file. The HID owner only serializes a bounded
record and uses put_nowait; a daemon owns all disk I/O. A successful write is
not an acknowledgement from the MCU or evidence of the physical LED output.
"""
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import queue
import threading
import time
import uuid

try:
    from .dm30_diag_v2 import (DiagnosticProtocolError, decode_frame_v2,
                              decode_status_request, decode_status_response)
except ImportError:
    from dm30_diag_v2 import (DiagnosticProtocolError, decode_frame_v2,
                             decode_status_request, decode_status_response)

FLAG_NAME = 'rgb-frame-trace.enabled'
TRACE_NAME = 'rgb-frame-trace.jsonl'
FILE_LIMIT = 1024 * 1024
QUEUE_LIMIT = 256
MAX_RECORD = 1024
_DISK_LOCK = threading.Lock()
_FIELDS = frozenset(('operation', 'success', 'error_type', 'started_qpc',
    'completed_qpc', 'duration_ms', 'report_bytes', 'packet_valid', 'opcode',
    'kind', 'frame_seq', 'rgb_hex', 'rgb_sum', 'report_hex', 'report_sha256',
    'register_count', 'rgb_settings', 'wire_protocol', 'wire_sequence',
    'payload_crc_valid', 'diagnostic_status', 'status_report_hex', 'nonce_checked',
    'status_nonce', 'invalid_reason', 'header_hex', 'response_sha256',
    'route_hint', 'opcode_hint', 'first_register_hint',
    'checksum_received', 'checksum_computed'))


def _clock_value(clock):
    try:
        value = float(clock())
        return value if math.isfinite(value) else None
    except Exception:
        return None


def _envelope(report):
    if not isinstance(report, bytes) or len(report) != 64 or report[:2] != b'\x4b\xc4':
        return None
    total = int.from_bytes(report[2:4], 'little')
    if not 7 <= total <= 63 or any(report[1+total:]):
        return None
    packet = report[1:1+total]
    if packet[3] != 0 or int.from_bytes(packet[-2:], 'little') != (-sum(packet[:-2])) & 65535:
        return None
    return packet[4], packet[5:-2]


def describe_write(report):
    """Only a fully validated private RGB frame is retained verbatim."""
    result = {'report_bytes': len(report) if isinstance(report, (bytes, bytearray)) else None,
              'packet_valid': False, 'kind': 'unrecognized_write'}
    envelope = _envelope(report)
    if envelope is None:
        return result
    opcode, payload = envelope
    result.update(packet_valid=True, opcode=opcode)
    if opcode == 0 and payload[:5] == b'DRGB\x02':
        result.update(wire_protocol=2)
        packet=report[1:1+int.from_bytes(report[2:4], 'little')]
        try:
            if payload[5] == 1:
                frame=decode_frame_v2(packet)
                rgb=frame['rgb_bytes']
                result.update(kind='rgb_frame_v2', payload_crc_valid=True,
                              wire_sequence=frame['sequence'], rgb_hex=rgb.hex(),
                              rgb_sum=sum(rgb), report_hex=report.hex(),
                              report_sha256=hashlib.sha256(report).hexdigest())
            elif payload[5] == 3:
                nonce=decode_status_request(packet)
                result.update(kind='diagnostic_status_request_v2', status_nonce=nonce)
            else:
                result.update(kind='invalid_v2_request', packet_valid=False)
        except (DiagnosticProtocolError, IndexError):
            result.update(kind='invalid_v2_request', packet_valid=False, payload_crc_valid=False)
    elif opcode == 0 and payload[:5] == b'DRGB\x01':
        if len(payload) == 26 and payload[5:8] == b'\x01\x08\x06':
            rgb = payload[8:]
            result.update(kind='rgb_frame', rgb_hex=rgb.hex(), rgb_sum=sum(rgb),
                          report_hex=report.hex(), report_sha256=hashlib.sha256(report).hexdigest())
        elif len(payload) == 6 and payload[5] in (0, 2):
            result['kind'] = 'capabilities_request' if payload[5] == 0 else 'custom_disable'
        else:
            result.update(kind='invalid_custom_request', packet_valid=False)
    elif opcode == 4 and len(payload) % 2 == 0:
        result.update(kind='parameter_read', register_count=len(payload)//2)
    elif opcode == 3 and len(payload) % 4 == 0:
        pairs = [(int.from_bytes(payload[i:i+2], 'little'),
                  int.from_bytes(payload[i+2:i+4], 'little')) for i in range(0, len(payload), 4)]
        result.update(kind='parameter_write', register_count=len(pairs))
        if any(reg == 0x100a for reg, _ in pairs):
            result['kind'] = 'factory_reset_request'
        rgb = {f'{reg:04x}': value for reg, value in pairs if reg in (0x2036, 0x2037, 0x2038)}
        if rgb:
            result.update(kind='stock_rgb_write', rgb_settings=rgb)
    elif opcode == 5 and len(payload) >= 4:
        first, count = int.from_bytes(payload[:2], 'little'), int.from_bytes(payload[2:4], 'little')
        result.update(kind='consecutive_write', register_count=count)
        if len(payload) == 4+2*count:
            rgb = {f'{first+i:04x}': int.from_bytes(payload[4+2*i:6+2*i], 'little')
                   for i in range(count) if first+i in (0x2036, 0x2037, 0x2038)}
            if rgb:
                result.update(kind='stock_rgb_write', rgb_settings=rgb)
    elif opcode == 0x7a:
        result['kind'] = 'version_request'
    return result


def describe_read(report):
    # No raw response, serial, register values or arbitrary text. Malformed
    # packets retain only envelope/checksum metadata for local diagnosis.
    result = {'report_bytes': len(report) if isinstance(report, (bytes, bytearray)) else None,
              'packet_valid': False, 'kind': 'unrecognized_read'}
    envelope = _envelope(report)
    if envelope is None and isinstance(report, bytes) and len(report) == 64:
        result.update(header_hex=report[:6].hex(),
                      response_sha256=hashlib.sha256(report).hexdigest())
        size = int.from_bytes(report[2:4], 'little')
        if report[:2] != b'\x4b\xc4':
            result['invalid_reason'] = 'header'
        elif not 7 <= size <= 63:
            result['invalid_reason'] = 'size'
        else:
            packet = report[1:1+size]
            received = int.from_bytes(packet[-2:], 'little')
            computed = (-sum(packet[:-2])) & 65535
            result.update(route_hint=packet[3], opcode_hint=packet[4],
                          checksum_received=received, checksum_computed=computed)
            if size >= 9:
                result['first_register_hint'] = int.from_bytes(packet[5:7], 'little')
            result['invalid_reason'] = ('padding' if any(report[1+size:]) else
                'route' if packet[3] != 0 else
                'checksum' if received != computed else 'unknown')
    if envelope is not None:
        opcode, _ = envelope
        result.update(packet_valid=True, opcode=opcode,
                      kind={0: 'custom_reply', 2: 'write_ack', 3: 'parameter_notification',
                            4: 'parameter_reply', 0x7a: 'version_reply'}.get(opcode, 'other_reply'))
        if opcode == 0 and len(report) == 64:
            packet=report[1:1+int.from_bytes(report[2:4], 'little')]
            payload=packet[5:-2]
            if payload[:6] == b'DRGB\x02\x83':
                try:
                    status=decode_status_response(packet)
                    result.update(kind='diagnostic_status_v2', wire_protocol=2,
                                  payload_crc_valid=True, diagnostic_status=status.trace_fields(),
                                  status_report_hex=report.hex(), nonce_checked=False)
                except DiagnosticProtocolError:
                    result.update(kind='invalid_v2_status', wire_protocol=2,
                                  packet_valid=False, payload_crc_valid=False)
    return result


class BoundedTrace:
    def __init__(self, path):
        self.path = Path(path)
        self.session = uuid.uuid4().hex[:12]
        self.queue = queue.Queue(QUEUE_LIMIT)
        self.thread = None
        self.closed = False
        self.sequence = self.dropped = self.write_errors = self.written = 0

    def start(self):
        if self.thread is not None or self.closed:
            return
        try:
            self.thread = threading.Thread(target=self._writer, name='DM30-local-frame-trace', daemon=True)
            self.thread.start()
        except Exception:
            self.write_errors += 1

    def emit(self, event, **fields):
        try:
            if self.closed:
                return
            self.sequence += 1
            record = {'utc': datetime.now(timezone.utc).isoformat(timespec='milliseconds'),
                      'session': self.session, 'pid': os.getpid(), 'trace_seq': self.sequence,
                      'trace_dropped': self.dropped, 'trace_write_errors': self.write_errors, 'event': event}
            record.update({name: value for name, value in fields.items() if name in _FIELDS})
            encoded = (json.dumps(record, allow_nan=False, separators=(',', ':'))+'\n').encode('ascii')
            if len(encoded) > MAX_RECORD:
                self.dropped += 1
                return
            self.queue.put_nowait(encoded)
        except queue.Full:
            self.dropped += 1
        except Exception:
            self.write_errors += 1

    def _append(self, data):
        with _DISK_LOCK:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            previous = self.path.with_name(self.path.name+'.1')
            if self.path.is_symlink() or previous.is_symlink():
                raise OSError('Trace path must not be a symbolic link')
            if previous.exists() and previous.stat().st_size > FILE_LIMIT:
                previous.unlink()
            if self.path.exists():
                if self.path.stat().st_size > FILE_LIMIT:
                    self.path.unlink()
                elif self.path.stat().st_size + len(data) > FILE_LIMIT:
                    self.path.replace(previous)
            with self.path.open('ab') as stream:
                stream.write(data)
        self.written += 1

    def _writer(self):
        while True:
            data = self.queue.get()
            if data is None:
                return
            try:
                self._append(data)
            except Exception:
                self.write_errors += 1

    def close(self):
        self.closed = True
        try:
            self.queue.put_nowait(None)
        except queue.Full:
            try:
                self.queue.get_nowait()
                self.dropped += 1
                self.queue.put_nowait(None)
            except Exception:
                self.write_errors += 1

    def wait_closed(self, timeout=2):
        # Tests/external teardown only; TracedTransport.close never joins disk.
        if self.thread is not None:
            self.thread.join(timeout)
        return self.thread is None or not self.thread.is_alive()


class TracedTransport:
    def __init__(self, transport, path=None, *, trace=None, clock=time.perf_counter):
        self.transport = transport
        self.trace = trace if trace is not None else BoundedTrace(path)
        self.clock = clock
        self.frame_seq = 0

    def __getattr__(self, name):
        return getattr(self.transport, name)

    def _emit(self, event, **fields):
        try:
            self.trace.emit(event, **fields)
        except Exception:
            pass

    def _call(self, method, *args):
        started = _clock_value(self.clock)
        fields = {}
        if method == 'write_report':
            try:
                fields = describe_write(args[0])
                if fields.get('kind') in ('rgb_frame', 'rgb_frame_v2'):
                    self.frame_seq += 1
                    fields['frame_seq'] = self.frame_seq
            except Exception:
                fields = {'kind': 'trace_classification_failed'}
        success, failure = False, None
        try:
            result = getattr(self.transport, method)(*args)
            success = True
            if method == 'read_report':
                try:
                    fields = describe_read(result)
                except Exception:
                    fields = {'kind': 'trace_classification_failed'}
            return result
        except BaseException as error:
            failure = type(error).__name__
            raise
        finally:
            completed = _clock_value(self.clock)
            elapsed = ((completed-started)*1000 if completed is not None and started is not None else None)
            self._emit('transport', operation=method, success=success, error_type=failure,
                       started_qpc=started, completed_qpc=completed, duration_ms=elapsed, **fields)

    def open(self):
        try:
            self.trace.start()
        except Exception:
            pass
        return self._call('open')

    def write_report(self, report):
        return self._call('write_report', report)

    def read_report(self, timeout_ms=1000):
        return self._call('read_report', timeout_ms)

    def close(self):
        try:
            return self._call('close')
        finally:
            try:
                self.trace.close()
            except Exception:
                pass


def traced_factory(factory, path):
    def construct():
        transport = factory()
        try:
            return TracedTransport(transport, path)
        except Exception:
            return transport
    return construct
