#!/usr/bin/env python3
"""Bridge the teaching app to Arduino Uno USB serial and serve the latest camera JPEG."""

import argparse
import contextlib
import hmac
import http.server
import os
import re
import secrets
import signal
import socket
import socketserver
import sys
import threading
import time


PROTOCOL_VERSION = 2
FRAME_LIMIT = 192
READ_SIZE = 512
AUTH_TIMEOUT = 3.0
WRITE_TIMEOUT = 0.05
SERIAL_WRITE_TIMEOUT = WRITE_TIMEOUT / 2
POLL_INTERVAL = 0.01
FRAME_PERIOD = 0.1
FRAME_LIFETIME = 1.5
JPEG_LIMIT = 8 * 1024 * 1024
ID_LIMIT = 2147483647
MIN_PULSE_US = 544
MAX_PULSE_US = 2400
MAX_APPLIED_MS = 1500 * (MAX_PULSE_US - MIN_PULSE_US)
TOKEN_PATTERN = re.compile(rb"[A-Za-z0-9_-]{16,64}")
PRINTABLE = re.compile(rb"[ -~]+")
BOOT_FRAME = re.compile(rb"BOOT,([0-9]+)")
COMMAND_PAYLOADS = {
    b"PING": (),
    b"CFG": (b"min_us=", b"max_us=", b"initial_us=", b"max_us_per_s="),
    b"INIT": (b"move_ms=",),
    b"MOVE": (b"move_ms=", b"target_us="),
    b"JSTART": (b"axis=", b"direction=", b"speed_us_per_s="),
    b"JKEEP": (None,),  # A required ID rather than a named value.
    b"JEND": (None,),
    b"STOP": (),
    b"RECOVER": (),
    b"CYL": (),
    b"CYLMAN": (),
    b"CYLIO": (),
}
DONE_CODES = (b"OK", b"STOPPED", b"RELEASED", b"LIMIT", b"EXPIRED")
ERROR_CODES = (b"INVALID", b"LIMIT", b"BUSY", b"OFF", b"CONFIG", b"DUP", b"SESSION", b"HALTED", b"JOG")


def warn(message):
    print(message, file=sys.stderr, flush=True)


class Lines:
    """Retain only a partial line and discard overlong lines through their LF."""

    def __init__(self):
        self.pending = bytearray()
        self.oversized = False

    def feed(self, data):
        for byte in data:
            if byte == 10:
                line = bytes(self.pending) if not self.oversized else b""
                self.pending.clear()
                self.oversized = False
                yield line
            elif not self.oversized:
                if len(self.pending) == FRAME_LIMIT:
                    self.pending.clear()
                    self.oversized = True
                else:
                    self.pending.append(byte)


def fields_of(line):
    if PRINTABLE.fullmatch(line) is None:
        return []
    fields = line.split(b",")
    return fields if all(fields) else []


def unsigned(value, maximum):
    if value.isdigit():
        number = int(value)
        if number <= maximum:
            return number
    return None


def protocol_id(value):
    return unsigned(value, ID_LIMIT) or None


