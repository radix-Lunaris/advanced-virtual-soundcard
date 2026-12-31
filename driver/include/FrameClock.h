// SPDX-License-Identifier: MIT
#pragma once

// Converts QPC-derived 100 ns intervals into complete interleaved audio frames.
// Each stream owns one clock and serializes access with its position lock.
// Reset when starting a new timeline or changing the stream format.
class AuralisFrameClock
{
public:
    AuralisFrameClock() : m_remainder(0) {}

    void Reset() { m_remainder = 0; }

    unsigned long Advance(unsigned long sampleRate, unsigned long frameBytes,
                          unsigned long long elapsedHns)
    {
        if (sampleRate == 0 || sampleRate > 0xffffffffUL ||
            frameBytes == 0 || frameBytes > 32) return 0;
        // Bound pathological stalls before multiplication. A larger gap loses
        // old audio intentionally rather than overflowing position arithmetic.
        const unsigned long long boundedHns = elapsedHns > 100000000ULL
            ? 100000000ULL : elapsedHns;
        const unsigned long long numerator = boundedHns * sampleRate + m_remainder;
        unsigned long long frames = numerator / 10000000ULL;
        m_remainder = numerator % 10000000ULL;
        const unsigned long maximumFrames = 0xffffffffUL / frameBytes;
        if (frames > maximumFrames) frames = maximumFrames;
        return static_cast<unsigned long>(frames * frameBytes);
    }

private:
    unsigned long long m_remainder;
};
