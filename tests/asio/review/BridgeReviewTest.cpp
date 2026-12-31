// SPDX-License-Identifier: GPL-3.0-only
// Independent review fixtures: no registration and no audio endpoints.
#include "../../../src/Auralis.Asio/common/Bridge.h"
#include "../../../src/Auralis.Asio/common/SampleConversion.h"
#include <array>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <vector>

using namespace auralis;

static void Require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}
static void SetCounters(RingCounters& ring, LONG64 write, LONG64 read) {
    InterlockedExchange64(&ring.writePosition, write);
    InterlockedExchange64(&ring.readPosition, read);
}
static void CheckInvalidCounters(Bridge& application, Bridge& native) {
    constexpr uint32_t frames = 32;
    std::vector<float> source(frames * MaxChannels, 0.25f);
    std::vector<float> target(source.size(), 1.0f);
    const std::array<std::array<LONG64, 2>, 5> invalid = {{{-1, 0}, {0, -1}, {1, 2}, {RingFrames + 1, 0}, {INT64_MAX, INT64_MAX - 128}}};
    for (const auto& pair : invalid) {
        auto* header = application.header();
        SetCounters(header->render, pair[0], pair[1]);
        Require(application.WriteRender(source.data(), frames) == 0, "invalid render write was accepted");
        Require(AtomicRead(&header->render.writePosition) == pair[0], "rejected write changed producer cursor");
        std::fill(target.begin(), target.end(), 1.0f);
        Require(native.ReadRender(target.data(), frames) == 0, "invalid render read was accepted");
        Require(std::all_of(target.begin(), target.end(), [](float v) { return v == 0; }), "invalid read did not clear output");
        Require(AtomicRead(&header->render.readPosition) == pair[1], "rejected read changed consumer cursor");
        SetCounters(header->capture, pair[0], pair[1]);
        Require(native.WriteCapture(source.data(), frames) == 0, "invalid capture write was accepted");
        std::fill(target.begin(), target.end(), 1.0f);
        Require(application.ReadCapture(target.data(), frames) == 0, "invalid capture read was accepted");
        Require(std::all_of(target.begin(), target.end(), [](float v) { return v == 0; }), "invalid capture read did not clear output");
    }
    SetCounters(application.header()->capture, 0, 0);
    SetCounters(application.header()->render, 0, 0);
}
static void CheckTransport(Bridge& application, Bridge& native) {
    constexpr uint32_t frames = 256;
    std::vector<float> source(frames * MaxChannels), target(source.size());
    for (uint32_t f = 0; f < frames; ++f)
        for (uint32_t c = 0; c < MaxChannels; ++c) source[uint64_t(f) * MaxChannels + c] = float(c + 1) / 128.0f;
    source[1] = std::numeric_limits<float>::infinity();
    source[2] = std::numeric_limits<float>::quiet_NaN();
    Require(application.WriteRender(source.data(), frames) == frames, "80 channel render write failed");
    Require(native.ReadRender(target.data(), frames) == frames, "80 channel render read failed");
    for (size_t i = 0; i < source.size(); ++i) Require(target[i] == (std::isfinite(source[i]) ? source[i] : 0.0f), "render sample mismatch");
    Require(native.WriteCapture(source.data(), frames) == frames, "80 channel capture write failed");
    Require(application.ReadCapture(target.data(), frames) == frames, "80 channel capture read failed");
    for (size_t i = 0; i < source.size(); ++i) Require(target[i] == (std::isfinite(source[i]) ? source[i] : 0.0f), "capture sample mismatch");

    // A malformed shared field must not become a live pointer stride.
    InterlockedExchange(&application.header()->captureChannels, LONG_MAX);
    InterlockedExchange(&application.header()->renderChannels, LONG_MAX);
    Require(application.WriteRender(source.data(), frames) == frames, "render cached stride missing");
    Require(native.ReadRender(target.data(), frames) == frames, "render cached consumer stride missing");
    Require(native.WriteCapture(source.data(), frames) == frames, "capture cached stride missing");
    Require(application.ReadCapture(target.data(), frames) == frames, "capture cached consumer stride missing");
    InterlockedExchange(&application.header()->captureChannels, MaxChannels);
    InterlockedExchange(&application.header()->renderChannels, MaxChannels);

    SetCounters(application.header()->render, 12000, 10000);
    const LONG64 captureWrite = AtomicRead(&application.header()->capture.writePosition);
    const LONG64 captureRead = AtomicRead(&application.header()->capture.readPosition);
    native.DiscardRenderBacklog();
    Require(AtomicRead(&application.header()->render.readPosition) == 12000, "render discard did not consume old frames");
    Require(AtomicRead(&application.header()->render.writePosition) == 12000, "render discard changed producer cursor");
    Require(AtomicRead(&application.header()->capture.writePosition) == captureWrite && AtomicRead(&application.header()->capture.readPosition) == captureRead, "render discard touched capture ownership");
}
static void CheckFloat64() {
    std::array<uint8_t, 8> bytes{};
    for (const ASIOSampleType type : {ASIOSTFloat64LSB, ASIOSTFloat64MSB}) {
        const auto format = Describe(type);
        for (const double value : {std::numeric_limits<double>::max(), -std::numeric_limits<double>::max(), std::numeric_limits<double>::infinity(), std::numeric_limits<double>::quiet_NaN()}) {
            uint64_t word; std::memcpy(&word, &value, sizeof(word));
            WriteWord(bytes.data(), format, word);
            Require(DecodeSample(bytes.data(), 0, format) == 0.0f, "Float64 overflow/nonfinite escaped sanitization");
        }
        const double finite = 1.25; uint64_t word; std::memcpy(&word, &finite, sizeof(word));
        WriteWord(bytes.data(), format, word);
        Require(DecodeSample(bytes.data(), 0, format) == 1.25f, "Float64 finite headroom was clipped");
    }
}
int main() {
    try {
        const std::wstring mapping = L"Local\\Auralis.Review." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(GetTickCount64());
        Bridge application, native; std::string error;
        Require(application.Open(mapping.c_str(), 384000, MaxChannels, MaxChannels, 256, Role::Application, error), "application bridge open failed");
        Require(native.Open(mapping.c_str(), 384000, MaxChannels, MaxChannels, 256, Role::Native, error), "native bridge open failed");
        Bridge duplicate;
        Require(!duplicate.Open(mapping.c_str(), 384000, MaxChannels, MaxChannels, 256, Role::Application, error), "duplicate live application was admitted");
        Require(!duplicate.Open(mapping.c_str(), 384000, MaxChannels, MaxChannels, 256, Role::Native, error), "duplicate live native role was admitted");
        CheckInvalidCounters(application, native);
        CheckTransport(application, native);
        CheckFloat64();
        InterlockedExchange(&application.header()->engineState, 1);
        Require(!native.SetSampleRate(96000), "rate changed while application reserved the format");
        native.SetError(99, "review fault fixture");
        native.Close();
        Require(application.header()->nativeState == 3 && application.header()->errorCode == 99, "native fault disappeared on close");
        Require(application.header()->engineState == 1, "native fault close cleared application format reservation");
        std::cout << "PASS: native bridge ownership, corrupt counters, 80ch384k stride, discard and Float64 fixtures; no audio endpoints or registration\n";
        return 0;
    } catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