def valid_response(fields):
    match fields:
        case [b"CSTATE", _, sequence, sensor, phase, cycle]:
            return (protocol_id(sequence) is not None and sensor in (b"0", b"1")
                    and unsigned(phase, 5) is not None and unsigned(cycle, ID_LIMIT) is not None)
        case [b"STATE", _, sequence, mode, active, position]:
            if protocol_id(sequence) is None or not position.startswith(b"position_us="):
                return False
            pulses = position.removeprefix(b"position_us=").split(b"/")
            if len(pulses) != 6:
                return False
            if mode in (b"MOVING", b"JOGGING"):
                valid_active = protocol_id(active) is not None
            elif mode in (b"OFF", b"IDLE", b"HALTED"):
                valid_active = unsigned(active, 0) == 0
            else:
                return False
            if not valid_active:
                return False
            if pulses == [b"-1"] * 6:
                return mode in (b"OFF", b"HALTED")
            if pulses[0] == b"-1" and mode in (b"OFF", b"MOVING", b"HALTED"):
                return all(p.isdigit() and MIN_PULSE_US <= int(p) <= MAX_PULSE_US for p in pulses[1:])
            return mode != b"OFF" and all(
                pulse.isdigit() and MIN_PULSE_US <= int(pulse) <= MAX_PULSE_US for pulse in pulses
            )
        case [b"ACK", _, command, duration]:
            return (protocol_id(command) is not None and duration.startswith(b"applied_ms=")
                    and unsigned(duration.removeprefix(b"applied_ms="), MAX_APPLIED_MS) is not None)
        case [b"DONE", _, command, outcome]:
            return protocol_id(command) is not None and outcome in DONE_CODES
        case [b"ERR", _, command, reason]:
            return protocol_id(command) is not None and reason in ERROR_CODES
        case [b"LOST", _, b"WATCHDOG"]:
            return True
    return False


class LinkError(OSError):
    pass


class VersionError(Exception):
    pass


def discard_link_input(link):
    pending = Lines()
    boot = None
    deadline = time.monotonic() + WRITE_TIMEOUT
    while data := link.read():
        for line in pending.feed(data):
            if BOOT_FRAME.fullmatch(line):
                boot = line
        if time.monotonic() >= deadline:
            raise LinkError("receive queue stalled")
    return boot, pending


class SerialLink:
    def __init__(self, serial_module, device):
        self.port = serial_module.Serial(
            port=device, baudrate=115200, bytesize=serial_module.EIGHTBITS,
            parity=serial_module.PARITY_NONE, stopbits=serial_module.STOPBITS_ONE,
            timeout=0, write_timeout=SERIAL_WRITE_TIMEOUT, exclusive=True,
        )

    def read(self):
        # Reading even when the queue is empty lets pySerial detect a USB hangup.
        return self.port.read(READ_SIZE)

    def write(self, data):
        # A previous frame can still be shifting out at 115200 baud. Give it and
        # this one write a shared deadline, with no retry if the write is partial.
        deadline = time.monotonic() + (WRITE_TIMEOUT - SERIAL_WRITE_TIMEOUT)
        while self.port.out_waiting:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise LinkError("serial transmit stalled")
            time.sleep(min(0.001, remaining))
        if time.monotonic() >= deadline:
            raise LinkError("serial transmit stalled")
        if self.port.write(data) != len(data):
            raise LinkError("serial transmit stalled")

    def close(self):
        self.port.close()


