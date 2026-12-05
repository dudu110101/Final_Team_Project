#include <Servo.h>
#include <util/atomic.h>

#include "FirmwareCore.h"
#include "ReplyBuffer.h"

namespace {

constexpr uint8_t kServoPins[teaching::kAxisCount] = {2, 3, 4, 5, 6, 7};
constexpr uint8_t kIrSensorPin = 13;
constexpr uint8_t kReceiveBudget = 64;
static_assert(teaching::kMinimumPulse == MIN_PULSE_WIDTH && teaching::kMaximumPulse == MAX_PULSE_WIDTH,
              "Firmware pulse limits must match the Servo library's default attach range");

class MegaPlatform final : public teaching::Platform {
public:
    bool gearDetected() override { return digitalRead(kIrSensorPin) == LOW; }
    void cylinderOutput(int8_t direction) override {
        digitalWrite(11, LOW);
        digitalWrite(8, LOW);
        digitalWrite(12, LOW);
        if (direction != 0) {
            digitalWrite(direction > 0 ? 12 : 8, HIGH);
            digitalWrite(11, HIGH);
        }
    }
    void reply(const char* data, size_t size) override {
        output_.enqueue(data, size);
    }

    void setPulses(const uint16_t (&pulses)[teaching::kAxisCount], teaching::ServoWrite group) override {
        // The Servo timer can otherwise pulse an attached pin before its width is set.
        ATOMIC_BLOCK(ATOMIC_RESTORESTATE) {
            const uint8_t first = group == teaching::ServoWrite::ActivateLift ? 1 : 0;
            const uint8_t end = group == teaching::ServoWrite::ActivateBase ? 1 : teaching::kAxisCount;
            for (uint8_t axis = first; axis < end; ++axis) {
                if (group != teaching::ServoWrite::Update && !servos_[axis].attached()) {
                    servos_[axis].attach(kServoPins[axis]);
                }
                servos_[axis].writeMicroseconds(pulses[axis]);
            }
        }
    }

    void sendPending() {
        size_t size = output_.readable();
        const size_t available = static_cast<size_t>(Serial.availableForWrite());
        if (size > available) {
            size = available;
        }
        if (size != 0) {
            output_.consume(Serial.write(reinterpret_cast<const uint8_t*>(output_.front()), size));
        }
    }

private:
    Servo servos_[teaching::kAxisCount];
    teaching::ReplyBuffer output_;
};

MegaPlatform platform;
teaching::Controller firmware(platform);

} // namespace

void setup() {
    digitalWrite(11, LOW);
    pinMode(11, OUTPUT);
    digitalWrite(8, LOW);
    pinMode(8, OUTPUT);
    digitalWrite(12, LOW);
    pinMode(12, OUTPUT);
    pinMode(kIrSensorPin, INPUT_PULLUP);
    for (const uint8_t pin : kServoPins) {
        digitalWrite(pin, LOW);
        pinMode(pin, OUTPUT);
    }
    Serial.begin(115200, SERIAL_8N1);
    firmware.begin();
}

void loop() {
    // A complete STOP or JEND on the UART takes precedence over the next output update.
    for (uint8_t count = 0; count < kReceiveBudget; ++count) {
        const int byte = Serial.read();
        if (byte < 0) {
            break;
        }
        firmware.receive(static_cast<uint8_t>(byte), millis());
    }
    firmware.tick(millis());
    platform.sendPending();
}
