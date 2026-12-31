using Auralis.Core;

namespace Auralis.BridgeAudioIntegrationVerification;

/// <summary>Pure managed signal generation and alignment. This class never opens audio devices.</summary>
internal static class SignalPattern
{
    private const double SymbolsPerSecond = 1500;
    private const float Amplitude = .02f;
    private const double MinimumRms = .00125;
    private const double RequiredCorrelation = .98;
    private const double MaximumError = .1;

    /// <summary>A nonperiodic, channel-specific, low-level waveform whose index survives packet boundaries.</summary>
    internal static void Generate(Span<float> target, int frames, int channels, int sampleRate, long startFrame, uint seed)
    {
        ValidateDimensions(target.Length, frames, channels, sampleRate);
        if (startFrame < 0) throw new ArgumentOutOfRangeException(nameof(startFrame));
        for (int frame = 0; frame < frames; frame++)
        {
            double position = (startFrame + frame) * SymbolsPerSecond / sampleRate;
            long symbol = (long)position;
            double fraction = position - symbol;
            // C1 continuity keeps the identifying energy well below the smallest endpoint Nyquist rate.
            double smooth = fraction * fraction * (3 - 2 * fraction);
            for (int channel = 0; channel < channels; channel++)
            {
                float first = Node(symbol, channel, seed), next = Node(symbol + 1, channel, seed);
                target[frame * channels + channel] = (float)(first + (next - first) * smooth);
            }
        }
    }

