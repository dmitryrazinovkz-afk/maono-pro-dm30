"""Local DM30 panel; simulation by default, explicit optional volatile RGB control.

Importing and constructing the server never opens a device. The live worker is
started explicitly after binding, and never installs firmware or writes NVM.
"""
from pathlib import Path
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import argparse
import hmac
import json
import os
import secrets
import threading
import time
from urllib.parse import urlsplit

try:
    from .profiles import Profile, ProfileStore
    from .effects import build_offline_packets, render_preview_rgb
    from .protocol import build_frame_request, wrap_hid_output
except ImportError:
    from profiles import Profile, ProfileStore
    from effects import build_offline_packets, render_preview_rgb
    from protocol import build_frame_request, wrap_hid_output

PROJECT = Path(__file__).resolve().parents[1]
MAX_BODY = 4096
STATIC_FILES = {"/": ("index.html", "text/html; charset=utf-8"),
                "/index.html": ("index.html", "text/html; charset=utf-8"),
                "/style.css": ("style.css", "text/css; charset=utf-8"),
                "/app.js": ("app.js", "text/javascript; charset=utf-8")}


class PanelServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self, host, port, profile_path, panel_dir, live_factory=None):
        if host != "127.0.0.1":
            raise ValueError("Panel can bind only to IPv4 loopback127.0.0.1")
        self.profile_store = ProfileStore(Path(profile_path))
        self.profile_lock = threading.RLock()
        self.control_lock = threading.RLock()
        if live_factory is not None and not callable(live_factory):
            raise TypeError("live_factory must construct an inert RGB worker")
        self.live_factory = live_factory
        self.live_worker = None
        self._post_sequence = 0
        self._applied_sequence = 0
        self._closed = False
        self.token = secrets.token_urlsafe(32)
        self.started = time.perf_counter()
        self.panel_dir = Path(panel_dir).resolve()
        self.profile_warning = None
        try:
            self.profile = self.profile_store.load()
            if live_factory is not None and not self.profile_store.path.is_file():
                self.profile = Profile(mode=8, effect="split")
        except (ValueError, OSError) as exc:
            # Never overwrite an invalid saved file merely by opening the panel.
            self.profile = Profile()
            self.profile_warning = "Сохранённый профиль не прочитан. Использованы значения по умолчанию."
        self.active_profile = self.profile
        super().__init__((host, port), PanelHandler)
        self.authority = f"127.0.0.1:{self.server_address[1]}"
        self.origin = f"http://{self.authority}"

    def frame(self, profile):
        elapsed = time.perf_counter() - self.started
        result = build_offline_packets(profile, elapsed)
        if self.live_factory is not None:
            # Live control uses a PC brightness multiplier; the device's
            # existing physical brightness register is deliberately untouched.
            rgb = render_preview_rgb(profile, elapsed)
            packet = build_frame_request(rgb)
            result.update(wire_rgb=rgb, c4_hex=packet.hex(" "),
                          hid_hex=wrap_hid_output(packet).hex(" "),
                          brightness_source="PC profile scalar; saved device brightness remains unchanged",
                          packet_colors_unscaled=False, device_io=False)
        return result

    def metadata(self):
        with self.profile_lock:
            if self.live_factory is None:
                return {"simulation": True, "device_io": False, "live": None}
            worker = self.live_worker
        live = self.worker_snapshot(worker) if worker is not None else {
            "state": "stopped", "frames_submitted": 0, "revision": 0, "error": None}
        return {"simulation": False, "device_io": live["state"] in
                ("connecting", "connected", "stopping"), "live": live}

    @staticmethod
    def worker_snapshot(worker):
        result = worker.snapshot()
        result["state"] = result.get("state", result.get("status", "error"))
        return result

    def next_sequence(self):
        with self.profile_lock:
            self._post_sequence += 1
            return self._post_sequence

    def start_live(self, sequence=None):
        """Explicit startup/manual reconnect only. GET never invokes this."""
        with self.control_lock, self.profile_lock:
            if self.live_factory is None:
                raise ValueError("Live RGB is not enabled for this panel")
            if self._closed:
                raise ValueError("Panel is closing")
            if sequence is not None:
                if sequence < self._applied_sequence:
                    return False
                self._applied_sequence = sequence
            if self.live_worker is not None:
                state = self.worker_snapshot(self.live_worker)["state"]
                if state in ("connecting", "connected"):
                    return True
                if state == "stopping":
                    raise ValueError("Дождись завершения остановки подсветки")
                if not self.live_worker.stop(timeout=0):
                    raise ValueError("Предыдущее подключение ещё завершает работу")
            worker = self.live_factory(self.active_profile)
            worker.update(self.active_profile, self._applied_sequence)
            self.live_worker = worker
            worker.start()
            return True

    def stop_live(self, sequence=None):
        with self.control_lock:
            with self.profile_lock:
                if sequence is not None:
                    if sequence < self._applied_sequence:
                        return False
                    self._applied_sequence = sequence
                worker = self.live_worker
            # Cancellation/join must not hold the profile lock. Native calls
            # remain on the owner; the separate control lock serializes start.
            return True if worker is None else worker.stop(timeout=3)

    def apply_profile(self, profile, sequence, save=False):
        with self.profile_lock:
            if sequence < self._applied_sequence:
                return False
            if save:
                self.profile_store.save(profile)
                self.profile = profile
                self.profile_warning = None
            if self.live_factory is not None:
                self.active_profile = profile
                if self.live_worker is not None:
                    self.live_worker.update(profile, sequence)
            self._applied_sequence = sequence
            return True

    def state_payload(self):
        with self.profile_lock:
            profile = self.active_profile if self.live_factory is not None else self.profile
            saved = (self.profile_store.path.is_file() and self.profile_warning is None
                     and profile == self.profile)
            result = {"profile": profile.to_dict(), "frame": self.frame(profile),
                      "saved": saved, "warning": self.profile_warning}
        result.update(self.metadata())
        return result

    def server_close(self):
        with self.profile_lock:
            self._closed = True
        try:
            self.stop_live()
        finally:
            super().server_close()


