"""3번에서 후진과 제자리 회전을 한 뒤 다음 정지선까지 주행한다."""

import argparse
import fcntl
import json
from contextlib import ExitStack
from dataclasses import asdict, dataclass
from pathlib import Path
from time import monotonic, sleep

from accept_agv import (
    Agv, LIFT_DOWN, LIFT_REFRESH_SECONDS, LIFT_UP, MAX_LIFT_ANGLE, PINS, RED_TURN_180_SPEED,
    RED_START_REVERSE_SECONDS, TURN_180_PAUSE_SECONDS, TURN_180_SECONDS, wait_for_r,
)


REVERSE_SPEED = 30
REVERSE_SECONDS = 1.24
TURN_SECONDS = 3.50
THREE_REVERSE_SECONDS = 4.56
THREE_TURN_SECONDS = 2.10
THREE_WAIT_SECONDS = 2.0
PICKUP_LIFT_WAIT_SECONDS = 1.0
THREE_LIFT_ANGLE = 120


@dataclass(frozen=True)
class ForkAngles:
    departure: int = LIFT_UP
    unload: int = LIFT_DOWN
    pickup: int = THREE_LIFT_ANGLE
    home: int = LIFT_DOWN

    @classmethod
    def from_payload(cls, values):
        if not isinstance(values, dict) or values.keys() != cls.__dataclass_fields__.keys():
            raise ValueError("지게 각도 네 개를 입력하세요.")
        if not all(type(value) is int and LIFT_DOWN <= value <= MAX_LIFT_ANGLE for value in values.values()):
            raise ValueError(f"지게 각도는 {LIFT_DOWN}~{MAX_LIFT_ANGLE}°의 정수로 입력하세요.")
        result = cls(**values)
        if min(result.departure, result.pickup) <= max(result.unload, result.home):
            raise ValueError("출발·픽업 각도는 두 하차 각도보다 높아야 합니다.")
        return result


@dataclass(frozen=True)
class RouteTimings:
    start_reverse: float = RED_START_REVERSE_SECONDS
    start_turn: float = TURN_180_SECONDS
    unload_reverse: float = REVERSE_SECONDS
    unload_turn: float = TURN_SECONDS
    pickup_reverse: float = THREE_REVERSE_SECONDS
    pickup_turn: float = THREE_TURN_SECONDS
    fork_angles: ForkAngles = ForkAngles()

    @classmethod
    def from_payload(cls, values, *, previous_angles=ForkAngles()):
        if not isinstance(values, dict):
            raise ValueError("후진·회전 시간 여섯 개를 입력하세요.")
        times = {key: value for key, value in values.items() if key != "fork_angles"}
        if times.keys() != cls.__dataclass_fields__.keys() - {"fork_angles"}:
            raise ValueError("후진·회전 시간 여섯 개를 입력하세요.")
        if not all(type(value) in (float, int) and 0.1 <= value <= 10 for value in times.values()):
            raise ValueError("각 시간은 0.10~10.00초의 숫자로 입력하세요.")
        angles = ForkAngles.from_payload(values["fork_angles"]) if "fork_angles" in values else previous_angles
        return cls(**times, fork_angles=angles)

    def to_payload(self):
        return asdict(self)


def report(kind, position=None, angle=None):
    print("AGV_EVENT " + json.dumps({"kind": kind, "position": position, "angle": angle}), flush=True)