    private static float Node(long symbol, int channel, uint seed)
    {
        ulong value = unchecked((ulong)symbol + 0x9E3779B97F4A7C15UL * (uint)(channel + 1) + ((ulong)seed << 32));
        value = unchecked((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL);
        value = unchecked((value ^ (value >> 27)) * 0x94D049BB133111EBUL);
        value ^= value >> 31;
        double unit = (uint)value / (double)uint.MaxValue * 2 - 1;
        return (float)(unit * Amplitude);
    }

    /// <summary>Checks two separated 120-ms windows on every channel after bounded coarse/fine delay search.</summary>
    internal static SignalValidationResult Validate(ReadOnlySpan<float> reference, int referenceFrames, ReadOnlySpan<float> captured, int capturedFrames, int channels, int sampleRate)
    {
        ValidateDimensions(reference.Length, referenceFrames, channels, sampleRate);
        ValidateDimensions(captured.Length, capturedFrames, channels, sampleRate);
        int window = (int)Math.Ceiling(sampleRate * .12);
        if (referenceFrames < window * 3 || capturedFrames < window * 2)
            return Failure("Need at least 360 ms of reference and 240 ms of captured samples.");

        int first = referenceFrames / 5;
        int second = Math.Min(referenceFrames - window, Math.Max(first + window, referenceFrames * 3 / 5));
        int minimumLag = Math.Max(-sampleRate, -first);
        int maximumLag = Math.Min(sampleRate, capturedFrames - second - window);
        if (minimumLag > maximumLag) return Failure("No two complete comparison windows fit within the one-second delay bound.");
        int searchStride = Math.Max(1, sampleRate / 6000);
        int metricStride = Math.Max(1, sampleRate / 12000);
        int bestLag = minimumLag; double bestScore = double.NegativeInfinity;
        // Fewer than 12,002 coarse candidates at every supported rate. Each score uses ~720 samples.
        for (int lag = minimumLag; lag <= maximumLag; lag += searchStride)
        {
            double score = Correlation(reference, captured, channels, first, first + lag, window, searchStride);
            if (score > bestScore) { bestScore = score; bestLag = lag; }
        }
        int coarseLag = bestLag;
        bestScore = double.NegativeInfinity;
        for (int lag = Math.Max(minimumLag, coarseLag - searchStride); lag <= Math.Min(maximumLag, coarseLag + searchStride); lag++)
        {
            double score = Correlation(reference, captured, channels, first, first + lag, window, metricStride);
            if (score > bestScore) { bestScore = score; bestLag = lag; }
        }

        var windows = new List<SignalWindowResult>(channels * 2);
        bool passed = true;
        foreach (int referenceStart in new[] { first, second })
        {
            for (int channel = 0; channel < channels; channel++)
            {
                var metric = Measure(reference, captured, channels, channel, referenceStart, referenceStart + bestLag, window);
                windows.Add(metric);
                passed &= metric.ReferenceRms >= MinimumRms && metric.CapturedRms >= MinimumRms &&
                    metric.Correlation >= RequiredCorrelation && metric.NormalizedError <= MaximumError &&
                    metric.Gain is >= .9 and <= 1.1;
            }
        }
        double minimumCorrelation = windows.Min(item => item.Correlation);
        double maximumError = windows.Max(item => item.NormalizedError);
        double minimumGain = windows.Min(item => item.Gain), maximumGain = windows.Max(item => item.Gain);
        string message = passed
            ? "Two separated waveform windows match on every channel, including amplitude and residual error."
            : "Captured waveform differs from the generated signal, its channel identity, amplitude, or continuity.";
        return new(passed, message, bestLag, window * 2, minimumCorrelation, maximumError, minimumGain, maximumGain, windows);
    }

    private static double Correlation(ReadOnlySpan<float> reference, ReadOnlySpan<float> captured, int channels, int referenceStart, int captureStart, int frames, int stride)
    {
        double dot = 0, referenceEnergy = 0, captureEnergy = 0;
        for (int frame = 0; frame < frames; frame += stride)
        {
            float source = reference[(referenceStart + frame) * channels];
            float target = captured[(captureStart + frame) * channels];
            if (!float.IsFinite(source) || !float.IsFinite(target)) return double.NegativeInfinity;
            dot += (double)source * target; referenceEnergy += (double)source * source; captureEnergy += (double)target * target;
        }
        return referenceEnergy > 1e-12 && captureEnergy > 1e-12 ? dot / Math.Sqrt(referenceEnergy * captureEnergy) : -1;
    }

    private static SignalWindowResult Measure(ReadOnlySpan<float> reference, ReadOnlySpan<float> captured, int channels, int channel, int referenceStart, int captureStart, int frames)
    {
        double dot = 0, referenceEnergy = 0, captureEnergy = 0; bool finite = true;
        for (int frame = 0; frame < frames; frame++)
        {
            float source = reference[(referenceStart + frame) * channels + channel];
            float target = captured[(captureStart + frame) * channels + channel];
            if (!float.IsFinite(source) || !float.IsFinite(target)) { finite = false; continue; }
            dot += (double)source * target; referenceEnergy += (double)source * source; captureEnergy += (double)target * target;
        }
        if (!finite || referenceEnergy <= 1e-12 || captureEnergy <= 1e-12)
            return new(channel, referenceStart, captureStart, frames, -1, 0, 1, Math.Sqrt(referenceEnergy / frames), Math.Sqrt(captureEnergy / frames));
        double gain = dot / referenceEnergy;
        // Least-squares residual still requires the independently checked absolute gain to stay near unity.
        double residual = Math.Max(0, captureEnergy - 2 * gain * dot + gain * gain * referenceEnergy);
        return new(channel, referenceStart, captureStart, frames, dot / Math.Sqrt(referenceEnergy * captureEnergy), gain,
            Math.Sqrt(residual / captureEnergy), Math.Sqrt(referenceEnergy / frames), Math.Sqrt(captureEnergy / frames));
    }

    private static SignalValidationResult Failure(string reason) => new(false, reason, 0, 0, -1, 1, 0, 0, []);

    private static void ValidateDimensions(int length, int frames, int channels, int sampleRate)
    {
        if (frames < 0 || channels is < 1 or > 8 || sampleRate is < 32000 or > 384000 || frames > length / channels)
            throw new ArgumentOutOfRangeException(nameof(frames));
    }

    /// <summary>Pure synthetic checks. No native APIs, enumeration or audio endpoints are involved.</summary>
    internal static IReadOnlyList<string> RunSelfTests()
    {
        var passed = new List<string>();
        void Check(string name, bool condition)
        {
            if (!condition) throw new InvalidOperationException("Signal validator self-test failed: " + name);
            passed.Add(name);
        }
        const int rate = 48000, channels = 2, frames = rate / 2, delay = 1279;
        var source = new float[frames * channels]; Generate(source, frames, channels, rate, 0, 0xC145);
        var fragmented = new float[source.Length];
        for (int frame = 0; frame < frames;)
        {
            int count = Math.Min(frames - frame, frame % 173 + 1);
            Generate(fragmented.AsSpan(frame * channels), count, channels, rate, frame, 0xC145); frame += count;
        }
        Check("Generation is sample-exact across packet boundaries", source.AsSpan().SequenceEqual(fragmented));
        Check("Signal stays at the specified low peak level", source.All(value => float.IsFinite(value) && Math.Abs(value) <= Amplitude));
        var captured = new float[(frames + delay) * channels]; source.CopyTo(captured, delay * channels);
        var matched = Validate(source, frames, captured, frames + delay, channels, rate);
        Check("Positive delay is aligned to one sample", matched.Passed && matched.OffsetFrames == delay);
        var truncated = source.AsSpan(431 * channels).ToArray();
        matched = Validate(source, frames, truncated, frames - 431, channels, rate);
        Check("Truncated capture aligns a negative delay", matched.Passed && matched.OffsetFrames == -431);
        var pcm16 = captured.Select(value => MathF.Round(value * 32768) / 32768).ToArray();
        Check("PCM16 quantization preserves waveform validation", Validate(source, frames, pcm16, frames + delay, channels, rate).Passed);
        Check("Silence is rejected", !Validate(source, frames, new float[captured.Length], frames + delay, channels, rate).Passed);
        Check("Nonzero DC is rejected", !Validate(source, frames, Enumerable.Repeat(.04f, captured.Length).ToArray(), frames + delay, channels, rate).Passed);
        var wrong = new float[source.Length]; Generate(wrong, frames, channels, rate, 0, 0xC146);
        Check("An unrelated test sequence is rejected", !Validate(source, frames, wrong, frames, channels, rate).Passed);
        var swapped = source.ToArray();
        for (int frame = 0; frame < frames; frame++) (swapped[frame * channels], swapped[frame * channels + 1]) = (swapped[frame * channels + 1], swapped[frame * channels]);
        Check("Channel swaps are rejected", !Validate(source, frames, swapped, frames, channels, rate).Passed);
        Check("Amplitude loss is rejected", !Validate(source, frames, source.Select(value => value * .5f).ToArray(), frames, channels, rate).Passed);
        var discontinuous = source.ToArray();
        for (int frame = frames * 3 / 5; frame < frames; frame++)
            for (int channel = 0; channel < channels; channel++) discontinuous[frame * channels + channel] = source[((frame + 13) % frames) * channels + channel];
        Check("A later discontinuity is rejected by the separated window", !Validate(source, frames, discontinuous, frames, channels, rate).Passed);
        const int highRate = 384000, highFrames = highRate / 2, highDelay = 12345, highChannels = 8;
        var high = new float[highFrames * highChannels]; Generate(high, highFrames, highChannels, highRate, 0, 0xF032);
        var highCapture = new float[(highFrames + highDelay) * highChannels]; high.CopyTo(highCapture, highDelay * highChannels);
        matched = Validate(high, highFrames, highCapture, highFrames + highDelay, highChannels, highRate);
        Check("384 kHz eight-channel alignment preserves every channel identity", matched.Passed && matched.OffsetFrames == highDelay);
        foreach (int targetRate in new[] { 44100, 384000 })
        {
            int targetFrames = targetRate / 2;
            var queue = new StereoRing(targetFrames + 512, channels);
            new CaptureResampler(rate, targetRate, channels).Push(source, frames, queue);
            var converted = new float[queue.Count * channels]; queue.Peek(converted, queue.Count);
            const int resampledDelay = 174;
            var nativeCapture = new float[(targetFrames + resampledDelay) * channels];
            Generate(nativeCapture.AsSpan(resampledDelay * channels), targetFrames, channels, targetRate, 0, 0xC145);
            for (int sample = 0; sample < nativeCapture.Length; sample++) nativeCapture[sample] = MathF.Round(nativeCapture[sample] * 32768) / 32768;
            matched = Validate(converted, converted.Length / channels, nativeCapture, nativeCapture.Length / channels, channels, targetRate);
            Check($"48 kHz reference SRC to {targetRate} Hz aligns with independent native PCM16 generation", matched.Passed);
        }
        return passed;
    }
}

internal sealed record SignalWindowResult(int Channel, int ReferenceStartFrame, int CaptureStartFrame, int Frames,
    double Correlation, double Gain, double NormalizedError, double ReferenceRms, double CapturedRms);

internal sealed record SignalValidationResult(bool Passed, string Message, int OffsetFrames, int VerifiedFrames,
    double MinimumCorrelation, double MaximumNormalizedError, double MinimumGain, double MaximumGain, IReadOnlyList<SignalWindowResult> Windows);
