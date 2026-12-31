using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Auralis.Core;

int passed = 0, failed = 0;
void Test(string name, Action body)
{
    try { body(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error}"); }
}

OutputBusPolicyScenarios.Run(Test);
if (args.Contains("--policy-only", StringComparer.Ordinal))
{
    Console.WriteLine($"{passed} passed, {failed} failed. Pure output policy checks only; no engine was started or audio endpoint opened.");
    return failed == 0 ? 0 : 1;
}

Test("A1 selects its stable output ID, samples and bound device", () =>
{
    var config = Dry(1, 3);
    config.Outputs[0].BusAddress = "A3";
    config.Outputs[1].BusAddress = "A2";
    config.Outputs[2].BusAddress = "A1";
    var a1 = config.Outputs.Single(bus => OutputBusAddressing.GetAddress(config, bus) == "A1");
    Enable(config, "in-1", a1.Id);
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.125f, -0.25f);
    var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16);
    NearBlock(outputs["out-1"], 2, 0, 0);
    NearBlock(outputs["out-2"], 2, 0, 0);
    NearBlock(outputs["out-3"], 2, 0.125f, -0.25f);
    Equal("out-3", a1.Id);
    Equal("render-3", ResolveOutputs(config, Devices(3))[a1.Id]);
});

Test("Three buses carry independent stereo samples", () =>
{
    var config = Dry(3, 3);
    for (int i = 1; i <= 3; i++) Enable(config, $"in-{i}", $"out-{i}");
    var inputs = Inputs(config, 16);
    for (int i = 1; i <= 3; i++) Fill(inputs[$"in-{i}"], 2, i * 0.1f, -i * 0.07f);
    var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16);
    for (int i = 1; i <= 3; i++) NearBlock(outputs[$"out-{i}"], 2, i * 0.1f, -i * 0.07f);
});

Test("One source sends to three buses concurrently with independent gains", () =>
{
    var config = Dry(1, 3);
    Enable(config, "in-1", "out-1", 6); Enable(config, "in-1", "out-2"); Enable(config, "in-1", "out-3", -6);
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.1f, -0.2f);
    var original = (float[])inputs["in-1"].Clone(); var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16);
    for (int i = 1; i <= 3; i++)
    {
        float gain = MathF.Pow(10, (i == 1 ? 6 : i == 3 ? -6 : 0) / 20f);
        NearBlock(outputs[$"out-{i}"], 2, 0.1f * gain, -0.2f * gain);
    }
    if (!original.AsSpan().SequenceEqual(inputs["in-1"])) throw new Exception("Mixing changed source samples.");
});

Test("Multiple inputs sum independently into each destination", () =>
{
    var config = Dry(3, 3);
    Enable(config, "in-1", "out-1"); Enable(config, "in-2", "out-1");
    Enable(config, "in-2", "out-2"); Enable(config, "in-3", "out-2");
    for (int i = 1; i <= 3; i++) Enable(config, $"in-{i}", "out-3");
    var inputs = Inputs(config, 16);
    Fill(inputs["in-1"], 2, 0.1f, -0.02f); Fill(inputs["in-2"], 2, 0.2f, 0.03f); Fill(inputs["in-3"], 2, -0.05f, -0.04f);
    var outputs = Outputs(config, 16); MixerDsp.Process(config, inputs, outputs, 16);
    NearBlock(outputs["out-1"], 2, 0.3f, 0.01f); NearBlock(outputs["out-2"], 2, 0.15f, -0.01f); NearBlock(outputs["out-3"], 2, 0.25f, -0.03f);
});

Test("Disabling one send disconnects only that dry path and clears old samples", () =>
{
    var config = Dry(2, 3);
    foreach (var bus in config.Outputs) Enable(config, "in-1", bus.Id);
    Enable(config, "in-2", "out-2");
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.1f, -0.1f); Fill(inputs["in-2"], 2, 0.2f, -0.2f);
    var outputs = Outputs(config, 16); var session = new MixerSession(config, inputs, outputs); session.Process(16);
    config.Routes.Single(route => route.InputId == "in-1" && route.OutputId == "out-1").Enabled = false;
    config.Routes.Single(route => route.InputId == "in-1" && route.OutputId == "out-2").Enabled = false;
    session.UpdateConfiguration(config); session.Process(16);
    NearBlock(outputs["out-1"], 2, 0, 0); NearBlock(outputs["out-2"], 2, 0.2f, -0.2f); NearBlock(outputs["out-3"], 2, 0.1f, -0.1f);
});

