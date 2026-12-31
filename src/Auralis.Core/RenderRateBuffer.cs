namespace Auralis.Core;

/// <summary>Continuous mix-rate to device-rate conversion. Counts in Queue are always native device frames.</summary>
internal sealed class RenderRateBuffer
{
    private readonly CaptureResampler _resampler;
    private readonly int _mixRate;
    private readonly int _deviceRate;
    public StereoRing Queue { get; }
    public int DeviceBlockFrames { get; }
    public int TargetFrames { get; }

    public RenderRateBuffer(int mixRate, int deviceRate, int channels, int mixBlockFrames, int deviceBufferFrames)
    {
        if (mixBlockFrames <= 0 || deviceBufferFrames <= 0) throw new ArgumentOutOfRangeException(nameof(mixBlockFrames));
        _mixRate = mixRate; _deviceRate = deviceRate;
        _resampler = new CaptureResampler(mixRate, deviceRate, channels);
        DeviceBlockFrames = checked((int)Math.Ceiling(mixBlockFrames * (double)deviceRate / mixRate) + 2);
        TargetFrames = Math.Max(DeviceBlockFrames * 2, deviceBufferFrames);
        Queue = new StereoRing(Math.Max(deviceRate / 2, Math.Max(DeviceBlockFrames * 16, TargetFrames * 4)), channels);
    }

    public void Push(ReadOnlySpan<float> mixSamples, int mixFrames) => _resampler.Push(mixSamples, mixFrames, Queue);

    /// <summary>How many mix frames are needed to fill the current vacancy after already converted frames.</summary>
    public int RequiredMixFrames(int writableDeviceFrames, int maximumMixFrames)
    {
        if (writableDeviceFrames < 0 || maximumMixFrames <= 0) throw new ArgumentOutOfRangeException(nameof(writableDeviceFrames));
        int missing = writableDeviceFrames - Queue.Count;
        return missing <= 0 ? 0 : (int)Math.Min(maximumMixFrames, Math.Max(1, Math.Ceiling(missing * (double)_mixRate / _deviceRate)));
    }
}
