// SPDX-License-Identifier: MIT
// Pure user-mode tests of the actual bridge and PCM ring. No device or registry access.
#include "../include/AuralisBridge.h"
#include "../include/FormatGate.h"
#include <cstdio>
#include <cstring>
#include <limits>

static unsigned long checks = 0;
static unsigned long failed = 0;
#define CHECK(test) do { ++checks; if (!(test)) { std::printf("FAIL line %d: %s\n", __LINE__, #test); ++failed; } } while (false)

static AuralisPcmRingCore ring;
static unsigned char source[AuralisPcmRingCore::Capacity * 2 + 64];
static unsigned char output[AuralisPcmRingCore::Capacity + 64];

static_assert(sizeof(AuralisBridgeFormat) == 40, "Fixed bridge format ABI");
static_assert(sizeof(AuralisBridgeInfo) == 88, "Fixed bridge info ABI");
static_assert(sizeof(AuralisBridgeReadRequest) == 32, "Fixed bridge read request ABI");
static_assert(sizeof(AuralisBridgeReadResult) == 112, "Fixed bridge read result ABI");
static_assert(sizeof(AuralisBridgeWriteRequest) == 24, "Fixed bridge write request ABI");
static_assert(offsetof(AuralisBridgeReadRequest, Generation) == 8, "Fixed request generation ABI");
static_assert(offsetof(AuralisBridgeReadRequest, Cursor) == 16, "Fixed cursor ABI");
static_assert(offsetof(AuralisBridgeWriteRequest, DataBytes) == 16, "Fixed payload size ABI");

static AuralisBridgeFormat Format(uint32_t rate = 48000, uint32_t channels = 2,
    uint32_t container = 16, uint32_t valid = 16, bool isFloat = false)
{
    AuralisBridgeFormat format = {};
    format.SampleRate = rate;
    format.Channels = channels;
    format.ContainerBits = container;
    format.ValidBits = valid;
    format.ChannelMask = channels == 2 ? 3u : 0x63fu;
    format.FrameBytes = channels * (container / 8);
    format.SubformatData1 = isFloat ? 3u : 1u;
    format.SubformatData3 = 0x10;
    const uint8_t tail[] = {0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71};
    std::memcpy(format.SubformatData4, tail, sizeof(tail));
    return format;
}

static AuralisBridgeReadRequest ReadRequest(const AuralisBridgeCore& core,
    uint64_t cursor = 0, uint32_t frames = 1)
{
    AuralisBridgeReadRequest request = {};
    request.Size = sizeof(request);
    request.Version = AuralisBridgeVersion;
    request.Generation = core.Generation();
    request.Cursor = cursor;
    request.FrameLimit = frames;
    return request;
}

static AuralisBridgeWriteRequest WriteRequest(const AuralisBridgeCore& core, uint32_t bytes = 4)
{
    AuralisBridgeWriteRequest request = {};
    request.Size = sizeof(request);
    request.Version = AuralisBridgeVersion;
    request.Generation = core.Generation();
    request.DataBytes = bytes;
    return request;
}

static void CheckFilled(const unsigned char* bytes, size_t count, unsigned char value)
{
    bool equal = true;
    for (size_t i = 0; i < count; ++i) equal = equal && bytes[i] == value;
    CHECK(equal);
}

