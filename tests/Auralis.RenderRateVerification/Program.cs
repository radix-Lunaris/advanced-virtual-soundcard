using Auralis.Core;
using System.Text.Json;

int passed = 0;
var failures = new List<string>();
void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
void Test(string name, Action test)
{
    try { test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures.Add(name + ": " + error.Message); Console.Error.WriteLine("FAIL " + failures[^1]); }
}

Test("A1 native vacancies drive the rational mix/device frame ratio at every supported rate pair", () =>
{
    foreach (int mixRate in MixerConfiguration.SupportedSampleRates)
    foreach (int nativeRate in MixerConfiguration.SupportedSampleRates)
    {
        var buffer = new RenderRateBuffer(mixRate, nativeRate, 2, 256, 1024);
        var samples = new float[256 * 2];
        int mixed = 0, delivered = 0;
        foreach (int vacancy in new[] { 1024, 127, 193, 1024, 101, 2048, 777, 811 })
        {
            int remaining = vacancy;
            int guard = 0;
            while (remaining > 0)
            {
                int existing = Math.Min(remaining, buffer.Queue.Count);
                buffer.Queue.Consume(existing); remaining -= existing; delivered += existing;
                if (remaining == 0) break;
                int required = buffer.RequiredMixFrames(remaining, 256);
                Check(required is > 0 and <= 256, "Invalid required mix count.");
                buffer.Push(samples, required); mixed += required;
                Check(++guard < 10000, "Native-rate refill failed to converge.");
            }
        }
        double error = Math.Abs(mixed - (delivered + buffer.Queue.Count) * (double)mixRate / nativeRate);
        Check(error <= Math.Max(2.1, mixRate / (double)nativeRate + 1.1), $"Ratio {mixRate}->{nativeRate} is wrong by {error} mix frames.");
        Check(buffer.Queue.Overruns == 0, "Master-rate refill overran the conversion queue.");
    }
});

Test("Output conversion is packet-exact across fragmented mix callbacks in both directions", () =>
{
    foreach (var pair in new[] { (48000, 384000), (384000, 48000), (44100, 192000), (192000, 44100) })
    {
        const int channels = 8, frames = 4096;
        var input = new float[frames * channels];
        for (int frame = 0; frame < frames; frame++)
            for (int channel = 0; channel < channels; channel++)
                input[frame * channels + channel] = (float)Math.Sin(frame * 0.017 + channel) * .25f;
        var whole = new RenderRateBuffer(pair.Item1, pair.Item2, channels, frames, 1024);
        var fragmented = new RenderRateBuffer(pair.Item1, pair.Item2, channels, frames, 1024);
        whole.Push(input, frames);
        for (int offset = 0; offset < frames;)
        {
            int count = Math.Min(frames - offset, offset % 239 + 1);
            fragmented.Push(input.AsSpan(offset * channels, count * channels), count); offset += count;
        }
        Check(whole.Queue.Count == fragmented.Queue.Count, "Callback boundaries altered output count.");
        var one = new float[whole.Queue.Count * channels]; var two = new float[one.Length];
        whole.Queue.Peek(one, whole.Queue.Count); fragmented.Queue.Peek(two, fragmented.Queue.Count);
        Check(one.AsSpan().SequenceEqual(two), "Callback boundaries altered resampled output.");
    }
});

Test("384-to-48 kHz hardware delivery rejects ultrasonic alias energy", () =>
{
    const int sourceRate = 384000, nativeRate = 48000, frames = 16384;
    var input = new float[frames * 2];
    for (int frame = 0; frame < frames; frame++)
    {
        input[frame * 2] = (float)Math.Sin(2 * Math.PI * 100000 * frame / sourceRate);
        input[frame * 2 + 1] = (float)Math.Sin(2 * Math.PI * 1000 * frame / sourceRate);
    }
    var buffer = new RenderRateBuffer(sourceRate, nativeRate, 2, frames, 512); buffer.Push(input, frames);
    var output = new float[buffer.Queue.Count * 2]; buffer.Queue.Peek(output, buffer.Queue.Count);
    double ultrasound = 0, audible = 0; int count = 0;
    for (int frame = 128; frame < output.Length / 2; frame++)
    { ultrasound += output[frame * 2] * output[frame * 2]; audible += output[frame * 2 + 1] * output[frame * 2 + 1]; count++; }
    Check(Math.Sqrt(ultrasound / count) < .01, "Ultrasonic input aliased into the output.");
    Check(Math.Sqrt(audible / count) is > .65 and < .75, "Audible channel was attenuated or crossed into another channel.");
});

