"""Run with ARM_TOKEN set to a private ASCII token. Requires pyserial."""
import hmac
import os
import re
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

import serial

COMMAND = re.compile(rb"SENSOR|POSE|RUN|STOP|[1-6]|[+-]|SET(?: [0-9]{3,4}){6}")


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        self.connection.settimeout(2)
        if self.path != "/arm":
            self.send_error(404)
            return
        if not hmac.compare_digest(self.headers.get("X-Arm-Token", "").encode(), token):
            self.send_error(403)
            return
        size = self.headers.get("Content-Length", "")
        if not size.isascii() or not size.isdecimal() or len(size) > 2 or not 1 <= int(size) <= 40:
            self.send_error(400)
            return
        try:
            command = self.rfile.read(int(size))
            if not COMMAND.fullmatch(command):
                self.send_error(400)
                return
            board.reset_input_buffer()
            board.write(command + b"\n")
            reply = board.readline(100)
        except (OSError, serial.SerialException):
            self.send_error(502)
            return
        if command in (b"RUN", b"STOP"):
            valid_reply = reply.strip() == b"OK BELT " + command
        else:
            valid_reply = reply.startswith((b"POSE ", b"CH ", b"SENSOR "))
        if not reply.endswith(b"\n") or not valid_reply:
            self.send_error(502, "Unexpected Mega response")
            return
        self.send_response(200)
        self.send_header("Content-Length", str(len(reply)))
        self.end_headers()
        self.wfile.write(reply)


if __name__ == "__main__":
    secret = os.environ.get("ARM_TOKEN", "")
    if not re.fullmatch(r"[A-Za-z0-9]{16,128}", secret):
        raise SystemExit("Set ARM_TOKEN to 16–128 ASCII letters or digits.")
    token = secret.encode("ascii")
    port = os.environ.get("ARM_SERIAL", "/dev/serial/by-id/usb-1a86_USB_Serial-if00-port0")
    with serial.Serial(port, 115200, timeout=1, write_timeout=1, exclusive=True) as board:
        time.sleep(2)
        with HTTPServer(("192.168.1.10", 8765), Handler) as server:
            print("Ready on 192.168.1.10:8765", flush=True)
            server.serve_forever()
