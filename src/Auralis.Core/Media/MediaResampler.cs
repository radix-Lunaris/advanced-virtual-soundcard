namespace Auralis.Core.Media;

/// <summary>Worker-only, continuous 64-tap polyphase conversion for one to eight mapped channels.</summary>
internal sealed class MediaResampler
{
    private const int Taps = 64, Phases = 1024, HistoryFrames = 128;
    private static readonly Dictionary<(int, int), float[]> Tables = [];
    private static readonly object TableLock = new();
    private readonly int _channels;
    private readonly double _step;
    private readonly bool _passthrough;
    private readonly float[] _table, _history;
    private long _sourcePosition = -1;
    private double _nextPosition;

    public MediaResampler(int sourceRate, int outputRate, int channels)
    {
        _channels = channels; _step = sourceRate / (double)outputRate; _passthrough = sourceRate == outputRate;
        _history = new float[HistoryFrames * channels];
        _table = _passthrough ? [] : GetTable(sourceRate, outputRate);
    }

    private static float[] GetTable(int sourceRate, int outputRate)
    {
        lock (TableLock)
        {
            if (Tables.TryGetValue((sourceRate, outputRate), out var existing)) return existing;
            var table = BuildTable(sourceRate, outputRate);
            // Bound the shared coefficient cache even when many unusual file rates are opened.
            if (Tables.Count < 32) Tables.Add((sourceRate, outputRate), table);
            return table;
        }
    }

    public int Process(ReadOnlySpan<float> input, int frames, Span<float> output)
    {
        if (_passthrough) { input[..(frames * _channels)].CopyTo(output); return frames; }
        int written = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            _sourcePosition++;
            input.Slice(frame * _channels, _channels).CopyTo(_history.AsSpan((int)(_sourcePosition % HistoryFrames) * _channels, _channels));
            while (_nextPosition < _sourcePosition + 1)
            {
                long position = (long)_nextPosition;
                int phase = Math.Min(Phases - 1, (int)((_nextPosition - position) * Phases));
                for (int channel = 0; channel < _channels; channel++)
                {
                    double sample = 0;
                    for (int tap = 0; tap < Taps; tap++)
                    {
                        long index = position - tap;
                        if (index < 0) break;
                        sample += _history[(int)(index % HistoryFrames) * _channels + channel] * _table[phase * Taps + tap];
                    }
                    output[written * _channels + channel] = (float)sample;
                }
                written++; _nextPosition += _step;
            }
        }
        return written;
    }

    private static float[] BuildTable(int sourceRate, int outputRate)
    {
        var table = new float[Taps * Phases];
        double cutoff = Math.Min(1, outputRate / (double)sourceRate) * 0.9;
        for (int phase = 0; phase < Phases; phase++)
        {
            double fraction = phase / (double)Phases, sum = 0;
            for (int tap = 0; tap < Taps; tap++)
            {
                double distance = tap + fraction - 31.5, argument = Math.PI * cutoff * distance;
                double sinc = Math.Abs(argument) < 1e-12 ? 1 : Math.Sin(argument) / argument;
                double window = 0.42 - 0.5 * Math.Cos(2 * Math.PI * tap / 63) + 0.08 * Math.Cos(4 * Math.PI * tap / 63);
                table[phase * Taps + tap] = (float)(cutoff * sinc * window); sum += table[phase * Taps + tap];
            }
            for (int tap = 0; tap < Taps; tap++) table[phase * Taps + tap] /= (float)sum;
        }
        return table;
    }
}
