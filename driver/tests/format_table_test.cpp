#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mmreg.h>
#include <ks.h>
#include <ksmedia.h>
#include <cstdio>
#include <cstring>
#include <set>
#include <tuple>

// The driver supplies a real processing-mode attribute list. This test only
// needs its address to validate the generated pointer-array interleaving.
static KSMULTIPLE_ITEM PinDataRangeAttributeList = {};
#include "../include/AuralisFormats.h"
#include "../include/FormatGate.h"

static int failed = 0;
#define CHECK(test) do { if (!(test)) { std::printf("FAIL line %d: %s\n", __LINE__, #test); ++failed; } } while (false)

template<class T, size_t Size>
static constexpr size_t Count(const T (&)[Size]) { return Size; }

static const GUID PcmSubtype = { STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM) };
static const GUID FloatSubtype = { STATICGUIDOF(KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) };
static const GUID AudioType = { STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO) };
static const GUID WaveSpecifier = { STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX) };

static bool SameGuid(const GUID& first, const GUID& second)
{
    return std::memcmp(&first, &second, sizeof(GUID)) == 0;
}

static DWORD ExpectedMask(WORD channels)
{
    switch (channels)
    {
    case 2: return KSAUDIO_SPEAKER_STEREO;
    case 4: return KSAUDIO_SPEAKER_QUAD;
    case 6: return KSAUDIO_SPEAKER_5POINT1_SURROUND;
    case 8: return KSAUDIO_SPEAKER_7POINT1_SURROUND;
    default: return 0;
    }
}

static unsigned long BitCount(DWORD mask)
{
    unsigned long count = 0;
    while (mask != 0) { count += mask & 1; mask >>= 1; }
    return count;
}

static void CheckRange(const KSDATARANGE_AUDIO& range,
                       const KSDATAFORMAT_WAVEFORMATEXTENSIBLE& format, ULONG flags)
{
    const auto& wave = format.WaveFormatExt.Format;
    CHECK(range.DataRange.FormatSize == sizeof(KSDATARANGE_AUDIO));
    CHECK(range.DataRange.Flags == flags);
    CHECK(range.DataRange.SampleSize == 0 && range.DataRange.Reserved == 0);
    CHECK(SameGuid(range.DataRange.MajorFormat, AudioType));
    CHECK(SameGuid(range.DataRange.SubFormat, format.DataFormat.SubFormat));
    CHECK(SameGuid(range.DataRange.Specifier, WaveSpecifier));
    CHECK(range.MaximumChannels == wave.nChannels);
    CHECK(range.MinimumBitsPerSample == wave.wBitsPerSample);
    CHECK(range.MaximumBitsPerSample == wave.wBitsPerSample);
    CHECK(range.MinimumSampleFrequency == wave.nSamplesPerSec);
    CHECK(range.MaximumSampleFrequency == wave.nSamplesPerSec);
}