Test("Output list and dictionary reordering cannot redirect routes", () =>
{
    var config = Dry(3, 3);
    for (int i = 1; i <= 3; i++) Enable(config, $"in-{i}", $"out-{i}");
    config.Outputs.Reverse();
    var inputs = Inputs(config, 16);
    for (int i = 1; i <= 3; i++) Fill(inputs[$"in-{i}"], 2, i * 0.1f, i * 0.02f);
    var outputs = new Dictionary<string, float[]> { ["out-2"] = new float[32], ["out-1"] = new float[32], ["out-3"] = new float[32] };
    MixerDsp.Process(config, inputs, outputs, 16);
    for (int i = 1; i <= 3; i++) NearBlock(outputs[$"out-{i}"], 2, i * 0.1f, i * 0.02f);
    var resolved = ResolveOutputs(config, Devices(3));
    for (int i = 1; i <= 3; i++) Equal($"render-{i}", resolved[$"out-{i}"]);
});

Test("Hardware-to-virtual changes clear incompatible device bindings and preserve routes and samples", () =>
{
    var config = Dry(1, 3); Enable(config, "in-1", "out-2");
    Equal("B1", OutputBusAddressing.AssignKind(config, config.Outputs[1], true));
    Equal("out-2", config.Routes.Single(route => route.Enabled).OutputId);
    if (config.Outputs[1].DeviceId is not null || config.Outputs[1].Exclusive) throw new Exception("Changing to B retained an old binding or exclusive mode.");
    Equal("A1", OutputBusAddressing.GetAddress(config, config.Outputs[0])); Equal("A3", OutputBusAddressing.GetAddress(config, config.Outputs[2]));
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.2f, -0.3f); var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16);
    NearBlock(outputs["out-1"], 2, 0, 0); NearBlock(outputs["out-2"], 2, 0.2f, -0.3f); NearBlock(outputs["out-3"], 2, 0, 0);
});

Test("A bus mute clears even warmed lookahead history without muting peers", () =>
{
    var config = Dry(1, 3); foreach (var bus in config.Outputs) Enable(config, "in-1", bus.Id);
    config.Outputs[0].PeakLimiter.Enabled = true;
    var inputs = Inputs(config, 256); Fill(inputs["in-1"], 2, 0.25f, -0.25f); var outputs = Outputs(config, 256);
    var session = new MixerSession(config, inputs, outputs);
    for (int block = 0; block < 8; block++) session.Process(256);
    if (!outputs["out-1"].Any(sample => sample != 0)) throw new Exception("Lookahead path never warmed.");
    config.Outputs[0].Muted = true; session.UpdateConfiguration(config); session.Process(256);
    NearBlock(outputs["out-1"], 2, 0, 0); NearBlock(outputs["out-2"], 2, 0.25f, -0.25f); NearBlock(outputs["out-3"], 2, 0.25f, -0.25f);
});

Test("Input mute removes that source from every send while preserving other inputs", () =>
{
    var config = Dry(2, 3); foreach (var route in config.Routes) route.Enabled = true; config.Inputs[0].Muted = true;
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.6f, -0.6f); Fill(inputs["in-2"], 2, 0.1f, -0.1f); var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16); foreach (var bus in config.Outputs) NearBlock(outputs[bus.Id], 2, 0.1f, -0.1f);
});

Test("All supported strip widths keep three buses and channel indices independent", () =>
{
    foreach (int channels in new[] { 2, 4, 6, 8 })
    {
        var config = Dry(3, 3); config.ChannelsPerStrip = channels;
        for (int i = 1; i <= 3; i++) Enable(config, $"in-{i}", $"out-{i}");
        var inputs = Inputs(config, 16); var outputs = Outputs(config, 16);
        for (int input = 1; input <= 3; input++) for (int frame = 0; frame < 16; frame++) for (int channel = 0; channel < channels; channel++)
            inputs[$"in-{input}"][frame * channels + channel] = input * 0.1f + channel * 0.01f;
        MixerDsp.Process(config, inputs, outputs, 16);
        for (int bus = 1; bus <= 3; bus++) for (int frame = 0; frame < 16; frame++) for (int channel = 0; channel < channels; channel++)
            Near(outputs[$"out-{bus}"][frame * channels + channel], bus * 0.1f + channel * 0.01f);
    }
});

Test("Actual output resolver binds three distinct devices by ID, independent of names", () =>
{
    var config = Dry(1, 3);
    var devices = Devices(3).Reverse().ToList();
    devices.Add(new AudioDeviceInfo("capture", "Same name", true, false, 48000, 2, true));
    var resolved = ResolveOutputs(config, devices);
    for (int i = 1; i <= 3; i++) Equal($"render-{i}", resolved[$"out-{i}"]);
});