Test("Eight-channel independent output identities survive upsampling", () =>
{
    const int frames = 2048, channels = 8;
    var source = new float[frames * channels];
    for (int frame = 0; frame < frames; frame++)
        for (int channel = 0; channel < channels; channel++) source[frame * channels + channel] = (channel + 1) * .05f;
    var buffer = new RenderRateBuffer(48000, 384000, channels, frames, 1024); buffer.Push(source, frames);
    var output = new float[buffer.Queue.Count * channels]; buffer.Queue.Peek(output, buffer.Queue.Count);
    for (int frame = 1024; frame < output.Length / channels; frame++)
        for (int channel = 0; channel < channels; channel++) Check(Math.Abs(output[frame * channels + channel] - (channel + 1) * .05f) < .00001f, "Output channel identity changed.");
});

Test("Same-rate master path remains sample-exact without drift interpolation", () =>
{
    var source = Enumerable.Range(0, 512).Select(index => (float)Math.Sin(index)).ToArray();
    var buffer = new RenderRateBuffer(192000, 192000, 2, 256, 512); buffer.Push(source, 256);
    var output = new float[512]; buffer.Queue.Peek(output, 256);
    Check(source.AsSpan().SequenceEqual(output), "Same-rate A1 delivery was altered.");
    Check(buffer.RequiredMixFrames(256, 256) == 0, "Buffered native samples were ignored by demand calculation.");
});

Test("Independent device rates, PCM formats, buffers and capture modes trigger automatic reconnect classification", () =>
{
    var original = MixerConfiguration.CreateDefault();
    Check(AudioEngine.HasSameDeviceTopology(original, original.Clone()), "Identical topology changed.");
    var changed = original.Clone(); changed.Outputs[0].DeviceFormat.SampleRate = 384000;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Output rate was treated as DSP-only.");
    changed = original.Clone(); changed.Inputs[0].DeviceFormat.SampleRate = 96000;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Capture rate was treated as DSP-only.");
    changed = original.Clone(); changed.Outputs[0].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm24;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Output bit depth was treated as DSP-only.");
    changed = original.Clone(); changed.Inputs[0].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm16;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Capture bit depth was treated as DSP-only.");
    changed = original.Clone(); changed.Inputs[0].DeviceFormat.BufferFrames = 1024;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Capture buffer was treated as DSP-only.");
    changed = original.Clone(); changed.Outputs[0].DeviceFormat.BufferFrames = 2048;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Output buffer was treated as DSP-only.");
    changed = original.Clone(); changed.Inputs[0].Exclusive = true;
    Check(!AudioEngine.HasSameDeviceTopology(original, changed), "Capture mode was treated as DSP-only.");
    changed = original.Clone(); changed.Outputs[0].GainDb = -3; changed.Routes[0].Enabled = !changed.Routes[0].Enabled;
    Check(AudioEngine.HasSameDeviceTopology(original, changed), "DSP-only adjustment unnecessarily reconnects devices.");
});

Test("Prepared output conversion allocates no managed memory per callback", () =>
{
    foreach (var pair in new[] { (48000, 384000), (384000, 48000), (48000, 48000) })
    {
        var buffer = new RenderRateBuffer(pair.Item1, pair.Item2, 8, 256, 1024); var input = new float[2048];
        for (int warm = 0; warm < 20; warm++) { buffer.Push(input, 256); buffer.Queue.Consume(buffer.Queue.Count); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 100; block++) { buffer.Push(input, 256); buffer.Queue.Consume(buffer.Queue.Count); }
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "Resampling allocated on the audio callback.");
    }
});

Test("Virtual inputs resolve only public playback identities and never consume B recording endpoints", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 1);
    var devices = new[] { Endpoint("input-1-render", "虚拟输入 1", false), Endpoint("input-1-capture", "录音 (Auralis Input 01)", true),
        Endpoint("bus-1-capture", "虚拟总线 1", true), Endpoint("input-10-render", "虚拟输入 10", false) };
    Check(InputDeviceRouting.ResolveInputs(config, devices)["in-1"] == "input-1-render", "Expected alias did not select the public playback endpoint.");
    config.Inputs[0].DeviceId = "bus-1-capture";
    Check(!InputDeviceRouting.TryResolveInputEndpoint(config.Inputs[0], devices, out _, out _), "B recording endpoint was accepted as an input.");
    Check(!InputDeviceRouting.IsInputEndpoint(devices[1]) && InputDeviceRouting.IsInputEndpoint(devices[0]), "Old reverse endpoint was advertised as selectable.");
});

