"""Strict profile schema, complete roundtrips and atomic replacement failure."""
from pathlib import Path
import json
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "host"))
from profiles import Profile, ProfileError, ProfileStore


class ProfileTests(unittest.TestCase):
    def test_defaults_and_complete_schema_roundtrip(self):
        default = Profile()
        self.assertEqual(default.to_dict(), {"schema_version": 2, "mode": 7,
                         "color_a": "#0088FF", "color_b": "#7B2CFF", "effect": "wave",
                         "speed": 1.0, "brightness": 100,
                         "led_colors": ["#0088FF"] * 3 + ["#7B2CFF"] * 3})
        data = {**default.to_dict(), "mode": 8, "color_a": "#a0b1c2", "speed": 0.25, "brightness": 0}
        profile = Profile.from_dict(data)
        self.assertEqual(profile.color_a, "#A0B1C2")
        self.assertEqual(Profile.from_dict(profile.to_dict()), profile)

    def test_v1_migrates_in_memory_without_rewriting_file(self):
        legacy = {"schema_version": 1, "mode": 8, "color_a": "#a0b1c2",
                  "color_b": "#010203", "effect": "split", "speed": 3, "brightness": 37}
        migrated = Profile.from_dict(legacy)
        self.assertEqual(migrated.schema_version, 2)
        self.assertEqual(migrated.led_colors, ("#A0B1C2",) * 3 + ("#010203",) * 3)
        self.assertEqual(legacy["schema_version"], 1)
        self.assertEqual(migrated, Profile(mode=8, color_a="#a0b1c2", color_b="#010203",
                                           effect="split", speed=3, brightness=37))
        with tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent) as directory:
            path = Path(directory) / "profile.json"
            before = json.dumps(legacy).encode()
            path.write_bytes(before)
            self.assertEqual(ProfileStore(path).load(), migrated)
            self.assertEqual(path.read_bytes(), before)
            ProfileStore(path).save(migrated)
            self.assertEqual(json.loads(path.read_bytes()), migrated.to_dict())

    def test_v2_palette_canonicalization_and_detached_roundtrip(self):
        colors = ["#a0b1c2", "#000000", "#FFFFFF", "#123456", "#abcdef", "#654321"]
        for container in (list, tuple):
            profile = Profile(led_colors=container(colors), effect="heartbeat")
            self.assertEqual(profile.led_colors, tuple(color.upper() for color in colors))
            data = profile.to_dict()
            self.assertIs(type(data["led_colors"]), list)
            self.assertEqual(Profile.from_dict(data), profile)
            data["led_colors"][0] = "#FFFFFF"
            self.assertEqual(profile.led_colors[0], "#A0B1C2")
        profile = Profile(led_colors=colors)
        colors[0] = "#FFFFFF"
        self.assertEqual(profile.led_colors[0], "#A0B1C2")

    def test_invalid_fields_types_limits_and_unknown_schema_reject(self):
        invalid = {"schema_version": [0, 1, 3, True, 2.0], "mode": [-1, 9, True, 7.0],
                   "brightness": [-1, 101, True, 50.0], "speed": [0.249, 3.001, True,
                   "1", float("nan"), float("inf"), 10 ** 1000],
                   "color_a": ["0088FF", "#000", "#0088FF00", "#GG0088", "#0088FF\n", 123],
                   "color_b": [None, "#00000x"], "effect": ["flow", "WAVE", None],
                   "led_colors": [None, "#000000", [], ["#000000"] * 5,
                                  ["#000000"] * 7, ["#000000"] * 5 + ["#gg0000"],
                                  ["#000000"] * 5 + [1], {"0": "#000000"}]}
        for field, values in invalid.items():
            for value in values:
                with self.subTest(field=field, value=repr(value)), self.assertRaises(ProfileError):
                    Profile.from_dict({**Profile().to_dict(), field: value})
        for data in ({}, [], None, {**Profile().to_dict(), "extra": 1}):
            with self.assertRaises(ProfileError):
                Profile.from_dict(data)
        missing = Profile().to_dict()
        del missing["mode"]
        with self.assertRaises(ProfileError):
            Profile.from_dict(missing)
        legacy = {key: value for key, value in Profile().to_dict().items() if key != "led_colors"}
        legacy["schema_version"] = 1
        for data in ({**legacy, "extra": 1}, {**legacy, "effect": "pulse"},
                     {**legacy, "schema_version": True}):
            with self.assertRaises(ProfileError):
                Profile.from_dict(data)
        with self.assertRaises(ProfileError):
            Profile(schema_version=1)

    def test_missing_file_defaults_and_atomic_pc_file_roundtrip(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent) as directory:
            path = Path(directory) / "nested" / "profile.json"
            store = ProfileStore(path)
            self.assertEqual(store.load(), Profile())
            self.assertFalse(path.exists())
            profile = Profile(mode=8, effect="gradient", speed=3, brightness=37)
            store.save(profile)
            self.assertEqual(store.load(), profile)
            self.assertEqual(json.loads(path.read_text()), profile.to_dict())
            self.assertEqual(list(path.parent.glob("*.tmp")), [])

    def test_failed_replace_preserves_previous_file_and_cleans_temporary(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent) as directory:
            path = Path(directory) / "profile.json"
            store = ProfileStore(path)
            store.save(Profile())
            before = path.read_bytes()
            with patch("profiles.os.replace", side_effect=OSError("simulated locked destination")):
                with self.assertRaises(OSError):
                    store.save(Profile(mode=8))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(list(path.parent.glob("*.tmp")), [])

    def test_bad_json_never_silently_replaces_existing_profile(self):
        bad = [b"{", b"[]", b"\xff", b"{}", b" " * 4097,
               json.dumps({**Profile().to_dict(), "speed": float("nan")}).encode(),
               (json.dumps(Profile().to_dict())[:-1] + ', "mode": 8}').encode()]
        with tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent) as directory:
            path = Path(directory) / "profile.json"
            store = ProfileStore(path)
            for raw in bad:
                path.write_bytes(raw)
                with self.assertRaises(ProfileError):
                    store.load()
                self.assertEqual(path.read_bytes(), raw)


if __name__ == "__main__":
    unittest.main(verbosity=2)