Test("Default endpoint aliases cannot silently open one device for two buses", () =>
{
    var config = Dry(1, 3); config.Outputs[0].DeviceId = "default"; config.Outputs[1].DeviceId = "render-1";
    Throws<InvalidOperationException>(() => ResolveOutputs(config, Devices(3)), "只能由一条总线");
});

Test("Missing and capture-only endpoint IDs cannot redirect to another playback endpoint", () =>
{
    var config = Dry(1, 1); config.Outputs[0].DeviceId = "absent";
    Throws<InvalidOperationException>(() => ResolveOutputs(config, Devices(1)), "找不到输出");
    config.Outputs[0].DeviceId = "capture-only";
    Throws<InvalidOperationException>(() => ResolveOutputs(config, [new AudioDeviceInfo("capture-only", "Same name", true, false, 48000, 2, true)]), "找不到输出");
});

Test("Unbound and external buses still mix while opening no playback device", () =>
{
    var config = Dry(1, 3); config.Outputs[0].DeviceId = null; config.Outputs[1].DeviceId = "external"; config.Outputs[2].DeviceId = " ";
    foreach (var bus in config.Outputs) Enable(config, "in-1", bus.Id);
    if (ResolveOutputs(config, []).Count != 0) throw new Exception("A software-only bus resolved a hardware endpoint.");
    var inputs = Inputs(config, 16); Fill(inputs["in-1"], 2, 0.15f, -0.2f); var outputs = Outputs(config, 16);
    MixerDsp.Process(config, inputs, outputs, 16); foreach (var bus in config.Outputs) NearBlock(outputs[bus.Id], 2, 0.15f, -0.2f);
});

Test("Virtual output resolves its public capture identity through the private bridge", () =>
{
    var config = Dry(1, 2); var bus = config.Outputs[1];
    OutputBusAddressing.AssignAddress(config, bus, "B1"); bus.DeviceId = "virtual-render-1"; bus.Exclusive = true;
    var devices = Devices(1).Append(new AudioDeviceInfo("virtual-capture-1", "Auralis Bus 01", true, true, 48000, 2, false)).ToArray();
    Equal("virtual-capture-1", ResolveOutputs(config, devices)["out-2"]);
    Equal("out-2", bus.Id);
});

Test("Saved address changes preserve stable routes and resolve the exact public capture", () =>
{
    var config = Dry(1, 3); Enable(config, "in-1", "out-3");
    OutputBusAddressing.AssignKind(config, config.Outputs[2], true); config.Outputs.Reverse();
    var restored = JsonSerializer.Deserialize<MixerConfiguration>(JsonSerializer.Serialize(config))!; restored.Validate();
    var b1 = restored.Outputs.Single(bus => OutputBusAddressing.GetAddress(restored, bus) == "B1");
    Equal("out-3", b1.Id); Equal("out-3", restored.Routes.Single(route => route.Enabled).OutputId);
    if (b1.DeviceId is not null) throw new Exception("A saved B bus retained its incompatible hardware binding.");
    var devices = Devices(3).Append(new AudioDeviceInfo("virtual-capture-1", "Auralis Bus 01", true, true, 48000, 2, false)).ToArray();
    Equal("virtual-capture-1", ResolveOutputs(restored, devices)[b1.Id]);
});

