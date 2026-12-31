using Auralis.Core;
using System.Text.Json;
using System.Diagnostics;

int passed = 0, failed = 0;
void Test(string name, Action body)
{
    try { body(); Console.WriteLine($"PASS {name}"); passed++; }
    catch (Exception error) { Console.Error.WriteLine($"FAIL {name}: {error}"); failed++; }
}
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
void Near(float expected, float actual, float tolerance = 0.00001f)
{
    Check(float.IsFinite(actual) && Math.Abs(expected - actual) <= tolerance, $"Expected {expected}, actual {actual}");
}
void Throws<T>(Action body) where T : Exception
{
    try { body(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
Dictionary<string, float[]> Process(MixerConfiguration config, params float[][] buffers)
{
    var inputs = config.Inputs.Select((channel, i) => (channel.Id, Buffer: buffers[i])).ToDictionary(x => x.Id, x => x.Buffer);
    var outputs = config.Outputs.ToDictionary(x => x.Id, _ => new float[buffers[0].Length]);
    MixerDsp.Process(config, inputs, outputs, buffers[0].Length / config.ChannelsPerStrip);
    return outputs;
}

Test("Default installation is three stereo inputs and three buses", () =>
{
    var config = MixerConfiguration.CreateDefault(); config.Validate();
    Check(config.Inputs.Count == 3 && config.Outputs.Count == 3 && config.Routes.Count == 9, "Default topology differs");
    Check(config.Routes.Count(x => x.Enabled) == 3, "Initial routes differ");
    Check(config.Inputs[0].ExpectedDeviceName == "虚拟输入 1", "Driver name contract differs");
});
Test("Every supported installation count has a valid full matrix", () =>
{
    for (int inputs = 1; inputs <= 10; inputs++)
        for (int outputs = 1; outputs <= 10; outputs++)
        {
            var config = MixerConfiguration.CreateDefault(inputs, outputs); config.Validate();
            Check(config.Routes.Count == inputs * outputs, "Incomplete matrix");
        }
});
Test("Counts outside installation bounds are rejected", () =>
{
    Throws<ArgumentOutOfRangeException>(() => MixerConfiguration.CreateDefault(0, 3));
    Throws<ArgumentOutOfRangeException>(() => MixerConfiguration.CreateDefault(11, 3));
    Throws<ArgumentOutOfRangeException>(() => MixerConfiguration.CreateDefault(3, 0));
    Throws<ArgumentOutOfRangeException>(() => MixerConfiguration.CreateDefault(3, 11));
    var config = MixerConfiguration.CreateDefault(); config.Inputs.Clear();
    Throws<InvalidDataException>(config.Validate);
});
Test("Configuration clone preserves values and isolates mutable collections", () =>
{
    var original = MixerConfiguration.CreateDefault(2, 2); original.Inputs[0].GainDb = -4;
    var copy = original.Clone(); copy.Inputs[0].GainDb = 7; copy.Routes.Clear();
    Near(-4, original.Inputs[0].GainDb); Check(original.Routes.Count == 4, "Clone shares routes");
    JsonSerializer.Deserialize<MixerConfiguration>(JsonSerializer.Serialize(original))!.Validate();
});
Test("Invalid IDs, duplicate and dangling routes are rejected", () =>
{
    var c = MixerConfiguration.CreateDefault(); c.Inputs[1].Id = c.Inputs[0].Id; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Outputs[1].Id = c.Outputs[0].Id; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Routes[0].InputId = "missing"; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Routes.Add(new AudioRoute { InputId = "in-1", OutputId = "out-1" }); Throws<InvalidDataException>(c.Validate);
});
Test("Unsafe format and floating point parameters are rejected", () =>
{
    foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -61f, 13f })
    {
        var c = MixerConfiguration.CreateDefault(); c.Inputs[0].GainDb = invalid; Throws<InvalidDataException>(c.Validate);
        c = MixerConfiguration.CreateDefault(); c.Outputs[0].GainDb = invalid; Throws<InvalidDataException>(c.Validate);
        c = MixerConfiguration.CreateDefault(); c.Routes[0].GainDb = invalid; Throws<InvalidDataException>(c.Validate);
    }
    var config = MixerConfiguration.CreateDefault(); config.Inputs[0].Pan = float.NaN; Throws<InvalidDataException>(config.Validate);
    config = MixerConfiguration.CreateDefault(); config.Inputs[0].Pan = 1.1f; Throws<InvalidDataException>(config.Validate);
    config = MixerConfiguration.CreateDefault(); config.SampleRate = 12345; Throws<InvalidDataException>(config.Validate);
    config = MixerConfiguration.CreateDefault(); config.BlockSize = 0; Throws<InvalidDataException>(config.Validate);
    config = MixerConfiguration.CreateDefault(); config.SchemaVersion = 2; Throws<InvalidDataException>(config.Validate);
});
Test("Unity preserves distinct left and right samples", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1);
    var output = Process(c, [0.25f, -0.5f, -0.125f, 0.75f])["out-1"];
    Near(0.25f, output[0]); Near(-0.5f, output[1]); Near(-0.125f, output[2]); Near(0.75f, output[3]);
});
Test("Professional engine rates and channel widths validate including 384 kHz / eight channels", () =>
{
    foreach (int rate in new[] { 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000, 256000, 352800, 384000 })
        foreach (int width in new[] { 2, 4, 6, 8 })
        {
            var config = MixerConfiguration.CreateDefault(10, 10);
            config.SampleRate = rate; config.ChannelsPerStrip = width; config.Validate();
        }
    var invalid = MixerConfiguration.CreateDefault(); invalid.ChannelsPerStrip = 3; Throws<InvalidDataException>(invalid.Validate);
});
Test("Eight-channel identity routing preserves channel isolation at 384 kHz", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 1); config.SampleRate = 384000; config.ChannelsPerStrip = 8;
    float[] samples = Enumerable.Range(1, 16).Select(x => x * 0.025f).ToArray();
    var output = Process(config, samples)["out-1"];
    for (int index = 0; index < samples.Length; index++) Near(samples[index], output[index]);
});
Test("Eight-channel map independently reorders and silences destinations", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 1); config.ChannelsPerStrip = 8;
    config.Routes[0].ChannelMap = [7, 6, 5, 4, 3, 2, 1, -1];
    var output = Process(config, [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f])["out-1"];
    for (int channel = 0; channel < 7; channel++) Near((8 - channel) * 0.1f, output[channel]);
    Near(0, output[7]);
});
Test("Channel matrix applies independent destination-source gains", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 1); config.ChannelsPerStrip = 4;
    config.Routes[0].ChannelMatrix = [0.5f, 0.5f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0.25f, -1, 0, 0, 0];
    var output = Process(config, [0.2f, 0.4f, 0.6f, 0.8f])["out-1"];
    Near(0.3f, output[0]); Near(0.6f, output[1]); Near(0.2f, output[2]); Near(-0.2f, output[3]);
});
Test("Channel maps and matrices reject invalid dimensions, indices and nonfinite gains", () =>
{
    var c = MixerConfiguration.CreateDefault(); c.Routes[0].ChannelMap = [0]; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Routes[0].ChannelMap = [0, 2]; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Routes[0].ChannelMatrix = [1, 0, 0, float.NaN]; Throws<InvalidDataException>(c.Validate);
    c = MixerConfiguration.CreateDefault(); c.Routes[0].ChannelMatrix = [1, 0, 0, 1]; c.Routes[0].ChannelMap = [0, 1]; Throws<InvalidDataException>(c.Validate);
});
Test("Each bus receives only its independently enabled routes", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 2);
    foreach (var route in c.Routes) route.Enabled = route.InputId[3..] == route.OutputId[4..];
    var output = Process(c, [0.2f, 0.3f], [-0.4f, 0.1f]);
    Near(0.2f, output["out-1"][0]); Near(0.3f, output["out-1"][1]);
    Near(-0.4f, output["out-2"][0]); Near(0.1f, output["out-2"][1]);
});
Test("Active inputs sum and disabled routes remain silent", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 2);
    var output = Process(c, [0.2f, -0.4f], [0.3f, 0.1f]);
    Near(0.5f, output["out-1"][0]); Near(-0.3f, output["out-1"][1]); Near(0, output["out-2"][0]);
});
Test("Input, route and output gains compose in decibels", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1);
    c.Inputs[0].GainDb = -6; c.Routes[0].GainDb = -6; c.Outputs[0].GainDb = 6;
    var output = Process(c, [0.5f, -0.5f])["out-1"];
    Near(0.5f * MathF.Pow(10, -6f / 20), output[0]); Near(-output[0], output[1]);
});
Test("Input mute and bus mute silence their paths", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 1); c.Inputs[0].Muted = true;
    Near(0.3f, Process(c, [0.2f, 0.2f], [0.3f, 0.3f])["out-1"][0]);
    c.Outputs[0].Muted = true; Near(0, Process(c, [0.2f, 0.2f], [0.3f, 0.3f])["out-1"][0]);
});
Test("Solo suppresses other inputs while mute remains authoritative", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 1); c.Inputs[0].Solo = true;
    Near(0.2f, Process(c, [0.2f, 0.2f], [0.3f, 0.3f])["out-1"][0]);
    c.Inputs[0].Muted = true; Near(0, Process(c, [0.2f, 0.2f], [0.3f, 0.3f])["out-1"][0]);
});
Test("Stereo balance attenuates the opposite side without crossfeed", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); c.Inputs[0].Pan = -1;
    var output = Process(c, [0.2f, 0.7f])["out-1"]; Near(0.2f, output[0]); Near(0, output[1]);
    c.Inputs[0].Pan = 1; output = Process(c, [0.2f, 0.7f])["out-1"]; Near(0, output[0]); Near(0.7f, output[1]);
});
Test("Enabled ceiling contains overload; disabling preserves float headroom", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 1);
    c.Outputs[0].Limiter = true;
    var output = Process(c, [0.8f, -0.8f], [0.8f, -0.8f])["out-1"]; Near(0.98f, output[0]); Near(-0.98f, output[1]);
    c.Outputs[0].Limiter = false; output = Process(c, [0.8f, -0.8f], [0.8f, -0.8f])["out-1"]; Near(1.6f, output[0]); Near(-1.6f, output[1]);
});
Test("Nonfinite captured samples cannot contaminate output", () =>
{
    var c = MixerConfiguration.CreateDefault(2, 1);
    var output = Process(c, [float.NaN, float.PositiveInfinity], [0.3f, -0.3f])["out-1"];
    Near(0.3f, output[0]); Near(-0.3f, output[1]);
});
Test("Buffers are freshly cleared when routes are removed", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1);
    var input = new Dictionary<string, float[]> { ["in-1"] = [0.4f, 0.6f] };
    var output = new Dictionary<string, float[]> { ["out-1"] = new float[2] };
    MixerDsp.Process(c, input, output, 1); c.Routes.Clear(); MixerDsp.Process(c, input, output, 1);
    Near(0, output["out-1"][0]); Near(0, output["out-1"][1]);
});
Test("Process rejects undersized buffers and invalid frame counts", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1);
    var input = new Dictionary<string, float[]> { ["in-1"] = [0.1f, 0.1f] };
    var output = new Dictionary<string, float[]> { ["out-1"] = new float[2] };
    Throws<ArgumentOutOfRangeException>(() => MixerDsp.Process(c, input, output, -1));
    Throws<ArgumentException>(() => MixerDsp.Process(c, input, output, 2));
});
Test("Ten by ten routing accumulates independently", () =>
{
    var c = MixerConfiguration.CreateDefault(10, 10);
    foreach (var route in c.Routes) route.Enabled = true;
    var blocks = Enumerable.Range(0, 10).Select(_ => new[] { 0.025f, -0.05f }).ToArray();
    foreach (var output in Process(c, blocks).Values) { Near(0.25f, output[0]); Near(-0.5f, output[1]); }
});
Test("Engine can be created, inspected and stopped without opening hardware", () =>
{
    using var engine = new AudioEngine(); Check(!engine.GetStatus().IsRunning, "Engine started implicitly");
    engine.StopAsync().GetAwaiter().GetResult();
});
Test("Actual WASAPI device enumeration produces unique typed endpoint IDs", () =>
{
    using var engine = new AudioEngine();
    var devices = engine.EnumerateDevices();
    Check(devices.Select(x => x.Id).Distinct().Count() == devices.Count, "Duplicate endpoint IDs");
    foreach (var device in devices)
    {
        Check(!string.IsNullOrWhiteSpace(device.Id) && !string.IsNullOrWhiteSpace(device.Name), "Invalid endpoint metadata");
        Check(device.MixSampleRate > 0 && device.Channels > 0, "Invalid mix format metadata");
        Console.WriteLine($"  {(device.IsCapture ? "CAPTURE" : "RENDER")} {device.Name} [{device.MixSampleRate} Hz / {device.Channels}ch]");
    }
    Console.WriteLine($"  Endpoints: {devices.Count}");
});
Test("Missing endpoint fails explicitly and leaves engine stopped", () =>
{
    using var engine = new AudioEngine(); var c = MixerConfiguration.CreateDefault(1, 1);
    c.Inputs[0].DeviceId = "auralis-verification-nonexistent-endpoint";
    bool failedForMissingInput = false;
    try { engine.StartAsync(c).GetAwaiter().GetResult(); }
    catch (InvalidOperationException error)
    {
        Check(error.Message.Contains("找不到输入", StringComparison.Ordinal), $"Unexpected startup failure: {error.Message}");
        failedForMissingInput = true;
    }
    Check(failedForMissingInput, "Nonexistent input did not fail");
    engine.StopAsync().GetAwaiter().GetResult();
    Check(!engine.GetStatus().IsRunning, "Failed start remains running");
});
if (args.Contains("--hardware-smoke", StringComparer.OrdinalIgnoreCase))
{
    string? ArgumentValue(string flag)
    {
        int index = Array.FindIndex(args, value => value.Equals(flag, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{flag} requires an endpoint name fragment.");
        return args[index + 1];
    }
    string? captureName = ArgumentValue("--capture-name"), renderName = ArgumentValue("--render-name");
    var modes = args.Contains("--exclusive-smoke", StringComparer.OrdinalIgnoreCase) ? new[] { false, true } : new[] { false };
    foreach (bool exclusive in modes)
    {
        Test($"Hardware silent {(exclusive ? "exclusive" : "shared")} processing sustains master clock and stops", () =>
        {
            using var engine = new AudioEngine();
            var devices = engine.EnumerateDevices();
            var capture = devices.Where(x => x.IsCapture && (captureName is null || x.Name.Contains(captureName, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.IsDefault).FirstOrDefault()
                ?? throw new InvalidOperationException("Hardware smoke requires an available capture endpoint.");
            var render = devices.Where(x => !x.IsCapture && !x.IsVirtual && (renderName is null || x.Name.Contains(renderName, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.IsDefault).FirstOrDefault()
                ?? throw new InvalidOperationException("Hardware smoke requires an available physical render endpoint.");
            var config = MixerConfiguration.CreateDefault(1, 1);
            config.Inputs[0].DeviceId = capture.Id;
            config.Outputs[0].DeviceId = render.Id;
            config.Outputs[0].Exclusive = exclusive;
            config.Outputs[0].Muted = true;
            Console.WriteLine($"  Input: {capture.Name}; silent output: {render.Name}");
            engine.StartAsync(config).GetAwaiter().GetResult();
            long initialFrames = engine.ProcessedFrames;
            var clock = Stopwatch.StartNew();
            Task.Delay(1600).GetAwaiter().GetResult();
            double seconds = clock.Elapsed.TotalSeconds;
            long frames = engine.ProcessedFrames - initialFrames;
            var status = engine.GetStatus();
            Check(status.IsRunning, $"Engine stopped: {status.Message}");
            double rate = frames / seconds;
            Console.WriteLine($"  {frames} frames / {seconds:F3}s = {rate:F0} frames/s; xruns={status.Xruns}");
            Console.WriteLine($"  {engine.Diagnostics}");
            Check(rate >= 48000 * 0.85 && rate <= 48000 * 1.2, $"Unexpected sustained rate {rate:F0} frames/s");
            Check(status.Outputs.All(x => x.PeakLeft == 0 && x.PeakRight == 0 && x.Rms == 0), "Muted output contains nonzero samples");
            engine.StopAsync().GetAwaiter().GetResult();
            Check(!engine.GetStatus().IsRunning, "Engine did not stop");
        });
    }
}
BusAddressScenarios.Run(Test);
EngineScenarios.Run(Test);
FormatScenarios.Run(Test);
Console.WriteLine($"\nVerification: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
