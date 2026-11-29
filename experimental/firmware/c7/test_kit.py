"""Inert installation-helper checks. No USB, server bind or program launch."""
from pathlib import Path
import hashlib
import io
import json
import tempfile
import unittest
from email.message import Message
from types import SimpleNamespace
import prepare_firmware as firmware
import prepare_updater as updater
import serve_firmware as provider
CHECKS = Path(__file__).resolve().parents[2] / 'kit-checks'
CHECKS.mkdir(exist_ok=True)


class KitChecks(unittest.TestCase):
    reference = None
    vendor = None

    def test_exact_patch_and_no_overwrite(self):
        with tempfile.TemporaryDirectory(dir=CHECKS) as folder:
            out=Path(folder)/'new'
            result=firmware.prepare(self.reference,out)
            file=out/'DM30-RGB-C7-1.2.9.bin'
            self.assertEqual(hashlib.sha256(file.read_bytes()).hexdigest(),firmware.CONTAINER_SHA)
            self.assertFalse(result['firmware_installed'])
            self.assertEqual(len(provider.files(file)),3)
            with self.assertRaises(ValueError):firmware.prepare(self.reference,out)
            before=file.read_bytes();self.assertEqual(file.read_bytes(),before)

    def test_bad_firmware_fails_without_output(self):
        with tempfile.TemporaryDirectory(dir=CHECKS) as folder:
            folder=Path(folder);bad=folder/'bad.bin';bad.write_bytes(bytes(23883));out=folder/'new'
            with self.assertRaises(ValueError):firmware.prepare(bad,out)
            self.assertFalse(out.exists())
            with self.assertRaises(ValueError):provider.files(bad)

    def test_known_updater_patch(self):
        data=(Path(self.vendor)/updater.EXE).read_bytes()
        patched=updater.patch(data)
        self.assertEqual(len(data),len(patched))
        self.assertEqual(hashlib.sha256(patched).hexdigest(),updater.RESULT_SHA)
        self.assertEqual(data[0xef423:0xef429],patched[0xef423:0xef429])
        with self.assertRaises(ValueError):updater.patch(patched)

    def request(self,path,host='127.0.0.1:8766',origin=None,method='GET',length=None):
        handler=object.__new__(provider.Handler);headers=Message();headers['Host']=host
        if origin is not None:headers['Origin']=origin
        if length is not None:headers['Content-Length']=length
        handler.headers=headers;handler.path=path
        handler.server=SimpleNamespace(payloads={'/upinfo_test.aspx?proj_name=DM30':b'[]',
             '/upinfo_test.aspx?proj_name=DM30_dsp':b'[]','/dnfile_test.aspx?f_sn=44':b'file'})
        responses=[];handler.response=lambda status,body=b'',binary=False:responses.append((status,body,binary))
        getattr(handler,'do_'+method)();return responses[0][0]

    def test_provider_fixed_routes(self):
        for route in ('/upinfo_test.aspx?proj_name=DM30','/upinfo_test.aspx?proj_name=DM30_dsp','/dnfile_test.aspx?f_sn=44'):
            self.assertEqual(self.request(route),200)
        for route in ('/dnfile_test.aspx?f_sn=45','/../c7-patch.json','/dnfile_test.aspx?f_sn=44&x=1','/upinfo_test.aspx?proj_name=DM30&proj_name=DM30'):
            self.assertEqual(self.request(route),404)
        self.assertEqual(self.request('/dnfile_test.aspx?f_sn=44',host='localhost:8766'),403)
        self.assertEqual(self.request('/dnfile_test.aspx?f_sn=44',origin='https://example.com'),403)
        self.assertEqual(self.request('/dnfile_test.aspx?f_sn=44',length='1'),400)
        for method in ('HEAD','POST','PUT','DELETE','PATCH','OPTIONS','TRACE','CONNECT'):
            self.assertEqual(self.request('/dnfile_test.aspx?f_sn=44',method=method),405)


if __name__=='__main__':
    import sys
    if len(sys.argv)!=3:raise SystemExit('Supply official firmware path and exact vendor directory.')
    KitChecks.reference=Path(sys.argv.pop(1));KitChecks.vendor=Path(sys.argv.pop(1))
    unittest.main()
