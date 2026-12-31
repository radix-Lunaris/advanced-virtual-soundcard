#include "../include/PcmRingCore.h"
#include "../include/FormatGate.h"
#include "../include/FrameClock.h"
#include <cstdio>
#include <cstring>

static int failed = 0;
#define CHECK(test) do { if (!(test)) { std::printf("FAIL line %d: %s\n", __LINE__, #test); ++failed; } } while (false)
static AuralisPcmRingCore ring;
static unsigned char source[AuralisPcmRingCore::Capacity * 2 + 64];
static unsigned char output[AuralisPcmRingCore::Capacity * 2 + 64];

static void CheckSilence(const unsigned char* samples, unsigned long count)
{
    for (unsigned long i = 0; i < count; ++i) CHECK(samples[i] == 0);
}

static void TestIndependentReadersAndUnderrun()
{
    CHECK(ring.Configure(4));
    unsigned long long first = 0, second = 0;
    std::memset(output, 0xff, sizeof(output));
    CHECK(ring.Read(output, 16, &first) == 0);
    CHECK(first == 0);
    CheckSilence(output, 16);
    CHECK(ring.Write(source, 100) == 100);
    CHECK(ring.Read(output, 64, &first) == 64);
    CHECK(first == 64 && std::memcmp(output, source, 64) == 0);
    CHECK(ring.Read(output, 100, &second) == 100);
    CHECK(second == 100 && std::memcmp(output, source, 100) == 0);
    CHECK(ring.Read(output, 64, &first) == 36);
    CHECK(first == 100 && std::memcmp(output, source + 64, 36) == 0);
    CheckSilence(output + 36, 28);
    CHECK(ring.Write(source + 100, 8) == 8);
    CHECK(ring.Read(output, 8, &first) == 8);
    CHECK(first == 108 && std::memcmp(output, source + 100, 8) == 0);
}

static void TestEveryFrameSize()
{
    for (unsigned long frame = 1; frame <= 32; ++frame)
    {
        CHECK(ring.Configure(frame));
        CHECK(ring.FrameBytes() == frame);
        const unsigned long capacity = ring.EffectiveCapacity();
        CHECK(capacity <= AuralisPcmRingCore::Capacity);
        CHECK(capacity % frame == 0);
        CHECK(AuralisPcmRingCore::Capacity - capacity < frame);
        const unsigned long chunk = (4096 / frame) * frame;
        unsigned long long cursor = 0;
        for (unsigned long offset = 0; offset < capacity; offset += chunk)
        {
            const unsigned long remaining = capacity - offset;
            const unsigned long size = remaining < chunk ? remaining : chunk;
            CHECK(ring.Write(source + offset, size) == size);
        }
        CHECK(ring.Write(source + capacity, frame * 8) == frame * 8);
        CHECK(ring.EndPosition() == capacity + frame * 8);
        CHECK(ring.Read(output, capacity, &cursor) == capacity);
        CHECK(cursor == capacity + frame * 8);
        CHECK(std::memcmp(output, source + frame * 8, capacity) == 0);
        ring.Reset(); cursor = 0;
        CHECK(ring.FrameBytes() == frame);
        const unsigned long largeWrite = capacity * 2;
        CHECK(ring.Write(source, largeWrite) == largeWrite);
        CHECK(ring.Read(output, capacity + 7, &cursor) == capacity);
        CHECK(cursor == largeWrite);
        CHECK(std::memcmp(output, source + capacity, capacity) == 0);
        CheckSilence(output + capacity, 7);
    }
}

static void TestAlignmentAndInvalidArguments()
{
    CHECK(ring.Configure(24));
    CHECK(ring.Write(source, 53) == 48);
    const unsigned long long retainedEnd = ring.EndPosition();
    CHECK(!ring.Configure(0));
    CHECK(!ring.Configure(33));
    CHECK(ring.FrameBytes() == 24 && ring.EndPosition() == retainedEnd);
    unsigned long long cursor = 0;
    CHECK(ring.Read(output, 53, &cursor) == 48);
    CHECK(cursor == 48 && std::memcmp(output, source, 48) == 0);
    CheckSilence(output + 48, 5);
    CHECK(ring.Write(nullptr, 24) == 0);
    CHECK(ring.Read(nullptr, 24, &cursor) == 0);
    CHECK(ring.Read(output, 24, nullptr) == 0);
    ring.Reset(); cursor = 4000;
    CHECK(ring.Write(source, 48) == 48);
    CHECK(ring.Read(output, 48, &cursor) == 0);
    CHECK(cursor == 48);
    CheckSilence(output, 48);
    CHECK(ring.Configure(6));
    CHECK(ring.EndPosition() == 0);
    cursor = 0;
    CHECK(ring.Read(output, 24, &cursor) == 0);
    CheckSilence(output, 24);
}

