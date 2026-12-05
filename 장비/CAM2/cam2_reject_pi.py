#!/usr/bin/env python3
"""CAM2 reject servo on BCM17 and NC e-stop monitor on BCM18 (Pi 5).

    python3 cam2_reject_pi.py                    # Pi terminal or SSH
    python3 cam2_reject_pi.py --listen PI_IP     # Pi Wi-Fi TCP server
    python cam2_reject_pi.py --probe PI_IP       # PC connection test, no motion

TCP 8772, ASCII lines ending in LF. Server sends CHALLENGE <hex nonce>.
Client sends AUTH <HMAC-SHA256 hex digest of the ASCII nonce, keyed by
the UTF-8 shared key>>. After READY use PING, ARM, CHECK, OK, NG, STOP.
Send CHECK every 200 ms while armed. A new connection requires a new ARM.

Use a separately powered servo with a common ground. The GPIO18 input
accepts a voltage-free contact to ground. Personnel protection requires
an independent hardware safety circuit.

The Pi 5 RP1 clocks GPIO17 in hardware. Raspberry Pi OS must provide
/dev/pio0 and the running user must have access to it.
"""

import argparse
from contextlib import ExitStack
import getpass
import hmac
import os
from pathlib import Path
import secrets
import select
import signal
import socket
import struct
import sys
import time


SERVO_PIN = 17
ESTOP_PIN = 18
HOME_ANGLE = 90
REJECT_ANGLE = 30
RETURN_SECONDS = 7.0
LINK_TIMEOUT = 0.750
RELEASE_DEBOUNCE = 0.020
POLL_SECONDS = 0.005
WIFI_PORT = 8772


class Controller:
    def __init__(self, set_angle, network_link, refill=None):
        self.set_angle = set_angle  # None stops the servo pulses.
        self.refill = refill
        self.network_link = network_link
        self.armed = False
        self.estop = True
        self.closed_since = None
        self.return_at = None
        self.last_contact = 0.0

    def disarm(self):
        self.armed = False
        self.return_at = None
        self.set_angle(None)

    def update(self, contact_open, now):
        if contact_open:
            self.closed_since = None
            if not self.estop:
                self.estop = True
                self.disarm()
                return "ESTOP"
        elif self.estop:
            if self.closed_since is None:
                self.closed_since = now
            elif now - self.closed_since >= RELEASE_DEBOUNCE:
                self.estop = False
                return "ESTOP_CLEAR"

        if self.armed and self.network_link and now - self.last_contact >= LINK_TIMEOUT:
            self.disarm()
            return "DISARMED"
        elif self.armed and self.return_at is not None and now >= self.return_at:
            self.set_angle(HOME_ANGLE)
            self.return_at = None
        if self.armed and self.refill is not None:
            self.refill()
        return None

    def command(self, cmd, now):
        if cmd == "PING":
            return "PONG CAM2-REJECT"
        if cmd == "STOP":
            self.disarm()
            return "STOPPED"
        if self.estop:
            return "ESTOP"
        if cmd == "ARM":
            self.disarm()
            self.armed = True
            self.last_contact = now
            return "ARMED"
        if cmd == "CHECK":
            if not self.armed:
                return "DISARMED"
            self.last_contact = now
            return "PONG ARMED"
        if cmd in ("OK", "NG"):
            if not self.armed or self.return_at is not None:
                self.disarm()
                return "LOCKED"
            self.last_contact = now
            if cmd == "NG":
                self.set_angle(REJECT_ANGLE)
                self.return_at = now + RETURN_SECONDS
            else:
                self.set_angle(HOME_ANGLE)
            return "ACK " + cmd
        return None


class Lines:
    """Discard malformed frames through the next newline."""
    def __init__(self):
        self.buf = bytearray()
        self.discard = False

    def feed(self, chunk):
        for ch in chunk:
            if ch == 10:
                if self.buf and not self.discard:
                    yield self.buf.rstrip(b"\r").decode("ascii")
                self.buf.clear()
                self.discard = False
            elif ch > 127 or len(self.buf) >= 16:
                self.discard = True
            elif not self.discard:
                self.buf.append(ch)


