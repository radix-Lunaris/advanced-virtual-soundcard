using Auralis.Core;

internal static class ModulationTests
{
    public static void Run(Action<string,Action> test)
    {
        test("Granular pitch processor shifts dominant tone by octave",()=>
        {
            foreach(float semitones in new[]{-12f,12f})
            {
                var settings=new ChannelProcessing();settings.Pitch.Enabled=true;settings.Pitch.Semitones=semitones;settings.Pitch.Mix=1;
                var processor=new ChannelProcessor(48000);processor.Configure(settings);var data=new float[48000*2];for(int f=0;f<48000;f++)data[f*2]=data[f*2+1]=.25f*MathF.Sin(2*MathF.PI*440*f/48000);processor.Process(data,48000);
                double expected=440*Math.Pow(2,semitones/12.0),bestFrequency=0,bestPower=0;
                for(double frequency=expected-24;frequency<=expected+24;frequency+=1){double power=TonePower(data,24000,12000,frequency);if(power>bestPower){bestPower=power;bestFrequency=frequency;}}
                Check(Math.Abs(bestFrequency-expected)<10,$"Pitch dominant tone {bestFrequency}, expected near {expected}");Check(bestPower>Math.Max(1e-8,TonePower(data,24000,12000,440))*10,"Pitch effect left original tone dominant");
            }
        });
        test("Chorus creates independent continuous stereo modulation",()=>
        {
            var settings=new ChannelProcessing();settings.Chorus.Enabled=true;settings.Chorus.Mix=1;settings.Chorus.RateHz=.8f;settings.Chorus.DepthMs=6;
            var processor=new ChannelProcessor();processor.Configure(settings);var data=new float[48000*2];for(int f=0;f<48000;f++)data[f*2]=data[f*2+1]=.25f*MathF.Sin(2*MathF.PI*997*f/48000);processor.Process(data,48000);
            double difference=0,energy=0;for(int f=12000;f<48000;f++){difference+=Math.Pow(data[f*2]-data[f*2+1],2);energy+=data[f*2]*data[f*2];}
            Check(difference/36000>.005,"Chorus did not create stereo modulation");Check(energy/36000>.01,"Chorus lost signal energy");
        });
        test("Enabled zero semitone pitch preserves samples exactly",()=>
        {
            var settings=new ChannelProcessing();settings.Pitch.Enabled=true;settings.Pitch.Semitones=0;var processor=new ChannelProcessor();processor.Configure(settings);float[] expected=[.125f,-.25f,.75f,-1];var actual=(float[])expected.Clone();processor.Process(actual,2);Check(expected.AsSpan().SequenceEqual(actual),"Zero pitch changed samples");
        });
        test("384 kHz EQ-only processor avoids unused long history allocations",()=>
        {
            _=new ChannelProcessor();long before=GC.GetAllocatedBytesForCurrentThread();var processor=new ChannelProcessor(384000);var settings=new ChannelProcessing();settings.Equalizer.Enabled=true;processor.Configure(settings);long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
            Check(allocated<128*1024,$"EQ-only processor allocated {allocated} bytes of unused histories");
        });
    }
    private static double TonePower(float[] data,int start,int count,double frequency)
    {
        double real=0,imaginary=0;for(int f=0;f<count;f++){double angle=2*Math.PI*frequency*f/48000;double value=data[(start+f)*2]*(.5-.5*Math.Cos(2*Math.PI*f/(count-1)));real+=value*Math.Cos(angle);imaginary-=value*Math.Sin(angle);}return(real*real+imaginary*imaginary)/(count*count);
    }
    private static void Check(bool condition,string message){if(!condition)throw new Exception(message);}
}