class LimitedThreads(socketserver.ThreadingMixIn):
    """Bound unauthenticated connections and keep them off the active control loop."""

    daemon_threads = True

    def process_request(self, request, client_address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except BaseException:
            self.slots.release()
            raise

    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            self.slots.release()


class ControlServer(LimitedThreads, socketserver.TCPServer):
    allow_reuse_address = True
    request_queue_size = 16

    def __init__(self, address, token, open_link):
        self.slots = threading.BoundedSemaphore(16)
        self.token = token
        self.open_link = open_link
        self.link = None
        self.last_session = None
        self.controller = threading.Lock()
        self.stopping = threading.Event()
        super().__init__(address, ControlHandler)

    def server_close(self):
        self.stopping.set()
        super().server_close()
        with self.controller:
            self.close_link()

    def close_link(self):
        if self.link is not None:
            try:
                self.link.close()
            except OSError:
                warn("우노 시리얼 연결을 닫는 중 오류가 발생했습니다.")
            finally:
                self.link = None

    def prepare_link(self):
        if self.link is not None:
            try:
                return discard_link_input(self.link)
            except OSError:
                self.close_link()
        # An idle device may have been unplugged and reattached. Reopen before
        # acknowledging the new controller, with no command sent to either device.
        self.link = self.open_link()
        return discard_link_input(self.link)


class ControlHandler(socketserver.BaseRequestHandler):
    def handle(self):
        sock = self.request
        try:
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            incoming = Lines()
            following = self.authenticate(incoming)
            sock.settimeout(WRITE_TIMEOUT)
            if following is None:
                sock.sendall(b"BRIDGEERR,AUTH\n")
                return
            if not self.server.controller.acquire(blocking=False):
                sock.sendall(b"BRIDGEERR,BUSY\n")
                return
            try:
                self.handle_controller(incoming, following)
            except VersionError:
                sock.settimeout(WRITE_TIMEOUT)
                sock.sendall(b"BRIDGEERR,VERSION\n")
            finally:
                self.server.controller.release()
        except OSError:
            pass  # Closed or blocked TCP connection. Never retry its writes.

    def authenticate(self, incoming):
        deadline = time.monotonic() + AUTH_TIMEOUT
        while not self.server.stopping.is_set():
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return None
            self.request.settimeout(remaining)
            try:
                data = self.request.recv(READ_SIZE)
            except TimeoutError:
                return None
            if not data or time.monotonic() >= deadline:
                return None
            lines = incoming.feed(data)
            first = next(lines, None)
            if first is not None:
                fields = fields_of(first)
                if len(fields) == 2 and fields[0] == b"AUTH" and hmac.compare_digest(fields[1], self.server.token):
                    return lines
                return None
            if incoming.oversized:
                return None
        return None

    def handle_controller(self, incoming, following):
        server = self.server
        if server.stopping.is_set():
            return
        try:
            boot, outgoing = server.prepare_link()
        except OSError:
            self.link_failed()
            return

        self.request.sendall(f"BRIDGE,{PROTOCOL_VERSION}\n".encode("ascii"))
        self.session = None
        self.ready = False
        if boot is not None:
            self.send_response(boot)
        if not self.forward_responses(outgoing):
            return
        batch_deadline = time.monotonic() + WRITE_TIMEOUT
        while not server.stopping.is_set():

            # Only a bounded socket read is in flight. Frames are written once, in order.
            for line in following:
                if self.accept_command(line):
                    if time.monotonic() >= batch_deadline:
                        return
                    try:
                        server.link.write(line + b"\n")
                    except OSError:
                        self.link_failed()
                        return
            if not self.forward_responses(outgoing):
                return

            self.request.settimeout(POLL_INTERVAL)
            try:
                data = self.request.recv(READ_SIZE)
            except TimeoutError:
                following = ()
                continue
            if not data:
                return
            following = incoming.feed(data)
            batch_deadline = time.monotonic() + WRITE_TIMEOUT

    def forward_responses(self, outgoing):
        try:
            data = self.server.link.read()
        except OSError:
            self.link_failed()
            return False
        self.request.settimeout(WRITE_TIMEOUT)
        return all(self.send_response(line) for line in outgoing.feed(data))

    def link_failed(self):
        try:
            self.request.settimeout(WRITE_TIMEOUT)
            self.request.sendall(b"BRIDGEERR,SERIAL\n")
        finally:
            with contextlib.suppress(OSError):
                self.request.shutdown(socket.SHUT_RDWR)
            self.server.close_link()
            warn("우노 시리얼을 열거나 사용할 수 없습니다. USB 장치와 접근 권한을 확인하세요.")

    def accept_command(self, line):
        fields = fields_of(line)
        if not fields:
            return False
        kind = fields[0]
        if kind == b"HELLO":
            if len(fields) != 3 or not fields[1].isdigit():
                return False
            session = protocol_id(fields[2])
            if session is None:
                return False
            if int(fields[1]) != PROTOCOL_VERSION:
                raise VersionError()
            if self.session is None and session != self.server.last_session:
                self.session = session
                self.server.last_session = session
            return self.session == session
        payload = COMMAND_PAYLOADS.get(kind)
        if (not self.ready or payload is None or len(fields) != 3 + len(payload)
                or protocol_id(fields[1]) != self.session or protocol_id(fields[2]) is None):
            return False
        # The Uno owns motion validation and reports payload errors for valid command IDs.
        return all(protocol_id(field) is not None if key is None else field.startswith(key)
                   for key, field in zip(payload, fields[3:]))

    def send_response(self, line):
        boot = BOOT_FRAME.fullmatch(line)
        if boot:
            if int(boot[1]) != PROTOCOL_VERSION:
                self.unsupported_firmware()
            self.request.sendall(line + b"\n")
            return not self.ready
        fields = fields_of(line)
        if not fields:
            return True
        kind = fields[0]
        if kind == b"READY" and len(fields) == 3 and fields[1].isdigit():
            if self.session is not None and protocol_id(fields[2]) == self.session:
                if int(fields[1]) != PROTOCOL_VERSION:
                    self.unsupported_firmware()
                self.request.sendall(line + b"\n")
                self.ready = True
            return True
        if not self.ready or not valid_response(fields) or protocol_id(fields[1]) != self.session:
            return True
        self.request.sendall(line + b"\n")
        return kind != b"LOST"

    def unsupported_firmware(self):
        warn("우노 펌웨어의 통신 버전이 다릅니다. 버전 2 펌웨어를 올리세요.")
        raise VersionError()


class Frames:
    """Keep one immutable JPEG snapshot and its capture identity."""

    def __init__(self):
        self.lock = threading.Lock()
        self.epoch = secrets.randbelow(ID_LIMIT - 1) + 1
        self.sequence = 0
        self.frame = None

    def start_stream(self):
        with self.lock:
            self.epoch = self.epoch % ID_LIMIT + 1
            self.sequence = 0
            self.frame = None

    def publish(self, jpeg, captured_at):
        with self.lock:
            self.sequence += 1
            self.frame = (self.epoch, self.sequence, jpeg, captured_at)

    def clear(self):
        with self.lock:
            self.frame = None

    def latest(self):
        with self.lock:
            frame = self.frame
        if frame is not None and time.monotonic() - frame[3] <= FRAME_LIFETIME:
            return frame
        return None


class CameraServer(LimitedThreads, http.server.HTTPServer):
    request_queue_size = 8

    def __init__(self, address, token, frames):
        self.slots = threading.BoundedSemaphore(8)
        self.token = token
        self.frames = frames
        super().__init__(address, CameraHandler)


class CameraHandler(http.server.BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(0.75)
        super().setup()

    def log_message(self, format, *args):
        pass  # Requests and headers may carry secrets; never log them.

    def do_GET(self):
        try:
            tokens = self.headers.get_all("X-Teaching-Token", [])
            token = tokens[0].encode("latin1") if len(tokens) == 1 else b""
            if not hmac.compare_digest(token, self.server.token):
                self.respond(401)
            elif self.path != "/frame.jpg":
                self.respond(404)
            else:
                frame = self.server.frames.latest()
                if frame is None:
                    self.respond(503)
                else:
                    self.respond(200, frame)
        except OSError:
            pass  # An HTTP client's slow read or disconnect leaves control untouched.

    def respond(self, status, frame=None):
        self.send_response(status)
        self.send_header("Cache-Control", "no-store")
        if frame is None:
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        epoch, sequence, jpeg, _ = frame
        self.send_header("Content-Type", "image/jpeg")
        self.send_header("Content-Length", str(len(jpeg)))
        self.send_header("X-Camera-Epoch", str(epoch))
        self.send_header("X-Frame-Sequence", str(sequence))
        self.end_headers()
        self.wfile.write(jpeg)


def usb_capture(frames, index, width, height, stopped):
    try:
        import cv2
    except (ImportError, OSError):
        warn("python3-opencv를 불러올 수 없습니다. 설치 후 중계를 다시 시작하세요.")
        return

    failed = False
    while not stopped.is_set():
        camera = None
        try:
            camera = cv2.VideoCapture(index, cv2.CAP_V4L2)
            if camera.isOpened():
                camera.set(cv2.CAP_PROP_FRAME_WIDTH, width)
                camera.set(cv2.CAP_PROP_FRAME_HEIGHT, height)
                camera.set(cv2.CAP_PROP_FPS, 10)
                camera.set(cv2.CAP_PROP_BUFFERSIZE, 1)
                frames.start_stream()
                while not stopped.is_set():
                    started_at = time.monotonic()
                    ok, image = camera.read()
                    if not ok or image is None or image.size == 0:
                        break
                    captured_at = time.monotonic()
                    ok, jpeg = cv2.imencode(".jpg", image, [cv2.IMWRITE_JPEG_QUALITY, 80])
                    if not ok or jpeg.nbytes > JPEG_LIMIT:
                        break
                    frames.publish(jpeg.tobytes(), captured_at)
                    failed = False
                    stopped.wait(max(0.0, FRAME_PERIOD - (time.monotonic() - started_at)))
        except (cv2.error, OSError):
            pass
        finally:
            frames.clear()
            if camera is not None:
                camera.release()
        if not stopped.is_set() and not failed:
            warn("USB 카메라 영상을 읽을 수 없습니다. 장치 번호와 연결을 확인하세요.")
            failed = True
        stopped.wait(1)


def main():
    parser = argparse.ArgumentParser(description="로봇팔 티칭 도구 Raspberry Pi 중계")
    parser.add_argument("--serial", required=True, help="Arduino Uno의 USB 시리얼 장치")
    parser.add_argument("--host", default="127.0.0.1", help="서비스가 수신하는 IPv4 주소")
    parser.add_argument("--control-port", type=int, default=8765)
    parser.add_argument("--camera-port", type=int, default=8766)
    parser.add_argument("--camera", type=int, default=0, help="USB 카메라 번호")
    parser.add_argument("--width", type=int, default=640)
    parser.add_argument("--height", type=int, default=480)
    options = parser.parse_args()
    if not all(0 <= port <= 65535 for port in (options.control_port, options.camera_port)):
        parser.error("포트는 0~65535 범위로 지정하세요.")
    if not 1 <= options.width <= 4096 or not 1 <= options.height <= 4096 or options.camera < 0:
        parser.error("카메라 번호는 0 이상, 해상도는 가로·세로 각각 1~4096으로 지정하세요.")

    stopped = threading.Event()
    frames = Frames()
    token = os.environ.get("TEACHING_TOKEN", "").encode("utf-8")
    if TOKEN_PATTERN.fullmatch(token) is None:
        parser.error("TEACHING_TOKEN 환경 변수에는 영문·숫자·밑줄·하이픈 16~64자를 지정하세요.")
    try:
        import serial
    except ImportError:
        parser.error("python3-serial을 설치하세요.")
    open_link = lambda: SerialLink(serial, options.serial)
    capture = threading.Thread(
        target=usb_capture, args=(frames, options.camera, options.width, options.height, stopped), daemon=True,
    )

    def stop(signum, frame):
        stopped.set()

    signal.signal(signal.SIGINT, stop)
    signal.signal(signal.SIGTERM, stop)
    try:
        with contextlib.ExitStack() as stack:
            control = stack.enter_context(ControlServer((options.host, options.control_port), token, open_link))
            camera = stack.enter_context(CameraServer((options.host, options.camera_port), token, frames))
            for server in (control, camera):
                worker = threading.Thread(target=server.serve_forever, args=(0.1,), daemon=True)
                worker.start()
                stack.callback(worker.join)
                stack.callback(server.shutdown)
            capture.start()
            print(f"LISTEN,{control.server_address[1]},{camera.server_address[1]}", flush=True)
            stopped.wait()
    except OSError as error:
        warn(f"중계 포트를 열 수 없습니다. 주소·포트·실행 권한을 확인하세요. ({error.strerror})")
        return 1
    finally:
        stopped.set()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