class PanelHandler(BaseHTTPRequestHandler):
    server_version = "DM30LocalPanel/1"
    sys_version = ""
    protocol_version = "HTTP/1.0"

    def setup(self):
        super().setup()
        self.connection.settimeout(5)

    def log_message(self, *unused):
        pass  # No profile/token/request-body logging; preview may run at10fps.

    def _headers(self, status, content_type, length):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(length))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Referrer-Policy", "no-referrer")
        self.send_header("Content-Security-Policy", "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'")
        self.send_header("Permissions-Policy", "usb=(), hid=(), serial=(), microphone=(), camera=(), geolocation=()")
        self.send_header("Connection", "close")
        self.end_headers()

    def _json(self, status, value):
        data = json.dumps(value, ensure_ascii=False, allow_nan=False).encode("utf-8")
        self._headers(status, "application/json; charset=utf-8", len(data))
        self.wfile.write(data)

    def _error(self, status, message):
        self._json(status, {"error": message, **self.server.metadata()})

    def _trusted_request(self):
        if self.headers.get("Host") != self.server.authority:
            self._error(403, "Недопустимый локальный адрес")
            return False
        origin = self.headers.get("Origin")
        if origin is not None and origin != self.server.origin:
            self._error(403, "Доступ разрешён только из локальной панели")
            return False
        return True

    def do_HEAD(self):
        if not self._trusted_request():
            return
        route = urlsplit(self.path).path
        if route not in STATIC_FILES:
            self._headers(404, "text/plain; charset=utf-8", 0)
            return
        name, content_type = STATIC_FILES[route]
        p = self.server.panel_dir / name
        if not p.is_file():
            self._headers(404, "text/plain; charset=utf-8", 0)
            return
        self._headers(200, content_type, p.stat().st_size)

    def do_GET(self):
        if not self._trusted_request():
            return
        route = urlsplit(self.path).path
        if route == "/api/state":
            self._json(200, {**self.server.state_payload(), "token": self.server.token})
            return
        if route not in STATIC_FILES:
            self._error(404, "Страница не найдена")
            return
        name, content_type = STATIC_FILES[route]
        try:
            body = (self.server.panel_dir / name).read_bytes()
        except OSError:
            self._error(404, "Файл панели не найден")
            return
        self._headers(200, content_type, len(body))
        self.wfile.write(body)

    def _body(self):
        if self.headers.get("Transfer-Encoding"):
            raise ValueError("Потоковые запросы не поддерживаются")
        if self.headers.get_content_type() != "application/json":
            raise ValueError("Требуется application/json")
        raw_length = self.headers.get("Content-Length", "")
        if not raw_length.isdecimal():
            raise ValueError("Некорректная длина запроса")
        length = int(raw_length)
        if not 1 <= length <= MAX_BODY:
            raise ValueError("Недопустимый размер запроса")
        body = self.rfile.read(length)
        if len(body) != length:
            raise ValueError("Неполный запрос")
        def reject_constant(value):
            raise ValueError("Числа должны быть конечными")
        def unique_pairs(pairs):
            result = {}
            for key, value in pairs:
                if key in result:
                    raise ValueError("Повторяющиеся поля запроса")
                result[key] = value
            return result
        parsed = json.loads(body.decode("utf-8"), parse_constant=reject_constant,
                            object_pairs_hook=unique_pairs)
        if not isinstance(parsed, dict):
            raise ValueError("Требуется объект настроек")
        return parsed

    def do_POST(self):
        sequence = self.server.next_sequence()
        if not self._trusted_request():
            return
        supplied = self.headers.get("X-DM30-Token", "")
        if not supplied.isascii() or not hmac.compare_digest(supplied, self.server.token):
            self._error(403, "Обнови страницу панели и повтори действие")
            return
        route = urlsplit(self.path).path
        allowed = ("/api/preview", "/api/profile", "/api/reset")
        if self.server.live_factory is not None:
            allowed += ("/api/device/start", "/api/device/stop")
        if route not in allowed:
            self._error(404, "Действие не найдено")
            return
        try:
            data = self._body()
            if route in ("/api/device/start", "/api/device/stop"):
                if data:
                    raise ValueError("Управление подключением не принимает дополнительные поля")
                if route.endswith("/start"):
                    self.server.start_live(sequence)
                else:
                    self.server.stop_live(sequence)
                self._json(200, self.server.state_payload())
                return
            if route == "/api/reset":
                if data:
                    raise ValueError("Сброс не принимает дополнительные поля")
                profile = Profile()
            else:
                profile = Profile.from_dict(data)
            if route == "/api/preview":
                applied = True
                if self.server.live_factory is not None:
                    applied = self.server.apply_profile(profile, sequence)
                self._json(200, {"frame": self.server.frame(profile), "applied": applied,
                                 **self.server.metadata()})
                return
            applied = self.server.apply_profile(profile, sequence, save=True)
            self._json(200, {**self.server.state_payload(), "applied": applied})
        except (ValueError, UnicodeDecodeError) as exc:
            self._error(422, str(exc))
        except OSError:
            self._error(500, "Не удалось сохранить профиль на ПК")


