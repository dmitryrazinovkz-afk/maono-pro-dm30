"""Pure file codec for Beatrice VST state inside Pedalboard/JUCE raw_state.

No plugin imports or execution, audio devices, network, or source modification.
Format derived from the supplied Beatrice rc.3 C++ source and initial_state.bin.
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import json
from pathlib import Path
import re
import struct
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ALPHABET = b".ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+"
INDEX = {character: index for index, character in enumerate(ALPHABET)}
COMPONENT = re.compile(rb"<IComponent(?:\s[^>]*)?>([^<]*)</IComponent>")
MAX_STATE = 16 * 1024 * 1024


def juce_decode(token: bytes) -> bytes:
    count_text, separator, coded = token.partition(b".")
    if not separator or not count_text.isdigit():
        raise ValueError("Invalid JUCE decimal byte-count prefix")
    count = int(count_text)
    if count > MAX_STATE or len(coded) != (count * 8 + 5) // 6:
        raise ValueError("Unexpected JUCE encoded length")
    result = bytearray()
    value = bits = 0
    for character in coded:
        if character not in INDEX:
            raise ValueError("Invalid JUCE base64 character")
        value |= INDEX[character] << bits
        bits += 6
        while bits >= 8:
            result.append(value & 255)
            value >>= 8
            bits -= 8
    if len(result) != count or value:
        raise ValueError("Invalid JUCE byte-count or nonzero padding")
    return bytes(result)


def juce_encode(data: bytes) -> bytes:
    coded = bytearray()
    value = bits = 0
    for byte in data:
        value |= byte << bits
        bits += 8
        while bits >= 6:
            coded.append(ALPHABET[value & 63])
            value >>= 6
            bits -= 6
    if bits:
        coded.append(ALPHABET[value & 63])
    return str(len(data)).encode("ascii") + b"." + coded


@dataclass(frozen=True)
class Record:
    parameter_id: int
    type_index: int
    raw: bytes
    value: int | float | str


def parse_component(component: bytes) -> list[Record]:
    if len(component) < 4:
        raise ValueError("Missing Beatrice component length")
    size = struct.unpack_from("<i", component)[0]
    if size != len(component) - 4:
        raise ValueError("Beatrice component length mismatch")
    cursor = 4
    records = []
    seen = set()
    while cursor < len(component):
        start = cursor
        if cursor + 6 > len(component):
            raise ValueError("Truncated parameter header")
        parameter_id, type_index = struct.unpack_from("<hi", component, cursor)
        cursor += 6
        if parameter_id in seen:
            raise ValueError("Duplicate parameter ID")
        seen.add(parameter_id)
        if type_index == 0:
            if cursor + 4 > len(component):
                raise ValueError("Truncated integer parameter")
            value = struct.unpack_from("<i", component, cursor)[0]
            cursor += 4
        elif type_index == 1:
            if cursor + 8 > len(component):
                raise ValueError("Truncated double parameter")
            value = struct.unpack_from("<d", component, cursor)[0]
            cursor += 8
        elif type_index == 2:
            if cursor + 4 > len(component):
                raise ValueError("Truncated string length")
            length = struct.unpack_from("<i", component, cursor)[0]
            cursor += 4
            if length < 0 or cursor + length > len(component):
                raise ValueError("Invalid UTF-8 parameter length")
            value = component[cursor:cursor + length].decode("utf-8")
            cursor += length
        else:
            raise ValueError(f"Unknown Beatrice type index {type_index}")
        records.append(Record(parameter_id, type_index, component[start:cursor], value))
    if not records:
        raise ValueError("Empty Beatrice state")
    return records


@dataclass(frozen=True)
class Envelope:
    xml: bytes
    trailer: bytes
    component_span: tuple[int, int]
    component: bytes
    records: tuple[Record, ...]

    def rebuild(self, component: bytes) -> bytes:
        start, end = self.component_span
        xml = self.xml[:start] + juce_encode(component) + self.xml[end:]
        return b"VC2!" + struct.pack("<I", len(xml)) + xml + self.trailer


def decode_state(data: bytes) -> Envelope:
    if len(data) < 9 or len(data) > MAX_STATE or data[:4] != b"VC2!":
        raise ValueError("Expected bounded JUCE VC2! raw_state")
    xml_size = struct.unpack_from("<I", data, 4)[0]
    if xml_size == 0 or 8 + xml_size > len(data):
        raise ValueError("Invalid XML byte length")
    xml = data[8:8 + xml_size]
    trailer = data[8 + xml_size:]
    if trailer != b"\0":
        raise ValueError("Expected exactly one trailing JUCE NUL")
    if ET.fromstring(xml).tag != "VST3PluginState":
        raise ValueError("Unexpected plugin-state XML root")
    matches = list(COMPONENT.finditer(xml))
    if len(matches) != 1:
        raise ValueError("Expected exactly one IComponent")
    match = matches[0]
    token = match.group(1)
    component = juce_decode(token)
    if juce_encode(component) != token:
        raise ValueError("JUCE token does not round-trip canonically")
    return Envelope(xml, trailer, match.span(1), component, tuple(parse_component(component)))


def patch_state(data: bytes, *, model_path: str | None = None,
                voice_id: int | None = None) -> bytes:
    envelope = decode_state(data)
    if model_path is not None and (not model_path or "\0" in model_path):
        raise ValueError("Model path must be nonempty UTF-8 text without NUL")
    if voice_id is not None and (type(voice_id) is not int or not 0 <= voice_id < 256):
        raise ValueError("Voice must be an integer ID in 0..255")
    chunks = []
    found_model = found_voice = False
    for record in envelope.records:
        if record.parameter_id == 1:
            if record.type_index != 2:
                raise ValueError("Model parameter does not have UTF-8 type")
            found_model = True
            if model_path is not None:
                encoded = model_path.encode("utf-8")
                chunks.append(struct.pack("<hii", 1, 2, len(encoded)) + encoded)
                continue
        if record.parameter_id == 2:
            if record.type_index != 0:
                raise ValueError("Voice parameter does not have integer type")
            found_voice = True
            if voice_id is not None:
                chunks.append(struct.pack("<hii", 2, 0, voice_id))
                continue
        # Preserve other records byte-for-byte, including exact float bits/order.
        chunks.append(record.raw)
    if not found_model or not found_voice:
        raise ValueError("Original Model/Voice records are missing")
    payload = b"".join(chunks)
    result = envelope.rebuild(struct.pack("<i", len(payload)) + payload)
    changed = decode_state(result)
    for old_record, new_record in zip(envelope.records, changed.records, strict=True):
        if old_record.parameter_id not in (1, 2) and old_record.raw != new_record.raw:
            raise AssertionError("An unrelated parameter changed")
    return result


def summary(data: bytes) -> dict:
    envelope = decode_state(data)
    return {
        "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest(),
        "component_bytes": len(envelope.component), "record_count": len(envelope.records),
        "parameters": {str(r.parameter_id): r.value for r in envelope.records
                       if r.parameter_id in range(1, 15)},
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--model")
    parser.add_argument("--voice", type=int)
    args = parser.parse_args()
    data = args.input.read_bytes()
    assert patch_state(data) == data, "Original state did not round-trip byte-identically"
    result = patch_state(data, model_path=args.model, voice_id=args.voice)
    if args.output:
        output = args.output.resolve()
        if not output.is_relative_to(HERE) or output == args.input.resolve():
            raise ValueError("Write only a distinct state file inside this test directory")
        output.write_bytes(result)
    print(json.dumps({"roundtrip_identical": True, "plugin_executed": False,
                      "input": summary(data), "result": summary(result)}, ensure_ascii=False))


if __name__ == "__main__":
    main()
