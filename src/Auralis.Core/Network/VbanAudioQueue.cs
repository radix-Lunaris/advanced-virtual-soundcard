namespace Auralis.Core.Network;
/// <summary>Single-producer/single-consumer interleaved queue; never overwrites unread audio.</summary>
internal sealed class VbanAudioQueue
{
    private readonly int _capacity, _channels; private readonly float[] _samples; private long _read, _write; private double _fraction;
    public VbanAudioQueue(int channels, int minimumFrames)
    {
        _channels = channels; _capacity = 4096; while (_capacity < minimumFrames) _capacity *= 2;
        if (channels is < 1 or > 8 || _capacity > 1048576) throw new ArgumentOutOfRangeException(nameof(minimumFrames)); _samples = new float[checked(_capacity * channels)];
    }
    public int Count => (int)Math.Clamp(Volatile.Read(ref _write) - Volatile.Read(ref _read), 0, _capacity);
    public long Overruns, Underruns; public double Correction;
    public bool Write(ReadOnlySpan<float> samples, int frames)
    {
        if (frames < 0 || frames > samples.Length / _channels) throw new ArgumentOutOfRangeException(nameof(frames));
        long write = _write; if (frames > _capacity - (write - Volatile.Read(ref _read))) { Interlocked.Increment(ref Overruns); return false; }
        for (int frame = 0; frame < frames; frame++) samples.Slice(frame * _channels, _channels).CopyTo(_samples.AsSpan((int)((write + frame) & (_capacity - 1)) * _channels, _channels));
        Volatile.Write(ref _write, write + frames); return true;
    }
    public int Read(Span<float> samples, int frames)
    {
        int count = Math.Min(frames, Count); long read = _read;
        for (int frame = 0; frame < count; frame++) _samples.AsSpan((int)((read + frame) & (_capacity - 1)) * _channels, _channels).CopyTo(samples.Slice(frame * _channels, _channels));
        samples.Slice(count * _channels, (frames - count) * _channels).Clear(); Volatile.Write(ref _read, read + count); return count;
    }
    public bool ReadClockedAdd(Span<float> samples, int frames, int target)
    {
        long read = _read, available = Volatile.Read(ref _write) - read; double correction = Math.Clamp((available - target) / Math.Max(target * 500.0, 1), -.003, .003); Correction = correction; double step = 1 + correction;
        for (int frame = 0; frame < frames; frame++)
        {
            if (available < 2) { Volatile.Write(ref _read, read); Interlocked.Increment(ref Underruns); return false; }
            int first = (int)(read & (_capacity - 1)) * _channels, next = (int)((read + 1) & (_capacity - 1)) * _channels;
            for (int channel = 0; channel < _channels; channel++) samples[frame * _channels + channel] += _samples[first + channel] + (float)_fraction * (_samples[next + channel] - _samples[first + channel]);
            _fraction += step; int advance = (int)_fraction; _fraction -= advance; read += advance; available -= advance;
        }
        Volatile.Write(ref _read, read); return true;
    }
}
