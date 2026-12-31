using Auralis.Core;

internal static class ChannelTests
{
    public static void Run(Action<string, Action> test)
    {
        test("Channel defaults preserve stereo samples bit exactly", () =>
        {
            var random = new Random(19);
            float[] samples = Enumerable.Range(0, 200000).Select(_ => (float)(random.NextDouble() * 4 - 2)).ToArray();
            float[] original = (float[])samples.Clone();
            var channel = new ChannelProcessor(); channel.Configure(new ChannelProcessing());
            channel.Process(samples, samples.Length / 2);
            Check(samples.AsSpan().SequenceEqual(original), "Default channel modified samples");
        });
        test("Nonfinite channel input is contained", () =>
        {
            float[] samples = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, .2f];
            var channel = new ChannelProcessor(); channel.Configure(new ChannelProcessing()); channel.Process(samples, 2);
            Check(samples.All(float.IsFinite) && samples[0] == 0 && samples[1] == 0 && samples[2] == 0, "Nonfinite samples escaped"); Near(.2f, samples[3], 0);
        });
        test("Mono width and polarity operate independently on stereo", () =>
        {
            float[] mono = [.25f, .75f]; var p = new ChannelProcessing { Mono = true };
            var channel = new ChannelProcessor(); channel.Configure(p); channel.Process(mono, 1);
            Near(.5, mono[0], 0); Near(.5, mono[1], 0);
            p.Mono = false; p.InvertLeft = true; channel.Configure(p); float[] phase = [.25f, .75f]; channel.Process(phase, 1);
            Near(-.25, phase[0], 0); Near(.75, phase[1], 0);
            p.InvertLeft = false; p.StereoWidth = 0; channel.Configure(p); float[] narrow = [.25f, .75f]; channel.Process(narrow, 1);
            Near(.5, narrow[0], 0); Near(.5, narrow[1], 0);
            p.StereoWidth = 2; channel.Configure(p); float[] wide = [.25f, .75f]; channel.Process(wide, 1);
            Near(0, wide[0], 0); Near(1, wide[1], 0);
        });
        test("Parametric peak EQ gives calibrated center gain without channel leakage", () =>
        {
            var p = OneBand(EqFilterType.Peak, 1000, 12);
            var channel = new ChannelProcessor(); channel.Configure(p);
            float[] samples = Tone(1000, 48000, .1f, right: false); double before = Rms(samples, 24000);
            channel.Process(samples, 48000); Near(Math.Pow(10, 12.0 / 20), Rms(samples, 24000) / before, .005);
            Check(Enumerable.Range(0, 48000).All(i => samples[i * 2 + 1] == 0), "EQ leaked left into right");
        });
        test("High pass low pass and notch reject their stop bands", () =>
        {
            foreach (var item in new[] { (EqFilterType.HighPass, 3000f, 100f), (EqFilterType.LowPass, 300f, 8000f), (EqFilterType.Notch, 1000f, 1000f) })
            {
                float[] samples = Tone(item.Item3, 48000); double before = Rms(samples, 24000);
                var channel = new ChannelProcessor(); channel.Configure(OneBand(item.Item1, item.Item2, 0)); channel.Process(samples, 48000);
                Check(Rms(samples, 24000) / before < .01, $"{item.Item1} stopband insufficient");
            }
        });
        test("Low and high shelves reach the configured asymptotic gain", () =>
        {
            foreach (var item in new[] { (EqFilterType.LowShelf, 1000f, 50f, -12f), (EqFilterType.HighShelf, 1000f, 16000f, 12f) })
            {
                float[] samples = Tone(item.Item3, 48000); double before = Rms(samples, 24000);
                var channel = new ChannelProcessor(); channel.Configure(OneBand(item.Item1, item.Item2, item.Item4)); channel.Process(samples, 48000);
                Near(Math.Pow(10, item.Item4 / 20.0), Rms(samples, 24000) / before, .01);
            }
        });
        test("Stereo compressor converges to its threshold ratio curve", () =>
        {
            var p = new ChannelProcessing(); p.Compressor = new() { Enabled = true, ThresholdDb = -18, Ratio = 4, KneeDb = 0, AttackMs = .1f, ReleaseMs = 5 };
            var channel = new ChannelProcessor(); channel.Configure(p);
            float[] samples = Enumerable.Repeat(.5f, 96000).ToArray(); channel.Process(samples, 48000);
            double expectedDb = -18 + (20 * Math.Log10(.5) + 18) / 4;
            Near(Math.Pow(10, expectedDb / 20), samples[^1], .00001);
            Check(channel.CompressorReductionDb > 8 && channel.CompressorReductionDb < 10, "Gain reduction meter differs");
        });
        test("Gate attenuates low level input and opens on a new signal", () =>
        {
            var p = new ChannelProcessing(); p.Gate = new() { Enabled = true, ThresholdDb = -30, Ratio = 4, RangeDb = -80, AttackMs = .1f, HoldMs = 0, ReleaseMs = 5 };
            var channel = new ChannelProcessor(); channel.Configure(p);
            float[] low = Enumerable.Repeat(.001f, 96000).ToArray(); channel.Process(low, 48000); Near(.0000001, low[^1], .00000001);
            float[] high = Enumerable.Repeat(.5f, 24000).ToArray(); channel.Process(high, 12000); Near(.5, high[^1], .00001);
        });
        test("Noise floor expansion applies a bounded configured reduction", () =>
        {
            var p = new ChannelProcessing(); p.NoiseReduction = new() { Enabled = true, ThresholdDb = -40, ReductionDb = 12 };
            var channel = new ChannelProcessor(); channel.Configure(p);
            float[] samples = Enumerable.Repeat(.0001f, 96000).ToArray(); channel.Process(samples, 48000);
            Near(.0001 * Math.Pow(10, -12.0 / 20), samples[^1], .0000001);
        });
        test("De-esser attenuates its sibilance band while preserving low frequencies", () =>
        {
            var p = new ChannelProcessing(); p.DeEsser = new() { Enabled = true, FrequencyHz = 6000, ThresholdDb = -40, Ratio = 8, MaxReductionDb = 12 };
            var channel = new ChannelProcessor(); channel.Configure(p); float[] sibilant = Tone(6000, 48000); double before = Rms(sibilant, 24000);
            channel.Process(sibilant, 48000); Check(Rms(sibilant, 24000) / before < .4, "Sibilance band was not reduced");
            channel = new ChannelProcessor(); channel.Configure(p); float[] low = Tone(100, 48000); before = Rms(low, 24000); channel.Process(low, 48000);
            Near(1, Rms(low, 24000) / before, .01);
        });
        test("Channel delay places impulses correctly across configuration changes", () =>
        {
            var p = new ChannelProcessing { DelayMs = 10 }; var channel = new ChannelProcessor(); channel.Configure(p);
            float[] samples = new float[2048]; samples[0] = 1; samples[1] = -.5f;
            channel.Process(samples.AsSpan(0, 256), 128); channel.Configure(p); channel.Process(samples.AsSpan(256), 896);
            for (int i = 0; i < 1024; i++) { Near(i == 480 ? 1 : 0, samples[i * 2], 0); Near(i == 480 ? -.5 : 0, samples[i * 2 + 1], 0); }
        });
        test("Maximum two second delay wraps without index corruption", () =>
        {
            var channel = new ChannelProcessor(); channel.Configure(new ChannelProcessing { DelayMs = 2000 });
            float[] samples = new float[200000]; samples[0] = .75f; samples[1] = -.25f; channel.Process(samples, 100000);
            Near(.75, samples[192000], 0); Near(-.25, samples[192001], 0);
            Check(samples.Count(x => x != 0) == 2, "Delay duplicated the impulse");
        });
        test("Processing is independent of packet boundaries with state preserved", () =>
        {
            var p = OneBand(EqFilterType.Peak, 900, 6); p.Compressor.Enabled = true; p.DelayMs = 2.1f; p.Chorus.Enabled = true; p.Pitch.Enabled = true; p.Pitch.Semitones = 5;
            float[] whole = Tone(1300, 24000), split = (float[])whole.Clone();
            var a = new ChannelProcessor(); a.Configure(p); var b = new ChannelProcessor(); b.Configure(p); a.Process(whole, 24000);
            for (int frame = 0; frame < 24000; frame += 43)
            {
                int count = Math.Min(43, 24000 - frame); b.Configure(p); b.Process(split.AsSpan(frame * 2, count * 2), count);
            }
            Check(whole.AsSpan().SequenceEqual(split), "Configure or packet boundary reset a processor state");
        });
        test("Enabled channel processing performs no hot path allocations", () =>
        {
            var p = OneBand(EqFilterType.LowShelf, 180, 3); p.Gate.Enabled = p.Compressor.Enabled = p.DeEsser.Enabled = p.NoiseReduction.Enabled = p.Chorus.Enabled = p.Pitch.Enabled = true; p.Pitch.Semitones = 3; p.DelayMs = 15;
            var channel = new ChannelProcessor(); channel.Configure(p); float[] block = Tone(900, 256); channel.Process(block, 256);
            long before = GC.GetAllocatedBytesForCurrentThread(); for (int i = 0; i < 100; i++) channel.Process(block, 256);
            Check(GC.GetAllocatedBytesForCurrentThread() == before, "Audio hot path allocated managed memory"); Check(block.All(float.IsFinite), "Processing produced nonfinite samples");
        });
        test("Channel strip supports 384 kHz with sample-rate-scaled delay", () =>
        {
            var p = new ChannelProcessing { DelayMs = 1 };
            var channel = new ChannelProcessor(384000); channel.Configure(p); float[] impulse = new float[2048]; impulse[0] = .5f; impulse[1] = -.25f;
            channel.Process(impulse, 1024);
            Near(.5, impulse[768], 0); Near(-.25, impulse[769], 0);
            Check(impulse.Count(x => x != 0) == 2, "384 kHz delay timing or channel isolation differs");
        });
    }
    private static ChannelProcessing OneBand(EqFilterType type, float frequency, float gain)
    {
        var p = new ChannelProcessing(); p.Equalizer.Enabled = true; foreach (var band in p.Equalizer.Bands) band.Enabled = false;
        p.Equalizer.Bands[0] = new EqBand { Enabled = true, Type = type, FrequencyHz = frequency, GainDb = gain, Q = .707f }; return p;
    }
    private static float[] Tone(float frequency, int frames, float amplitude = .2f, bool right = true)
    {
        float[] samples = new float[frames * 2]; for (int i = 0; i < frames; i++) { samples[i * 2] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / 48000)); samples[i * 2 + 1] = right ? samples[i * 2] : 0; } return samples;
    }
    private static double Rms(float[] samples, int skip)
    {
        double sum = 0; for (int i = skip; i < samples.Length / 2; i++) sum += (double)samples[i * 2] * samples[i * 2]; return Math.Sqrt(sum / (samples.Length / 2 - skip));
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Near(double expected, double actual, double tolerance) => Check(double.IsFinite(actual) && Math.Abs(expected - actual) <= tolerance, $"Expected {expected}, actual {actual}");
}