static void TestFormatGate()
{
    AuralisFormatGate gate;
    const AuralisFormatGate::Format stereo = {48000, 2, 16, false};
    const AuralisFormatGate::Format wide = {384000, 8, 32, true};
    const AuralisFormatGate::Format packed = {192000, 6, 24, false};
    CHECK(gate.Users() == 0 && gate.FrameBytes() == 0);
    CHECK(gate.Acquire(stereo));
    CHECK(gate.Users() == 1 && gate.FrameBytes() == 4);
    CHECK(gate.Acquire(stereo));
    CHECK(gate.Users() == 2);
    CHECK(!gate.Acquire(wide));
    CHECK(!gate.Acquire({48000, 2, 16, true}));
    CHECK(!gate.Acquire({12345, 2, 16, false}));
    CHECK(!gate.Acquire({48000, 3, 16, false}));
    CHECK(gate.Users() == 2 && gate.ActiveFormat().SampleRate == 48000);
    gate.Release();
    CHECK(gate.Users() == 1 && !gate.Acquire(wide));
    gate.Release();
    CHECK(gate.Users() == 0 && gate.FrameBytes() == 0);
    gate.Release();
    CHECK(gate.Users() == 0);
    CHECK(gate.Acquire(wide));
    CHECK(gate.ActiveFormat().IsFloat && gate.FrameBytes() == 32);
    CHECK(!gate.Acquire({384000, 8, 32, false}));
    gate.Release();
    CHECK(gate.Acquire(packed) && gate.FrameBytes() == 18);
    gate.Reset();
    CHECK(gate.Users() == 0 && gate.ActiveFormat().SampleRate == 0);
    const unsigned long rates[] = {32000, 44100, 48000, 64000, 88200, 96000,
        128000, 176400, 192000, 256000, 352800, 384000};
    const unsigned long channels[] = {2, 4, 6, 8};
    const unsigned long bits[] = {16, 24, 32};
    for (unsigned long rate : rates)
        for (unsigned long count : channels)
            for (unsigned long depth : bits)
            {
                CHECK(AuralisFormatGate::IsValid({rate, count, depth, false}));
                CHECK(AuralisFormatGate::IsValid({rate, count, depth, true}) == (depth == 32));
            }
    CHECK(!AuralisFormatGate::IsValid({48000, 0, 32, false}));
    CHECK(!AuralisFormatGate::IsValid({48000, 10, 32, false}));
    CHECK(!AuralisFormatGate::IsValid({48000, 2, 8, false}));
    CHECK(!AuralisFormatGate::IsValid({768000, 8, 32, true}));
    CHECK(!AuralisFormatGate::IsValid({8000, 2, 16, false}));
}

static void TestFrameClock()
{
    AuralisFrameClock clock;
    unsigned long long totalBytes = 0;
    for (unsigned long i = 0; i < 1000; ++i)
    {
        const unsigned long bytes = clock.Advance(44100, 4, 10000);
        CHECK(bytes % 4 == 0);
        totalBytes += bytes;
    }
    CHECK(totalBytes == 44100 * 4);
    clock.Reset();
    CHECK(clock.Advance(384000, 32, 10000) == 12288);
    CHECK(clock.Advance(384000, 32, 0) == 0);
    clock.Reset(); totalBytes = 0;
    for (unsigned long i = 0; i < 1000; ++i)
    {
        const unsigned long bytes = clock.Advance(44100, 18, 10000);
        CHECK(bytes % 18 == 0);
        totalBytes += bytes;
    }
    CHECK(totalBytes == 44100 * 18);
    clock.Reset();
    CHECK(clock.Advance(384000, 32, ~0ULL) == 384000 * 32 * 10);
    CHECK(clock.Advance(0xffffffffUL, 32, ~0ULL) == 0xffffffe0UL);
    clock.Reset();
    CHECK(clock.Advance(44100, 6, 1) == 0);
    CHECK(clock.Advance(44100, 6, 9999999) == 44100 * 6);
    clock.Reset();
    CHECK(clock.Advance(0, 4, 10000) == 0);
    CHECK(clock.Advance(44100, 0, 10000) == 0);
    CHECK(clock.Advance(44100, 33, 10000) == 0);
    CHECK(clock.Advance(44100, 4, 10000) == 176);
    clock.Reset();
    CHECK(clock.Advance(44100, 4, 10000) == 176);
}

