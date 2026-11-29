"""Pure DM30 diagnostic protocol v2 codec. No device, process or file I/O.

This module does not probe a microphone or choose a fallback protocol. The
caller must explicitly select a known installed diagnostic firmware before
sending any v2 command. A STATUS framebuffer snapshot is not an optical or
electrical measurement of the LEDs.
"""
from dataclasses import dataclass
import struct
import zlib

HID_SIZE=64
REPORT_ID=0x4b
MAX_C4_SIZE=63
PROTOCOL_VERSION=2
DIAGNOSTIC_REVISION=1
V1_CAPABILITY_REQUEST=bytes.fromhex('c40d0000004452474201000ffe')
STOP_REASONS={0:'none',1:'ttl',2:'disable',3:'stock_preset_write',4:'enable_off',5:'preset_mismatch'}


class DiagnosticProtocolError(ValueError):
    pass


def _unsigned(value,bits,name):
    if type(value) is not int or not 0<=value<(1<<bits):
        raise DiagnosticProtocolError(name+' must be an unsigned '+str(bits)+'-bit integer')
    return value


def crc32_ieee(data):
    if type(data) is not bytes:
        raise DiagnosticProtocolError('CRC input must be immutable bytes')
    return zlib.crc32(data)&0xffffffff


def _c4(payload):
    if type(payload) is not bytes or not 0<=len(payload)<=56:
        raise DiagnosticProtocolError('Payload exceeds one HID report')
    prefix=bytes((0xc4,len(payload)+7,0,0,0))+payload
    return prefix+((-sum(prefix))&0xffff).to_bytes(2,'little')


def _payload(packet):
    if type(packet) is not bytes or not 7<=len(packet)<=MAX_C4_SIZE:
        raise DiagnosticProtocolError('Expected a bounded immutable C4 packet')
    if packet[0]!=0xc4 or int.from_bytes(packet[1:3],'little')!=len(packet) or packet[3:5]!=b'\x00\x00':
        raise DiagnosticProtocolError('C4 header length route or opcode mismatch')
    if int.from_bytes(packet[-2:],'little')!=((-sum(packet[:-2]))&0xffff):
        raise DiagnosticProtocolError('C4 checksum mismatch')
    return packet[5:-2]


def wrap_hid(packet):
    _payload(packet)
    return bytes((REPORT_ID,))+packet+bytes(HID_SIZE-1-len(packet))


def unwrap_hid(report):
    if type(report) is not bytes or len(report)!=HID_SIZE or report[0]!=REPORT_ID:
        raise DiagnosticProtocolError('Expected a complete immutable 64-byte report 4B')
    total=int.from_bytes(report[2:4],'little')
    if not 7<=total<=MAX_C4_SIZE or any(report[1+total:]):
        raise DiagnosticProtocolError('Invalid embedded length or HID padding')
    packet=report[1:1+total]
    _payload(packet)
    return packet


def _rgb_bytes(rgb):
    if type(rgb) is bytes:
        if len(rgb)!=18:raise DiagnosticProtocolError('Exactly 18 RGB bytes are required')
        return rgb
    if type(rgb) not in (list,tuple) or len(rgb)!=6:
        raise DiagnosticProtocolError('Exactly six RGB triples are required')
    channels=[]
    for triple in rgb:
        if type(triple) not in (list,tuple) or len(triple)!=3:
            raise DiagnosticProtocolError('Each RGB color requires three channels')
        channels.extend(_unsigned(value,8,'RGB channel') for value in triple)
    return bytes(channels)


def build_frame_v2(rgb,sequence):
    sequence=_unsigned(sequence,32,'sequence')
    prefix=b'DRGB\x02\x01\x08\x06'+struct.pack('<I',sequence)+_rgb_bytes(rgb)
    assert len(prefix)==30
    return _c4(prefix+struct.pack('<I',crc32_ieee(prefix)))


def decode_frame_v2(packet):
    payload=_payload(packet)
    if len(payload)!=34 or payload[:8]!=b'DRGB\x02\x01\x08\x06':
        raise DiagnosticProtocolError('FRAME v2 exact header or payload length mismatch')
    expected=int.from_bytes(payload[30:34],'little')
    if expected!=crc32_ieee(payload[:30]):
        raise DiagnosticProtocolError('FRAME v2 CRC32 mismatch')
    return {'sequence':int.from_bytes(payload[8:12],'little'),'rgb_bytes':payload[12:30],
            'crc32':expected}


