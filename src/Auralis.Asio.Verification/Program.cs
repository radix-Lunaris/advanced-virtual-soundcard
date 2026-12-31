using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Auralis.Core;
using Auralis.Core.Asio;

string helper = args.Length > 0 ? Path.GetFullPath(args[0]) : AsioHostSession.FindHelper() ?? throw new FileNotFoundException("Build the native ASIO helper first.");
foreach (int channels in new[] { 8, 80 }) await VerifyTransport(channels);
VerifyCorruptTransport();
VerifyBufferReconfigure();
await VerifyTopologyReservation();
await VerifyCaptureRestart();
await VerifyInsert();
Console.WriteLine("ASIO managed/native transport and true insert verification: 0 failures; no registry changes or audio endpoints opened.");

void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
Process StartEcho(AsioBridge bridge)
{
    bridge.SetEngineRunning(true);
    var info = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (string argument in new[] { "--test-ipc-echo", "--map", bridge.MappingName, "--rate", bridge.SampleRate.ToString(), "--capture-channels", bridge.CaptureChannels.ToString(), "--render-channels", bridge.RenderChannels.ToString(), "--block", bridge.BufferFrames.ToString() }) info.ArgumentList.Add(argument);
    return Process.Start(info) ?? throw new InvalidOperationException("Cannot start native echo verification process.");
}
async Task StopEcho(AsioBridge bridge, Process process)
{
    bridge.RequestStop();
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try { await process.WaitForExitAsync(limit.Token); }
    catch { if (!process.HasExited) process.Kill(true); throw; }
    Require(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
}
async Task VerifyTransport(int channels)
{
    using var bridge = AsioBridge.Open(@"Local\Auralis.ManagedTest." + Guid.NewGuid().ToString("N"), 384000, channels, channels);
    using var native = StartEcho(bridge);
    var source = new float[256 * channels]; var returned = new float[source.Length];
    for (int f = 0; f < 256; f++) for (int c = 0; c < channels; c++) source[f * channels + c] = (c + 1) / 128f;
    bool matched = false; var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(3) && (!matched || bridge.NativeCallbackCount < 20))
    {
        bridge.WriteRender(source, 256); int read = bridge.ReadCapture(returned, 256);
        if (read == 256)
        {
            bool valid = true;
            for (int i = 0; i < returned.Length; i++) if (returned[i] != -source[i]) { valid = false; break; }
            matched |= valid;
        }
        await Task.Delay(1);
    }
    await StopEcho(bridge, native);
    Require(matched && bridge.NativeCallbackCount >= 20, $"Managed/native {channels}-channel 384 kHz IPC failed.");
    Require(bridge.NativeProcessedFrames == bridge.NativeCallbackCount * 256, "Native frame and callback counters differ.");
    Console.WriteLine($"PASS managed/native IPC: {channels} channels each direction, 384000 Hz Float32, {bridge.NativeCallbackCount} callbacks.");
}
async Task VerifyInsert()
{
    var configuration = MixerConfiguration.CreateDefault(10, 10); configuration.SampleRate = 384000; configuration.ChannelsPerStrip = 8;
    foreach (var input in configuration.Inputs) { input.DeviceId = "external"; input.ExpectedDeviceName = null; }
    foreach (var output in configuration.Outputs) output.DeviceId = null;
    foreach (var route in configuration.Routes) route.Enabled = route.InputId == "in-1" && route.OutputId == "out-1";
    using var engine = new AudioEngine();
    using var bridge = AsioBridge.Open(@"Local\Auralis.InsertTest." + Guid.NewGuid().ToString("N"), 384000, 80, 80);
    using var native = StartEcho(bridge);
    using var router = new AsioAudioRouter(engine, bridge, configuration, AsioRoutingMode.Insert, useAsMasterClock: true);
    router.SetActiveStrips(new[] { "in-1" }); router.Bypassed = false;
    engine.InputsPreparing += (buffers, frames) =>
    {
        foreach (var input in configuration.Inputs) if (buffers.TryGetValue(input.Id, out var block))
            for (int f = 0; f < frames; f++) for (int c = 0; c < 8; c++) block[f * 8 + c] = (c + 1) / 128f;
    };
    long wet = 0, dry = 0, untouched = 0;
    engine.InputsPreparedBeforeDsp += (buffers, frames) =>
    {
        if (frames == 0) return;
        if (buffers["in-1"][0] == -1 / 128f) Interlocked.Increment(ref wet);
        if (buffers["in-1"][0] == 1 / 128f) Interlocked.Increment(ref dry);
        if (buffers["in-2"][0] == 1 / 128f) Interlocked.Increment(ref untouched);
    };
    await engine.StartAsync(configuration);
    try
    {
        await Task.Delay(350);
        Require(Interlocked.Read(ref wet) > 5, "True insert did not replace selected pre-DSP input with the native return.");
        Require(Interlocked.Read(ref untouched) > 5, "Unselected input did not stay dry.");
        router.Bypassed = true;
        long dryBefore = Interlocked.Read(ref dry); await Task.Delay(50);
        Require(Interlocked.Read(ref dry) > dryBefore + 5, "Insert bypass did not preserve the dry input.");
        router.Bypassed = false;
        await StopEcho(bridge, native);
        // The native clock has stopped, so give the engine a temporary controlled clock to verify fail-open behavior.
        await engine.StopAsync();
        engine.ExternalClockFramePosition = null;
        await engine.StartAsync(configuration);
        long fallbackBefore = router.LastStatus.DryFallbackBlocks;
        await Task.Delay(75);
        Require(router.LastStatus.DryFallbackBlocks > fallbackBefore, "A missing native return did not trigger dry fallback.");
    }
    finally { await engine.StopAsync(); }
    var status = router.LastStatus;
    Require(status.ReturnedBlocks > 5 && status.DryFallbackBlocks > 0, "Insert routing did not record both return and fallback blocks.");
    Console.WriteLine($"PASS true pre-DSP insert: 80×80 @384k, {status.ReturnedBlocks} return blocks, {status.DryFallbackBlocks} dry fallback blocks, bypass and unselected strips checked.");
}