def open_rp1(gpio):
    # The Pi 5 header has appeared as both gpiochip4 and gpiochip0.
    for path in sorted(Path("/dev").glob("gpiochip[0-9]*")):
        index = path.name.removeprefix("gpiochip")
        if not index.isdecimal():
            continue
        try:
            handle = gpio.gpiochip_open(int(index))
        except gpio.error:
            continue
        try:
            label = gpio.gpio_get_chip_info(handle)[3]
        except BaseException:
            gpio.gpiochip_close(handle)
            raise
        if label in ("pinctrl-rp1", b"pinctrl-rp1"):
            return handle
        gpio.gpiochip_close(handle)
    raise RuntimeError("Pi 5 RP1 GPIO 칩을 열 수 없습니다. gpiodetect와 GPIO 접근 권한을 확인하세요.")


class PioServo:
    """Feed complete 20 ms frames to one RP1 state machine. Empty FIFO stalls LOW."""

    # Operation number and argument structure from Linux misc/rp1_pio_if.h.
    REQUESTS = {
        "ADD_PROGRAM": (11, "HH32H"), "SM_CLAIM": (20, "H"),
        "SM_INIT": (30, "HH4I"), "SM_CLEAR_FIFOS": (33, "H"),
        "SM_SET_PINS": (35, "HHII"), "SM_SET_PINDIRS": (36, "HHII"),
        "SM_SET_ENABLED": (37, "HBB"), "SM_PUT": (41, "HBBI"),
        "SM_FIFO_STATE": (44, "HBBHBB"), "GPIO_SET_FUNCTION": (51, "HH"),
    }
    PROGRAM = (
        0x80a0,  # pull block       ; wait for one complete frame, pin already LOW
        0x6030,  # out x, 16        ; HIGH duration counter
        0x6050,  # out y, 16        ; LOW duration counter
        0xe001,  # set pins, 1
        0x0044,  # jmp x--, 4
        0xe000,  # set pins, 0
        0x0086,  # jmp y--, 6       ; wrap back to pull
    )

    def __init__(self, fd):
        self.fd = fd
        self.word = None
        # Public Linux UAPI: include/uapi/misc/rp1_pio_if.h. Closing fd
        # releases only the state machine and program claimed by this process.
        self.sm = self._request("SM_CLAIM", 0)  # any free SM
        program = self.PROGRAM + (0,) * (32 - len(self.PROGRAM))
        self.origin = self._request("ADD_PROGRAM", len(self.PROGRAM), 0xffff, *program)
        if not (0 <= self.sm < 4 and 0 <= self.origin <= 32 - len(self.PROGRAM)):
            raise RuntimeError("RP1 PIO 자원을 할당할 수 없습니다.")
        self.mask = 1 << SERVO_PIN
        # RP1 clk_sys = 200 MHz. Divide by 200 for one instruction per µs.
        # SET drives just GPIO17. OUT shifts the low 16 bits into X first.
        self.config = (200 << 16, ((self.origin + len(self.PROGRAM) - 1) << 12)
                       | (self.origin << 7), 1 << 19, (1 << 26) | (SERVO_PIN << 5))

    def _request(self, name, *values):
        import fcntl  # Linux only; the Windows --probe mode never opens PIO.
        number, layout = self.REQUESTS[name]
        data = bytearray(struct.pack("<" + layout, *values))
        # ARM Linux _IOW('f', number, struct). Mutable buffers preserve both
        # ioctl's integer return (SM/program index) and the FIFO state output.
        request = (1 << 30) | (len(data) << 16) | (102 << 8) | number
        try:
            result = fcntl.ioctl(self.fd, request, data, True)
        except OSError as error:
            raise RuntimeError(f"RP1 PIO {name} 실패: {error}") from error
        if name == "SM_FIFO_STATE":
            if result < 6:
                raise RuntimeError("RP1 PIO FIFO 상태를 읽을 수 없습니다.")
            return struct.unpack_from("<H", data, 4)[0]
        return result

    @staticmethod
    def frame(angle):
        high_us = 544 + angle * (2400 - 544) // 180  # Uno Servo calibration
        # SET and the final JMP use 2 HIGH cycles. LOW includes 5 fixed cycles.
        return ((20_000 - high_us - 5) << 16) | (high_us - 2)

    def set_angle(self, angle):
        if angle is None:
            if self.word is not None:
                # Switch to the LOW output already reserved via lgpio, then
                # stop PIO. Never wait for queued frames on an emergency stop.
                try:
                    self._request("GPIO_SET_FUNCTION", SERVO_PIN, 5)  # SYS_RIO
                finally:
                    self._request("SM_SET_ENABLED", 1 << self.sm, 0, 0)
                self.word = None
            return
        word = self.frame(angle)
        if word == self.word:
            return
        starting = self.word is None
        self.word = word
        if starting:
            self._request("SM_INIT", self.sm, self.origin, *self.config)  # initially disabled
            self._request("SM_SET_PINS", self.sm, 0, 0, self.mask)
            self._request("SM_SET_PINDIRS", self.sm, 0, self.mask, self.mask)
        self._request("SM_CLEAR_FIFOS", self.sm)
        self.refill()
        if starting:
            self._request("GPIO_SET_FUNCTION", SERVO_PIN, 7)  # PIO
            self._request("SM_SET_ENABLED", 1 << self.sm, 1, 0)

    def refill(self):
        if self.word is None:
            return
        level = self._request("SM_FIFO_STATE", self.sm, 1, 0, 0, 0, 0)
        # One frame in flight plus at most two queued. A frozen control loop
        # cannot leave a free-running waveform behind.
        for _ in range(2 - level):
            self._request("SM_PUT", self.sm, 0, 0, self.word)


