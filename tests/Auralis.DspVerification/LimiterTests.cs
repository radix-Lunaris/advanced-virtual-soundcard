using Auralis.Core;

internal static class LimiterTests
{
    public static void Run(Action<string,Action> test)
    {
        test("Lookahead limiter catches first peak and preserves channel ratios",()=>
        {
            var settings=new PeakLimiterSettings{Enabled=true,CeilingDb=-6.0206f,LookaheadMs=1,ReleaseMs=80};var limiter=new SamplePeakLimiter(48000,2);limiter.Configure(settings);
            var data=new float[128*2];data[0]=2;data[1]=1;limiter.Process(data,128);Check(data.Take(48*2).All(x=>x==0),"Lookahead latency incorrect");Near(.5f,data[48*2]);Near(.25f,data[48*2+1]);
            Check(limiter.LatencyFrames==48,"Limiter latency metadata incorrect");
        });
        test("Lookahead limiter bounds changing peaks without nonfinite output",()=>
        {
            var settings=new PeakLimiterSettings{Enabled=true,CeilingDb=-1,LookaheadMs=3};var limiter=new SamplePeakLimiter(48000,8);limiter.Configure(settings);
            var random=new Random(17);var data=Enumerable.Range(0,8192*8).Select(_=>(float)(random.NextDouble()*16-8)).ToArray();limiter.Process(data,8192);
            float ceiling=MathF.Pow(10,-1/20f);Check(data.All(x=>float.IsFinite(x)&&Math.Abs(x)<=ceiling+.000001f),"Limiter exceeded sample peak ceiling");Check(data.Skip(144*8).Any(x=>x!=0),"Limiter produced only silence");
        });
        test("Lookahead limiter state survives configuration and packet boundaries",()=>
        {
            var settings=new PeakLimiterSettings{Enabled=true,LookaheadMs=2.3f};var a=new SamplePeakLimiter(48000,2);var b=new SamplePeakLimiter(48000,2);a.Configure(settings);b.Configure(settings);
            var random=new Random(81);var expected=Enumerable.Range(0,2048*2).Select(_=>(float)(random.NextDouble()*6-3)).ToArray();var actual=(float[])expected.Clone();a.Process(expected,2048);
            for(int f=0;f<2048;f+=128){b.Configure(settings);b.Process(actual.AsSpan(f*2,128*2),128);}Check(expected.AsSpan().SequenceEqual(actual),"Limiter state reset across a packet or parameter snapshot");
        });
        test("Lookahead limiter maximum latency scales to 384 kHz eight channels",()=>
        {
            var settings=new PeakLimiterSettings{Enabled=true,LookaheadMs=10,CeilingDb=0};var limiter=new SamplePeakLimiter(384000,8);limiter.Configure(settings);var data=new float[4096*8];for(int c=0;c<8;c++)data[c]=(c+1)*.5f;limiter.Process(data,4096);
            Check(data.Take(3840*8).All(x=>x==0),"384 kHz lookahead latency incorrect");for(int c=0;c<8;c++)Near((c+1)/8f,data[3840*8+c]);
        });
        test("Lookahead limiter audio path allocates zero managed objects",()=>
        {
            var limiter=new SamplePeakLimiter(48000,8);limiter.Configure(new PeakLimiterSettings{Enabled=true});var block=Enumerable.Repeat(2f,256*8).ToArray();for(int i=0;i<32;i++)limiter.Process(block,256);
            long start=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<256;i++)limiter.Process(block,256);Check(GC.GetAllocatedBytesForCurrentThread()==start,"Limiter allocated in audio path");
        });
        test("Bus lookahead follows bus gain and bus mute suppresses delayed tail",()=>
        {
            var config=MixerConfiguration.CreateDefault(1,1);config.Outputs[0].Limiter=false;config.Outputs[0].GainDb=12;config.Outputs[0].PeakLimiter.Enabled=true;config.Outputs[0].PeakLimiter.LookaheadMs=1;config.Outputs[0].PeakLimiter.CeilingDb=-6.0206f;
            var input=new float[128*2];input[0]=input[1]=1;var output=new float[input.Length];var session=new MixerSession(config,new Dictionary<string,float[]>{{"in-1",input}},new Dictionary<string,float[]>{{"out-1",output}});session.Process(128);Near(.5f,output[48*2]);
            config.Outputs[0].Muted=true;session.UpdateConfiguration(config);session.Process(128);Check(output.All(x=>x==0),"Muted bus leaked lookahead tail");
        });
        test("Lookahead limiter validation rejects invalid settings",()=>
        {
            var config=MixerConfiguration.CreateDefault(1,1);config.Outputs[0].PeakLimiter.LookaheadMs=0;Throws(config.Validate);config.Outputs[0].PeakLimiter.LookaheadMs=3;config.Outputs[0].PeakLimiter.CeilingDb=float.NaN;Throws(config.Validate);
        });
    }
    private static void Check(bool condition,string message){if(!condition)throw new Exception(message);}
    private static void Near(float expected,float actual,float tolerance=.000001f)=>Check(float.IsFinite(actual)&&Math.Abs(expected-actual)<=tolerance,$"Expected {expected}; actual {actual}");
    private static void Throws(Action action){try{action();}catch(InvalidDataException){return;}throw new Exception("Expected invalid data");}
}
