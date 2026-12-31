// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#define NOMINMAX
#include <Windows.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>

namespace auralis {
constexpr uint32_t BridgeMagic = 0x53495241; // ARIS, little endian
constexpr uint32_t BridgeVersion = 1;
constexpr uint32_t MaxChannels = 80;
constexpr uint32_t RingFrames = 16384;
constexpr uint32_t HeaderBytes = 512;
enum class Role { Application, Native };

struct alignas(64) RingCounters {
    volatile LONG64 writePosition;
    volatile LONG64 readPosition;
    volatile LONG64 overruns;
    volatile LONG64 underruns;
    uint8_t reserved[32];
};
struct alignas(64) BridgeHeader {
    volatile LONG initState;                 // 0 empty, 1 initializing, 2 ready
    uint32_t magic, version, headerBytes;
    volatile LONG sampleRate, captureChannels, renderChannels, capacityFrames;
    volatile LONG applicationProcessId, nativeProcessId, bufferFrames, engineState;
    volatile LONG nativeState, errorCode, resetRequested, renderDiscardEpoch;
    RingCounters capture;
    RingCounters render;
    volatile LONG64 callbacks, processedFrames, heartbeatCounter, reserved1;
    uint8_t reserved2[32];
    char errorMessage[256];
};
static_assert(sizeof(BridgeHeader) == HeaderBytes, "IPC header layout changed");
static_assert(offsetof(BridgeHeader, capture) == 64 && offsetof(BridgeHeader, render) == 128);
static_assert(offsetof(BridgeHeader, callbacks) == 192 && offsetof(BridgeHeader, errorMessage) == 256);
constexpr uint64_t MappingBytes = HeaderBytes + uint64_t(RingFrames) * MaxChannels * sizeof(float) * 2;

inline bool SupportedRate(uint32_t rate) {
    switch (rate) { case 32000: case 44100: case 48000: case 64000: case 88200: case 96000:
    case 128000: case 176400: case 192000: case 256000: case 352800: case 384000: return true; default: return false; }
}
inline LONG64 AtomicRead(volatile LONG64* value) { return InterlockedCompareExchange64(value, 0, 0); }
inline bool ProcessAlive(DWORD id) {
    if (!id) return false;
    HANDLE process = OpenProcess(SYNCHRONIZE, FALSE, id);
    if (!process) return GetLastError() == ERROR_ACCESS_DENIED;
    bool alive = WaitForSingleObject(process, 0) == WAIT_TIMEOUT;
    CloseHandle(process); return alive;
}

// SPSC only: each direction has exactly one process-owned producer and consumer.
class Bridge {
    HANDLE mapping_ = nullptr;
    BridgeHeader* header_ = nullptr;
    Role role_ = Role::Application;
    bool claimed_ = false;
    uint32_t captureChannels_ = 0, renderChannels_ = 0;
    LONG renderDiscardEpoch_ = 0;
    float* CaptureData() const { return reinterpret_cast<float*>(reinterpret_cast<uint8_t*>(header_) + HeaderBytes); }
    float* RenderData() const { return CaptureData() + uint64_t(RingFrames) * MaxChannels; }

