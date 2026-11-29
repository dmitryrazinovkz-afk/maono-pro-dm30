"""Freeze the reviewed experimental ZIP; file operations only."""
from pathlib import Path
import ast
import re
import argparse
import hashlib
import json
import shutil
import zipfile

parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('--kit-root',type=Path,required=True)
parser.add_argument('--public-root',type=Path,default=Path(__file__).resolve().parents[2])
parser.add_argument('--output',type=Path,required=True)
args=parser.parse_args()
KIT=args.kit_root.resolve(strict=True)
APP=KIT/'Maono Pro'
PUBLIC=args.public_root.resolve(strict=True)
ARCHIVE=args.output.resolve()
if ARCHIVE.exists():raise FileExistsError('Choose a new archive output; existing file not overwritten.')
if not ARCHIVE.parent.is_dir():raise FileNotFoundError('Archive parent folder must exist.')
if ARCHIVE.is_relative_to(KIT):raise ValueError('Archive output must be outside kit input.')
sha=lambda path:hashlib.sha256(path.read_bytes()).hexdigest()

for name in ('RIGHTS.md','THIRD_PARTY_NOTICES.md'):
    shutil.copyfile(PUBLIC/name,KIT/name)
files=[]
for path in sorted(KIT.rglob('*')):
    if not path.is_file() or '__pycache__' in path.parts or path.suffix in ('.pyc','.pyo') or path.name=='test_kit.py':
        continue
    relative=path.relative_to(KIT).as_posix()
    if relative in ('portable-manifest.json','SHA256SUMS.txt'):
        continue
    assert not any(part in ('profiles','logs','Neural','generated-firmware','prepared-updater') for part in path.relative_to(KIT).parts),relative
    assert path.suffix.lower() not in ('.bin','.raw','.wav','.ogg','.mp3','.flac','.vst3','.pt','.pth','.onnx','.safetensors'),relative
    if path.suffix.lower()=='.zip':
        assert relative=='Maono Pro/runtime/python315.zip',relative
    if path.suffix in ('.py','.md','.txt','.json','.cs','.s','.cmd') and relative!='Maono Pro/runtime/LICENSE.txt':
        text=path.read_text(encoding='utf-8-sig',errors='replace')
        assert not re.search(r'(?i)(?:[A-Z]:[/\\]+Users[/\\]+|sk-proj-|gh[pousr]_)',text),relative
    if path.suffix=='.py':
        ast.parse(path.read_text(encoding='utf-8-sig'))
    files.append({'path':relative,'bytes':path.stat().st_size,'sha256':sha(path)})
manifest={'product':'Maono Pro','version':'5.2.1','experimental':True,'platform':'Windows x64',
    'package_kind':'runnable portable application plus explicit offline preparation helpers',
    'python_runtime_included':'CPython3.15.2 embedded amd64 with full LICENSE',
    'neural_components_included':False,'vendor_updater_included':False,
    'firmware_binary_included':False,'automatic_flashing':False,
    'automatically_startup_registered':False,'tested_microphones':1,
    'universal_compatibility_claimed':False,'full_factory_backup':False,
    'lossless_recovery_guaranteed':False,
    'firmware_recipe_result_sha256':'c24f9c5b15f9c0ff8226130da7dcd36630299be717656354226406d070e2d776',
    'files':files}
(KIT/'portable-manifest.json').write_text(json.dumps(manifest,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
(KIT/'SHA256SUMS.txt').write_text(''.join(item['sha256']+'  '+item['path']+'\n' for item in files),encoding='utf-8')
archive=ARCHIVE
with zipfile.ZipFile(archive,'w',compression=zipfile.ZIP_DEFLATED) as bundle:
    for item in files:
        bundle.write(KIT/item['path'],item['path'])
    for name in ('portable-manifest.json','SHA256SUMS.txt'):
        bundle.write(KIT/name,name)
with zipfile.ZipFile(archive) as bundle:
    assert bundle.testzip() is None
    assert not any('__pycache__' in name or name.endswith('.pyc') for name in bundle.namelist())
report={'packaged':True,'version':'5.2.1','artifact':str(archive),'bytes':archive.stat().st_size,
    'sha256':sha(archive),'files':len(files)+2,
    'scope':'File/type/privacy checks, manifest and ZIP CRC only. This sealer does not repeat firmware/helper or hardware tests.',
    'usb_io':False,'audio_io':False,'server_bind':False,'app_started':False,
    'updater_launched':False}
archive.with_suffix('.report.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
print(json.dumps(report,ensure_ascii=False,indent=2))
