"""Loopback HTTP and fake-worker tests only; never import/open native HID."""
from pathlib import Path
import contextlib
import http.client
import io
import json
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
sys.path.insert(0, str(PROJECT))
from host.panel_server import PanelHandler, main, make_server
from host.profiles import Profile
from host.protocol import decode_request, unwrap_hid_report


class FakeWorker:
    def __init__(self, profile):
        self.profile = profile
        self.status = 'stopped'
        self.revision = 0
        self.starts = 0
        self.stops = []
        self.closed = True

    def start(self):
        self.starts += 1
        self.status, self.closed = 'connected', False
        return True

    def update(self, profile, revision):
        if revision <= self.revision:
            return False
        self.profile, self.revision = profile, revision
        return True

    def stop(self, timeout=3):
        self.stops.append(timeout)
        if timeout == 0 and not self.closed:
            return False
        self.status, self.closed = 'stopped', True
        return True

    def snapshot(self):
        return {'status': self.status, 'frames_submitted': int(self.starts > 0),
                'revision': self.revision, 'error': None, 'closed': self.closed}


class LivePanelTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='panel-live-', dir=HERE)
        self.folder = Path(self.temp.name).resolve()
        self.assertTrue(self.folder.is_relative_to(HERE))
        self.workers = []
        def factory(profile):
            worker = FakeWorker(profile)
            self.workers.append(worker)
            return worker
        self.path = self.folder / 'live.json'
        self.server = make_server(profile_path=self.path, live_factory=factory)
        self.thread = threading.Thread(target=lambda: self.server.serve_forever(poll_interval=0.02), daemon=True)
        self.thread.start()
        self.port = self.server.server_address[1]
        self.token = self.server.token

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=3)
        self.assertFalse(self.thread.is_alive())
        self.assertTrue(self.folder.is_relative_to(HERE))
        self.temp.cleanup()

    def request(self, route='/api/state', data=None, headers=None):
        conn = http.client.HTTPConnection('127.0.0.1', self.port, timeout=4)
        supplied = {'Origin': self.server.origin, 'Content-Type': 'application/json',
                    'X-DM30-Token': self.token}
        supplied.update(headers or {})
        try:
            conn.request('GET' if data is None else 'POST', route,
                         body=None if data is None else json.dumps(data).encode(), headers=supplied)
            response = conn.getresponse()
            return response.status, json.loads(response.read())
        finally:
            conn.close()

    def test_construction_get_and_preview_never_start_device(self):
        self.assertEqual(self.workers, [])
        for _ in range(2):
            code, state = self.request()
            self.assertEqual(code, 200)
            self.assertFalse(state['simulation'])
            self.assertFalse(state['device_io'])
            self.assertEqual(state['live']['state'], 'stopped')
            self.assertEqual(state['profile']['mode'], 8)
        draft = Profile(mode=8, effect='gradient', brightness=43)
        self.assertEqual(self.request('/api/preview', draft.to_dict())[0], 200)
        self.assertEqual(self.workers, [])
        self.assertEqual(self.server.active_profile, draft)
        self.assertFalse(self.path.exists())
        self.assertFalse(any(x.endswith('windows_hid') for x in sys.modules))

    def test_manual_start_stop_and_draft_resume_without_autoreconnect(self):
        self.assertEqual(self.request('/api/device/start', {})[0], 200)
        first = self.workers[0]
        state = self.request()[1]
        self.assertEqual(state['live']['state'], 'connected')
        self.assertTrue(state['device_io'])
        self.request('/api/device/start', {})
        self.assertEqual((len(self.workers), first.starts), (1, 1))
        self.request('/api/device/stop', {})
        self.assertEqual(first.status, 'stopped')
        draft = Profile(mode=8, color_a='#1234FF', effect='split')
        self.request('/api/preview', draft.to_dict())
        self.request()
        self.assertEqual(len(self.workers), 1)
        self.assertFalse(self.request()[1]['device_io'])
        self.request('/api/device/start', {})
        self.assertEqual(len(self.workers), 2)
        self.assertEqual(self.workers[1].profile, draft)
        self.assertFalse(self.path.exists())

    def test_save_reset_and_preview_keep_disk_and_active_profile_distinct(self):
        self.server.start_live()
        saved = Profile(mode=8, brightness=77, effect='gradient')
        code, result = self.request('/api/profile', saved.to_dict())
        self.assertEqual(code, 200)
        self.assertTrue(result['saved'])
        disk = self.path.read_bytes()
        draft = Profile(mode=8, brightness=23, effect='split')
        self.request('/api/preview', draft.to_dict())
        self.assertEqual(self.workers[0].profile, draft)
        self.assertEqual(self.server.profile, saved)
        self.assertEqual(self.path.read_bytes(), disk)
        self.assertFalse(self.request()[1]['saved'])
        self.request('/api/reset', {})
        self.assertEqual(self.workers[0].profile, Profile())
        self.assertEqual(json.loads(self.path.read_text()), Profile().to_dict())

    def test_live_brightness_scales_only_outgoing_frame_without_stock_request(self):
        draft = Profile(mode=8, brightness=37, effect='split')
        code, result = self.request('/api/preview', draft.to_dict())
        self.assertEqual(code, 200)
        frame = result['frame']
        expected = [[int(draft.color_a[i:i+2], 16)*37//100 for i in (1, 3, 5)]]*3
        expected += [[int(draft.color_b[i:i+2], 16)*37//100 for i in (1, 3, 5)]]*3
        self.assertEqual(frame['rgb'], expected)
        self.assertEqual(frame['wire_rgb'], expected)
        self.assertFalse(frame['packet_colors_unscaled'])
        self.assertFalse(frame['device_io'])
        decoded = decode_request(unwrap_hid_report(bytes.fromhex(frame['hid_hex'])))
        self.assertEqual(decoded['command'], 'frame')
        self.assertEqual(decoded['rgb'], expected)

    def test_security_guards_and_invalid_body_do_not_touch_worker(self):
        for headers in ({'Host': 'evil.example'}, {'Origin': 'https://evil.example'},
                        {'X-DM30-Token': 'wrong'}):
            self.assertEqual(self.request('/api/device/start', {}, headers)[0], 403)
        self.assertEqual(self.request('/api/device/start', {'flash': True})[0], 422)
        self.assertEqual(self.request('/api/flash', {})[0], 404)
        self.assertEqual(self.workers, [])

    def test_older_slow_preview_cannot_overwrite_reset_even_after_client_abort(self):
        self.server.start_live()
        entered, release = threading.Event(), threading.Event()
        original = PanelHandler._body
        stale = Profile(mode=8, color_a='#112233', effect='split')
        responses = []
        def delayed(handler):
            data = original(handler)
            if data.get('color_a') == stale.color_a:
                entered.set()
                if not release.wait(3):
                    raise AssertionError('Test failed to release the delayed request')
            return data
        with patch.object(PanelHandler, '_body', delayed):
            pending = threading.Thread(target=lambda: responses.append(self.request('/api/preview', stale.to_dict())))
            pending.start()
            try:
                self.assertTrue(entered.wait(2))
                self.assertEqual(self.request('/api/reset', {})[0], 200)
            finally:
                release.set()
                pending.join(timeout=3)
        self.assertFalse(pending.is_alive())
        self.assertFalse(responses[0][1]['applied'])
        self.assertEqual(self.workers[0].profile, Profile())
        self.assertEqual(self.server.active_profile, Profile())
        self.assertEqual(json.loads(self.path.read_text()), Profile().to_dict())

    def test_manual_restart_waits_until_old_owner_is_closed(self):
        self.server.start_live()
        self.workers[0].status = 'error'
        self.workers[0].closed = False
        self.assertEqual(self.request('/api/device/start', {})[0], 422)
        self.assertEqual(len(self.workers), 1)
        self.workers[0].closed = True
        self.assertEqual(self.request('/api/device/start', {})[0], 200)
        self.assertEqual(len(self.workers), 2)

    def test_start_waits_for_stop_without_blocking_state_or_draft_updates(self):
        self.server.start_live()
        worker = self.workers[0]
        entered, release, start_called = (threading.Event() for _ in range(3))
        original_stop = worker.stop
        def delayed_stop(timeout=3):
            entered.set()
            if not release.wait(3):
                raise AssertionError('Test failed to release owner shutdown')
            return original_stop(timeout)
        worker.stop = delayed_stop
        stop_sequence = self.server.next_sequence()
        stopping = threading.Thread(target=lambda: self.server.stop_live(stop_sequence))
        results = []
        def start():
            sequence = self.server.next_sequence()
            start_called.set()
            results.append(self.server.start_live(sequence))
        starting = threading.Thread(target=start)
        stopping.start()
        try:
            self.assertTrue(entered.wait(2))
            starting.start()
            self.assertTrue(start_called.wait(2))
            # HTTP GET can complete while stop joins; it takes no control lock.
            self.assertEqual(self.request()[0], 200)
            self.assertEqual(len(self.workers), 1)
            self.assertTrue(starting.is_alive())
        finally:
            release.set()
            stopping.join(timeout=3)
            if starting.ident is not None:
                starting.join(timeout=3)
        self.assertFalse(stopping.is_alive())
        self.assertFalse(starting.is_alive())
        self.assertEqual(results, [True])
        self.assertEqual(len(self.workers), 2)
        self.assertTrue(worker.closed)

    def test_simulation_rejects_device_routes_and_cli_requires_explicit_live_pair(self):
        other = make_server(profile_path=self.folder / 'sim.json')
        try:
            self.assertIsNone(other.live_factory)
            self.assertEqual(other.metadata(), {'simulation': True, 'device_io': False, 'live': None})
        finally:
            other.server_close()
        for args in (['--live'], ['--device-path', 'anything']):
            with self.subTest(args=args), contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                main(args)
            self.assertEqual(error.exception.code, 2)


if __name__ == '__main__':
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(LivePanelTests))
    report = {'scope': 'IPv4 loopback HTTP + injected fake workers only; no native device calls',
              'passed': result.wasSuccessful() and not result.skipped,
              'tests_run': result.testsRun, 'skipped': len(result.skipped),
              'native_hid_imported': any(x.endswith('windows_hid') for x in sys.modules),
              'device_io': False, 'log': stream.getvalue()}
    (HERE / 'panel-live-tests.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
    print(stream.getvalue())
    print(json.dumps({key: value for key, value in report.items() if key != 'log'}, indent=2))
    raise SystemExit(0 if report['passed'] else 1)