    static uint32_t Write(RingCounters& ring, float* data, uint32_t channels, const float* source, uint32_t frames) {
        if (!source || !channels || channels > MaxChannels) return 0;
        LONG64 write = AtomicRead(&ring.writePosition), read = AtomicRead(&ring.readPosition);
        if (read < 0 || write < read || write > INT64_MAX - RingFrames || write - read > RingFrames) return 0;
        uint64_t queued = write >= read ? uint64_t(write - read) : RingFrames;
        uint32_t count = std::min(frames, RingFrames - uint32_t(std::min<uint64_t>(queued, RingFrames)));
        for (uint32_t frame = 0; frame < count; ++frame) {
            float* target = data + (uint64_t(write + frame) % RingFrames) * channels;
            const float* input = source + uint64_t(frame) * channels;
            for (uint32_t channel = 0; channel < channels; ++channel) target[channel] = std::isfinite(input[channel]) ? input[channel] : 0.0f;
        }
        InterlockedExchange64(&ring.writePosition, write + count);
        if (count < frames) InterlockedAdd64(&ring.overruns, frames - count);
        return count;
    }
    static uint32_t Read(RingCounters& ring, float* data, uint32_t channels, float* target, uint32_t frames) {
        if (!target || !channels || channels > MaxChannels) return 0;
        LONG64 write = AtomicRead(&ring.writePosition), read = AtomicRead(&ring.readPosition);
        if (read < 0 || write < read || write > INT64_MAX - RingFrames || write - read > RingFrames) { std::memset(target, 0, uint64_t(frames) * channels * sizeof(float)); return 0; }
        uint64_t queued = write >= read ? uint64_t(write - read) : 0;
        uint32_t count = std::min(frames, uint32_t(std::min<uint64_t>(queued, RingFrames)));
        for (uint32_t frame = 0; frame < count; ++frame)
            std::memcpy(target + uint64_t(frame) * channels, data + (uint64_t(read + frame) % RingFrames) * channels, channels * sizeof(float));
        if (count < frames) std::memset(target + uint64_t(count) * channels, 0, uint64_t(frames - count) * channels * sizeof(float));
        InterlockedExchange64(&ring.readPosition, read + count);
        if (count < frames) InterlockedAdd64(&ring.underruns, frames - count);
        return count;
    }
    bool Claim(volatile LONG& slot, std::string& error) {
        LONG processId = static_cast<LONG>(GetCurrentProcessId());
        for (int attempt = 0; attempt < 4; ++attempt) {
            LONG previous = InterlockedCompareExchange(&slot, 0, 0);
            if (previous && ProcessAlive(DWORD(previous))) { error = "The bridge already has an active process for this role."; return false; }
            if (InterlockedCompareExchange(&slot, processId, previous) == previous) return true;
        }
        error = "Another process is claiming the audio bridge."; return false;
    }
public:
    Bridge() = default;
    Bridge(const Bridge&) = delete;
    Bridge& operator=(const Bridge&) = delete;
    ~Bridge() { Close(); }
    BridgeHeader* header() const { return header_; }

    bool Open(const wchar_t* name, uint32_t rate, uint32_t captureChannels, uint32_t renderChannels,
              uint32_t blockFrames, Role role, std::string& error, bool useExistingFormat = false) {
        Close();
        if (!SupportedRate(rate) || captureChannels > MaxChannels || renderChannels > MaxChannels || !(captureChannels + renderChannels) ||
            blockFrames < 32 || blockFrames > 8192 || !name || wcsncmp(name, L"Local\\Auralis.", 14) != 0) {
            error = "Invalid ASIO bridge format or mapping name."; return false;
        }
        role_ = role;
        mapping_ = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, DWORD(MappingBytes >> 32), DWORD(MappingBytes), name);
        if (!mapping_) { error = "CreateFileMapping failed: " + std::to_string(GetLastError()); return false; }
        header_ = static_cast<BridgeHeader*>(MapViewOfFile(mapping_, FILE_MAP_ALL_ACCESS, 0, 0, MappingBytes));
        if (!header_) { error = "MapViewOfFile failed: " + std::to_string(GetLastError()); Close(); return false; }
        LONG initialized = InterlockedCompareExchange(&header_->initState, 1, 0);
        if (initialized == 0) {
            header_->magic = BridgeMagic; header_->version = BridgeVersion; header_->headerBytes = HeaderBytes;
            header_->sampleRate = LONG(rate); header_->captureChannels = LONG(captureChannels); header_->renderChannels = LONG(renderChannels);
            header_->capacityFrames = RingFrames; header_->bufferFrames = LONG(blockFrames);
            InterlockedExchange(&header_->initState, 2);
        } else {
            uint64_t until = GetTickCount64() + 2000;
            while (InterlockedCompareExchange(&header_->initState, 0, 0) != 2 && GetTickCount64() < until) Sleep(1);
        }
        uint64_t gateUntil = GetTickCount64() + 2000;
        while (InterlockedCompareExchange(&header_->initState, 1, 2) != 2) {
            if (GetTickCount64() >= gateUntil) { error = "The bridge initialization gate timed out."; Close(); return false; }
            Sleep(1);
        }
        if (header_->magic != BridgeMagic || header_->version != BridgeVersion || header_->headerBytes != HeaderBytes ||
            !SupportedRate(header_->sampleRate) || header_->captureChannels < 0 || header_->captureChannels > LONG(MaxChannels) ||
            header_->renderChannels < 0 || header_->renderChannels > LONG(MaxChannels) || !(header_->captureChannels + header_->renderChannels) || header_->capacityFrames != RingFrames) {
            InterlockedExchange(&header_->initState, 2);
            error = "Incompatible or incomplete shared audio bridge."; Close(); return false;
        }
        if (!useExistingFormat && (uint32_t(header_->sampleRate) != rate || uint32_t(header_->captureChannels) != captureChannels || uint32_t(header_->renderChannels) != renderChannels)) {
            if (ProcessAlive(DWORD(header_->applicationProcessId)) || ProcessAlive(DWORD(header_->nativeProcessId))) {
                InterlockedExchange(&header_->initState, 2);
                error = "An active bridge uses a different format; stop both applications before changing it."; Close(); return false;
            }
            // No live clients remain. Reset under the initialization gate before claiming a role.
            std::memset(&header_->capture, 0, sizeof(RingCounters) * 2);
            header_->applicationProcessId = header_->nativeProcessId = 0;
            header_->sampleRate = LONG(rate); header_->captureChannels = LONG(captureChannels); header_->renderChannels = LONG(renderChannels); header_->bufferFrames = LONG(blockFrames);
            header_->nativeState = header_->engineState = 0; header_->errorMessage[0] = 0;
        }
        volatile LONG& slot = role == Role::Application ? header_->applicationProcessId : header_->nativeProcessId;
        if (!Claim(slot, error)) { InterlockedExchange(&header_->initState, 2); Close(); return false; }
        claimed_ = true;
        captureChannels_ = uint32_t(header_->captureChannels); renderChannels_ = uint32_t(header_->renderChannels);
        renderDiscardEpoch_ = header_->renderDiscardEpoch;
        InterlockedExchange(&header_->initState, 2);
        return true;
    }

