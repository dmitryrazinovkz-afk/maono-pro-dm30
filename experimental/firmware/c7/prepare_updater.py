"""Prepare a separate hash-pinned user-owned vendor updater copy. Never run it."""
from pathlib import Path
import argparse
import hashlib
import json

HERE = Path(__file__).resolve().parent
EXE = 'Maono Link2.0.exe'
SOURCE_SHA = '81e07ba732858d0dab03b05744faa1e6c39ca829cda597611ed9326f63d4b462'
RESULT_SHA = '4cc3bb7f50d2363c78d724e239caead618006038a8c03cfd633723860bce3401'
sha = lambda data: hashlib.sha256(data).hexdigest()


def patch(data):
    if sha(data) != SOURCE_SHA:
        raise ValueError('This is not the exact reviewed Maono Link executable.')
    result = bytearray(data)
    if data[0xef23f:0xef245] != bytes.fromhex('0f8ef3000000'):
        raise ValueError('MCU condition differs.')
    result[0xef240] = 0x8c
    old, new = b'http://159.75.118.131', b'http://127.0.0.1:8766'
    for offset, suffix in ((0x17b0f58,b'/upinfo_test.aspx?proj_name=DM30'),
                           (0x17b0f98,b'/dnfile_test.aspx?f_sn=44'),
                           (0x17b0fc8,b'/upinfo_test.aspx?proj_name=DM30_dsp'),
                           (0x17b1018,b'/dnfile_test.aspx?f_sn=45')):
        if data[offset:offset+len(old)+len(suffix)+1] != old+suffix+b'\0':
            raise ValueError('Updater endpoint differs.')
        result[offset:offset+len(new)] = new
    if sha(result) != RESULT_SHA:
        raise ValueError('Prepared updater hash does not match the reviewed result.')
    return bytes(result)


def prepare(source, output):
    source = Path(source).resolve(strict=True)
    output = Path(output).absolute()
    if not source.is_dir() or output.exists() or output.is_symlink():
        raise ValueError('Select an installed vendor directory and a NEW output directory.')
    if output.is_relative_to(source) or source.is_relative_to(output):
        raise ValueError('Source and output must be separate.')
    recipe = json.loads((HERE / 'updater-files.json').read_text(encoding='utf-8'))
    checked = {}
    for item in recipe['files']:
        relative = Path(item['path'])
        if relative.is_absolute() or '..' in relative.parts:
            raise ValueError('Invalid dependency path.')
        file = source / relative
        if file.is_symlink() or not file.resolve(strict=True).is_relative_to(source):
            raise ValueError('Dependency links outside the selected source directory.')
        payload = file.read_bytes()
        if len(payload) != item['bytes'] or sha(payload) != item['sha256']:
            raise ValueError('Vendor dependency differs: ' + item['path'])
        checked[item['path']] = payload
    patched = patch(checked[EXE])
    output.mkdir(parents=False, exist_ok=False)
    for relative, data in checked.items():
        target = output / relative; target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(patched if relative == EXE else data)
    (output / 'LOCAL-COPY-ONLY.txt').write_text(
        'Experimental local copy. Installed Maono Link was not modified.\n'
        'One MCU same-version condition and four DM30 URLs changed.\n'
        'DSP gate unchanged. Use ONLY original DM30 VID352F/PID0101.\n'
        'Publisher signature no longer validates after binary changes.\n'
        'Nothing was started and no device was opened.\n', encoding='utf-8')
    return {'prepared': True, 'output': str(output), 'exe_sha256': RESULT_SHA,
            'files': len(checked), 'updater_started': False, 'device_io': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(prepare(args.source, args.output), indent=2))


if __name__ == '__main__':
    main()
