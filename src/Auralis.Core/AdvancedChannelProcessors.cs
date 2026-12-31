namespace Auralis.Core;

/// <summary>Five-band linked dynamics, speaker-space point-source panning and per-channel alignment.</summary>
/// <remarks>Complementary recursive crossovers reconstruct the undelayed signal at unity band gains.
/// Speaker panning uses the configured horizontal speaker layout; elevation is a spectral cue, not an HRTF.</remarks>
internal sealed class AdvancedChannelProcessor
{
    private static readonly float[] StereoAngles = [-30, 30];
    private static readonly float[] QuadAngles = [-45, 45, -135, 135];
    private static readonly float[] SurroundAngles = [-30, 30, 0, float.NaN, -110, 110];
    private static readonly float[] WideAngles = [-30, 30, 0, float.NaN, -150, 150, -90, 90];
    private readonly int _sampleRate, _channels;
    private readonly double[] _crossCoefficients = new double[4];
    private readonly double[] _crossState;
    private readonly Band[] _bands = Enumerable.Range(0, 5).Select(_ => new Band()).ToArray();
    private readonly float[] _speakerGains;
    private readonly float[] _trimGains, _trimFrames;
    private readonly float[]?[] _trimRings;
    private readonly float[]?[] _preparedTrimRings;
    private readonly int[] _trimWrites;
    private bool _multibandEnabled, _spatialEnabled, _trimActive;
    private double _spatialCoefficient = 1, _spatialState, _lfeCoefficient, _lfeState;
    private float _lfeGain;
    public float MultibandReductionDb { get; private set; }

