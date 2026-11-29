"""Explicit local app opt-in AFTER the owner confirms C7 installation.

This checks the generated file, not microphone flash. No device readback occurs.
"""
from pathlib import Path
import argparse
import hashlib
import json

APP=Path(__file__).resolve().parent.parent/'Maono Pro'
EXPECTED='c24f9c5b15f9c0ff8226130da7dcd36630299be717656354226406d070e2d776'


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--container',type=Path,required=True)
    parser.add_argument('--i-confirm-c7-was-installed',action='store_true',required=True)
    args=parser.parse_args()
    if hashlib.sha256(args.container.read_bytes()).hexdigest()!=EXPECTED:
        raise ValueError('Generated C7 file does not match the reviewed image.')
    if not (APP/'Maono Pro.exe').is_file():
        raise ValueError('The matching app must be in the adjacent Maono Pro folder.')
    target=APP/'logs/rgb-diagnostic-v2.json'
    if target.exists():raise FileExistsError('Existing opt-in was not overwritten.')
    target.parent.mkdir(exist_ok=True)
    target.write_text(json.dumps({'schema_version':1,'protocol_version':2,
        'diagnostic_revision':1,'firmware_sha256':'c7e1e6431de110228c7e6e471326319e1dbb851ff4d7d2442b1e6972e82052a8',
        'confirmed_installed':True},indent=2)+'\n',encoding='utf-8')
    print('Local C7 opt-in saved from YOUR explicit confirmation.\n'
          'The script did not verify device flash, open USB or install firmware.')


if __name__=='__main__':main()