    uint32_t WriteCapture(const float* source, uint32_t frames) { return header_ ? Write(header_->capture, CaptureData(), captureChannels_, source, frames) : 0; }
    uint32_t ReadCapture(float* target, uint32_t frames) { return header_ ? Read(header_->capture, CaptureData(), captureChannels_, target, frames) : 0; }
    uint32_t WriteRender(const float* source, uint32_t frames) { return header_ ? Write(header_->render, RenderData(), renderChannels_, source, frames) : 0; }
    uint32_t ReadRender(float* target, uint32_t frames) {
        if (!header_) return 0;
        LONG epoch = InterlockedCompareExchange(&header_->renderDiscardEpoch, 0, 0);
        if (epoch != renderDiscardEpoch_) { DiscardRenderBacklog(); renderDiscardEpoch_ = epoch; }
        return Read(header_->render, RenderData(), renderChannels_, target, frames);
    }
    // Only the render consumer calls this while its worker is stopped.
    void DiscardRenderBacklog() { if (header_) InterlockedExchange64(&header_->render.readPosition, AtomicRead(&header_->render.writePosition)); }
    bool SetSampleRate(uint32_t rate) {
        if (!header_ || !SupportedRate(rate) || InterlockedCompareExchange(&header_->initState, 1, 2) != 2) return false;
        if (header_->engineState || header_->nativeState == 2) { InterlockedExchange(&header_->initState, 2); return false; }
        header_->sampleRate = LONG(rate);
        InterlockedExchange64(&header_->capture.readPosition, AtomicRead(&header_->capture.writePosition));
        InterlockedExchange64(&header_->render.readPosition, AtomicRead(&header_->render.writePosition));
        InterlockedExchange(&header_->initState, 2);
        return true;
    }
    void SetError(LONG errorCode, const std::string& message) {
        if (!header_) return;
        strncpy_s(header_->errorMessage, message.c_str(), _TRUNCATE);
        InterlockedExchange(&header_->errorCode, errorCode); InterlockedExchange(&header_->nativeState, 3);
    }
    void Close() {
        if (header_) {
            if (claimed_) {
                volatile LONG& slot = role_ == Role::Application ? header_->applicationProcessId : header_->nativeProcessId;
                InterlockedCompareExchange(&slot, 0, LONG(GetCurrentProcessId()));
                if (role_ == Role::Native) { if (header_->nativeState != 3) InterlockedExchange(&header_->nativeState, 0); }
                else InterlockedExchange(&header_->engineState, 0);
            }
            UnmapViewOfFile(header_); header_ = nullptr;
        }
        if (mapping_) { CloseHandle(mapping_); mapping_ = nullptr; }
        claimed_ = false;
    }
};
}