Test("Visible legacy reverse input identity migrates to its exact public playback peer", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 1); config.Inputs[0].DeviceId = "old-capture"; config.Inputs[0].Exclusive = true;
    var devices = new[] { Endpoint("old-capture", "SinkDescription Sample (Auralis Input 01)", true),
        Endpoint("new-render", "播放 (虚拟输入 1)", false), Endpoint("input10", "虚拟输入 10", false) };
    Check(InputDeviceRouting.TryResolveInputEndpoint(config.Inputs[0], devices, out var device, out _), "Known reverse endpoint could not migrate.");
    Check(device?.Id == "new-render", "Migration crossed a complete role/index.");
    Check(config.Inputs[0].DeviceId == "old-capture", "Pure resolution mutated the profile.");
});

Test("Missing explicit input IDs do not silently fall back to expected labels", () =>
{
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0]; input.DeviceId = "missing-mic-id";
    var devices = new[] { Endpoint("new-render", "虚拟输入 1", false) };
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out var reason) && device is null && !string.IsNullOrWhiteSpace(reason), "Missing explicit identity silently changed input source.");
    input.DeviceId = null;
    Check(InputDeviceRouting.TryResolveInputEndpoint(input, devices, out device, out _) && device?.Id == "new-render", "Unbound expected alias stopped working.");
});

Test("Removed Windows render identities recover only their exact persisted virtual Input alias", () =>
{
    const string oldRenderId = "{0.0.0.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}";
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0]; input.DeviceId = oldRenderId;
    input.ExpectedDeviceName = "虚拟输入 1"; input.Name = "自定义麦克风名称";
    var before = JsonSerializer.Serialize(input);
    var devices = new[] { Endpoint("input10", "虚拟输入 10", false), Endpoint("bus1", "虚拟总线 1", true),
        Endpoint("new-render", "播放 (Auralis Input 01)", false) };
    Check(InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out _) && device?.Id == "new-render", "Removed virtual playback endpoint did not recover by its saved role/index.");
    Check(JsonSerializer.Serialize(input) == before, "Endpoint resolution changed the saved profile.");
    var config = MixerConfiguration.CreateDefault(1, 1); config.Inputs[0] = input;
    Check(InputDeviceRouting.ResolveInputs(config, devices)[input.Id] == "new-render", "Production engine resolution did not use the same migration.");
});

Test("Removed physical capture and malformed identities cannot inherit stale virtual aliases", () =>
{
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0];
    var devices = new[] { Endpoint("new-render", "虚拟输入 1", false) };
    foreach (string removedId in new[] {
        "{0.0.1.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}", "missing-mic-id",
        "{0.0.0.00000000}.{not-a-guid}", "{0.0.0.00000000}.697835e3-0ead-44e8-9da1-0123456789ab",
        "{0.0.0.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}trailing",
        " {0.0.0.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}" })
    {
        input.DeviceId = removedId;
        Check(!InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out var reason) && device is null && !string.IsNullOrWhiteSpace(reason), "Unsafe missing identity was rebound: " + removedId);
    }
});

Test("Legacy render migration requires an exact Input alias and a unique product playback endpoint", () =>
{
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0];
    input.DeviceId = "{0.0.0.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}";
    var devices = new[] { Endpoint("new-render", "虚拟输入 1", false) };
    foreach (string? expected in new[] { null, "USB Microphone", "虚拟总线 1", "虚拟输入 10", "虚拟输入 11", "虚拟输入 1 extra" })
    {
        input.ExpectedDeviceName = expected;
        Check(!InputDeviceRouting.TryResolveInputEndpoint(input, devices, out _, out _), "Unrelated expected name recovered a missing render identity.");
    }
    input.ExpectedDeviceName = "虚拟输入 1";
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, new[] { devices[0] with { IsVirtual = false } }, out _, out _), "Non-product playback endpoint was used as the migration target.");
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, new[] { devices[0] with { IsCapture = true } }, out _, out _), "Legacy reverse capture was used as the migration target.");
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, new[] { devices[0], devices[0] with { Id = "duplicate" } }, out _, out var reason) && reason?.Contains("多个", StringComparison.Ordinal) == true, "Ambiguous virtual identities were silently selected.");
});

