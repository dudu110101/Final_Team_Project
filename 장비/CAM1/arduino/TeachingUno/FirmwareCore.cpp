#include "FirmwareCore.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>

namespace teaching {
namespace {

constexpr uint32_t kIdLimit = 2147483647UL;
constexpr uint32_t kProtocolVersion = 2;
constexpr uint32_t kWatchdogMs = 1200;
constexpr uint32_t kJogWatchdogMs = 200;
constexpr uint32_t kOutputIntervalMs = 10;
constexpr uint32_t kMinimumMoveMs = 100;
constexpr uint32_t kMaximumMoveMs = 60000;
constexpr uint32_t kMaximumSpeed = 1000;
constexpr uint8_t kFieldLimit = 7;
constexpr uint8_t kProgressBits = 18;
constexpr uint32_t kProgressScale = 1UL << kProgressBits;
constexpr uint32_t kPeakSpeedFactorMs = 1250; // Ramp-cruise-ramp area is 80% of peak speed times duration.

bool readUnsigned(const char*& cursor, uint32_t maximum, uint32_t& result) {
    if (*cursor < '0' || *cursor > '9') {
        return false;
    }
    uint32_t value = 0;
    for (; *cursor >= '0' && *cursor <= '9'; ++cursor) {
        const uint8_t digit = static_cast<uint8_t>(*cursor - '0');
        if (value > maximum / 10 || (value == maximum / 10 && digit > maximum % 10)) {
            return false;
        }
        value = value * 10 + digit;
    }
    result = value;
    return true;
}

bool parseUnsigned(const char* field, uint32_t maximum, uint32_t& result) {
    return readUnsigned(field, maximum, result) && *field == '\0';
}

bool parseId(const char* field, uint32_t& result) {
    return parseUnsigned(field, kIdLimit, result) && result != 0;
}

const char* namedValue(const char* field, const char* name) {
    const size_t length = strlen(name);
    return strncmp(field, name, length) == 0 ? field + length : nullptr;
}

bool parseNamedUnsigned(const char* field, const char* name, uint32_t minimum, uint32_t maximum, uint32_t& value) {
    const char* number = namedValue(field, name);
    return number && parseUnsigned(number, maximum, value) && value >= minimum;
}

bool parseVector(const char* field, const char* name, uint16_t minimum, uint16_t maximum,
                 uint16_t (&values)[kAxisCount]) {
    const char* cursor = namedValue(field, name);
    if (!cursor) {
        return false;
    }
    for (uint8_t axis = 0; axis < kAxisCount; ++axis) {
        uint32_t value;
        const char end = axis + 1 == kAxisCount ? '\0' : '/';
        if (!readUnsigned(cursor, maximum, value) || value < minimum || *cursor != end) {
            return false;
        }
        values[axis] = static_cast<uint16_t>(value);
        ++cursor;
    }
    return true;
}

uint16_t distanceBetween(uint16_t left, uint16_t right) {
    return left > right ? left - right : right - left;
}

uint32_t trapezoidProgress(uint32_t elapsed, uint32_t duration) {
    const uint32_t remaining = duration - elapsed;
    const uint32_t rampTime = 5 * (elapsed < remaining ? elapsed : remaining);
    if (rampTime >= duration) {
        // The center 60% advances linearly, from 1/8 to 7/8 of the distance.
        const uint32_t denominator = 8 * duration;
        const uint64_t numerator = static_cast<uint64_t>(10 * elapsed - duration) * kProgressScale;
        return static_cast<uint32_t>((numerator + denominator / 2) / denominator);
    }

    // Integrate the linear velocity ramp and mirror it at the end.
    const uint64_t denominator = 8ULL * duration * duration;
    const uint64_t numerator = static_cast<uint64_t>(rampTime) * rampTime * kProgressScale;
    const auto progress = static_cast<uint32_t>((numerator + denominator / 2) / denominator);
    return elapsed < remaining ? progress : kProgressScale - progress;
}

} // namespace

Controller::Controller(Platform& platform) : platform_(platform) {}

void Controller::begin() {
    emit("BOOT,%u\n", static_cast<unsigned int>(kProtocolVersion));
}

void Controller::receive(uint8_t byte, uint32_t now) {
    if (byte == '\n') {
        if (!discardingFrame_ && frameLength_ != 0) {
            frame_[frameLength_] = '\0';
            expireSession(now);
            expireJog(now);
            parseFrame(now);
        }
        discardingFrame_ = false;
        frameLength_ = 0;
        return;
    }
    if (discardingFrame_) {
        return;
    }
    if (byte < ' ' || byte > '~' || frameLength_ == kFrameLimit) {
        discardingFrame_ = true;
        return;
    }
    frame_[frameLength_++] = static_cast<char>(byte);
}

void Controller::parseFrame(uint32_t now) {
    if (frame_[0] == ',') {
        return;
    }
    char* fields[kFieldLimit] = {frame_};
    uint8_t count = 1;
    for (char* cursor = frame_; *cursor != '\0'; ++cursor) {
        if (*cursor == ',') {
            if (cursor[1] == '\0' || cursor[1] == ',') {
                return;
            }
            *cursor = '\0';
            if (count < kFieldLimit) {
                fields[count] = cursor + 1;
            }
            ++count;
        }
    }

    if (strcmp(fields[0], "HELLO") == 0) {
        uint32_t version;
        uint32_t session;
        if (count == 3 && parseUnsigned(fields[1], kProtocolVersion, version) && version == kProtocolVersion &&
            parseId(fields[2], session)) {
            hello(session, now);
        }
    } else if (strcmp(fields[0], "PING") == 0) {
        uint32_t session;
        uint32_t sequence;
        if (count == 3 && parseId(fields[1], session) && parseId(fields[2], sequence)) {
            ping(session, sequence, now);
        }
    } else if (strcmp(fields[0], "CFG") == 0) {
        handleCommand(Command::Configure, fields, count, now);
    } else if (strcmp(fields[0], "INIT") == 0) {
        handleCommand(Command::Initialize, fields, count, now);
    } else if (strcmp(fields[0], "MOVE") == 0) {
        handleCommand(Command::Move, fields, count, now);
    } else if (strcmp(fields[0], "JSTART") == 0) {
        handleCommand(Command::JogStart, fields, count, now);
    } else if (strcmp(fields[0], "JKEEP") == 0) {
        jogKeep(fields, count, now);
    } else if (strcmp(fields[0], "JEND") == 0) {
        handleCommand(Command::JogEnd, fields, count, now);
    } else if (strcmp(fields[0], "STOP") == 0) {
        handleCommand(Command::Stop, fields, count, now);
    } else if (strcmp(fields[0], "RECOVER") == 0) {
        handleCommand(Command::Recover, fields, count, now);
    } else if (strcmp(fields[0], "CYL") == 0) {
        handleCommand(Command::Cylinder, fields, count, now);
    } else if (strcmp(fields[0], "CYLMAN") == 0) {
        handleCommand(Command::CylinderManual, fields, count, now);
    } else if (strcmp(fields[0], "CYLIO") == 0) {
        handleCommand(Command::CylinderIo, fields, count, now);
    }
}

void Controller::hello(uint32_t session, uint32_t now) {
    if (session != session_) {
        cancelMotion();
        session_ = session;
        sessionOpen_ = true;
        lastHeartbeatAt_ = now;
        lastPing_ = 0;
        lastCommand_ = 0;
        configured_ = false;
        cylinderReports_ = false;
    }
    if (sessionOpen_) {
        emit("READY,%u,%lu\n", static_cast<unsigned int>(kProtocolVersion), static_cast<unsigned long>(session_));
    }
}

void Controller::ping(uint32_t session, uint32_t sequence, uint32_t now) {
    if (!sessionOpen_ || session != session_ || sequence <= lastPing_) {
        return;
    }
    lastPing_ = sequence;
    lastHeartbeatAt_ = now;
    if (cylinderReports_) emit("CSTATE,%lu,%lu,%u,%u,%lu\n", static_cast<unsigned long>(session_),
         static_cast<unsigned long>(sequence), sensorStable_ ? 1U : 0U,
         static_cast<unsigned int>(cylinderPhase_), static_cast<unsigned long>(cylinderId_));
    const char* mode = active_ ? "IDLE" : "OFF";
    if (halted_) {
        mode = "HALTED";
    } else if (motion_.id != 0) {
        mode = "MOVING";
    } else if (jog_.id != 0) {
        mode = "JOGGING";
    }
    auto output = [this](uint8_t axis) -> int {
        return (axis == 0 ? active_ : liftEnabled_) ? static_cast<int>(pulses_[axis]) : -1;
    };
    emit("STATE,%lu,%lu,%s,%lu,position_us=%d/%d/%d/%d/%d/%d\n",
         static_cast<unsigned long>(session_), static_cast<unsigned long>(sequence),
         mode, static_cast<unsigned long>(activeId()),
         output(0), output(1), output(2), output(3), output(4), output(5));
}

void Controller::handleCommand(Command command, char* const* fields, uint8_t count, uint32_t now) {
    uint32_t session;
    uint32_t id;
    if (count < 3 || !parseId(fields[1], session) || !parseId(fields[2], id)) {
        return;
    }
    if (!sessionOpen_ || session != session_) {
        error(session, id, "SESSION");
        return;
    }
    if (id <= lastCommand_) {
        error(session, id, "DUP");
        return;
    }
    lastCommand_ = id;

    switch (command) {
        case Command::CylinderIo:
            if (count != 3) error(session_, id, "INVALID");
            else { cylinderReports_ = true; ack(id, 0); done(id, "OK"); }
            break;
        case Command::Cylinder:
        case Command::CylinderManual:
            if (count != 3) error(session_, id, "INVALID");
            else cylinder(id, now, command == Command::CylinderManual);
            break;
        case Command::Configure:
            configure(fields, count, id);
            break;
        case Command::Initialize:
        case Command::Move:
            move(command, fields, count, id, now);
            break;
        case Command::JogStart:
            jogStart(fields, count, id, now);
            break;
        case Command::JogEnd:
            jogEnd(fields, count, id);
            break;
        case Command::Stop:
        case Command::Recover:
            if (count != 3) {
                error(session_, id, "INVALID");
            } else if (command == Command::Stop) {
                stop(id);
            } else {
                recover(id);
            }
            break;
    }
}

void Controller::configure(char* const* fields, uint8_t count, uint32_t id) {
    Configuration candidate;
    if (count != 7 || !parseVector(fields[3], "min_us=", kMinimumPulse, kMaximumPulse, candidate.minimum) ||
        !parseVector(fields[4], "max_us=", kMinimumPulse, kMaximumPulse, candidate.maximum) ||
        !parseVector(fields[5], "initial_us=", kMinimumPulse, kMaximumPulse, candidate.initial) ||
        !parseVector(fields[6], "max_us_per_s=", 1, kMaximumSpeed, candidate.maxSpeed)) {
        error(session_, id, "INVALID");
        return;
    }
    if (activeId() != 0) {
        error(session_, id, "BUSY");
        return;
    }
    for (uint8_t axis = 0; axis < kAxisCount; ++axis) {
        const uint16_t low = candidate.minimum[axis];
        const uint16_t high = candidate.maximum[axis];
        if (low > high) {
            error(session_, id, "INVALID");
            return;
        }
        if (candidate.initial[axis] < low || candidate.initial[axis] > high ||
            ((active_ || (liftEnabled_ && axis > 0)) && (pulses_[axis] < low || pulses_[axis] > high))) {
            error(session_, id, "LIMIT");
            return;
        }
    }
    config_ = candidate;
    configured_ = true;
    ack(id, 0);
    done(id, "OK");
}

void Controller::move(Command command, char* const* fields, uint8_t count, uint32_t id, uint32_t now) {
    const bool initialize = command == Command::Initialize;
    uint32_t duration;
    uint16_t target[kAxisCount];
    if (count != (initialize ? 4 : 5) ||
        !parseNamedUnsigned(fields[3], "move_ms=", kMinimumMoveMs, kMaximumMoveMs, duration) ||
        (!initialize && !parseVector(fields[4], "target_us=", kMinimumPulse, kMaximumPulse, target))) {
        error(session_, id, "INVALID");
        return;
    }
    if (const char* code = motionError(initialize)) {
        error(session_, id, code);
        return;
    }
    if (initialize) {
        memcpy(target, config_.initial, sizeof(target));
    }
    if (!active_) {
        memcpy(pulses_, target, sizeof(pulses_));
        platform_.setPulses(pulses_, ServoWrite::ActivateLift);
        liftEnabled_ = true;
        startingServos_ = true;
        motion_.id = id;
        motion_.startedAt = now;
        motion_.duration = duration;
        ack(id, 2 * duration);
        return;
    }

    for (uint8_t axis = 0; axis < kAxisCount; ++axis) {
        if (target[axis] < config_.minimum[axis] || target[axis] > config_.maximum[axis]) {
            error(session_, id, "LIMIT");
            return;
        }
        const uint16_t distance = distanceBetween(target[axis], pulses_[axis]);
        const uint16_t speed = config_.maxSpeed[axis];
        const uint32_t speedLimitedMs = (kPeakSpeedFactorMs * distance + speed - 1) / speed;
        if (duration < speedLimitedMs) {
            duration = speedLimitedMs;
        }
    }
    motion_.id = id;
    motion_.startedAt = now;
    motion_.updatedAt = now;
    motion_.duration = duration;
    memcpy(motion_.from, pulses_, sizeof(pulses_));
    memcpy(motion_.target, target, sizeof(target));
    ack(id, duration);
}

void Controller::jogStart(char* const* fields, uint8_t count, uint32_t id, uint32_t now) {
    uint32_t axisNumber;
    uint32_t speed;
    if (count != 6 || !parseNamedUnsigned(fields[3], "axis=", 1, kAxisCount, axisNumber) ||
        !parseNamedUnsigned(fields[5], "speed_us_per_s=", 1, kMaximumSpeed, speed)) {
        error(session_, id, "INVALID");
        return;
    }
    const char* direction = namedValue(fields[4], "direction=");
    if (!direction || (direction[0] != '+' && direction[0] != '-') || direction[1] != '\0') {
        error(session_, id, "INVALID");
        return;
    }
    if (const char* code = motionError(false)) {
        error(session_, id, code);
        return;
    }
    const uint8_t axis = static_cast<uint8_t>(axisNumber - 1);
    const bool increasing = direction[0] == '+';
    if (pulses_[axis] == (increasing ? config_.maximum[axis] : config_.minimum[axis])) {
        error(session_, id, "LIMIT");
        return;
    }
    jog_.id = id;
    jog_.keepAt = now;
    jog_.lastKeep = 0;
    jog_.remainder = 0;
    jog_.speed = static_cast<uint16_t>(speed < config_.maxSpeed[axis] ? speed : config_.maxSpeed[axis]);
    jog_.axis = axis;
    jog_.increasing = increasing;
    ack(id, 0);
}

void Controller::jogKeep(char* const* fields, uint8_t count, uint32_t now) {
    uint32_t session;
    uint32_t id;
    uint32_t sequence;
    if (count != 4 || !sessionOpen_ || jog_.id == 0 || !parseId(fields[1], session) || session != session_ ||
        !parseId(fields[2], id) || id != jog_.id || !parseId(fields[3], sequence) || sequence <= jog_.lastKeep) {
        return;
    }
    if (jog_.lastKeep == 0) {
        jog_.updatedAt = now;
    }
    jog_.lastKeep = sequence;
    jog_.keepAt = now;
}

void Controller::jogEnd(char* const* fields, uint8_t count, uint32_t id) {
    uint32_t jogId;
    if (count != 4 || !parseId(fields[3], jogId) || jogId >= id) {
        error(session_, id, "INVALID");
        return;
    }
    if (jog_.id != 0 && jog_.id != jogId) {
        error(session_, id, "JOG");
        return;
    }
    ack(id, 0);
    finishJog("RELEASED");
    done(id, "OK");
}

void Controller::stop(uint32_t id) {
    ack(id, 0);
    cancelMotion();
    halted_ = true;
    done(id, "OK");
}

void Controller::recover(uint32_t id) {
    if (!configured_) {
        error(session_, id, "CONFIG");
        return;
    }
    if (activeId() != 0) {
        error(session_, id, "BUSY");
        return;
    }
    ack(id, 0);
    halted_ = false;
    if (cylinderPhase_ == 5) cylinderPhase_ = 0;
    done(id, "OK");
}

const char* Controller::motionError(bool allowInactive) const {
    if (halted_) {
        return "HALTED";
    }
    if (activeId() != 0 || (manualCylinder_ && cylinderPhase_ >= 1 && cylinderPhase_ <= 3)) {
        return "BUSY";
    }
    if (!allowInactive && !active_) {
        return "OFF";
    }
    return configured_ ? nullptr : "CONFIG";
}

uint32_t Controller::activeId() const {
    return motion_.id != 0 ? motion_.id : jog_.id;
}

void Controller::cancelMotion() {
    startingServos_ = false;
    if (cylinderPhase_ >= 1 && cylinderPhase_ <= 3) {
        platform_.cylinderOutput(0);
        cylinderPhase_ = 5;
        halted_ = true;
    }
    if (activeId() != 0) {
        halted_ = true;
    }
    if (motion_.id != 0) {
        const uint32_t id = motion_.id;
        motion_.id = 0;
        done(id, "STOPPED");
    }
    finishJog("STOPPED");
}

void Controller::finishJog(const char* status) {
    if (jog_.id != 0) {
        const uint32_t id = jog_.id;
        jog_.id = 0;
        done(id, status);
    }
}

void Controller::expireJog(uint32_t now) {
    if (jog_.id != 0 && now - jog_.keepAt >= kJogWatchdogMs) {
        halted_ = true;
        finishJog("EXPIRED");
    }
}

void Controller::expireSession(uint32_t now) {
    if (sessionOpen_ && now - lastHeartbeatAt_ >= kWatchdogMs) {
        cancelMotion();
        sessionOpen_ = false;
        configured_ = false;
        emit("LOST,%lu,WATCHDOG\n", static_cast<unsigned long>(session_));
    }
}

void Controller::tick(uint32_t now) {
    expireSession(now);
    updateCylinder(now);
    expireJog(now);
    if (jog_.id != 0) {
        updateJog(now);
    } else {
        updateMotion(now);
    }
}

void Controller::cylinder(uint32_t id, uint32_t now, bool manual) {
    const char* reason = motionError(false);
    if (reason) { error(session_, id, reason); return; }
    if ((!manual && (!sensorStable_ || cylinderUsed_)) || (cylinderPhase_ >= 1 && cylinderPhase_ <= 3)) {
        error(session_, id, "BUSY");
        return;
    }
    if (manual) {
        for (uint8_t i = 0; i < kAxisCount - 1; ++i) {
            if (pulses_[i] != config_.initial[i]) { error(session_, id, "BUSY"); return; }
        }
    }
    manualCylinder_ = manual;
    cylinderUsed_ = true;
    cylinderId_ = id;
    cylinderPhase_ = 1;
    cylinderAt_ = now;
    platform_.cylinderOutput(1);
    ack(id, 0);
    done(id, "OK"); // start accepted, completion is reported by CSTATE
}

void Controller::updateCylinder(uint32_t now) {
    const bool detected = platform_.gearDetected();
    if (detected != sensorRaw_) {
        sensorRaw_ = detected;
        sensorAt_ = now;
    }
    if (now - sensorAt_ >= 100) sensorStable_ = sensorRaw_;
    if (!sensorStable_ && (cylinderPhase_ == 0 || cylinderPhase_ == 4)) cylinderUsed_ = false;
    const uint32_t elapsed = now - cylinderAt_;
    if (cylinderPhase_ == 1 && elapsed >= 2000) {
        platform_.cylinderOutput(0);
        cylinderPhase_ = 2;
        cylinderAt_ = now;
    } else if (cylinderPhase_ == 2 && elapsed >= 300) {
        platform_.cylinderOutput(-1);
        cylinderPhase_ = 3;
        cylinderAt_ = now;
    } else if (cylinderPhase_ == 3 && elapsed >= 2500) {
        platform_.cylinderOutput(0);
        cylinderPhase_ = 4;
    }
}

void Controller::updateJog(uint32_t now) {
    const uint32_t elapsed = now - jog_.updatedAt;
    if (jog_.lastKeep == 0 || elapsed < kOutputIntervalMs) {
        return;
    }
    jog_.updatedAt = now;
    // Carry fractional microseconds across writes, including at 1 us/s.
    const uint64_t scaled = static_cast<uint64_t>(elapsed) * jog_.speed + jog_.remainder;
    const uint32_t step = static_cast<uint32_t>(scaled / 1000);
    jog_.remainder = static_cast<uint16_t>(scaled % 1000);
    if (step == 0) {
        return;
    }

    const uint8_t axis = jog_.axis;
    const uint16_t bound = jog_.increasing ? config_.maximum[axis] : config_.minimum[axis];
    const bool atBound = step >= distanceBetween(pulses_[axis], bound);
    if (atBound) {
        pulses_[axis] = bound;
    } else if (jog_.increasing) {
        pulses_[axis] += static_cast<uint16_t>(step);
    } else {
        pulses_[axis] -= static_cast<uint16_t>(step);
    }
    platform_.setPulses(pulses_, ServoWrite::Update);
    if (atBound) {
        finishJog("LIMIT");
    }
}

void Controller::updateMotion(uint32_t now) {
    if (motion_.id == 0) {
        return;
    }

    const uint32_t elapsed = now - motion_.startedAt;
    if (startingServos_) {
        if (elapsed < motion_.duration) return;
        if (!active_) {
            platform_.setPulses(pulses_, ServoWrite::ActivateBase);
            active_ = true;
            motion_.startedAt = now;
        } else {
            startingServos_ = false;
            const uint32_t id = motion_.id;
            motion_.id = 0;
            done(id, "OK");
        }
        return;
    }
    const bool complete = elapsed >= motion_.duration;
    if (!complete && now - motion_.updatedAt < kOutputIntervalMs) {
        return;
    }
    motion_.updatedAt = now;
    const uint32_t progress = complete ? kProgressScale : trapezoidProgress(elapsed, motion_.duration);
    bool changed = false;
    for (uint8_t axis = 0; axis < kAxisCount; ++axis) {
        const uint16_t from = motion_.from[axis];
        const uint16_t target = motion_.target[axis];
        const uint16_t distance = distanceBetween(from, target);
        const uint16_t step = (distance * progress + kProgressScale / 2) >> kProgressBits;
        const uint16_t next = target >= from ? from + step : from - step;
        changed = changed || next != pulses_[axis];
        pulses_[axis] = next;
    }
    if (changed) {
        platform_.setPulses(pulses_, ServoWrite::Update);
    }
    if (complete) {
        const uint32_t id = motion_.id;
        motion_.id = 0;
        done(id, "OK");
    }
}

void Controller::emit(const char* format, ...) {
    char reply[96];
    va_list arguments;
    va_start(arguments, format);
    const int length = vsnprintf(reply, sizeof(reply), format, arguments);
    va_end(arguments);
    if (length > 0 && static_cast<size_t>(length) < sizeof(reply)) {
        platform_.reply(reply, static_cast<size_t>(length));
    }
}

void Controller::ack(uint32_t id, uint32_t duration) {
    emit("ACK,%lu,%lu,applied_ms=%lu\n", static_cast<unsigned long>(session_), static_cast<unsigned long>(id),
         static_cast<unsigned long>(duration));
}

void Controller::done(uint32_t id, const char* status) {
    emit("DONE,%lu,%lu,%s\n", static_cast<unsigned long>(session_), static_cast<unsigned long>(id), status);
}

void Controller::error(uint32_t session, uint32_t id, const char* code) {
    emit("ERR,%lu,%lu,%s\n", static_cast<unsigned long>(session), static_cast<unsigned long>(id), code);
}

} // namespace teaching