Test("Live external-clock engine taps all three post-mute buses by ID", () =>
{
    using var engine = new AudioEngine(); var config = Dry(3, 3);
    foreach (var input in config.Inputs) { input.DeviceId = "external"; input.ExpectedDeviceName = null; }
    foreach (var bus in config.Outputs) bus.DeviceId = "external";
    for (int i = 1; i <= 3; i++) Enable(config, $"in-{i}", $"out-{i}");
    long clock = 0; int stage = 0, corruptions = 0, seen = 0;
    engine.ExternalClockFramePosition = () => Interlocked.Read(ref clock);
    engine.InputsPreparing += (buffers, frames) =>
    {
        for (int input = 1; input <= 3; input++) for (int sample = 0; sample < frames * 2; sample++)
        {
            if (buffers[$"in-{input}"][sample] != 0) Interlocked.Increment(ref corruptions);
            buffers[$"in-{input}"][sample] = input * 0.1f;
        }
    };
    engine.OutputsProcessed += (buffers, frames) =>
    {
        int current = Volatile.Read(ref stage);
        for (int bus = 1; bus <= 3; bus++)
        {
            float expected = current == 2 && bus is 1 or 2 ? 0 : bus * 0.1f;
            for (int sample = 0; sample < frames * 2; sample++)
            {
                float actual = buffers[$"out-{bus}"][sample];
                // A publication racing an already-started block may take effect on the next block.
                // Both complete old/new values are valid in this transition; the next wake is strict.
                bool transition = current == 1 && bus is 1 or 2 && (Math.Abs(actual) < 0.00001f || Math.Abs(actual - bus * 0.1f) < 0.00001f);
                if (!transition && Math.Abs(actual - expected) > 0.00001f) Interlocked.Increment(ref corruptions);
            }
        }
        Interlocked.Increment(ref seen);
    };
    engine.StartAsync(config).GetAwaiter().GetResult();
    try
    {
        Advance();
        config.Outputs[0].Muted = true; config.Routes.Single(route => route.InputId == "in-2" && route.OutputId == "out-2").Enabled = false;
        engine.UpdateConfiguration(config); Volatile.Write(ref stage, 1); Advance();
        Volatile.Write(ref stage, 2); Advance();
        if (corruptions != 0 || seen != 3) throw new Exception($"Post-DSP tap mismatch: corruptions={corruptions}, blocks={seen}.");
    }
    finally { engine.StopAsync().GetAwaiter().GetResult(); }
    void Advance()
    {
        long target = Interlocked.Add(ref clock, config.BlockSize);
        if (!SpinWait.SpinUntil(() => engine.ProcessedFrames >= target || !engine.GetStatus().IsRunning, 1500)) throw new Exception("External clock processing timed out.");
        if (!engine.GetStatus().IsRunning) throw new Exception(engine.GetStatus().Message);
    }
});

Console.WriteLine($"{passed} passed, {failed} failed. No physical audio endpoint was opened.");
return failed == 0 ? 0 : 1;

static MixerConfiguration Dry(int inputCount, int outputCount)
{
    var config = MixerConfiguration.CreateDefault(inputCount, outputCount);
    foreach (var effect in config.Effects) effect.Enabled = false;
    foreach (var route in config.Routes) route.Enabled = false;
    foreach (var output in config.Outputs)
    {
        output.DeviceId = $"render-{config.Outputs.IndexOf(output) + 1}"; output.Exclusive = false; output.Limiter = false; output.PeakLimiter.Enabled = false; output.EffectReturns.Clear();
    }
    return config;
}
static void Enable(MixerConfiguration config, string inputId, string outputId, float gainDb = 0)
{
    var route = config.Routes.Single(route => route.InputId == inputId && route.OutputId == outputId); route.Enabled = true; route.GainDb = gainDb;
}
static Dictionary<string, float[]> Inputs(MixerConfiguration config, int frames) => config.Inputs.ToDictionary(input => input.Id, _ => new float[frames * config.ChannelsPerStrip]);
static Dictionary<string, float[]> Outputs(MixerConfiguration config, int frames) => config.Outputs.ToDictionary(bus => bus.Id, _ => Enumerable.Repeat(float.NaN, frames * config.ChannelsPerStrip).ToArray());
static void Fill(float[] samples, int channels, float left, float right)
{
    for (int sample = 0; sample < samples.Length; sample += channels) { samples[sample] = left; samples[sample + 1] = right; }
}
static void NearBlock(float[] samples, int channels, float left, float right)
{
    for (int sample = 0; sample < samples.Length; sample += channels) { Near(samples[sample], left); Near(samples[sample + 1], right); }
}
static void Near(float actual, float expected)
{
    if (!float.IsFinite(actual) || Math.Abs(actual - expected) > 0.00001f) throw new Exception($"Expected {expected}, got {actual}.");
}
static void Equal(string expected, string actual)
{
    if (actual != expected) throw new Exception($"Expected '{expected}', got '{actual}'.");
}
static void Throws<T>(Action action, string contains) where T : Exception
{
    try { action(); } catch (T error) when (error.Message.Contains(contains, StringComparison.Ordinal)) { return; }
    throw new Exception($"Expected {typeof(T).Name} containing '{contains}'.");
}
static IReadOnlyList<AudioDeviceInfo> Devices(int count) => Enumerable.Range(1, count).Select(i => new AudioDeviceInfo($"render-{i}", "Same name", false, false, 48000, 2, i == 1)).ToArray();
static Dictionary<string, string> ResolveOutputs(MixerConfiguration config, IReadOnlyList<AudioDeviceInfo> devices)
{
    // Exercise the production resolver with synthetic endpoints; never enumerate or open audio hardware here.
    var resolver = typeof(AudioEngine).GetMethod("ResolveOutputs", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new MissingMethodException("AudioEngine.ResolveOutputs");
    try { return (Dictionary<string, string>)resolver.Invoke(null, [config, devices])!; }
    catch (TargetInvocationException error) when (error.InnerException is not null) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
}
