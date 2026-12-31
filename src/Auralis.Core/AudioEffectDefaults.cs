namespace Auralis.Core;

/// <summary>Explicitly bypasses audio effects while preserving the mixer routing and device configuration.</summary>
public static class AudioEffectDefaults
{
    /// <remarks>Called only for an explicit reset; loading a saved scene must retain its enabled effects.</remarks>
    public static void DisableAll(MixerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var input in configuration.Inputs) Disable(input.Processing);
        foreach (var output in configuration.Outputs)
        {
            Disable(output.Processing);
            output.Limiter = false;
            output.PeakLimiter.Enabled = false;
        }
        foreach (var effect in configuration.Effects) effect.Enabled = false;
    }

    private static void Disable(ChannelProcessing processing)
    {
        processing.Equalizer.Enabled = false;
        foreach (var band in processing.Equalizer.Bands) band.Enabled = false;
        processing.Gate.Enabled = false;
        processing.Compressor.Enabled = false;
        processing.DeEsser.Enabled = false;
        processing.NoiseReduction.Enabled = false;
        processing.Chorus.Enabled = false;
        processing.Pitch.Enabled = false;
        processing.Multiband.Enabled = false;
        foreach (var band in processing.Multiband.Bands) band.Enabled = false;
        processing.Spatial.Enabled = false;
        processing.Mono = false;
        processing.InvertLeft = false;
        processing.InvertRight = false;
        processing.StereoWidth = 1;
        processing.DelayMs = 0;
        foreach (var trim in processing.ChannelTrims)
        {
            trim.GainDb = 0;
            trim.DelayMs = 0;
            trim.Invert = false;
        }
    }
}
