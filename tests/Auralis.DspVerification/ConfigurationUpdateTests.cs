using Auralis.Core;

internal static class ConfigurationUpdateTests
{
    public static void Run(Action<string,Action> test)
    {
        test("Prepared individual processors configure without hidden allocations", () =>
        {
            var settings = new ChannelProcessing(); settings.DelayMs = 1;
            var advanced = new AdvancedChannelProcessor(48000, 8); advanced.PrepareResources(settings);
            long a = GC.GetAllocatedBytesForCurrentThread(); advanced.Configure(settings); long b = GC.GetAllocatedBytesForCurrentThread();
            var basic = new ChannelProcessor(); basic.PrepareResources(settings);
            long c = GC.GetAllocatedBytesForCurrentThread(); basic.Configure(settings); long d = GC.GetAllocatedBytesForCurrentThread();
            var effectSettings = new AuxiliaryEffect { Enabled = true }; var effects = new MultichannelEffectProcessor(48000, 8, 256); effects.PrepareResources(effectSettings);
            long e = GC.GetAllocatedBytesForCurrentThread(); effects.Configure(effectSettings); long f = GC.GetAllocatedBytesForCurrentThread();
            var multi = new MultichannelChannelProcessor(48000, 8, 256); multi.PrepareResources(settings);
            long g = GC.GetAllocatedBytesForCurrentThread(); multi.Configure(settings); long h = GC.GetAllocatedBytesForCurrentThread();
            Check(a == b && c == d && e == f && g == h, $"Prepared configure allocations advanced={b-a}, basic={d-c}, effects={f-e}, multi={h-g}");
        });
        test("Multiband bypass immediately clears displayed gain reduction", () =>
        {
            var settings = new ChannelProcessing(); settings.Multiband.Enabled = true;
            foreach (var band in settings.Multiband.Bands) { band.Enabled = true; band.ThresholdDb = -40; band.Ratio = 20; band.AttackMs = .1f; }
            var processor = new AdvancedChannelProcessor(48000, 2); processor.Configure(settings);
            var block = Enumerable.Repeat(.5f, 4096).ToArray(); processor.Process(block, 2048);
            Check(processor.MultibandReductionDb > 10, "Test did not trigger compression");
            settings.Multiband.Enabled = false; processor.Configure(settings);
            Check(processor.MultibandReductionDb == 0, "Bypassed multiband retained an old reduction");
        });
        test("Preparation does not change running parameters or delay history", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.Outputs[0].Limiter = false;
            config.Inputs[0].Processing.DelayMs = 1; config.Inputs[0].Processing.Equalizer.Enabled = true;
            var inputs = new Dictionary<string,float[]> { [config.Inputs[0].Id] = new float[64 * 2] };
            var output = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[128] };
            var referenceOutput = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[128] };
            var plan = new MixerPlan(config, inputs, output); var reference = new MixerPlan(config, inputs, referenceOutput);
            inputs.Values.First()[0] = .5f; plan.Process(32); reference.Process(32); Array.Clear(inputs.Values.First());
            var changed = config.Clone(); changed.Inputs[0].GainDb = -12; changed.Inputs[0].Processing.DelayMs = 2;
            changed.Inputs[0].Processing.Compressor.Enabled = true; changed.Inputs[0].Processing.Compressor.ThresholdDb = -40;
            var prepared = plan.PrepareUpdate(changed);
            plan.Process(32); reference.Process(32);
            Check(output.Values.First().AsSpan(0,64).SequenceEqual(referenceOutput.Values.First().AsSpan(0,64)), "Prepare mutated running DSP");
            prepared.ApplyConfiguration(); prepared.Process(32);
        });
        test("First large processor activation applies with zero audio-thread allocations", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.SampleRate = 384000; config.ChannelsPerStrip = 8;
            config.Outputs[0].Limiter = false;
            var inputs = new Dictionary<string,float[]> { [config.Inputs[0].Id] = new float[256 * 8] };
            var outputs = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[256 * 8] };
            var plan = new MixerPlan(config, inputs, outputs); plan.ApplyConfiguration(); plan.Process(1);
            var changed = config.Clone(); var processing = changed.Inputs[0].Processing;
            processing.DelayMs = 2000; processing.Chorus.Enabled = true; processing.Pitch.Enabled = true; processing.Pitch.Semitones = 7;
            for (int c = 0; c < 8; c++) processing.ChannelTrims[c].DelayMs = 2000;
            changed.Effects[0].Enabled = true; changed.Effects[1].Enabled = true; changed.Outputs[0].PeakLimiter.Enabled = true;
            var prepared = plan.PrepareUpdate(changed);
            long before = GC.GetAllocatedBytesForCurrentThread(); prepared.ApplyConfiguration(); long afterApply = GC.GetAllocatedBytesForCurrentThread(); prepared.Process(1);
            long allocation = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocation == 0, $"First ApplyConfiguration allocated {allocation} bytes on audio owner; Apply alone={afterApply-before}");
            var off = changed.Clone(); off.Effects[0].Enabled = false; off.Effects[1].Kind = AuxiliaryEffectKind.Reverb;
            prepared = prepared.PrepareUpdate(off);
            before = GC.GetAllocatedBytesForCurrentThread(); prepared.ApplyConfiguration(); afterApply = GC.GetAllocatedBytesForCurrentThread(); prepared.Process(1);
            allocation = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocation == 0, $"FX bypass/kind ApplyConfiguration allocated {allocation} bytes");
        });
        test("Coalesced prepared updates preserve reserved large resources", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.Outputs[0].Limiter = false;
            var inputs = new Dictionary<string,float[]> { [config.Inputs[0].Id] = new float[128] };
            var outputs = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[128] };
            var plan = new MixerPlan(config, inputs, outputs);
            var first = config.Clone(); first.Inputs[0].Processing.Equalizer.Enabled = true;
            var skipped = plan.PrepareUpdate(first);
            var last = first.Clone(); last.Inputs[0].Processing.DelayMs = 1; last.Inputs[0].Processing.ChannelTrims[0].DelayMs = 1;
            last.Effects[1].Enabled = true; last.Effects[1].Delay.TimeMs = 1;
            var applied = skipped.PrepareUpdate(last);
            long before = GC.GetAllocatedBytesForCurrentThread(); applied.ApplyConfiguration(); applied.Process(1);
            Check(GC.GetAllocatedBytesForCurrentThread() == before, $"Coalescing lost prepared resources: {GC.GetAllocatedBytesForCurrentThread()-before}");
            inputs.Values.First()[0] = .5f; applied.Process(32); Array.Clear(inputs.Values.First()); applied.Process(64); applied.Process(32);
            Check(outputs.Values.First().Any(x => x != 0), "Applied final configuration did not retain double-delay impulse");
        });
        test("Concurrent preparation leaves the running audio result unchanged", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.Outputs[0].Limiter = false;
            var inputs = new Dictionary<string,float[]> { [config.Inputs[0].Id] = Enumerable.Repeat(.25f,128).ToArray() };
            var outputs = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[128] };
            var plan = new MixerPlan(config, inputs, outputs);
            var worker = Task.Run(() =>
            {
                var next = plan;
                for (int n = 0; n < 100; n++)
                {
                    var changed = config.Clone(); changed.Inputs[0].Processing.DelayMs = n + 1;
                    changed.Inputs[0].Processing.Chorus.Enabled = true; changed.Inputs[0].Processing.ChannelTrims[n % 2].DelayMs = n + 1;
                    changed.Effects[n % 2].Enabled = true; next = next.PrepareUpdate(changed);
                }
            });
            do { plan.Process(64); Check(outputs.Values.First().All(x => x == .25f), "Preparation changed running output"); } while (!worker.IsCompleted);
            worker.GetAwaiter().GetResult();
        });
        test("Sparse matrix compilation matches dense mathematical mixing", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.ChannelsPerStrip = 8; config.Outputs[0].Limiter = false;
            var matrix = new float[64]; matrix[0] = .5f; matrix[2] = .25f; matrix[8 + 1] = 1; matrix[7 * 8 + 5] = -.3f;
            config.Routes[0].ChannelMatrix = matrix.ToList();
            var source = new float[] { .1f,.2f,.3f,.4f,.5f,.6f,.7f,.8f };
            var inputs = new Dictionary<string,float[]> { [config.Inputs[0].Id] = source };
            var outputs = new Dictionary<string,float[]> { [config.Outputs[0].Id] = new float[8] };
            new MixerPlan(config, inputs, outputs).Process(1);
            for (int d = 0; d < 8; d++)
            {
                float expected = 0; for (int s = 0; s < 8; s++) expected += source[s] * matrix[d*8+s];
                Check(Math.Abs(expected - outputs.Values.First()[d]) < 1e-7, "Sparse compiled matrix changed result");
            }
        });
    }
    private static void Check(bool condition,string message) { if (!condition) throw new InvalidOperationException(message); }
}



