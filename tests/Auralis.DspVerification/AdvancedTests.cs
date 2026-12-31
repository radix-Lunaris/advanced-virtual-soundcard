using Auralis.Core;

internal static class AdvancedTests
{
    public static void Run(Action<string,Action> test)
    {
        test("Surround mono and stereo width never crossfeed center and LFE",()=>
        {
            foreach(int channels in new[]{6,8})
            {
                var settings=new ChannelProcessing{Mono=true};var p=new MultichannelChannelProcessor(48000,channels,1);p.Configure(settings);var data=new float[channels];data[2]=.5f;data[4]=.2f;data[5]=.6f;p.Process(data,1);Near(.5f,data[2]);Near(0,data[3]);Near(.4f,data[4]);Near(.4f,data[5]);
                settings.Mono=false;settings.StereoWidth=2;p.Configure(settings);Array.Clear(data);data[2]=.5f;p.Process(data,1);Near(.5f,data[2]);Near(0,data[3]);
            }
        });
        test("Surround ping-pong aux keeps center and LFE independent",()=>
        {
            var settings=new AuxiliaryEffect{Enabled=true,Kind=AuxiliaryEffectKind.Delay};settings.Delay.TimeMs=1;settings.Delay.Feedback=.5f;settings.Delay.PingPong=true;settings.Delay.LowPassHz=22000;var p=new MultichannelEffectProcessor(48000,8,512);p.Configure(settings);var input=new float[512*8];input[2]=.5f;var output=new float[input.Length];p.Process(input,output,512);
            Check(output.Where((_,s)=>s%8==2).Any(x=>x>.1f),"Center aux missing");Check(output.Where((_,s)=>s%8!=2).All(x=>x==0),"Aux crossed center into LFE or another speaker");
        });
        test("Complementary five-band crossovers reconstruct all eight channels",()=>
        {
            var settings=new ChannelProcessing(); settings.Multiband.Enabled=true; foreach(var band in settings.Multiband.Bands) {band.Ratio=1;band.KneeDb=0;}
            var processor=new AdvancedChannelProcessor(48000,8);processor.Configure(settings);
            var random=new Random(38); var source=Enumerable.Range(0,8000).Select(_=>(float)(random.NextDouble()-.5)).ToArray(); var actual=(float[])source.Clone(); processor.Process(actual,1000);
            for(int s=0;s<source.Length;s++) Near(source[s],actual[s],.0000001f);
        });
        test("Five-band dynamics selectively compresses the low band",()=>
        {
            var settings=new ChannelProcessing();settings.Multiband.Enabled=true;foreach(var band in settings.Multiband.Bands)band.Enabled=false;
            var bass=settings.Multiband.Bands[0];bass.Enabled=true;bass.ThresholdDb=-40;bass.Ratio=20;bass.KneeDb=0;bass.AttackMs=.1f;bass.ReleaseMs=20;
            var low=Enumerable.Repeat(.5f,96000).ToArray();var p=new AdvancedChannelProcessor(48000,2);p.Configure(settings);p.Process(low,48000);
            Check(low.Skip(80000).Max(Math.Abs)<.02f,"Bass compressor did not reduce low band");
            var high=new float[96000];for(int f=0;f<48000;f++)high[f*2]=high[f*2+1]=.25f*MathF.Sin(2*MathF.PI*10000*f/48000);
            p=new AdvancedChannelProcessor(48000,2);p.Configure(settings);p.Process(high,48000);Check(Rms(high.AsSpan(80000))>.16,"Low-band compression damaged the treble");
        });
        test("Speaker point panner addresses center side and rear speakers",()=>
        {
            var settings=new ChannelProcessing();settings.Spatial.Enabled=true;var p=new AdvancedChannelProcessor(48000,8);
            foreach(var pair in new[]{(0f,2),(90f,7),(-150f,4)})
            {
                settings.Spatial.AzimuthDegrees=pair.Item1;p.Configure(settings);var block=Enumerable.Repeat(1f,8).ToArray();p.Process(block,1);
                for(int c=0;c<8;c++)Near(c==pair.Item2?1:0,block[c],.00001f);
            }
            var stereo=new AdvancedChannelProcessor(48000,2);settings.Spatial.AzimuthDegrees=0;stereo.Configure(settings);float[] centered=[1,1];stereo.Process(centered,1);
            Near(MathF.Sqrt(.5f),centered[0]);Near(centered[0],centered[1]);
        });
        test("Per-channel gain polarity and delay preserve independent histories",()=>
        {
            var settings=new ChannelProcessing();settings.ChannelTrims[0].GainDb=-6.0206f;settings.ChannelTrims[1].Invert=true;settings.ChannelTrims[7].DelayMs=1;
            var p=new AdvancedChannelProcessor(48000,8);p.Configure(settings);var first=new float[32*8];for(int c=0;c<8;c++)first[c]=.5f;p.Process(first,32);
            Near(.25f,first[0]);Near(-.5f,first[1]);Near(0,first[7]);p.Configure(settings);var second=new float[32*8];p.Process(second,32);Near(.5f,second[16*8+7]);
            Check(second.Where((_,s)=>s!=16*8+7).All(x=>x==0),"Per-channel delay leaked to another channel");
        });
        test("Independent channel delay scales to 384 kHz",()=>
        {
            var settings=new ChannelProcessing();settings.ChannelTrims[6].DelayMs=1;var p=new AdvancedChannelProcessor(384000,8);p.Configure(settings);var block=new float[512*8];block[6]=.7f;p.Process(block,512);Near(.7f,block[384*8+6]);
            Check(block.Where((_,s)=>s!=384*8+6).All(x=>x==0),"384 kHz channel alignment length incorrect");
        });
        test("Pre-fader aux send bypasses input fader and follows mute",()=>
        {
            float Run(bool pre,bool muted=false)
            {
                var config=MixerConfiguration.CreateDefault(1,1);config.Outputs[0].Limiter=false;config.Routes[0].Enabled=false;config.Inputs[0].GainDb=-12.0412f;config.Inputs[0].Muted=muted;config.Inputs[0].EffectSends["fx-2"]=0;
                if(pre)config.Inputs[0].PreFaderEffectSends.Add("fx-2");var fx=config.Effects[1];fx.Enabled=true;fx.Delay.TimeMs=1;fx.Delay.Feedback=0;fx.Delay.PingPong=false;
                var input=new float[128*2];input[0]=input[1]=.5f;var output=new float[input.Length];MixerDsp.Process(config,new Dictionary<string,float[]>{{"in-1",input}},new Dictionary<string,float[]>{{"out-1",output}},128);return output[48*2];
            }
            float post=Run(false),pre=Run(true);Check(post>.001f,"Postfader delay absent");Near(post*4,pre,.0001f);Near(0,Run(true,true));
        });
        test("Advanced processing is packet independent and allocation free",()=>
        {
            var settings=new ChannelProcessing();settings.Multiband.Enabled=true;settings.Spatial.Enabled=true;settings.Spatial.AzimuthDegrees=35;settings.Spatial.ElevationDegrees=20;settings.ChannelTrims[2].DelayMs=.7f;
            var a=new AdvancedChannelProcessor(48000,8);var b=new AdvancedChannelProcessor(48000,8);a.Configure(settings);b.Configure(settings);
            var random=new Random(99);var original=Enumerable.Range(0,1024*8).Select(_=>(float)(random.NextDouble()-.5)).ToArray();var expected=(float[])original.Clone();a.Process(expected,1024);
            for(int f=0;f<1024;f+=128){b.Configure(settings);b.Process(original.AsSpan(f*8,128*8),128);}Check(expected.AsSpan().SequenceEqual(original),"Advanced state reset at packet boundary");
            for(int i=0;i<32;i++)a.Process(expected,1024);long start=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<64;i++)a.Process(expected,1024);Check(GC.GetAllocatedBytesForCurrentThread()==start,"Advanced Process allocated");
        });
        test("Advanced processing configuration rejects malformed finite ranges",()=>
        {
            var c=MixerConfiguration.CreateDefault(1,1);c.Inputs[0].Processing.Multiband.CrossoverHz[2]=400;Throws(c.Validate);
            c=MixerConfiguration.CreateDefault(1,1);c.Outputs[0].Processing.Spatial.Distance=0;Throws(c.Validate);
            c=MixerConfiguration.CreateDefault(1,1);c.Inputs[0].Processing.ChannelTrims[7].DelayMs=float.NaN;Throws(c.Validate);
            c=MixerConfiguration.CreateDefault(1,1);c.Inputs[0].PreFaderEffectSends.Add("fx-2");Throws(c.Validate);
        });
    }
    private static void Check(bool condition,string message){if(!condition)throw new Exception(message);}
    private static void Near(float expected,float actual,float tolerance=.000001f)=>Check(float.IsFinite(actual)&&Math.Abs(expected-actual)<=tolerance,$"Expected {expected}; actual {actual}");
    private static double Rms(ReadOnlySpan<float> data){double sum=0;foreach(float value in data)sum+=value*value;return Math.Sqrt(sum/data.Length);}
    private static void Throws(Action action){try{action();}catch(InvalidDataException){return;}throw new Exception("Expected invalid data");}
}
