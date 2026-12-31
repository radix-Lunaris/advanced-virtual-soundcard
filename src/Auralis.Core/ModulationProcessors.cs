namespace Auralis.Core;

/// <summary>Stateful stereo chorus and causal, dual-grain time-domain pitch shifting.</summary>
/// <remarks>Pitch shifting adds a short granular delay and does not preserve vocal formants.</remarks>
internal sealed class ModulationProcessor
{
    private const int TableBits = 12;
    private const int TableSize = 1 << TableBits;
    private static readonly float[] Sine = CreateSineTable();
    private readonly int _sampleRate;
    private float[]? _chorusLeft, _chorusRight, _pitchLeft, _pitchRight;
    private sealed record StereoResources(float[] Left, float[] Right);
    private StereoResources? _preparedChorus, _preparedPitch;
    private readonly int _ringLength;
    private readonly double _pitchSpan;
    private readonly double _minimumPitchDelay;
    private int _write;
    private double _chorusPhase, _pitchPhase;
    private double _chorusIncrement, _pitchIncrement;
    private float _chorusDepth, _chorusMix, _pitchMix;
    private bool _chorusEnabled, _pitchEnabled;

    public ModulationProcessor(int sampleRate = 48000)
    {
        if (sampleRate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _sampleRate = sampleRate;
        _ringLength = (int)Math.Ceiling(sampleRate * 0.2) + 8;
        _pitchSpan = sampleRate * 0.06;
        _minimumPitchDelay = Math.Max(8, sampleRate * 0.001);
    }

    public void PrepareResources(ChorusSettings chorus, PitchSettings pitch)
    {
        if (chorus.Enabled && Volatile.Read(ref _chorusLeft) is null && Volatile.Read(ref _preparedChorus) is null)
            Interlocked.CompareExchange(ref _preparedChorus, new StereoResources(new float[_ringLength], new float[_ringLength]), null);
        if (pitch.Enabled && Math.Abs(pitch.Semitones) > .000001f && Volatile.Read(ref _pitchLeft) is null && Volatile.Read(ref _preparedPitch) is null)
            Interlocked.CompareExchange(ref _preparedPitch, new StereoResources(new float[_ringLength], new float[_ringLength]), null);
    }
    public void Configure(ChorusSettings chorus, PitchSettings pitch)
    {
        ArgumentNullException.ThrowIfNull(chorus);
        ArgumentNullException.ThrowIfNull(pitch);
        _chorusEnabled = chorus.Enabled;
        if (_chorusEnabled && _chorusLeft is null) { var prepared = Interlocked.Exchange(ref _preparedChorus, null); _chorusLeft = prepared?.Left ?? new float[_ringLength]; _chorusRight = prepared?.Right ?? new float[_ringLength]; }
        _chorusDepth = FiniteClamp(chorus.DepthMs, 0, 100) * _sampleRate / 1000f;
        _chorusIncrement = FiniteClamp(chorus.RateHz, 0.01f, 20) / _sampleRate;
        _chorusMix = FiniteClamp(chorus.Mix, 0, 1);
        float semitones = FiniteClamp(pitch.Semitones, -24, 24);
        _pitchEnabled = pitch.Enabled && Math.Abs(semitones) > 0.000001f;
        if (_pitchEnabled && _pitchLeft is null) { var prepared = Interlocked.Exchange(ref _preparedPitch, null); _pitchLeft = prepared?.Left ?? new float[_ringLength]; _pitchRight = prepared?.Right ?? new float[_ringLength]; }
        _pitchIncrement = (1 - Math.Pow(2, semitones / 12.0)) / _pitchSpan;
        _pitchMix = FiniteClamp(pitch.Mix, 0, 1);
        // Rings, grain phase and LFO phase intentionally survive parameter edits.
    }

    public void Process(ref float left, ref float right)
    {
        if (!float.IsFinite(left)) left = 0;
        if (!float.IsFinite(right)) right = 0;
        if (_chorusLeft is null && _pitchLeft is null) return;
        if (_chorusLeft is not null) { _chorusLeft[_write] = left; _chorusRight![_write] = right; }
        if (_chorusEnabled && _chorusMix > 0)
        {
            double baseDelay = _sampleRate * 0.008;
            double delayLeft = baseDelay + _chorusDepth * (0.5 + 0.5 * Oscillator(_chorusPhase));
            double delayRight = baseDelay + _chorusDepth * (0.5 + 0.5 * Oscillator(_chorusPhase + 0.25));
            float wetLeft = Read(_chorusLeft!, delayLeft), wetRight = Read(_chorusRight!, delayRight);
            left += (wetLeft - left) * _chorusMix;
            right += (wetRight - right) * _chorusMix;
        }
        _chorusPhase = Wrap(_chorusPhase + _chorusIncrement);

        // Keep history warm even when bypassed: enabling an effect cannot replay
        // stale data left over from its previous activation.
        if (_pitchLeft is not null) { _pitchLeft[_write] = left; _pitchRight![_write] = right; }
        if (_pitchEnabled && _pitchMix > 0)
        {
            double otherPhase = Wrap(_pitchPhase + 0.5);
            double delayFirst = _minimumPitchDelay + _pitchPhase * _pitchSpan;
            double delaySecond = _minimumPitchDelay + otherPhase * _pitchSpan;
            float weightFirst = 0.5f - 0.5f * Oscillator(_pitchPhase + 0.25);
            float weightSecond = 1 - weightFirst;
            float wetLeft = Read(_pitchLeft!, delayFirst) * weightFirst + Read(_pitchLeft!, delaySecond) * weightSecond;
            float wetRight = Read(_pitchRight!, delayFirst) * weightFirst + Read(_pitchRight!, delaySecond) * weightSecond;
            left += (wetLeft - left) * _pitchMix;
            right += (wetRight - right) * _pitchMix;
            _pitchPhase = Wrap(_pitchPhase + _pitchIncrement);
        }
        if (!float.IsFinite(left)) left = 0;
        if (!float.IsFinite(right)) right = 0;
        if (++_write == _ringLength) _write = 0;
    }

    private float Read(float[] ring, double delay)
    {
        double position = _write - delay;
        if (position < 0) position += ring.Length;
        int first = (int)position;
        int second = first + 1;
        if (second == ring.Length) second = 0;
        float fraction = (float)(position - first);
        return ring[first] + (ring[second] - ring[first]) * fraction;
    }

    private static double Wrap(double phase) => phase - Math.Floor(phase);

    private static float Oscillator(double phase)
    {
        double position = Wrap(phase) * TableSize;
        int first = (int)position;
        float fraction = (float)(position - first);
        return Sine[first] + (Sine[first + 1] - Sine[first]) * fraction;
    }

    private static float FiniteClamp(float value, float minimum, float maximum) => float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : minimum;

    private static float[] CreateSineTable()
    {
        var table = new float[TableSize + 1];
        for (int index = 0; index < TableSize; index++) table[index] = (float)Math.Sin(index * (2 * Math.PI / TableSize));
        table[TableSize] = table[0];
        return table;
    }
}
