namespace Auralis.Core;

/// <summary>Stateful wet-only stereo auxiliary processor. Configure is called on the audio worker.</summary>
internal sealed class AuxiliaryEffectProcessor
{
    private readonly StereoDelay _delay;
    private readonly StereoReverb _reverb;
    private AuxiliaryEffectKind _kind;
    private bool _enabled;
    private bool _configured;

    public AuxiliaryEffectProcessor(int sampleRate = 48000)
    {
        if (sampleRate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _delay = new StereoDelay(sampleRate);
        _reverb = new StereoReverb(sampleRate);
    }

    public void Configure(AuxiliaryEffect settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_configured && (_kind != settings.Kind || _enabled != settings.Enabled))
        {
            _delay.Reset();
            _reverb.Reset();
        }
        _kind = settings.Kind;
        _enabled = settings.Enabled;
        _configured = true;
        _delay.Configure(settings.Delay);
        _reverb.Configure(settings.Reverb);
    }

    public void Process(ReadOnlySpan<float> stereoInput, Span<float> stereoOutput, int frames)
    {
        if (frames < 0 || frames > stereoInput.Length / 2 || frames > stereoOutput.Length / 2)
            throw new ArgumentOutOfRangeException(nameof(frames));
        if (!_enabled)
        {
            stereoOutput[..(frames * 2)].Clear();
            return;
        }
        switch (_kind)
        {
            case AuxiliaryEffectKind.Reverb: _reverb.Process(stereoInput, stereoOutput, frames); break;
            case AuxiliaryEffectKind.Delay: _delay.Process(stereoInput, stereoOutput, frames); break;
            default: stereoOutput[..(frames * 2)].Clear(); break;
        }
    }

    private static float Finite(float value) => float.IsFinite(value) ? Math.Clamp(value, -64, 64) : 0;
    private static float Denormal(float value) => Math.Abs(value) < 1e-20f ? 0 : value;
    private static float Parameter(float value, float minimum, float maximum, float fallback) =>
        Math.Clamp(float.IsFinite(value) ? value : fallback, minimum, maximum);

    private sealed class StereoDelay
    {
        private readonly int _sampleRate;
        private readonly float[] _left, _right;
        private readonly float _smoothing;
        private int _position;
        private float _time, _targetTime, _feedback, _targetFeedback, _pole, _targetPole;
        private float _filterLeft, _filterRight;
        private bool _pingPong, _configured;

        public StereoDelay(int sampleRate)
        {
            _sampleRate = sampleRate;
            _left = new float[sampleRate * 2 + 2];
            _right = new float[_left.Length];
            _smoothing = (float)Math.Exp(-1.0 / (0.02 * sampleRate));
        }

        public void Configure(DelaySettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            _targetTime = Parameter(settings.TimeMs, 0, 2000, 300) * _sampleRate / 1000;
            // A one-sample minimum prevents an algebraic feedback loop at a zero delay setting.
            _targetTime = Math.Max(1, _targetTime);
            _targetFeedback = Parameter(settings.Feedback, 0, 0.95f, 0.3f);
            float cutOff = Parameter(settings.LowPassHz, 100, Math.Min(22000, _sampleRate * 0.49f), 6500);
            _targetPole = (float)Math.Exp(-2 * Math.PI * cutOff / _sampleRate);
            _pingPong = settings.PingPong;
            if (!_configured)
            {
                _time = _targetTime; _feedback = _targetFeedback; _pole = _targetPole; _configured = true;
            }
        }

        public void Process(ReadOnlySpan<float> input, Span<float> output, int frames)
        {
            for (int sample = 0; sample < frames * 2; sample += 2)
            {
                _time = _targetTime + _smoothing * (_time - _targetTime);
                _feedback = _targetFeedback + _smoothing * (_feedback - _targetFeedback);
                _pole = _targetPole + _smoothing * (_pole - _targetPole);
                float delayedLeft = Read(_left, _position, _time);
                float delayedRight = Read(_right, _position, _time);
                float inputLeft = Finite(input[sample]), inputRight = Finite(input[sample + 1]);
                output[sample] = delayedLeft; output[sample + 1] = delayedRight;
                float feedbackLeft = _pingPong ? delayedRight : delayedLeft;
                float feedbackRight = _pingPong ? delayedLeft : delayedRight;
                _filterLeft = Denormal(feedbackLeft + _pole * (_filterLeft - feedbackLeft));
                _filterRight = Denormal(feedbackRight + _pole * (_filterRight - feedbackRight));
                _left[_position] = Finite(inputLeft + _filterLeft * _feedback);
                _right[_position] = Finite(inputRight + _filterRight * _feedback);
                if (++_position == _left.Length) _position = 0;
            }
        }

        public void Reset()
        {
            Array.Clear(_left); Array.Clear(_right); _position = 0;
            _filterLeft = _filterRight = 0; _configured = false;
        }
    }

    private sealed class StereoReverb
    {
        // Unequal, mutually offset delay lengths decorrelate the stereo tail.
        private static readonly int[] CombLengths = [1499, 1601, 1747, 1867, 1999, 2141, 2287, 2423];
        private static readonly int[] AllPassLengths = [251, 379, 557, 709];
        private readonly int _sampleRate;
        private readonly float[] _preLeft, _preRight;
        private readonly Comb[] _combLeft, _combRight;
        private readonly AllPass[] _allPassLeft, _allPassRight;
        private readonly float _smoothing;
        private int _prePosition;
        private float _feedback, _targetFeedback, _damping, _targetDamping, _preDelay, _targetPreDelay, _width, _targetWidth;
        private bool _configured;