static void TestReaderSkip()
{
    CHECK(ring.Configure(4));
    CHECK(ring.Write(source, 3840) == 3840);
    unsigned long long cursor = 0;
    CHECK(ring.Skip(1920, &cursor) == 1920);
    CHECK(cursor == 1920);
    CHECK(ring.Read(output, 1920, &cursor) == 1920);
    CHECK(cursor == 3840 && std::memcmp(output, source + 1920, 1920) == 0);

    // A stalled stream advances from its original timeline. Overwritten frames
    // must not be discarded twice by clamping to the oldest frame first.
    CHECK(ring.Configure(4));
    CHECK(ring.Write(source, 192000) == 192000);
    cursor = 0;
    CHECK(ring.Skip(190080, &cursor) == 190080);
    CHECK(cursor == 190080);
    CHECK(ring.Read(output, 1920, &cursor) == 1920);
    CHECK(cursor == 192000 && std::memcmp(output, source + 190080, 1920) == 0);

    CHECK(ring.Configure(18));
    const unsigned long capacity = ring.EffectiveCapacity();
    const unsigned long accepted = capacity + 180;
    CHECK(ring.Write(source, accepted + 5) == accepted);
    cursor = 3;
    CHECK(ring.Skip(25, &cursor) == 180);
    CHECK(cursor == 180 && cursor % 18 == 0);
    CHECK(ring.Read(output, 18, &cursor) == 18);
    CHECK(std::memcmp(output, source + 180, 18) == 0);
    CHECK(ring.Skip(17, &cursor) == 0);
    CHECK(cursor == 198);
    CHECK(ring.Skip(0xffffffffUL, &cursor) == accepted - 198);
    CHECK(cursor == accepted);
    CHECK(ring.Skip(180, &cursor) == 0);
    CHECK(cursor == ring.EndPosition());
    CHECK(ring.Skip(18, nullptr) == 0);
    cursor = ~0ULL;
    CHECK(ring.Skip(18, &cursor) == 0);
    CHECK(cursor == ring.EndPosition());
}

static void TestProducerGap()
{
    CHECK(ring.Configure(4));
    unsigned long long cursor = 0;
    CHECK(ring.AdvanceGap(190080) == 190080);
    CHECK(ring.Write(source, 1920) == 1920);
    CHECK(ring.EndPosition() == 192000);
    CHECK(ring.Skip(190080, &cursor) == 190080);
    CHECK(cursor == 190080);
    CHECK(ring.Read(output, 1920, &cursor) == 1920);
    CHECK(cursor == 192000 && std::memcmp(output, source, 1920) == 0);

    // An unknown producer interval invalidates all old samples, even when they
    // remain physically present in the circular buffer.
    CHECK(ring.Configure(4)); cursor = 0;
    CHECK(ring.Write(source, 1920) == 1920);
    CHECK(ring.AdvanceGap(8) == 8);
    CHECK(ring.Write(source + 1920, 16) == 16);
    CHECK(ring.Read(output, 64, &cursor) == 16);
    CHECK(cursor == 1944 && std::memcmp(output, source + 1920, 16) == 0);
    CheckSilence(output + 16, 48);

    CHECK(ring.Configure(4)); cursor = 0;
    CHECK(ring.Write(source, 64) == 64);
    CHECK(ring.AdvanceGap(0) == 0);
    CHECK(ring.AdvanceGap(3) == 0);
    CHECK(ring.Write(nullptr, 4) == 0);
    CHECK(ring.Read(output, 64, &cursor) == 64);
    CHECK(cursor == 64 && std::memcmp(output, source, 64) == 0);

    CHECK(ring.Configure(18)); cursor = 0;
    CHECK(ring.Write(source, 36) == 36);
    CHECK(ring.AdvanceGap(25) == 18);
    CHECK(ring.EndPosition() == 54);
    CHECK(ring.Read(output, 36, &cursor) == 0);
    CHECK(cursor == 54);
    CheckSilence(output, 36);
    CHECK(ring.Skip(36, &cursor) == 0);
    CHECK(cursor == 54);
    CHECK(ring.Write(source + 36, 18) == 18);
    CHECK(ring.Read(output, 18, &cursor) == 18);
    CHECK(cursor == 72 && std::memcmp(output, source + 36, 18) == 0);

    ring.Reset(); cursor = 0;
    CHECK(ring.Write(source, 36) == 36);
    CHECK(ring.Read(output, 36, &cursor) == 36);
    CHECK(cursor == 36 && std::memcmp(output, source, 36) == 0);
}

int main()
{
    for (unsigned long i = 0; i < sizeof(source); ++i)
        source[i] = static_cast<unsigned char>((i * 37u + i / 127u) % 251u);
    TestIndependentReadersAndUnderrun();
    TestEveryFrameSize();
    TestAlignmentAndInvalidArguments();
    TestFormatGate();
    TestFrameClock();
    TestReaderSkip();
    TestProducerGap();
    if (failed == 0) std::puts("PASS: configurable PCM ring, format gate and fractional frame clock");
    return failed == 0 ? 0 : 1;
}
