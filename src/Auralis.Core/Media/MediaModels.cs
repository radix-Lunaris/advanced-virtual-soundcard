namespace Auralis.Core.Media;

public enum AudioTransportState { Empty, Stopped, Playing, Paused, Completed, Faulted }

public sealed record AudioPlaybackStatus(
    AudioTransportState State, string? FilePath, TimeSpan Position, TimeSpan Duration,
    int SourceSampleRate, int SourceChannels, long UnderrunFrames, string? Error);

public sealed record AudioRecordingStatus(
    bool IsRecording, string? FilePath, int SampleRate, int Channels, long WrittenFrames,
    long QueuedFrames, long DroppedFrames, long MissingBusFrames, string? Error)
{
    public TimeSpan Duration => TimeSpan.FromSeconds(WrittenFrames / (double)Math.Max(SampleRate, 1));
}

/// <summary>Single producer/consumer queue. Publication occurs after all interleaved samples have been copied.</summary>
internal sealed class InterleavedTransferQueue(int capacityFrames, int channels)
{
    private readonly float[] _samples = new float[checked(capacityFrames * channels)];
    private long _read, _write;
    public int Count => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));
    public int FreeFrames => capacityFrames - Count;

    public int Write(ReadOnlySpan<float> samples, int frames)
    {
        long write = _write;
        int count = Math.Min(frames, capacityFrames - (int)(write - Volatile.Read(ref _read)));
        for (int frame = 0; frame < count; frame++)
        {
            int index = (int)((write + frame) % capacityFrames) * channels;
            samples.Slice(frame * channels, channels).CopyTo(_samples.AsSpan(index, channels));
        }
        Volatile.Write(ref _write, write + count);
        return count;
    }

    public int Read(Span<float> samples, int frames)
    {
        long read = _read;
        int count = Math.Min(frames, (int)(Volatile.Read(ref _write) - read));
        for (int frame = 0; frame < count; frame++)
        {
            int index = (int)((read + frame) % capacityFrames) * channels;
            _samples.AsSpan(index, channels).CopyTo(samples.Slice(frame * channels, channels));
        }
        Volatile.Write(ref _read, read + count);
        return count;
    }
}
