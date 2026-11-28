"""Six-pixel palette invariants and offline-only wire/preview separation."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "host"))
from effects import WAVE_PERIOD_SECONDS, build_offline_packets, render_preview_rgb, render_rgb
from profiles import EFFECTS, Profile
import protocol


class EffectTests(unittest.TestCase):
    PALETTE = ("#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#00FFFF", "#FF00FF")
    RGB = [[255, 0, 0], [0, 255, 0], [0, 0, 255], [255, 255, 0], [0, 255, 255], [255, 0, 255]]

    def test_legacy_palettes_retain_endpoints_in_spatial_effects(self):
        colors = (("#0088FF", "#7B2CFF", [0, 136, 255], [123, 44, 255]),
                  ("#FA1100", "#00DD44", [250, 17, 0], [0, 221, 68]))
        for effect in ("split", "gradient", "wave"):
            for speed in (0.25, 1.0, 3.0):
                for a, b, raw_a, raw_b in colors:
                    profile = Profile(mode=8, effect=effect, speed=speed, color_a=a, color_b=b)
                    for frame in range(181):
                        rgb = render_rgb(profile, frame / 30)
                        self.assertEqual(len(rgb), 6)
                        self.assertIn(raw_a, rgb)
                        self.assertIn(raw_b, rgb)
                        self.assertTrue(all(type(c) is int and 0 <= c <= 255 for pixel in rgb for c in pixel))

    def test_split_gradient_and_wave_are_distinct_and_wave_moves(self):
        split = render_rgb(Profile(mode=8, effect="split", led_colors=self.PALETTE), 0)
        self.assertEqual(split, self.RGB)
        self.assertEqual(split, render_rgb(Profile(mode=8, effect="split", led_colors=self.PALETTE), 5))
        gradient = render_rgb(Profile(mode=8, effect="gradient", led_colors=self.PALETTE), 0)
        for index, color in enumerate(gradient):
            self.assertEqual(color, [round((a + b) / 2)
                for a, b in zip(self.RGB[index], self.RGB[(index + 1) % 6])])
        wave = Profile(mode=8, effect="wave", led_colors=self.PALETTE)
        self.assertEqual(render_rgb(wave, 0), split)
        self.assertEqual(render_rgb(wave, WAVE_PERIOD_SECONDS / 6), self.RGB[-1:] + self.RGB[:-1])
        self.assertNotEqual(render_rgb(wave, 0), render_rgb(wave, 0.21))
        self.assertNotEqual(split, gradient)
        self.assertEqual(render_rgb(wave, 0.137), render_rgb(wave, 2.537))
        self.assertEqual(render_rgb(Profile(mode=8, speed=3), 0.1),
                         render_rgb(Profile(mode=8, speed=1), 0.3))

    def test_exactly_nine_effects_are_deterministic_bounded_and_respect_speed(self):
        self.assertEqual(EFFECTS, {"split", "gradient", "wave", "pulse", "chase", "comet",
                                  "twinkle", "cycle", "heartbeat"})
        for effect in EFFECTS:
            for speed in (0.25, 1.0, 3.0):
                profile = Profile(mode=8, effect=effect, speed=speed, led_colors=self.PALETTE)
                for seconds in (0, 0.031, 0.517, 1.1, 7.99, 1e300):
                    with self.subTest(effect=effect, speed=speed, seconds=seconds):
                        rgb = render_rgb(profile, seconds)
                        self.assertEqual(rgb, render_rgb(profile, seconds))
                        self.assertEqual(len(rgb), 6)
                        self.assertTrue(all(len(pixel) == 3 for pixel in rgb))
                        self.assertTrue(all(type(c) is int and 0 <= c <= 255 for pixel in rgb for c in pixel))
                        if seconds < 10:
                            normal = Profile(mode=8, effect=effect, led_colors=self.PALETTE)
                            self.assertEqual(rgb, render_rgb(normal, seconds * speed))
            if effect not in ("split", "gradient"):
                self.assertNotEqual(render_rgb(profile, 0), render_rgb(profile, 0.173), effect)

    def test_effect_behaviors_on_white_palette(self):
        def frame(effect, phase):
            return render_rgb(Profile(mode=8, effect=effect, led_colors=["#FFFFFF"] * 6),
                              phase * WAVE_PERIOD_SECONDS)
        self.assertEqual(frame("pulse", 0), [[255] * 3] * 6)
        self.assertEqual(frame("pulse", 0.5), [[20] * 3] * 6)
        self.assertEqual(frame("chase", 0), [[0] * 3] * 6)
        self.assertEqual(frame("chase", 3 / 7), [[255] * 3] * 3 + [[0] * 3] * 3)
        comet = frame("comet", 0)
        self.assertEqual(comet[0], [255] * 3)
        self.assertGreater(comet[-1][0], comet[-2][0])
        self.assertGreater(comet[-2][0], comet[-3][0])
        self.assertEqual(frame("comet", 1 / 6), comet[-1:] + comet[:-1])
        twinkle = frame("twinkle", 0.13)
        self.assertGreater(len({pixel[0] for pixel in twinkle}), 3)
        near = frame("twinkle", 0.13001)
        self.assertTrue(all(abs(a[0] - b[0]) <= 1 for a, b in zip(twinkle, near)))
        for phase in (0.12, 0.32):
            self.assertGreater(frame("heartbeat", phase)[0][0], 190)
        self.assertLess(frame("heartbeat", 0.7)[0][0], 10)

    def test_cycle_uses_entire_palette_and_every_led_matches(self):
        profile = Profile(mode=8, effect="cycle", led_colors=self.PALETTE)
        for index, color in enumerate(self.RGB):
            self.assertEqual(render_rgb(profile, index * 9 / 6), [color] * 6)
        self.assertEqual(render_rgb(profile, 0.75), [[128, 128, 0]] * 6)

    def test_brightness_scales_preview_once_and_never_wire_colors(self):
        for effect in EFFECTS:
            full = Profile(mode=8, effect=effect, brightness=100, led_colors=self.PALETTE)
            raw = render_rgb(full, 0.17)
            for brightness in (0, 1, 37, 50, 100):
                profile = Profile(mode=8, effect=effect, brightness=brightness, led_colors=self.PALETTE)
                expected = [[c * brightness // 100 for c in pixel] for pixel in raw]
                result = build_offline_packets(profile, 0.17)
                self.assertEqual(render_rgb(profile, 0.17), raw)
                self.assertEqual(render_preview_rgb(profile, 0.17), expected)
                self.assertEqual(result["rgb"], expected)
                self.assertEqual(result["wire_rgb"], raw)
                self.assertTrue(result["packet_colors_unscaled"])
                self.assertFalse(result["device_io"])
                packet = bytes.fromhex(result["c4_hex"])
                self.assertEqual(protocol.decode_request(packet)["rgb"], raw)
                self.assertEqual(len(packet), 33)
                self.assertEqual(protocol.unwrap_hid_report(bytes.fromhex(result["hid_hex"])), packet)

    def test_stock_presets_and_rainbow_are_simulated_without_write_packets(self):
        expected = ([255, 0, 0], [255, 76, 0], [255, 191, 0], [0, 255, 0],
                    [0, 255, 255], [0, 0, 255], [255, 0, 255])
        for mode, color in enumerate(expected):
            profile = Profile(mode=mode, brightness=50)
            self.assertEqual(render_rgb(profile, 1.23), [color] * 6)
            packets = build_offline_packets(profile, 1.23)
            self.assertIsNone(packets["c4_hex"])
            self.assertIsNone(packets["hid_hex"])
            self.assertEqual(packets["rgb"], [[c // 2 for c in color]] * 6)
        rainbow = Profile(mode=7)
        self.assertEqual(render_rgb(rainbow, 0), [[255, 0, 0], [255, 255, 0],
                        [0, 255, 0], [0, 255, 255], [0, 0, 255], [255, 0, 255]])
        self.assertNotEqual(render_rgb(rainbow, 0), render_rgb(rainbow, 0.2))

    def test_invalid_time_is_rejected_and_large_finite_time_is_bounded(self):
        for value in (-1, True, "1", None, float("nan"), float("inf"), 10 ** 1000):
            with self.subTest(value=type(value).__name__), self.assertRaises(ValueError):
                render_rgb(Profile(mode=8), value)
        rgb = render_rgb(Profile(mode=8), 1e300)
        self.assertIn([0, 136, 255], rgb)
        self.assertIn([123, 44, 255], rgb)


if __name__ == "__main__":
    unittest.main(verbosity=2)
