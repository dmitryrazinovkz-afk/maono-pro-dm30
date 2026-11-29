"""Offline exact-file patch. No USB, HTTP, subprocess or automatic flashing."""
from pathlib import Path
import argparse
import hashlib
import json
import sys

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))  # Embedded Python uses an isolated ._pth.
SOURCE_SHA = 'f21a8fca2130d89856cce30f5918afa76e16d5f925c02df882012ab30aa3a581'
RAW_SHA = 'c7e1e6431de110228c7e6e471326319e1dbb851ff4d7d2442b1e6972e82052a8'
CONTAINER_SHA = 'c24f9c5b15f9c0ff8226130da7dcd36630299be717656354226406d070e2d776'
sha = lambda data: hashlib.sha256(data).hexdigest()


def prepare(source, output):
    from container_format import parse_container, build_container
    source = Path(source).resolve(strict=True)
    output = Path(output).absolute()
    if output.exists() or output.is_symlink():
        raise ValueError('Output directory already exists; choose a new directory.')
    if source.is_symlink() or not source.is_file() or source.stat().st_size != 23883:
        raise ValueError('Expected a regular official DM30 1.2.9 file, 23883 bytes.')
    original = source.read_bytes()
    if sha(original) != SOURCE_SHA:
        raise ValueError('Wrong official firmware SHA-256; nothing was written.')
    recipe_bytes = (HERE / 'c7-patch.json').read_bytes()
    recipe = json.loads(recipe_bytes)
    if recipe['base_sha256'] != SOURCE_SHA or recipe['result_raw_sha256'] != RAW_SHA:
        raise ValueError('Patch identity changed.')
    package = parse_container(original)
    raw = bytearray(package.raw)
    for part in recipe['replacements']:
        offset = part['offset']; payload = bytes.fromhex(part['hex'])
        if type(offset) is not int or not 64 <= offset < len(raw) or offset + len(payload) > len(raw):
            raise ValueError('Replacement escaped the declared application image.')
        raw[offset:offset + len(payload)] = payload
    raw.extend(bytes.fromhex(recipe['append_hex']))
    if len(raw) != 24896 or sha(raw) != RAW_SHA:
        raise ValueError('Patched raw image does not match the reviewed C7 result.')
    container = build_container(original, bytes(raw))
    if len(container) != 25879 or sha(container) != CONTAINER_SHA:
        raise ValueError('Patched container does not match the reviewed C7 result.')
    output.mkdir(parents=False, exist_ok=False)
    (output / 'DM30-RGB-C7-1.2.9.bin').write_bytes(container)
    (output / 'build-result.json').write_text(json.dumps({
        'experimental': True, 'model': 'Original DM30 VID352F/PID0101 interface03',
        'source_sha256': SOURCE_SHA, 'raw_sha256': RAW_SHA,
        'container_sha256': CONTAINER_SHA, 'recipe_sha256': sha(recipe_bytes),
        'device_io': False, 'firmware_installed': False,
        'full_factory_backup': False, 'lossless_recovery_guaranteed': False,
    }, indent=2) + '\n', encoding='utf-8')
    return {'prepared': True, 'output': str(output), 'container_sha256': CONTAINER_SHA,
            'device_io': False, 'firmware_installed': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(prepare(args.source, args.output), indent=2))


if __name__ == '__main__':
    main()
