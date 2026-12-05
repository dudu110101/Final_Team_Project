"""Loopback-only fixture for CAM1 pause, restart, and emergency-stop regression checks."""
import contextlib
import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import threading
import time

spec = importlib.util.spec_from_file_location("cam1_relay", Path(sys.argv[1]))
relay = importlib.util.module_from_spec(spec)
spec.loader.exec_module(relay)


class SimulatorLink:
    def __init__(self, executable):
        self.process = subprocess.Popen(
            [str(executable)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, bufsize=0,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )
        try:
            self.rx = self.process.stdout.fileno()
            self.tx = self.process.stdin.fileno()
            os.set_blocking(self.rx, False)
            os.set_blocking(self.tx, False)
        except OSError:
            self.close()
            raise

    def read(self):
        try:
            data = os.read(self.rx, relay.READ_SIZE)
        except BlockingIOError:
            return b""
        if not data:
            raise relay.LinkError("simulator disconnected")
        return data

    def write(self, data):
        # One nonblocking write, with no retry on partial writes or pipe congestion.
        if os.write(self.tx, data) != len(data):
            raise relay.LinkError("simulator transmit stalled")

    def close(self):
        self.process.stdin.close()
        try:
            self.process.wait(timeout=0.25)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        finally:
            self.process.stdout.close()


def demo_capture(frames, jpeg, stopped):
    frames.start_stream()
    while not stopped.is_set():
        frames.publish(jpeg, time.monotonic())
        stopped.wait(relay.FRAME_PERIOD)


def main():
    firmware = Path(sys.argv[2]).resolve(strict=True)
    jpeg = Path(sys.argv[3]).read_bytes()
    token = os.environ["CAM1_CHECK_TOKEN"].encode("ascii")
    stopped = threading.Event()
    frames = relay.Frames()
    with contextlib.ExitStack() as stack:
        control = stack.enter_context(relay.ControlServer(("127.0.0.1", 0), token, lambda: SimulatorLink(firmware)))
        camera = stack.enter_context(relay.CameraServer(("127.0.0.1", 0), token, frames))
        for server in (control, camera):
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            stack.callback(server.shutdown)
        threading.Thread(target=demo_capture, args=(frames, jpeg, stopped), daemon=True).start()
        print(f"LISTEN,{control.server_address[1]},{camera.server_address[1]}", flush=True)
        stopped.wait()


if __name__ == "__main__":
    main()