def configure_gpio(gpio, stack):
    chip = open_rp1(gpio)
    stack.callback(gpio.gpiochip_close, chip)
    gpio.gpio_claim_input(chip, ESTOP_PIN, gpio.SET_PULL_UP)
    gpio.gpio_claim_output(chip, SERVO_PIN, 0)

    try:
        fd = os.open("/dev/pio0", os.O_RDWR)
    except OSError as error:
        raise RuntimeError(f"Pi 5의 /dev/pio0를 열 수 없습니다. ls -l /dev/pio0 로 장치와 권한을 확인하세요. {error}") from error
    stack.callback(os.close, fd)
    servo = PioServo(fd)
    stack.callback(servo.set_angle, None)
    return servo, lambda: bool(gpio.gpio_read(chip, ESTOP_PIN))


def monitor(controller, read_estop, source, receive, send, manual):
    lines = Lines()

    def poll():
        event = controller.update(read_estop(), time.monotonic())
        if event:
            send(event)
        return event != "DISARMED"

    if manual:
        send("ARM = 운전 허용 / OK = 90도 / NG = 30도 후 7초 뒤 복귀")
        send("CHECK = 상태 / STOP = 출력 해제 / QUIT = 종료")
        if read_estop():
            send("ESTOP")

    while poll():
        ready, _, _ = select.select([source], [], [], POLL_SECONDS)
        if not ready:
            continue
        chunk = receive(64)
        if not chunk:  # Terminal EOF, SSH logout or Wi-Fi disconnect.
            return
        for cmd in lines.feed(chunk):
            if not poll():  # Discard buffered commands after a link timeout.
                return
            if manual:
                cmd = cmd.strip().upper()
                if cmd == "QUIT":
                    return
            reply = controller.command(cmd, time.monotonic())
            if reply:
                send(reply)
            elif manual:
                send("명령을 확인하세요. ARM / OK / NG / CHECK / STOP / QUIT")


def read_wire_line(sock, timeout=3.0):
    deadline = time.monotonic() + timeout
    line = bytearray()
    while len(line) < 100:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("응답 시간 초과")
        sock.settimeout(remaining)
        ch = sock.recv(1)
        if not ch:
            raise ConnectionError("연결 종료")
        if ch == b"\n":
            return bytes(line).rstrip(b"\r")
        line.extend(ch)
    raise ConnectionError("너무 긴 응답")


