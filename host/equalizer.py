"""Pure, fixed-register DM30 1.2.9 custom-EQ codec; no device or network I/O.

Audited vendor path: reference/custom-eq-packet-audit.md. The application must
read the complete current EQ state before constructing an explicit user apply.
Only gain/enable/selector words are written; frequency/Q/type words stay intact.
"""
from __future__ import annotations

try:
    from .protocol import checksum16
except ImportError:
    from protocol import checksum16

KEYS3 = ("eq3_100", "eq3_1000", "eq3_10000")
KEYS7 = ("eq7_63", "eq7_160", "eq7_400", "eq7_1000", "eq7_2500", "eq7_6300", "eq7_16000")
GAIN_KEYS = KEYS3 + KEYS7
GAIN_REGISTERS = tuple(0x2041 + 5 * index for index in range(10))
ENABLE_REGISTERS = tuple(0x203E + 5 * index for index in range(10))
SELECTOR_REGISTER = 0x2025
EQ_REGISTERS = (SELECTOR_REGISTER,) + GAIN_REGISTERS + ENABLE_REGISTERS
EQUALIZER_FIELDS = frozenset(("eq_mode", "eq_custom_enabled") + GAIN_KEYS)
APPLY_DELAY_SECONDS = 0.5
_SELECTORS = frozenset((0, 1, 2, 3, 4, 16, 17, 18, 19, 20))


class EqualizerError(ValueError):
    pass


def equalizer_metadata():
    """Fresh UI metadata: gain values are integer tenths, not whole dB."""
    return {"eq_mode": {"min": 0, "max": 1, "step": 1, "kind": "int", "choices": [0, 1]},
            "eq_custom_enabled": {"min": 0, "max": 1, "step": 1, "kind": "bool"},
            **{name: {"min": -120, "max": 120, "step": 1, "kind": "int",
                      "display_divisor": 10, "unit": "dB"} for name in GAIN_KEYS}}


def validate_equalizer(data):
    """Return a detached validated 12-field user request; never add defaults."""
    if type(data) is not dict or set(data) != EQUALIZER_FIELDS:
        raise EqualizerError("Custom EQ requires exactly mode, enabled and all ten gain fields")
    if type(data["eq_mode"]) is not int or data["eq_mode"] not in (0, 1):
        raise EqualizerError("eq_mode must be integer0 (three bands) or1 (seven bands)")
    if type(data["eq_custom_enabled"]) is not bool:
        raise EqualizerError("eq_custom_enabled must be a boolean")
    for name in GAIN_KEYS:
        if type(data[name]) is not int or not -120 <= data[name] <= 120:
            raise EqualizerError(f"{name} must be integer tenths of dB from-120 through120")
    return {"eq_mode": data["eq_mode"], "eq_custom_enabled": data["eq_custom_enabled"],
            **{name: data[name] for name in GAIN_KEYS}}


def preset_value(preset):
    """Official main preset buttons write literal0..3, clearing family bit4."""
    if type(preset) is not int or preset not in (0, 1, 2, 3):
        raise EqualizerError("Preset must be an integer from0 through3")
    return preset


def _selector(data):
    return (0x10 if data["eq_mode"] else 0) + (4 if data["eq_custom_enabled"] else 0)


def expected_equalizer_registers(data):
    """Desired exact21-word readback for this explicit full custom-EQ apply."""
    data = validate_equalizer(data)
    enabled = data["eq_custom_enabled"]
    mode = data["eq_mode"]
    return {SELECTOR_REGISTER: _selector(data),
            **{register: 2000 + data[name] for name, register in zip(GAIN_KEYS, GAIN_REGISTERS)},
            **{register: int(enabled and ((index < 3) == (mode == 0)))
               for index, register in enumerate(ENABLE_REGISTERS)}}


def _report(pairs):
    # This builder is private and receives the fixed11-pair vectors below.
    if len(pairs) != 11 or len({register for register, _ in pairs}) != 11:
        raise EqualizerError("Expected exactly eleven distinct audited EQ pairs")
    if any(register not in EQ_REGISTERS or type(value) is not int or not 0 <= value <= 65535
           for register, value in pairs):
        raise EqualizerError("EQ pair is outside the fixed audited register/value domain")
    payload = b"".join(register.to_bytes(2, "little") + value.to_bytes(2, "little")
                       for register, value in pairs)
    prefix = bytes((0xC4, 7 + len(payload), 0, 0, 3)) + payload
    packet = prefix + checksum16(prefix).to_bytes(2, "little")
    return b"\x4B" + packet + bytes(63 - len(packet))


def build_equalizer_reports(data):
    """Vendor Confirm order: selector+ten gains, then selector+ten enable flags.

    The caller owns transport, reply correlation and the500ms phase interval;
    this pure function neither sleeps nor opens a device.
    """
    expected = expected_equalizer_registers(data)
    selector = (SELECTOR_REGISTER, expected[SELECTOR_REGISTER])
    gains = (selector,) + tuple((register, expected[register]) for register in GAIN_REGISTERS)
    enables = (selector,) + tuple((register, expected[register]) for register in ENABLE_REGISTERS)
    return (_report(gains), _report(enables))


def decode_equalizer(raw_values):
    """Decode complete readback without clamping, rewriting or adding defaults.

    Accept a larger integer-keyed readback map and inspect only the21 fixed EQ
    words. Missing/malformed raw words raise. Valid uint16 values outside the
    audited UI domain remain in raw_values; corresponding settings become None
    and value_errors records why. No unknown saved state becomes a new write.
    """
    if type(raw_values) is not dict or not set(EQ_REGISTERS) <= set(raw_values):
        raise EqualizerError("All21 audited EQ words must have been read first")
    raw = {register: raw_values[register] for register in EQ_REGISTERS}
    if any(type(value) is not int or not 0 <= value <= 65535 for value in raw.values()):
        raise EqualizerError("Raw EQ words must be uint16 integers")
    settings, errors = {}, {}
    selector = raw[SELECTOR_REGISTER]
    if selector in _SELECTORS:
        settings.update(eq_mode=int(selector >= 16), eq_custom_enabled=(selector & 0xF) == 4)
        preset = selector & 0xF
    else:
        settings.update(eq_mode=None, eq_custom_enabled=None)
        preset = None
        errors["eq_mode"] = "Saved EQ selector is outside the audited0..4/16..20 families"
        errors["eq_custom_enabled"] = errors["eq_mode"]
    for name, register in zip(GAIN_KEYS, GAIN_REGISTERS):
        gain = raw[register] - 2000
        settings[name] = gain if -120 <= gain <= 120 else None
        if settings[name] is None:
            errors[name] = "Saved gain is outside the audited-12.0..12.0dB UI range"
    flags = [raw[register] for register in ENABLE_REGISTERS]
    if any(value not in (0, 1) for value in flags):
        errors["enable_flags"] = "Saved EQ enable words contain an unknown nonboolean value"
    elif selector in _SELECTORS:
        enabled = settings["eq_custom_enabled"]
        mode = settings["eq_mode"]
        expected_flags = [int(enabled and ((index < 3) == (mode == 0))) for index in range(10)]
        if flags != expected_flags:
            errors["enable_flags"] = "Saved EQ enable mask differs from its selected3/7-band family"
    return {"settings": settings, "ranges": equalizer_metadata(),
            "supported": list(("eq_mode", "eq_custom_enabled") + GAIN_KEYS),
            "raw_values": raw, "value_errors": errors,
            "selector": selector, "preset": preset, "enable_flags": flags}