void VerifyCorruptTransport()
{
    using var bridge = AsioBridge.Open(@"Local\Auralis.CorruptTest." + Guid.NewGuid().ToString("N"), 48000, 2, 2);
    using var mapping = MemoryMappedFile.OpenExisting(bridge.MappingName);
    using var view = mapping.CreateViewAccessor();
    var samples = new float[2];
    foreach (long invalid in new[] { -1L, (long)AsioBridge.CapacityFrames + 1, long.MaxValue })
    {
        view.Write(128, invalid); view.Write(136, 0L);
        bool rejected = false;
        try { bridge.WriteRender(samples, 1); } catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "A corrupt render ring counter was accepted.");
        view.Write(64, invalid); view.Write(72, 0L);
        rejected = false;
        try { bridge.ReadCapture(samples, 1); } catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "A corrupt capture ring counter was accepted.");
    }
    view.Write(64, 1L); view.Write(72, 0L); view.Write(512, float.NaN); view.Write(516, float.PositiveInfinity);
    Require(bridge.ReadCapture(samples, 1) == 1 && samples.All(x => x == 0), "A nonfinite capture sample was not sanitized.");
    Console.WriteLine("PASS corrupt IPC counters rejected before access; nonfinite capture sanitized.");
}

void VerifyBufferReconfigure()
{
    string name = @"Local\Auralis.BufferChange." + Guid.NewGuid().ToString("N");
    var initial = AsioBridge.Open(name, 48000, 2, 2, 256);
    using var mapping = MemoryMappedFile.OpenExisting(name); using var view = mapping.CreateViewAccessor();
    initial.Dispose();
    using (var changed = AsioBridge.Open(name, 48000, 2, 2, 512))
        Require(changed.BufferFrames == 512, "An idle ASIO bridge ignored the requested Buffer Size.");
    view.Write(36, Environment.ProcessId);
    bool rejected = false;
    try { using var invalid = AsioBridge.Open(name, 48000, 2, 2, 1024); }
    catch (InvalidOperationException) { rejected = true; }
    Require(rejected && view.ReadInt32(40) == 512, "An active DAW's ASIO buffer was overwritten or silently ignored.");
    using (var restored = AsioBridge.Open(name, 48000, 2, 2, 512))
        Require(restored.BufferFrames == 512, "The preceding ASIO connection could not be recovered after a rejected buffer change.");
    view.Write(36, 0);
    Console.WriteLine("PASS ASIO Buffer Size applies to an idle bridge; an active DAW's format stays intact and the original bridge can reopen.");
}

