"""Strict DM30 1.2.9 container reader/builder. Files only; no device APIs."""
from dataclasses import dataclass
import hashlib
import struct

MODEL = "P0KT02DM30"
VERSION = "1.2.9"
FLASH_BASE = 0x08003400
FIRST_CONFIG_ADDRESS = 0x0800DC00
MAX_RAW_SIZE = FIRST_CONFIG_ADDRESS - FLASH_BASE
REFERENCE_SHA256 = "f21a8fca2130d89856cce30f5918afa76e16d5f925c02df882012ab30aa3a581"
REFERENCE_RAW_SHA256 = "328c729835289dad5ecbeb5e2726083d72f8629747599acfae57fabcc06b83fd"
RESET_RECORD = bytes.fromhex("c4 0b 00 00 03 08 10 01 00 15 ff")
KEY = bytes.fromhex("63 0a 9c 2f")


class PackageError(ValueError):
    pass


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def checksum(data: bytes) -> int:
    return (-sum(data)) & 0xFFFF


def _nibbles(value: int) -> int:
    return ((value << 4) | (value >> 4)) & 0xFF


def decode_payload(payload: bytes) -> bytes:
    if len(payload) < 0x2000:
        raise PackageError("Payload is shorter than the encoded prefix")
    return bytes(_nibbles((v + 0x5D) & 255) ^ KEY[i % 4]
                 for i, v in enumerate(payload[:0x2000])) + payload[0x2000:]


def encode_payload(raw: bytes) -> bytes:
    if len(raw) < 0x2000:
        raise PackageError("Raw image is shorter than the encoded prefix")
    return bytes((_nibbles(v ^ KEY[i % 4]) - 0x5D) & 255
                 for i, v in enumerate(raw[:0x2000])) + raw[0x2000:]


def vendor_crc(raw: bytes) -> int:
    if len(raw) % 4:
        raise PackageError("MCU image must be four-byte aligned")
    crc = 0xFFFFFFFF
    for pos in range(0, len(raw), 4):
        for value in raw[pos:pos + 4][::-1]:
            crc ^= value << 24
            for _ in range(8):
                crc = ((crc << 1) ^ (0x04C11DB7 if crc & 0x80000000 else 0)) & 0xFFFFFFFF
    return crc


@dataclass(frozen=True)
class FirmwarePackage:
    records: tuple[bytes, ...]
    metadata: bytes
    payload: bytes
    raw: bytes
    identity: str
    version: str
    container_sha256: str

    def summary(self) -> dict:
        return {
            "identity": self.identity, "version": self.version,
            "container_sha256": self.container_sha256,
            "raw_sha256": sha256(self.raw), "raw_bytes": len(self.raw),
            "vendor_crc32": f"{vendor_crc(self.raw):08X}",
            "records": len(self.records), "data_records": len(self.records) - 2,
            "inferred_application_start": f"0x{FLASH_BASE:08X}",
            "inferred_application_end_exclusive": f"0x{FLASH_BASE + len(self.raw):08X}",
            "exact_official_reference": self.container_sha256 == REFERENCE_SHA256,
            "contains_reset_command": True,
            "hardware_compatibility_and_recovery_verified": False,
        }


def parse_container(data: bytes) -> FirmwarePackage:
    if not isinstance(data, bytes) or not 100 < len(data) < 60000:
        raise PackageError("Unexpected container type or size")
    records = []
    offset = 0
    while offset < len(data):
        if offset + 7 > len(data) or data[offset] != 0xC4:
            raise PackageError(f"Invalid C4 frame at offset {offset:#x}")
        size = struct.unpack_from("<H", data, offset + 1)[0]
        if not 7 <= size <= 265 or offset + size > len(data):
            raise PackageError("Invalid record length")
        record = data[offset:offset + size]
        if checksum(record[:-2]) != int.from_bytes(record[-2:], "little"):
            raise PackageError("Record checksum mismatch")
        if record[3] != 0:
            raise PackageError("Unexpected reserved record byte")
        records.append(record)
        offset += size
    if len(records) < 3 or records[0] != RESET_RECORD:
        raise PackageError("Missing exact stock reset preamble")
    metadata = records[1]
    if len(metadata) != 90 or metadata[3:7] != bytes.fromhex("00 0b 02 00"):
        raise PackageError("Unexpected metadata record")
    try:
        identity = metadata[7:77].split(b"\0", 1)[0].decode("ascii")
    except UnicodeDecodeError as exc:
        raise PackageError("Non-ASCII model identity") from exc
    if identity != MODEL:
        raise PackageError(f"Wrong model: {identity!r}; original DM30 PID0101 only")
    version = ".".join(str(x) for x in metadata[77:80])
    if version != VERSION:
        raise PackageError(f"Wrong source version: {version}")
    chunks = []
    for index, record in enumerate(records[2:]):
        if record[3:7] != bytes.fromhex("00 0b 03 00"):
            raise PackageError("Unexpected command in firmware data")
        chunk = record[7:-2]
        if not 0 < len(chunk) <= 256:
            raise PackageError("Invalid data chunk")
        if index < len(records) - 3 and len(chunk) != 256:
            raise PackageError("Short non-final data chunk")
        chunks.append(chunk)
    payload = b"".join(chunks)
    if not 0x2000 <= len(payload) <= MAX_RAW_SIZE or len(payload) % 4:
        raise PackageError("Image exceeds application boundary or has invalid alignment")
    raw = decode_payload(payload)
    expected_length, expected_crc = struct.unpack_from("<II", metadata, 80)
    if len(raw) != expected_length or vendor_crc(raw) != expected_crc:
        raise PackageError("Decoded image length or manufacturer CRC mismatch")
    sp, reset = struct.unpack_from("<II", raw)
    if sp != 0x20001BA8 or not reset & 1 or not FLASH_BASE < reset < FLASH_BASE + len(raw):
        raise PackageError("Unexpected DM30 vector header")
    return FirmwarePackage(tuple(records), metadata, payload, raw, identity, version, sha256(data))


def _data_record(payload: bytes) -> bytes:
    body = b"\xC4" + struct.pack("<H", len(payload) + 9) + bytes.fromhex("00 0b 03 00") + payload
    return body + struct.pack("<H", checksum(body))


def build_container(reference: bytes, raw: bytes) -> bytes:
    if sha256(reference) != REFERENCE_SHA256:
        raise PackageError("Build source is not the exact official DM30 1.2.9 reference")
    original = parse_container(reference)
    if sha256(original.raw) != REFERENCE_RAW_SHA256:
        raise PackageError("Decoded reference hash mismatch")
    if not 0x2000 <= len(raw) <= MAX_RAW_SIZE or len(raw) % 4:
        raise PackageError("Invalid candidate application size")
    if raw[:64] != original.raw[:64]:
        raise PackageError("Candidate changed the reset/exception vectors")
    marker = b"P0KT02DM30"
    marker_at = original.raw.find(marker)
    if marker_at < 0 or raw[marker_at:marker_at + len(marker)] != marker:
        raise PackageError("Candidate changed the embedded model marker")
    metadata = bytearray(original.metadata)
    struct.pack_into("<II", metadata, 80, len(raw), vendor_crc(raw))
    struct.pack_into("<H", metadata, 88, checksum(metadata[:88]))
    encoded = encode_payload(raw)
    result = RESET_RECORD + metadata + b"".join(_data_record(encoded[i:i + 256])
                                               for i in range(0, len(encoded), 256))
    checked = parse_container(result)
    if checked.raw != raw or checked.metadata[:80] != original.metadata[:80]:
        raise PackageError("Container roundtrip failed")
    return result
