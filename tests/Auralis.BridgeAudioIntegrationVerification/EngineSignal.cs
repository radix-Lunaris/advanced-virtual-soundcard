namespace Auralis.BridgeAudioIntegrationVerification;

/// <summary>Low-bandwidth engine-path signal and bounded affine-clock analysis; entirely managed.</summary>
internal static class EngineSignal
{
    private const double SymbolsPerSecond = 50;
    private const float Amplitude = .02f;
    private const double MaximumCorrectionPpm = 6000;
    // The finite local windows initialize the fit. This small tolerance permits an
    // exact boundary clock plus sample quantization, never a larger applied correction.
    private const double MaximumEstimatedSkewPpm = 6200;

    internal static float[] Generate(int frames, int channels, int sampleRate, uint seed)
    {
        ValidateDimensions(checked(frames * channels), frames, channels, sampleRate);
        var samples = new float[checked(frames * channels)];
        for (int frame = 0; frame < frames; frame++)
        {
            double position = frame * SymbolsPerSecond / sampleRate;
            long symbol = (long)position; double fraction = position - symbol;
            double smooth = fraction * fraction * (3 - 2 * fraction);
            for (int channel = 0; channel < channels; channel++)
            {
                float current = Node(symbol, channel, seed), next = Node(symbol + 1, channel, seed);
                samples[frame * channels + channel] = (float)(current + (next - current) * smooth);
            }
        }
        return samples;
    }

