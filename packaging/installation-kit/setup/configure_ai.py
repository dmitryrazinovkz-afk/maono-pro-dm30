"""Create a fresh local neural profile from paths selected by its owner.

No downloads, model conversion, program launch or overwrite of an existing voice.
"""
from pathlib import Path
import argparse
import json

APP=Path(__file__).resolve().parent.parent/'Maono Pro'


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--python',type=Path,required=True)
    parser.add_argument('--packages',type=Path,required=True)
    parser.add_argument('--plugin',type=Path,required=True)
    parser.add_argument('--model',type=Path,required=True)
    parser.add_argument('--i-accepted-third-party-terms',action='store_true',required=True)
    args=parser.parse_args()
    config={}
    for key,path,isfile in (('python_path',args.python,True),('packages_path',args.packages,False),
                            ('plugin_path',args.plugin,True),('model_path',args.model,True)):
        path=path.resolve(strict=True)
        valid=path.is_file() if isfile else path.is_dir()
        if not valid:
            raise ValueError('Wrong component path: '+key)
        config[key]=str(path)
    worker=APP/'optional-ai/neural_worker.py'
    if not worker.is_file():raise FileNotFoundError('Matching Maono Pro worker missing.')
    config.update(worker_path=str(worker.resolve()),voice_id=1,pitch_shift=20.,formant_shift=2.,
                  input_gain_db=11.28,output_gain_db=0.,intonation_intensity=1.,pitch_correction=0.)
    target=APP/'profiles/neural-tyan.json'
    if target.exists():raise FileExistsError('Existing neural profile was not overwritten.')
    target.parent.mkdir(exist_ok=True)
    target.write_text(json.dumps(config,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print('Fresh local Tsukuyomi profile created. No component was downloaded or executed.\n'
          'JVS voices additionally require the separately obtained JVS model folder as described in the guide.')


if __name__=='__main__':main()
