#include <Servo.h>
#include <string.h>

// Channels 1 through 6 run from the base to the gripper.
const byte jointPins[] = {2, 3, 4, 5, 6, 7};
const int stepUs = 10;

const byte beltIA = A0;
const byte beltIB = 8;
const byte pickupSensor = 22;
const byte beltPwm = 100;
const unsigned long beltBoostMs = 300;

const unsigned long beltPeriodUs = 2000;
const unsigned long beltOnUs = beltPeriodUs * beltPwm / 255;

bool beltRunning = false;
bool beltBoosting = false;
unsigned long beltCycleAt = 0;
unsigned long beltStartedAt = 0;

void startBelt() {
  digitalWrite(beltIB, LOW);
  digitalWrite(beltIA, HIGH);
  beltRunning = true;
  beltStartedAt = millis();
  beltBoosting = true;
}

void stopBelt() {
  beltBoosting = false;
  beltRunning = false;
  digitalWrite(beltIA, LOW);
  digitalWrite(beltIB, LOW);
}

Servo servos[6];
byte selected = 1;
const int initialPulses[] = {1380, 1070, 2400, 1040, 910, 1780};
int pulses[6];
bool activatedOnce[6] = {};
char command[40];
byte length = 0;
bool overflow = false;

void printStatus() {
  Servo& servo = servos[selected - 1];
  Serial.print(F("CH "));
  Serial.print(selected);
  Serial.print(F(" D"));
  Serial.print(jointPins[selected - 1]);
  Serial.print(servo.attached() ? F(" HOLD ") : F(" OFF "));
  Serial.print(pulses[selected - 1]);
  Serial.println(F(" us"));
}

void printPose() {
  Serial.print(F("POSE"));
  for (int value : pulses) {
    Serial.print(' ');
    Serial.print(value);
  }
  Serial.println();
}

void setPose() {
  int values[6];
  const char* cursor = command + 3;
  for (byte i = 0; i < 6; i++) {
    if (*cursor != ' ' || cursor[1] < '0' || cursor[1] > '9' || !servos[i].attached()) {
      Serial.println(F("ERR POSE"));
      return;
    }
    char* end;
    const long value = strtol(cursor + 1, &end, 10);
    if (value < MIN_PULSE_WIDTH || value > MAX_PULSE_WIDTH) {
      Serial.println(F("ERR RANGE"));
      return;
    }
    values[i] = value;
    cursor = end;
  }
  if (*cursor != '\0') {
    Serial.println(F("ERR POSE"));
    return;
  }
  for (byte i = 0; i < 6; i++) {
    pulses[i] = values[i];
    servos[i].writeMicroseconds(pulses[i]);
  }
  printPose();
}

void runCommand() {
  if (strcmp(command, "SENSOR") == 0) {
    Serial.println(digitalRead(pickupSensor) == LOW ? F("SENSOR LOW") : F("SENSOR HIGH"));
    return;
  }
  if (strcmp(command, "POSE") == 0) {
    printPose();
    return;
  }
  if (strncmp(command, "SET ", 4) == 0) {
    setPose();
    return;
  }
  const byte index = selected - 1;
  Servo& servo = servos[index];
  int& pulseUs = pulses[index];
  if (strcmp(command, "STOP") == 0) {
    stopBelt();
    Serial.println(F("OK BELT STOP"));
  } else if (strcmp(command, "RUN") == 0) {
    startBelt();
    Serial.println(F("OK BELT RUN"));
  } else if (strcmp(command, "STATUS") == 0) {
    printStatus();
  } else if (strcmp(command, "OFF") == 0) {
    if (servo.attached()) servo.detach();
    printStatus();
  } else if (length == 1 && command[0] >= '1' && command[0] <= '6') {
    selected = command[0] - '0';
    const byte nextIndex = selected - 1;
    Servo& nextServo = servos[nextIndex];
    if (!nextServo.attached()) {
      if (!activatedOnce[nextIndex]) {
        pulses[nextIndex] = initialPulses[nextIndex];
        activatedOnce[nextIndex] = true;
      }
      nextServo.writeMicroseconds(pulses[nextIndex]);
      nextServo.attach(jointPins[nextIndex]);
    }
    printStatus();
  } else if (servo.attached() && (strcmp(command, "+") == 0 || strcmp(command, "-") == 0)) {
    const int nextPulse = pulseUs + (command[0] == '+' ? stepUs : -stepUs);
    pulseUs = constrain(nextPulse, MIN_PULSE_WIDTH, MAX_PULSE_WIDTH);
    servo.writeMicroseconds(pulseUs);
    printStatus();
  } else {
    Serial.println(F("Commands: 1-6, +, -, STATUS, OFF, RUN, STOP"));
  }
}

void setup() {
  pinMode(pickupSensor, INPUT_PULLUP);
  memcpy(pulses, initialPulses, sizeof(pulses));
  pinMode(beltIA, OUTPUT);
  pinMode(beltIB, OUTPUT);
  startBelt();
  Serial.begin(115200);
  Serial.println(F("MEGA ARM + CONVEYOR - AUTO BELT"));
  printStatus();
}

void loop() {
  while (Serial.available()) {
    const int input = Serial.read();
    if (input == '\r') continue;
    if (input == '\n') {
      if (!overflow && length > 0) {
        command[length] = '\0';
        runCommand();
      }
      length = 0;
      overflow = false;
    } else if (input >= 32 && input <= 126 && length < sizeof(command) - 1) {
      command[length++] = static_cast<char>(input);
    } else {
      overflow = true;
    }
  }

  if (!beltRunning) return;
  if (beltBoosting) {
    if (millis() - beltStartedAt < beltBoostMs) return;
    beltCycleAt = micros();
    beltBoosting = false;
  }
  unsigned long phase = micros() - beltCycleAt;
  if (phase >= beltPeriodUs) {
    beltCycleAt += (phase / beltPeriodUs) * beltPeriodUs;
    phase %= beltPeriodUs;
  }
  digitalWrite(beltIA, phase < beltOnUs ? HIGH : LOW);
}