    private static float Node(long symbol, int channel, uint seed)
    {
        ulong value = unchecked((ulong)symbol + 0x9E3779B97F4A7C15UL * (uint)(channel + 1) + ((ulong)seed << 32));
        value = unchecked((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL);
        value = unchecked((value ^ (value >> 27)) * 0x94D049BB133111EBUL); value ^= value >> 31;
        return (float)(((uint)value / (double)uint.MaxValue * 2 - 1) * Amplitude);
    }

    /// <summary>Fits a single clock skew, bounds the correction, then applies the unchanged strict waveform validator.</summary>
    internal static EngineSignalValidation Validate(float[] reference, int referenceFrames, float[] captured, int capturedFrames, int channels, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(reference); ArgumentNullException.ThrowIfNull(captured);
        ValidateDimensions(reference.Length, referenceFrames, channels, sampleRate);
        ValidateDimensions(captured.Length, capturedFrames, channels, sampleRate);
        int window = (int)Math.Ceiling(sampleRate * .12);
        if (referenceFrames < window * 3 || capturedFrames < window * 2)
            return Failure("Insufficient engine-path data for two complete waveform windows.");
        int first = referenceFrames / 5;
        int second = Math.Min(referenceFrames - window, Math.Max(first + window, referenceFrames * 3 / 5));
        var firstFit = FindLocalLag(reference, referenceFrames, captured, capturedFrames, channels, sampleRate, first, window);
        var secondFit = FindLocalLag(reference, referenceFrames, captured, capturedFrames, channels, sampleRate, second, window);
        if (firstFit.Score < .8 || secondFit.Score < .8)
            return Failure("The engine-path signal has no consistent identifying waveform at both clock-fit anchors.");

        double initialStep = 1 + (secondFit.Delay - firstFit.Delay) / (second - (double)first);
        double initialPpm = (1 / initialStep - 1) * 1_000_000;
        if (!double.IsFinite(initialPpm) || Math.Abs(initialPpm) > 22000)
            return Failure("The estimated engine clock skew is outside the diagnostic fit range.", initialPpm);
        var fit = new ClockFit(firstFit.Delay, initialPpm, double.NegativeInfinity);
        int anchor = first + window / 2;
        int metricStride = Math.Max(1, sampleRate / 1000);
        fit = Refine(reference, captured, capturedFrames, channels, first, second, window, anchor, metricStride, fit,
            rateRadius: 1000, rateStep: 100, delayRadius: sampleRate * .002, delayStep: Math.Max(1, sampleRate * .00025));
        fit = Refine(reference, captured, capturedFrames, channels, first, second, window, anchor, metricStride, fit,
            rateRadius: 100, rateStep: 10, delayRadius: sampleRate * .00025, delayStep: Math.Max(1, sampleRate * .000025));
        fit = Refine(reference, captured, capturedFrames, channels, first, second, window, anchor, metricStride, fit,
            rateRadius: 10, rateStep: 1, delayRadius: sampleRate * .000025, delayStep: Math.Max(1, sampleRate * .0000025));
        if (!double.IsFinite(fit.Score) || Math.Abs(fit.RatePpm) > MaximumEstimatedSkewPpm)
            return Failure("Estimated engine clock skew exceeds the bounded ±6000 ppm correction; waveform verification was rejected.", fit.RatePpm, fit.Delay);

        double appliedPpm = Math.Clamp(fit.RatePpm, -MaximumCorrectionPpm, MaximumCorrectionPpm);
        double captureFramesPerReferenceFrame = 1 / (1 + appliedPpm / 1_000_000);
        int correctedFrames = (int)Math.Floor((capturedFrames - 1) / captureFramesPerReferenceFrame) + 1;
        var corrected = new float[checked(correctedFrames * channels)];
        for (int frame = 0; frame < correctedFrames; frame++)
        {
            double capturePosition = Math.Min(capturedFrames - 1, frame * captureFramesPerReferenceFrame);
            int current = (int)capturePosition, next = Math.Min(current + 1, capturedFrames - 1);
            float fraction = (float)(capturePosition - current);
            for (int channel = 0; channel < channels; channel++)
            {
                float firstValue = captured[current * channels + channel], nextValue = captured[next * channels + channel];
                corrected[frame * channels + channel] = firstValue + (nextValue - firstValue) * fraction;
            }
        }
        var waveform = SignalPattern.Validate(reference, referenceFrames, corrected, correctedFrames, channels, sampleRate);
        return new(waveform.Passed, waveform.Passed
            ? "Engine waveform matches after one bounded affine-clock correction; strict waveform thresholds are unchanged."
            : "Engine waveform fails the strict waveform thresholds after bounded clock correction.", appliedPpm, waveform)
        { EstimatedSkewPpm = fit.RatePpm, EstimatedDelayFrames = fit.Delay };
    }

    private static ClockFit Refine(float[] reference, float[] captured, int capturedFrames, int channels, int first, int second, int window,
        int anchor, int metricStride, ClockFit center, double rateRadius, double rateStep, double delayRadius, double delayStep)
    {
        var best = center with { Score = double.NegativeInfinity };
        for (double ppm = center.RatePpm - rateRadius; ppm <= center.RatePpm + rateRadius + .00001; ppm += rateStep)
        {
            if (Math.Abs(ppm) > 22000) continue;
            for (double delay = center.Delay - delayRadius; delay <= center.Delay + delayRadius + .00001; delay += delayStep)
            {
                double score = AffineCorrelation(reference, captured, capturedFrames, channels, first, second, window, anchor, delay, ppm, metricStride);
                if (score > best.Score) best = new(delay, ppm, score);
            }
        }
        return best;
    }

    private static double AffineCorrelation(float[] reference, float[] captured, int capturedFrames, int channels, int first, int second, int window,
        int anchor, double delay, double ppm, int stride)
    {
        double step = 1 / (1 + ppm / 1_000_000);
        double energyReference = 0, energyCapture = 0, dot = 0;
        for (int section = 0; section < 2; section++)
        {
            int start = section == 0 ? first : second;
            for (int frame = start; frame < start + window; frame += stride)
            {
                double position = anchor + delay + (frame - anchor) * step;
                if (position < 0 || position >= capturedFrames - 1) return double.NegativeInfinity;
                int current = (int)position; float fraction = (float)(position - current);
                for (int channel = 0; channel < channels; channel++)
                {
                    float source = reference[frame * channels + channel];
                    float value = captured[current * channels + channel];
                    float target = value + (captured[(current + 1) * channels + channel] - value) * fraction;
                    if (!float.IsFinite(source) || !float.IsFinite(target)) return double.NegativeInfinity;
                    dot += (double)source * target; energyReference += (double)source * source; energyCapture += (double)target * target;
                }
            }
        }
        return energyReference > 1e-12 && energyCapture > 1e-12 ? dot / Math.Sqrt(energyReference * energyCapture) : -1;
    }

    private static ClockFit FindLocalLag(float[] reference, int referenceFrames, float[] captured, int capturedFrames, int channels, int sampleRate, int start, int window)
    {
        int minimum = Math.Max(-sampleRate, -start), maximum = Math.Min(sampleRate, capturedFrames - start - window);
        int coarseStep = Math.Max(1, sampleRate / 2000), metricStride = Math.Max(1, sampleRate / 1000);
        var best = new ClockFit(0, 0, double.NegativeInfinity);
        for (int lag = minimum; lag <= maximum; lag += coarseStep)
        {
            double score = LocalCorrelation(reference, captured, channels, start, start + lag, window, metricStride);
            if (score > best.Score) best = new(lag, 0, score);
        }
        int coarse = (int)best.Delay;
        int fineStep = Math.Max(1, sampleRate / 20000);
        for (int lag = Math.Max(minimum, coarse - coarseStep); lag <= Math.Min(maximum, coarse + coarseStep); lag += fineStep)
        {
            double score = LocalCorrelation(reference, captured, channels, start, start + lag, window, metricStride);
            if (score > best.Score) best = new(lag, 0, score);
        }
        return best;
    }

    private static double LocalCorrelation(float[] reference, float[] captured, int channels, int referenceStart, int captureStart, int frames, int stride)
    {
        double dot = 0, referenceEnergy = 0, captureEnergy = 0;
        for (int frame = 0; frame < frames; frame += stride)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                float source = reference[(referenceStart + frame) * channels + channel], target = captured[(captureStart + frame) * channels + channel];
                if (!float.IsFinite(source) || !float.IsFinite(target)) return double.NegativeInfinity;
                dot += (double)source * target; referenceEnergy += (double)source * source; captureEnergy += (double)target * target;
            }
        }
        return referenceEnergy > 1e-12 && captureEnergy > 1e-12 ? dot / Math.Sqrt(referenceEnergy * captureEnergy) : -1;
    }

    private static EngineSignalValidation Failure(string message, double estimatedPpm = 0, double delay = 0) =>
        new(false, message, 0, new(false, message, 0, 0, -1, 1, 0, 0, []))
        { EstimatedSkewPpm = double.IsFinite(estimatedPpm) ? estimatedPpm : 0, EstimatedDelayFrames = delay };

    private static void ValidateDimensions(int length, int frames, int channels, int sampleRate)
    {
        if (frames < 0 || channels is < 1 or > 8 || sampleRate is < 32000 or > 384000 || frames > length / channels)
            throw new ArgumentOutOfRangeException(nameof(frames));
    }

    internal static IReadOnlyList<string> RunSelfTests()
    {
        var passed = new List<string>();
        void Check(string name, bool condition)
        {
            if (!condition) throw new InvalidOperationException("Engine signal self-test failed: " + name);
            passed.Add(name);
        }
        const int rate = 48000, channels = 2, frames = 52800, delay = 5383;
        const uint seed = 0xD035AB17;
        var source = Generate(frames, channels, rate, seed);
        Check("Engine waveform is deterministic and stays below .02 peak", source.AsSpan().SequenceEqual(Generate(frames, channels, rate, seed)) && source.All(value => float.IsFinite(value) && Math.Abs(value) <= Amplitude));
        foreach (double warp in new[] { 0, -.006, .006 })
        {
            var captured = Warp(source, frames, channels, delay, warp, rate / 5);
            var result = Validate(source, frames, captured, captured.Length / channels, channels, rate);
            Check($"Engine affine analysis verifies {warp * 1_000_000:+0;-0;0} ppm drift without relaxing waveform thresholds",
                result.Passed && Math.Abs(result.RateCorrectionPpm) <= MaximumCorrectionPpm && Math.Abs(result.EstimatedSkewPpm - warp * 1_000_000) < 100);
        }
        Check("Engine silence is rejected", !Validate(source, frames, new float[(frames + delay) * channels], frames + delay, channels, rate).Passed);
        var wrong = Generate(frames, channels, rate, seed + 1);
        Check("Engine wrong-seed waveform is rejected", !Validate(source, frames, wrong, frames, channels, rate).Passed);
        var attenuated = source.Select(value => value * .5f).ToArray();
        Check("Engine gain error is rejected after clock fitting", !Validate(source, frames, attenuated, frames, channels, rate).Passed);
        var swapped = source.ToArray();
        for (int frame = 0; frame < frames; frame++) (swapped[frame * channels], swapped[frame * channels + 1]) = (swapped[frame * channels + 1], swapped[frame * channels]);
        Check("Engine channel swap is rejected after clock fitting", !Validate(source, frames, swapped, frames, channels, rate).Passed);
        foreach (double warp in new[] { -.012, .012 })
        {
            var captured = Warp(source, frames, channels, delay, warp, rate / 5);
            var result = Validate(source, frames, captured, captured.Length / channels, channels, rate);
            Check($"Engine rejects {warp * 1_000_000:+0;-0} ppm drift outside the permitted correction", !result.Passed && Math.Abs(result.EstimatedSkewPpm) > 10000);
        }
        const int highRate = 384000, highChannels = 8; int highFrames = (int)(highRate * 1.1);
        var high = Generate(highFrames, highChannels, highRate, seed);
        var highCapture = Warp(high, highFrames, highChannels, 17231, .006, highRate / 5);
        var highResult = Validate(high, highFrames, highCapture, highCapture.Length / highChannels, highChannels, highRate);
        Check("Engine 384 kHz eight-channel waveform validates at the drift boundary", highResult.Passed && Math.Abs(highResult.EstimatedSkewPpm - 6000) < 100);
        return passed;
    }

    private static float[] Warp(float[] source, int frames, int channels, int delay, double rateSkew, int tailFrames)
    {
        int outputFrames = delay + (int)Math.Ceiling(frames / (1 + rateSkew)) + tailFrames;
        var captured = new float[checked(outputFrames * channels)];
        for (int frame = delay; frame < outputFrames; frame++)
        {
            double sourcePosition = (frame - delay) * (1 + rateSkew);
            if (sourcePosition >= frames - 1) break;
            int current = (int)sourcePosition; float fraction = (float)(sourcePosition - current);
            for (int channel = 0; channel < channels; channel++)
            {
                float value = source[current * channels + channel];
                float resampled = value + (source[(current + 1) * channels + channel] - value) * fraction;
                captured[frame * channels + channel] = MathF.Round(resampled * 32768) / 32768;
            }
        }
        return captured;
    }

    private sealed record ClockFit(double Delay, double RatePpm, double Score);
}

internal sealed record EngineSignalValidation(bool Passed, string Message, double RateCorrectionPpm, SignalValidationResult Waveform)
{
    public double EstimatedSkewPpm { get; init; }
    public double EstimatedDelayFrames { get; init; }
}
