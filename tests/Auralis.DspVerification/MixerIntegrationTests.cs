using Auralis.Core;

internal static class MixerIntegrationTests
{
    public static void Run(Action<string, Action> test)
    {
        test("Mixer default is exact and does not modify caller inputs", () =>
        {
            var config = MixerConfiguration.CreateDefault(2, 1); config.Outputs[0].Limiter = false;
            var first = new float[] { .125f, .25f, -.25f, .125f };
            var second = new float[] { .25f, -.125f, .125f, -.25f };
            var copy = (float[])first.Clone(); var output = new float[4];
            MixerDsp.Process(config, new Dictionary<string,float[]> { ["in-1"] = first, ["in-2"] = second }, new Dictionary<string,float[]> { ["out-1"] = output }, 2);
            Check(output.AsSpan().SequenceEqual(new float[] { .375f,.125f,-.125f,-.125f }), "Incorrect exact default sum");
            Check(first.AsSpan().SequenceEqual(copy), "Mixer mutated an input");
        });
        test("Mixer applies input and bus processing in signal order", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.Outputs[0].Limiter = false;
            config.Inputs[0].Processing.Mono = true; config.Outputs[0].Processing.InvertLeft = true;
            var output = new float[2]; MixerDsp.Process(config, Inputs([.25f,.75f]), Outputs(output), 1);
            Near(-.5f, output[0]); Near(.5f, output[1]);
        });
        test("Eight channel routes provide identity map and destination matrix", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 1); config.ChannelsPerStrip = 8; config.Outputs[0].Limiter = false;
            float[] source = [.1f,.2f,.3f,.4f,.5f,.6f,.7f,.8f]; var output = new float[8];
            MixerDsp.Process(config, Inputs(source), Outputs(output), 1); Check(output.AsSpan().SequenceEqual(source), "8-channel identity failed");
            config.Routes[0].ChannelMap = [7,6,5,4,3,2,1,-1]; MixerDsp.Process(config, Inputs(source), Outputs(output), 1);
            for (int c=0;c<7;c++) Near(source[7-c],output[c]); Near(0,output[7]);
            config.Routes[0].ChannelMap = null; config.Routes[0].ChannelMatrix = Enumerable.Repeat(0f,64).ToList();
            config.Routes[0].ChannelMatrix![0] = .5f; config.Routes[0].ChannelMatrix![1] = .5f; config.Routes[0].ChannelMatrix![8+7] = 1;
            MixerDsp.Process(config, Inputs(source), Outputs(output), 1); Near(.15f,output[0]); Near(.8f,output[1]);
            Check(output.Skip(2).All(x=>x==0), "Silent matrix destinations leaked");
        });
        test("All supported rates and channel widths validate and clone", () =>
        {
            foreach (int rate in MixerConfiguration.SupportedSampleRates) foreach (int channels in new[]{2,4,6,8})
            {
                var config = MixerConfiguration.CreateDefault(1,1); config.SampleRate = rate; config.ChannelsPerStrip = channels; config.Validate();
                var clone = config.Clone(); Check(clone.SampleRate==rate && clone.ChannelsPerStrip==channels, "Format lost in clone");
            }
        });
        test("Continuous mixer preserves delay history across gain changes", () =>
        {
            var config = MixerConfiguration.CreateDefault(1,1); config.Outputs[0].Limiter = false; config.Inputs[0].Processing.DelayMs = 10;
            var source = new float[256*2]; source[0]=source[1]=.5f; var output=new float[source.Length]; var session=new MixerSession(config,Inputs(source),Outputs(output));
            session.Process(256); Check(output.All(x=>x==0),"Early delay output"); Array.Clear(source);
            config.Inputs[0].GainDb = -6.0206f; session.UpdateConfiguration(config); session.Process(256);
            Near(.25f,output[(480-256)*2],.00001f); Near(.25f,output[(480-256)*2+1],.00001f);
        });
        test("384 kHz eight channel processing keeps all channel histories independent", () =>
        {
            var config=MixerConfiguration.CreateDefault(1,1); config.SampleRate=384000; config.ChannelsPerStrip=8; config.Outputs[0].Limiter=false; config.Inputs[0].Processing.DelayMs=1;
            var source=new float[512*8]; for(int c=0;c<8;c++) source[c]=(c+1)/16f; var output=new float[source.Length];
            var session=new MixerSession(config,Inputs(source),Outputs(output)); session.Process(512);
            for(int c=0;c<8;c++) Near(source[c],output[384*8+c],.000001f); Check(output.Take(384*8).All(x=>x==0),"Incorrect high-rate delay length");
        });
        test("384 kHz eight channel 4096-frame blocks preserve boundary samples through live gain and routing updates", () =>
        {
            const int frames = 4096, channels = 8;
            var config = MixerConfiguration.CreateDefault(1, 2);
            config.SampleRate = 384000; config.ChannelsPerStrip = channels; config.BlockSize = frames;
            config.Inputs[0].GainDb = -6.0206f;
            config.Outputs[0].GainDb = -6.0206f;
            config.Outputs[1].GainDb = -6.0206f;
            var firstRoute = config.Routes.Single(route => route.OutputId == "out-1");
            firstRoute.GainDb = -6.0206f; firstRoute.ChannelMap = [7, 6, 5, 4, 3, 2, 1, 0];
            var secondRoute = config.Routes.Single(route => route.OutputId == "out-2");
            var source = new float[frames * channels];
            for (int frame = 0; frame < frames; frame++) for (int channel = 0; channel < channels; channel++)
                source[frame * channels + channel] = ((frame % 29) + 1) * (channel + 1) / 4096f * ((frame + channel) % 2 == 0 ? 1 : -1);
            int[] boundaries = [1023, 1024, 2047, 2048, 4095];
            for (int boundary = 0; boundary < boundaries.Length; boundary++) for (int channel = 0; channel < channels; channel++)
                source[boundaries[boundary] * channels + channel] = (boundary + 1) * (channel + 1) / 128f;
            var original = (float[])source.Clone();
            var first = Enumerable.Repeat(float.NaN, source.Length).ToArray();
            var second = Enumerable.Repeat(float.NaN, source.Length).ToArray();
            var outputs = new Dictionary<string, float[]> { ["out-1"] = first, ["out-2"] = second };
            var session = new MixerSession(config, Inputs(source), outputs);
            session.Process(frames);
            for (int frame = 0; frame < frames; frame++) for (int channel = 0; channel < channels; channel++)
            {
                Near(source[frame * channels + 7 - channel] * .125f, first[frame * channels + channel]);
                Near(0, second[frame * channels + channel], 0);
            }
            config.Inputs[0].GainDb = 0; firstRoute.Enabled = false; secondRoute.Enabled = true;
            secondRoute.ChannelMap = [1, 0, 3, 2, 5, 4, 7, 6];
            session.UpdateConfiguration(config);
            Array.Fill(first, float.NaN); Array.Fill(second, float.NaN);
            session.Process(frames);
            for (int frame = 0; frame < frames; frame++) for (int channel = 0; channel < channels; channel++)
            {
                Near(0, first[frame * channels + channel], 0);
                Near(source[frame * channels + (channel ^ 1)] * .5f, second[frame * channels + channel]);
            }
            Check(source.AsSpan().SequenceEqual(original), "Large-block processing or live routing update modified caller input samples");
        });
        test("Aux delay send return is wet and routes to selected output", () =>
        {
            var config=MixerConfiguration.CreateDefault(1,1); config.Outputs[0].Limiter=false; config.Routes[0].Enabled=false;
            config.Inputs[0].EffectSends["fx-2"]=0; var fx=config.Effects.Single(x=>x.Id=="fx-2"); fx.Enabled=true; fx.Delay.TimeMs=10; fx.Delay.Feedback=0; fx.Delay.PingPong=false; fx.Delay.LowPassHz=22000;
            var source=new float[512*2]; source[0]=source[1]=.5f; var output=new float[source.Length]; var session=new MixerSession(config,Inputs(source),Outputs(output)); session.Process(512);
            Check(output.Take(480*2).All(x=>x==0),"Effect return leaked dry signal"); Check(output[480*2]>.3f,"Aux delay return missing");
            config.Outputs[0].EffectReturns.Remove("fx-2"); session.UpdateConfiguration(config); Array.Clear(source); session.Process(512); Check(output.All(x=>x==0),"Disabled effect return remained audible");
        });
        test("Mixer Process allocates zero managed bytes after warmup", () =>
        {
            var config=MixerConfiguration.CreateDefault(1,1); config.ChannelsPerStrip=8; config.Inputs[0].Processing.Equalizer.Enabled=true; config.Inputs[0].Processing.Compressor.Enabled=true;
            config.Effects[1].Enabled=true; config.Inputs[0].EffectSends["fx-2"]=-12;
            var source=new float[256*8]; var output=new float[source.Length]; var session=new MixerSession(config,Inputs(source),Outputs(output));
            for(int i=0;i<64;i++) session.Process(256); long start=GC.GetAllocatedBytesForCurrentThread(); for(int i=0;i<256;i++) session.Process(256); long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
            Check(allocated==0,$"Audio process allocated {allocated} bytes");
        });
        test("Processing and matrix malformed values reject before audio", () =>
        {
            var config=MixerConfiguration.CreateDefault(1,1); config.Inputs[0].Processing.Equalizer.Bands[0].Q=float.NaN; Throws<InvalidDataException>(config.Validate);
            config=MixerConfiguration.CreateDefault(1,1); config.Effects[0].Delay.Feedback=1; Throws<InvalidDataException>(config.Validate);
            config=MixerConfiguration.CreateDefault(1,1); config.Routes[0].ChannelMatrix=[1,0,0,float.PositiveInfinity]; Throws<InvalidDataException>(config.Validate);
            config=MixerConfiguration.CreateDefault(1,1); config.Routes[0].ChannelMap=[0,1]; config.Routes[0].ChannelMatrix=[1,0,0,1]; Throws<InvalidDataException>(config.Validate);
        });
    }
    private static Dictionary<string,float[]> Inputs(float[] data)=>new(){["in-1"]=data};
    private static Dictionary<string,float[]> Outputs(float[] data)=>new(){["out-1"]=data};
    private static void Check(bool value,string message){if(!value)throw new Exception(message);}
    private static void Near(float expected,float actual,float tolerance=.000001f)=>Check(float.IsFinite(actual)&&Math.Abs(expected-actual)<=tolerance,$"Expected {expected}, actual {actual}");
    private static void Throws<T>(Action action)where T:Exception {try{action();}catch(T){return;}throw new Exception($"Expected {typeof(T).Name}");}
}
