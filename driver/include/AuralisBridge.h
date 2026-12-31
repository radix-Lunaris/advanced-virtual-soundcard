// SPDX-License-Identifier: MIT
// Versioned, pointer-free user/kernel PCM bridge. All positions are byte
// positions on the current format generation, not timestamps or sample frames.
#pragma once
#if defined(_KERNEL_MODE) || defined(PC_IMPLEMENTATION)
// The WDK kernel CRT intentionally does not provide stdint.h. MSVC's fixed
// width intrinsic integer types keep the same ABI as the user-mode definition.
typedef unsigned __int8 uint8_t;
typedef unsigned __int16 uint16_t;
typedef unsigned __int32 uint32_t;
typedef unsigned __int64 uint64_t;
#else
#include <stdint.h>
#endif
#include <stddef.h>
#include "PcmRingCore.h"

#define STATIC_KSPROPSETID_AuralisBridge \
    0x3a9d40ad, 0x6969, 0x4eef, 0xb3, 0x31, 0x52, 0x39, 0xd2, 0xac, 0x00, 0x0d
#ifdef DEFINE_GUIDSTRUCT
DEFINE_GUIDSTRUCT("3A9D40AD-6969-4EEF-B331-5239D2AC000D", KSPROPSETID_AuralisBridge);
#define KSPROPSETID_AuralisBridge DEFINE_GUIDNAMED(KSPROPSETID_AuralisBridge)
#endif

enum : uint32_t
{
    AuralisBridgeVersion = 1,
    AuralisBridgeQuery = 1,
    AuralisBridgeRead = 2,
    AuralisBridgeWrite = 3,
    AuralisBridgeRoleUnknown = 0,
    AuralisBridgeRoleInput = 1,
    AuralisBridgeRoleBus = 2,
    AuralisBridgeActive = 1,
    AuralisBridgeMaxTransferBytes = 65536,
    AuralisBridgeLockChunkBytes = 4096
};

enum class AuralisBridgeStatus : uint32_t
{
    Ok = 0,
    Inactive = 1,
    GenerationChanged = 2,
    WrongRole = 3,
    InvalidRequest = 4
};

#pragma pack(push, 8)
struct AuralisBridgeFormat
{
    uint32_t SampleRate;
    uint32_t Channels;
    uint32_t ContainerBits;
    uint32_t ValidBits;
    uint32_t ChannelMask;
    uint32_t FrameBytes;
    uint32_t SubformatData1;
    uint16_t SubformatData2;
    uint16_t SubformatData3;
    uint8_t SubformatData4[8];
};

struct AuralisBridgeInfo
{
    uint32_t Size;
    uint32_t Version;
    uint32_t Role;
    uint32_t Index;
    uint32_t Flags;
    uint32_t MaxTransferBytes;
    uint64_t Generation;
    uint64_t EndPosition;
    uint64_t OldestPosition;
    AuralisBridgeFormat Format;
};

// GET instance bytes immediately after KSPROPERTY. The output is a
// AuralisBridgeReadResult followed by exactly DataBytes of interleaved PCM.
struct AuralisBridgeReadRequest
{
    uint32_t Size;
    uint32_t Version;
    uint64_t Generation;
    uint64_t Cursor;
    uint32_t FrameLimit;
    uint32_t Reserved;
};

struct AuralisBridgeReadResult
{
    uint32_t Size;
    uint32_t Version;
    AuralisBridgeStatus Status;
    uint32_t DataBytes;
    uint64_t Cursor;
    AuralisBridgeInfo Info;
};

// SET property-value bytes: this header followed by DataBytes of PCM. No
// session, kernel handle, pointer, or format lease survives a property call.
struct AuralisBridgeWriteRequest
{
    uint32_t Size;
    uint32_t Version;
    uint64_t Generation;
    uint32_t DataBytes;
    uint32_t Reserved;
};
#pragma pack(pop)

static_assert(sizeof(AuralisBridgeFormat) == 40, "Bridge format ABI");
static_assert(offsetof(AuralisBridgeFormat, SubformatData1) == 24, "Bridge GUID offset");
static_assert(sizeof(AuralisBridgeInfo) == 88, "Bridge info ABI");
static_assert(offsetof(AuralisBridgeInfo, Generation) == 24, "Bridge generation offset");
static_assert(offsetof(AuralisBridgeInfo, Format) == 48, "Bridge format offset");
static_assert(sizeof(AuralisBridgeReadRequest) == 32, "Bridge read request ABI");
static_assert(sizeof(AuralisBridgeReadResult) == 112, "Bridge read result ABI");
static_assert(offsetof(AuralisBridgeReadResult, Info) == 24, "Bridge read info offset");
static_assert(sizeof(AuralisBridgeWriteRequest) == 24, "Bridge write request ABI");

// Pure state and validation shared with tests. The adapter serializes every
// operation with its PCM spinlock. It alone calls BeginFormat/EndFormat when
// the first/last actual external KS stream opens/closes. Bridge calls never
// acquire a format lease, so an engine crash cannot retain an old format.
class AuralisBridgeCore
{
public:
    AuralisBridgeCore() : m_role(0), m_index(0), m_generation(1), m_active(false), m_format{} {}

    void SetRole(uint32_t role, uint32_t index)
    {
        if ((role != AuralisBridgeRoleInput && role != AuralisBridgeRoleBus) ||
            index == 0 || index > 10) { role = 0; index = 0; }
        if (role != m_role || index != m_index)
        {
            m_role = role;
            m_index = index;
            NextGeneration();
        }
    }

