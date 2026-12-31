// SPDX-License-Identifier: MIT
#pragma once

// An adapter owns one format gate. Acquire when a stream opens and Release when
// it closes, including streams that never reach RUN. Caller serializes every
// operation with the same adapter lock used for its PCM ring.
class AuralisFormatGate
{
public:
    struct Format
    {
        unsigned long SampleRate;
        unsigned long Channels;
        unsigned long BitsPerSample;
        bool IsFloat;
    };

    AuralisFormatGate() : m_active{}, m_users(0) {}

    static bool IsValid(const Format& format)
    {
        switch (format.SampleRate)
        {
        case 32000: case 44100: case 48000: case 64000:
        case 88200: case 96000: case 128000: case 176400:
        case 192000: case 256000: case 352800: case 384000:
            break;
        default:
            return false;
        }
        if (format.Channels != 2 && format.Channels != 4 &&
            format.Channels != 6 && format.Channels != 8) return false;
        if (format.IsFloat) return format.BitsPerSample == 32;
        return format.BitsPerSample == 16 || format.BitsPerSample == 24 ||
            format.BitsPerSample == 32;
    }

    bool Acquire(const Format& format)
    {
        if (!IsValid(format) || m_users == ~0ul) return false;
        if (m_users != 0 && !Equal(format, m_active)) return false;
        m_active = format;
        ++m_users;
        return true;
    }

    // A redundant Release cannot underflow the open-stream count.
    void Release()
    {
        if (m_users == 0) return;
        --m_users;
        if (m_users == 0) m_active = {};
    }

    // Only use Reset during adapter initialization/removal, with no live streams.
    void Reset()
    {
        m_active = {};
        m_users = 0;
    }

    unsigned long Users() const { return m_users; }
    unsigned long FrameBytes() const
    {
        return m_users == 0 ? 0 : m_active.Channels * (m_active.BitsPerSample / 8);
    }
    const Format& ActiveFormat() const { return m_active; }

private:
    static bool Equal(const Format& left, const Format& right)
    {
        return left.SampleRate == right.SampleRate && left.Channels == right.Channels &&
            left.BitsPerSample == right.BitsPerSample && left.IsFloat == right.IsFloat;
    }

    Format m_active;
    unsigned long m_users;
};