class TestAgv(Agv):
    return_lift_angle = None
    report_to_bridge = False

    def report(self, kind, position=None, angle=None):
        if self.report_to_bridge:
            report(kind, position, angle)

    def lift_for_departure(self):
        super().lift_for_departure()
        self.report("lift_commanded", "equipment", self.departure_lift_angle)
        self.report("moving", "outbound")

    def refresh_raised_lift(self, *, force=False):
        if self.return_lift_angle is None:
            super().refresh_raised_lift(force=force)
        elif self.hold_lift and (force or monotonic() >= self.next_lift_refresh):
            self.move_lift(self.return_lift_angle, wait_seconds=0)
            self.next_lift_refresh = monotonic() + LIFT_REFRESH_SECONDS

    def go_to_marker(self, step, action, *, line_start_step=None, **options):
        if line_start_step is not None:
            self.align_after_turn(line_start_step)
        super().go_to_marker(step, action, line_start_step=line_start_step, **options)
        if line_start_step == 3:
            self.report("marker_stop", "unload")
        elif line_start_step == 4:
            self.report("marker_stop", "home")

    def align_after_turn(self, step):
        from time import monotonic

        from accept_agv import (
            ALL_BLACK, ALL_WHITE, MARKER_SAMPLES, RED_CURVE_CORRECTION_SPEED,
            SCAN_SECONDS, centered_on_line,
        )

        print(f"{step}번 | 회전 후 가운데 센서로 선 맞추기", flush=True)
        centered_count = 0
        last_seen_at = monotonic()
        refresh_at = 0.0
        previous_command = None
        while True:
            values = self.read()
            now = monotonic()
            centered = values != ALL_BLACK and (
                centered_on_line(values) or values[1:3] == (0, 0)
            )
            centered_count = centered_count + 1 if centered else 0

            if now >= refresh_at:
                self.last_command = None
                refresh_at = now + 0.10

            if values == ALL_WHITE:
                self.sweep_for_line(self.last_turn, now - last_seen_at)
            else:
                last_seen_at = now
                if values[1:3] == (1, 1):
                    direction = self.last_turn
                    if values[0] != values[3]:
                        direction = -1 if values[0] == 0 else 1
                    self.steer(direction, RED_TURN_180_SPEED, -RED_TURN_180_SPEED)
                else:
                    self.follow_line(values, correction_speed=RED_CURVE_CORRECTION_SPEED)

            if self.last_command != previous_command:
                bits = "".join(map(str, values))
                print(f"{step}번 | 센서 {bits} | 바퀴 명령 {self.last_command}", flush=True)
                previous_command = self.last_command
            if centered_count >= MARKER_SAMPLES:
                print(f"{step}번 | 가운데 센서로 선 잡음", flush=True)
                return
            sleep(SCAN_SECONDS)

    def follow_via_two(self):
        from time import monotonic

        from accept_agv import (
            ALL_BLACK, ALL_WHITE, MARKER_SAMPLES, PASS_STRAIGHT_SECONDS,
            RED_CURVE_CORRECTION_SPEED, SCAN_SECONDS, STRAIGHT_SPEED, centered_on_line,
        )

        self.last_turn = 1
        self.align_after_turn(2)
        centered_since = lost_since = None
        fork_pending = False
        marker_count = 0
        while True:
            values = self.read()
            now = monotonic()
            # 왼쪽 끝과 오른쪽 센서가 같이 잡히는 갈림길에서 왼쪽 곡선을 따른다.
            left_fork = values != ALL_BLACK and values[0] == 0 and 0 in values[2:]
            if left_fork:
                if not fork_pending:
                    bits = "".join(map(str, values))
                    print(f"왼쪽 가지선 우선 | 센서 {bits}", flush=True)
                fork_pending = True
                centered_since = None
            elif centered_on_line(values):
                if centered_since is None:
                    centered_since = now
                elif now - centered_since >= PASS_STRAIGHT_SECONDS:
                    fork_pending = False
            else:
                centered_since = None

            marker_count = marker_count + 1 if values == ALL_BLACK else 0
            if marker_count >= MARKER_SAMPLES:
                self.stop()
                self.report("marker_stop", "pickup")
                print("회전 후 | 0000 감지 — 정지", flush=True)
                return

            if values == ALL_WHITE:
                if lost_since is None:
                    lost_since = now
                self.sweep_for_line(self.last_turn, now - lost_since)
            else:
                lost_since = None
                if left_fork or (fork_pending and values == ALL_BLACK):
                    self.steer(-1, RED_CURVE_CORRECTION_SPEED, STRAIGHT_SPEED - 10)
                else:
                    self.follow_line(values, correction_speed=RED_CURVE_CORRECTION_SPEED)
            sleep(SCAN_SECONDS)


