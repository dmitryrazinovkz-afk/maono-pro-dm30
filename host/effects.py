"""Pure Python six-pixel simulation and offline packet generation.

render_rgb returns RAW colors for the private wire frame. Profile brightness is
the simulated stock register2037 scalar: preview applies it exactly once and
the wire colors remain unscaled. No register2037 request or transport is used.
Physical LED positions, timing and appearance have not been verified.
"""
from __future__ import annotations

import colorsys
import math

try:
    from .profiles import Profile
    from . import protocol
except ImportError:
    from profiles import Profile
    import protocol

LED_COUNT = 6
STOCK_HUES = (0, 18, 45, 120, 180, 240, 300)
WAVE_PERIOD_SECONDS = 2.4
NOMINAL_STOCK_STEP_SECONDS = 0.020


def _time(value: float) -> float:
    if type(value) not in (int, float):
        raise ValueError("time_seconds must be a finite nonnegative number")
    try:
        seconds = float(value)
    except OverflowError as error:
        raise ValueError("time_seconds must be finite") from error
    if not math.isfinite(seconds) or seconds < 0:
        raise ValueError("time_seconds must be a finite nonnegative number")
    return seconds


def _color(hex_color: str) -> list[int]:
    return [int(hex_color[index:index + 2], 16) for index in (1, 3, 5)]


def _hue_rgb(hue: float) -> list[int]:
    return [min(255, max(0, int(channel * 255)))
            for channel in colorsys.hsv_to_rgb((hue % 360) / 360, 1, 1)]


def _phase(seconds: float, speed: float, period: float = WAVE_PERIOD_SECONDS) -> float:
    # Reduce before multiplying so even a very large finite time stays finite.
    duration = period / speed
    return (seconds % duration) / duration


def _mix(a: list[int], b: list[int], weight: float) -> list[int]:
    return [min(255, max(0, round(x + (y - x) * weight))) for x, y in zip(a, b)]


def _sample(palette: list[list[int]], position: float) -> list[int]:
    left = math.floor(position)
    return _mix(palette[left % LED_COUNT], palette[(left + 1) % LED_COUNT], position - left)


def _scale(color: list[int], level: float) -> list[int]:
    return [min(255, max(0, round(channel * level))) for channel in color]


def _bell(phase: float, center: float, radius: float) -> float:
    distance = abs(phase - center) / radius
    return (1 + math.cos(math.pi * distance)) / 2 if distance < 1 else 0.0


def render_rgb(profile: Profile, time_seconds: float) -> list[list[int]]:
    """Return six raw RGB triplets from a deterministic six-color palette.

    split preserves each LED exactly; gradient blends neighboring entries;
    wave rotates the palette with interpolation. The other effects change
    intrinsic animation levels, independently of the one preview brightness
    multiplier. Stock modes 0..7 retain their existing simulation.
    """
    if not isinstance(profile, Profile):
        raise TypeError("render_rgb requires a validated Profile")
    seconds = _time(time_seconds)
    if profile.mode < 7:
        color = _hue_rgb(STOCK_HUES[profile.mode])
        return [color.copy() for _ in range(LED_COUNT)]
    if profile.mode == 7:
        # The known code advances6degrees per20scheduler counts. Mapping those
        # counts to20ms is a nominal preview assumption, not physical timing.
        period = (NOMINAL_STOCK_STEP_SECONDS * 60) / profile.speed
        step = min(59, int(((seconds % period) / period) * 60))
        return [_hue_rgb(step * 6 + index * 60) for index in range(LED_COUNT)]
    palette = [_color(color) for color in profile.led_colors]
    phase = _phase(seconds, profile.speed)
    if profile.effect == "split":
        return palette
    if profile.effect == "gradient":
        return [_sample(palette, index + 0.5) for index in range(LED_COUNT)]
    if profile.effect == "wave":
        return [_sample(palette, index - phase * LED_COUNT) for index in range(LED_COUNT)]
    if profile.effect == "cycle":
        color = _sample(palette, _phase(seconds, profile.speed, 9.0) * LED_COUNT)
        return [color.copy() for _ in range(LED_COUNT)]
    if profile.effect == "pulse":
        levels = [0.08 + 0.92 * (1 + math.cos(math.tau * phase)) / 2] * LED_COUNT
    elif profile.effect == "chase":
        # Fill LEDs in ring order, then hold the complete ring for one step.
        levels = [min(1.0, max(0.0, phase * (LED_COUNT + 1) - index))
                  for index in range(LED_COUNT)]
        levels = [level * level * (3 - 2 * level) for level in levels]
    elif profile.effect == "comet":
        levels = [max(0.0, 1 - ((phase * LED_COUNT - index) % LED_COUNT) / 4) ** 2
                  for index in range(LED_COUNT)]
    elif profile.effect == "twinkle":
        slow_phase = _phase(seconds, profile.speed, 12.0)
        levels = [0.05 + 0.95 * ((1 + math.cos(math.tau *
                  (slow_phase * frequency + index * 0.61803398875))) / 2) ** 2
                  for index, frequency in enumerate((5, 7, 4, 6, 8, 9))]
    else:  # heartbeat: two soft peaks followed by a longer quiet interval.
        level = 0.03 + 0.97 * max(_bell(phase, 0.12, 0.11),
                                  0.75 * _bell(phase, 0.32, 0.11))
        levels = [level] * LED_COUNT
    return [_scale(color, level) for color, level in zip(palette, levels)]


def render_preview_rgb(profile: Profile, time_seconds: float) -> list[list[int]]:
    """Simulate the firmware's one brightness multiplier; never scale wire RGB."""
    return [[channel * profile.brightness // 100 for channel in color]
            for color in render_rgb(profile, time_seconds)]


def build_offline_packets(profile: Profile, time_seconds: float) -> dict:
    """Return inspectable packet hex only. No HID module is imported or opened."""
    wire_rgb = render_rgb(profile, time_seconds)
    preview = [[channel * profile.brightness // 100 for channel in color] for color in wire_rgb]
    frame = protocol.build_frame_request(wire_rgb) if profile.mode == 8 else None
    return {"rgb": preview, "wire_rgb": wire_rgb,
            "c4_hex": frame.hex(" ") if frame is not None else None,
            "hid_hex": protocol.wrap_hid_output(frame).hex(" ") if frame is not None else None,
            "brightness_source": "profile is simulated stock2037 scalar",
            "packet_colors_unscaled": True, "simulated_brightness": profile.brightness,
            "device_io": False}
