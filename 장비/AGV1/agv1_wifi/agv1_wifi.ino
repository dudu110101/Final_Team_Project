#include <Servo.h>
#include <avr/pgmspace.h>
#include <string.h>
#include <stdlib.h>

#include "wifi_secrets.h"

char stationIP[16] = "0.0.0.0";

// ===== 서보 =====
Servo forkServo;

const byte SERVO_PIN = 2;

const int FORK_BASE_ANGLE = 70;
const int FORK_UP_ANGLE = 105;
const int FORK_DOWN_ANGLE = 20;

const unsigned long BEFORE_SERVO_MS = 1000;

// ===== L298N =====
const byte ENA = 3;
const byte ENB = 11;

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

// ===== 라인트레이싱 =====
const int DRIVE_PWM = 65;
const int INNER_PWM = 0;
const int CORRECT_PWM = 70;
const int SEARCH_PWM = 70;

const unsigned long LOST_TIMEOUT_MS = 3000;

bool lineLost = false;
unsigned long lineLostAt = 0;

bool markerArmed = true;
byte markerCount = 0;

int lastDirection = 1;

// ===== ESP =====
// ESP TX -> 우노 D0
// ESP RX -> 우노 D1
bool wifiReady = false;
unsigned int startToken = 1;
unsigned int previousStartToken = 0;

// ===== 모터·서보 =====

void stopMotors() {
  analogWrite(ENA, 0);
  analogWrite(ENB, 0);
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
  digitalWrite(IN1, HIGH);
  digitalWrite(IN2, LOW);
  digitalWrite(IN3, HIGH);
  digitalWrite(IN4, LOW);

  analogWrite(ENA, TURN_PWM);
  analogWrite(ENB, TURN_PWM);
}