Test("Present explicit identities take precedence over saved virtual aliases", () =>
{
    const string explicitId = "{0.0.0.00000000}.{697835e3-0ead-44e8-9da1-0123456789ab}";
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0]; input.DeviceId = explicitId;
    var matching = Endpoint("new-render", "虚拟输入 1", false);
    var physicalCapture = Endpoint(explicitId, "USB Microphone", true) with { IsVirtual = false };
    Check(InputDeviceRouting.TryResolveInputEndpoint(input, new[] { matching, physicalCapture }, out var device, out _) && device?.Id == explicitId, "Present physical input was replaced using a stale expected alias.");
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, new[] { matching, physicalCapture with { IsCapture = false } }, out _, out _), "Present physical playback endpoint fell back to a virtual source.");
    Check(!InputDeviceRouting.TryResolveInputEndpoint(input, new[] { matching, Endpoint(explicitId, "虚拟总线 1", true) }, out _, out _), "Present wrong-role endpoint fell back to a virtual source.");
    Check(InputDeviceRouting.TryResolveInputEndpoint(input, new[] { matching, Endpoint(explicitId, "虚拟输入 10", false) }, out device, out _) && device?.Id == explicitId, "An existing explicit input identity was changed to another number.");
});

Test("Physical and third-party capture inputs remain selectable while default excludes the product bus", () =>
{
    var input = MixerConfiguration.CreateDefault(1, 1).Inputs[0]; input.DeviceId = "default";
    var devices = new[] { Endpoint("bus", "虚拟总线 1", true) with { IsDefault = true },
        Endpoint("mic", "USB Microphone", true) with { IsVirtual = false, IsDefault = true },
        Endpoint("foreign", "Other Software Capture", true) };
    Check(InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out _) && device?.Id == "mic", "Default selected the product recording bus.");
    input.DeviceId = "foreign"; Check(InputDeviceRouting.TryResolveInputEndpoint(input, devices, out device, out _) && device?.Id == "foreign", "Third-party capture was incorrectly rejected.");
});

Test("Capture generation changes clear old samples and rebuild the actual native-rate converter", () =>
{
    var endpoint = new FakeEndpointStream(48000, 2, 256); var mix = new float[512];
    var state = new AudioEngine.CaptureState("in-1", endpoint, mix, 256, 48000, 2);
    endpoint.EnqueueCapture(Enumerable.Repeat(.75f, 1024).ToArray()); state.Drain();
    Check(state.Queue.Count == 512, "Initial capture queue was not filled.");
    endpoint.ChangeFormat(384000); state.RefreshFormat(); Check(state.Queue.Count == 0, "Old-generation capture samples survived.");
    endpoint.EnqueueCapture(Enumerable.Repeat(.25f, 3840 * 2).ToArray()); state.Drain();
    Check(state.Queue.Count is >= 479 and <= 481, "New 384-to-48 kHz capture used the previous converter.");
    endpoint.ChangeFormat(384000); state.RefreshFormat();
    Check(state.Queue.Count == 0, "A same-rate new generation retained stale audio.");
    state.Read(256); Check(mix.All(value => value == 0), "Inactive generation replayed previous capture samples.");
});

Test("Render generation changes drop queued and partially written samples before adopting 384 kHz", () =>
{
    var endpoint = new FakeEndpointStream(48000, 2, 256) { WriteLimit = 32, WritesRemaining = 1 };
    var mix = Enumerable.Repeat(.75f, 512).ToArray();
    var state = new AudioEngine.RenderState("out-1", endpoint, mix, 256, 48000, 2, false);
    for (int block = 0; block < 4; block++) state.SubmitMix(256);
    state.PumpSecondary(256); Check(endpoint.WrittenSamples.Count == 64, "Test did not create a partially written block.");
    endpoint.ChangeFormat(384000); state.RefreshFormat();
    Check(state.Queue.Count == 0, "Previous-generation render samples survived.");
    endpoint.WrittenSamples.Clear(); endpoint.WriteLimit = int.MaxValue; endpoint.WritesRemaining = 1; state.PumpSecondary(256);
    Check(endpoint.WrittenSamples.Count > 0 && endpoint.WrittenSamples.All(value => value == 0), "A partially written old block was replayed after a generation change.");
    state.SubmitMix(256); Check(state.Queue.Count is >= 2041 and <= 2048, $"Render converter did not adopt 48-to-384 kHz ratio: {state.Queue.Count} frames.");
});

Test("Unchanged endpoint generation refreshes allocate no managed callback memory", () =>
{
    var capture = new AudioEngine.CaptureState("in-1", new FakeEndpointStream(384000, 2, 256), new float[512], 256, 48000, 2);
    var render = new AudioEngine.RenderState("out-1", new FakeEndpointStream(384000, 2, 256), new float[512], 256, 48000, 2, false);
    for (int warm = 0; warm < 20; warm++) { capture.RefreshFormat(); render.RefreshFormat(); }
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int count = 0; count < 100; count++) { capture.RefreshFormat(); render.RefreshFormat(); }
    Check(before == GC.GetAllocatedBytesForCurrentThread(), "A stable format refresh allocated on the audio thread.");
});