static void TestIdentityAndMetadata()
{
    CHECK(ring.Configure(4));
    AuralisBridgeCore core;
    AuralisBridgeInfo info = {};
    core.Describe(ring, info);
    const AuralisBridgeFormat empty = {};
    CHECK(info.Size == sizeof(info) && info.Version == AuralisBridgeVersion);
    CHECK(info.Role == AuralisBridgeRoleUnknown && info.Index == 0 && info.Flags == 0);
    CHECK(info.Generation != 0 && info.Generation == core.Generation());
    CHECK(info.EndPosition == 0 && info.OldestPosition == 0);
    CHECK(info.MaxTransferBytes == 65536 && std::memcmp(&info.Format, &empty, sizeof(empty)) == 0);
    const uint32_t roles[] = {AuralisBridgeRoleInput, AuralisBridgeRoleBus};
    for (uint32_t index = 1; index <= 10; ++index)
    {
        for (uint32_t role : roles)
        {
            core.SetRole(role, index);
            core.Describe(ring, info);
            CHECK(core.Role() == role && info.Role == role && info.Index == index);
            const uint64_t generation = core.Generation();
            core.SetRole(role, index);
            CHECK(core.Generation() == generation);
        }
    }
    const uint32_t invalidRoles[] = {0, 3, (std::numeric_limits<uint32_t>::max)()};
    for (uint32_t role : invalidRoles)
    {
        core.SetRole(AuralisBridgeRoleInput, 1);
        const uint64_t previous = core.Generation();
        core.SetRole(role, 1);
        core.Describe(ring, info);
        CHECK(core.Role() == AuralisBridgeRoleUnknown && info.Index == 0);
        CHECK(core.Generation() != 0 && core.Generation() != previous);
    }
    const uint32_t invalidIndices[] = {0, 11, (std::numeric_limits<uint32_t>::max)()};
    for (uint32_t index : invalidIndices)
    {
        core.SetRole(AuralisBridgeRoleBus, 10);
        core.SetRole(AuralisBridgeRoleBus, index);
        core.Describe(ring, info);
        CHECK(info.Role == AuralisBridgeRoleUnknown && info.Index == 0);
    }
    const AuralisBridgeFormat formats[] = {
        Format(192000, 6, 24, 24), Format(384000, 8, 32, 24), Format(384000, 8, 32, 32, true)
    };
    core.SetRole(AuralisBridgeRoleInput, 10);
    for (const auto& format : formats)
    {
        CHECK(ring.Configure(format.FrameBytes));
        core.BeginFormat(format);
        core.Describe(ring, info);
        CHECK(info.Flags == AuralisBridgeActive && info.Role == AuralisBridgeRoleInput && info.Index == 10);
        CHECK(std::memcmp(&info.Format, &format, sizeof(format)) == 0);
        CHECK(info.Format.ValidBits == format.ValidBits && info.Format.ContainerBits == format.ContainerBits);
        CHECK(info.Format.SubformatData1 == format.SubformatData1 &&
            std::memcmp(info.Format.SubformatData4, format.SubformatData4, sizeof(format.SubformatData4)) == 0);
    }
    core.EndFormat();
    core.Describe(ring, info);
    CHECK(info.Flags == 0 && std::memcmp(&info.Format, &empty, sizeof(empty)) == 0);
}

