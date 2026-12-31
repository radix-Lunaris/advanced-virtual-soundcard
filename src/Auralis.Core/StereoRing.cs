namespace Auralis.Core;

/// <summary>Single-owner interleaved queue. No locks or allocations on the engine's MTA thread.</summary>
internal sealed class StereoRing
{
    private readonly float[] _samples;
    private readonly int _capacity;
    private readonly int _channels;
    private long _read;
    private long _write;
    private double _fraction;
    private bool _primed;
    public long Underruns { get; private set; }
    public long Overruns { get; private set; }
    public int Count => (int)(_write - _read);

    public StereoRing(int capacityFrames, int channels = 2)
    {
        if (capacityFrames < 2 || channels is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        _capacity = capacityFrames;
        _channels = channels;
        _samples = new float[checked(capacityFrames * channels)];
    }

    public void Push(float left, float right)
    {
        if (_channels != 2) throw new InvalidOperationException("双样本 Push 仅适用于立体声队列。");
        if (Count == _capacity) { _read++; Overruns++; }
        int index = (int)(_write % _capacity) * 2;
        _samples[index] = left;
        _samples[index + 1] = right;
        _write++;
    }

    public void Push(ReadOnlySpan<float> samples, int frames)
    {
        if (frames < 0 || samples.Length < frames * _channels) throw new ArgumentOutOfRangeException(nameof(frames));
        for (int frame = 0; frame < frames; frame++) PushFrame(samples.Slice(frame * _channels, _channels));
    }

    public void PushFrame(ReadOnlySpan<float> samples)
    {
        if (Count == _capacity) { _read++; Overruns++; }
        int index = (int)(_write % _capacity) * _channels;
        samples[.._channels].CopyTo(_samples.AsSpan(index, _channels));
        _write++;
    }

    public void Clear() { _read = _write; _fraction = 0; _primed = false; }

    public int Peek(Span<float> target, int frames)
    {
        int count = Math.Min(frames, Count);
        for (int frame = 0; frame < count; frame++)
        {
            int source = (int)((_read + frame) % _capacity) * _channels;
            _samples.AsSpan(source, _channels).CopyTo(target.Slice(frame * _channels, _channels));
        }
        return count;
    }

    public void Consume(int frames) => _read += Math.Min(frames, Count);

    public void ReadClocked(Span<float> destination, int frames, int targetFrames)
    {
        destination[..(frames * _channels)].Clear();
        if (!_primed)
        {
            if (Count < targetFrames) return;
            _primed = true;
        }
        // A slowly changing fractional read clock follows independently clocked USB/Bluetooth devices.
        // If the producer stalls, silence is emitted and the queue re-primes rather than replaying old audio.
        if (Count > targetFrames + Math.Max(targetFrames * 3, 2048))
        {
            _read = _write - targetFrames;
            _fraction = 0;
            Overruns++;
        }
        double correction = Math.Clamp((Count - targetFrames) / (double)Math.Max(targetFrames, 1) * 0.001, -0.003, 0.003);
        double step = 1 + correction;
        for (int frame = 0; frame < frames; frame++)
        {
            if (Count < 2)
            {
                Underruns++;
                _primed = false;
                _fraction = 0;
                return;
            }
            int current = (int)(_read % _capacity) * _channels;
            int next = (int)((_read + 1) % _capacity) * _channels;
            float fraction = (float)_fraction;
            for (int channel = 0; channel < _channels; channel++)
                destination[frame * _channels + channel] = _samples[current + channel] + (_samples[next + channel] - _samples[current + channel]) * fraction;
            _fraction += step;
            int consume = (int)_fraction;
            _read += consume;
            _fraction -= consume;
        }
    }
}

/// <summary>Continuous polyphase windowed-sinc conversion with anti-alias filtering for high-rate capture.</summary>
internal sealed class CaptureResampler
{
    private const int Taps = 64;
    private const int Phases = 1024;
    private const int HistoryFrames = 128;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), float[]> Tables = new();
    private readonly double _step;
    private readonly bool _passthrough;
    private readonly int _channels;
    private readonly float[] _coefficients;
    private readonly float[] _history;
    private long _sourcePosition = -1;
    private double _nextPosition;

    public CaptureResampler(int sourceRate, int targetRate, int channels = 2)
    {
        if (sourceRate is < 8000 or > 768000 || targetRate is < 8000 or > 768000)
            throw new ArgumentOutOfRangeException(nameof(sourceRate));
        _step = sourceRate / (double)targetRate;
        if (channels is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        _history = new float[HistoryFrames * channels];
        _passthrough = sourceRate == targetRate;
        _coefficients = _passthrough ? [] : Tables.GetOrAdd((sourceRate, targetRate), static rates => BuildTable(rates.Item1, rates.Item2));
    }

    public void Push(ReadOnlySpan<float> stereo, int frames, StereoRing destination)
    {
        if (_passthrough) { destination.Push(stereo, frames); return; }
        Span<float> converted = stackalloc float[_channels];
        for (int i = 0; i < frames; i++)
        {
            _sourcePosition++;
            int writeIndex = (int)(_sourcePosition % HistoryFrames) * _channels;
            stereo.Slice(i * _channels, _channels).CopyTo(_history.AsSpan(writeIndex, _channels));
            while (_nextPosition <= _sourcePosition)
            {
                long position = (long)_nextPosition;
                int phase = Math.Min(Phases - 1, (int)((_nextPosition - position) * Phases));
                int tableIndex = phase * Taps;
                converted.Clear();
                for (int tap = 0; tap < Taps; tap++)
                {
                    long sourceIndex = position - tap;
                    if (sourceIndex < 0) break; // Causal zero padding during the finite filter warm-up.
                    int historyIndex = (int)(sourceIndex % HistoryFrames) * _channels;
                    float coefficient = _coefficients[tableIndex + tap];
                    for (int channel = 0; channel < _channels; channel++) converted[channel] += _history[historyIndex + channel] * coefficient;
                }
                destination.PushFrame(converted);
                _nextPosition += _step;
            }
        }
    }

    private static float[] BuildTable(int sourceRate, int targetRate)
    {
        var table = new float[Taps * Phases];
        // The transition band leaves room for a finite Blackman-windowed filter.
        // A 96 -> 48 kHz source is low-passed before any samples are discarded.
        double cutoff = Math.Min(1, targetRate / (double)sourceRate) * 0.90;
        for (int phase = 0; phase < Phases; phase++)
        {
            double fraction = phase / (double)Phases;
            double sum = 0;
            for (int tap = 0; tap < Taps; tap++)
            {
                double distance = tap + fraction - (Taps - 1) * 0.5;
                double argument = Math.PI * cutoff * distance;
                double sinc = Math.Abs(argument) < 1e-12 ? 1 : Math.Sin(argument) / argument;
                double window = 0.42 - 0.5 * Math.Cos(2 * Math.PI * tap / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * tap / (Taps - 1));
                double coefficient = cutoff * sinc * window;
                table[phase * Taps + tap] = (float)coefficient;
                sum += coefficient;
            }
            for (int tap = 0; tap < Taps; tap++) table[phase * Taps + tap] /= (float)sum;
        }
        return table;
    }
}
