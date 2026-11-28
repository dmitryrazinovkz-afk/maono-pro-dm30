"""Personal local Beatrice VST host. Binary PCM stdio, no audio-device APIs.

READY: MPTN + uint32 LE protocol=1, sample_rate=48000, block=960.
Frames in/out: uint32 LE 960 + 960 float32 LE mono samples.
The official plugin and separately licensed model are used unmodified.
"""
import sys
import os
import json
import struct
import argparse
from pathlib import Path
import time

SAMPLE_RATE=48000
BLOCK=960

def exact_read(stream,size,allow_eof=False):
    chunks=[]
    remaining=size
    while remaining:
        chunk=stream.read(remaining)
        if not chunk:
            if allow_eof and remaining==size:
                return None
            raise EOFError('Truncated PCM frame')
        chunks.append(chunk)
        remaining-=len(chunk)
    return b''.join(chunks)

def load_config(path):
    config=json.loads(path.read_text(encoding='utf-8-sig'))
    for key in ('packages_path','plugin_path','model_path'):
        value=Path(config[key])
        if not value.is_absolute():
            value=path.parent/value
        value=value.resolve()
        if not value.exists():
            raise ValueError('Missing '+key)
        config[key]=str(value)
    for key,default,lo,hi in (('pitch_shift',20.,-24,24),('formant_shift',2.,-2,2),('input_gain_db',11.28,-60,20)):
        value=config.get(key,default)
        if type(value) not in (int,float) or not lo<=value<=hi:
            raise ValueError('Invalid '+key)
        config[key]=float(value)
    voice=config.get('voice_id',1)
    if type(voice) is not int or not 0<=voice<=3:
        raise ValueError('Invalid voice_id')
    config['voice_id']=voice
    return config

def run(config_path):
    config=load_config(config_path)
    # Only this child process receives this setting and package search path.
    os.environ.setdefault('OPENBLAS_NUM_THREADS','1')
    sys.path.insert(0,str(Path(__file__).resolve().parent))
    sys.path.insert(0,config['packages_path'])
    import numpy as np
    import pedalboard
    from state_codec import patch_state
    plugin=pedalboard.load_plugin(config['plugin_path'])
    plugin.raw_state=patch_state(plugin.raw_state,model_path=config['model_path'],voice_id=config['voice_id'])
    plugin.voice='ID '+str(config['voice_id'])
    plugin.formant_shift_st=config['formant_shift']
    plugin.pitch_shift_st=config['pitch_shift']
    plugin.input_gain_db=config['input_gain_db']
    plugin.output_gain_db=0.0
    plugin.intonation_intensity=1.0
    plugin.pitch_correction=0.0
    plugin.latency_reporting='Off — Responsive'
    # Advance inference before READY. This is synthetic, not a recording.
    warm=np.random.default_rng(123).normal(0,1e-7,SAMPLE_RATE*3//10).astype(np.float32)
    warm_result=np.asarray(plugin.process(warm,SAMPLE_RATE,buffer_size=BLOCK,reset=True),dtype=np.float32)
    if not np.all(np.isfinite(warm_result)) or float(np.max(np.abs(warm_result)))<1e-8:
        # This exact official model has a repeatable non-zero warm-up response.
        # setState itself masks model-loading errors, so don't signal READY
        # merely because assigning the preset succeeded.
        raise RuntimeError('Model produced no valid warm-up response')
    from state_codec import summary
    actual=summary(plugin.raw_state)['parameters']
    for key,wanted in (('2',config['voice_id']),('3',config['formant_shift']),('4',config['pitch_shift'])):
        if abs(actual[key]-wanted)>1e-3:
            raise RuntimeError('Plugin parameter mismatch')
    inp=sys.stdin.buffer
    out=sys.stdout.buffer
    out.write(b'MPTN'+struct.pack('<III',1,SAMPLE_RATE,BLOCK))
    out.flush()
    print('MODEL_READY',file=sys.stderr,flush=True)
    frames=0
    maximum_ms=0.
    while True:
        header=exact_read(inp,4,allow_eof=True)
        if header is None:
            break
        count=struct.unpack('<I',header)[0]
        if count!=BLOCK:
            raise ValueError('PCM count must be 960')
        data=exact_read(inp,count*4)
        audio=np.frombuffer(data,dtype='<f4')
        if not np.all(np.isfinite(audio)) or np.any(np.abs(audio)>4):
            raise ValueError('Invalid PCM samples')
        started=time.perf_counter()
        result=np.asarray(plugin.process(audio,SAMPLE_RATE,buffer_size=BLOCK,reset=False),dtype='<f4').reshape(-1)
        maximum_ms=max(maximum_ms,(time.perf_counter()-started)*1000)
        if len(result)!=BLOCK or not np.all(np.isfinite(result)):
            raise RuntimeError('Invalid plugin output')
        # Gain/limiting belongs to Maono Pro, exactly once after inference.
        out.write(struct.pack('<I',BLOCK))
        out.write(result.tobytes())
        out.flush()
        frames+=1
    print(json.dumps({'event':'worker_closed','frames':frames,'max_inference_ms':round(maximum_ms,3)}),file=sys.stderr,flush=True)

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--config',required=True,type=Path)
    args=parser.parse_args()
    try:
        run(args.config.resolve())
    except Exception as exc:
        # Never write logs to the binary protocol or include microphone PCM.
        print('WORKER_ERROR '+type(exc).__name__+': '+str(exc)[:300],file=sys.stderr,flush=True)
        sys.exit(1)