static void TestReadValidation()
{
    CHECK(ring.Configure(4));
    AuralisBridgeCore core;
    CHECK(core.ValidateRead(ReadRequest(core), 4) == AuralisBridgeStatus::WrongRole);
    core.SetRole(AuralisBridgeRoleInput, 1);
    CHECK(core.ValidateRead(ReadRequest(core), 4) == AuralisBridgeStatus::Inactive);
    core.BeginFormat(Format());
    const auto valid = ReadRequest(core);
    CHECK(core.ValidateRead(valid, 4) == AuralisBridgeStatus::Ok);
    auto invalid = valid; invalid.Size = 0;
    CHECK(core.ValidateRead(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; ++invalid.Version;
    CHECK(core.ValidateRead(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; invalid.Reserved = 1;
    CHECK(core.ValidateRead(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; invalid.FrameLimit = 0;
    CHECK(core.ValidateRead(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; --invalid.Generation;
    CHECK(core.ValidateRead(invalid, 4) == AuralisBridgeStatus::GenerationChanged);
    CHECK(core.ValidateRead(valid, 0) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateRead(valid, 3) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateRead(valid, 5) == AuralisBridgeStatus::Ok);
    auto limit = ReadRequest(core, 0, AuralisBridgeMaxTransferBytes / 4);
    CHECK(core.ValidateRead(limit, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::Ok);
    CHECK(core.ValidateRead(limit, AuralisBridgeMaxTransferBytes - 1) == AuralisBridgeStatus::InvalidRequest);
    ++limit.FrameLimit;
    CHECK(core.ValidateRead(limit, (std::numeric_limits<uint32_t>::max)()) == AuralisBridgeStatus::InvalidRequest);
    limit.FrameLimit = (std::numeric_limits<uint32_t>::max)();
    CHECK(core.ValidateRead(limit, (std::numeric_limits<uint32_t>::max)()) == AuralisBridgeStatus::InvalidRequest);
    const auto packed = Format(192000, 6, 24, 24);
    CHECK(ring.Configure(packed.FrameBytes)); core.BeginFormat(packed);
    limit = ReadRequest(core, 0, AuralisBridgeMaxTransferBytes / packed.FrameBytes);
    CHECK(core.ValidateRead(limit, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::Ok);
    ++limit.FrameLimit;
    CHECK(core.ValidateRead(limit, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::InvalidRequest);
    auto zeroFrame = packed; zeroFrame.FrameBytes = 0; core.BeginFormat(zeroFrame);
    CHECK(core.ValidateRead(ReadRequest(core), 4) == AuralisBridgeStatus::InvalidRequest);
    core.BeginFormat(Format()); CHECK(ring.Configure(4));
    CHECK(ring.Write(source, 16) == 16);
    AuralisBridgeReadResult result;
    CHECK(core.Read(ring, ReadRequest(core), nullptr, 4, result) == AuralisBridgeStatus::InvalidRequest);
    CHECK(result.Status == AuralisBridgeStatus::InvalidRequest && result.DataBytes == 0 && ring.EndPosition() == 16);
    std::memset(output, 0xa5, sizeof(output));
    invalid = ReadRequest(core, 8); invalid.Reserved = 1;
    CHECK(core.Read(ring, invalid, output, 4, result) == AuralisBridgeStatus::InvalidRequest);
    CHECK(result.Size == sizeof(result) && result.Version == AuralisBridgeVersion && result.Cursor == ring.EndPosition() && result.DataBytes == 0);
    CHECK(result.Info.EndPosition == 16 && result.Info.Generation == core.Generation());
    CheckFilled(output, sizeof(output), 0xa5);
    core.SetRole(AuralisBridgeRoleBus, 1);
    CHECK(core.ValidateRead(ReadRequest(core), 4) == AuralisBridgeStatus::WrongRole);
}

static void TestWriteValidation()
{
    CHECK(ring.Configure(4));
    AuralisBridgeCore core;
    CHECK(core.ValidateWrite(WriteRequest(core), 4) == AuralisBridgeStatus::WrongRole);
    core.SetRole(AuralisBridgeRoleBus, 1);
    CHECK(core.ValidateWrite(WriteRequest(core), 4) == AuralisBridgeStatus::Inactive);
    core.BeginFormat(Format());
    const auto valid = WriteRequest(core);
    CHECK(core.ValidateWrite(valid, 4) == AuralisBridgeStatus::Ok);
    auto invalid = valid; invalid.Size = 0;
    CHECK(core.ValidateWrite(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; ++invalid.Version;
    CHECK(core.ValidateWrite(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; invalid.Reserved = 1;
    CHECK(core.ValidateWrite(invalid, 4) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; invalid.DataBytes = 0;
    CHECK(core.ValidateWrite(invalid, 0) == AuralisBridgeStatus::InvalidRequest);
    invalid = valid; --invalid.Generation;
    CHECK(core.ValidateWrite(invalid, 4) == AuralisBridgeStatus::GenerationChanged);
    CHECK(core.ValidateWrite(valid, 3) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateWrite(valid, 5) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateWrite(WriteRequest(core, 5), 5) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateWrite(WriteRequest(core, AuralisBridgeMaxTransferBytes), AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::Ok);
    CHECK(core.ValidateWrite(WriteRequest(core, AuralisBridgeMaxTransferBytes + 1), AuralisBridgeMaxTransferBytes + 1) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.ValidateWrite(WriteRequest(core, (std::numeric_limits<uint32_t>::max)()),
        (std::numeric_limits<uint32_t>::max)()) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.Write(ring, valid, nullptr, 4) == AuralisBridgeStatus::InvalidRequest);
    CHECK(core.Write(ring, invalid, source, 4) == AuralisBridgeStatus::GenerationChanged);
    CHECK(core.Write(ring, valid, source, 5) == AuralisBridgeStatus::InvalidRequest);
    CHECK(ring.EndPosition() == 0);
    auto zeroFrame = Format(); zeroFrame.FrameBytes = 0; core.BeginFormat(zeroFrame);
    CHECK(core.ValidateWrite(WriteRequest(core), 4) == AuralisBridgeStatus::InvalidRequest);
    core.BeginFormat(Format()); core.EndFormat();
    CHECK(core.ValidateWrite(WriteRequest(core), 4) == AuralisBridgeStatus::Inactive);
    core.SetRole(AuralisBridgeRoleInput, 1); core.BeginFormat(Format());
    CHECK(core.ValidateWrite(WriteRequest(core), 4) == AuralisBridgeStatus::WrongRole);
}

static void TestInputBytesAndCursors()
{
    AuralisBridgeCore core; core.SetRole(AuralisBridgeRoleInput, 3);
    const auto format = Format(192000, 6, 24, 24);
    CHECK(ring.Configure(format.FrameBytes)); core.BeginFormat(format);
    CHECK(ring.Write(source, 180) == 180);
    const uint64_t generation = core.Generation();
    AuralisBridgeReadResult result;
    std::memset(output, 0xa5, sizeof(output));
    CHECK(core.Read(ring, ReadRequest(core, 0, 4), output + 1, 72, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Size == sizeof(result) && result.Version == AuralisBridgeVersion && result.Status == AuralisBridgeStatus::Ok);
    CHECK(result.DataBytes == 72 && result.Cursor == 72 && std::memcmp(output + 1, source, 72) == 0);
    CHECK(output[0] == 0xa5 && output[73] == 0xa5);
    CHECK(result.Info.EndPosition == 180 && result.Info.OldestPosition == 0 && result.Info.Generation == generation);
    CHECK(std::memcmp(&result.Info.Format, &format, sizeof(format)) == 0);
    std::memset(output, 0xa5, sizeof(output));
    CHECK(core.Read(ring, ReadRequest(core, result.Cursor, 8), output, 144, result) == AuralisBridgeStatus::Ok);
    CHECK(result.DataBytes == 108 && result.Cursor == 180 && std::memcmp(output, source + 72, 108) == 0);
    CheckFilled(output + 108, 36, 0); CHECK(output[144] == 0xa5);
    CHECK(ring.Write(source + 180, 36) == 36);
    CHECK(core.Read(ring, ReadRequest(core, result.Cursor, 2), output, 36, result) == AuralisBridgeStatus::Ok);
    CHECK(result.DataBytes == 36 && result.Cursor == 216 && std::memcmp(output, source + 180, 36) == 0);
    CHECK(core.Read(ring, ReadRequest(core, 0, 1), output, 18, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Cursor == 18 && result.DataBytes == 18 && std::memcmp(output, source, 18) == 0);
    CHECK(core.Read(ring, ReadRequest(core, 3, 1), output, 18, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Cursor == 18 && std::memcmp(output, source, 18) == 0);
    CHECK(core.Read(ring, ReadRequest(core, (std::numeric_limits<uint64_t>::max)(), 1), output, 18, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Cursor == 216 && result.DataBytes == 0); CheckFilled(output, 18, 0);
    CHECK(core.Generation() == generation && ring.EndPosition() == 216);

    CHECK(ring.Configure(32)); core.BeginFormat(Format(384000, 8, 32, 32, true));
    const unsigned long written = ring.EffectiveCapacity() + 64;
    CHECK(ring.Write(source, written) == written);
    CHECK(core.Read(ring, ReadRequest(core, 0, 2), output, 64, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Info.OldestPosition == 64 && result.Info.EndPosition == written);
    CHECK(result.DataBytes == 64 && result.Cursor == 128 && std::memcmp(output, source + 64, 64) == 0);
    CHECK(core.Read(ring, ReadRequest(core, result.Cursor, 2), output, 64, result) == AuralisBridgeStatus::Ok);
    CHECK(result.Cursor == 192 && std::memcmp(output, source + 128, 64) == 0);
}

static void TestBusBytesAndGenerations()
{
    AuralisBridgeCore core; core.SetRole(AuralisBridgeRoleBus, 10);
    const auto format = Format(384000, 8, 32, 24);
    CHECK(ring.Configure(format.FrameBytes)); core.BeginFormat(format);
    const auto initial = WriteRequest(core, 96);
    CHECK(core.Write(ring, initial, source, 96) == AuralisBridgeStatus::Ok);
    CHECK(ring.EndPosition() == 96);
    unsigned long long cursor = 0;
    CHECK(ring.Read(output, 96, &cursor) == 96);
    CHECK(cursor == 96 && std::memcmp(output, source, 96) == 0);
    CHECK(core.Write(ring, WriteRequest(core, AuralisBridgeMaxTransferBytes), source + 96, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::Ok);
    CHECK(ring.Read(output, AuralisBridgeMaxTransferBytes, &cursor) == AuralisBridgeMaxTransferBytes);
    CHECK(cursor == 96 + AuralisBridgeMaxTransferBytes && std::memcmp(output, source + 96, AuralisBridgeMaxTransferBytes) == 0);
    AuralisBridgeInfo info; core.Describe(ring, info);
    CHECK(info.EndPosition == cursor && std::memcmp(&info.Format, &format, sizeof(format)) == 0);
    const uint64_t activeGeneration = core.Generation();
    core.EndFormat();
    CHECK(core.Generation() != activeGeneration && core.Generation() != 0);
    CHECK(core.Write(ring, initial, source, 96) == AuralisBridgeStatus::Inactive);
    // The adapter owns resets at the format boundary; the core never claims to reset the ring.
    CHECK(ring.Configure(4)); core.BeginFormat(Format());
    CHECK(core.Generation() != activeGeneration);
    CHECK(core.Write(ring, initial, source, 96) == AuralisBridgeStatus::GenerationChanged);
    CHECK(ring.EndPosition() == 0);
    CHECK(core.Write(ring, WriteRequest(core, 16), source + 500, 16) == AuralisBridgeStatus::Ok);
    cursor = 0; CHECK(ring.Read(output, 16, &cursor) == 16);
    CHECK(cursor == 16 && std::memcmp(output, source + 500, 16) == 0);
}

static void TestFirstAndLastExternalStreamContract()
{
    // Exercise the real gate and core independently of PortCls. Adapter integration
    // must call BeginFormat once on first open and EndFormat once on last close.
    AuralisFormatGate gate;
    AuralisBridgeCore core; core.SetRole(AuralisBridgeRoleInput, 1);
    const AuralisFormatGate::Format external = {48000, 2, 16, false};
    const uint64_t inactiveGeneration = core.Generation();
    CHECK(gate.Users() == 0 && gate.Acquire(external));
    CHECK(ring.Configure(gate.FrameBytes())); core.BeginFormat(Format());
    const uint64_t firstOpenGeneration = core.Generation();
    CHECK(firstOpenGeneration != inactiveGeneration && gate.Users() == 1);
    auto oldRequest = ReadRequest(core);
    CHECK(gate.Acquire(external) && gate.Users() == 2);
    CHECK(core.ValidateRead(oldRequest, 4) == AuralisBridgeStatus::Ok && core.Generation() == firstOpenGeneration);
    CHECK(!gate.Acquire({384000, 8, 32, true}) && gate.Users() == 2);
    CHECK(core.Generation() == firstOpenGeneration);
    gate.Release();
    CHECK(gate.Users() == 1 && core.ValidateRead(oldRequest, 4) == AuralisBridgeStatus::Ok);
    gate.Release(); core.EndFormat(); ring.Reset();
    CHECK(gate.Users() == 0 && core.Generation() != firstOpenGeneration);
    CHECK(core.ValidateRead(oldRequest, 4) == AuralisBridgeStatus::Inactive);
    CHECK(gate.Acquire({384000, 8, 32, true}));
    CHECK(ring.Configure(gate.FrameBytes())); core.BeginFormat(Format(384000, 8, 32, 32, true));
    CHECK(core.ValidateRead(oldRequest, 4) == AuralisBridgeStatus::GenerationChanged);
    AuralisBridgeReadResult result;
    CHECK(core.Read(ring, ReadRequest(core), output, 32, result) == AuralisBridgeStatus::Ok);
    CHECK(result.DataBytes == 0 && result.Cursor == 0); CheckFilled(output, 32, 0);
    CHECK(ring.Write(source + 800, 32) == 32);
    CHECK(core.Read(ring, ReadRequest(core), output, 32, result) == AuralisBridgeStatus::Ok);
    CHECK(result.DataBytes == 32 && result.Cursor == 32 && std::memcmp(output, source + 800, 32) == 0);
}

int main()
{
    for (size_t i = 0; i < sizeof(source); ++i)
        source[i] = static_cast<unsigned char>((i * 37u + i / 127u) % 251u);
    TestIdentityAndMetadata();
    TestReadValidation();
    TestWriteValidation();
    TestInputBytesAndCursors();
    TestBusBytesAndGenerations();
    TestFirstAndLastExternalStreamContract();
    std::printf("%s: bridge core ABI, role boundaries, actual PCM bytes, cursors and format generations (%lu checks, %lu failed)\n",
        failed == 0 ? "PASS" : "FAIL", checks, failed);
    return failed == 0 ? 0 : 1;
}