Test("Capture generation discovered inside a transfer discards queued old audio in the same wake", () =>
{
    var endpoint = new FakeEndpointStream(48000, 2, 256);
    var state = new AudioEngine.CaptureState("in-1", endpoint, new float[512], 256, 48000, 2);
    endpoint.EnqueueCapture(Enumerable.Repeat(.75f, 1024).ToArray()); state.Drain();
    Check(state.Queue.Count == 512, "Test did not establish old-generation audio.");
    endpoint.ChangeRateOnRead = 384000; state.Drain();
    Check(state.Queue.Count == 0, "Transfer-discovered generation replayed old samples for one more wake.");
    endpoint.EnqueueCapture(new float[3840 * 2]); state.Drain();
    Check(state.Queue.Count is >= 479 and <= 481, "Transfer-discovered generation did not replace capture conversion immediately.");
});

Test("Render generation discovered inside a partial write clears pending samples in the same wake", () =>
{
    var endpoint = new FakeEndpointStream(48000, 2, 256) { WriteLimit = 32, WritesRemaining = 1 };
    var state = new AudioEngine.RenderState("out-1", endpoint, Enumerable.Repeat(.75f, 512).ToArray(), 256, 48000, 2, false);
    for (int block = 0; block < 4; block++) state.SubmitMix(256);
    state.PumpSecondary(256); endpoint.WrittenSamples.Clear();
    endpoint.ChangeRateOnWrite = 384000; endpoint.WriteLimit = int.MaxValue; endpoint.WritesRemaining = 1; state.PumpSecondary(256);
    Check(state.Queue.Count == 0 && endpoint.WrittenSamples.All(value => value == 0), "A transfer race replayed queued/pending old-generation audio.");
    state.SubmitMix(256); Check(state.Queue.Count is >= 2041 and <= 2048, "Transfer race failed to adopt the new native render rate.");
});

AudioDeviceInfo Endpoint(string id, string name, bool capture) => new(id, name, capture, true, 48000, 2, false);

var report = new { passed, failed = failures.Count, failures, opensAudioEndpoints = false };
if (args.Length > 0) { var path = Path.GetFullPath(args[0]); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })); }
Console.WriteLine(JsonSerializer.Serialize(report));
return failures.Count == 0 ? 0 : 1;

internal sealed class FakeEndpointStream(int rate, int channels, int bufferFrames) : ICaptureEndpointStream, IRenderEndpointStream
{
    private bool _changed;
    private float[] _capture = []; private int _captureOffset;
    public int SampleRate { get; private set; } = rate;
    public int Channels { get; } = channels;
    public int BufferFrames { get; } = bufferFrames;
    public double LatencyMs => 0;
    public long Discontinuities => 0;
    public int WritableFrames => BufferFrames;
    public int WriteLimit { get; set; } = int.MaxValue;
    public int WritesRemaining { get; set; }
    public int ChangeRateOnRead { get; set; }
    public int ChangeRateOnWrite { get; set; }
    public List<float> WrittenSamples { get; } = [];
    public void ChangeFormat(int newRate) { SampleRate = newRate; _changed = true; }
    public bool RefreshFormat() { bool changed = _changed; _changed = false; return changed; }
    public void EnqueueCapture(float[] samples) { _capture = samples; _captureOffset = 0; }
    public int Read(Span<float> samples, int maxFrames)
    {
        if (ChangeRateOnRead > 0) { ChangeFormat(ChangeRateOnRead); ChangeRateOnRead = 0; return 0; }
        int count = Math.Min(maxFrames, (_capture.Length - _captureOffset) / Channels);
        _capture.AsSpan(_captureOffset, count * Channels).CopyTo(samples); _captureOffset += count * Channels; return count;
    }
    public int Write(ReadOnlySpan<float> samples, int frames)
    {
        if (ChangeRateOnWrite > 0) { ChangeFormat(ChangeRateOnWrite); ChangeRateOnWrite = 0; return 0; }
        if (WritesRemaining == 0) return 0; WritesRemaining--;
        int count = Math.Min(frames, WriteLimit);
        for (int index = 0; index < count * Channels; index++) WrittenSamples.Add(samples[index]);
        return count;
    }
    public void Start() { }
    public void CheckProgress() { }
    public DeviceStreamStatus GetStatus(string stripId) => new() { StripId = stripId, SampleRate = SampleRate, Channels = Channels, BufferFrames = BufferFrames };
    public string GetDiagnostics() => "fake endpoint";
    public void Dispose() { }
}
