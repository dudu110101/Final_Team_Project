#include "ReplyBuffer.h"

#include <string.h>

namespace teaching {

bool ReplyBuffer::enqueue(const char* data, size_t length) {
    if (length > kCapacity - size_) {
        return false;
    }
    const size_t end = (start_ + size_) % kCapacity;
    const size_t first = length < kCapacity - end ? length : kCapacity - end;
    memcpy(data_ + end, data, first);
    memcpy(data_, data + first, length - first);
    size_ += length;
    return true;
}

size_t ReplyBuffer::readable() const {
    const size_t span = kCapacity - start_;
    return size_ < span ? size_ : span;
}

void ReplyBuffer::consume(size_t count) {
    start_ = (start_ + count) % kCapacity;
    size_ -= count;
}

} // namespace teaching
