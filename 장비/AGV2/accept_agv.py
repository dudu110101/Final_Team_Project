"""야붐 Raspbot의 빨간색 불량품 동선과 파란색 양품 동선."""

import argparse
import termios
import tty
from contextlib import ExitStack
from time import monotonic, sleep


ADDRESS = 0x16
PINS = (27, 22, 17, 4)  # 왼쪽 끝부터 오른쪽 끝까지
SERVO_PORT = 1
LIFT_DOWN = 90
LIFT_UP = 110
MAX_LIFT_ANGLE = 120
SERVO_WAIT_SECONDS = 0.6
START_LIFT_WAIT_SECONDS = 1.2
LIFT_REFRESH_SECONDS = 0.25

STRAIGHT_SPEED = 30
CORNER_DRIVE_SPEED = 45
SINGLE_SENSOR_SPEED = 45
RED_CURVE_CORRECTION_SPEED = 48
LINE_PIVOT_SPEED = 52
TURN_SPEED = 55
INNER_SPEED = 30
SEARCH_SPEED = 52
REVERSE_SPEED = STRAIGHT_SPEED

# 바닥에서 맞출 값. 2번 회전은 3번 갈림길에 닿기 전에 시작해야 한다.
START_REVERSE_SECONDS = 0.65
RED_START_REVERSE_SECONDS = 4.56  # 속도 30에서 약 55cm
TURN_180_SPEED = 60
RED_TURN_180_SPEED = 55
TURN_180_PAUSE_SECONDS = 0.35
TURN_180_SECONDS = 2.20
BLUE_TURN_180_SECONDS = 2.15
BLUE_TURN_SENSOR_START_SECONDS = 2.10
# 갈림길 중앙에 붙인 정지선을 센서로 읽은 뒤 차의 회전 중심을 맞춘다.
TURN_ALIGN_SECONDS = {4: 0.20, 8: 0.20, 9: 0.20, 12: 0.20, 13: 0.20, 14: 0.20}
TURN_90_MIN_SECONDS = 0.18
ARC_START_SECONDS = 0.36
ARC_SECONDS = 0.18  # 8·12번에서만 회전하며 조금 전진하는 시간

SCAN_SECONDS = 0.005
MARKER_SAMPLES = 3
BRANCH_SAMPLES = 6
CLEAR_SAMPLES = 5
PASS_STRAIGHT_SECONDS = 0.16
BRANCH_EDGE_HOLD_SECONDS = 0.20
FORWARD_TIMEOUT = 8.0
REVERSE_TIMEOUT = 3.0
TURN_TIMEOUT = 1.6
REJOIN_SWEEP_SECONDS = 0.33

ALL_BLACK = (0, 0, 0, 0)
ALL_WHITE = (1, 1, 1, 1)
LEFT_BRANCH = (0, 1, 1, 1)


def centered_on_line(values):
    outer_l, inner_l, inner_r, outer_r = values
    return outer_l == outer_r == 1 and (inner_l == 0 or inner_r == 0)


def wait_for_r(prompt="1번 | 대기 중. 팔레트가 차면 r을 누르세요."):
    with open("/dev/tty", "rb", buffering=0) as terminal:
        fd = terminal.fileno()
        previous = termios.tcgetattr(fd)
        try:
            tty.setcbreak(fd)
            termios.tcflush(fd, termios.TCIFLUSH)
            print(prompt, flush=True)
            while True:
                key = terminal.read(1)
                if not key:
                    raise RuntimeError("터미널 입력이 끊겼습니다.")
                if key.lower() == b"r":
                    return
        finally:
            termios.tcsetattr(fd, termios.TCSADRAIN, previous)


