using Auralis.Core;

internal static class LiveTests
{
    public static void GainFormats(Probe p)
    {
        foreach (int rate in MixerConfiguration.SupportedSampleRates) foreach (int channels in new[] { 2, 4, 6, 8 })
        {
            var mixer = new LiveMixer(p, channels: channels, rate: rate, block: 128);
            var source = Enumerable.Range(1, channels).Select(channel => channel / 128f).ToArray();
            mixer.Constant(source); mixer.Process(); mixer.ExpectChannels(source, "unity gain");
            foreach (float db in new[] { -60f, -24, -12, -6.0206f, 0, 6.0206f, 12 })
            {
                mixer.Update(c => { c.Inputs[0].GainDb = db; c.Outputs[0].GainDb = c.Routes[0].GainDb = 0; });
                mixer.Process(); mixer.ExpectChannels(source.Select(x => x * LiveMixer.Gain(db)).ToArray(), $"input fader {db} dB, {rate} Hz/{channels}ch");
                mixer.Update(c => { c.Inputs[0].GainDb = 0; c.Outputs[0].GainDb = db; });
                mixer.Process(); mixer.ExpectChannels(source.Select(x => x * LiveMixer.Gain(db)).ToArray(), $"output fader {db} dB");
                mixer.Update(c => { c.Outputs[0].GainDb = 0; c.Routes[0].GainDb = db; });
                mixer.Process(); mixer.ExpectChannels(source.Select(x => x * LiveMixer.Gain(db)).ToArray(), $"send gain {db} dB");
            }
            mixer.Update(c => { c.Inputs[0].GainDb = -6.0206f; c.Routes[0].GainDb = -12.0412f; c.Outputs[0].GainDb = 6.0206f; });
            mixer.Process(); mixer.ExpectChannels(source.Select(x => x * .25f).ToArray(), "input/send/output gain multiply in series");
            p.Check(mixer.Source.Where((value, index) => value != source[index % channels]).Count() == 0, "input buffers remain caller-owned and unchanged");
        }
    }

    public static void MuteSoloPan(Probe p)
    {
        var mixer = new LiveMixer(p, inputs: 2, outputs: 2, channels: 8);
        mixer.Constant(.125f, .25f, .375f, .5f, .625f, .75f, .125f, .25f);
        Array.Fill(mixer.Inputs["in-2"], .0625f);
        var original = mixer.Source.Take(8).ToArray();
        mixer.Process(); mixer.ExpectChannels(original.Select(x => x + .0625f).ToArray(), "two live inputs sum");
        mixer.Update(c => c.Inputs[0].Muted = true); mixer.Process(); mixer.ExpectChannels(Enumerable.Repeat(.0625f, 8).ToArray(), "input mute");
        mixer.Update(c => { c.Inputs[0].Muted = false; c.Inputs[0].Solo = true; }); mixer.Process(); mixer.ExpectChannels(original, "solo excludes other inputs");
        mixer.Update(c => c.Inputs[0].Muted = true); mixer.Process(); mixer.ExpectChannels(new float[8], "muted solo does not leak another input");
        mixer.Update(c => { c.Inputs[0].Muted = false; c.Inputs[0].Solo = false; c.Inputs[1].Muted = true; c.Inputs[0].Pan = -1; });
        var left = (float[])original.Clone(); left[1] = 0; mixer.Process(); mixer.ExpectChannels(left, "pan left affects front pair, preserves extra channels");
        mixer.Update(c => c.Inputs[0].Pan = 1); var right = (float[])original.Clone(); right[0] = 0; mixer.Process(); mixer.ExpectChannels(right, "pan right");
        mixer.Update(c => { c.Inputs[0].Pan = 0; c.Outputs[0].Muted = true; c.Routes.Single(r => r.InputId == "in-1" && r.OutputId == "out-2").Enabled = true; });
        mixer.Process(); mixer.ExpectChannels(new float[8], "output mute");
        p.Check(mixer.Outputs["out-2"].SequenceEqual(mixer.Source), "muting one bus does not mute the second bus");
        mixer.Update(c => c.Outputs[0].Muted = false); mixer.Process(); mixer.ExpectChannels(original, "output unmute");
    }

