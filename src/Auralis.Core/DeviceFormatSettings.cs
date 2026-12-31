namespace Auralis.Core;

public enum DeviceSampleFormat { Auto, Pcm16, Pcm24, Pcm32, Float32 }

/// <summary>Endpoint transport settings. These do not change the mixer's Float32 DSP precision.</summary>
public sealed class DeviceFormatSettings
{
    public static IReadOnlyList<int> SupportedBufferFrames { get; } = Array.AsReadOnly(new[] { 0, 64, 128, 256, 512, 1024, 2048, 4096, 8192 });
    /// <summary>Zero follows the mixer in exclusive mode, or the Windows endpoint format in shared mode.</summary>
    public int SampleRate { get; set; }
    public DeviceSampleFormat SampleFormat { get; set; }
    /// <summary>Zero requests the device default period. Otherwise this is a separate requested endpoint buffer in frames.</summary>
    public int BufferFrames { get; set; }

    public void Validate()
    {
        if (SampleRate != 0 && !MixerConfiguration.SupportedSampleRates.Contains(SampleRate))
            throw new InvalidDataException("设备采样率必须为自动或支持的 32–384 kHz 采样率。");
        if (!Enum.IsDefined(SampleFormat)) throw new InvalidDataException("设备位深格式无效。");
        if (!SupportedBufferFrames.Contains(BufferFrames)) throw new InvalidDataException("设备 Buffer Size 必须为默认或 64–8192 samples/ch 的可选值。");
    }

    public bool EquivalentTo(DeviceFormatSettings? other) => other is not null &&
        SampleRate == other.SampleRate && SampleFormat == other.SampleFormat && BufferFrames == other.BufferFrames;
}

/// <summary>Actual initialized WASAPI stream and, in shared mode, the endpoint's reported Windows device format.</summary>
public sealed record DeviceStreamStatus
{
    public string StripId { get; init; } = "";
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public bool IsCapture { get; init; }
    public bool Exclusive { get; init; }
    public bool IsVirtualBridge { get; init; }
    public bool IsActive { get; init; } = true;
    public int RequestedSampleRate { get; init; }
    public DeviceSampleFormat RequestedSampleFormat { get; init; }
    public int RequestedBufferFrames { get; init; }
    public int SampleRate { get; init; }
    public DeviceSampleFormat SampleFormat { get; init; }
    public int BitsPerSample { get; init; }
    public int ContainerBits { get; init; }
    public bool IsFloat { get; init; }
    public int Channels { get; init; }
    public int BufferFrames { get; init; }
    public double LatencyMs { get; init; }
    /// <summary>In shared mode these report Windows PKEY_AudioEngine_DeviceFormat, not a direct DAC measurement. Zero means unavailable.</summary>
    public int DeviceSampleRate { get; init; }
    public int DeviceBitsPerSample { get; init; }
    public int DeviceContainerBits { get; init; }
    public bool DeviceIsFloat { get; init; }
    public string FormatSource { get; init; } = "";
}
