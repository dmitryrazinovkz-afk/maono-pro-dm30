"""Pure Custom EQ packet/domain tests, no native transport or device I/O."""
from pathlib import Path
import io
import json
import sys
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from host.equalizer import (KEYS3, KEYS7, GAIN_KEYS, GAIN_REGISTERS, ENABLE_REGISTERS,
                            SELECTOR_REGISTER, EQ_REGISTERS, APPLY_DELAY_SECONDS,
                            EqualizerError, validate_equalizer, build_equalizer_reports,
                            expected_equalizer_registers, decode_equalizer,
                            equalizer_metadata, preset_value)


def profile(mode=0, enabled=True):
    return {"eq_mode": mode, "eq_custom_enabled": enabled, **{key: 0 for key in GAIN_KEYS}}


def read_pairs(report):
    size = int.from_bytes(report[2:4], "little")
    return [(int.from_bytes(report[i:i+2], "little"), int.from_bytes(report[i+2:i+4], "little"))
            for i in range(6, size - 1, 4)]


class EqualizerTests(unittest.TestCase):
    def test_static_vendor_confirm_wire_vectors(self):
        values = profile()
        values.update(eq3_100=-120, eq3_1000=0, eq3_10000=120)
        gains, enables = build_equalizer_reports(values)
        expected_gains = bytes.fromhex(
            "4b c4 33 00 00 03 25 20 04 00 41 20 58 07 46 20 d0 07 "
            "4b 20 48 08 50 20 d0 07 55 20 d0 07 5a 20 d0 07 5f 20 d0 07 "
            "64 20 d0 07 69 20 d0 07 6e 20 d0 07 ab f2") + bytes(12)
        expected_enables = bytes.fromhex(
            "4b c4 33 00 00 03 25 20 04 00 3e 20 01 00 43 20 01 00 "
            "48 20 01 00 4d 20 00 00 52 20 00 00 57 20 00 00 5c 20 00 00 "
            "61 20 00 00 66 20 00 00 6b 20 00 00 2d fa") + bytes(12)
        self.assertEqual(gains, expected_gains)
        self.assertEqual(enables, expected_enables)

    def test_exact_header_checksum_padding_and_phase_order(self):
        reports = build_equalizer_reports(profile(1))
        self.assertEqual(APPLY_DELAY_SECONDS, 0.5)
        for report in reports:
            self.assertEqual(len(report), 64)
            self.assertEqual(report[:6], bytes.fromhex("4B C4 33 00 00 03"))
            packet = report[1:52]
            self.assertEqual((sum(packet[:-2]) + int.from_bytes(packet[-2:], "little")) & 0xFFFF, 0)
            self.assertEqual(report[52:], bytes(12))
            self.assertEqual(len(read_pairs(report)), 11)
        self.assertEqual([r for r, _ in read_pairs(reports[0])], [0x2025] + list(GAIN_REGISTERS))
        self.assertEqual([r for r, _ in read_pairs(reports[1])], [0x2025] + list(ENABLE_REGISTERS))

    def test_all_mode_enable_combinations_preserve_families(self):
        for mode, enabled, selector, flags in (
            (0, False, 0, [0]*10), (0, True, 4, [1]*3+[0]*7),
            (1, False, 16, [0]*10), (1, True, 20, [0]*3+[1]*7)):
            with self.subTest(mode=mode, enabled=enabled):
                expected = expected_equalizer_registers(profile(mode, enabled))
                self.assertEqual(expected[0x2025], selector)
                self.assertEqual([expected[register] for register in ENABLE_REGISTERS], flags)
                report = build_equalizer_reports(profile(mode, enabled))[1]
                self.assertEqual(dict(read_pairs(report)), {0x2025: selector, **dict(zip(ENABLE_REGISTERS, flags))})

    def test_only_audited_gain_enable_selector_words_are_written(self):
        self.assertEqual(len(EQ_REGISTERS), 21)
        self.assertEqual(len(set(EQ_REGISTERS)), 21)
        self.assertEqual(GAIN_REGISTERS, (0x2041,0x2046,0x204B,0x2050,0x2055,0x205A,0x205F,0x2064,0x2069,0x206E))
        writes = set().union(*(dict(read_pairs(r)) for r in build_equalizer_reports(profile())))
        self.assertEqual(writes, set(EQ_REGISTERS))
        self.assertNotIn(0x2039, writes)  # Existing mute/RGB linkage must not be hit by old-layout addressing.
        self.assertNotIn(0x100A, writes)  # Device factory reset.
        self.assertNotIn(0x2022, writes)  # Mute.
        for enable in ENABLE_REGISTERS:
            self.assertTrue({enable+1, enable+2, enable+4}.isdisjoint(writes))

    def test_decode_roundtrip_reads_all_ten_saved_gains_without_rewriting(self):
        for mode in (0, 1):
            for enabled in (False, True):
                wanted = profile(mode, enabled)
                wanted.update({name: -120 + index*24 for index, name in enumerate(GAIN_KEYS)})
                raw = expected_equalizer_registers(wanted)
                raw[0x2023] = 80  # A larger full-device snapshot is acceptable.
                original = dict(raw)
                decoded = decode_equalizer(raw)
                self.assertEqual(decoded["settings"], wanted)
                self.assertEqual(decoded["value_errors"], {})
                self.assertEqual(raw, original)
                self.assertEqual(set(decoded["raw_values"]), set(EQ_REGISTERS))

    def test_unknown_saved_values_are_preserved_and_never_clamped_to_defaults(self):
        raw = expected_equalizer_registers(profile())
        raw[SELECTOR_REGISTER] = 0x9999
        raw[GAIN_REGISTERS[0]] = 1
        raw[ENABLE_REGISTERS[0]] = 17
        decoded = decode_equalizer(raw)
        self.assertIsNone(decoded["settings"]["eq_mode"])
        self.assertIsNone(decoded["settings"]["eq_custom_enabled"])
        self.assertIsNone(decoded["settings"][KEYS3[0]])
        self.assertEqual(decoded["raw_values"], raw)
        self.assertIn("enable_flags", decoded["value_errors"])
        self.assertIn(KEYS3[0], decoded["value_errors"])
        with self.assertRaises(EqualizerError):
            validate_equalizer(decoded["settings"])

    def test_inconsistent_enable_mask_is_reported_without_changing_raw_state(self):
        raw = expected_equalizer_registers(profile())
        raw[ENABLE_REGISTERS[-1]] = 1
        decoded = decode_equalizer(raw)
        self.assertIn("enable_flags", decoded["value_errors"])
        self.assertEqual(decoded["raw_values"][ENABLE_REGISTERS[-1]], 1)

    def test_missing_or_malformed_raw_words_are_rejected(self):
        good = expected_equalizer_registers(profile())
        bad = dict(good); del bad[GAIN_REGISTERS[0]]
        with self.assertRaises(EqualizerError): decode_equalizer(bad)
        for value in (True, -1, 65536, 2000.0, "2000", None):
            bad = dict(good); bad[GAIN_REGISTERS[0]] = value
            with self.subTest(value=value), self.assertRaises(EqualizerError): decode_equalizer(bad)

    def test_user_requests_have_exact_fields_and_types(self):
        good = profile()
        cases = [None, [], {"eq_mode": 0}, {**good, "register": 0x100A}]
        cases += [{**good, "eq_mode": value} for value in (True, -1, 2, "0", 0.0)]
        cases += [{**good, "eq_custom_enabled": value} for value in (0, 1, "true", None)]
        cases += [{**good, KEYS7[0]: value} for value in (True, -121, 121, 1.5, float("nan"), "0")]
        for bad in cases:
            with self.subTest(bad=bad), self.assertRaises(EqualizerError): build_equalizer_reports(bad)

    def test_metadata_explains_tenths_and_returns_detached_values(self):
        metadata = equalizer_metadata()
        for key in GAIN_KEYS:
            self.assertEqual(metadata[key], {"min": -120, "max": 120, "step": 1,
                                            "kind": "int", "display_divisor": 10, "unit": "dB"})
        metadata[KEYS3[0]]["max"] = 999
        self.assertEqual(equalizer_metadata()[KEYS3[0]]["max"], 120)
        self.assertEqual(len(validate_equalizer(profile())), 12)

    def test_stock_buttons_clear_seven_band_family_without_rewriting_bands(self):
        saved = expected_equalizer_registers(profile(mode=1, enabled=True))
        self.assertEqual(saved[SELECTOR_REGISTER], 0x14)
        for preset in range(4):
            with self.subTest(preset=preset):
                # Official E7CC0 ->116A90 writes just2025, even after Custom EQ7.
                after = {**saved, SELECTOR_REGISTER: preset_value(preset)}
                decoded = decode_equalizer(after)
                self.assertEqual(after[SELECTOR_REGISTER], preset)
                self.assertEqual(decoded["settings"]["eq_mode"], 0)
                self.assertIs(decoded["settings"]["eq_custom_enabled"], False)
                self.assertEqual(decoded["preset"], preset)
                self.assertEqual({r: after[r] for r in EQ_REGISTERS if r != SELECTOR_REGISTER},
                                 {r: saved[r] for r in EQ_REGISTERS if r != SELECTOR_REGISTER})
        for preset in (True, False, 4, -1, "0", 0.0, None):
            with self.subTest(preset=preset), self.assertRaises(EqualizerError): preset_value(preset)
        with self.assertRaises(TypeError): preset_value(0, 1)  # No family-preservation API.


if __name__ == "__main__":
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(EqualizerTests))
    report = {"scope": "Pure fixed-register EQ codec and static vendor packet vectors only",
              "passed": result.wasSuccessful() and not result.skipped,
              "tests_run": result.testsRun, "skipped": len(result.skipped),
              "device_io": False, "native_adapter_imported": any(name.endswith("windows_hid") for name in sys.modules),
              "log": stream.getvalue()}
    (HERE / "equalizer-tests.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(stream.getvalue())
    raise SystemExit(0 if report["passed"] else 1)