int main()
{
    constexpr size_t formatCount = Count(AuralisSupportedDeviceFormats);
    CHECK(formatCount == 192);
    CHECK(Count(AuralisStreamRanges) == formatCount);
    CHECK(Count(AuralisLoopbackRanges) == formatCount);
    CHECK(Count(AuralisStreamRangesPointers) == formatCount * 2);
    CHECK(Count(AuralisLoopbackRangesPointers) == formatCount);
    if (failed != 0) return 1;

    using FormatKey = std::tuple<DWORD, WORD, WORD, bool>;
    std::set<FormatKey> uniqueFormats;
    AuralisFormatGate gate;
    for (size_t i = 0; i < formatCount; ++i)
    {
        const auto& format = AuralisSupportedDeviceFormats[i];
        const auto& extensible = format.WaveFormatExt;
        const auto& wave = extensible.Format;
        const bool isPcm = SameGuid(extensible.SubFormat, PcmSubtype);
        const bool isFloat = SameGuid(extensible.SubFormat, FloatSubtype);
        CHECK(isPcm || isFloat);
        CHECK(format.DataFormat.FormatSize == sizeof(KSDATAFORMAT_WAVEFORMATEXTENSIBLE));
        CHECK(format.DataFormat.Flags == 0 && format.DataFormat.Reserved == 0);
        CHECK(format.DataFormat.SampleSize == 0);
        CHECK(SameGuid(format.DataFormat.MajorFormat, AudioType));
        CHECK(SameGuid(format.DataFormat.SubFormat, extensible.SubFormat));
        CHECK(SameGuid(format.DataFormat.Specifier, WaveSpecifier));
        CHECK(wave.wFormatTag == WAVE_FORMAT_EXTENSIBLE);
        CHECK(wave.cbSize == sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX));
        CHECK(wave.wBitsPerSample == 16 || wave.wBitsPerSample == 24 || wave.wBitsPerSample == 32);
        CHECK(!isFloat || wave.wBitsPerSample == 32);
        CHECK(extensible.Samples.wValidBitsPerSample == wave.wBitsPerSample);
        CHECK(wave.nBlockAlign == wave.nChannels * (wave.wBitsPerSample / 8));
        CHECK(wave.nAvgBytesPerSec == wave.nSamplesPerSec * wave.nBlockAlign);
        CHECK(extensible.dwChannelMask == ExpectedMask(wave.nChannels));
        CHECK(BitCount(extensible.dwChannelMask) == wave.nChannels);
        CHECK(uniqueFormats.insert({wave.nSamplesPerSec, wave.nChannels, wave.wBitsPerSample, isFloat}).second);
        const AuralisFormatGate::Format gateFormat = {
            wave.nSamplesPerSec, wave.nChannels, wave.wBitsPerSample, isFloat};
        CHECK(AuralisFormatGate::IsValid(gateFormat));
        CHECK(gate.Acquire(gateFormat));
        CHECK(gate.FrameBytes() == wave.nBlockAlign);
        gate.Release();
        CheckRange(AuralisStreamRanges[i], format, KSDATARANGE_ATTRIBUTES);
        CheckRange(AuralisLoopbackRanges[i], format, 0);
        CHECK(AuralisStreamRangesPointers[i * 2] == reinterpret_cast<PKSDATARANGE>(&AuralisStreamRanges[i]));
        CHECK(AuralisStreamRangesPointers[i * 2 + 1] == reinterpret_cast<PKSDATARANGE>(&PinDataRangeAttributeList));
        CHECK(AuralisLoopbackRangesPointers[i] == reinterpret_cast<PKSDATARANGE>(&AuralisLoopbackRanges[i]));
    }

    // Verify the complete expected Cartesian product rather than just its size.
    const DWORD rates[] = {32000, 44100, 48000, 64000, 88200, 96000,
        128000, 176400, 192000, 256000, 352800, 384000};
    const WORD channelCounts[] = {2, 4, 6, 8};
    const WORD depths[] = {16, 24, 32};
    for (DWORD rate : rates)
        for (WORD channels : channelCounts)
        {
            for (WORD depth : depths) CHECK(uniqueFormats.count({rate, channels, depth, false}) == 1);
            CHECK(uniqueFormats.count({rate, channels, WORD{32}, true}) == 1);
        }
    const auto& first = AuralisSupportedDeviceFormats[0].WaveFormatExt;
    CHECK(first.Format.nSamplesPerSec == 48000 && first.Format.nChannels == 2);
    CHECK(first.Format.wBitsPerSample == 16 && SameGuid(first.SubFormat, PcmSubtype));
    CHECK(uniqueFormats.count({DWORD{384000}, WORD{8}, WORD{32}, false}) == 1);
    CHECK(uniqueFormats.count({DWORD{384000}, WORD{8}, WORD{32}, true}) == 1);
    CHECK(uniqueFormats.size() == 192);
    if (failed == 0)
        std::puts("PASS: 192 compiled native formats, exact KS ranges/pointers and format-gate agreement");
    return failed == 0 ? 0 : 1;
}
