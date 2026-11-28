"""Strict named DM30 settings codec; no transport, updates or device I/O.

Only individually audited main-bank controls belong in SETTINGS. The one fixed
vendor factory-reset packet has a separate explicit-confirmation builder; no
arbitrary low/middle-bank, persistence or bootloader command is representable.
"""
from __future__ import annotations

from dataclasses import dataclass

try:
    from .protocol import checksum16
    from .equalizer import EQ_REGISTERS
except ImportError:
    from protocol import checksum16
    from equalizer import EQ_REGISTERS


class SettingsError(ValueError):
    pass


@dataclass(frozen=True)
class SettingSpec:
    name: str
    register: int
    minimum: int
    maximum: int
    kind: str = "int"
    choices: tuple = ()
    signed: bool = False
    scale_numerator: int = 1
    scale_denominator: int = 1
    offset: int = 0
    read_only: bool = False
    evidence: str = ""
    boolean_values: tuple = ()
    boolean_read_aliases: tuple = ()

    def __post_init__(self):
        if (not self.name or not 0x2000 <= self.register <= 0x2089
                or self.minimum > self.maximum or self.kind not in ("int", "bool")
                or self.scale_numerator <= 0 or self.scale_denominator <= 0):
            raise SettingsError("Invalid named main-bank setting specification")
        if self.boolean_values and (self.kind != "bool" or len(self.boolean_values) != 2
                                    or len(set(self.boolean_values)) != 2
                                    or any(type(value) is not int or not 0 <= value <= 65535
                                           for value in self.boolean_values)):
            raise SettingsError("Invalid boolean wire values")
        if self.boolean_read_aliases and (self.kind != "bool" or len(self.boolean_read_aliases) != 2
                                         or any(type(group) is not tuple or not group
                                                or any(type(value) is not int or not 0 <= value <= 65535
                                                       for value in group)
                                                for group in self.boolean_read_aliases)
                                         or set(self.boolean_read_aliases[0]) & set(self.boolean_read_aliases[1])):
            raise SettingsError("Invalid boolean readback aliases")

    def encode(self, value):
        if self.read_only:
            raise SettingsError(f"{self.name} is read-only")
        if self.kind == "bool":
            if type(value) is not bool:
                raise SettingsError(f"{self.name} requires a boolean")
            numeric = int(value)
            if self.boolean_values:
                return self.boolean_values[numeric]
        else:
            if type(value) is not int:
                raise SettingsError(f"{self.name} requires an integer")
            numeric = value
        if not self.minimum <= numeric <= self.maximum or (self.choices and numeric not in self.choices):
            raise SettingsError(f"{self.name} is outside its audited range")
        # The audited vendor sliders use integer truncation when scaling.
        raw = int(numeric * self.scale_numerator / self.scale_denominator) + self.offset
        if self.signed:
            if not -32768 <= raw <= 32767:
                raise SettingsError("Signed value exceeds a halfword")
            return raw & 0xFFFF
        if not 0 <= raw <= 65535:
            raise SettingsError("Value exceeds a halfword")
        return raw

    def decode(self, raw):
        if type(raw) is not int or not 0 <= raw <= 65535:
            raise SettingsError("Device value is not a uint16")
        if self.kind == "bool" and self.boolean_read_aliases:
            for value, group in enumerate(self.boolean_read_aliases):
                if raw in group:
                    return bool(value)
            raise SettingsError(f"Device {self.name} is outside its audited boolean aliases")
        if self.kind == "bool" and self.boolean_values:
            if raw not in self.boolean_values:
                raise SettingsError(f"Device {self.name} is outside its audited boolean values")
            return bool(self.boolean_values.index(raw))
        numeric = raw - 65536 if self.signed and raw >= 32768 else raw
        value = int(round((numeric - self.offset) * self.scale_denominator / self.scale_numerator))
        if not self.minimum <= value <= self.maximum or (self.choices and value not in self.choices):
            raise SettingsError(f"Device {self.name} is outside its audited range")
        return bool(value) if self.kind == "bool" else value

    def matches_readback(self, raw, requested):
        if self.kind == "bool" and self.boolean_read_aliases:
            return self.decode(raw) is requested
        return raw == self.encode(requested)

    def metadata(self):
        result = {"min": self.minimum, "max": self.maximum, "step": 1,
                  "kind": self.kind, "read_only": self.read_only}
        if self.choices:
            result["choices"] = list(self.choices)
        return result


