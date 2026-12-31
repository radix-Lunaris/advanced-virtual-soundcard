namespace Auralis.Core;

/// <summary>Compiles rarely entered DSP paths using isolated silent state before an audio worker begins.</summary>
/// <remarks>The CLR and Windows scheduler still do not provide a hard real-time deadline guarantee.</remarks>
internal static class RealtimeDspWarmup
{
    private static readonly Lazy<bool> Prepared = new(Prepare, LazyThreadSafetyMode.ExecutionAndPublication);
    public static void EnsurePrepared() => _ = Prepared.Value;
    private static bool Prepare()
    {
        const int rate = 32000, channels = 8, frames = 16;
        var settings = new ChannelProcessing { DelayMs = 1, Mono = true, StereoWidth = 1.2f };
        settings.Equalizer.Enabled = settings.Gate.Enabled = settings.Compressor.Enabled = true;
        settings.DeEsser.Enabled = settings.NoiseReduction.Enabled = settings.Chorus.Enabled = settings.Pitch.Enabled = true;
        settings.Pitch.Semitones = 3; settings.Multiband.Enabled = settings.Spatial.Enabled = true;
        for (int i = 0; i < 6; i++)
        {
            settings.Equalizer.Bands[i].Enabled = true;
            settings.Equalizer.Bands[i].Type = (EqFilterType)i;
        }
        foreach (var band in settings.Multiband.Bands) band.Enabled = true;
        foreach (var trim in settings.ChannelTrims) trim.DelayMs = 1;
        var data = new float[channels * frames];
        var channel = new MultichannelChannelProcessor(rate, channels, frames);
        channel.PrepareResources(settings); channel.Configure(settings); channel.Process(data, frames);
        var stereoChannel = new ChannelProcessor(rate); stereoChannel.PrepareResources(settings); stereoChannel.Configure(settings);
        stereoChannel.Process(data.AsSpan(0, frames * 2), frames);
        var effect = new MultichannelEffectProcessor(rate, channels, frames);
        var effectSettings = new AuxiliaryEffect { Enabled = true, Kind = AuxiliaryEffectKind.Reverb };
        effect.PrepareResources(effectSettings); effect.Configure(effectSettings); effect.Process(data, data, frames);
        effectSettings.Kind = AuxiliaryEffectKind.Delay; effect.Configure(effectSettings); effect.Process(data, data, frames);
        var stereoEffect = new AuxiliaryEffectProcessor(rate); stereoEffect.Configure(effectSettings);
        stereoEffect.Process(data.AsSpan(0, frames * 2), data.AsSpan(0, frames * 2), frames);
        effectSettings.Kind = AuxiliaryEffectKind.Reverb; stereoEffect.Configure(effectSettings);
        stereoEffect.Process(data.AsSpan(0, frames * 2), data.AsSpan(0, frames * 2), frames);
        var limiter = new SamplePeakLimiter(rate, channels); limiter.Configure(new PeakLimiterSettings { Enabled = true }); limiter.Process(data, frames);
        return true;
    }
}