async Task VerifyTopologyReservation()
{
    var original = MixerConfiguration.CreateDefault(3, 3);
    foreach (var input in original.Inputs) input.DeviceId = "external";
    foreach (var output in original.Outputs) output.DeviceId = null;
    using var engine = new AudioEngine();
    using var bridge = AsioBridge.Open(@"Local\Auralis.TopologyTest." + Guid.NewGuid().ToString("N"), 48000, 6, 6);
    using var router = new AsioAudioRouter(engine, bridge, original, AsioRoutingMode.Insert);
    int audioCallbacks = 0; engine.InputsPreparing += (_, _) => Interlocked.Increment(ref audioCallbacks);
    Action<MixerConfiguration>[] edits = [x => x.SampleRate = 96000, x => x.ChannelsPerStrip = 8, x => x.BlockSize = 512,
        x => x.Inputs[0].Id = "changed-input", x => x.Outputs.RemoveAt(x.Outputs.Count - 1)];
    foreach (var edit in edits)
    {
        var changed = original.Clone(); edit(changed);
        // Keep the scene valid so the router reservation is the check that rejects it.
        changed.Routes.RemoveAll(x => !changed.Inputs.Any(i => i.Id == x.InputId) || !changed.Outputs.Any(o => o.Id == x.OutputId));
        bool rejected = false;
        try { await engine.StartAsync(changed); } catch (InvalidOperationException exception) when (exception.Message.Contains("ASIO", StringComparison.Ordinal)) { rejected = true; }
        Require(rejected && !engine.GetStatus().IsRunning && audioCallbacks == 0, "A changed ASIO topology started an audio worker.");
    }
    Console.WriteLine("PASS ASIO reservation rejects sample rate, channel stride, block size, strip ID and bus count changes before audio starts.");
}

async Task VerifyCaptureRestart()
{
    var configuration = MixerConfiguration.CreateDefault(1, 1);
    configuration.Inputs[0].DeviceId = "external"; configuration.Outputs[0].DeviceId = null;
    using var engine = new AudioEngine();
    using var bridge = AsioBridge.Open(@"Local\Auralis.StaleTest." + Guid.NewGuid().ToString("N"), 48000, 2, 2);
    using var mapping = MemoryMappedFile.OpenExisting(bridge.MappingName); using var view = mapping.CreateViewAccessor();
    using var router = new AsioAudioRouter(engine, bridge, configuration, AsioRoutingMode.HardwareIo);
    int callbacks = 0; bool stale = false;
    engine.InputsPreparedBeforeDsp += (buffers, frames) =>
    {
        if (buffers["in-1"].AsSpan(0, frames * 2).ContainsAnyExcept(0f)) stale = true;
        Interlocked.Increment(ref callbacks);
    };
    foreach (float oldValue in new[] { .75f, -.5f })
    {
        long read = view.ReadInt64(72);
        for (int f = 0; f < configuration.BlockSize; f++) for (int c = 0; c < 2; c++)
            view.Write(512 + (((read + f) % AsioBridge.CapacityFrames) * 2 + c) * sizeof(float), oldValue);
        view.Write(64, read + configuration.BlockSize);
        int before = callbacks;
        await engine.StartAsync(configuration);
        try { await Task.Delay(50); } finally { await engine.StopAsync(); }
        Require(callbacks > before && !stale, "A mixer start or restart replayed the previous capture backlog.");
    }
    Console.WriteLine("PASS initial start and restart discard distinct stale capture blocks at the first audio callback.");
}
