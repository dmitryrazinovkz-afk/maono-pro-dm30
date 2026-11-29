"""Explicit local-only C7 file provider for the separately prepared vendor UI."""
from pathlib import Path
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import argparse
import hashlib
import json
import sys

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))  # Embedded Python uses an isolated ._pth.

EXPECTED = 'c24f9c5b15f9c0ff8226130da7dcd36630299be717656354226406d070e2d776'


class Server(ThreadingHTTPServer):
    allow_reuse_address = False
    daemon_threads = True
    request_queue_size = 8


def files(path):
    image = Path(path).read_bytes()
    if len(image) != 25879 or hashlib.sha256(image).hexdigest() != EXPECTED:
        raise ValueError('Only the exact reviewed generated C7 container may be served.')
    from container_format import parse_container
    if parse_container(image).summary()['raw_sha256'] != 'c7e1e6431de110228c7e6e471326319e1dbb851ff4d7d2442b1e6972e82052a8':
        raise ValueError('C7 raw image differs.')
    def manifest(model, number, name, version, size):
        return json.dumps([{'proj_name':model,'proj_ver':'1.0.00','f_sn':number,
            'f_name':name,'f_ver':version,'f_len':size,'proj_remark':None,
            'proj_remark_en':None,'f_remark':None,'f_remark_en':None}]).encode()
    return {'/upinfo_test.aspx?proj_name=DM30':manifest('DM30',44,'DM30_MCU','1.2.9',len(image)),
            '/upinfo_test.aspx?proj_name=DM30_dsp':manifest('DM30_dsp',45,'DM30_DSP','7.2.0',98576),
            '/dnfile_test.aspx?f_sn=44':image}


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.0'
    server_version = 'MaonoProExperimentalLocal/1'
    sys_version = ''
    def setup(self):
        super().setup(); self.connection.settimeout(5)
    def log_message(self, *args):
        pass
    def response(self, status, body=b'', binary=False):
        self.close_connection=True;self.send_response(status)
        self.send_header('Content-Type','application/octet-stream' if binary else 'application/json')
        self.send_header('Content-Length',str(len(body)));self.send_header('Cache-Control','no-store')
        self.send_header('Connection','close');self.end_headers();self.wfile.write(body)
    def do_GET(self):
        if self.headers.get_all('Host',[]) != ['127.0.0.1:8766']:
            self.response(403);return
        origins=self.headers.get_all('Origin',[])
        if origins and origins != ['http://127.0.0.1:8766']:
            self.response(403);return
        if self.headers.get('Transfer-Encoding') is not None or self.headers.get_all('Content-Length',[]) not in ([],['0']):
            self.response(400);return
        if self.path not in self.server.payloads:
            self.response(404);return
        self.response(200,self.server.payloads[self.path],self.path.startswith('/dnfile'))
    def deny(self):
        self.response(405)
    do_POST=do_PUT=do_DELETE=do_PATCH=do_HEAD=do_OPTIONS=do_TRACE=do_CONNECT=deny


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--firmware',type=Path,required=True)
    parser.add_argument('--accept-experimental-risk',action='store_true',required=True)
    args=parser.parse_args()
    payloads=files(args.firmware)
    # A busy port is an error. No process termination, port fallback or LAN bind.
    server=Server(('127.0.0.1',8766),Handler)
    server.payloads=payloads
    print('Experimental C7 local provider active on127.0.0.1:8766.\n'
          'Only the prepared vendor updater may be used; choose Upgrade there manually.\n'
          'No firmware is written by this provider. Ctrl+C stops it.',flush=True)
    try:server.serve_forever(poll_interval=.2)
    except KeyboardInterrupt:pass
    finally:server.server_close()


if __name__=='__main__':main()