    public static void RoutesAndMatrices(Probe p)
    {
        foreach (int channels in new[] { 2, 4, 6, 8 })
        {
            var mixer = new LiveMixer(p, outputs: 2, channels: channels);
            var values = Enumerable.Range(1, channels).Select(x => x / 16f).ToArray();
            mixer.Constant(values); mixer.Process();
            mixer.Update(c => c.Routes[0].Enabled = false); mixer.Process(); mixer.ExpectChannels(new float[channels], "route disable clears stale samples");
            mixer.Update(c => { c.Routes[0].Enabled = true; c.Routes[0].ChannelMap = Enumerable.Range(0, channels).Reverse().ToList(); });
            mixer.Process(); mixer.ExpectChannels(values.Reverse().ToArray(), "live channel-map reversal");
            mixer.Update(c =>
            {
                c.Routes[0].ChannelMap = null; c.Routes[0].ChannelMatrix = Enumerable.Repeat(0f, channels * channels).ToList();
                c.Routes[0].ChannelMatrix![0] = .5f; c.Routes[0].ChannelMatrix![1] = .25f; c.Routes[0].ChannelMatrix![channels + channels - 1] = -1;
                c.Routes[0].GainDb = -6.0206f;
            });
            var expected = new float[channels]; expected[0] = (values[0] * .5f + values[1] * .25f) * .5f; expected[1] = -values[^1] * .5f;
            mixer.Process(); mixer.ExpectChannels(expected, "live sparse matrix summation and gain");
            mixer.Update(c => { c.Routes[0].ChannelMatrix = null; c.Routes[0].GainDb = 0; c.Routes[1].Enabled = true; c.Outputs[1].GainDb = -6.0206f; });
            mixer.Process(); mixer.ExpectChannels(values, "route returns to identity");
            p.Check(mixer.Outputs["out-2"].Select((sample, index) => Math.Abs(sample - mixer.Source[index] * .5f)).Max() < .000001, "second-bus send and gain are independent");
            mixer.Update(c => { c.Routes[0].Enabled = false; c.Routes[1].Enabled = false; }); mixer.Process();
            p.Check(mixer.Outputs.Values.All(buffer => buffer.All(x => x == 0)), "all disabled sends produce exact silence");
        }
    }

    public static void Equalizers(Probe p)
    {
        var mixer = new LiveMixer(p);
        double unity = mixer.SineRms(1000);
        mixer.Update(c => { var eq = c.Inputs[0].Processing.Equalizer; eq.Enabled = true; foreach (var band in eq.Bands) band.Enabled = false; eq.Bands[0] = new EqBand { Type = EqFilterType.Peak, FrequencyHz = 1000, GainDb = 12, Q = 2 }; });
        double boosted = mixer.SineRms(1000); p.Near(Db(boosted / unity), 12, "live input EQ boosts measured 1 kHz", .03);
        mixer.Update(c => c.Inputs[0].Processing.Equalizer.Bands[0].GainDb = -12);
        double cut = mixer.SineRms(1000); p.Near(Db(cut / unity), -12, "live EQ gain cut", .03);
        mixer.Update(c => c.Inputs[0].Processing.Equalizer.Bands[0].FrequencyHz = 6000);
        double moved = mixer.SineRms(1000); p.Check(moved > cut * 3, "moving EQ center moves actual frequency response");
        mixer.Update(c => { c.Inputs[0].Processing.Equalizer.Enabled = false; var eq = c.Outputs[0].Processing.Equalizer; eq.Enabled = true; foreach (var band in eq.Bands) band.Enabled = false; eq.Bands[2].Enabled = true; eq.Bands[2].GainDb = 6; });
        p.Near(Db(mixer.SineRms(1000) / unity), 6, "live output EQ boost", .03);
        mixer.Update(c => c.Outputs[0].Processing.Equalizer.Enabled = false);
        p.Near(mixer.SineRms(1000), unity, "EQ bypass restores unity", .000001);
    }

