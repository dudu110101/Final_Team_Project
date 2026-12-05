"""Host-only regression checks of the shipped Pi 5 waveform and controller."""
from pathlib import Path
import runpy
import struct
import sys
import types
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "장비" / "CAM2" / "cam2_reject_pi.py"
module = runpy.run_path(str(SCRIPT))
PioServo = module["PioServo"]


def pulse_edges(words):
    """Execute the instruction subset in PROGRAM, one RP1 microsecond per cycle."""
    words = iter(words)
    pc = clock = x = y = osr = 0
    edges = []
    while clock < 100_000:
        op = PioServo.PROGRAM[pc]
        pc = (pc + 1) % len(PioServo.PROGRAM)
        if op == 0x80a0:
            osr = next(words, None)
            if osr is None:
                return edges  # blocked at PULL
        elif op == 0x6030:
            x, osr = osr & 65535, osr >> 16
        elif op == 0x6050:
            y, osr = osr & 65535, osr >> 16
        elif op in (0xe000, 0xe001):
            edges.append((clock, op & 1))
        elif op >> 5 == 2:
            if x:
                pc = op & 31
            x = (x - 1) & 0xffffffff
        elif op >> 5 == 4:
            if y:
                pc = op & 31
            y = (y - 1) & 0xffffffff
        else:
            raise AssertionError(f"Unexpected instruction {op:#06x}")
        clock += 1
    raise AssertionError("PIO did not stall after its queued frames")


class ServoChecks(unittest.TestCase):
    def setUp(self):
        self.ops = []
        self.fifo = []
        self.mux = 5
        self.enabled = False
        self.enterContext(patch.dict(sys.modules, fcntl=types.SimpleNamespace(ioctl=self.ioctl)))
        self.servo = PioServo(123)
        self.control = module["Controller"](self.servo.set_angle, True, self.servo.refill)
        self.control.update(False, 0)
        self.control.update(False, .025)
        self.assertEqual(self.control.command("ARM", .03), "ARMED")

    def ioctl(self, fd, request, data, mutate):
        self.assertEqual((fd, mutate), (123, True))
        self.assertEqual(request >> 8 & 255, 102)
        self.assertEqual(request >> 16 & 16383, len(data))
        number = request & 255
        self.ops.append(number)
        if number == 20:
            return 2  # third SM, exercising a nonzero allocation
        if number == 11:
            return 13  # relocated instructions
        if number == 30:
            self.assertEqual(struct.unpack("<HH4I", data),
                             (2, 13, 200 << 16, 19 << 12 | 13 << 7, 1 << 19, 1 << 26 | 17 << 5))
        elif number == 33:
            self.fifo.clear()
        elif number in (35, 36):
            self.assertEqual(struct.unpack("<HHII", data), (2, 0, (1 << 17) if number == 36 else 0, 1 << 17))
        elif number == 37:
            mask, self.enabled, _ = struct.unpack("<HBB", data)
            self.assertEqual(mask, 4)
        elif number == 41:
            sm, blocking, _, word = struct.unpack("<HBBI", data)
            self.assertEqual((sm, blocking), (2, 0))
            self.fifo.append(word)
            self.assertLessEqual(len(self.fifo), 2)
        elif number == 44:
            self.assertEqual(struct.unpack_from("<HB", data), (2, 1))
            struct.pack_into("<H", data, 4, len(self.fifo))
            return len(data)
        elif number == 51:
            pin, self.mux = struct.unpack("<HH", data)
            self.assertEqual(pin, 17)
        else:
            self.fail(f"Unexpected ioctl {number}")
        return 0

    def test_edges_and_starvation(self):
        edges = pulse_edges([PioServo.frame(30), PioServo.frame(90), PioServo.frame(90)])
        self.assertEqual(edges, [(3, 1), (856, 0), (20003, 1), (21475, 0), (40003, 1), (41475, 0)])

    def test_heartbeat_and_return(self):
        self.assertFalse(self.enabled)
        self.assertEqual(self.control.command("NG", 1), "ACK NG")
        self.assertEqual((self.mux, self.enabled), (7, True))
        for frame in range(1, 351):
            self.assertEqual(self.fifo.pop(0), PioServo.frame(30))
            now = 1 + frame / 50
            self.control.update(False, now)
            if frame % 10 == 0:
                self.assertEqual(self.control.command("CHECK", now), "PONG ARMED")
        self.assertEqual(self.fifo, [PioServo.frame(90)] * 2)
        before = len(self.ops)
        self.assertEqual(self.control.command("OK", 8.01), "ACK OK")
        self.assertEqual(len(self.ops), before)  # repeated OK must not restart the waveform

    def test_estop_and_local_release(self):
        self.control.command("NG", 1)
        self.assertEqual(self.control.update(True, 1.05), "ESTOP")
        self.assertEqual((self.mux, self.enabled), (5, False))
        self.assertEqual(self.control.command("ARM", 1.06), "ESTOP")
        self.control.update(False, 1.07)
        self.assertEqual(self.control.update(False, 1.10), "ESTOP_CLEAR")
        self.assertEqual(self.control.command("CHECK", 1.11), "DISARMED")
        self.control.update(False, 9)
        self.assertIsNone(self.servo.word)

    def test_timeout_and_stop(self):
        self.control.command("NG", 1)
        self.assertEqual(self.control.update(False, 1.75), "DISARMED")
        self.assertEqual((self.mux, self.enabled), (5, False))
        self.control.command("ARM", 2)
        self.control.command("OK", 2.1)
        self.assertEqual(self.fifo, [PioServo.frame(90)] * 2)
        self.assertEqual(self.control.command("STOP", 2.2), "STOPPED")
        self.assertEqual((self.mux, self.enabled), (5, False))


if __name__ == "__main__":
    unittest.main()
