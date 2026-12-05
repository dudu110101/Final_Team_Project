#!/usr/bin/env python3
"""Two USB cameras per Pi, JPEG snapshots over HTTP. No motor controls."""
import argparse
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse
import cv2

parser = argparse.ArgumentParser()
parser.add_argument('--port', type=int, default=8080)
parser.add_argument('--devices', type=int, nargs=2, default=[0, 2], metavar=('CAM1', 'CAM2'))
parser.add_argument('--fps', type=float, default=8)
args = parser.parse_args()

class Camera:
    def __init__(self, device):
        self.device = device
        self.frame = None
        self.last = 0
        self.lock = threading.Lock()
        threading.Thread(target=self.run, daemon=True).start()

    def run(self):
        while True:
            cap = cv2.VideoCapture(self.device, cv2.CAP_V4L2)
            if not cap.isOpened():
                print(f'Camera /dev/video{self.device} unavailable; retrying', flush=True)
                cap.release(); time.sleep(2); continue
            cap.set(cv2.CAP_PROP_FRAME_WIDTH, 640)
            cap.set(cv2.CAP_PROP_FRAME_HEIGHT, 480)
            cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
            print(f'Camera /dev/video{self.device} opened', flush=True)
            while True:
                ok, image = cap.read()
                if not ok: break
                ok, encoded = cv2.imencode('.jpg', image, [cv2.IMWRITE_JPEG_QUALITY, 75])
                if ok:
                    with self.lock:
                        self.frame = encoded.tobytes()
                        self.last = time.monotonic()
                time.sleep(max(0.01, 1.0 / args.fps))
            cap.release(); time.sleep(1)

cameras = [Camera(i) for i in args.devices]

class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        path = urlparse(self.path).path
        if path == '/health':
            data = ('{"cameras":[' + ','.join('true' if c.frame and time.monotonic()-c.last < 3 else 'false' for c in cameras) + ']}').encode()
            self.send_response(200); self.send_header('Content-Type','application/json'); self.send_header('Content-Length',str(len(data))); self.end_headers(); self.wfile.write(data); return
        if path not in ('/cam1.jpg', '/cam2.jpg'):
            self.send_error(404); return
        cam = cameras[0 if path == '/cam1.jpg' else 1]
        with cam.lock:
            data = cam.frame if time.monotonic() - cam.last < 3 else None
        if data is None:
            self.send_error(503, 'Camera not ready'); return
        self.send_response(200)
        self.send_header('Content-Type', 'image/jpeg')
        self.send_header('Cache-Control', 'no-store')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

print(f'Listening on 0.0.0.0:{args.port}; devices {args.devices}', flush=True)
ThreadingHTTPServer(('0.0.0.0', args.port), Handler).serve_forever()
