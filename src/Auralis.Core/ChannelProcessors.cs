namespace Auralis.Core;

/// <summary>Stateful stereo channel strip. Configure changes parameters without losing audio history.</summary>
internal sealed class ChannelProcessor
{
    private readonly int _sampleRate;
    private readonly StereoBiquad[] _equalizers = new StereoBiquad[6];
    private readonly StereoBiquad _sibilance = new();
    private readonly ModulationProcessor _modulation;
    private float[]? _delayLeft, _delayRight;
    private sealed record DelayResources(float[] Left, float[] Right);
    private DelayResources? _preparedDelay;
    private int _delayWrite;
    private float _delayFrames;
    private bool _gateEnabled, _compressorEnabled, _deEsserEnabled, _noiseEnabled;
    private bool _mono, _invertLeft, _invertRight;
    private float _width = 1;
    private double _gateThreshold, _gateRange, _gateRatio, _gateAttack, _gateRelease;
    private int _gateHoldFrames, _gateHold;
    private double _gateEnvelope, _gateGain = 1;
    private double _compressorThreshold, _compressorRatio, _compressorKnee, _compressorAttack, _compressorRelease, _makeup = 1;
    private double _compressorReduction;
    private double _deEsserThreshold, _deEsserRatio, _deEsserMaximum, _deEsserEnvelope, _deEsserReduction;
    private double _noiseThreshold, _noiseReduction, _noiseEnvelope;
    private readonly double _detectorAttack, _detectorRelease, _deEsserAttack, _deEsserRelease;

    public float CompressorReductionDb => (float)_compressorReduction;
    public float GateReductionDb => (float)-LinearToDb(_gateGain);
    public float DeEsserReductionDb => (float)_deEsserReduction;