def serve_wifi(host, key, move, read_estop, refill=None):
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as server:
        server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        server.bind((host, WIFI_PORT))
        server.listen(1)
        print(f"CAM2 Wi-Fi 대기 {host}:{WIFI_PORT}", flush=True)
        while True:
            peer, address = server.accept()
            with peer:
                controller = Controller(move, network_link=True, refill=refill)
                try:
                    peer.settimeout(0.05)
                    nonce = secrets.token_hex(24).encode("ascii")
                    peer.sendall(b"CHALLENGE " + nonce + b"\n")
                    expected = b"AUTH " + hmac.digest(key, nonce, "sha256").hex().encode()
                    if not hmac.compare_digest(read_wire_line(peer), expected):
                        continue
                    # Qualify the NC contact before the PC's immediate PING/ARM.
                    start = time.monotonic()
                    while time.monotonic() - start < RELEASE_DEBOUNCE + POLL_SECONDS:
                        controller.update(read_estop(), time.monotonic())
                        time.sleep(POLL_SECONDS)
                    peer.settimeout(0.05)
                    peer.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    print(f"PC 연결 {address[0]}", flush=True)
                    def send(message):
                        peer.sendall(message.encode("ascii") + b"\n")

                    send("READY")
                    monitor(controller, read_estop, peer, peer.recv, send, manual=False)
                except (ConnectionError, TimeoutError, OSError):
                    pass  # Lost peer. Release output before accepting another PC.
                finally:
                    controller.disarm()


def probe_wifi(host, key):
    with socket.create_connection((host, WIFI_PORT), timeout=3.0) as peer:
        challenge = read_wire_line(peer)
        tag, _, nonce = challenge.partition(b" ")
        if tag != b"CHALLENGE" or len(nonce) != 48:
            raise ConnectionError("CAM2 인증 응답을 확인하세요.")
        digest = hmac.digest(key, nonce, "sha256").hex().encode()
        peer.sendall(b"AUTH " + digest + b"\n")
        if read_wire_line(peer) != b"READY":
            raise ConnectionError("공유 키를 확인하세요.")
        for cmd in (b"PING", b"CHECK"):
            peer.sendall(cmd + b"\n")
            while True:
                reply = read_wire_line(peer)
                if reply == b"ESTOP_CLEAR" or (cmd == b"PING" and reply == b"ESTOP"):
                    continue
                break
            if cmd == b"PING" and reply != b"PONG CAM2-REJECT":
                raise ConnectionError("CAM2 식별 응답 오류")
            if cmd == b"CHECK" and reply not in (b"DISARMED", b"ESTOP"):
                raise ConnectionError("CAM2 상태 응답 오류")
            print(reply.decode("ascii"))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--listen", metavar="PI_IP", help="파이 Wi-Fi IP에서 TCP 연결 대기")
    modes.add_argument("--probe", metavar="PI_IP", help="PC에서 연결과 비상정지 상태 확인")
    args = parser.parse_args()
    if args.listen or args.probe:
        key = os.environ.get("CAM2_REJECT_KEY") or getpass.getpass("CAM2 공유 키 (16자 이상): ")
        if len(key) < 16:
            parser.error("PC와 파이에 같은 16자 이상 공유 키를 입력하세요.")
        key = key.encode("utf-8")
        if args.probe:
            probe_wifi(args.probe, key)
            return
    elif not sys.stdin.isatty():
        parser.error("수동 운전은 대화형 터미널에서 실행하세요.")
    import lgpio

    def quit_signal(signum, frame):
        raise SystemExit(128 + signum)

    for sig in (signal.SIGTERM, signal.SIGHUP, signal.SIGTSTP):
        signal.signal(sig, quit_signal)

    with ExitStack() as stack:
        servo, read_estop = configure_gpio(lgpio, stack)
        if args.listen:
            serve_wifi(args.listen, key, servo.set_angle, read_estop, servo.refill)
            return
        # A stalled terminal must not leave the controller blocked in a print.
        fd = os.open(os.ttyname(sys.stdin.fileno()), os.O_RDWR | os.O_NONBLOCK)
        stack.callback(os.close, fd)

        def send(message):
            line = (message + "\n").encode("utf-8")
            if os.write(fd, line) != len(line):
                raise OSError("터미널 출력이 중단되었습니다.")

        controller = Controller(servo.set_angle, network_link=False, refill=servo.refill)
        monitor(controller, read_estop, fd, lambda size: os.read(fd, size), send, manual=True)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
    except Exception as error:
        sys.exit(f"실행 중단: {error}")