def make_server(host="127.0.0.1", port=0, profile_path=None, panel_dir=None, *, live_factory=None):
    name = "live.json" if live_factory is not None else "default.json"
    return PanelServer(host, port, profile_path or PROJECT / "profiles" / name,
                       panel_dir or PROJECT / "panel", live_factory=live_factory)


def native_live_factory(device_path):
    # Validation is lazy with respect to the Windows adapter. These imports
    # are inert, and no native handle exists until start_live starts its owner.
    try:
        from .rgb_session import _native_factory
        from .rgb_worker import LiveRgbWorker
    except ImportError:
        from rgb_session import _native_factory
        from rgb_worker import LiveRgbWorker
    transport_factory = _native_factory(device_path)
    return lambda profile: LiveRgbWorker(transport_factory, profile)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--profile", type=Path)
    parser.add_argument("--live", action="store_true", help="Explicitly control an already-patched DM30; never flashes firmware")
    parser.add_argument("--device-path", help="Explicit original DM30 interface03 HID path; requires --live")
    parser.add_argument("--panel-dir", type=Path, help="Own development asset directory for isolated browser QA")
    parser.add_argument("--open", action="store_true", help="Open the local panel in the default browser")
    args = parser.parse_args(argv)
    if args.live != (args.device_path is not None):
        parser.error("--live and --device-path must be supplied together")
    factory = native_live_factory(args.device_path) if args.live else None
    server = make_server(port=args.port, profile_path=args.profile, panel_dir=args.panel_dir,
                         live_factory=factory)
    try:
        if args.live:
            server.start_live()
        print(json.dumps({"url": server.origin, "pid": os.getpid(), **server.metadata()}, ensure_ascii=False), flush=True)
        if args.open:
            import webbrowser
            webbrowser.open(server.origin)
        server.serve_forever(poll_interval=0.2)
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
