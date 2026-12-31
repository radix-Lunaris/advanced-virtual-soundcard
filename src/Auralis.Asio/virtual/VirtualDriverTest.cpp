// SPDX-License-Identifier: GPL-3.0-only
// Exercises the actual COM DLL and shared transport without installing a driver,
// opening an audio endpoint, or changing the Windows registry.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <limits>
#include <string>
#include <vector>
#include "iasiodrv.h"
#include "../common/Bridge.h"

namespace {
constexpr GUID DriverId{0x718fa5d8, 0x2f81, 0x4cc4, {0x96, 0x8c, 0xf5, 0xb4, 0xc1, 0x80, 0xd7, 0x7d}};
constexpr wchar_t MappingName[] = L"Local\\Auralis.VirtualAsio.v1";
constexpr ASIOInt32 Frames = 128;
using GetClassObject = HRESULT (STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
using CanUnload = HRESULT (STDAPICALLTYPE*)();
std::vector<ASIOBufferInfo> Buffers;
std::atomic<unsigned> Callbacks{0}, InputBlocks{0}, Failures{0};
std::atomic<unsigned> InputChannelFrames[80]{};
std::atomic<bool> TimeInfoSeen{false};
bool InjectInvalid = false;

bool Require(bool value, const char* reason) {
    if (!value) { std::fprintf(stderr, "FAIL: %s\n", reason); ++Failures; }
    return value;
}
float InputValue(unsigned channel) { return static_cast<float>(channel + 1) / 256.0f; }
float OutputValue(unsigned channel) { return -static_cast<float>(channel + 1) / 256.0f; }
void Process(ASIOInt32 half, ASIOBool) {
    bool foundInput = false;
    for (auto& buffer : Buffers) {
        auto* data = static_cast<float*>(buffer.buffers[half]);
        if (buffer.isInput) {
            for (ASIOInt32 frame = 0; frame < Frames; ++frame) {
                const auto value = data[frame];
                if (value != 0.0f) {
                    foundInput = true;
                    if (value != InputValue(static_cast<unsigned>(buffer.channelNum))) ++Failures;
                    else ++InputChannelFrames[buffer.channelNum];
                }
                if (!std::isfinite(value)) ++Failures;
            }
        } else {
            for (ASIOInt32 frame = 0; frame < Frames; ++frame)
                data[frame] = InjectInvalid && buffer.channelNum == 0 ? std::numeric_limits<float>::quiet_NaN() : OutputValue(static_cast<unsigned>(buffer.channelNum));
        }
    }
    if (foundInput) ++InputBlocks;
    ++Callbacks;
}
ASIOTime* ProcessTime(ASIOTime* time, ASIOInt32 half, ASIOBool direct) {
    if (!time || (time->timeInfo.flags & (kSystemTimeValid | kSamplePositionValid | kSampleRateValid)) != (kSystemTimeValid | kSamplePositionValid | kSampleRateValid)) ++Failures;
    else TimeInfoSeen.store(true);
    Process(half, direct); return time;
}
ASIOInt32 Message(ASIOInt32 selector, ASIOInt32, void*, double*) {
    if (selector == kAsioSupportsTimeInfo) return 1;
    if (selector == kAsioEngineVersion) return 2;
    return 0;
}
void RateChanged(ASIOSampleRate) {}

bool RunCase(HMODULE module, unsigned captureChannels, unsigned renderChannels, bool invalid, bool timeInfo, unsigned rate, bool feed = true) {
    auralis::Bridge app; std::string error;
    if (!Require(app.Open(MappingName, rate, captureChannels, renderChannels, Frames, auralis::Role::Application, error), error.c_str())) return false;
    const auto getClassObject = reinterpret_cast<GetClassObject>(GetProcAddress(module, "DllGetClassObject"));
    const auto canUnload = reinterpret_cast<CanUnload>(GetProcAddress(module, "DllCanUnloadNow"));
    if (!Require(getClassObject && canUnload, "required COM exports")) return false;
    IClassFactory* factory = nullptr; IASIO* driver = nullptr;
    if (!Require(getClassObject(DriverId, IID_IClassFactory, reinterpret_cast<void**>(&factory)) == S_OK, "create class factory")) return false;
    const auto created = factory->CreateInstance(nullptr, DriverId, reinterpret_cast<void**>(&driver)); factory->Release();
    if (!Require(created == S_OK && driver, "create IASIO by its CLSID interface")) return false;
    if (!Require(driver->init(nullptr) == ASIOTrue, "initialize actual driver DLL")) { driver->Release(); return false; }
    Require(canUnload() == S_FALSE, "COM object pins DLL");
    ASIOInt32 inputs = 0, outputs = 0;
    Require(driver->getChannels(&inputs, &outputs) == ASE_OK && inputs == static_cast<ASIOInt32>(renderChannels) && outputs == static_cast<ASIOInt32>(captureChannels), "asymmetric channels map in correct directions");
    Require(driver->canSampleRate(31500) == ASE_NoClock && driver->canSampleRate(384000) == ASE_OK && driver->canSampleRate(32000) == ASE_OK, "sample rate boundary validation");
    InterlockedExchange(&app.header()->engineState, 1);
    Require(driver->setSampleRate(rate == 48000 ? 96000 : 48000) == ASE_InvalidMode, "running mixer forbids rate change");
    InterlockedExchange(&app.header()->engineState, 0);
    Require(driver->setSampleRate(44100) == ASE_OK && app.header()->sampleRate == 44100, "stopped sample rate change reaches shared transport");
    Require(driver->setSampleRate(rate) == ASE_OK, "restore requested sample rate");
    ASIOInt32 minimum = 0, maximum = 0, preferred = 0, granularity = 0;
    Require(driver->getBufferSize(&minimum, &maximum, &preferred, &granularity) == ASE_OK && minimum == 128 && maximum == 4096 && granularity == -1, "power-of-two buffer limits");
    ASIOChannelInfo last{}; last.channel = static_cast<ASIOInt32>(inputs - 1); last.isInput = ASIOTrue;
    Require(driver->getChannelInfo(&last) == ASE_OK && last.type == ASIOSTFloat32LSB, "last input channel exposes float32");
    Buffers.clear(); Buffers.reserve(captureChannels + renderChannels);
    for (unsigned channel = 0; channel < renderChannels; ++channel) { ASIOBufferInfo info{}; info.isInput = ASIOTrue; info.channelNum = static_cast<ASIOInt32>(channel); Buffers.push_back(info); }
    for (unsigned channel = 0; channel < captureChannels; ++channel) { ASIOBufferInfo info{}; info.isInput = ASIOFalse; info.channelNum = static_cast<ASIOInt32>(channel); Buffers.push_back(info); }
    ASIOCallbacks callbacks{Process, RateChanged, Message, timeInfo ? ProcessTime : nullptr};
    ASIOBufferInfo duplicate[2]{{ASIOTrue, 0, {}}, {ASIOTrue, 0, {}}};
    Require(driver->createBuffers(duplicate, 2, Frames, &callbacks) == ASE_InvalidParameter, "duplicate channels rejected");
    if (!Require(driver->createBuffers(Buffers.data(), static_cast<ASIOInt32>(Buffers.size()), Frames, &callbacks) == ASE_OK, "prepare all requested double buffers")) { driver->Release(); return false; }
    Callbacks.store(0); InputBlocks.store(0); TimeInfoSeen.store(false); InjectInvalid = invalid;
    for (auto& channel : InputChannelFrames) channel.store(0);
    std::vector<float> render(static_cast<std::size_t>(4096) * renderChannels);
    for (unsigned frame = 0; frame < 4096; ++frame) for (unsigned channel = 0; channel < renderChannels; ++channel) render[static_cast<std::size_t>(frame) * renderChannels + channel] = InputValue(channel);
    if (feed) app.WriteRender(render.data(), 4096);
    if (!Require(driver->start() == ASE_OK, "start software audio callback clock")) { driver->disposeBuffers(); driver->Release(); return false; }
    Require(driver->setSampleRate(rate == 48000 ? 96000 : 48000) == ASE_InvalidMode, "active ASIO callbacks forbid rate change");
    std::vector<float> capture(static_cast<std::size_t>(4096) * captureChannels);
    unsigned captureBlocks = 0; bool outputChannelSeen[80]{}; const auto until = GetTickCount64() + 300;
    while (GetTickCount64() < until) {
        if (feed) app.WriteRender(render.data(), 1024);
        const auto got = app.ReadCapture(capture.data(), 4096);
        bool found = false;
        for (unsigned frame = 0; frame < got; ++frame) for (unsigned channel = 0; channel < captureChannels; ++channel) {
            const auto value = capture[static_cast<std::size_t>(frame) * captureChannels + channel];
            if (!std::isfinite(value)) ++Failures;
            if (invalid && channel == 0) { if (value != 0.0f) ++Failures; }
            else if (value != 0.0f) { found = true; if (value != OutputValue(channel)) ++Failures; else outputChannelSeen[channel] = true; }
        }
        if (found) ++captureBlocks;
        Sleep(2);
    }
    ASIOSamples position{}; ASIOTimeStamp stamp{};
    Require(driver->getSamplePosition(&position, &stamp) == ASE_OK && (position.lo > 0 || position.hi > 0) && (stamp.lo > 0 || stamp.hi > 0), "clock position advances with monotonic timestamps");
    Require(driver->stop() == ASE_OK, "stop and join audio callback thread");
    const auto stoppedCallbacks = Callbacks.load(); Sleep(10);
    Require(Callbacks.load() == stoppedCallbacks && stoppedCallbacks >= 20, "callbacks cease synchronously on stop");
    Require((feed ? InputBlocks.load() >= 10 : InputBlocks.load() == 0) && captureBlocks >= 10, "real transport exchanges data or supplies silence for a stalled producer");
    if (feed) for (unsigned channel = 0; channel < renderChannels; ++channel) Require(InputChannelFrames[channel].load() >= Frames, "every ASIO input channel transports its own signal");
    else Require(auralis::AtomicRead(&app.header()->render.underruns) >= Frames * stoppedCallbacks, "stalled producer increments actual underrun counters while clock continues");
    for (unsigned channel = 0; channel < captureChannels; ++channel) if (!invalid || channel != 0) Require(outputChannelSeen[channel], "every ASIO output channel transports its own signal");
    Require(!timeInfo || TimeInfoSeen.load(), "ASIO time-info callback receives valid clock flags");
    Require(app.header()->nativeState == 1 && app.header()->callbacks >= stoppedCallbacks && app.header()->processedFrames >= stoppedCallbacks * Frames, "shared health counters report actual processing");
    Require(driver->start() == ASE_OK, "restart prepared buffers after stop");
    Sleep(20);
    Require(driver->stop() == ASE_OK && Callbacks.load() > stoppedCallbacks, "restarted driver resumes and joins callbacks");
    Require(driver->disposeBuffers() == ASE_OK, "release double buffers");
    Require(driver->Release() == 0 && app.header()->nativeProcessId == 0, "driver release relinquishes native transport ownership");
    Require(canUnload() == S_OK, "DLL can unload after final COM release");
    Buffers.clear();
    std::printf("PASS CASE: %u ASIO inputs, %u outputs, %u Hz, %u callbacks, %u capture blocks, %u input blocks, %s callback%s%s\n", renderChannels, captureChannels, rate, stoppedCallbacks, captureBlocks, InputBlocks.load(), timeInfo ? "time-info" : "classic", invalid ? ", nonfinite output sanitized" : "", feed ? "" : ", stalled producer silence");
    return true;
}
}
int wmain(int argc, wchar_t** argv) {
    if (argc != 2) { std::fprintf(stderr, "Usage: VirtualDriverTest.exe <absolute-driver-dll>\n"); return 2; }
    const auto module = LoadLibraryW(argv[1]);
    if (!Require(module != nullptr, "load compiled virtual ASIO DLL")) return 1;
    RunCase(module, 80, 80, false, true, 48000);
    RunCase(module, 20, 8, true, false, 384000);
    RunCase(module, 6, 6, false, true, 32000);
    RunCase(module, 6, 6, false, true, 48000, false);
    Require(FreeLibrary(module) != FALSE, "unload DLL");
    std::printf("Virtual ASIO DLL verification: %u failures. No audio endpoints opened and no registry keys changed.\n", Failures.load());
    return Failures.load() ? 1 : 0;
}