def build_status_request(nonce):
    return _c4(b'DRGB\x02\x03'+struct.pack('<H',_unsigned(nonce,16,'nonce')))


def decode_status_request(packet):
    payload=_payload(packet)
    if len(payload)!=8 or payload[:6]!=b'DRGB\x02\x03':
        raise DiagnosticProtocolError('STATUS request exact header or length mismatch')
    return int.from_bytes(payload[6:8],'little')


@dataclass(frozen=True)
class DiagnosticStatus:
    flags:int
    revision:int
    nonce:int
    generation:int
    age_ticks:int
    fallback_count:int
    crc_reject_count:int
    last_sequence:int
    framebuffer_generation:int
    framebuffer_rgb:bytes
    crc32:int

    @property
    def stop_reason(self):return self.flags>>4
    @property
    def magic_valid(self):return bool(self.flags&1)
    @property
    def custom_active(self):return bool(self.flags&2)
    @property
    def framebuffer_busy(self):return bool(self.flags&4)
    @property
    def last_accepted_v2(self):return bool(self.flags&8)

    def trace_fields(self):
        # Safe firmware diagnostics only; no audio/serial or identity fields.
        return {'flags':self.flags,'rev':self.revision,'nonce':self.nonce,'gen':self.generation,
                'age_ticks':self.age_ticks,'fallbacks':self.fallback_count,
                'crc_rejects':self.crc_reject_count,'last_seq':self.last_sequence,
                'fb_gen':self.framebuffer_generation,'rgb_hex':self.framebuffer_rgb.hex(),
                'stop_reason':self.stop_reason,'crc32':self.crc32}


def decode_status_response(packet,*,expected_revision=DIAGNOSTIC_REVISION):
    """Validate structure and both checksums; does NOT correlate a nonce."""
    payload=_payload(packet)
    if len(payload)!=56 or payload[:6]!=b'DRGB\x02\x83':
        raise DiagnosticProtocolError('STATUS response exact header or length mismatch')
    if payload[7]!=_unsigned(expected_revision,8,'diagnostic revision'):
        raise DiagnosticProtocolError('Diagnostic firmware revision mismatch')
    if payload[6]>>4 not in STOP_REASONS:
        raise DiagnosticProtocolError('Unknown diagnostic stop reason')
    expected=int.from_bytes(payload[52:56],'little')
    if expected!=crc32_ieee(payload[:52]):
        raise DiagnosticProtocolError('STATUS response CRC32 mismatch')
    values=struct.unpack('<IIIIII',payload[8:32])
    nonce=int.from_bytes(payload[50:52],'little')
    status=DiagnosticStatus(payload[6],payload[7],nonce,*values,payload[32:50],expected)
    if not status.magic_valid and status.age_ticks!=0xffffffff:
        raise DiagnosticProtocolError('Unknown magic requires the unknown-age sentinel')
    return status


def parse_status_response(packet,*,expected_nonce,expected_revision=DIAGNOSTIC_REVISION):
    status=decode_status_response(packet,expected_revision=expected_revision)
    if status.nonce!=_unsigned(expected_nonce,16,'expected nonce'):
        raise DiagnosticProtocolError('STATUS response nonce mismatch')
    return status


def build_status_fixture(*,flags=0x0b,revision=DIAGNOSTIC_REVISION,nonce=0xbeef,
        generation=0x01020304,age_ticks=0x11223344,fallback_count=0x55667788,
        crc_reject_count=0x99aabbcc,last_sequence=0x12345678,
        framebuffer_generation=0x01020303,framebuffer_rgb=bytes([0,136,255]*6)):
    """Offline fixture generator only; never presents this as device evidence."""
    values=[_unsigned(value,32,'status counter') for value in
            (generation,age_ticks,fallback_count,crc_reject_count,last_sequence,framebuffer_generation)]
    prefix=b'DRGB\x02\x83'+bytes((_unsigned(flags,8,'flags'),_unsigned(revision,8,'revision')))
    prefix+=struct.pack('<IIIIII',*values)+_rgb_bytes(framebuffer_rgb)+struct.pack('<H',_unsigned(nonce,16,'nonce'))
    assert len(prefix)==52
    return _c4(prefix+struct.pack('<I',crc32_ieee(prefix)))
