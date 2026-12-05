#pragma once

#include <stddef.h>
#include <stdint.h>

namespace teaching {

constexpr uint8_t kAxisCount = 6;
constexpr uint16_t kMinimumPulse = 544;
constexpr uint16_t kMaximumPulse = 2400;
constexpr size_t kFrameLimit = 192;

enum class ServoWrite { Update, ActivateLift, ActivateBase };

class Platform {
public:
    // Copy the reply without waiting for the physical transport.
    virtual void reply(const char* data, size_t size) = 0;
    virtual void setPulses(const uint16_t (&pulses)[kAxisCount], ServoWrite group) = 0;
    virtual bool gearDetected() { return false; }
    virtual void cylinderOutput(int8_t direction) { (void)direction; }

protected:
    ~Platform() = default;
};

class Controller {
public:
    explicit Controller(Platform& platform);

    void begin();
    void receive(uint8_t byte, uint32_t now);
    void tick(uint32_t now);

private:
    enum class Command { Configure, Initialize, Move, JogStart, JogEnd, Stop, Recover, Cylinder, CylinderManual, CylinderIo };
    bool cylinderReports_ = false;
    void cylinder(uint32_t id, uint32_t now, bool manual);
    bool manualCylinder_ = false;
    void updateCylinder(uint32_t now);
    uint32_t cylinderAt_ = 0;
    uint32_t sensorAt_ = 0;
    uint32_t cylinderId_ = 0;
    uint8_t cylinderPhase_ = 0; // idle, forward, pause, reverse, complete, stopped
    bool sensorRaw_ = false;
    bool sensorStable_ = false;
    bool cylinderUsed_ = false;

    struct Configuration {
        uint16_t minimum[kAxisCount];
        uint16_t maximum[kAxisCount];
        uint16_t initial[kAxisCount];
        uint16_t maxSpeed[kAxisCount];
    };

    struct Motion {
        uint32_t id = 0;
        uint32_t startedAt = 0;
        uint32_t updatedAt = 0;
        uint32_t duration = 0;
        uint16_t from[kAxisCount] = {};
        uint16_t target[kAxisCount] = {};
    };

    struct Jog {
        uint32_t id = 0;
        uint32_t keepAt = 0;
        uint32_t lastKeep = 0;
        uint32_t updatedAt = 0;
        uint16_t speed = 0;
        uint16_t remainder = 0;
        uint8_t axis = 0;
        bool increasing = false;
    };

    void parseFrame(uint32_t now);
    void hello(uint32_t session, uint32_t now);
    void ping(uint32_t session, uint32_t sequence, uint32_t now);
    void handleCommand(Command command, char* const* fields, uint8_t count, uint32_t now);
    void configure(char* const* fields, uint8_t count, uint32_t id);
    void move(Command command, char* const* fields, uint8_t count, uint32_t id, uint32_t now);
    void jogStart(char* const* fields, uint8_t count, uint32_t id, uint32_t now);
    void jogKeep(char* const* fields, uint8_t count, uint32_t now);
    void jogEnd(char* const* fields, uint8_t count, uint32_t id);
    void stop(uint32_t id);
    void recover(uint32_t id);
    const char* motionError(bool allowInactive) const;
    uint32_t activeId() const;
    void cancelMotion();
    void finishJog(const char* status);
    void expireJog(uint32_t now);
    void expireSession(uint32_t now);
    void updateJog(uint32_t now);
    void updateMotion(uint32_t now);

    void emit(const char* format, ...);
    void ack(uint32_t id, uint32_t duration);
    void done(uint32_t id, const char* status);
    void error(uint32_t session, uint32_t id, const char* code);

    Platform& platform_;
    char frame_[kFrameLimit + 1] = {};
    size_t frameLength_ = 0;
    bool discardingFrame_ = false;

    uint32_t session_ = 0;
    bool sessionOpen_ = false;
    uint32_t lastHeartbeatAt_ = 0;
    uint32_t lastPing_ = 0;
    uint32_t lastCommand_ = 0;

    bool configured_ = false;
    bool active_ = false;
    bool liftEnabled_ = false;
    bool startingServos_ = false;
    bool halted_ = false;
    Configuration config_ = {};
    uint16_t pulses_[kAxisCount] = {};
    Motion motion_;
    Jog jog_;
};

} // namespace teaching
