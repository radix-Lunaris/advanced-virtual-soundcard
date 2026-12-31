using System.Diagnostics;
using Auralis.Core;

internal static class EngineScenarios
{
    internal static void Run(Action<string, Action> test)
    {
        test("Connected providers can reject incompatible configurations before a worker starts", () =>
        {
            using var engine = new AudioEngine();
            var config = External(48000, 2);
            bool reject = true;
            int validations = 0, prepared = 0;
            engine.ConfigurationValidating += snapshot =>
            {
                validations++;
                if (engine.GetStatus().IsRunning || engine.ProcessedFrames != 0) throw new Exception("Validation ran after audio started.");
                if (snapshot.SampleRate != 48000 || snapshot.ChannelsPerStrip != 2) throw new Exception("Validation received the wrong format.");
                if (reject) throw new InvalidOperationException("verification-incompatible-provider");
                snapshot.SampleRate = 12345; // A validator cannot mutate the actual startup snapshot.
            };
            engine.InputsPreparing += (_, _) => Interlocked.Increment(ref prepared);
            try
            {
                engine.StartAsync(config).GetAwaiter().GetResult();
                throw new Exception("Connected-provider rejection was ignored.");
            }
            catch (InvalidOperationException error) when (error.Message == "verification-incompatible-provider") { }
            if (engine.GetStatus().IsRunning || prepared != 0) throw new Exception("Rejected configuration started processing.");
            reject = false;
            engine.StartAsync(config).GetAwaiter().GetResult();
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref prepared) > 0, 1000)) throw new Exception("Engine failed to start after correcting provider configuration.");
            engine.StopAsync().GetAwaiter().GetResult();
            if (validations != 2 || config.SampleRate != 48000) throw new Exception("Validation lifecycle or snapshot isolation failed.");
        });
        test("External native frame clock drives exact partial blocks and pre-DSP inserts", () =>
        {
            using var engine = new AudioEngine();
            var config = External(96000, 4);
            long nativeFrames = 1000, delivered = 0;
            int errors = 0;
            engine.ExternalClockFramePosition = () => Interlocked.Read(ref nativeFrames);
            engine.InputsPreparing += (buffers, frames) => Array.Fill(buffers["in-1"], 0.1f, 0, frames * 4);
            engine.InputsPreparedBeforeDsp += (buffers, frames) =>
            {
                var input = buffers["in-1"];
                for (int i = 0; i < frames * 4; i++)
                {
                    if (input[i] != 0.1f) Interlocked.Increment(ref errors);
                    input[i] *= 2;
                }
            };
            engine.OutputsProcessed += (buffers, frames) =>
            {
                var output = buffers["out-1"];
                for (int i = 0; i < frames * 4; i++) if (Math.Abs(output[i] - 0.2f) > 0.00001f) Interlocked.Increment(ref errors);
                Interlocked.Add(ref delivered, frames);
            };
            engine.StartAsync(config).GetAwaiter().GetResult();
            Thread.Sleep(30);
            if (engine.ProcessedFrames != 0) throw new Exception("Engine ignored the stationary native clock.");
            bool clockChangeRejected = false;
            try { engine.ExternalClockFramePosition = null; } catch (InvalidOperationException) { clockChangeRejected = true; }
            if (!clockChangeRejected) throw new Exception("A live master-clock change was allowed.");
            long total = 0;
            foreach (int block in new[] { 13, 237, 25, 1024, 7 })
            {
                total += block;
                Interlocked.Add(ref nativeFrames, block);
                if (!SpinWait.SpinUntil(() => engine.ProcessedFrames >= total || !engine.GetStatus().IsRunning, 1000)) throw new Exception("Native clock block was not processed.");
            }
            engine.StopAsync().GetAwaiter().GetResult();
            if (errors != 0 || delivered != total || engine.ProcessedFrames != total)
                throw new Exception($"Insert/clock mismatch errors={errors}, delivered={delivered}, expected={total}.");
        });
        test("384 kHz eight-channel internal clock runs providers and all buses", () =>
        {
            using var engine = new AudioEngine();
            var config = External(384000, 8);
            config.Outputs[0].Limiter = false;
            long prepared = 0, delivered = 0;
            int corruption = 0;
            engine.InputsPreparing += (buffers, frames) =>
            {
                var input = buffers["in-1"];
                for (int frame = 0; frame < frames; frame++)
                    for (int channel = 0; channel < 8; channel++)
                    {
                        if (input[frame * 8 + channel] != 0) Interlocked.Increment(ref corruption);
                        input[frame * 8 + channel] = (channel + 1) * 0.025f;
                    }
                Interlocked.Add(ref prepared, frames);
            };
            engine.OutputsProcessed += (buffers, frames) =>
            {
                var output = buffers["out-1"];
                for (int frame = 0; frame < frames; frame++)
                    for (int channel = 0; channel < 8; channel++)
                        if (Math.Abs(output[frame * 8 + channel] - (channel + 1) * 0.025f) > 0.00001f) Interlocked.Increment(ref corruption);
                Interlocked.Add(ref delivered, frames);
            };
            engine.StartAsync(config).GetAwaiter().GetResult();
            long start = engine.ProcessedFrames;
            var clock = Stopwatch.StartNew();
            Thread.Sleep(450);
            double rate = (engine.ProcessedFrames - start) / clock.Elapsed.TotalSeconds;
            engine.StopAsync().GetAwaiter().GetResult();
            if (corruption != 0 || prepared != delivered || prepared == 0) throw new Exception($"Provider corruption={corruption}, prepared={prepared}, delivered={delivered}.");
            if (rate is < 307200 or > 460800) throw new Exception($"Internal 384 kHz clock ran at {rate:F0} frames/s.");
            if (engine.GetStatus().IsRunning) throw new Exception("Internal clock did not stop.");
            Console.WriteLine($"  8ch float32 provider/route exact; {rate:F0} frames/s; {delivered} frames.");
        });
        test("Hot DSP updates prepare large resources off the audio thread and coalesce safely", () =>
        {
            using var engine = new AudioEngine();
            var config = External(384000, 8);
            config.Outputs[0].Limiter = false;
            long nativeFrames = 0, previousEndAllocation = 0, blockStartAllocation = 0, largestAudioAllocation = 0;
            float lastSample = 0;
            engine.ExternalClockFramePosition = () => Interlocked.Read(ref nativeFrames);
            engine.InputsPreparing += (buffers, frames) =>
            {
                long allocation = GC.GetAllocatedBytesForCurrentThread();
                if (previousEndAllocation != 0) largestAudioAllocation = Math.Max(largestAudioAllocation, allocation - previousEndAllocation);
                blockStartAllocation = allocation;
                Array.Fill(buffers["in-1"], 0.25f, 0, frames * 8);
            };
            engine.OutputsProcessed += (buffers, _) =>
            {
                Volatile.Write(ref lastSample, buffers["out-1"][0]);
                long allocation = GC.GetAllocatedBytesForCurrentThread();
                largestAudioAllocation = Math.Max(largestAudioAllocation, allocation - blockStartAllocation);
                previousEndAllocation = allocation;
            };
            engine.StartAsync(config).GetAwaiter().GetResult();
            void Advance()
            {
                long target = Interlocked.Add(ref nativeFrames, 256);
                if (!SpinWait.SpinUntil(() => engine.ProcessedFrames >= target || !engine.GetStatus().IsRunning, 2000)) throw new Exception("Prepared update did not process.");
                if (!engine.GetStatus().IsRunning) throw new Exception(engine.GetStatus().Message);
            }
            Advance();
            var changed = config.Clone();
            changed.Inputs[0].Processing.DelayMs = 2000;
            changed.Inputs[0].Processing.Chorus.Enabled = true;
            changed.Effects[0].Enabled = true;
            changed.Outputs[0].PeakLimiter.Enabled = true;
            // No frame advance occurs between updates: every intermediate plan may be superseded.
            for (int update = 1; update <= 6; update++)
            {
                changed.Inputs[0].GainDb = -update;
                engine.UpdateConfiguration(changed);
            }
            Advance();
            changed = config.Clone(); changed.Inputs[0].GainDb = -6;
            engine.UpdateConfiguration(changed);
            Advance();
            engine.StopAsync().GetAwaiter().GetResult();
            float expected = 0.25f * MathF.Pow(10, -6 / 20f);
            if (Math.Abs(Volatile.Read(ref lastSample) - expected) > 0.00001f) throw new Exception("Coalesced configuration did not reach the final gain/bypass state.");
            // Includes periodic diagnostic/status snapshots as well as plan adoption and DSP.
            // A large delay/effect ring allocation on this thread exceeds this generous bound.
            if (largestAudioAllocation > 131072) throw new Exception($"Audio thread allocated {largestAudioAllocation} bytes while adopting prepared DSP updates.");
            Console.WriteLine($"  384 kHz / 8ch first delay, chorus, FX and limiter enable; largest audio allocation segment {largestAudioAllocation} bytes.");
        });
        test("External provider faults stop explicitly and topology changes require restart", () =>
        {
            using var engine = new AudioEngine();
            var config = External(48000, 2);
            bool updated = false;
            engine.InputsPreparing += (_, _) =>
            {
                if (Volatile.Read(ref updated)) throw new InvalidOperationException("verification-provider-failure");
            };
            engine.StartAsync(config).GetAwaiter().GetResult();
            var changed = config.Clone(); changed.ChannelsPerStrip = 8;
            bool rejected = false;
            try { engine.UpdateConfiguration(changed); } catch (InvalidOperationException) { rejected = true; }
            if (!rejected) throw new Exception("Live channel-width change was accepted.");
            changed = config.Clone(); changed.Inputs[0].GainDb = -3; engine.UpdateConfiguration(changed);
            Volatile.Write(ref updated, true);
            if (!SpinWait.SpinUntil(() => !engine.GetStatus().IsRunning, 2000)) throw new Exception("Provider failure left engine running.");
            if (!engine.GetStatus().Message.Contains("verification-provider-failure", StringComparison.Ordinal)) throw new Exception(engine.GetStatus().Message);
            engine.StopAsync().GetAwaiter().GetResult();
        });
        test("Eight-channel capture conversion preserves packet boundaries and suppresses aliasing", () =>
        {
            const int channels = 8, frames = 9600;
            var source = new float[frames * channels];
            for (int frame = 0; frame < frames; frame++)
                for (int channel = 0; channel < channels; channel++)
                    source[frame * channels + channel] = channel == 7 ? (float)Math.Sin(2 * Math.PI * 32000 * frame / 96000) : (channel + 1) * 0.025f;
            var whole = new StereoRing(12000, channels);
            new CaptureResampler(96000, 48000, channels).Push(source, frames, whole);
            var fragmented = new StereoRing(12000, channels);
            var converter = new CaptureResampler(96000, 48000, channels);
            for (int offset = 0; offset < frames; offset += 43)
            {
                int count = Math.Min(43, frames - offset);
                converter.Push(source.AsSpan(offset * channels, count * channels), count, fragmented);
            }
            if (whole.Count != fragmented.Count) throw new Exception("Resampler frame counts differ.");
            var expected = new float[whole.Count * channels]; var actual = new float[expected.Length];
            whole.Peek(expected, whole.Count); fragmented.Peek(actual, fragmented.Count);
            if (!expected.AsSpan().SequenceEqual(actual)) throw new Exception("Resampler loses history at capture packet boundaries.");
            double aliasEnergy = 0; int countSamples = 0;
            for (int frame = 128; frame < expected.Length / channels; frame++)
            {
                for (int channel = 0; channel < 7; channel++)
                    if (Math.Abs(expected[frame * channels + channel] - (channel + 1) * 0.025f) > 0.00001f) throw new Exception("Resampler channel/DC gain changed.");
                aliasEnergy += Math.Pow(expected[frame * channels + 7], 2); countSamples++;
            }
            double rms = Math.Sqrt(aliasEnergy / countSamples);
            if (rms > 0.001) throw new Exception($"32 kHz out-of-band alias RMS {rms} exceeds filter threshold.");
            Console.WriteLine($"  Packet-exact 8ch 96→48 kHz; 32 kHz alias RMS {rms:E3}.");
        });
    }

    private static MixerConfiguration External(int rate, int channels)
    {
        var config = MixerConfiguration.CreateDefault(1, 1);
        config.SampleRate = rate; config.ChannelsPerStrip = channels;
        config.Inputs[0].DeviceId = "external"; config.Outputs[0].DeviceId = null;
        return config;
    }
}