    public static void Compressors(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Constant(.5f); mixer.Process();
        mixer.Update(c => { var compressor = c.Inputs[0].Processing.Compressor; compressor.Enabled = true; compressor.ThresholdDb = -24; compressor.Ratio = 4; compressor.KneeDb = 0; compressor.AttackMs = .1f; compressor.ReleaseMs = 5; });
        mixer.Process(32); float expected = .5f * LiveMixer.Gain((float)(-(-6.020599913 + 24) * .75));
        mixer.ExpectChannels([expected, expected], "compressor reaches calculated static transfer", .00001);
        mixer.Update(c => c.Inputs[0].Processing.Compressor.MakeupDb = 6.0206f); mixer.Process(8);
        mixer.ExpectChannels([expected * 2, expected * 2], "makeup dB changes actual level", .00001);
        mixer.Update(c => c.Inputs[0].Processing.Compressor.Ratio = 1); mixer.Process(64);
        mixer.ExpectChannels([1, 1], "ratio 1 releases gain reduction while retaining makeup", .00001);
        mixer.Update(c => { c.Inputs[0].Processing.Compressor.Enabled = false; var compressor = c.Outputs[0].Processing.Compressor; compressor.Enabled = true; compressor.ThresholdDb = -18; compressor.Ratio = 2; compressor.KneeDb = 0; compressor.AttackMs = .1f; compressor.ReleaseMs = 5; });
        mixer.Process(32); expected = .5f * LiveMixer.Gain((float)(-(-6.020599913 + 18) * .5));
        mixer.ExpectChannels([expected, expected], "output compressor activates live", .00001);
        mixer.Update(c => c.Outputs[0].Processing.Compressor.ThresholdDb = 0); mixer.Process(64); mixer.ExpectChannels([.5f, .5f], "raising threshold releases output compression", .00001);
        mixer.Update(c => c.Outputs[0].Processing.Compressor.Enabled = false); mixer.Process(); mixer.ExpectChannels([.5f, .5f], "compressor bypass");
    }

    public static void GateAndNoise(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Constant(.001f); mixer.Process();
        mixer.Update(c => { var gate = c.Inputs[0].Processing.Gate; gate.Enabled = true; gate.ThresholdDb = -20; gate.RangeDb = -60; gate.Ratio = 4; gate.AttackMs = .1f; gate.HoldMs = 0; gate.ReleaseMs = 5; });
        mixer.Process(128); mixer.ExpectChannels([.000001f, .000001f], "live gate reduces quiet signal to configured range", .00000001);
        mixer.Update(c => c.Inputs[0].Processing.Gate.Enabled = false); mixer.Process(); mixer.ExpectChannels([.001f, .001f], "gate bypass immediately restores quiet source");
        mixer.Update(c => { var noise = c.Inputs[0].Processing.NoiseReduction; noise.Enabled = true; noise.ThresholdDb = -20; noise.ReductionDb = 24; });
        mixer.Process(128); p.Check(mixer.Output.Max(Math.Abs) < .00012, "live noise expander attenuates floor");
        mixer.Update(c => c.Inputs[0].Processing.NoiseReduction.Enabled = false); mixer.Process(); mixer.ExpectChannels([.001f, .001f], "noise reduction bypass restores source");
    }

    public static void ChannelProcessing(Probe p)
    {
        var mixer = new LiveMixer(p, channels: 8); var original = Enumerable.Range(1, 8).Select(x => x / 16f).ToArray(); mixer.Constant(original); mixer.Process();
        mixer.Update(c => { for (int channel = 0; channel < 8; channel++) { c.Inputs[0].Processing.ChannelTrims[channel].GainDb = -6.0206f; c.Inputs[0].Processing.ChannelTrims[channel].Invert = channel % 2 == 1; } });
        mixer.Process(); mixer.ExpectChannels(original.Select((x, channel) => x * (channel % 2 == 0 ? .5f : -.5f)).ToArray(), "every channel responds to trim dB and phase");
        mixer.Update(c => { foreach (var trim in c.Inputs[0].Processing.ChannelTrims) { trim.GainDb = 0; trim.Invert = false; } c.Inputs[0].Processing.Mono = true; });
        mixer.Process();
        // Surround speaker pairs are downmixed independently; center/LFE retain independent values.
        p.Near(mixer.Output[0], (original[0] + original[1]) * .5, "front pair mono left");
        p.Near(mixer.Output[1], mixer.Output[0], "front pair mono right");
        mixer.Update(c => { c.Inputs[0].Processing.Mono = false; c.Inputs[0].Processing.StereoWidth = 0; }); mixer.Process();
        p.Near(mixer.Output[0], (original[0] + original[1]) * .5, "width zero folds front pair");
        mixer.Update(c => { c.Inputs[0].Processing.StereoWidth = 1; c.Outputs[0].Processing.InvertLeft = true; }); mixer.Process(); p.Near(mixer.Output[0], -original[0], "output phase inversion live");
        mixer.Update(c => c.Outputs[0].Processing.InvertLeft = false); mixer.Process(); mixer.ExpectChannels(original, "channel processing bypass restores every original channel");
    }

