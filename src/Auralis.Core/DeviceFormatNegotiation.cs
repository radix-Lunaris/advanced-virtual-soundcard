namespace Auralis.Core;

internal readonly record struct DeviceFormatCandidate(int Bits, int ValidBits, bool IsFloat, bool Extensible);

internal static class DeviceFormatNegotiation
{
    internal static IEnumerable<DeviceFormatCandidate> ExclusiveCandidates(DeviceSampleFormat requested, int channels)
    {
        var formats = requested == DeviceSampleFormat.Auto
            ? new[] { DeviceSampleFormat.Float32, DeviceSampleFormat.Pcm32, DeviceSampleFormat.Pcm24, DeviceSampleFormat.Pcm16 }
            : new[] { requested };
        foreach (var format in formats)
        {
            int bits = format switch { DeviceSampleFormat.Pcm16 => 16, DeviceSampleFormat.Pcm24 => 24, _ => 32 };
            yield return new(bits, bits, format == DeviceSampleFormat.Float32, true);
            if (channels <= 2) yield return new(bits, bits, format == DeviceSampleFormat.Float32, false);
            if (format == DeviceSampleFormat.Pcm24) yield return new(32, 24, false, true);
        }
    }

    internal static DeviceSampleFormat GetSampleFormat(WasapiFormat format) => format.IsFloat ? DeviceSampleFormat.Float32 :
        (format.ValidBits == 0 ? format.Bits : format.ValidBits) switch { 16 => DeviceSampleFormat.Pcm16, 24 => DeviceSampleFormat.Pcm24, 32 => DeviceSampleFormat.Pcm32, _ => DeviceSampleFormat.Auto };

    internal static string Describe(WasapiFormat format)
    {
        int validBits = format.ValidBits == 0 ? format.Bits : format.ValidBits;
        return $"{format.SampleRate / 1000.0:0.###} kHz / {validBits}-bit {(format.IsFloat ? "Float" : "PCM")}{(validBits != format.Bits ? $" in {format.Bits}-bit" : "")} / {format.Channels} ch";
    }

    internal static void ValidateSharedRequest(DeviceFormatSettings requested, WasapiFormat mix, WasapiFormat? device)
    {
        if (requested.SampleRate != 0 && requested.SampleRate != (device ?? mix).SampleRate)
            throw new NotSupportedException($"请求 {requested.SampleRate / 1000.0:0.###} kHz，但 Windows 共享设备当前为 {(device ?? mix).SampleRate / 1000.0:0.###} kHz。共享模式不能改变设备时钟；请选择独占模式，或在 Windows 声音属性中设置该设备格式。");
        if (requested.SampleFormat != DeviceSampleFormat.Auto && (device is null || GetSampleFormat(device) != requested.SampleFormat))
            throw new NotSupportedException($"请求 {requested.SampleFormat}，但 Windows 共享设备格式为 {(device is null ? "未知" : Describe(device))}。请选择独占模式以实际协商位深，或先修改 Windows 设备格式。");
    }

    internal static long RequestedPeriod(int requestedFrames, int sampleRate, long deviceDefault, long deviceMinimum) =>
        requestedFrames == 0 ? Math.Max(deviceDefault, deviceMinimum) :
            Math.Max(deviceMinimum, (long)Math.Round(requestedFrames * 10000000.0 / sampleRate));
}
