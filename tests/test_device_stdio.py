"""Native-app IPC contract tests; fake controller only, no USB or listener."""
from pathlib import Path
import io
import json
import sys
import tempfile
import time
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from host.device_stdio import DeviceSession, serve
from host.profiles import Profile, ProfileStore

DEVICE = r"\\?\hid#vid_352f&pid_0101&mi_03#original#{guid}"


class FakeController:
    def __init__(self, profile):
        self.profile = profile
        self.status = "stopped"
        self.starts = self.stops = 0
        self.jobs = []

    def start(self):
        self.starts += 1
        self.status = "connected"

    def stop(self, timeout=3):
        if self.status != "stopped":
            self.stops += 1
        self.status = "stopped"
        return True

    def update(self, profile, revision):
        self.profile = profile
        return True

    def snapshot(self):
        return {"status": self.status, "frames_submitted": 1,
                "compiled_version": [1, 2, 9], "error": None}

    def settings_snapshot(self):
        return {"ready": True, "settings": {"gain": 80}, "supported": ["gain"],
                "ranges": {"gain": {"min": 0, "max": 100}}, "last_error": None}

    def submit_setting(self, name, value):
        if name != "gain" or type(value) is not int or not 0 <= value <= 100:
            raise ValueError("Unsupported setting")
        self.jobs.append((name, value))
        return len(self.jobs)

    def refresh_settings(self):
        self.jobs.append(("refresh", None))
        return len(self.jobs)

    def command_status(self, identifier):
        if not 1 <= identifier <= len(self.jobs):
            raise ValueError("Unknown job")
        return {"status": "submitted" if self.jobs[identifier - 1][0] == "factory_reset" else "applied", "error": None}

    def submit_factory_reset(self, *, confirmed=False):
        if confirmed is not True:
            raise ValueError("Confirmation required")
        self.jobs.append(("factory_reset", True))
        self.status = "stopped"
        return len(self.jobs)


class StdioTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="stdio-", dir=HERE)
        self.folder = Path(self.temp.name).resolve()
        self.assertTrue(self.folder.is_relative_to(HERE.resolve()))
        self.path = self.folder / "live.json"
        ProfileStore(self.path).save(Profile(mode=8, effect="wave", speed=1.65))
        self.controllers = []
        self.discovery_calls = []

        def discover():
            self.discovery_calls.append(1)
            return [DEVICE]

        def factory(path, profile):
            self.assertEqual(path, DEVICE)
            controller = FakeController(profile)
            self.controllers.append(controller)
            return controller

        self.session = DeviceSession(self.path, discover=discover, controller_factory=factory)

    def tearDown(self):
        self.session.stop()
        self.assertTrue(self.folder.is_relative_to(HERE.resolve()))
        self.temp.cleanup()

    def connected(self):
        self.session.start()
        deadline = time.perf_counter() + 2
        while time.perf_counter() < deadline:
            if self.session.state()["live"]["state"] == "connected":
                return self.controllers[-1]
            time.sleep(0.001)
        self.fail("Fake controller did not start")

    def test_construction_state_and_profile_edits_never_start_controller(self):
        self.assertEqual(self.session.state()["live"]["state"], "stopped")
        profile = self.session.profile.to_dict()
        profile["color_a"] = "#0055FF"
        state = self.session.dispatch("preview", profile)
        self.assertFalse(state["saved"])
        self.assertEqual(self.discovery_calls, [])
        self.assertEqual(self.controllers, [])

    def test_native_ui_state_shape_and_one_controller_owner(self):
        controller = self.connected()
        self.session.start()
        state = self.session.state()
        self.assertEqual(len(self.controllers), 1)
        self.assertEqual(controller.starts, 1)
        self.assertEqual(state["settings"], {"gain": 80})
        self.assertEqual(state["identity"]["mcu_version"], [1, 2, 9])
        self.assertEqual(len(state["frame"]["rgb"]), 6)
        self.assertTrue(state["settings_ready"])

    def test_stop_and_restart_uses_latest_unsaved_draft(self):
        first = self.connected()
        self.session.stop()
        profile = self.session.profile.to_dict()
        profile["color_b"] = "#AA00FF"
        self.session.preview(profile)
        self.assertEqual(len(self.controllers), 1)
        self.assertEqual(first.stops, 1)
        self.assertEqual(self.session.state()["live"]["state"], "stopped")
        second = self.connected()
        self.assertIsNot(first, second)
        self.assertEqual(second.profile.color_b, "#AA00FF")
        self.assertNotEqual(ProfileStore(self.path).load().color_b, "#AA00FF")

    def test_save_is_pc_only_and_invalid_profile_preserves_file(self):
        before = self.path.read_bytes()
        with self.assertRaises(ValueError):
            self.session.dispatch("save", {"mode": 8})
        self.assertEqual(self.path.read_bytes(), before)
        profile = self.session.profile.to_dict()
        profile["speed"] = 2
        state = self.session.dispatch("save", profile)
        self.assertTrue(state["saved"])
        self.assertEqual(ProfileStore(self.path).load().speed, 2)
        self.assertEqual(self.controllers, [])

    def test_jobs_are_asynchronous_and_unknown_commands_are_rejected(self):
        controller = self.connected()
        result = self.session.dispatch("set_setting", {"name": "gain", "value": 80})
        self.assertEqual(result, {"job_id": 1})
        self.assertTrue(self.session.dispatch("job", {"id": 1})["done"])
        for method, params in (("flash", {}), ("update", {}), ("write", {}),
                               ("set_setting", {"name": "arbitrary_address", "value": 1}),
                               ("start", {"path": DEVICE}), ("job", {"id": True})):
            with self.subTest(method=method), self.assertRaises(ValueError):
                self.session.dispatch(method, params)
        self.assertEqual(controller.jobs, [("gain", 80)])

    def test_ambiguous_devices_never_construct_controller(self):
        self.session._discover = lambda: [DEVICE, DEVICE.replace("original", "second")]
        self.session.start()
        self.session._starter.join(timeout=2)
        self.assertEqual(self.session.state()["live"]["state"], "error")
        self.assertEqual(self.controllers, [])

    def test_factory_reset_requires_exact_confirmation_and_is_separate_from_settings(self):
        controller = self.connected()
        for params in ({}, {"confirmed": False}, {"confirmed": 1}, {"confirmed": True, "extra": 1}):
            with self.subTest(params=params), self.assertRaises(ValueError):
                self.session.dispatch("factory_reset", params)
        self.assertEqual(controller.jobs, [])
        reply = self.session.dispatch("factory_reset", {"confirmed": True})
        self.assertEqual(reply, {"job_id": 1})
        job = self.session.dispatch("job", {"id": 1})
        self.assertTrue(job["done"])
        self.assertEqual(job["status"], "submitted")

    def test_cancel_absent_device_stops_wait_without_any_native_start(self):
        self.session._discover = lambda: []
        self.session.start()
        self.session.stop()
        self.assertFalse(self.session._starter.is_alive())
        self.assertEqual(self.session.state()["live"]["state"], "stopped")
        self.assertEqual(self.controllers, [])

    def test_json_lines_contract_errors_and_shutdown_are_correlated(self):
        requests = ["{bad json}", '{"id":1,"id":2,"method":"state","params":{}}',
                    json.dumps({"id": 3, "method": "state", "params": {}}),
                    json.dumps({"id": 4, "method": "shutdown", "params": {}}),
                    json.dumps({"id": 5, "method": "start", "params": {}})]
        output = io.StringIO()
        serve(self.session, io.StringIO("\n".join(requests) + "\n"), output)
        responses = [json.loads(line) for line in output.getvalue().splitlines()]
        self.assertEqual(len(responses), 4)
        self.assertFalse(responses[0]["ok"])
        self.assertFalse(responses[1]["ok"])
        self.assertEqual(responses[2]["id"], 3)
        self.assertTrue(responses[2]["ok"])
        self.assertEqual(responses[3]["id"], 4)
        self.assertEqual(self.controllers, [])


if __name__ == "__main__":
    stream = io.StringIO()
    result = unittest.TextTestRunner(stream=stream, verbosity=2).run(
        unittest.defaultTestLoader.loadTestsFromTestCase(StdioTests))
    report = {"passed": result.wasSuccessful() and not result.skipped,
              "tests_run": result.testsRun, "skipped": len(result.skipped),
              "device_io": False, "network_listener": False,
              "native_adapter_imported": any(name.endswith("windows_hid") for name in sys.modules),
              "log": stream.getvalue()}
    (HERE / "device-stdio-tests.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(stream.getvalue())
    raise SystemExit(0 if report["passed"] else 1)