# Vendor setters and decoded MCU path: vendor-analysis/FINDINGS.md and
# layout-v2/FINDINGS.md. Other controls are added only after their own audit.
SETTINGS = {
    spec.name: spec for spec in (
        SettingSpec("gain", 0x2023, 0, 100,
                    evidence="official-dm30-control-mapping.json;1400E5380/140116BA0"),
        SettingSpec("headphone_volume", 0x2030, 0, 100,
                    evidence="official-dm30-control-mapping.json;1400E45E0/140116820"),
        SettingSpec("mute", 0x2022, 0, 1, kind="bool",
                    evidence="official-dm30-control-mapping.json;1400E56F0/140116C90"),
        SettingSpec("monitor", 0x2031, 0, 1, kind="bool", boolean_values=(3000, 2000),
                    evidence="1400E5470/140116160; actual app-identity-readonly.json On=2000"),
        SettingSpec("lighting_linkage", 0x2039, 0, 1, kind="bool",
                    boolean_read_aliases=((0, 16), (1, 17)),
                    evidence="vendor1400E47C0/1401165E0; MCU080052D0 normalizesbit0 plus0x10"),
        SettingSpec("tone", 0x2032, 0, 3, choices=(0, 1, 2, 3),
                    evidence="official-dm30-control-mapping.json;1400DCC00/140117110"),
        SettingSpec("eq_preset", 0x2025, 0, 3, choices=(0, 1, 2, 3),
                    evidence="official-dm30-control-mapping.json;1400E7CC0/140116A90"),
        SettingSpec("limiter_enabled", 0x202C, 0, 1, kind="bool",
                    evidence="official-dm30-control-mapping.json;1400EC480/1401166A0"),
        SettingSpec("limiter_threshold", 0x202D, -40, 0, scale_numerator=10, offset=2000,
                    evidence="official-dm30-control-mapping.json;1400E8E60/140116890"),
        SettingSpec("compressor_enabled", 0x2026, 0, 1, kind="bool",
                    evidence="official-dm30-control-mapping.json;1400EC480/140116520"),
        SettingSpec("compressor_threshold", 0x2027, -80, 0, scale_numerator=10, offset=2000,
                    evidence="official-dm30-control-mapping.json;1400E8E60/140116390"),
        SettingSpec("noise_enabled", 0x203A, 0, 1, kind="bool",
                    evidence="official-dm30-control-mapping.json;1400EC480/140116760"),
        SettingSpec("noise_amount", 0x203B, 0, 40, scale_numerator=10, offset=1200,
                    evidence="official-dm30-control-mapping.json;1400E8E60/140117330"),
        SettingSpec("level_show", 0x2089, 0, 1, kind="bool", boolean_values=(1, 0),
                    evidence="1400CCE20 Closed=1/Opened=0;1400F06B0->140117D60"),
        SettingSpec("processing_mode", 0x2035, 0, 1, choices=(0, 1),
                    evidence="open_basic1400F1810/open_high1400F1EC0->140115E80; explicit transition only"),
        SettingSpec("rgb_enabled", 0x2036, 0, 1, kind="bool",
                    evidence="vendor light_switch_click / scalar2036"),
        SettingSpec("rgb_brightness", 0x2037, 0, 100,
                    evidence="vendor light_change_value / scalar2037"),
        SettingSpec("rgb_mode", 0x2038, 0, 7,
                    evidence="vendor rgb_btn_click / scalar2038"),
    )
}

IDENTITY_REGISTERS = (0x000B, 0x000C, 0x000D, 0x0010, 0x0011, 0x0012,
                      0x001E, 0x001F, 0x0020, 0x0021, 0x0022, 0x0023, 0x0024)

# Original PID0101, MCU>=1.2.4 vendor140115430 six scalar setters. These
# are used ONLY for an explicit Standard/Advanced transition, never startup.
PROCESSING_MODE_DEFAULTS = (("compressor_enabled", False), ("compressor_threshold", 0),
                            ("limiter_enabled", False), ("limiter_threshold", 0),
                            ("noise_enabled", False), ("noise_amount", 35))


def validate_catalog(catalog):
    if type(catalog) is not dict or any(not isinstance(spec, SettingSpec) or name != spec.name
                                        for name, spec in catalog.items()):
        raise SettingsError("A named SettingSpec catalog is required")
    if len({spec.register for spec in catalog.values()}) != len(catalog):
        raise SettingsError("Setting registers must be unique")
    return dict(catalog)


def _packet(opcode, payload):
    total = 7 + len(payload)
    if opcode not in (3, 4) or not 7 <= total <= 63:
        raise SettingsError("Unsupported ordinary parameter packet")
    prefix = bytes((0xC4, total, 0, 0, opcode)) + payload
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def build_read_request(registers, *, catalog=SETTINGS, include_equalizer=False):
    allowed = {spec.register for spec in catalog.values()}
    if type(include_equalizer) is not bool:
        raise SettingsError("EQ query permission must be an explicit boolean")
    if include_equalizer:
        allowed.update(EQ_REGISTERS)
    if (type(registers) not in (tuple, list) or not 1 <= len(registers) <= 12
            or len(set(registers)) != len(registers)
            or any(type(register) is not int or register not in allowed for register in registers)):
        raise SettingsError("Read request must name one to12 unique audited controls")
    return _packet(4, b"".join(register.to_bytes(2, "little") for register in registers))


def build_identity_read_request(registers):
    if (type(registers) not in (tuple, list) or not 1 <= len(registers) <= 12
            or len(set(registers)) != len(registers)
            or any(type(register) is not int or register not in IDENTITY_REGISTERS for register in registers)):
        raise SettingsError("Identity reads are limited to the verified version/serial registers")
    return _packet(4, b"".join(register.to_bytes(2, "little") for register in registers))


