"""VisionCell과 AGV 2의 로컬 네트워크 연결. 라즈베리파이에서 실행한다."""

import argparse
from collections import deque
from datetime import datetime, timezone
import fcntl
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import signal
import sqlite3
import subprocess
import sys
from threading import Lock, Thread
from urllib.parse import parse_qs, urlsplit
from uuid import uuid4

from after_stop_test import RouteTimings


STATE_DIR = Path.home() / ".visioncell-agv2"
SCRIPT = Path(__file__).with_name("after_stop_test.py")
STOP_TIMEOUT = 3


def stop_motor():
    from accept_agv import ADDRESS
    from smbus import SMBus

    with (Path.home() / ".visioncell-agv2-drive.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        bus = SMBus(1)
        try:
            bus.write_byte_data(ADDRESS, 0x02, 0)
        finally:
            bus.close()


class Controller:
    def __init__(self, journal, script=SCRIPT, emergency_stop=stop_motor):
        self.lock = Lock()
        self.script = script
        self.emergency_stop = emergency_stop
        self.database = sqlite3.connect(journal, check_same_thread=False)
        self.database.execute("CREATE TABLE IF NOT EXISTS events (seq INTEGER PRIMARY KEY, data TEXT NOT NULL)")
        self.database.execute("CREATE TABLE IF NOT EXISTS route_timings (id INTEGER PRIMARY KEY CHECK (id=1), data TEXT NOT NULL)")
        self.database.commit()
        self.journal_id = self._load_journal_id()
        saved = self.database.execute("SELECT data FROM route_timings WHERE id=1").fetchone()
        self.timings = RouteTimings.from_payload(json.loads(saved[0])) if saved else RouteTimings()
        self.process = None
        self.state = "idle"
        self.position = "unknown"
        self.action = "waiting"
        self.angle = None
        self.job_id = None
        self.detail = None
        self.motor_stopped = None
        self._closed = False

    def _load_journal_id(self):
        self.database.execute("CREATE TABLE IF NOT EXISTS journal_identity (id TEXT NOT NULL)")
        previous = self.database.execute("SELECT id FROM journal_identity").fetchone()
        if previous:
            return previous[0]
        identity = uuid4().hex
        self.database.execute("INSERT INTO journal_identity VALUES (?)", (identity,))
        self.database.commit()
        return identity

    def _event(self, kind, position=None, angle=None, detail=None):
        if position is not None:
            self.position = position
        if angle is not None:
            self.angle = angle
        self.action = kind
        item = {
            "event_id": uuid4().hex, "job_id": self.job_id, "kind": kind,
            "position": self.position, "angle": self.angle, "detail": detail,
            "occurred_at": datetime.now(timezone.utc).isoformat(),
        }
        try:
            with self.database:
                self.database.execute("INSERT INTO events(data) VALUES (?)", (json.dumps(item),))
        except sqlite3.Error as error:
            self.detail = f"운행 이력 저장 실패: {error}"

    def snapshot(self, after, journal_id):
        with self.lock:
            if journal_id != self.journal_id:
                after = 0
            rows = self.database.execute("SELECT seq,data FROM events WHERE seq > ? ORDER BY seq LIMIT 100", (after,))
            events = [dict(json.loads(data), sequence=sequence) for sequence, data in rows]
            return {
                "journal_id": self.journal_id, "cursor": events[-1]["sequence"] if events else after,
                "state": self.state, "position": self.position, "action": self.action,
                "angle": self.angle, "job_id": self.job_id, "detail": self.detail,
                "motor_stopped": self.motor_stopped, "events": events,
                "timings": self.timings.to_payload(),
            }

    def save_timings(self, payload):
        with self.lock:
            timings = RouteTimings.from_payload(payload, previous_angles=self.timings.fork_angles)
            if self._closed or self.process is not None or (self.state == "fault" and not self.motor_stopped):
                return None
            with self.database:
                self.database.execute(
                    "INSERT OR REPLACE INTO route_timings (id,data) VALUES (1,?)",
                    (json.dumps(timings.to_payload()),),
                )
            self.timings = timings
            return timings

    def start(self):
        with self.lock:
            if self._closed or self.process is not None or (self.state == "fault" and not self.motor_stopped):
                return False
            process = subprocess.Popen(
                [sys.executable, "-u", str(self.script), "--from-start", "--remote-start",
                 "--timings", json.dumps(self.timings.to_payload())],
                cwd=self.script.parent, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, encoding="utf-8", errors="replace", start_new_session=True,
            )
            self.process = process
            self.state, self.detail, self.angle, self.motor_stopped = "running", None, None, None
            self.job_id = uuid4().hex
            self._event("started", "equipment")
            self.worker = Thread(target=self._monitor, args=(process,), daemon=True)
            self.worker.start()
            return True

    def _monitor(self, process):
        terminal = None
        log = deque(maxlen=8)
        with process.stdout:
            for line in process.stdout:
                log.append(line.strip()[:240])
                if not line.startswith("AGV_EVENT "):
                    continue
                try:
                    item = json.loads(line.removeprefix("AGV_EVENT "))
                    kind = item["kind"]
                    if kind in ("completed", "stopped"):
                        terminal = kind
                    else:
                        with self.lock:
                            self._event(kind, item.get("position"), item.get("angle"))
                except (ValueError, KeyError, TypeError):
                    continue
        code = process.wait()
        needs_stop = code != 0 or terminal is None
        # ExitStack sends the stop command before either terminal event is written.
        stopped = not needs_stop
        if needs_stop and code != 3:  # A different process owns the driver lock.
            try:
                self.emergency_stop()
                stopped = True
            except Exception as error:
                log.append(f"모터 정지 명령 실패: {error}")
        with self.lock:
            self.motor_stopped = stopped if stopped else None
            if needs_stop:
                self.state = "fault"
                self.detail = next((line for line in reversed(log) if line), f"종료 코드 {code}")
                self._event("fault", detail=self.detail)
            else:
                self.state = terminal
                self._event(terminal, "home" if terminal == "completed" else None)
            self.process = None

    def stop(self):
        with self.lock:
            process = self.process
            if process is None:
                if self.state == "fault" and not self.motor_stopped:
                    try:
                        self.emergency_stop()
                    except Exception as error:
                        self.detail = f"모터 정지 명령 실패: {error}"
                    else:
                        self.state, self.motor_stopped, self.detail = "stopped", True, None
                        self._event("stopped")
                return
            if self.state == "stopping":
                return
            self.state = "stopping"
            self._event("stopping")
            try:
                os.killpg(process.pid, signal.SIGINT)
            except ProcessLookupError:
                return
            Thread(target=self._stop_timeout, args=(process,), daemon=True).start()

    @staticmethod
    def _stop_timeout(process):
        try:
            process.wait(timeout=STOP_TIMEOUT)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass

    def close(self):
        with self.lock:
            self._closed = True
            worker = getattr(self, "worker", None)
        self.stop()
        if worker is not None:
            worker.join()
        self.database.close()


def http_handler(controller, token):
    class Handler(BaseHTTPRequestHandler):
        def reply(self, code, body):
            data = json.dumps(body, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            try:
                self.wfile.write(data)
            except (BrokenPipeError, ConnectionResetError):
                pass

        def authorised(self):
            if hmac.compare_digest(self.headers.get("Authorization", "").encode(), f"Bearer {token}".encode()):
                return True
            self.reply(401, {"detail": "AGV 2 연결 토큰을 확인하세요."})
            return False

        def do_GET(self):
            if not self.authorised():
                return
            request = urlsplit(self.path)
            if request.path != "/status":
                self.reply(404, {"detail": "경로를 찾지 못했습니다."})
                return
            values = parse_qs(request.query)
            try:
                after = int(values.get("after", ["0"])[0])
                if not 0 <= after <= 2**63 - 1:
                    raise ValueError
            except ValueError:
                self.reply(400, {"detail": "잘못된 이력 순번입니다."})
                return
            self.reply(200, controller.snapshot(after, values.get("journal", [""])[0]))

        def do_POST(self):
            if not self.authorised():
                return
            if self.path == "/start":
                try:
                    if not controller.start():
                        self.reply(409, {"detail": "AGV 2가 운행 중이거나 모터 정지 확인이 필요합니다."})
                        return
                except OSError as error:
                    self.reply(503, {"detail": f"주행 프로그램 시작 실패: {error}"})
                    return
            elif self.path == "/stop":
                controller.stop()
            else:
                self.reply(404, {"detail": "경로를 찾지 못했습니다."})
                return
            self.reply(202, {"accepted": True})

        def do_PUT(self):
            if not self.authorised():
                return
            if self.path != "/settings":
                self.reply(404, {"detail": "경로를 찾지 못했습니다."})
                return
            try:
                size = int(self.headers.get("Content-Length", "0"))
                if not 0 < size <= 1024:
                    raise ValueError("설정 요청 크기가 올바르지 않습니다.")
                self.connection.settimeout(3)
                payload = json.loads(self.rfile.read(size))
                timings = controller.save_timings(payload)
                if timings is None:
                    self.reply(409, {"detail": "AGV 2 정지를 확인한 뒤 주행 설정을 저장하세요."})
                    return
            except (ValueError, TimeoutError) as error:
                self.reply(400, {"detail": str(error)})
                return
            except sqlite3.Error:
                self.reply(503, {"detail": "라파에서 주행 설정을 저장하지 못했습니다."})
                return
            self.reply(200, timings.to_payload())

        def log_message(self, *_):
            pass

    return Handler


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8092)
    parser.add_argument("--show-token", action="store_true")
    args = parser.parse_args()
    STATE_DIR.mkdir(mode=0o700, exist_ok=True)
    token_file = STATE_DIR / "token"
    try:
        descriptor = os.open(token_file, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError:
        pass
    else:
        with os.fdopen(descriptor, "w") as file:
            file.write(secrets.token_urlsafe(32) + "\n")
    token = token_file.read_text().strip()
    if len(token) < 32:
        parser.exit(1, "AGV 2 토큰 파일이 올바르지 않습니다.\n")
    if args.show_token:
        print(token)
        return

    controller = Controller(STATE_DIR / "events.sqlite3")

    def shutdown(*_):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, shutdown)
    try:
        with ThreadingHTTPServer(("0.0.0.0", args.port), http_handler(controller, token)) as server:
            print(f"AGV 2 연결 대기 | 포트 {args.port}", flush=True)
            server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        controller.close()


if __name__ == "__main__":
    main()
