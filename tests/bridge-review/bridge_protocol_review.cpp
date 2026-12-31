#include "../../driver/include/AuralisBridge.h"
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <limits>
#include <string>
#include <vector>

namespace
{
uint64_t checks = 0, failures = 0;
std::vector<std::string> failed;
void Check(bool condition, const char* name)
{
    ++checks;
    if (!condition) { ++failures; failed.emplace_back(name); std::printf("FAIL %s\n", name); }
}
AuralisBridgeFormat Format(uint32_t frameBytes)
{
    AuralisBridgeFormat format{};
    format.SampleRate = 384000; format.Channels = 8;
    format.ContainerBits = 32; format.ValidBits = 32; format.FrameBytes = frameBytes;
    format.SubformatData1 = 3; format.SubformatData3 = 0x10;
    format.SubformatData4[0] = 0x80; format.SubformatData4[3] = 0xaa;
    format.SubformatData4[5] = 0x38; format.SubformatData4[6] = 0x9b; format.SubformatData4[7] = 0x71;
    return format;
}
AuralisBridgeReadRequest ReadRequest(const AuralisBridgeCore& bridge, uint32_t frames, uint64_t cursor = 0)
{
    return { sizeof(AuralisBridgeReadRequest), AuralisBridgeVersion, bridge.Generation(), cursor, frames, 0 };
}
AuralisBridgeWriteRequest WriteRequest(const AuralisBridgeCore& bridge, uint32_t bytes)
{
    return { sizeof(AuralisBridgeWriteRequest), AuralisBridgeVersion, bridge.Generation(), bytes, 0 };
}
unsigned char Pattern(uint64_t position) { return static_cast<unsigned char>((position * 31 + 17) % 251); }
void FillPattern(std::vector<unsigned char>& data, uint64_t position)
{
    for (size_t i = 0; i < data.size(); ++i) data[i] = Pattern(position + i);
}

void ValidateReadBoundaries()
{
    for (uint32_t frameBytes = 1; frameBytes <= 32; ++frameBytes)
    {
        AuralisBridgeCore bridge; bridge.SetRole(AuralisBridgeRoleInput, 1); bridge.BeginFormat(Format(frameBytes));
        const auto maximum = AuralisBridgeMaxTransferBytes / frameBytes;
        auto request = ReadRequest(bridge, maximum);
        Check(bridge.ValidateRead(request, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::Ok, "read exact transfer bound");
        request.FrameLimit = maximum + 1;
        Check(bridge.ValidateRead(request, std::numeric_limits<uint32_t>::max()) == AuralisBridgeStatus::InvalidRequest, "read transfer bound plus one");
        request.FrameLimit = std::numeric_limits<uint32_t>::max();
        Check(bridge.ValidateRead(request, std::numeric_limits<uint32_t>::max()) == AuralisBridgeStatus::InvalidRequest, "read UINT32_MAX cannot multiply overflow");
        request.FrameLimit = 1;
        Check(bridge.ValidateRead(request, frameBytes - 1) == AuralisBridgeStatus::InvalidRequest, "read output smaller than frame");
        Check(bridge.ValidateRead(request, frameBytes) == AuralisBridgeStatus::Ok, "read output exactly one frame");
        request.FrameLimit = 0;
        Check(bridge.ValidateRead(request, AuralisBridgeMaxTransferBytes) == AuralisBridgeStatus::InvalidRequest, "read zero frames invalid");
        request = ReadRequest(bridge, 1); request.Size = 0xffffffffu;
        Check(bridge.ValidateRead(request, 32) == AuralisBridgeStatus::InvalidRequest, "read malformed size invalid");
        request = ReadRequest(bridge, 1); request.Version = 2;
        Check(bridge.ValidateRead(request, 32) == AuralisBridgeStatus::InvalidRequest, "read future version invalid");
        request = ReadRequest(bridge, 1); request.Reserved = 1;
        Check(bridge.ValidateRead(request, 32) == AuralisBridgeStatus::InvalidRequest, "read reserved nonzero invalid");
    }
}

void ValidateWriteBoundaries()
{
    for (uint32_t frameBytes = 1; frameBytes <= 32; ++frameBytes)
    {
        AuralisBridgeCore bridge; bridge.SetRole(AuralisBridgeRoleBus, 10); bridge.BeginFormat(Format(frameBytes));
        const auto maximum = (AuralisBridgeMaxTransferBytes / frameBytes) * frameBytes;
        auto request = WriteRequest(bridge, maximum);
        Check(bridge.ValidateWrite(request, maximum) == AuralisBridgeStatus::Ok, "write exact aligned transfer bound");
        request.DataBytes = 65537;
        Check(bridge.ValidateWrite(request, 65537) == AuralisBridgeStatus::InvalidRequest, "write over transfer bound invalid");
        request.DataBytes = std::numeric_limits<uint32_t>::max();
        Check(bridge.ValidateWrite(request, request.DataBytes) == AuralisBridgeStatus::InvalidRequest, "write UINT32_MAX invalid");
        request = WriteRequest(bridge, frameBytes);
        Check(bridge.ValidateWrite(request, frameBytes + 1) == AuralisBridgeStatus::InvalidRequest, "write rejects trailing length mismatch");
        Check(bridge.ValidateWrite(request, frameBytes - 1) == AuralisBridgeStatus::InvalidRequest, "write rejects truncated payload");
        request.DataBytes = 0;
        Check(bridge.ValidateWrite(request, 0) == AuralisBridgeStatus::InvalidRequest, "write zero payload invalid");
        if (frameBytes > 1)
        {
            request.DataBytes = frameBytes + 1;
            Check(bridge.ValidateWrite(request, request.DataBytes) == AuralisBridgeStatus::InvalidRequest, "write partial frame invalid");
        }
        request = WriteRequest(bridge, frameBytes); request.Size = 0;
        Check(bridge.ValidateWrite(request, frameBytes) == AuralisBridgeStatus::InvalidRequest, "write malformed size invalid");
        request = WriteRequest(bridge, frameBytes); request.Version = 2;
        Check(bridge.ValidateWrite(request, frameBytes) == AuralisBridgeStatus::InvalidRequest, "write future version invalid");
        request = WriteRequest(bridge, frameBytes); request.Reserved = 1;
        Check(bridge.ValidateWrite(request, frameBytes) == AuralisBridgeStatus::InvalidRequest, "write reserved nonzero invalid");
    }
}

void ValidateGenerationAndIsolation()
{
    AuralisPcmRingCore firstRing, secondRing;
    AuralisBridgeCore first, second;
    first.SetRole(AuralisBridgeRoleInput, 1); second.SetRole(AuralisBridgeRoleInput, 2);
    Check(firstRing.Configure(8) && secondRing.Configure(8), "independent rings configure");
    first.BeginFormat(Format(8)); second.BeginFormat(Format(8));
    std::vector<unsigned char> source(1024), output(1040, 0xee); FillPattern(source, 0);
    firstRing.Write(source.data(), static_cast<unsigned long>(source.size()));
    AuralisBridgeReadResult result{};
    auto request = ReadRequest(first, 128);
    Check(first.Read(firstRing, request, output.data() + 8, 1024, result) == AuralisBridgeStatus::Ok && result.DataBytes == 1024, "first adapter reads own PCM");
    Check(std::equal(source.begin(), source.end(), output.begin() + 8), "first adapter sample identity");
    Check(std::all_of(output.begin(), output.begin() + 8, [](auto value) { return value == 0xee; }) && std::all_of(output.end() - 8, output.end(), [](auto value) { return value == 0xee; }), "read bounded canaries intact");
    request = ReadRequest(second, 128);
    Check(second.Read(secondRing, request, output.data(), 1024, result) == AuralisBridgeStatus::Ok && result.DataBytes == 0 && result.Info.Index == 2, "second adapter never sees first adapter data");
    auto stale = ReadRequest(first, 128); const auto oldGeneration = first.Generation();
    first.EndFormat();
    Check(first.Read(firstRing, stale, output.data(), 1024, result) == AuralisBridgeStatus::Inactive && result.DataBytes == 0, "closed endpoint rejects stale read");
    Check(first.Generation() != oldGeneration && result.Info.Flags == 0 && result.Info.Format.FrameBytes == 0, "last close clears active format and advances generation");
    firstRing.Configure(32); first.BeginFormat(Format(32));
    const auto reopened = first.Generation();
    Check(reopened != oldGeneration && first.Read(firstRing, stale, output.data(), 1024, result) == AuralisBridgeStatus::GenerationChanged && result.DataBytes == 0, "reopen rejects old-format cursor lease");
    request = ReadRequest(first, 32);
    Check(first.Read(firstRing, request, output.data(), 1024, result) == AuralisBridgeStatus::Ok && result.DataBytes == 0 && result.Info.EndPosition == 0 && result.Info.Format.FrameBytes == 32, "reconfigured ring exposes no old PCM");
    auto write = WriteRequest(second, 8);
    Check(second.Write(secondRing, write, source.data(), 8) == AuralisBridgeStatus::WrongRole, "input adapter cannot accept bus writes");
    second.SetRole(AuralisBridgeRoleBus, 2);
    const auto beforeWrite = secondRing.EndPosition(); write = WriteRequest(second, 8); write.Generation--;
    Check(second.Write(secondRing, write, source.data(), 8) == AuralisBridgeStatus::GenerationChanged && secondRing.EndPosition() == beforeWrite, "stale bus write cannot modify PCM");
    write = WriteRequest(second, 8);
    Check(second.Write(secondRing, write, nullptr, 8) == AuralisBridgeStatus::InvalidRequest && secondRing.EndPosition() == beforeWrite, "null bus source cannot modify PCM");
    request = ReadRequest(second, 1);
    Check(second.Read(secondRing, request, output.data(), 8, result) == AuralisBridgeStatus::WrongRole && result.DataBytes == 0, "bus adapter cannot serve input reads");
}

void ValidateRingAgainstPositionOracle()
{
    uint32_t random = 0x75191342u;
    auto Next = [&]() { random ^= random << 13; random ^= random >> 17; random ^= random << 5; return random; };
    for (unsigned long frameBytes = 1; frameBytes <= 32; ++frameBytes)
    {
        AuralisPcmRingCore ring; Check(ring.Configure(frameBytes), "ring accepts supported frame representation");
        uint64_t position = 0, validStart = 0; unsigned long long cursor = 0;
        for (int step = 0; step < 256; ++step)
        {
            unsigned long count = (Next() % 8192u) * frameBytes;
            if ((Next() % 7) == 0)
            {
                auto accepted = ring.AdvanceGap(count); position += count; if (count != 0) validStart = position;
                Check(accepted == count && ring.EndPosition() == position, "gap advances logical producer timeline");
            }
            else
            {
                std::vector<unsigned char> source(count); FillPattern(source, position);
                Check(ring.Write(source.data(), count) == count, "ring write accepts all aligned logical bytes"); position += count;
            }
            const uint64_t retained = ring.EffectiveCapacity();
            const uint64_t oldest = std::max(validStart, position > retained ? position - retained : 0);
            Check(ring.EndPosition() == position && ring.OldestPosition() == oldest, "ring retained window follows logical timeline");
            if ((Next() % 9) == 0) cursor = std::numeric_limits<uint64_t>::max();
            else if ((Next() % 9) == 0) cursor = 1;
            const uint64_t expectedStart = std::min(std::max(static_cast<uint64_t>(cursor), oldest), position) / frameBytes * frameBytes;
            unsigned long readBytes = (Next() % 4096u) * frameBytes + frameBytes - 1;
            std::vector<unsigned char> destination(readBytes + 16, 0xa5);
            const auto copied = ring.Read(destination.data() + 8, readBytes, &cursor);
            const auto expected = static_cast<unsigned long>(std::min(position - expectedStart, static_cast<uint64_t>(readBytes - readBytes % frameBytes)));
            Check(copied == expected && cursor == expectedStart + expected && copied % frameBytes == 0, "ring reader clamps cursor and copies only complete frames");
            bool samplesMatch = true, zeroTail = true;
            for (unsigned long i = 0; i < copied; ++i) samplesMatch &= destination[i + 8] == Pattern(expectedStart + i);
            for (unsigned long i = copied; i < readBytes; ++i) zeroTail &= destination[i + 8] == 0;
            Check(samplesMatch, "ring copy matches absolute-position sample oracle");
            Check(zeroTail, "ring underrun and partial frame tail contain silence");
            Check(std::all_of(destination.begin(), destination.begin() + 8, [](auto value) { return value == 0xa5; }) && std::all_of(destination.end() - 8, destination.end(), [](auto value) { return value == 0xa5; }), "ring read never crosses requested destination");
        }
    }
}
}
int main(int argc, char** argv)
{
    ValidateReadBoundaries(); ValidateWriteBoundaries(); ValidateGenerationAndIsolation(); ValidateRingAgainstPositionOracle();
    const char* report = argc > 1 ? argv[1] : "artifacts/bridge-protocol-review.json";
    std::ofstream json(report);
    json << "{\n  \"mode\": \"pure-memory-driver-protocol-review\",\n  \"checks\": " << checks << ",\n  \"failed\": " << failures << ",\n  \"driverInstalled\": false,\n  \"audioEndpointsOpened\": false,\n  \"failureNames\": [";
    for (size_t i = 0; i < failed.size(); ++i) { if (i != 0) json << ", "; json << '"' << failed[i] << '"'; }
    json << "]\n}\n";
    std::printf("Bridge protocol review: %llu checks, %llu failed. Report: %s\n", static_cast<unsigned long long>(checks), static_cast<unsigned long long>(failures), report);
    return failures == 0 ? 0 : 1;
}