void turnLeft() {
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

// ===== 협력형 주행 =====

enum class RunState : byte { Idle, Starting, Running, Paused, Completed, Fault };
enum class Action : byte { Wait, Fork, Reverse, Left, Right, Follow, Finish };
struct MotionStep {
  uint16_t durationMs;
  Action action;
  byte angle;
};

const MotionStep departure[] PROGMEM = {
  {BEFORE_SERVO_MS, Action::Wait, 0},
  {2000, Action::Fork, FORK_UP_ANGLE},
  {REVERSE_MS, Action::Reverse, 0},
  {500, Action::Wait, 0},
  {TURN_MS, Action::Right, 0},
  {300, Action::Wait, 0},
  {0, Action::Follow, 0},
};
const MotionStep firstMarker[] PROGMEM = {
  {BEFORE_SERVO_MS, Action::Wait, 0},
  {MARKER_WAIT_MS, Action::Fork, FORK_DOWN_ANGLE},
  {MARKER_REVERSE_MS, Action::Reverse, 0},
  {300, Action::Wait, 0},
  {MARKER_LEFT_MS, Action::Left, 0},
  {300, Action::Wait, 0},
  {0, Action::Follow, 0},
};
const MotionStep secondMarker[] PROGMEM = {
  {BEFORE_SERVO_MS, Action::Wait, 0},
  {SECOND_WAIT_MS, Action::Fork, FORK_UP_ANGLE},
  {SECOND_REVERSE_MS, Action::Reverse, 0},
  {300, Action::Wait, 0},
  {SECOND_LEFT_MS, Action::Left, 0},
  {300, Action::Wait, 0},
  {0, Action::Follow, 0},
};
const MotionStep thirdMarker[] PROGMEM = {
  {300, Action::Wait, 0},
  {THIRD_RIGHT_MS, Action::Right, 0},
  {300, Action::Wait, 0},
  {0, Action::Follow, 0},
};
const MotionStep finalMarker[] PROGMEM = {
  {BEFORE_SERVO_MS, Action::Wait, 0},
  {0, Action::Finish, FORK_BASE_ANGLE},
};

RunState runState = RunState::Idle;
RunState stateBeforeStart = RunState::Idle;
const MotionStep* nextStep = nullptr;
Action motionAction = Action::Wait;
unsigned long actionStartedAt = 0;
unsigned long pausedAt = 0;
uint16_t actionDuration = 0;
byte commandedForkAngle = FORK_BASE_ANGLE;

void pauseMission() {
  pausedAt = millis();
  stopMotors();
  runState = RunState::Paused;
}

void applyTimedDrive() {
  switch (motionAction) {
    case Action::Reverse: reverseDrive(); break;
    case Action::Left: turnLeft(); break;
    case Action::Right: turnRight(); break;
    default: break;
  }
}

void resumeMission() {
  unsigned long now = millis();
  unsigned long pausedFor = now - pausedAt;
  actionStartedAt += pausedFor;
  if (lineLost) lineLostAt += pausedFor;

  runState = RunState::Running;
  if (now - actionStartedAt < actionDuration) applyTimedDrive();
}

void advanceMotion(unsigned long now) {
  MotionStep step;
  memcpy_P(&step, nextStep++, sizeof(step));
  motionAction = step.action;
  actionStartedAt = now;
  actionDuration = step.durationMs;

  switch (motionAction) {
    case Action::Wait: stopMotors(); break;
    case Action::Fork:
      commandedForkAngle = step.angle;
      forkServo.write(commandedForkAngle);
      break;
    case Action::Reverse:
    case Action::Left:
    case Action::Right: applyTimedDrive(); break;
    case Action::Follow:
      if (markerCount != 0) prepareNextLine(markerCount == 3 ? 1 : -1);
      nextStep = nullptr;
      break;
    case Action::Finish:
      commandedForkAngle = step.angle;
      forkServo.write(commandedForkAngle);
      nextStep = nullptr;
      runState = RunState::Completed;
      break;
  }
}

void startMission() {
  lineLost = false;
  markerArmed = true;
  markerCount = 0;
  lastDirection = 1;

  runState = RunState::Running;
  nextStep = departure;
  advanceMotion(millis());
}

void trackLine(unsigned long now) {
  int lo = digitalRead(SENSOR_LO);
  int li = digitalRead(SENSOR_LI);
  int ri = digitalRead(SENSOR_RI);
  int ro = digitalRead(SENSOR_RO);

  bool allBlack = lo && li && ri && ro;

  if (allBlack) {
    if (markerArmed) {
      stopMotors();
      markerArmed = false;
      markerCount++;

      switch (markerCount) {
        case 1: nextStep = firstMarker; break;
        case 2: nextStep = secondMarker; break;
        case 3: nextStep = thirdMarker; break;
        default: nextStep = finalMarker; break;
      }
      advanceMotion(now);
      return;
    }

    driveForward(DRIVE_PWM, DRIVE_PWM);
    return;
  }

  markerArmed = true;

  if (lo == 0 && li == 0 && ri == 0 && ro == 0) {
    if (!lineLost) {
      lineLost = true;
      lineLostAt = now;
    }

    unsigned long elapsed = now - lineLostAt;

    if (elapsed >= LOST_TIMEOUT_MS) {
      stopMotors();
      runState = RunState::Fault;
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

    return;
  }

  lineLost = false;

  if (li == 1 && ri == 1) {
    driveForward(DRIVE_PWM, DRIVE_PWM);
  } else if (li == 1) {
    correctLeft();
  } else if (ri == 1) {
    correctRight();
  } else if (lo == 1 && ro == 0) {
    correctLeft();
  } else if (ro == 1 && lo == 0) {
    correctRight();
  } else {
    stopMotors();
  }
}

void pollMission() {
  if (runState != RunState::Running) return;

  unsigned long now = millis();
  if (now - actionStartedAt < actionDuration) return;

  if (motionAction == Action::Follow) {
    actionStartedAt = now;
    actionDuration = 5;
    trackLine(now);
  } else {
    advanceMotion(now);
  }
}

// ===== ESP AT =====
// Serial은 ESP 전용.
// 임의의 디버그 문장을 Serial로 보내지 않는다.

bool waitESP(const char* target, unsigned long timeout) {
  char tail[32] = {};
  byte used = 0;
  unsigned long started = millis();

  while (millis() - started < timeout) {
    if (!Serial.available()) continue;

    char c = Serial.read();

    if (used >= sizeof(tail) - 1) {
      memmove(tail, tail + 1, sizeof(tail) - 2);
      used--;
    }

    tail[used++] = c;
    tail[used] = 0;

    if (strstr(tail, target)) return true;

    if (strstr(tail, "ERROR") ||
        strstr(tail, "FAIL")) {
      return false;
    }
  }

  return false;
}

bool at(
  const __FlashStringHelper* command,
  unsigned long timeout = 4000
) {
  Serial.println(command);
  return waitESP("\r\nOK\r\n", timeout);
}

void printQuoted(const char* value) {
  Serial.write('"');

  while (*value) {
    char c = *value++;

    if (c == '"' || c == '\\' || c == ',') {
      Serial.write('\\');
    }

    Serial.write(c);
  }

  Serial.write('"');
}

bool joinSchoolWifi() {
  Serial.print(F("AT+CWJAP="));
  printQuoted(WIFI_SSID);
  Serial.write(',');
  printQuoted(WIFI_PASSWORD);
  Serial.println();

  return waitESP("\r\nOK\r\n", 30000);
}

void readStationIP() {
  char reply[240] = {};
  unsigned int used = 0;
  unsigned long started = millis();

  strcpy(stationIP, "0.0.0.0");
  Serial.println(F("AT+CIFSR"));

  while (millis() - started < 4000) {
    if (!Serial.available()) continue;

    char c = Serial.read();

    if (used >= sizeof(reply) - 1) {
      memmove(reply, reply + 1, sizeof(reply) - 2);
      used--;
    }

    reply[used++] = c;
    reply[used] = 0;

    if (strstr(reply, "\r\nOK\r\n") ||
        strstr(reply, "ERROR")) {
      break;
    }
  }

  const char* marker = "+CIFSR:STAIP,\"";
  char* p = strstr(reply, marker);

  if (!p) return;
  p += strlen(marker);

  byte i = 0;

  while (
    i < sizeof(stationIP) - 1 &&
    ((p[i] >= '0' && p[i] <= '9') || p[i] == '.')
  ) {
    stationIP[i] = p[i];
    i++;
  }

  stationIP[i] = 0;

  if (i == 0) {
    strcpy(stationIP, "0.0.0.0");
  }

  // 이 줄의 따옴표 안 숫자가 학원 IP
  Serial.print(F("AT+PING=\""));
  Serial.print(stationIP);
  Serial.println('"');

  waitESP("\r\nOK\r\n", 5000);
}

enum class Reply : byte { None, Page, Status, Redirect, Forbidden, Conflict, Missing, Bad };
enum class TxState : byte { Idle, Prompt, Body, Result, Close, Closing };
enum class RxState : byte { Modem, Link, Length, Payload };

void setTxState(TxState state);
bool buildResponse(Reply reply);

const byte NO_CLIENT = 5;
const unsigned long TX_TIMEOUT_MS = 1500;
const unsigned long PACKET_GAP_MS = 250;
const char IPD_PREFIX[] = "+IPD,";

struct HttpRequest {
  char line[44];
  byte length;
  byte headerMatch;
  bool firstLineDone;
  bool overflow;
  bool complete;
  Reply reply;
};

HttpRequest requests[NO_CLIENT] = {};
byte pendingStartClient = NO_CLIENT;
byte responseClient = NO_CLIENT;
TxState txState = TxState::Idle;
unsigned long txStartedAt = 0;
char responseHeader[142];
char responseBody[420];
uint16_t responseHeaderSize = 0;
uint16_t responseBodySize = 0;
uint16_t responseOffset = 0;

RxState rxState = RxState::Modem;
byte ipdMatch = 0;
byte packetClient = NO_CLIENT;
uint16_t payloadRemaining = 0;
bool hasPacketLength = false;
unsigned long lastEspByteAt = 0;
char modemLine[24];
byte modemLineSize = 0;

const char* stateName() {
  switch (runState) {
    case RunState::Idle: return "idle";
    case RunState::Starting: return "starting";
    case RunState::Running: return "running";
    case RunState::Paused: return "paused";
    case RunState::Completed: return "completed";
    case RunState::Fault: return "fault";
  }
  return "fault";
}

const char* actionName() {
  if (runState != RunState::Running && runState != RunState::Paused) return "none";
  switch (motionAction) {
    case Action::Wait: return "wait";
    case Action::Fork: return "fork";
    case Action::Reverse: return "reverse";
    case Action::Left: return "turn_left";
    case Action::Right: return "turn_right";
    case Action::Follow: return "follow";
    case Action::Finish: return "none";
  }
  return "none";
}

bool canStart() {
  return runState == RunState::Idle || runState == RunState::Completed ||
    runState == RunState::Paused;
}

void dispatchRequest(byte id) {
  HttpRequest& request = requests[id];
  request.complete = true;

  const char* line = request.line;
  if (request.overflow) {
    request.reply = Reply::Bad;
    return;
  }
  if (strncmp_P(line, PSTR("GET / HTTP/"), 11) == 0) {
    request.reply = Reply::Page;
    return;
  }
  if (strncmp_P(line, PSTR("GET /status HTTP/"), 17) == 0) {
    request.reply = Reply::Status;
    return;
  }

  bool start = strncmp_P(line, PSTR("POST /start?t="), 14) == 0;
  bool stop = strncmp_P(line, PSTR("POST /stop?t="), 13) == 0;
  if (!start && !stop) {
    request.reply = Reply::Missing;
    return;
  }

  const char* digits = line + (start ? 14 : 13);
  char* end;
  unsigned long supplied = strtoul(digits, &end, 10);
  bool web = strncmp_P(end, PSTR("&web=1 HTTP/"), 12) == 0;
  bool tokenMatches = supplied == startToken ||
    (stop && previousStartToken != 0 && supplied == previousStartToken);
  if (*digits < '0' || *digits > '9' ||
      (!web && strncmp_P(end, PSTR(" HTTP/"), 6) != 0) ||
      !tokenMatches) {
    request.reply = Reply::Forbidden;
    return;
  }

  request.reply = web ? Reply::Redirect : Reply::Status;
  if (stop) {
    if (runState == RunState::Running) {
      pauseMission();
    } else if (runState == RunState::Starting) {
      pendingStartClient = NO_CLIENT;
      runState = stateBeforeStart;
    }
    return;
  }

  if (!canStart()) {
    request.reply = Reply::Conflict;
    return;
  }

  stateBeforeStart = runState;
  runState = RunState::Starting;
  pendingStartClient = id;
  previousStartToken = startToken;
  if (++startToken == 0) startToken = 1;
}

void receiveHttpByte(byte id, char c) {
  if (id >= NO_CLIENT) return;
  HttpRequest& request = requests[id];
  if (request.complete) return;

  if (!request.firstLineDone) {
    if (c == '\n') {
      request.firstLineDone = true;
    } else if (c != '\r') {
      if (request.length < sizeof(request.line) - 1) {
        request.line[request.length++] = c;
        request.line[request.length] = '\0';
      } else {
        request.overflow = true;
      }
    }
  }

  const char endHeader[] = "\r\n\r\n";
  if (c == endHeader[request.headerMatch]) {
    if (++request.headerMatch == 4) dispatchRequest(id);
  } else {
    request.headerMatch = c == '\r' ? 1 : 0;
  }
}

void setTxState(TxState state) {
  txState = state;
  txStartedAt = millis();
}

void acknowledgeStart(bool sent) {
  if (pendingStartClient != responseClient || responseClient == NO_CLIENT) return;
  pendingStartClient = NO_CLIENT;
  if (sent) {
    if (stateBeforeStart == RunState::Paused) resumeMission();
    else startMission();
  } else {
    runState = stateBeforeStart;
  }
}

void resetClient(byte id) {
  requests[id] = {};
  if (id == pendingStartClient) {
    pendingStartClient = NO_CLIENT;
    runState = stateBeforeStart;
  }
  if (id == responseClient) {
    responseClient = NO_CLIENT;
    setTxState(TxState::Idle);
  }
}

void receiveModemLine() {
  modemLine[modemLineSize] = '\0';
  if (modemLine[0] >= '0' && modemLine[0] < '0' + NO_CLIENT &&
      (strcmp_P(modemLine + 1, PSTR(",CLOSED")) == 0 ||
       strcmp_P(modemLine + 1, PSTR(",CONNECT")) == 0)) {
    resetClient(modemLine[0] - '0');
  } else if (txState == TxState::Result && strcmp_P(modemLine, PSTR("SEND OK")) == 0) {
    acknowledgeStart(true);
    setTxState(TxState::Close);
  } else if (txState == TxState::Closing &&
             (strcmp_P(modemLine, PSTR("OK")) == 0 ||
              strcmp_P(modemLine, PSTR("ERROR")) == 0)) {
    resetClient(responseClient);
  } else if ((txState == TxState::Prompt || txState == TxState::Result) &&
             (strcmp_P(modemLine, PSTR("ERROR")) == 0 ||
              strcmp_P(modemLine, PSTR("SEND FAIL")) == 0 ||
              strncmp_P(modemLine, PSTR("busy "), 5) == 0)) {
    acknowledgeStart(false);
    setTxState(TxState::Close);
  }
  modemLineSize = 0;
}

void receiveEspByte(char c) {
  switch (rxState) {
    case RxState::Payload:
      receiveHttpByte(packetClient, c);
      if (--payloadRemaining == 0) rxState = RxState::Modem;
      return;
    case RxState::Link:
      if (packetClient == NO_CLIENT && c >= '0' && c < '0' + NO_CLIENT) {
        packetClient = c - '0';
      } else if (packetClient < NO_CLIENT && c == ',') {
        rxState = RxState::Length;
        payloadRemaining = 0;
        hasPacketLength = false;
      } else {
        rxState = RxState::Modem;
      }
      return;
    case RxState::Length:
      if (c >= '0' && c <= '9' &&
          (payloadRemaining < 6553 || (payloadRemaining == 6553 && c <= '5'))) {
        payloadRemaining = payloadRemaining * 10 + (c - '0');
        hasPacketLength = true;
      } else {
        rxState = c == ':' && hasPacketLength && payloadRemaining != 0
          ? RxState::Payload : RxState::Modem;
      }
      return;
    case RxState::Modem:
      break;
  }

  ipdMatch = c == IPD_PREFIX[ipdMatch] ? ipdMatch + 1 : (c == '+' ? 1 : 0);
  if (ipdMatch == sizeof(IPD_PREFIX) - 1) {
    ipdMatch = 0;
    modemLineSize = 0;
    packetClient = NO_CLIENT;
    rxState = RxState::Link;
  } else if (c == '>' && txState == TxState::Prompt) {
    setTxState(TxState::Body);
  } else if (c == '\n') {
    if (modemLineSize != 0) receiveModemLine();
  } else if (c != '\r' && modemLineSize < sizeof(modemLine) - 1) {
    if (modemLineSize != 0 || c != ' ') modemLine[modemLineSize++] = c;
  }
}

bool buildResponse(Reply reply) {
  int bodySize = 0;
  PGM_P contentType = PSTR("application/json");
  PGM_P responseStatus = PSTR("200 OK");

  if (reply == Reply::Page) {
    contentType = PSTR("text/html; charset=utf-8");
    bodySize = snprintf_P(responseBody, sizeof(responseBody), PSTR(
      "<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width'>"
      "<title>AGV1</title><h1>AGV1</h1><p>%s / %s</p><p>IP: %s</p>"
      "<form method=post><button formaction='/start?t=%u&amp;web=1' %s>%s</button> "
      "<button formaction='/stop?t=%u&amp;web=1'>STOP</button></form>"
      "<p><a href='/'>Refresh</a> &middot; <a href='/status'>Status</a>"),
      stateName(), actionName(), stationIP, startToken, canStart() ? "" : "disabled",
      runState == RunState::Paused ? "START (RESUME)" : "START", startToken);
  } else if (reply == Reply::Status) {
    bodySize = snprintf_P(responseBody, sizeof(responseBody), PSTR(
      "{\"state\":\"%s\",\"action\":\"%s\",\"marker\":%u,\"forkAngle\":%u,"
      "\"fault\":%s,\"token\":%u}\n"),
      stateName(), actionName(), (unsigned int)markerCount, (unsigned int)commandedForkAngle,
      runState == RunState::Fault ? "\"line_lost\"" : "null", startToken);
  } else if (reply != Reply::Redirect) {
    switch (reply) {
      case Reply::Forbidden: responseStatus = PSTR("403 Forbidden"); break;
      case Reply::Conflict: responseStatus = PSTR("409 Conflict"); break;
      case Reply::Missing: responseStatus = PSTR("404 Not Found"); break;
      default: responseStatus = PSTR("400 Bad Request"); break;
    }
  }

  if (bodySize < 0 || bodySize >= (int)sizeof(responseBody)) return false;
  responseBodySize = static_cast<uint16_t>(bodySize);

  int headerSize = reply == Reply::Redirect
    ? snprintf_P(responseHeader, sizeof(responseHeader), PSTR(
        "HTTP/1.1 303 See Other\r\nLocation: /\r\nContent-Length: 0\r\n"
        "Cache-Control: no-store\r\nConnection: close\r\n\r\n"))
    : snprintf_P(responseHeader, sizeof(responseHeader), PSTR(
        "HTTP/1.1 %S\r\nContent-Type: %S\r\nContent-Length: %u\r\n"
        "Cache-Control: no-store\r\nConnection: close\r\n\r\n"),
        responseStatus, contentType, (unsigned int)responseBodySize);
  if (headerSize < 0 || headerSize >= (int)sizeof(responseHeader)) return false;
  responseHeaderSize = static_cast<uint16_t>(headerSize);
  return true;
}

void beginResponse() {
  if (Serial.availableForWrite() < 20) return;

  for (byte id = 0; id < NO_CLIENT; id++) {
    Reply reply = requests[id].reply;
    if (reply == Reply::None) continue;

    responseClient = id;
    requests[id].reply = Reply::None;
    if (!buildResponse(reply)) {
      acknowledgeStart(false);
      setTxState(TxState::Close);
      return;
    }

    Serial.print(F("AT+CIPSEND="));
    Serial.print(id);
    Serial.print(',');
    Serial.println(responseHeaderSize + responseBodySize);
    responseOffset = 0;
    setTxState(TxState::Prompt);
    return;
  }
}

void sendResponseBytes() {
  int space = Serial.availableForWrite();
  if (space <= 0) return;

  uint16_t end = responseHeaderSize + responseBodySize;
  bool inHeader = responseOffset < responseHeaderSize;
  const char* bytes = inHeader ? responseHeader : responseBody;
  uint16_t offset = inHeader ? responseOffset : responseOffset - responseHeaderSize;
  uint16_t limit = inHeader ? responseHeaderSize : end;
  uint16_t count = min((uint16_t)space, (uint16_t)(limit - responseOffset));
  responseOffset += static_cast<uint16_t>(Serial.write((const uint8_t*)(bytes + offset), count));
  if (responseOffset == end) setTxState(TxState::Result);
}

void pollEsp() {
  if (rxState != RxState::Modem && millis() - lastEspByteAt >= PACKET_GAP_MS) {
    if (packetClient < NO_CLIENT && !requests[packetClient].complete) {
      requests[packetClient] = {};
    }
    rxState = RxState::Modem;
  }
  for (byte i = 0; i < 24 && Serial.available(); i++) {
    lastEspByteAt = millis();
    int c = Serial.read();
    if (c >= 0) receiveEspByte(static_cast<char>(c));
  }

  switch (txState) {
    case TxState::Idle:
      beginResponse();
      break;
    case TxState::Body:
      sendResponseBytes();
      // Fall through to the send timeout while the UART drains.
    case TxState::Prompt:
    case TxState::Result:
      if (millis() - txStartedAt >= TX_TIMEOUT_MS) {
        acknowledgeStart(false);
        setTxState(TxState::Close);
      }
      break;
    case TxState::Close:
      if (Serial.availableForWrite() >= 18) {
        Serial.print(F("AT+CIPCLOSE="));
        Serial.println(responseClient);
        setTxState(TxState::Closing);
      }
      break;
    case TxState::Closing:
      if (millis() - txStartedAt >= TX_TIMEOUT_MS) resetClient(responseClient);
      break;
  }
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

  forkServo.write(FORK_BASE_ANGLE);
  forkServo.attach(SERVO_PIN);

  Serial.begin(9600);
  delay(2000);

  if (!at(F("AT"))) return;
  if (!at(F("ATE0"))) return;

  at(F("AT+CIPSERVER=0"));

  if (!at(F("AT+CWMODE=3"))) return;

  if (!at(F("AT+CIPAP=\"192.168.4.1\""))) return;

  if (!at(F("AT+CWDHCP=1,3"))) {
    if (!at(F("AT+CWDHCP=2,1"))) return;
  }

  if (!at(F(
    "AT+CWSAP=\"AGV1-Test\",\"agv12345\",1,3,4,0"
  ))) return;

  if (joinSchoolWifi()) {
    readStationIP();
  }

  if (!at(F("AT+CIPMODE=0"))) return;

  at(F("AT+CIPDINFO=0"));
  at(F("AT+CIPRECVMODE=0"));

  if (!at(F("AT+CIPMUX=1"))) return;

  at(F("AT+CIPSTO=5"));

  wifiReady = at(F("AT+CIPSERVER=1,80"));
}

void loop() {
  if (!wifiReady) return;
  pollEsp();
  pollMission();
}
