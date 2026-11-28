"""Strict, versioned PC profiles. No microphone or HID access."""
from __future__ import annotations

from dataclasses import dataclass
import json
import math
import os
from pathlib import Path
import re
import tempfile

SCHEMA_VERSION = 2
LEGACY_FIELDS = frozenset(("schema_version", "mode", "color_a", "color_b", "effect", "speed", "brightness"))
FIELDS = LEGACY_FIELDS | {"led_colors"}
LEGACY_EFFECTS = frozenset(("split", "gradient", "wave"))
EFFECTS = frozenset(("split", "gradient", "wave", "pulse", "chase", "comet",
                     "twinkle", "cycle", "heartbeat"))
MAX_PROFILE_BYTES = 4096
_COLOR = re.compile(r"#[0-9a-fA-F]{6}\Z")


class ProfileError(ValueError):
    """The stored or submitted profile is outside the supported schema."""


@dataclass(frozen=True)
class Profile:
    schema_version: int = SCHEMA_VERSION
    mode: int = 7
    color_a: str = "#0088FF"
    color_b: str = "#7B2CFF"
    effect: str = "wave"
    speed: float = 1.0
    brightness: int = 100
    led_colors: tuple[str, ...] | list[str] | None = None

    def __post_init__(self):
        if type(self.schema_version) is not int or self.schema_version != SCHEMA_VERSION:
            raise ProfileError("schema_version must be integer 2")
        if type(self.mode) is not int or not 0 <= self.mode <= 8:
            raise ProfileError("mode must be an integer from 0 through 8")
        if type(self.brightness) is not int or not 0 <= self.brightness <= 100:
            raise ProfileError("brightness must be an integer from 0 through 100")
        if type(self.speed) not in (int, float) or not 0.25 <= self.speed <= 3.0 or not math.isfinite(self.speed):
            raise ProfileError("speed must be a finite number from 0.25 through 3.0")
        if type(self.effect) is not str or self.effect not in EFFECTS:
            raise ProfileError("effect must be one of: " + ", ".join(sorted(EFFECTS)))
        for field in ("color_a", "color_b"):
            color = getattr(self, field)
            if type(color) is not str or _COLOR.fullmatch(color) is None:
                raise ProfileError(f"{field} must have exactly the form #RRGGBB")
            object.__setattr__(self, field, color.upper())
        colors = self.led_colors
        if colors is None:
            # Old constructor callers and v1 files retain their exact 3+3 split.
            colors = [self.color_a] * 3 + [self.color_b] * 3
        if type(colors) not in (tuple, list) or len(colors) != 6:
            raise ProfileError("led_colors must be a list or tuple of exactly six #RRGGBB colors")
        if any(type(color) is not str or _COLOR.fullmatch(color) is None for color in colors):
            raise ProfileError("Every led_colors entry must have exactly the form #RRGGBB")
        object.__setattr__(self, "led_colors", tuple(color.upper() for color in colors))
        object.__setattr__(self, "speed", float(self.speed))

    @classmethod
    def from_dict(cls, data: dict) -> "Profile":
        if type(data) is not dict or type(data.get("schema_version")) is not int:
            raise ProfileError("Profile must be an object with an integer schema_version")
        if data["schema_version"] == 1 and set(data) == LEGACY_FIELDS:
            if type(data["effect"]) is not str or data["effect"] not in LEGACY_EFFECTS:
                raise ProfileError("v1 effect must be split, gradient or wave")
            return cls(**{**data, "schema_version": SCHEMA_VERSION})
        if data["schema_version"] != SCHEMA_VERSION or set(data) != FIELDS:
            raise ProfileError("Profile must contain exactly the supported v1 or v2 fields")
        # Unlike the optional constructor argument, a v2 JSON palette is required.
        if type(data["led_colors"]) not in (tuple, list):
            raise ProfileError("led_colors must be a list or tuple of exactly six #RRGGBB colors")
        return cls(**data)

    def to_dict(self) -> dict:
        return {"schema_version": self.schema_version, "mode": self.mode,
                "color_a": self.color_a, "color_b": self.color_b,
                "effect": self.effect, "speed": self.speed, "brightness": self.brightness,
                "led_colors": list(self.led_colors)}


def default_profile() -> Profile:
    return Profile()


def _reject_constant(value):
    raise ProfileError(f"Non-finite JSON number is not allowed: {value}")


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ProfileError(f"Duplicate profile field: {key}")
        result[key] = value
    return result


class ProfileStore:
    """One JSON file on the PC; save replaces it atomically after a full write.

    A missing file returns a fresh default profile. An invalid existing file
    raises ProfileError and is never silently overwritten by load().
    """

    def __init__(self, path: str | Path):
        self.path = Path(path)

    def load(self) -> Profile:
        try:
            with self.path.open("rb") as stream:
                raw = stream.read(MAX_PROFILE_BYTES + 1)
        except FileNotFoundError:
            return Profile()
        if len(raw) > MAX_PROFILE_BYTES:
            raise ProfileError("Profile file exceeds 4096 bytes")
        try:
            data = json.loads(raw.decode("utf-8"), parse_constant=_reject_constant,
                              object_pairs_hook=_unique_object)
            return Profile.from_dict(data)
        except (UnicodeError, json.JSONDecodeError) as error:
            raise ProfileError("Profile must be a valid UTF-8 JSON object") from error

    def save(self, profile: Profile) -> None:
        if not isinstance(profile, Profile):
            raise ProfileError("save requires a validated Profile")
        validated = Profile.from_dict(profile.to_dict())
        content = (json.dumps(validated.to_dict(), ensure_ascii=False, allow_nan=False,
                              sort_keys=True, indent=2) + "\n").encode("utf-8")
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(mode="wb", dir=self.path.parent,
                                              prefix=f".{self.path.name}.", suffix=".tmp",
                                              delete=False) as stream:
                temporary = Path(stream.name)
                stream.write(content)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, self.path)
            temporary = None
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
