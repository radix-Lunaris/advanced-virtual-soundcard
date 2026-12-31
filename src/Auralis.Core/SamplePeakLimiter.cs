namespace Auralis.Core;

/// <summary>Linked multichannel sample-peak lookahead limiter. Does not estimate intersample true peaks.</summary>
internal sealed class SamplePeakLimiter
{
    private readonly int _sampleRate, _channels, _ringFrames;
    private readonly float[] _ring;
    private readonly double[] _peaks;
    private readonly long[] _indices;
    private int _write, _head, _tail, _delayFrames;
    private long _frame;
    private bool _enabled;
    private double _ceiling = 1, _release, _gain = 1;
    public float ReductionDb => (float)(-20 * Math.Log10(Math.Max(1e-12, _gain)));
    public int LatencyFrames => _enabled ? _delayFrames : 0;
    public SamplePeakLimiter(int sampleRate, int channels)
    {
        _sampleRate = sampleRate; _channels = channels; _ringFrames = (int)Math.Ceiling(sampleRate * .01) + 2;
        _ring = new float[_ringFrames * channels]; _peaks = new double[_ringFrames + 1]; _indices = new long[_peaks.Length];
    }
    public void Configure(PeakLimiterSettings settings)
    {
        int delay = (int)Math.Ceiling(settings.LookaheadMs * _sampleRate / 1000.0);
        if (_enabled != settings.Enabled || delay != _delayFrames)
        {
            _write = _head = _tail = 0; _frame = 0; _gain = 1;
        }
        _enabled = settings.Enabled; _delayFrames = delay; _ceiling = Math.Pow(10, settings.CeilingDb / 20);
        _release = Math.Exp(-1 / (settings.ReleaseMs * .001 * _sampleRate));
    }
    public void Process(Span<float> data, int frames)
    {
        if (!_enabled) return;
        for (int f = 0; f < frames; f++)
        {
            int offset = f * _channels, writeOffset = _write * _channels; double peak = 0;
            for (int c = 0; c < _channels; c++)
            {
                float value = float.IsFinite(data[offset+c]) ? data[offset+c] : 0;
                _ring[writeOffset+c] = value; peak = Math.Max(peak, Math.Abs((double)value));
            }
            while (_head != _tail && _indices[_head] < _frame - _delayFrames) _head = Next(_head);
            while (_head != _tail)
            {
                int previous = _tail == 0 ? _peaks.Length - 1 : _tail - 1;
                if (_peaks[previous] > peak) break; _tail = previous;
            }
            _peaks[_tail] = peak; _indices[_tail] = _frame; _tail = Next(_tail);
            double maximum = _head == _tail ? peak : _peaks[_head];
            double desired = maximum > _ceiling ? _ceiling / maximum : 1;
            _gain = desired < _gain ? desired : desired + _release * (_gain - desired);
            int read = _write - _delayFrames; if (read < 0) read += _ringFrames;
            for (int c = 0; c < _channels; c++) data[offset+c] = _frame < _delayFrames ? 0 : (float)Math.Clamp(_ring[read*_channels+c] * _gain, -_ceiling, _ceiling);
            if (++_write == _ringFrames) _write = 0; _frame++;
        }
    }
    private int Next(int index) => index + 1 == _peaks.Length ? 0 : index + 1;
}