    public static void Delays(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Silence(); mixer.Process();
        mixer.Update(c => c.Inputs[0].Processing.DelayMs = 10); mixer.Source[0] = mixer.Source[1] = .5f; mixer.Process();
        p.Check(mixer.Output.All(x => x == 0), "activated delay has no early dry sample");
        mixer.Silence(); mixer.Update(c => c.Inputs[0].GainDb = -6.0206f); mixer.Process();
        int index = (480 - 256) * 2; p.Near(mixer.Output[index], .25, "input gain changes preserved pending delayed impulse"); p.Near(mixer.Output[index + 1], .25, "delayed stereo impulse retains both histories");
        p.Check(mixer.Output.Where((_, i) => i != index && i != index + 1).All(x => x == 0), "exact delay position preserved across hot update");
        mixer.Update(c => { c.Inputs[0].GainDb = 0; c.Inputs[0].Processing.DelayMs = 0; c.Outputs[0].Processing.DelayMs = 1; });
        mixer.Source[0] = mixer.Source[1] = .375f; mixer.Process(); p.Near(mixer.Output[48 * 2], .375, "output delay activates without reopening engine");
        mixer.Update(c => c.Outputs[0].Processing.DelayMs = 0); mixer.Constant(.125f); mixer.Process(); mixer.ExpectChannels([.125f, .125f], "zero delay bypass returns immediate output");
    }

    public static void AuxiliaryDelay(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Update(c => { c.Routes[0].Enabled = false; c.Inputs[0].EffectSends["fx-2"] = 0; var fx = c.Effects[1]; fx.Enabled = true; fx.Delay.TimeMs = 1; fx.Delay.Feedback = 0; fx.Delay.PingPong = false; });
        mixer.Silence(); mixer.Source[0] = mixer.Source[1] = .5f; mixer.Process();
        p.Check(mixer.Output.Take(48 * 2).All(x => x == 0), "live aux remains wet-only before delay"); p.Near(mixer.Output[48 * 2], .5, "live aux delay returns impulse at correct sample");
        mixer.Constant(.125f); mixer.Process(16); mixer.ExpectChannels([.125f, .125f], "constant auxiliary baseline");
        mixer.Update(c => { c.Inputs[0].EffectSends["fx-2"] = -6.0206f; c.Outputs[0].EffectReturns["fx-2"] = -6.0206f; c.Effects[1].ReturnGainDb = -6.0206f; c.Outputs[0].GainDb = -6.0206f; });
        mixer.Process(16); mixer.ExpectChannels([.125f / 16, .125f / 16], "send, global return, bus return and bus fader each affect wet dB");
        mixer.Update(c => { c.Inputs[0].EffectSends["fx-2"] = 0; c.Outputs[0].EffectReturns["fx-2"] = 0; c.Effects[1].ReturnGainDb = c.Outputs[0].GainDb = 0; c.Inputs[0].GainDb = -60; });
        mixer.Process(16); mixer.ExpectChannels([.000125f, .000125f], "post-fader auxiliary follows input fader");
        mixer.Update(c => c.Inputs[0].PreFaderEffectSends.Add("fx-2")); mixer.Process(16); mixer.ExpectChannels([.125f, .125f], "pre-fader send is independent of input fader");
        mixer.Update(c => c.Outputs[0].EffectReturns.Remove("fx-2")); mixer.Process(); mixer.ExpectChannels([0, 0], "removing bus effect return silences existing tail immediately");
        mixer.Update(c => { c.Outputs[0].EffectReturns["fx-2"] = 0; c.Effects[1].Enabled = false; }); mixer.Process(); mixer.ExpectChannels([0, 0], "auxiliary bypass exact silence");
        mixer.Update(c => { c.Effects[1].Enabled = true; c.Inputs[0].EffectSends.Remove("fx-2"); c.Inputs[0].PreFaderEffectSends.Clear(); }); mixer.Process(16); mixer.ExpectChannels([0, 0], "removing send stops aux excitation without residual old bypass tail");
    }