def continue_after_three(agv, timings):
    print(f"3번 | {THREE_WAIT_SECONDS:g}초 대기", flush=True)
    sleep(THREE_WAIT_SECONDS)
    angles = timings.fork_angles
    print(f"3번 | 지게 {angles.pickup}°로 올림", flush=True)
    agv.set_lift(angles.pickup)
    agv.report("lift_commanded", "pickup", angles.pickup)
    print(f"3번 | 지게 올린 뒤 {PICKUP_LIFT_WAIT_SECONDS:g}초 대기", flush=True)
    sleep(PICKUP_LIFT_WAIT_SECONDS)
    agv.return_lift_angle = angles.pickup
    agv.hold_lift = True
    try:
        agv.report("moving", "return")
        print(f"3번 | 후진 ({timings.pickup_reverse:.2f}초)", flush=True)
        deadline = monotonic() + timings.pickup_reverse
        try:
            while (remaining := deadline - monotonic()) > 0:
                agv.refresh_raised_lift()
                agv.last_command = None
                agv.drive(-REVERSE_SPEED, -REVERSE_SPEED)
                sleep(min(0.20, remaining))
        finally:
            agv.stop()
        print("3번 | 후진 명령 종료", flush=True)
        sleep(TURN_180_PAUSE_SECONDS)
        print(f"3번 | 왼쪽 제자리 회전 ({timings.pickup_turn:.2f}초)", flush=True)
        agv.timed_drive(-RED_TURN_180_SPEED, RED_TURN_180_SPEED, timings.pickup_turn)
        agv.last_turn = 1
        agv.go_to_marker(4, "다음 정지선에서 정지", unlimited=True, line_start_step=4)
    finally:
        agv.hold_lift = False
        agv.return_lift_angle = None
    agv.set_lift(angles.home)
    agv.report("lift_commanded", "home", angles.home)
    print(f"마지막 정지선 | 지게 {angles.home}°로 내림", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--from-start", action="store_true", help="설비에서 출발해 3번 이후까지 실행")
    mode.add_argument("--from-one", action="store_true", help="1번에서 출발해 2번을 거쳐 3번에서 정지")
    mode.add_argument("--after-turn", action="store_true", help="회전이 끝난 자리에서 2번과 3번만 시험")
    mode.add_argument("--from-three", action="store_true", help="3번에서 후진과 회전 후 다음 정지선까지 실행")
    parser.add_argument("--remote-start", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--timings", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.remote_start and not args.from_start:
        parser.error("--remote-start와 --from-start를 함께 지정하세요.")
    try:
        timings = RouteTimings() if args.timings is None else RouteTimings.from_payload(json.loads(args.timings))
    except ValueError as error:
        parser.error(str(error))
    follow_route = args.from_start or args.from_one or args.after_turn

    from smbus import SMBus

    initial_stop_done = False
    try:
        with ExitStack() as stack:
            lock = stack.enter_context((Path.home() / ".visioncell-agv2-drive.lock").open("a"))
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                parser.exit(3, "AGV를 사용 중인 프로세스가 있습니다.\n")
            bus = SMBus(1)
            stack.callback(bus.close)
            agv = TestAgv(bus, [])
            agv.report_to_bridge = args.remote_start
            agv.red_reverse_seconds = timings.start_reverse
            agv.red_turn_seconds = timings.start_turn
            agv.departure_lift_angle = timings.fork_angles.departure
            agv.unload_lift_angle = timings.fork_angles.unload
            agv.home_lift_angle = timings.fork_angles.home
            agv.stop()
            initial_stop_done = True
            if follow_route or args.from_three:
                from gpiozero import DigitalInputDevice
                from gpiozero.pins.lgpio import LGPIOFactory

                factory = LGPIOFactory()
                stack.callback(factory.close)
                for pin in PINS:
                    sensor = DigitalInputDevice(
                        pin, pull_up=None, active_state=True, pin_factory=factory,
                    )
                    stack.callback(sensor.close)
                    agv.sensors.append(sensor)

            stack.callback(agv.stop)
            if not args.remote_start:
                wait_for_r("r을 누르면 테스트를 시작합니다.")
            if args.from_start:
                agv.run_red_until_stop()
                agv.report("lift_commanded", "unload", timings.fork_angles.unload)

            if follow_route:
                agv.report("moving", "to_pickup")
            if not (args.after_turn or args.from_three):
                print(f"후진 ({timings.unload_reverse:.2f}초)", flush=True)
                agv.timed_drive(-REVERSE_SPEED, -REVERSE_SPEED, timings.unload_reverse)
                sleep(TURN_180_PAUSE_SECONDS)
                print(f"왼쪽 제자리 회전 ({timings.unload_turn:.2f}초)", flush=True)
                agv.timed_drive(-RED_TURN_180_SPEED, RED_TURN_180_SPEED, timings.unload_turn)
            if follow_route:
                agv.follow_via_two()
            if args.from_start or args.from_three:
                continue_after_three(agv, timings)
    except KeyboardInterrupt:
        if args.remote_start:
            if not initial_stop_done:
                raise
            report("stopped")
        print("\n사용자 중지", flush=True)
    else:
        if args.remote_start:
            report("completed", "home")
        print("테스트 완료 | 정지", flush=True)


if __name__ == "__main__":
    main()
