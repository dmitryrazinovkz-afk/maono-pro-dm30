"""Explicit diagnostic-firmware opt-in and one-for-one frame conversion.

No native imports, open-on-import, STATUS probes, implicit retries or protocol
fallbacks. Expected firmware hash must be pinned from the reviewed final build;
it must never be copied from the opt-in descriptor itself.
"""
from dataclasses import dataclass
import json
from pathlib import Path
import re
import stat
import threading

try:
    from .dm30_diag_v2 import (DiagnosticProtocolError,build_frame_v2,wrap_hid,
                              unwrap_hid,DIAGNOSTIC_REVISION)
except ImportError:
    from dm30_diag_v2 import (DiagnosticProtocolError,build_frame_v2,wrap_hid,
                             unwrap_hid,DIAGNOSTIC_REVISION)

# Pinned from the root-reviewed diagnostic firmware build (24300-byte package),
# not from the opt-in descriptor. This is NOT an assertion that it is installed.
REVIEWED_DIAGNOSTIC_FIRMWARE_SHA256='c7e1e6431de110228c7e6e471326319e1dbb851ff4d7d2442b1e6972e82052a8'
DESCRIPTOR_NAME='rgb-diagnostic-v2.json'


class DiagnosticConfigurationError(ValueError):pass


@dataclass(frozen=True)
class KnownFirmware:
    firmware_sha256:str
    protocol_version:int=2
    diagnostic_revision:int=DIAGNOSTIC_REVISION


def _sha(value):
    return type(value) is str and re.fullmatch('[0-9a-f]{64}',value) is not None and value!='0'*64


def _unique(pairs):
    result={}
    for key,value in pairs:
        if key in result:raise DiagnosticConfigurationError('Duplicate diagnostic descriptor key')
        result[key]=value
    return result


def load_known_firmware(path,*,expected_sha256=None):
    """Absent descriptor is legacy v1. Invalid PRESENT descriptor fails closed."""
    path=Path(path)
    try:info=path.lstat()
    except FileNotFoundError:return None
    except OSError as error:raise DiagnosticConfigurationError('Diagnostic descriptor cannot be checked') from error
    if not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode) or info.st_size>1024:
        raise DiagnosticConfigurationError('Diagnostic descriptor must be a small regular file')
    expected=REVIEWED_DIAGNOSTIC_FIRMWARE_SHA256 if expected_sha256 is None else expected_sha256
    if expected != REVIEWED_DIAGNOSTIC_FIRMWARE_SHA256:
        raise DiagnosticConfigurationError('This bundle permits only its one pinned image')
    if not _sha(expected):
        raise DiagnosticConfigurationError('Reviewed diagnostic firmware hash is not pinned')
    try:
        with path.open('rb') as stream:data=stream.read(1025)
        if len(data)>1024:raise DiagnosticConfigurationError('Diagnostic descriptor is too large')
        obj=json.loads(data.decode('utf-8'),object_pairs_hook=_unique,
                       parse_constant=lambda unused:(_ for _ in ()).throw(DiagnosticConfigurationError('Non-finite descriptor value')))
    except DiagnosticConfigurationError:raise
    except (OSError,UnicodeError,ValueError) as error:raise DiagnosticConfigurationError('Invalid diagnostic descriptor') from error
    fields={'schema_version','protocol_version','diagnostic_revision','firmware_sha256','confirmed_installed'}
    if type(obj) is not dict or set(obj)!=fields:
        raise DiagnosticConfigurationError('Diagnostic descriptor field mismatch')
    if (type(obj['schema_version']) is not int or obj['schema_version']!=1 or
        type(obj['protocol_version']) is not int or obj['protocol_version']!=2 or
        type(obj['diagnostic_revision']) is not int or obj['diagnostic_revision']!=DIAGNOSTIC_REVISION or
        type(obj['confirmed_installed']) is not bool or obj['confirmed_installed'] is not True or
        not _sha(obj['firmware_sha256']) or obj['firmware_sha256']!=expected):
        raise DiagnosticConfigurationError('Diagnostic firmware opt-in does not match the reviewed build')
    return KnownFirmware(expected)


class SequenceCounter:
    def __init__(self,initial=0):
        if type(initial) is not int or not 0<=initial<=0xffffffff:raise ValueError('Invalid initial diagnostic sequence')
        self.next_value=initial;self._lock=threading.Lock()
    def take(self):
        with self._lock:
            value=self.next_value;self.next_value=(value+1)&0xffffffff;return value


class FrameV2TransportAdapter:
    def __init__(self,transport,sequence=None):
        self.transport=transport
        self.sequence=sequence if sequence is not None else SequenceCounter()
    def __getattr__(self,name):return getattr(self.transport,name)
    def open(self):return self.transport.open()
    def read_report(self,timeout_ms=1000):return self.transport.read_report(timeout_ms)
    def close(self):return self.transport.close()
    def write_report(self,report):
        # Everything except the precise v1 FRAME shape is forwarded untouched.
        # A malformed frame-shaped report is rejected, never guessed/repaired.
        if isinstance(report,bytes) and report[6:12]==b'DRGB\x01\x01':
            packet=unwrap_hid(report);payload=packet[5:-2]
            if len(payload)!=26 or payload[:8]!=b'DRGB\x01\x01\x08\x06':
                raise DiagnosticProtocolError('Malformed v1 FRAME cannot be translated')
            # Consume the sequence before WriteFile: an uncertain failed write
            # must not cause a retry or reuse its sequence in this bridge.
            wire=wrap_hid(build_frame_v2(payload[8:],self.sequence.take()))
            return self.transport.write_report(wire)
        return self.transport.write_report(report)


def frame_v2_factory(factory,sequence):
    def construct():return FrameV2TransportAdapter(factory(),sequence)
    return construct
