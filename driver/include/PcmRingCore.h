// SPDX-License-Identifier: MIT
// Auralis virtual cable PCM transport. No kernel or C++ runtime dependencies.
#pragma once

// Caller serializes all operations, including readers, with a kernel spinlock.
// One independent cursor belongs to each capture stream. The format gate keeps
// the producer and every reader on the same interleaved frame representation.
// There is no allocation, conversion, or C++ runtime dependency in this class.
class AuralisPcmRingCore
{
public:
    // 10.67 ms at 384 kHz, eight channels and 32 bits. At lower rates callers
    // may start readers near EndPosition() to avoid retaining an old backlog.
    static constexpr unsigned long Capacity = 131072;

    AuralisPcmRingCore() : m_end(0), m_validStart(0), m_frameBytes(4), m_effectiveCapacity(Capacity) {}

    // Reconfiguration is allowed only while the adapter has no open streams.
    // An invalid request preserves both the current format and queued data.
    bool Configure(unsigned long frameBytes)
    {
        if (frameBytes == 0 || frameBytes > 32) return false;
        m_frameBytes = frameBytes;
        m_effectiveCapacity = Capacity - Capacity % frameBytes;
        m_end = 0;
        m_validStart = 0;
        return true;
    }

    void Reset()
    {
        m_end = 0;
        m_validStart = 0;
    }

    unsigned long FrameBytes() const { return m_frameBytes; }
    unsigned long EffectiveCapacity() const { return m_effectiveCapacity; }

    // The producer lost a prefix of its DMA timeline. Record the missing frames
    // without copying silence, and invalidate older samples so a reader can
    // never mistake stale buffer contents for the recovered tail that follows.
    // Zero and subframe requests preserve both history and the current timeline.
    unsigned long AdvanceGap(unsigned long byteCount)
    {
        const unsigned long accepted = byteCount - byteCount % m_frameBytes;
        if (accepted != 0)
        {
            m_end += accepted;
            m_validStart = m_end;
        }
        return accepted;
    }

    unsigned long long EndPosition() const
    {
        return m_end;
    }

    // Read-only metadata for the private bridge; caller holds the ring lock.
    unsigned long long OldestPosition() const { return OldestValidPosition(); }

    // Returns aligned input bytes accepted. An oversized write drops its oldest
    // prefix; readers still observe the correct monotonic timeline.
    unsigned long Write(const unsigned char* source, unsigned long byteCount)
    {
        if (source == nullptr) return 0;
        const unsigned long accepted = byteCount - byteCount % m_frameBytes;
        const unsigned long retained = accepted < m_effectiveCapacity ? accepted : m_effectiveCapacity;
        const unsigned long skipped = accepted - retained;
        const unsigned long long firstPosition = m_end + skipped;
        const unsigned long offset = static_cast<unsigned long>(firstPosition % m_effectiveCapacity);
        const unsigned long tail = m_effectiveCapacity - offset;
        const unsigned long first = retained < tail ? retained : tail;
        for (unsigned long i = 0; i < first; ++i)
            m_samples[offset + i] = source[skipped + i];
        for (unsigned long i = first; i < retained; ++i)
            m_samples[i - first] = source[skipped + i];
        m_end += accepted;
        return accepted;
    }

    // Advance one stalled capture reader on its original timeline, then clamp
    // to retained samples. Clamping before adding would discard overwritten
    // frames twice and could skip past valid recent audio. Returns the forward
    // logical advance, including overwritten frames, saturated to a whole-frame
    // ULONG. A cursor beyond the producer moves back to end and returns zero.
    unsigned long Skip(unsigned long byteCount, unsigned long long* cursor)
    {
        if (cursor == nullptr) return 0;
        const unsigned long long original = *cursor - *cursor % m_frameBytes;
        const unsigned long long maximum = ~0ULL;
        unsigned long long target = *cursor > maximum - byteCount
            ? maximum : *cursor + byteCount;
        target -= target % m_frameBytes;
        const unsigned long long oldest = OldestValidPosition();
        if (target < oldest) target = oldest;
        if (target > m_end) target = m_end;
        *cursor = target;
        if (target <= original) return 0;
        const unsigned long long advanced = target - original;
        const unsigned long maximumReturn = 0xffffffffUL - 0xffffffffUL % m_frameBytes;
        return advanced > maximumReturn ? maximumReturn : static_cast<unsigned long>(advanced);
    }

    // Always clears the requested destination, including any partial frame.
    // Silence from an underrun does not consume future producer data.
    // A stale reader skips overwritten frames instead of reading old samples.
    unsigned long Read(unsigned char* destination, unsigned long byteCount,
                       unsigned long long* cursor)
    {
        if (destination == nullptr || cursor == nullptr) return 0;
        for (unsigned long i = 0; i < byteCount; ++i) destination[i] = 0;
        const unsigned long requested = byteCount - byteCount % m_frameBytes;
        const unsigned long long oldest = OldestValidPosition();
        if (*cursor < oldest) *cursor = oldest;
        if (*cursor > m_end) *cursor = m_end;
        *cursor -= *cursor % m_frameBytes;
        const unsigned long long available = m_end - *cursor;
        const unsigned long copied = available < requested
            ? static_cast<unsigned long>(available) : requested;
        const unsigned long offset = static_cast<unsigned long>(*cursor % m_effectiveCapacity);
        const unsigned long tail = m_effectiveCapacity - offset;
        const unsigned long first = copied < tail ? copied : tail;
        for (unsigned long i = 0; i < first; ++i)
            destination[i] = m_samples[offset + i];
        for (unsigned long i = first; i < copied; ++i)
            destination[i] = m_samples[i - first];
        *cursor += copied;
        return copied;
    }

private:
    unsigned long long OldestValidPosition() const
    {
        const unsigned long long oldest = m_end > m_effectiveCapacity ? m_end - m_effectiveCapacity : 0;
        return oldest > m_validStart ? oldest : m_validStart;
    }

    unsigned long long m_end;
    unsigned long long m_validStart;
    unsigned long m_frameBytes;
    unsigned long m_effectiveCapacity;
    unsigned char m_samples[Capacity];
};