    private sealed class Band
    {
        public bool Enabled;
        public double Threshold, Ratio, Knee, Attack, Release, Makeup = 1, Reduction;
    }
    public AdvancedChannelProcessor(int sampleRate, int channels)
    {
        _sampleRate = sampleRate; _channels = channels;
        _crossState = new double[4 * channels * 2];
        _speakerGains = new float[channels]; _trimGains = new float[channels]; _trimFrames = new float[channels];
        _trimRings = new float[channels][]; _preparedTrimRings = new float[channels][]; _trimWrites = new int[channels];
        _lfeCoefficient = 1 - Math.Exp(-2 * Math.PI * 120 / sampleRate);
    }
    // Resource preparation never changes parameters or any buffer read by Process.
    public void PrepareResources(ChannelProcessing settings)
    {
        for (int c = 0; c < _channels; c++)
            if (settings.ChannelTrims[c].DelayMs > 0 && Volatile.Read(ref _trimRings[c]) is null && Volatile.Read(ref _preparedTrimRings[c]) is null)
                Interlocked.CompareExchange(ref _preparedTrimRings[c], new float[_sampleRate * 2 + 4], null);
    }
    public void Configure(ChannelProcessing settings)
    {
        if (_multibandEnabled != settings.Multiband.Enabled) { Array.Clear(_crossState); foreach (var band in _bands) band.Reduction = 0; MultibandReductionDb = 0; }
        _multibandEnabled = settings.Multiband.Enabled;
        for (int b = 0; b < 4; b++) _crossCoefficients[b] = 1 - Math.Exp(-2 * Math.PI * Math.Min(settings.Multiband.CrossoverHz[b], _sampleRate * .45) / _sampleRate);
        for (int b = 0; b < 5; b++)
        {
            var source = settings.Multiband.Bands[b]; var band = _bands[b];
            if (band.Enabled != source.Enabled) band.Reduction = 0;
            band.Enabled = source.Enabled; band.Threshold = source.ThresholdDb; band.Ratio = source.Ratio; band.Knee = source.KneeDb;
            band.Attack = Coefficient(source.AttackMs); band.Release = Coefficient(source.ReleaseMs); band.Makeup = Db(source.MakeupDb);
        }
        if (_spatialEnabled != settings.Spatial.Enabled) _spatialState = _lfeState = 0;
        _spatialEnabled = settings.Spatial.Enabled;
        ConfigureSpeakers(settings.Spatial);
        _trimActive = false;
        for (int c = 0; c < _channels; c++)
        {
            var trim = settings.ChannelTrims[c]; _trimGains[c] = (float)Db(trim.GainDb) * (trim.Invert ? -1 : 1);
            _trimFrames[c] = trim.DelayMs * _sampleRate / 1000f;
            if (_trimFrames[c] > 0 && _trimRings[c] is null) _trimRings[c] = Interlocked.Exchange(ref _preparedTrimRings[c], null) ?? new float[_sampleRate * 2 + 4];
            _trimActive |= _trimRings[c] is not null || _trimGains[c] != 1;
        }
    }
    public void Process(Span<float> data, int frames)
    {
        if (_multibandEnabled) ProcessMultiband(data, frames);
        if (_spatialEnabled) ProcessSpatial(data, frames);
        if (_trimActive) ProcessTrims(data, frames);
    }
    private void ProcessMultiband(Span<float> data, int frames)
    {
        Span<double> split = stackalloc double[40];
        double maximumReduction = 0;
        for (int f = 0; f < frames; f++)
        {
            int offset = f * _channels;
            for (int c = 0; c < _channels; c++)
            {
                double residual = float.IsFinite(data[offset + c]) ? data[offset + c] : 0;
                for (int b = 0; b < 4; b++)
                {
                    int state = (b * _channels + c) * 2; double coefficient = _crossCoefficients[b];
                    double first = _crossState[state] + coefficient * (residual - _crossState[state]);
                    double low = _crossState[state + 1] + coefficient * (first - _crossState[state + 1]);
                    _crossState[state] = first; _crossState[state + 1] = low;
                    split[b * _channels + c] = low; residual -= low;
                }
                split[4 * _channels + c] = residual;
            }
            for (int b = 0; b < 5; b++)
            {
                var band = _bands[b]; if (!band.Enabled) continue;
                double peak = 0; for (int c = 0; c < _channels; c++) peak = Math.Max(peak, Math.Abs(split[b * _channels + c]));
                double over = 20 * Math.Log10(Math.Max(1e-12, peak)) - band.Threshold;
                double amount = 1 - 1 / band.Ratio;
                double desired = over <= -band.Knee * .5 ? 0 : band.Knee > 0 && over < band.Knee * .5
                    ? amount * Math.Pow(over + band.Knee * .5, 2) / (2 * band.Knee) : Math.Max(0, over * amount);
                band.Reduction = desired + (desired > band.Reduction ? band.Attack : band.Release) * (band.Reduction - desired);
                maximumReduction = Math.Max(maximumReduction, band.Reduction);
                double gain = Db(-band.Reduction) * band.Makeup;
                for (int c = 0; c < _channels; c++) split[b * _channels + c] *= gain;
            }
            for (int c = 0; c < _channels; c++)
            {
                double sum = 0; for (int b = 0; b < 5; b++) sum += split[b * _channels + c];
                data[offset + c] = float.IsFinite((float)sum) ? (float)sum : 0;
            }
        }
        MultibandReductionDb = (float)maximumReduction;
    }
    private void ConfigureSpeakers(SpatialSettings settings)
    {
        Array.Clear(_speakerGains);
        ReadOnlySpan<float> angles = _channels switch
        {
            2 => StereoAngles, 4 => QuadAngles,
            6 => SurroundAngles, _ => WideAngles
        };
        float azimuth = settings.AzimuthDegrees;
        int left = -1, right = -1; float leftDistance = 361, rightDistance = 361;
        for (int c = 0; c < _channels; c++)
        {
            if (!float.IsFinite(angles[c])) continue;
            float distance = WrapAngle(angles[c] - azimuth);
            if (distance <= 0 && -distance < leftDistance) { left = c; leftDistance = -distance; }
            if (distance >= 0 && distance < rightDistance) { right = c; rightDistance = distance; }
        }
        if (left < 0 || right < 0)
        {
            // Complete the circular arc crossing -180 / +180 degrees.
            for (int c = 0; c < _channels; c++)
            {
                if (!float.IsFinite(angles[c])) continue;
                float distance = WrapAngle(angles[c] - azimuth);
                if (left < 0 && distance > 0 && 360 - distance < leftDistance) leftDistance = 360 - distance;
                if (right < 0 && distance < 0 && 360 + distance < rightDistance) rightDistance = 360 + distance;
            }
            if (left < 0) for (int c = 0; c < _channels; c++) if (float.IsFinite(angles[c]) && Math.Abs(360 - WrapAngle(angles[c] - azimuth) - leftDistance) < .001f) { left = c; break; }
            if (right < 0) for (int c = 0; c < _channels; c++) if (float.IsFinite(angles[c]) && Math.Abs(360 + WrapAngle(angles[c] - azimuth) - rightDistance) < .001f) { right = c; break; }
        }
        float attenuation = 1 / settings.Distance;
        if (left == right || leftDistance + rightDistance < .00001f) _speakerGains[Math.Max(0,left)] = attenuation;
        else
        {
            double position = leftDistance / (leftDistance + rightDistance);
            if (left >= 0) _speakerGains[left] = (float)Math.Cos(position * Math.PI * .5) * attenuation;
            if (right >= 0) _speakerGains[right] = (float)Math.Sin(position * Math.PI * .5) * attenuation;
        }
        double coloration = Math.Abs(settings.ElevationDegrees) / 45 + Math.Max(0,settings.Distance - 1) * .2;
        _spatialCoefficient = coloration == 0 ? 1 : 1 - Math.Exp(-2 * Math.PI * Math.Min(22000 / (1 + coloration), _sampleRate * .45) / _sampleRate);
        _lfeGain = _channels >= 6 && settings.LfeSendDb > -60 ? (float)Db(settings.LfeSendDb) * attenuation : 0;
    }
    private void ProcessSpatial(Span<float> data, int frames)
    {
        int count = _channels >= 6 ? _channels - 1 : _channels;
        for (int f = 0; f < frames; f++)
        {
            int offset = f * _channels; double source = 0;
            for (int c = 0; c < _channels; c++) if (_channels < 6 || c != 3) source += float.IsFinite(data[offset + c]) ? data[offset + c] : 0;
            source /= count; _spatialState += _spatialCoefficient * (source - _spatialState); _lfeState += _lfeCoefficient * (_spatialState - _lfeState);
            for (int c = 0; c < _channels; c++) data[offset + c] = (float)_spatialState * _speakerGains[c];
            if (_channels >= 6) data[offset + 3] = (float)_lfeState * _lfeGain;
        }
    }
    private void ProcessTrims(Span<float> data, int frames)
    {
        for (int f = 0; f < frames; f++) for (int c = 0; c < _channels; c++)
        {
            int offset = f * _channels + c; float value = data[offset] * _trimGains[c]; var ring = _trimRings[c];
            if (ring is not null)
            {
                int write = _trimWrites[c]; ring[write] = float.IsFinite(value) ? value : 0;
                if (_trimFrames[c] > 0)
                {
                    int integer = (int)_trimFrames[c]; float fraction = _trimFrames[c] - integer;
                    int recent = write - integer; if (recent < 0) recent += ring.Length;
                    int previous = recent == 0 ? ring.Length - 1 : recent - 1;
                    value = ring[recent] * (1 - fraction) + ring[previous] * fraction;
                }
                _trimWrites[c] = write + 1 == ring.Length ? 0 : write + 1;
            }
            data[offset] = float.IsFinite(value) ? value : 0;
        }
    }
    private double Coefficient(float ms) => Math.Exp(-1 / (ms * .001 * _sampleRate));
    private static double Db(double value) => Math.Pow(10, value / 20);
    private static float WrapAngle(float value) { while (value < -180) value += 360; while (value >= 180) value -= 360; return value; }
}
