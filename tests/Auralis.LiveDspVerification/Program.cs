using System.Text.Json;
using Auralis.Core;

var results = new List<object>();
int passed = 0, failed = 0, assertions = 0, updates = 0;
Test("Input, output and route dB change real samples at every supported format", LiveTests.GainFormats);
Test("Mute, solo and pan take effect on the next continuous block", LiveTests.MuteSoloPan);
Test("Route enable, channel maps and gain matrices update live", LiveTests.RoutesAndMatrices);
Test("Input and output parametric EQ update the measured frequency response", LiveTests.Equalizers);
Test("Compressor threshold, ratio, makeup and bypass update actual level", LiveTests.Compressors);
Test("Gate and noise reduction can activate and bypass while processing", LiveTests.GateAndNoise);
Test("Per-channel trim, inversion, mono and width update actual samples", LiveTests.ChannelProcessing);
Test("Live delay activation, output delay and updates preserve histories", LiveTests.Delays);
Test("Auxiliary delay send, pre-fader tap, returns and bypass update live", LiveTests.AuxiliaryDelay);
Test("Auxiliary reverb activates and clears its wet tail on bypass", LiveTests.Reverb);
Test("Bus safety limiter and dB update in signal order", LiveTests.Limiter);
Test("Configuration snapshots isolate caller changes and audio processing stays allocation free", LiveTests.SnapshotsAndAllocations);
var report = new
{
    suite = "Auralis.LiveDspVerification", passed, failed, assertions, configurationUpdates = updates,
    scope = "One continuous MixerSession per scenario; real interleaved output samples; no device clients, audio files or playback.",
    everyUpdateChecksSameDeviceTopology = true, results
};
if (args.Length > 0)
{
    string path = Path.GetFullPath(args[0]); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
}
Console.WriteLine($"{(failed == 0 ? "PASS" : "FAIL")}: {passed} scenarios, {failed} failures, {assertions} assertions, {updates} continuous configuration updates.");
Environment.ExitCode = failed == 0 ? 0 : 1;

void Test(string name, Action<Probe> action)
{
    var probe = new Probe();
    try { action(probe); passed++; results.Add(new { name, passed = true, assertions = probe.Assertions, updates = probe.Updates }); Console.WriteLine("PASS: " + name); }
    catch (Exception error) { failed++; results.Add(new { name, passed = false, assertions = probe.Assertions, updates = probe.Updates, error = error.ToString() }); Console.WriteLine("FAIL: " + name + " — " + error.Message); }
    assertions += probe.Assertions; updates += probe.Updates;
}

internal sealed class Probe
{
    public int Assertions { get; private set; }
    public int Updates { get; set; }
    public void Check(bool passed, string message) { Assertions++; if (!passed) throw new InvalidOperationException(message); }
    public void Near(double actual, double expected, string message, double tolerance = .000001)
        => Check(double.IsFinite(actual) && Math.Abs(actual - expected) <= tolerance, $"{message}: actual={actual:G9}, expected={expected:G9}, tolerance={tolerance:G3}");
}

internal sealed class LiveMixer
{
    private readonly Probe _probe;
    public MixerConfiguration Configuration { get; private set; }
    public Dictionary<string, float[]> Inputs { get; }
    public Dictionary<string, float[]> Outputs { get; }
    public MixerSession Session { get; }
    public int Frames => Configuration.BlockSize;
    public int Channels => Configuration.ChannelsPerStrip;
    public float[] Source => Inputs[Configuration.Inputs[0].Id];
    public float[] Output => Outputs[Configuration.Outputs[0].Id];
    public LiveMixer(Probe probe, int inputs = 1, int outputs = 1, int channels = 2, int rate = 48000, int block = 256)
    {
        _probe = probe; Configuration = MixerConfiguration.CreateDefault(inputs, outputs);
        Configuration.ChannelsPerStrip = channels; Configuration.SampleRate = rate; Configuration.BlockSize = block;
        foreach (var input in Configuration.Inputs) input.DeviceId = "external";
        foreach (var output in Configuration.Outputs) { output.DeviceId = "external"; output.Limiter = false; output.Exclusive = false; }
        Inputs = Configuration.Inputs.ToDictionary(x => x.Id, _ => new float[block * channels]);
        Outputs = Configuration.Outputs.ToDictionary(x => x.Id, _ => new float[block * channels]);
        Session = new MixerSession(Configuration, Inputs, Outputs);
    }
    public void Update(Action<MixerConfiguration> change)
    {
        var next = Configuration.Clone(); change(next); next.Validate();
        _probe.Check(AudioEngine.HasSameDeviceTopology(Configuration, next), "DSP-only change unexpectedly requires a device reopen");
        Session.UpdateConfiguration(next); Configuration = next; _probe.Updates++;
    }
    public void Constant(params float[] channelValues)
    {
        for (int frame = 0; frame < Frames; frame++) for (int channel = 0; channel < Channels; channel++)
            Source[frame * Channels + channel] = channelValues[channel % channelValues.Length];
    }
    public void Silence() { foreach (var source in Inputs.Values) Array.Clear(source); }
    public void Process(int blocks = 1) { for (int i = 0; i < blocks; i++) Session.Process(Frames); }
    public void ExpectChannels(float[] values, string message, double tolerance = .000001)
    {
        for (int channel = 0; channel < Channels; channel++)
        {
            double maximumError = 0;
            for (int frame = 0; frame < Frames; frame++)
                maximumError = Math.Max(maximumError, Math.Abs(Output[frame * Channels + channel] - values[channel]));
            _probe.Check(double.IsFinite(maximumError) && maximumError <= tolerance, $"{message}, channel {channel}: max error={maximumError:G9}");
        }
    }
    public double SineRms(double frequency, double amplitude = .05, int settleBlocks = 32, int measuredBlocks = 16)
    {
        long position = 0; double sum = 0; long samples = 0;
        for (int block = 0; block < settleBlocks + measuredBlocks; block++)
        {
            for (int frame = 0; frame < Frames; frame++, position++)
            {
                float value = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * position / Configuration.SampleRate));
                for (int channel = 0; channel < Channels; channel++) Source[frame * Channels + channel] = value;
            }
            Process();
            if (block < settleBlocks) continue;
            for (int frame = 0; frame < Frames; frame++) { sum += (double)Output[frame * Channels] * Output[frame * Channels]; samples++; }
        }
        return Math.Sqrt(sum / samples);
    }
    public static float Gain(float db) => MathF.Pow(10, db / 20);
}