        public StereoReverb(int sampleRate)
        {
            _sampleRate = sampleRate;
            _preLeft = new float[sampleRate / 4 + 2]; _preRight = new float[_preLeft.Length];
            _smoothing = (float)Math.Exp(-1.0 / (0.02 * sampleRate));
            _combLeft = new Comb[CombLengths.Length]; _combRight = new Comb[CombLengths.Length];
            for (int index = 0; index < CombLengths.Length; index++)
            {
                _combLeft[index] = new Comb(Scale(CombLengths[index]));
                _combRight[index] = new Comb(Scale(CombLengths[index] + 43));
            }
            _allPassLeft = new AllPass[AllPassLengths.Length]; _allPassRight = new AllPass[AllPassLengths.Length];
            for (int index = 0; index < AllPassLengths.Length; index++)
            {
                _allPassLeft[index] = new AllPass(Scale(AllPassLengths[index]));
                _allPassRight[index] = new AllPass(Scale(AllPassLengths[index] + 19));
            }
        }

        private int Scale(int length) => Math.Max(1, (int)Math.Round(length * _sampleRate / 48000.0));

        public void Configure(ReverbSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            _targetFeedback = 0.45f + Parameter(settings.RoomSize, 0, 1, 0.55f) * 0.49f;
            float baseDamping = Parameter(settings.Damping, 0, 1, 0.4f) * 0.9f;
            _targetDamping = baseDamping == 0 ? 0 : (float)Math.Pow(baseDamping, 48000.0 / _sampleRate);
            _targetPreDelay = Parameter(settings.PreDelayMs, 0, 250, 12) * _sampleRate / 1000;
            _targetWidth = Parameter(settings.Width, 0, 2, 1);
            if (!_configured)
            {
                _feedback = _targetFeedback; _damping = _targetDamping;
                _preDelay = _targetPreDelay; _width = _targetWidth; _configured = true;
            }
        }

        public void Process(ReadOnlySpan<float> input, Span<float> output, int frames)
        {
            for (int sample = 0; sample < frames * 2; sample += 2)
            {
                _feedback = _targetFeedback + _smoothing * (_feedback - _targetFeedback);
                _damping = _targetDamping + _smoothing * (_damping - _targetDamping);
                _preDelay = _targetPreDelay + _smoothing * (_preDelay - _targetPreDelay);
                _width = _targetWidth + _smoothing * (_width - _targetWidth);
                _preLeft[_prePosition] = Finite(input[sample]);
                _preRight[_prePosition] = Finite(input[sample + 1]);
                float leftInput = Read(_preLeft, _prePosition, _preDelay);
                float rightInput = Read(_preRight, _prePosition, _preDelay);
                if (++_prePosition == _preLeft.Length) _prePosition = 0;
                // Each channel receives a small contribution from the other for a connected stereo field.
                float leftFeed = leftInput * 0.75f + rightInput * 0.25f;
                float rightFeed = rightInput * 0.75f + leftInput * 0.25f;
                float left = 0, right = 0;
                for (int index = 0; index < _combLeft.Length; index++)
                {
                    left += _combLeft[index].Process(leftFeed, _feedback, _damping);
                    right += _combRight[index].Process(rightFeed, _feedback, _damping);
                }
                left *= 0.125f; right *= 0.125f;
                for (int index = 0; index < _allPassLeft.Length; index++)
                {
                    left = _allPassLeft[index].Process(left);
                    right = _allPassRight[index].Process(right);
                }
                float mid = (left + right) * 0.5f, side = (left - right) * 0.5f * _width;
                output[sample] = Finite(mid + side); output[sample + 1] = Finite(mid - side);
            }
        }

        public void Reset()
        {
            Array.Clear(_preLeft); Array.Clear(_preRight); _prePosition = 0;
            foreach (var comb in _combLeft) comb.Reset();
            foreach (var comb in _combRight) comb.Reset();
            foreach (var allPass in _allPassLeft) allPass.Reset();
            foreach (var allPass in _allPassRight) allPass.Reset();
            _configured = false;
        }
    }

    private sealed class Comb(int length)
    {
        private readonly float[] _buffer = new float[length];
        private int _position;
        private float _filter;
        public float Process(float input, float feedback, float damping)
        {
            float value = _buffer[_position];
            _filter = Denormal(value + damping * (_filter - value));
            _buffer[_position] = Finite(input + _filter * feedback);
            if (++_position == _buffer.Length) _position = 0;
            return value;
        }
        public void Reset() { Array.Clear(_buffer); _position = 0; _filter = 0; }
    }

    private sealed class AllPass(int length)
    {
        private readonly float[] _buffer = new float[length];
        private int _position;
        public float Process(float input)
        {
            float buffered = _buffer[_position];
            _buffer[_position] = Denormal(input + buffered * 0.5f);
            if (++_position == _buffer.Length) _position = 0;
            return buffered - input;
        }
        public void Reset() { Array.Clear(_buffer); _position = 0; }
    }

    private static float Read(float[] buffer, int position, float delay)
    {
        float read = position - delay;
        if (read < 0) read += buffer.Length;
        int index = (int)read;
        float fraction = read - index;
        int next = index + 1;
        if (next == buffer.Length) next = 0;
        return buffer[index] + (buffer[next] - buffer[index]) * fraction;
    }
}
