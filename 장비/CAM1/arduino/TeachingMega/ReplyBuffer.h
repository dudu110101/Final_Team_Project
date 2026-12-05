#pragma once

#include <stddef.h>

namespace teaching {

class ReplyBuffer {
public:
    static constexpr size_t kCapacity = 512;

    // Enqueue a whole frame or leave the buffer untouched if there is no room.
    bool enqueue(const char* data, size_t length);

    const char* front() const { return data_ + start_; }
    size_t readable() const;
    void consume(size_t count);

private:
    char data_[kCapacity];
    size_t start_ = 0;
    size_t size_ = 0;
};

} // namespace teaching
