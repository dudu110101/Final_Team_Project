#include <Servo.h>

Servo forkServo;
const byte SERVO_PIN = 2;

const int FORK_BASE_ANGLE = 70;
const int FORK_UP_ANGLE = 105;
const int FORK_DOWN_ANGLE = 20;

const unsigned long BEFORE_SERVO_MS = 1000;

// ===== L298N =====
const byte ENA = 3;   // 오른쪽 바퀴
const byte ENB = 11;  // 왼쪽 바퀴

const byte IN1 = 4;
const byte IN2 = 5;
const byte IN3 = 13;
const byte IN4 = 12;

// ===== 센서: 왼쪽부터 =====
const byte SENSOR_LO = 6;
const byte SENSOR_LI = 8;
const byte SENSOR_RI = 9;
const byte SENSOR_RO = 10;

// 검정 = 1
const int REVERSE_PWM = 70;
const int TURN_PWM = 80;

// ===== 처음 출발 =====
const unsigned long REVERSE_MS = 2750;
const unsigned long TURN_MS = 1100;

// ===== 첫 번째 1111 이후 =====
const unsigned long MARKER_WAIT_MS = 2000;
const unsigned long MARKER_REVERSE_MS = 1450;
const unsigned long MARKER_LEFT_MS = 800;

// ===== 두 번째 1111 이후 =====
const unsigned long SECOND_WAIT_MS = 2000;
const unsigned long SECOND_REVERSE_MS = 900;
const unsigned long SECOND_LEFT_MS = 1400;

// ===== 세 번째 1111 이후 =====
const unsigned long THIRD_RIGHT_MS = 500;

// ===== 라인트레이싱 속도 =====
const int DRIVE_PWM = 65;    // 직진 속도 낮춤
const int INNER_PWM = 0;     // 보정 시 안쪽 출력 끄기
const int CORRECT_PWM = 70;  // 보정 시 바깥쪽 출력
const int SEARCH_PWM = 70;

const unsigned long LOST_TIMEOUT_MS = 3000;

bool stopped = false;
bool lineLost = false;
unsigned long lineLostAt = 0;

bool markerArmed = true;
byte markerCount = 0;

// -1: 왼쪽, 1: 오른쪽
int lastDirection = 1;

void stopMotors() {
  analogWrite(ENA, 0);
  analogWrite(ENB, 0);
}

// 바퀴 정지 → 1초 대기 → 서보 이동
void moveForkAfterStop(int angle) {
  stopMotors();
  delay(BEFORE_SERVO_MS);
  forkServo.write(angle);
}

void reverseDrive() {
  digitalWrite(IN1, HIGH);
  digitalWrite(IN2, LOW);
  digitalWrite(IN3, LOW);
  digitalWrite(IN4, HIGH);

  analogWrite(ENA, REVERSE_PWM);
  analogWrite(ENB, REVERSE_PWM);
}

void turnRight() {
  // 오른쪽 후진, 왼쪽 전진
  digitalWrite(IN1, HIGH);
  digitalWrite(IN2, LOW);
  digitalWrite(IN3, HIGH);
  digitalWrite(IN4, LOW);

  analogWrite(ENA, TURN_PWM);
  analogWrite(ENB, TURN_PWM);
}

void turnLeft() {
  // 오른쪽 전진, 왼쪽 후진
  digitalWrite(IN1, LOW);
  digitalWrite(IN2, HIGH);
  digitalWrite(IN3, LOW);
  digitalWrite(IN4, HIGH);

  analogWrite(ENA, TURN_PWM);
  analogWrite(ENB, TURN_PWM);
}

void driveForward(int rightPWM, int leftPWM) {
  digitalWrite(IN1, LOW);
  digitalWrite(IN2, HIGH);
  digitalWrite(IN3, HIGH);
  digitalWrite(IN4, LOW);

  analogWrite(ENA, rightPWM);
  analogWrite(ENB, leftPWM);
}

void correctLeft() {
  lastDirection = -1;
  driveForward(CORRECT_PWM, INNER_PWM);
}

void correctRight() {
  lastDirection = 1;
  driveForward(INNER_PWM, CORRECT_PWM);
}

void prepareNextLine(int direction) {
  markerArmed = false;
  lineLost = false;
  lastDirection = direction;
}