def decode_identity(values):
    if set(values) != set(IDENTITY_REGISTERS):
        raise SettingsError("Incomplete verified identity response")
    versions = {}
    for name, registers in (("mcu_version", (0x000B, 0x000C, 0x000D)),
                            ("dsp_version", (0x0010, 0x0011, 0x0012))):
        parts = [values[register] for register in registers]
        if any(type(part) is not int or not 0 <= part <= 255 for part in parts):
            raise SettingsError("Invalid exposed version fields")
        versions[name] = ".".join(map(str, parts))
    serial = b"".join(values[register].to_bytes(2, "little") for register in range(0x001E, 0x0025))
    serial = serial.split(b"\0", 1)[0]
    if not serial or any(value < 32 or value > 126 for value in serial):
        raise SettingsError("Invalid exposed device serial")
    return {"model": "DM30", **versions, "serial_number": serial.decode("ascii")}


def build_setting_request(name, value, *, catalog=SETTINGS):
    if type(name) is not str or name not in catalog:
        raise SettingsError("Unsupported named setting")
    spec = catalog[name]
    raw = spec.encode(value)
    return _packet(3, spec.register.to_bytes(2, "little") + raw.to_bytes(2, "little"))


def build_factory_reset_request(*, confirmed=False):
    """Exact vendor reset100A=1, never part of the generic settings API."""
    if confirmed is not True:
        raise SettingsError("Factory reset requires explicit boolean confirmation")
    # window_pm481.reset_action1400F4470 ->140106340. Its report offset5
    # dword is0x01100A03: opcode03/address100A/value0001. MCU100A restores
    # fixed configuration defaults; this is not a firmware/update command.
    return _packet(3, bytes.fromhex("0A 10 01 00"))


def decode_meter(raw):
    """Vendor2034 display scale, established in1400E6E60 case34.

    The vendor subtracts2000, divides by10 towardzero, adds35 and caps its
    bar at35. The continuous value is published in vendor dB units, without
    claiming independent calibration or interpreting2035 as the same channel.
    """
    if type(raw) is not int or not 0 <= raw <= 65535:
        raise SettingsError("Meter value must be an unsigned halfword")
    decibels = (raw - 2000) / 10.0
    bar_steps = max(0, min(35, int(decibels) + 35))
    normalized = bar_steps / 35.0
    return {"source": "2034", "raw": raw, "level_db": decibels, "db": decibels,
            "normalized": normalized, "percent": round(normalized * 100, 1),
            "unit": "vendor dB scale", "calibrated": False}


def parse_parameter_report(report, *, allowed_identity=()):
    """Exact padded64B C4 main-bank parameter notification/read response."""
    if type(report) is not bytes or len(report) != 64 or report[:2] != b"\x4B\xC4":
        raise SettingsError("Expected a complete64-byte4B/C4 parameter response")
    size = int.from_bytes(report[2:4], "little")
    if not 11 <= size <= 63 or (size - 7) % 4 or any(report[1 + size:]):
        raise SettingsError("Invalid parameter response size or padding")
    packet = report[1:1 + size]
    if (packet[3] != 0 or packet[4] not in (3, 4)
            or int.from_bytes(packet[-2:], "little") != checksum16(packet[:-2])):
        raise SettingsError("Invalid parameter response route/opcode/checksum")
    pairs = {}
    for offset in range(5, size - 2, 4):
        register = int.from_bytes(packet[offset:offset + 2], "little")
        permitted = 0x2000 <= register <= 0x2089 or (packet[4] == 4 and register in allowed_identity
                                                     and register in IDENTITY_REGISTERS)
        if not permitted or register in pairs:
            raise SettingsError("Unexpected or duplicate main-bank parameter")
        pairs[register] = int.from_bytes(packet[offset + 2:offset + 4], "little")
    return packet[4], pairs


def parse_write_ack(report):
    """Exact ordinary opcode03 acknowledgement, accepted only in its phase.

    Actual gain NOOP capture:4B C4 09 00 00 02 00 00 31 FF +54 zero bytes.
    A successful ACK only confirms acceptance; a separate correlated opcode04
    readback is still required before any setting is called applied.
    """
    if type(report) is not bytes or len(report) != 64 or report[:2] != b"\x4B\xC4":
        raise SettingsError("Expected a complete64-byte ordinary write acknowledgement")
    if report[2:6] != bytes.fromhex("09 00 00 02") or any(report[10:]):
        raise SettingsError("Unexpected write acknowledgement length/route/opcode/padding")
    packet = report[1:10]
    if int.from_bytes(packet[-2:], "little") != checksum16(packet[:-2]):
        raise SettingsError("Invalid write acknowledgement checksum")
    status = int.from_bytes(packet[5:7], "little")
    if status != 0:
        raise SettingsError(f"Device rejected the write with acknowledgement status{status}")
    return status