    public ChannelProcessor(int sampleRate = 48000)
    {
        if (sampleRate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _sampleRate = sampleRate;
        for (int i = 0; i < _equalizers.Length; i++) _equalizers[i] = new StereoBiquad();
        _modulation = new ModulationProcessor(sampleRate);
        _detectorAttack = Coefficient(1); _detectorRelease = Coefficient(80);
        _deEsserAttack = Coefficient(0.6); _deEsserRelease = Coefficient(60);
    }

    public void PrepareResources(ChannelProcessing settings)
    {
        if (settings.DelayMs > 0 && Volatile.Read(ref _delayLeft) is null && Volatile.Read(ref _preparedDelay) is null)
            Interlocked.CompareExchange(ref _preparedDelay, new DelayResources(new float[_sampleRate * 2 + 4], new float[_sampleRate * 2 + 4]), null);
        _modulation.PrepareResources(settings.Chorus, settings.Pitch);
    }
    public void Configure(ChannelProcessing settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        for (int i = 0; i < _equalizers.Length; i++)
        {
            var band = settings.Equalizer.Bands[i];
            _equalizers[i].Configure(band.Type, settings.Equalizer.Enabled && band.Enabled, band.FrequencyHz, band.GainDb, band.Q, _sampleRate);
        }
        _mono = settings.Mono; _invertLeft = settings.InvertLeft; _invertRight = settings.InvertRight;
        _width = settings.StereoWidth;
        _delayFrames = settings.DelayMs * _sampleRate / 1000f;
        if (_delayFrames > 0 && _delayLeft is null)
        {
            var resources = Interlocked.Exchange(ref _preparedDelay, null);
            _delayLeft = resources?.Left ?? new float[checked(_sampleRate * 2 + 4)];
            _delayRight = resources?.Right ?? new float[_delayLeft.Length];
        }
        if (_gateEnabled != settings.Gate.Enabled) { _gateGain = 1; _gateEnvelope = 0; _gateHold = 0; }
        _gateEnabled = settings.Gate.Enabled;
        _gateThreshold = settings.Gate.ThresholdDb; _gateRange = settings.Gate.RangeDb; _gateRatio = settings.Gate.Ratio;
        _gateAttack = Coefficient(settings.Gate.AttackMs); _gateRelease = Coefficient(settings.Gate.ReleaseMs);
        _gateHoldFrames = (int)Math.Round(settings.Gate.HoldMs * _sampleRate / 1000.0);
        if (_compressorEnabled != settings.Compressor.Enabled) _compressorReduction = 0;
        _compressorEnabled = settings.Compressor.Enabled;
        _compressorThreshold = settings.Compressor.ThresholdDb; _compressorRatio = settings.Compressor.Ratio;
        _compressorKnee = settings.Compressor.KneeDb; _makeup = DbToLinear(settings.Compressor.MakeupDb);
        _compressorAttack = Coefficient(settings.Compressor.AttackMs); _compressorRelease = Coefficient(settings.Compressor.ReleaseMs);
        if (_deEsserEnabled != settings.DeEsser.Enabled) { _deEsserEnvelope = _deEsserReduction = 0; _sibilance.Reset(); }
        _deEsserEnabled = settings.DeEsser.Enabled;
        _deEsserThreshold = settings.DeEsser.ThresholdDb; _deEsserRatio = settings.DeEsser.Ratio; _deEsserMaximum = settings.DeEsser.MaxReductionDb;
        _sibilance.ConfigureBandPass(settings.DeEsser.FrequencyHz, 2, _sampleRate);
        if (_noiseEnabled != settings.NoiseReduction.Enabled) _noiseEnvelope = 0;
        _noiseEnabled = settings.NoiseReduction.Enabled; _noiseThreshold = settings.NoiseReduction.ThresholdDb; _noiseReduction = settings.NoiseReduction.ReductionDb;
        _modulation.Configure(settings.Chorus, settings.Pitch);
    }

    public void Process(Span<float> interleaved, int frames)
    {
        if (frames < 0 || frames > interleaved.Length / 2) throw new ArgumentOutOfRangeException(nameof(frames));
        for (int i = 0; i < frames * 2; i += 2)
        {
            float left = Finite(interleaved[i]), right = Finite(interleaved[i + 1]);
            double peak = Math.Max(Math.Abs((double)left), Math.Abs((double)right));
            double preGain = 1;
            if (_noiseEnabled)
            {
                // A linked downward expander attenuates the noise floor; it does not identify or remove voices.
                _noiseEnvelope = Follow(_noiseEnvelope, peak, _detectorAttack, _detectorRelease);
                double below = Math.Max(0, _noiseThreshold - LinearToDb(_noiseEnvelope));
                preGain *= DbToLinear(-Math.Min(_noiseReduction, below * 0.5));
            }
            if (_gateEnabled)
            {
                _gateEnvelope = Follow(_gateEnvelope, peak, _detectorAttack, _detectorRelease);
                double level = LinearToDb(_gateEnvelope);
                double target;
                if (level >= _gateThreshold) { _gateHold = _gateHoldFrames; target = 1; }
                else if (_gateHold > 0) { _gateHold--; target = 1; }
                else target = DbToLinear(Math.Max(_gateRange, (level - _gateThreshold) * (_gateRatio - 1)));
                double coefficient = target > _gateGain ? _gateAttack : _gateRelease;
                _gateGain = target + coefficient * (_gateGain - target);
                preGain *= _gateGain;
            }
            if (preGain != 1) { left = (float)(left * preGain); right = (float)(right * preGain); }
            foreach (var equalizer in _equalizers) equalizer.Process(ref left, ref right);
            if (_compressorEnabled)
            {
                double over = LinearToDb(Math.Max(Math.Abs((double)left), Math.Abs((double)right))) - _compressorThreshold;
                double amount = 1 - 1 / _compressorRatio;
                double desired = over <= -_compressorKnee * 0.5 ? 0
                    : _compressorKnee > 0 && over < _compressorKnee * 0.5
                        ? amount * Math.Pow(over + _compressorKnee * 0.5, 2) / (2 * _compressorKnee)
                        : Math.Max(0, amount * over);
                double coefficient = desired > _compressorReduction ? _compressorAttack : _compressorRelease;
                _compressorReduction = desired + coefficient * (_compressorReduction - desired);
                double gain = DbToLinear(-_compressorReduction) * _makeup;
                left = (float)(left * gain); right = (float)(right * gain);
            }
            if (_deEsserEnabled)
            {
                float bandLeft = left, bandRight = right;
                _sibilance.Process(ref bandLeft, ref bandRight);
                double bandPeak = Math.Max(Math.Abs((double)bandLeft), Math.Abs((double)bandRight));
                _deEsserEnvelope = Follow(_deEsserEnvelope, bandPeak, _deEsserAttack, _deEsserRelease);
                double over = LinearToDb(_deEsserEnvelope) - _deEsserThreshold;
                double desired = Math.Clamp(over * (1 - 1 / _deEsserRatio), 0, _deEsserMaximum);
                _deEsserReduction = Follow(_deEsserReduction, desired, _deEsserAttack, _deEsserRelease);
                double removed = 1 - DbToLinear(-_deEsserReduction);
                left -= (float)(bandLeft * removed); right -= (float)(bandRight * removed);
            }
            if (_mono) left = right = (left * 0.5f + right * 0.5f);
            else if (_width != 1)
            {
                float mid = left * 0.5f + right * 0.5f;
                float side = (left * 0.5f - right * 0.5f) * _width;
                left = mid + side; right = mid - side;
            }
            if (_invertLeft) left = -left;
            if (_invertRight) right = -right;
            _modulation.Process(ref left, ref right);
            if (_delayLeft is not null)
            {
                _delayLeft[_delayWrite] = left; _delayRight![_delayWrite] = right;
                if (_delayFrames > 0)
                {
                    int integer = (int)_delayFrames; float fraction = _delayFrames - integer;
                    int recent = _delayWrite - integer; if (recent < 0) recent += _delayLeft.Length;
                    int previous = recent == 0 ? _delayLeft.Length - 1 : recent - 1;
                    left = _delayLeft[recent] * (1 - fraction) + _delayLeft[previous] * fraction;
                    right = _delayRight[recent] * (1 - fraction) + _delayRight[previous] * fraction;
                }
                if (++_delayWrite == _delayLeft.Length) _delayWrite = 0;
            }
            interleaved[i] = Finite(left); interleaved[i + 1] = Finite(right);
        }
    }

    private double Coefficient(double milliseconds) => Math.Exp(-1 / (Math.Max(0.02, milliseconds) * 0.001 * _sampleRate));
    private static double Follow(double previous, double value, double attack, double release) => value + (value > previous ? attack : release) * (previous - value);
    private static double LinearToDb(double value) => 20 * Math.Log10(Math.Max(1e-12, value));
    private static double DbToLinear(double decibels) => Math.Pow(10, decibels / 20);
    private static float Finite(float value) => float.IsFinite(value) ? value : 0;

    /// <summary>RBJ cookbook biquads, transposed direct form II, linked parameter updates and separate channel state.</summary>
    private sealed class StereoBiquad
    {
        private bool _enabled;
        private EqFilterType _type;
        private double _b0 = 1, _b1, _b2, _a1, _a2, _z1Left, _z2Left, _z1Right, _z2Right;
        public void Configure(EqFilterType type, bool enabled, float frequency, float gainDb, float q, int sampleRate)
        {
            if (_enabled != enabled || _type != type) Reset();
            _enabled = enabled; _type = type;
            if (!enabled) return;
            double omega = 2 * Math.PI * Math.Clamp(frequency, 1, sampleRate * 0.49) / sampleRate;
            double cosine = Math.Cos(omega), sine = Math.Sin(omega), alpha = sine / (2 * Math.Max(0.05, q));
            double amplitude = Math.Pow(10, gainDb / 40.0), root = Math.Sqrt(amplitude);
            double b0, b1, b2, a0, a1, a2;
            switch (type)
            {
                case EqFilterType.LowPass:
                    b0 = (1 - cosine) * 0.5; b1 = 1 - cosine; b2 = b0; a0 = 1 + alpha; a1 = -2 * cosine; a2 = 1 - alpha; break;
                case EqFilterType.HighPass:
                    b0 = (1 + cosine) * 0.5; b1 = -(1 + cosine); b2 = b0; a0 = 1 + alpha; a1 = -2 * cosine; a2 = 1 - alpha; break;
                case EqFilterType.Notch:
                    b0 = 1; b1 = -2 * cosine; b2 = 1; a0 = 1 + alpha; a1 = b1; a2 = 1 - alpha; break;
                case EqFilterType.LowShelf:
                    b0 = amplitude * ((amplitude + 1) - (amplitude - 1) * cosine + 2 * root * alpha);
                    b1 = 2 * amplitude * ((amplitude - 1) - (amplitude + 1) * cosine);
                    b2 = amplitude * ((amplitude + 1) - (amplitude - 1) * cosine - 2 * root * alpha);
                    a0 = (amplitude + 1) + (amplitude - 1) * cosine + 2 * root * alpha;
                    a1 = -2 * ((amplitude - 1) + (amplitude + 1) * cosine);
                    a2 = (amplitude + 1) + (amplitude - 1) * cosine - 2 * root * alpha; break;
                case EqFilterType.HighShelf:
                    b0 = amplitude * ((amplitude + 1) + (amplitude - 1) * cosine + 2 * root * alpha);
                    b1 = -2 * amplitude * ((amplitude - 1) + (amplitude + 1) * cosine);
                    b2 = amplitude * ((amplitude + 1) + (amplitude - 1) * cosine - 2 * root * alpha);
                    a0 = (amplitude + 1) - (amplitude - 1) * cosine + 2 * root * alpha;
                    a1 = 2 * ((amplitude - 1) - (amplitude + 1) * cosine);
                    a2 = (amplitude + 1) - (amplitude - 1) * cosine - 2 * root * alpha; break;
                default:
                    b0 = 1 + alpha * amplitude; b1 = -2 * cosine; b2 = 1 - alpha * amplitude;
                    a0 = 1 + alpha / amplitude; a1 = b1; a2 = 1 - alpha / amplitude; break;
            }
            SetCoefficients(b0, b1, b2, a0, a1, a2);
        }
        public void ConfigureBandPass(float frequency, float q, int sampleRate)
        {
            _enabled = true;
            double omega = 2 * Math.PI * Math.Clamp(frequency, 1, sampleRate * 0.49) / sampleRate;
            double cosine = Math.Cos(omega), alpha = Math.Sin(omega) / (2 * Math.Max(0.05, q));
            SetCoefficients(alpha, 0, -alpha, 1 + alpha, -2 * cosine, 1 - alpha);
        }
        private void SetCoefficients(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
        }
        public void Reset() => _z1Left = _z2Left = _z1Right = _z2Right = 0;
        public void Process(ref float left, ref float right)
        {
            if (!_enabled) return;
            left = ProcessOne(left, ref _z1Left, ref _z2Left);
            right = ProcessOne(right, ref _z1Right, ref _z2Right);
        }
        private float ProcessOne(float input, ref double z1, ref double z2)
        {
            double output = _b0 * input + z1;
            z1 = _b1 * input - _a1 * output + z2; z2 = _b2 * input - _a2 * output;
            if (!double.IsFinite(output) || Math.Abs(output) > 1e12) { z1 = z2 = 0; return 0; }
            if (Math.Abs(z1) < 1e-24) z1 = 0; if (Math.Abs(z2) < 1e-24) z2 = 0;
            return (float)output;
        }
    }
}
