// SPDX-License-Identifier: GPL-3.0-only
// ASIO SDK interface headers retain Steinberg's separate dual-license notice.
#define WIN32_LEAN_AND_MEAN
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <objbase.h>
#include <avrt.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <mutex>
#include <new>
#include <string>
#include <vector>
#include "iasiodrv.h"
#include "../common/Bridge.h"

namespace {
constexpr GUID DriverId{0x718fa5d8, 0x2f81, 0x4cc4, {0x96, 0x8c, 0xf5, 0xb4, 0xc1, 0x80, 0xd7, 0x7d}};
constexpr wchar_t DriverIdText[] = L"{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}";
constexpr wchar_t RegistryClass[] = L"SOFTWARE\\Classes\\CLSID\\{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}";
constexpr wchar_t RegistryServer[] = L"SOFTWARE\\Classes\\CLSID\\{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}\\InprocServer32";
constexpr wchar_t RegistryDriver[] = L"SOFTWARE\\ASIO\\Auralis Virtual Audio";
constexpr wchar_t MappingName[] = L"Local\\Auralis.VirtualAsio.v1";
constexpr unsigned MaximumChannels = 80;
constexpr ASIOInt32 MinimumFrames = 128, MaximumFrames = 4096;
HMODULE Module = nullptr;
std::atomic<long> ObjectCount{0}, ServerLocks{0};
std::atomic<bool> InstanceInUse{false};

bool ValidRate(double rate) noexcept {
    return std::isfinite(rate) && rate >= 32000 && rate <= 384000 &&
        std::floor(rate) == rate && auralis::SupportedRate(static_cast<std::uint32_t>(rate));
}
ASIOSamples Samples(std::uint64_t value) noexcept {
    return {static_cast<ASIOUInt32>(value >> 32), static_cast<ASIOUInt32>(value)};
}
ASIOTimeStamp Timestamp(std::uint64_t value) noexcept {
    return {static_cast<ASIOUInt32>(value >> 32), static_cast<ASIOUInt32>(value)};
}
std::uint64_t NanoTime() noexcept {
    LARGE_INTEGER now{}, frequency{};
    QueryPerformanceCounter(&now); QueryPerformanceFrequency(&frequency);
    return static_cast<std::uint64_t>(static_cast<double>(now.QuadPart) * (1000000000.0 / frequency.QuadPart));
}
// This gate is used only on the control thread. No audio callback waits for it.
class FormatGate final {
public:
    explicit FormatGate(auralis::BridgeHeader* header) noexcept : header_(header) {
        if (!header_) return;
        const auto until = GetTickCount64() + 2000;
        while (InterlockedCompareExchange(&header_->initState, 1, 2) != 2) {
            if (GetTickCount64() >= until) return;
            Sleep(1);
        }
        locked_ = true;
    }
    ~FormatGate() { if (locked_) InterlockedExchange(&header_->initState, 2); }
    explicit operator bool() const noexcept { return locked_; }
private:
    auralis::BridgeHeader* header_;
    bool locked_ = false;
};

class VirtualDriver final : public IASIO {
public:
    VirtualDriver() { ++ObjectCount; }
    ~VirtualDriver() {
        StopWorker(); bridge_.Close();
        if (ownsInstance_) InstanceInUse.store(false);
        --ObjectCount;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** object) override {
        if (!object) return E_POINTER;
        *object = nullptr;
        if (!IsEqualIID(iid, IID_IUnknown) && !IsEqualIID(iid, DriverId)) return E_NOINTERFACE;
        *object = static_cast<IASIO*>(this); AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++references_); }
    ULONG STDMETHODCALLTYPE Release() override {
        const auto remaining = --references_;
        if (!remaining) delete this;
        return static_cast<ULONG>(remaining);
    }
    ASIOBool init(void*) override {
        std::lock_guard lock(control_);
        if (initialized_) return ASIOTrue;
        bool expected = false;
        if (!InstanceInUse.compare_exchange_strong(expected, true)) {
            SetError("The Auralis virtual interface is already open in this process."); return ASIOFalse;
        }
        ownsInstance_ = true;
        std::string error;
        if (!bridge_.Open(MappingName, 48000, 6, 6, 256, auralis::Role::Native, error, true) || !AdoptFormat()) {
            if (!error.empty()) SetError(error.c_str());
            bridge_.Close(); InstanceInUse.store(false); ownsInstance_ = false; return ASIOFalse;
        }
        bridge_.header()->errorMessage[0] = 0;
        InterlockedExchange(&bridge_.header()->errorCode, 0);
        InterlockedExchange(&bridge_.header()->nativeState, 1);
        initialized_ = true; SetError("No error."); return ASIOTrue;
    }
    void getDriverName(char* name) override { if (name) strcpy_s(name, kASIODriverNameLength, "Auralis Virtual Audio"); }
    ASIOInt32 getDriverVersion() override { return 100; }
    void getErrorMessage(char* message) override {
        if (message) { std::lock_guard lock(errorLock_); strcpy_s(message, kASIOErrorMessageLength, lastError_); }
    }
    ASIOError start() override {
        std::lock_guard lock(control_);
        if (!initialized_ || channels_.empty()) return ASE_InvalidMode;
        if (running_.load()) return ASE_OK;
        if (thread_) StopWorker();
        stop_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        timer_ = CreateWaitableTimerExW(nullptr, nullptr, 2, TIMER_MODIFY_STATE | SYNCHRONIZE);
        if (!stop_ || !timer_) { CloseWorkerHandles(); SetError("Cannot create the high resolution audio timing objects."); return ASE_HWMalfunction; }
        FormatGate format(bridge_.header());
        if (!format || !SameFormat()) {
            CloseWorkerHandles(); SetError("Auralis format is busy or changed. Re-open this interface before starting."); return ASE_InvalidMode;
        }
        position_.store(0); nanoseconds_.store(NanoTime());
        bridge_.DiscardRenderBacklog();
        for (auto& channel : channels_) std::fill(channel.samples.begin(), channel.samples.end(), 0.0f);
        bridge_.header()->errorMessage[0] = 0;
        InterlockedExchange(&bridge_.header()->errorCode, 0);
        InterlockedExchange(&bridge_.header()->nativeState, 2);
        running_.store(true);
        thread_ = CreateThread(nullptr, 0, WorkerEntry, this, 0, &threadId_);
        if (!thread_) {
            running_.store(false); InterlockedExchange(&bridge_.header()->nativeState, 1);
            CloseWorkerHandles(); SetError("Cannot create the audio callback thread."); return ASE_HWMalfunction;
        }
        return ASE_OK;
    }
    ASIOError stop() override {
        if (GetCurrentThreadId() == threadId_ && running_.load()) return ASE_InvalidMode;
        std::lock_guard lock(control_); StopWorker(); return ASE_OK;
    }
    ASIOError getChannels(ASIOInt32* input, ASIOInt32* output) override {
        if (!input || !output) return ASE_InvalidParameter;
        *input = static_cast<ASIOInt32>(inputChannels_); *output = static_cast<ASIOInt32>(outputChannels_);
        return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError getLatencies(ASIOInt32* input, ASIOInt32* output) override {
        if (!input || !output) return ASE_InvalidParameter;
        // Nominal double-buffer handoff. External mixer queue and physical device
        // latency are additional; this is not a measured end-to-end latency.
        *input = blockFrames_ * 2; *output = blockFrames_ * 2; return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError getBufferSize(ASIOInt32* minimum, ASIOInt32* maximum, ASIOInt32* preferred, ASIOInt32* granularity) override {
        if (!minimum || !maximum || !preferred || !granularity) return ASE_InvalidParameter;
        *minimum = MinimumFrames; *maximum = MaximumFrames; *preferred = blockFrames_; *granularity = -1;
        return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError canSampleRate(ASIOSampleRate rate) override { return ValidRate(rate) ? ASE_OK : ASE_NoClock; }
    ASIOError getSampleRate(ASIOSampleRate* rate) override {
        if (!rate) return ASE_InvalidParameter;
        *rate = sampleRate_; return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError setSampleRate(ASIOSampleRate rate) override {
        if (!ValidRate(rate)) return ASE_NoClock;
        std::lock_guard lock(control_);
        if (!initialized_) return ASE_NotPresent;
        if (rate == sampleRate_) return ASE_OK;
        if (running_.load() || !bridge_.SetSampleRate(static_cast<std::uint32_t>(rate))) {
            SetError("Stop the Auralis engine and virtual interface before changing sample rate."); return ASE_InvalidMode;
        }
        sampleRate_ = rate; return ASE_OK;
    }
    ASIOError getClockSources(ASIOClockSource* clocks, ASIOInt32* count) override {
        if (!count || *count < 1 || !clocks) return ASE_InvalidParameter;
        clocks[0] = {}; clocks[0].index = 0; clocks[0].associatedChannel = -1;
        clocks[0].associatedGroup = -1; clocks[0].isCurrentSource = ASIOTrue;
        strcpy_s(clocks[0].name, "Auralis software clock"); *count = 1;
        return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError setClockSource(ASIOInt32 reference) override { return reference == 0 ? ASE_OK : ASE_InvalidParameter; }
    ASIOError getSamplePosition(ASIOSamples* position, ASIOTimeStamp* time) override {
        if (!position || !time) return ASE_InvalidParameter;
        *position = Samples(position_.load()); *time = Timestamp(nanoseconds_.load());
        return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError getChannelInfo(ASIOChannelInfo* info) override {
        if (!info || info->channel < 0) return ASE_InvalidParameter;
        const auto limit = info->isInput ? inputChannels_ : outputChannels_;
        if (static_cast<unsigned>(info->channel) >= limit) return ASE_InvalidParameter;
        info->isActive = ASIOFalse;
        for (const auto& active : channels_) if (active.input == !!info->isInput && active.number == info->channel) info->isActive = ASIOTrue;
        info->channelGroup = info->channel / 8; info->type = ASIOSTFloat32LSB;
        sprintf_s(info->name, "%s %02d", info->isInput ? "Auralis bus" : "Auralis input", info->channel + 1);
        return initialized_ ? ASE_OK : ASE_NotPresent;
    }
    ASIOError createBuffers(ASIOBufferInfo* infos, ASIOInt32 count, ASIOInt32 frames, ASIOCallbacks* callbacks) override {
        if (!infos || !callbacks || count < 1 || count > static_cast<ASIOInt32>(MaximumChannels * 2) ||
            frames < MinimumFrames || frames > MaximumFrames || (frames & (frames - 1)) != 0 ||
            (!callbacks->bufferSwitch && !callbacks->bufferSwitchTimeInfo)) return ASE_InvalidParameter;
        std::lock_guard lock(control_);
        if (!initialized_ || running_.load() || !channels_.empty()) return ASE_InvalidMode;
        bool selected[2][MaximumChannels]{};
        for (ASIOInt32 i = 0; i < count; ++i) {
            const auto direction = infos[i].isInput ? 1u : 0u;
            const auto limit = infos[i].isInput ? inputChannels_ : outputChannels_;
            if (infos[i].channelNum < 0 || static_cast<unsigned>(infos[i].channelNum) >= limit || selected[direction][infos[i].channelNum]) return ASE_InvalidParameter;
            selected[direction][infos[i].channelNum] = true;
        }
        try {
            std::vector<ChannelBuffer> channels; channels.reserve(static_cast<std::size_t>(count));
            for (ASIOInt32 i = 0; i < count; ++i) {
                ChannelBuffer channel; channel.input = !!infos[i].isInput; channel.number = infos[i].channelNum;
                channel.samples.resize(static_cast<std::size_t>(frames) * 2); channels.push_back(std::move(channel));
            }
            captureScratch_.assign(static_cast<std::size_t>(frames) * outputChannels_, 0.0f);
            renderScratch_.assign(static_cast<std::size_t>(frames) * inputChannels_, 0.0f);
            channels_ = std::move(channels); callbacks_ = *callbacks; blockFrames_ = frames;
            timeInfoMode_ = callbacks_.bufferSwitchTimeInfo && callbacks_.asioMessage && callbacks_.asioMessage(kAsioSupportsTimeInfo, 0, nullptr, nullptr) == 1;
            if (!timeInfoMode_ && !callbacks_.bufferSwitch) { channels_.clear(); return ASE_InvalidParameter; }
            for (ASIOInt32 i = 0; i < count; ++i) { infos[i].buffers[0] = channels_[i].samples.data(); infos[i].buffers[1] = channels_[i].samples.data() + frames; }
            return ASE_OK;
        } catch (const std::bad_alloc&) { channels_.clear(); return ASE_NoMemory; }
    }
    ASIOError disposeBuffers() override {
        if (GetCurrentThreadId() == threadId_ && running_.load()) return ASE_InvalidMode;
        std::lock_guard lock(control_); StopWorker(); channels_.clear(); captureScratch_.clear(); renderScratch_.clear(); callbacks_ = {}; return ASE_OK;
    }
    ASIOError controlPanel() override { return ASE_NotPresent; }
    ASIOError future(ASIOInt32 selector, void* option) override {
        if (selector == kAsioCanTimeInfo) return ASE_SUCCESS;
        if (selector == kAsioGetInternalBufferSamples) {
            if (!option) return ASE_InvalidParameter;
            auto* info = static_cast<ASIOInternalBufferInfo*>(option); info->inputSamples = blockFrames_; info->outputSamples = blockFrames_; return ASE_SUCCESS;
        }
        return ASE_NotPresent;
    }
    ASIOError outputReady() override { return ASE_NotPresent; }
private:
    struct ChannelBuffer { bool input = false; ASIOInt32 number = 0; std::vector<float> samples; };
    void SetError(const char* message) noexcept {
        std::lock_guard lock(errorLock_); strncpy_s(lastError_, message ? message : "Unknown error.", _TRUNCATE);
    }
    void SetRuntimeError(const char* message) noexcept {
        SetError(message);
        if (auto* header = bridge_.header()) {
            strncpy_s(header->errorMessage, message, _TRUNCATE);
            InterlockedExchange(&header->errorCode, ASE_HWMalfunction);
            InterlockedExchange(&header->nativeState, 3);
        }
    }
    bool AdoptFormat() {
        const auto* header = bridge_.header(); if (!header) return false;
        sampleRate_ = header->sampleRate; inputChannels_ = static_cast<unsigned>(header->renderChannels); outputChannels_ = static_cast<unsigned>(header->captureChannels);
        const auto preferred = static_cast<ASIOInt32>(header->bufferFrames);
        blockFrames_ = preferred >= MinimumFrames && preferred <= MaximumFrames && (preferred & (preferred - 1)) == 0 ? preferred : 256;
        if (!ValidRate(sampleRate_) || !inputChannels_ || inputChannels_ > MaximumChannels || !outputChannels_ || outputChannels_ > MaximumChannels) {
            SetError("Invalid Auralis shared-memory format."); return false;
        }
        return true;
    }
    bool SameFormat() const noexcept {
        const auto* header = bridge_.header();
        return header && header->sampleRate == sampleRate_ && static_cast<unsigned>(header->renderChannels) == inputChannels_ && static_cast<unsigned>(header->captureChannels) == outputChannels_;
    }
    static DWORD WINAPI WorkerEntry(void* object) noexcept { static_cast<VirtualDriver*>(object)->Run(); return 0; }
    void Run() noexcept {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
        DWORD taskIndex = 0; const auto mmcss = AvSetMmThreadCharacteristicsW(L"Pro Audio", &taskIndex);
        LARGE_INTEGER frequency{}, anchor{}; QueryPerformanceFrequency(&frequency); QueryPerformanceCounter(&anchor);
        std::uint64_t tick = 0; ASIOInt32 index = 0;
        while (running_.load() && WaitForSingleObject(stop_, 0) != WAIT_OBJECT_0) {
            if (!SameFormat()) { SetRuntimeError("Auralis format changed while this interface was running."); break; }
            std::fill(captureScratch_.begin(), captureScratch_.end(), 0.0f);
            // Consume the preceding callback's half so deferred host processing
            // gets a complete period. No assumptions about callback immediacy.
            const auto playbackHalf = static_cast<std::size_t>(index ^ 1) * blockFrames_;
            for (const auto& channel : channels_) if (!channel.input) {
                for (ASIOInt32 frame = 0; frame < blockFrames_; ++frame) {
                    const float value = channel.samples[playbackHalf + frame];
                    captureScratch_[static_cast<std::size_t>(frame) * outputChannels_ + channel.number] = std::isfinite(value) ? value : 0.0f;
                }
            }
            bridge_.WriteCapture(captureScratch_.data(), static_cast<std::uint32_t>(blockFrames_));
            bridge_.ReadRender(renderScratch_.data(), static_cast<std::uint32_t>(blockFrames_));
            for (auto& channel : channels_) if (channel.input) {
                auto* destination = channel.samples.data() + static_cast<std::size_t>(index) * blockFrames_;
                for (ASIOInt32 frame = 0; frame < blockFrames_; ++frame) {
                    const float value = renderScratch_[static_cast<std::size_t>(frame) * inputChannels_ + channel.number];
                    destination[frame] = std::isfinite(value) ? value : 0.0f;
                }
            }
            const auto position = static_cast<std::uint64_t>(tick) * blockFrames_;
            const auto time = NanoTime(); position_.store(position); nanoseconds_.store(time);
            if (timeInfoMode_) {
                ASIOTime info{}; info.timeInfo.speed = 1.0; info.timeInfo.systemTime = Timestamp(time);
                info.timeInfo.samplePosition = Samples(position); info.timeInfo.sampleRate = sampleRate_;
                info.timeInfo.flags = kSystemTimeValid | kSamplePositionValid | kSampleRateValid | kSpeedValid;
                callbacks_.bufferSwitchTimeInfo(&info, index, ASIOTrue);
            } else callbacks_.bufferSwitch(index, ASIOTrue);
            InterlockedIncrement64(&bridge_.header()->callbacks);
            InterlockedAdd64(&bridge_.header()->processedFrames, blockFrames_);
            InterlockedIncrement64(&bridge_.header()->heartbeatCounter);
            index ^= 1; ++tick;
            LARGE_INTEGER now{}; QueryPerformanceCounter(&now);
            const double nextTicks = static_cast<double>(anchor.QuadPart) + static_cast<double>(tick) * blockFrames_ * frequency.QuadPart / sampleRate_;
            const double remaining = nextTicks - static_cast<double>(now.QuadPart);
            if (remaining <= 0) {
                if (-remaining > blockFrames_ * static_cast<double>(frequency.QuadPart) / sampleRate_) {
                    anchor.QuadPart = now.QuadPart - static_cast<LONGLONG>(static_cast<double>(tick) * blockFrames_ * frequency.QuadPart / sampleRate_);
                    if (callbacks_.asioMessage) callbacks_.asioMessage(kAsioOverload, 0, nullptr, nullptr);
                }
                continue;
            }
            LARGE_INTEGER due{}; due.QuadPart = -std::max<LONGLONG>(1, static_cast<LONGLONG>(remaining * 10000000.0 / frequency.QuadPart));
            if (!SetWaitableTimer(timer_, &due, 0, nullptr, nullptr, FALSE)) { SetRuntimeError("The virtual audio timer failed."); break; }
            HANDLE waits[] {stop_, timer_}; const auto wait = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
            if (wait == WAIT_OBJECT_0) break;
            if (wait != WAIT_OBJECT_0 + 1) { SetRuntimeError("The virtual audio timing wait failed."); break; }
        }
        running_.store(false);
        if (bridge_.header() && bridge_.header()->nativeState != 3) InterlockedExchange(&bridge_.header()->nativeState, 1);
        if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
    }
    void StopWorker() noexcept {
        running_.store(false); if (stop_) SetEvent(stop_);
        if (thread_) {
            if (GetCurrentThreadId() != threadId_) WaitForSingleObject(thread_, INFINITE);
            CloseHandle(thread_); thread_ = nullptr; threadId_ = 0;
        }
        CloseWorkerHandles();
        if (bridge_.header()) InterlockedExchange(&bridge_.header()->nativeState, 1);
    }
    void CloseWorkerHandles() noexcept {
        if (timer_) { CancelWaitableTimer(timer_); CloseHandle(timer_); timer_ = nullptr; }
        if (stop_) { CloseHandle(stop_); stop_ = nullptr; }
    }
    std::atomic<long> references_{1};
    std::mutex control_, errorLock_;
    char lastError_[kASIOErrorMessageLength] = "Not initialized.";
    auralis::Bridge bridge_;
    bool initialized_ = false, ownsInstance_ = false, timeInfoMode_ = false;
    std::atomic<bool> running_{false};
    unsigned inputChannels_ = 6, outputChannels_ = 6;
    double sampleRate_ = 48000;
    ASIOInt32 blockFrames_ = 256;
    ASIOCallbacks callbacks_{};
    std::vector<ChannelBuffer> channels_;
    std::vector<float> captureScratch_, renderScratch_;
    std::atomic<std::uint64_t> position_{0}, nanoseconds_{0};
    HANDLE thread_ = nullptr, stop_ = nullptr, timer_ = nullptr;
    DWORD threadId_ = 0;
};

class DriverFactory final : public IClassFactory {
public:
    DriverFactory() { ++ObjectCount; } ~DriverFactory() { --ObjectCount; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** object) override {
        if (!object) return E_POINTER; *object = nullptr;
        if (!IsEqualIID(iid, IID_IUnknown) && !IsEqualIID(iid, IID_IClassFactory)) return E_NOINTERFACE;
        *object = static_cast<IClassFactory*>(this); AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++references_); }
    ULONG STDMETHODCALLTYPE Release() override { const auto remaining = --references_; if (!remaining) delete this; return static_cast<ULONG>(remaining); }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** object) override {
        if (!object) return E_POINTER; *object = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* driver = new(std::nothrow) VirtualDriver(); if (!driver) return E_OUTOFMEMORY;
        const auto result = driver->QueryInterface(iid, object); driver->Release(); return result;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override {
        if (lock) ++ServerLocks;
        else { long value = ServerLocks.load(); while (value > 0 && !ServerLocks.compare_exchange_weak(value, value - 1)) {} }
        return S_OK;
    }
private: std::atomic<long> references_{1};
};
std::wstring ModulePath() {
    std::wstring path(32768, L'\0'); const auto length = GetModuleFileNameW(Module, path.data(), static_cast<DWORD>(path.size()));
    if (!length || length >= path.size()) return {}; path.resize(length); return path;
}
std::wstring RegistryValue(const wchar_t* path, const wchar_t* name) {
    DWORD bytes = 0;
    if (RegGetValueW(HKEY_LOCAL_MACHINE, path, name, RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, nullptr, &bytes) != ERROR_SUCCESS || bytes > 65536) return {};
    std::wstring value(bytes / sizeof(wchar_t), L'\0');
    if (RegGetValueW(HKEY_LOCAL_MACHINE, path, name, RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, value.data(), &bytes) != ERROR_SUCCESS) return {};
    while (!value.empty() && value.back() == L'\0') value.pop_back(); return value;
}
bool SamePath(const std::wstring& left, const std::wstring& right) {
    return !left.empty() && !right.empty() && CompareStringOrdinal(left.c_str(), -1, right.c_str(), -1, TRUE) == CSTR_EQUAL;
}
LSTATUS WriteValue(HKEY key, const wchar_t* name, const wchar_t* value) {
    return RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value), static_cast<DWORD>((std::wcslen(value) + 1) * sizeof(wchar_t)));
}
}

extern "C" BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) { Module = module; DisableThreadLibraryCalls(module); } return TRUE;
}
extern "C" HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID clsid, REFIID iid, void** object) {
    if (!object) return E_POINTER; *object = nullptr;
    if (!IsEqualCLSID(clsid, DriverId)) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new(std::nothrow) DriverFactory(); if (!factory) return E_OUTOFMEMORY;
    const auto result = factory->QueryInterface(iid, object); factory->Release(); return result;
}
extern "C" HRESULT STDAPICALLTYPE DllCanUnloadNow() { return ObjectCount.load() == 0 && ServerLocks.load() == 0 ? S_OK : S_FALSE; }
extern "C" HRESULT STDAPICALLTYPE DllRegisterServer() {
    const auto path = ModulePath(); if (path.empty()) return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
    const auto existingPath = RegistryValue(RegistryServer, nullptr), existingId = RegistryValue(RegistryDriver, L"CLSID");
    if ((!existingPath.empty() && !SamePath(existingPath, path)) || (!existingId.empty() && !SamePath(existingId, DriverIdText))) return HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS);
    HKEY classKey = nullptr, serverKey = nullptr, driverKey = nullptr;
    DWORD classDisposition = 0, driverDisposition = 0;
    LSTATUS result = RegCreateKeyExW(HKEY_LOCAL_MACHINE, RegistryClass, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &classKey, &classDisposition);
    if (result == ERROR_SUCCESS) result = WriteValue(classKey, nullptr, L"Auralis Virtual Audio");
    if (result == ERROR_SUCCESS) result = RegCreateKeyExW(classKey, L"InprocServer32", 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &serverKey, nullptr);
    if (result == ERROR_SUCCESS) result = WriteValue(serverKey, nullptr, path.c_str());
    if (result == ERROR_SUCCESS) result = WriteValue(serverKey, L"ThreadingModel", L"Both");
    if (result == ERROR_SUCCESS) result = RegCreateKeyExW(HKEY_LOCAL_MACHINE, RegistryDriver, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &driverKey, &driverDisposition);
    if (result == ERROR_SUCCESS) result = WriteValue(driverKey, L"CLSID", DriverIdText);
    if (result == ERROR_SUCCESS) result = WriteValue(driverKey, L"Description", L"Auralis virtual multichannel audio interface");
    if (driverKey) RegCloseKey(driverKey); if (serverKey) RegCloseKey(serverKey); if (classKey) RegCloseKey(classKey);
    if (result != ERROR_SUCCESS) {
        if (driverDisposition == REG_CREATED_NEW_KEY) RegDeleteTreeW(HKEY_LOCAL_MACHINE, RegistryDriver);
        if (classDisposition == REG_CREATED_NEW_KEY) RegDeleteTreeW(HKEY_LOCAL_MACHINE, RegistryClass);
    }
    return HRESULT_FROM_WIN32(result);
}
extern "C" HRESULT STDAPICALLTYPE DllUnregisterServer() {
    const auto path = ModulePath(); if (path.empty()) return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
    const auto existingPath = RegistryValue(RegistryServer, nullptr), existingId = RegistryValue(RegistryDriver, L"CLSID");
    if ((!existingPath.empty() && !SamePath(existingPath, path)) || (!existingId.empty() && !SamePath(existingId, DriverIdText))) return HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED);
    if (!existingId.empty()) { const auto result = RegDeleteTreeW(HKEY_LOCAL_MACHINE, RegistryDriver); if (result != ERROR_SUCCESS && result != ERROR_FILE_NOT_FOUND) return HRESULT_FROM_WIN32(result); }
    if (!existingPath.empty()) { const auto result = RegDeleteTreeW(HKEY_LOCAL_MACHINE, RegistryClass); if (result != ERROR_SUCCESS && result != ERROR_FILE_NOT_FOUND) return HRESULT_FROM_WIN32(result); }
    return S_OK;
}