    public static void Reverb(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Silence(); mixer.Process();
        mixer.Update(c => { c.Routes[0].Enabled = false; c.Inputs[0].EffectSends["fx-1"] = 0; c.Effects[0].Enabled = true; c.Effects[0].Reverb.PreDelayMs = 0; });
        mixer.Source[0] = .5f; mixer.Source[1] = -.25f; mixer.Process(); mixer.Silence(); double energy = 0;
        for (int block = 0; block < 128; block++) { mixer.Process(); energy += mixer.Output.Sum(x => (double)x * x); }
        p.Check(energy > .00001 && double.IsFinite(energy), "reverb activation creates a finite wet impulse response");
        mixer.Update(c => c.Effects[0].ReturnGainDb = -60); mixer.Process(); p.Check(mixer.Output.Max(Math.Abs) < .001, "wet global return dB attenuates current reverb tail");
        mixer.Update(c => c.Effects[0].Enabled = false); mixer.Process(); mixer.ExpectChannels([0, 0], "reverb bypass clears tail immediately");
        mixer.Update(c => c.Effects[0].Enabled = true); mixer.Process(32); mixer.ExpectChannels([0, 0], "re-enabled reverb does not replay a stale tail");
    }

    public static void Limiter(Probe p)
    {
        var mixer = new LiveMixer(p); mixer.Constant(.75f, -.75f); mixer.Process();
        mixer.Update(c => { c.Inputs[0].GainDb = 6.0206f; c.Outputs[0].Limiter = true; }); mixer.Process(); mixer.ExpectChannels([.98f, -.98f], "bus safety clips after fader gain");
        mixer.Update(c => c.Outputs[0].GainDb = -12.0412f); mixer.Process(); mixer.ExpectChannels([.375f, -.375f], "bus attenuation before safety limiter");
        mixer.Update(c => { c.Outputs[0].Limiter = false; c.Outputs[0].GainDb = 0; }); mixer.Process(); mixer.ExpectChannels([1.5f, -1.5f], "limiter bypass restores unclipped internal Float32 samples");
    }

    public static void SnapshotsAndAllocations(Probe p)
    {
        var mixer = new LiveMixer(p, channels: 8); mixer.Constant(.125f);
        var next = mixer.Configuration.Clone(); next.Inputs[0].GainDb = -6.0206f; mixer.Session.UpdateConfiguration(next);
        next.Inputs[0].GainDb = 12; next.Inputs[0].Muted = true; next.Routes[0].Enabled = false;
        mixer.Process(); mixer.ExpectChannels(Enumerable.Repeat(.0625f, 8).ToArray(), "control-thread snapshot isolates later caller mutation");
        mixer.Update(c => { c.Inputs[0].Processing.Equalizer.Enabled = true; c.Inputs[0].Processing.Compressor.Enabled = true; c.Inputs[0].Processing.DelayMs = 1; c.Inputs[0].EffectSends["fx-2"] = -12; c.Effects[1].Enabled = true; });
        mixer.Process(64); long before = GC.GetAllocatedBytesForCurrentThread(); mixer.Process(128); long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        p.Check(allocated == 0, $"continuous processing allocated {allocated} managed bytes after live activation");
        p.Check(mixer.Output.All(float.IsFinite), "live multi-processor graph output is finite");
    }

    private static double Db(double value) => 20 * Math.Log10(Math.Max(value, 1e-30));
}