    uint32_t Role() const { return m_role; }
    uint64_t Generation() const { return m_generation; }

    bool MatchesFormat(const AuralisBridgeFormat& format) const
    {
        if (!m_active || m_format.SampleRate != format.SampleRate || m_format.Channels != format.Channels ||
            m_format.ContainerBits != format.ContainerBits || m_format.ValidBits != format.ValidBits ||
            m_format.ChannelMask != format.ChannelMask || m_format.FrameBytes != format.FrameBytes ||
            m_format.SubformatData1 != format.SubformatData1 || m_format.SubformatData2 != format.SubformatData2 ||
            m_format.SubformatData3 != format.SubformatData3) return false;
        for (unsigned int i = 0; i < sizeof(format.SubformatData4); ++i)
            if (m_format.SubformatData4[i] != format.SubformatData4[i]) return false;
        return true;
    }

    void BeginFormat(const AuralisBridgeFormat& format)
    {
        m_format = format;
        m_active = true;
        NextGeneration();
    }

    void EndFormat()
    {
        m_active = false;
        m_format = {};
        NextGeneration();
    }

    void Describe(const AuralisPcmRingCore& ring, AuralisBridgeInfo& info) const
    {
        info = {};
        info.Size = sizeof(info);
        info.Version = AuralisBridgeVersion;
        info.Role = m_role;
        info.Index = m_index;
        info.Flags = m_active ? AuralisBridgeActive : 0;
        info.MaxTransferBytes = AuralisBridgeMaxTransferBytes;
        info.Generation = m_generation;
        info.EndPosition = ring.EndPosition();
        info.OldestPosition = ring.OldestPosition();
        info.Format = m_format;
    }

    AuralisBridgeStatus ValidateRead(const AuralisBridgeReadRequest& request,
                                    uint32_t capacityBytes) const
    {
        if (request.Size != sizeof(request) || request.Version != AuralisBridgeVersion ||
            request.Reserved != 0 || request.FrameLimit == 0) return AuralisBridgeStatus::InvalidRequest;
        if (m_role != AuralisBridgeRoleInput) return AuralisBridgeStatus::WrongRole;
        if (!m_active) return AuralisBridgeStatus::Inactive;
        if (request.Generation != m_generation) return AuralisBridgeStatus::GenerationChanged;
        if (m_format.FrameBytes == 0 ||
            request.FrameLimit > AuralisBridgeMaxTransferBytes / m_format.FrameBytes ||
            request.FrameLimit > capacityBytes / m_format.FrameBytes) return AuralisBridgeStatus::InvalidRequest;
        return AuralisBridgeStatus::Ok;
    }

    AuralisBridgeStatus Read(AuralisPcmRingCore& ring, const AuralisBridgeReadRequest& request,
                             uint8_t* destination, uint32_t capacityBytes,
                             AuralisBridgeReadResult& result) const
    {
        result = {};
        result.Size = sizeof(result);
        result.Version = AuralisBridgeVersion;
        result.Status = ValidateRead(request, capacityBytes);
        result.Cursor = request.Cursor;
        Describe(ring, result.Info);
        if (result.Status != AuralisBridgeStatus::Ok)
        {
            result.Cursor = result.Info.EndPosition;
            return result.Status;
        }
        if (destination == nullptr) return result.Status = AuralisBridgeStatus::InvalidRequest;
        unsigned long long cursor = request.Cursor;
        result.DataBytes = static_cast<uint32_t>(ring.Read(destination,
            request.FrameLimit * m_format.FrameBytes, &cursor));
        result.Cursor = cursor;
        return result.Status;
    }

    AuralisBridgeStatus ValidateWrite(const AuralisBridgeWriteRequest& request,
                                     uint32_t availableBytes) const
    {
        if (request.Size != sizeof(request) || request.Version != AuralisBridgeVersion ||
            request.Reserved != 0 || request.DataBytes == 0 ||
            request.DataBytes > AuralisBridgeMaxTransferBytes || request.DataBytes != availableBytes)
            return AuralisBridgeStatus::InvalidRequest;
        if (m_role != AuralisBridgeRoleBus) return AuralisBridgeStatus::WrongRole;
        if (!m_active) return AuralisBridgeStatus::Inactive;
        if (request.Generation != m_generation) return AuralisBridgeStatus::GenerationChanged;
        if (m_format.FrameBytes == 0 || request.DataBytes % m_format.FrameBytes != 0)
            return AuralisBridgeStatus::InvalidRequest;
        return AuralisBridgeStatus::Ok;
    }

    AuralisBridgeStatus Write(AuralisPcmRingCore& ring, const AuralisBridgeWriteRequest& request,
                              const uint8_t* source, uint32_t availableBytes) const
    {
        const AuralisBridgeStatus status = ValidateWrite(request, availableBytes);
        if (status != AuralisBridgeStatus::Ok) return status;
        if (source == nullptr) return AuralisBridgeStatus::InvalidRequest;
        ring.Write(source, request.DataBytes);
        return AuralisBridgeStatus::Ok;
    }

private:
    void NextGeneration() { if (++m_generation == 0) ++m_generation; }
    uint32_t m_role;
    uint32_t m_index;
    uint64_t m_generation;
    bool m_active;
    AuralisBridgeFormat m_format;
};