// ===== 첫 번째 1111 =====
void firstMarkerAction() {
  moveForkAfterStop(FORK_DOWN_ANGLE);
  delay(MARKER_WAIT_MS);

  reverseDrive();
  delay(MARKER_REVERSE_MS);

  stopMotors();
  delay(300);

  turnLeft();
  delay(MARKER_LEFT_MS);

  stopMotors();
  delay(300);

  prepareNextLine(-1);
}

// ===== 두 번째 1111 =====
void secondMarkerAction() {
  moveForkAfterStop(FORK_UP_ANGLE);
  delay(SECOND_WAIT_MS);

  reverseDrive();
  delay(SECOND_REVERSE_MS);

  stopMotors();
  delay(300);

  turnLeft();
  delay(SECOND_LEFT_MS);

  stopMotors();
  delay(300);

  prepareNextLine(-1);
}

// ===== 세 번째 1111 =====
void thirdMarkerAction() {
  stopMotors();
  delay(300);

  turnRight();
  delay(THIRD_RIGHT_MS);

  stopMotors();
  delay(300);

  prepareNextLine(1);
}

// ===== 네 번째 1111 =====
void finalMarkerAction() {
  moveForkAfterStop(FORK_BASE_ANGLE);
  stopped = true;
}

void setup() {
  pinMode(ENA, OUTPUT);
  pinMode(ENB, OUTPUT);

  pinMode(IN1, OUTPUT);
  pinMode(IN2, OUTPUT);
  pinMode(IN3, OUTPUT);
  pinMode(IN4, OUTPUT);

  pinMode(SENSOR_LO, INPUT);
  pinMode(SENSOR_LI, INPUT);
  pinMode(SENSOR_RI, INPUT);
  pinMode(SENSOR_RO, INPUT);

  stopMotors();

  // 서보 초기 위치 70도
  forkServo.write(FORK_BASE_ANGLE);
  forkServo.attach(SERVO_PIN);

  // 1초 대기 후 110도로 올리기
  moveForkAfterStop(FORK_UP_ANGLE);
  delay(2000);

  // 처음 후진
  reverseDrive();
  delay(REVERSE_MS);

  stopMotors();
  delay(500);

  // 처음 오른쪽 회전
  turnRight();
  delay(TURN_MS);

  stopMotors();
  delay(300);
}

void loop() {
  if (stopped) {
    stopMotors();
    return;
  }

  int lo = digitalRead(SENSOR_LO);
  int li = digitalRead(SENSOR_LI);
  int ri = digitalRead(SENSOR_RI);
  int ro = digitalRead(SENSOR_RO);

  bool allBlack = lo && li && ri && ro;

  // ===== 1111 감지 =====
  if (allBlack) {
    if (markerArmed) {
      stopMotors();
      markerArmed = false;
      markerCount++;

      if (markerCount == 1) {
        firstMarkerAction();
      } else if (markerCount == 2) {
        secondMarkerAction();
      } else if (markerCount == 3) {
        thirdMarkerAction();
      } else {
        finalMarkerAction();
      }

      return;
    }

    // 같은 정지선에서 벗어나기
    driveForward(DRIVE_PWM, DRIVE_PWM);
    delay(5);
    return;
  }

  markerArmed = true;

  // ===== 0000이면 라인 탐색 =====
  if (lo == 0 && li == 0 && ri == 0 && ro == 0) {
    if (!lineLost) {
      lineLost = true;
      lineLostAt = millis();
    }

    unsigned long elapsed = millis() - lineLostAt;

    if (elapsed >= LOST_TIMEOUT_MS) {
      stopMotors();
      stopped = true;
      return;
    }

    int direction = lastDirection;

    if (elapsed >= 500 && elapsed < 1500) {
      direction = -lastDirection;
    }

    if (direction == -1) {
      driveForward(SEARCH_PWM, 0);
    } else {
      driveForward(0, SEARCH_PWM);
    }

    delay(5);
    return;
  }

  lineLost = false;

  // ===== 가운데 센서 우선 =====
  if (li == 1 && ri == 1) {
    driveForward(DRIVE_PWM, DRIVE_PWM);
  } else if (li == 1) {
    correctLeft();
  } else if (ri == 1) {
    correctRight();
  }

  // ===== 바깥 센서 보정 =====
  else if (lo == 1 && ro == 0) {
    correctLeft();
  } else if (ro == 1 && lo == 0) {
    correctRight();
  } else {
    // 1001: 방향이 모호하므로 정지
    stopMotors();
  }

  delay(5);
}