class Agv:
    red_reverse_seconds = RED_START_REVERSE_SECONDS
    red_turn_seconds = TURN_180_SECONDS
    departure_lift_angle = LIFT_UP
    unload_lift_angle = LIFT_DOWN
    home_lift_angle = LIFT_DOWN

    def __init__(self, bus, sensors):
        self.bus = bus
        self.sensors = sensors
        self.last_command = None
        self.last_turn = 1
        self.hold_lift = False
        self.next_lift_refresh = 0.0

    def read(self):
        self.refresh_raised_lift()
        return tuple(int(sensor.value) for sensor in self.sensors)

    def stop(self):
        self.bus.write_byte_data(ADDRESS, 0x02, 0)
        self.last_command = None
        self.refresh_raised_lift(force=True)

    def drive(self, left, right):
        command = (left, right)
        if command != self.last_command:
            self.bus.write_i2c_block_data(
                ADDRESS, 0x01, [int(left >= 0), abs(left), int(right >= 0), abs(right)]
            )
            self.last_command = command

    def set_lift(self, angle, *, wait_seconds=SERVO_WAIT_SECONDS):
        self.stop()
        self.move_lift(angle, wait_seconds=wait_seconds)

    def move_lift(self, angle, *, wait_seconds=SERVO_WAIT_SECONDS):
        if type(angle) is not int or not LIFT_DOWN <= angle <= MAX_LIFT_ANGLE:
            raise ValueError(f"지게 각도는 {LIFT_DOWN}~{MAX_LIFT_ANGLE}°의 정수여야 합니다.")
        self.bus.write_i2c_block_data(ADDRESS, 0x03, [SERVO_PORT, angle])
        sleep(wait_seconds)

    def refresh_raised_lift(self, *, force=False):
        if self.hold_lift and (force or monotonic() >= self.next_lift_refresh):
            self.move_lift(self.departure_lift_angle, wait_seconds=0)
            self.next_lift_refresh = monotonic() + LIFT_REFRESH_SECONDS

    def lift_for_departure(self):
        self.stop()
        lower, raised = self.home_lift_angle, self.departure_lift_angle
        for angle in (lower, (lower + raised) // 2, raised):
            print(f"1번 | S{SERVO_PORT} 지게 {angle}°", flush=True)
            self.move_lift(angle, wait_seconds=START_LIFT_WAIT_SECONDS)

    def timed_drive(self, left, right, seconds):
        if seconds > 0:
            self.drive(left, right)
            if self.hold_lift:
                deadline = monotonic() + seconds
                while (remaining := deadline - monotonic()) > 0:
                    self.refresh_raised_lift()
                    sleep(min(remaining, LIFT_REFRESH_SECONDS))
            else:
                sleep(seconds)
            self.stop()

    def follow_line(self, values, *, correction_speed=SINGLE_SENSOR_SPEED):
        left_outer, left_inner, right_inner, right_outer = values
        if left_inner == right_inner == 0:
            self.drive(STRAIGHT_SPEED, STRAIGHT_SPEED)
        elif left_inner != right_inner:
            direction = -1 if left_inner == 0 else 1
            inner_speed = min(STRAIGHT_SPEED, correction_speed - 10)
            self.steer(direction, correction_speed, inner_speed)
        else:
            direction = self.last_turn
            if left_outer != right_outer:
                direction = -1 if left_outer == 0 else 1
            self.steer(direction, LINE_PIVOT_SPEED, -LINE_PIVOT_SPEED)

    def steer(self, direction, outer_speed, inner_speed):
        self.last_turn = direction
        if direction < 0:
            self.drive(inner_speed, outer_speed)
        else:
            self.drive(outer_speed, inner_speed)

    def sweep_for_line(self, preferred, elapsed):
        phase = elapsed % (4 * REJOIN_SWEEP_SECONDS)
        direction = -preferred if REJOIN_SWEEP_SECONDS <= phase < 3 * REJOIN_SWEEP_SECONDS else preferred
        self.drive(direction * SEARCH_SPEED, -direction * SEARCH_SPEED)

    def go_to_marker(
        self, step, action, *, reverse=False, keep_moving=False, left_branch=False,
        unlimited=False, straight_at_edges=False, rearm_on_main=False, line_start_step=None
    ):
        target_value = LEFT_BRANCH if left_branch else ALL_BLACK
        target = "0111" if left_branch else "0000"
        required = BRANCH_SAMPLES if left_branch else MARKER_SAMPLES
        correction_speed = SINGLE_SENSOR_SPEED if line_start_step is None else RED_CURVE_CORRECTION_SPEED
        tracking_step = step if line_start_step is None else line_start_step
        if line_start_step is None:
            print(f"{step}번 | {action} 지점의 {target}을 찾는 중", flush=True)
        else:
            print(f"{tracking_step}번 | 회전 후 주행선을 잡는 중", flush=True)
        travel_seconds = REVERSE_TIMEOUT if reverse else FORWARD_TIMEOUT
        deadline = float("inf") if unlimited else monotonic() + travel_seconds
        armed = unlimited and not rearm_on_main
        clear_count = black_count = 0
        lost_since = None
        last_centered = float("-inf")
        main_since = None
        track_ready = line_start_step is None
        centered_since = None
        while lost_since is not None or monotonic() < deadline:
            values = self.read()
            now = monotonic()
            if not track_ready:
                on_track = values != ALL_BLACK and (
                    centered_on_line(values) or values[1:3] == (0, 0)
                )
                if not on_track:
                    centered_since = None
                elif centered_since is None:
                    centered_since = now
                elif now - centered_since >= PASS_STRAIGHT_SECONDS:
                    track_ready = True
                    print(f"{tracking_step}번 | 주행선 잡음 — 라인트레이싱 중", flush=True)
            if values == target_value:
                clear_count = 0
                black_count = black_count + 1 if armed and track_ready else 0
                if black_count >= required:
                    if not keep_moving:
                        self.stop()
                    print(f"{step}번 | {target} 감지 — {action}", flush=True)
                    return
            else:
                black_count = 0
                clear_count = 0 if left_branch and not centered_on_line(values) else clear_count + 1
                armed = armed or (not rearm_on_main and clear_count >= CLEAR_SAMPLES)

            if rearm_on_main and not armed:
                on_main = centered_on_line(values) or (
                    values != ALL_BLACK and values[1:3] == (0, 0)
                )
                if not on_main:
                    main_since = None
                elif main_since is None:
                    main_since = now
                elif now - main_since >= PASS_STRAIGHT_SECONDS:
                    armed = True
                    print(f"{step}번 | 본선 다시 잡음 — 하차장 감지 시작", flush=True)

            if reverse:
                self.drive(-REVERSE_SPEED, -REVERSE_SPEED)
            elif (
                straight_at_edges
                and lost_since is None
                and values[1:3] == (1, 1)
                and now - last_centered < BRANCH_EDGE_HOLD_SECONDS
            ):
                self.drive(STRAIGHT_SPEED, STRAIGHT_SPEED)
            elif values == ALL_WHITE:
                if lost_since is None:
                    lost_since = now
                    print(f"{tracking_step}번 | 선을 놓친 방향부터 제자리에서 다시 찾는 중", flush=True)
                self.sweep_for_line(self.last_turn, now - lost_since)
            else:
                if lost_since is not None:
                    deadline += now - lost_since
                    lost_since = None
                    print(f"{tracking_step}번 | 선 다시 인식", flush=True)
                if armed and left_branch and values == LEFT_BRANCH:
                    self.drive(STRAIGHT_SPEED, STRAIGHT_SPEED)
                else:
                    self.follow_line(values, correction_speed=correction_speed)
                if centered_on_line(values):
                    last_centered = now
            sleep(SCAN_SECONDS)

        raise RuntimeError(f"{step}번 {target}을 제한 시간 안에 찾지 못했습니다.")

    def cross_straight(self, step, *, left_branch=False, red_junction=False):
        self.go_to_marker(
            step, "갈림길 직진", keep_moving=True, left_branch=left_branch,
            unlimited=red_junction, straight_at_edges=red_junction,
        )
        self.drive(STRAIGHT_SPEED, STRAIGHT_SPEED)
        if red_junction:
            started = monotonic()
            while True:
                values = self.read()
                elapsed = monotonic() - started
                if elapsed >= PASS_STRAIGHT_SECONDS and values != ALL_BLACK:
                    print(f"{step}번 | 가로선 통과 — 본선 다시 잡는 중", flush=True)
                    return
                if elapsed >= 0.8:
                    reading = "".join(map(str, values))
                    raise RuntimeError(f"{step}번 가로선을 벗어나지 못했습니다. 마지막 센서값 {reading}")
                sleep(SCAN_SECONDS)

        deadline = monotonic() + 0.8
        clear_since = None
        while monotonic() < deadline:
            now = monotonic()
            values = self.read()
            clear = centered_on_line(values) if left_branch else values != ALL_BLACK
            if not clear:
                clear_since = None
            elif clear_since is None:
                clear_since = now
            elif now - clear_since >= PASS_STRAIGHT_SECONDS:
                return
            sleep(SCAN_SECONDS)
        raise RuntimeError(f"{step}번 갈림길을 직진해 빠져나오지 못했습니다.")

    def turn_to_line(self, step, direction, *, arc=False):
        pivot = (direction * TURN_SPEED, -direction * TURN_SPEED)
        started = monotonic()
        left_old_line = False
        centered_count = 0
        self.last_turn = direction

        while (elapsed := monotonic() - started) < TURN_TIMEOUT:
            if arc and ARC_START_SECONDS <= elapsed < ARC_START_SECONDS + ARC_SECONDS:
                self.steer(direction, CORNER_DRIVE_SPEED, INNER_SPEED)
            else:
                self.drive(*pivot)

            values = self.read()
            left_old_line = left_old_line or values[1:3] == (1, 1)
            if left_old_line and elapsed >= TURN_90_MIN_SECONDS and centered_on_line(values):
                centered_count += 1
                if centered_count >= MARKER_SAMPLES:
                    self.stop()
                    print(f"{step}번 | 회전 후 새 라인 인식", flush=True)
                    return
            else:
                centered_count = 0
            sleep(SCAN_SECONDS)

        self.find_line(step, preferred=direction)

    def turn_around(self, *, blue, follow=False):
        direction = 1 if blue else -1
        side = "오른쪽" if direction > 0 else "왼쪽"
        seconds = BLUE_TURN_180_SECONDS if blue else self.red_turn_seconds
        speed = TURN_180_SPEED if blue else RED_TURN_180_SPEED
        self.stop()
        sleep(TURN_180_PAUSE_SECONDS)
        print(f"2번 | {side} 180° 회전 ({seconds:.2f}초)", flush=True)
        self.last_turn = direction
        wheels = (direction * speed, -direction * speed)
        if not (follow and blue):
            self.timed_drive(*wheels, seconds)
            if follow:
                self.find_line(2, preferred=-direction)
            return

        self.drive(*wheels)
        deadline = monotonic() + seconds
        sleep(min(BLUE_TURN_SENSOR_START_SECONDS, seconds))
        values = self.read()
        while values in (ALL_WHITE, ALL_BLACK) and monotonic() < deadline:
            sleep(SCAN_SECONDS)
            values = self.read()
        self.stop()
        self.find_line(2, preferred=-direction, first_values=values)

    def find_line(self, step, *, preferred, first_values=None):
        print(f"{step}번 | 제자리에서 선을 찾는 중", flush=True)
        search_started = monotonic()
        next_drive_change = search_started
        next_log = search_started + 0.5
        centered_samples = 0
        values = self.read() if first_values is None else first_values
        while True:
            now = monotonic()
            if values.count(0) == 1:
                self.follow_line(values)
                reading = "".join(map(str, values))
                print(f"{step}번 | 센서 {reading}로 추적 시작 | 모터 명령 {self.last_command}", flush=True)
                return
            if centered_on_line(values):
                centered_samples += 1
                if centered_samples >= MARKER_SAMPLES:
                    if self.last_command is not None:
                        self.stop()
                    self.last_turn = preferred
                    print(f"{step}번 | 가운데 센서로 선 인식, 라인트레이싱 시작", flush=True)
                    return
            else:
                centered_samples = 0
                left_black = values[:2].count(0)
                right_black = values[2:].count(0)
                if left_black != right_black:
                    preferred = -1 if left_black > right_black else 1
                    search_started = now
                if now >= next_drive_change:
                    old_command = self.last_command
                    if left_black != right_black:
                        self.steer(preferred, SEARCH_SPEED, -SEARCH_SPEED)
                    else:
                        self.sweep_for_line(preferred, now - search_started)
                    if self.last_command != old_command:
                        next_drive_change = now + 0.10
            if now >= next_log:
                reading = "".join(map(str, values))
                print(f"{step}번 | 센서 {reading} | 모터 명령 {self.last_command}", flush=True)
                next_log = now + 0.5
            sleep(SCAN_SECONDS)
            values = self.read()

    def turn_at_marker(self, step, direction, *, reverse=False, left_branch=False):
        action = "우회전" if direction > 0 else "좌회전"
        self.go_to_marker(step, action, reverse=reverse, left_branch=left_branch)
        # 앞 센서가 가로선을 읽으면, 차 앞쪽으로 조금 움직여 회전 중심을 맞춘다.
        self.timed_drive(STRAIGHT_SPEED, STRAIGHT_SPEED, TURN_ALIGN_SECONDS[step])
        self.turn_to_line(step, direction, arc=reverse)

    def depart(self, *, blue, keep_lift_raised=False, follow_after_turn=True):
        print("1번 | 지게 올리고 설비에서 후진", flush=True)
        self.lift_for_departure()
        self.hold_lift = keep_lift_raised
        reverse_seconds = START_REVERSE_SECONDS if blue else self.red_reverse_seconds
        self.timed_drive(-REVERSE_SPEED, -REVERSE_SPEED, reverse_seconds)
        self.turn_around(blue=blue, follow=follow_after_turn)

    def run_red_until_stop(self):
        self.depart(blue=False, keep_lift_raised=True, follow_after_turn=False)
        self.last_turn = 1
        self.go_to_marker(6, "하차장 정지", unlimited=True, line_start_step=3)
        self.hold_lift = False
        self.set_lift(self.unload_lift_angle)
        print(f"도착 | 지게 {self.unload_lift_angle}°로 내림", flush=True)

    def run_cycle(self, *, blue=False):
        outward_turn = -1 if blue else 1
        inward_turn = -outward_turn
        product = "양품" if blue else "불량"

        self.depart(blue=blue)
        self.cross_straight(3, left_branch=blue)
        self.turn_at_marker(4, outward_turn, left_branch=blue)
        self.cross_straight(5)

        self.go_to_marker(6, f"{product} 팔레트 내려놓기")
        self.set_lift(LIFT_DOWN)
        print("7번 | 8번 갈림길까지 후진", flush=True)
        self.turn_at_marker(8, outward_turn, reverse=True)
        self.turn_at_marker(9, inward_turn)

        self.go_to_marker(10, "빈 팔레트 들어 올리기")
        self.set_lift(LIFT_UP)
        print("11번 | 12번 갈림길까지 후진", flush=True)
        self.turn_at_marker(12, outward_turn, reverse=True)
        self.turn_at_marker(13, outward_turn)
        self.turn_at_marker(14, inward_turn)
        self.go_to_marker(15, "설비에 빈 팔레트 내려놓기")
        self.set_lift(LIFT_DOWN)
        print("15번 | 복귀 완료", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    route = parser.add_mutually_exclusive_group()
    route.add_argument("--blue", action="store_true", help="파란색 양품 동선 선택 (기본값은 빨간색)")
    route.add_argument("--red-stop", action="store_true", help="빨간색 라인을 따라 첫 0000에서 정지")
    test_mode = parser.add_mutually_exclusive_group()
    test_mode.add_argument("--sensors", action="store_true", help="모터를 멈추고 센서값만 표시")
    test_mode.add_argument("--test-turn", action="store_true", help="r을 눌러 2번 180° 회전만 시험")
    test_mode.add_argument("--test-lift", action="store_true", help="r을 눌러 1번 지게 들어 올리기만 시험")
    args = parser.parse_args()

    from gpiozero import DigitalInputDevice
    from gpiozero.pins.lgpio import LGPIOFactory
    from smbus import SMBus

    try:
        with ExitStack() as stack:
            bus = SMBus(1)
            stack.callback(bus.close)
            agv = Agv(bus, [])
            agv.stop()
            factory = LGPIOFactory()
            stack.callback(factory.close)
            for pin in PINS:
                sensor = DigitalInputDevice(
                    pin, pull_up=None, active_state=True, pin_factory=factory
                )
                stack.callback(sensor.close)
                agv.sensors.append(sensor)
            stack.callback(agv.stop)

            if args.sensors:
                last = None
                while True:
                    values = agv.read()
                    if values != last:
                        print("".join(map(str, values)), flush=True)
                        last = values
                    sleep(0.02)

            selected_route = "파란색 양품" if args.blue else "빨간색 불량품"
            print(f"{selected_route} 동선 선택", flush=True)
            if args.test_lift:
                wait_for_r("1번 지게 테스트 | r을 누르면 지게만 들어 올립니다.")
                agv.lift_for_departure()
                return

            if args.test_turn:
                wait_for_r("2번 회전 테스트 | r을 누르면 한 번 회전합니다.")
                agv.turn_around(blue=args.blue)
                return

            if args.red_stop:
                wait_for_r("빨간색 정지 주행 | r로 출발, 첫 0000에서 정지합니다.")
                agv.run_red_until_stop()
                return

            while True:
                wait_for_r()
                agv.run_cycle(blue=args.blue)
    except KeyboardInterrupt:
        print("\n종료했습니다.", flush=True)
    except (RuntimeError, OSError) as error:
        parser.exit(1, f"AGV 중지: {error}\n")


if __name__ == "__main__":
    main()
