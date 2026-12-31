using Auralis.Core;

int passed = 0, failed = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Test(string name, Func<Task> body)
{
    try { await body().WaitAsync(TimeSpan.FromSeconds(10)); Console.WriteLine("PASS " + name); passed++; }
    catch (Exception error) { Console.Error.WriteLine("FAIL " + name + ": " + error); failed++; }
}
await Test("Rapid device changes apply only the latest pending configuration", async () =>
{
    var applied = new List<int>(); var errors = new List<Exception>();
    var queue = new CoalescingAsyncQueue<int>(value => { applied.Add(value); return Task.CompletedTask; }, errors.Add, TimeSpan.FromMilliseconds(25));
    for (int i = 0; i < 80; i++) _ = queue.Enqueue(i);
    await queue.DrainAsync();
    Check(applied.SequenceEqual([79]) && errors.Count == 0 && !queue.IsRunning, "Intermediate requests were applied or completion stranded.");
});
await Test("An active transition is serialized while later changes coalesce", async () =>
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var applied = new List<int>(); int active = 0, maximumActive = 0;
    var queue = new CoalescingAsyncQueue<int>(async value =>
    {
        maximumActive = Math.Max(maximumActive, Interlocked.Increment(ref active)); applied.Add(value);
        if (value == 1) { entered.TrySetResult(); await release.Task; }
        Interlocked.Decrement(ref active);
    }, error => throw error, TimeSpan.Zero);
    _ = queue.Enqueue(1); await entered.Task;
    for (int i = 2; i <= 50; i++) _ = queue.Enqueue(i);
    Check(queue.IsRunning, "Active transition was not tracked."); release.TrySetResult(); await queue.DrainAsync();
    Check(applied.SequenceEqual([1, 50]) && maximumActive == 1, "Concurrent transitions or stale pending configuration.");
});
await Test("A failed device change cannot prevent a later corrected setting", async () =>
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var applied = new List<int>(); var errors = new List<Exception>();
    var queue = new CoalescingAsyncQueue<int>(async value =>
    {
        if (value == 1) { entered.TrySetResult(); await release.Task; throw new InvalidOperationException("missing-input-device"); }
        applied.Add(value);
    }, errors.Add, TimeSpan.Zero);
    _ = queue.Enqueue(1); await entered.Task; _ = queue.Enqueue(2); release.TrySetResult(); await queue.DrainAsync();
    Check(errors.Count == 1 && errors[0].Message == "missing-input-device" && applied.SequenceEqual([2]), "Failure did not recover.");
    await queue.Enqueue(3); Check(applied.SequenceEqual([2, 3]), "A new drain did not start after failure.");
});
await Test("Shutdown waits for the active operation and discards pending device opens", async () =>
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var applied = new List<int>();
    var queue = new CoalescingAsyncQueue<int>(async value => { applied.Add(value); entered.TrySetResult(); await release.Task; }, _ => { }, TimeSpan.Zero);
    _ = queue.Enqueue(1); await entered.Task; _ = queue.Enqueue(2); var stopped = queue.CompleteAsync();
    Check(!stopped.IsCompleted, "Shutdown returned while the active operation still used resources.");
    _ = queue.Enqueue(3); release.TrySetResult(); await stopped; await queue.Enqueue(4);
    Check(applied.SequenceEqual([1]) && !queue.IsRunning, "A pending request opened after shutdown.");
});
await Test("Concurrent producers never overlap transitions and the final edit wins", async () =>
{
    int active = 0, overlap = 0, last = -1;
    var queue = new CoalescingAsyncQueue<int>(async value =>
    {
        if (Interlocked.Increment(ref active) != 1) Interlocked.Increment(ref overlap);
        await Task.Delay(1); Volatile.Write(ref last, value); Interlocked.Decrement(ref active);
    }, _ => Interlocked.Increment(ref overlap), TimeSpan.FromMilliseconds(1));
    await Task.WhenAll(Enumerable.Range(0, 64).Select(value => Task.Run(() => { _ = queue.Enqueue(value); })));
    await queue.Enqueue(999); await queue.DrainAsync();
    Check(last == 999 && overlap == 0, "Concurrent configuration application occurred.");
});
await Test("Mix controls update at block boundaries without reopening devices", () =>
{
    var original = MixerConfiguration.CreateDefault(2, 2); var next = original.Clone();
    next.Inputs[0].GainDb = -6; next.Inputs[0].Muted = true; next.Inputs[0].Solo = true; next.Inputs[1].Pan = .5f;
    next.Inputs[0].Processing.Equalizer.Enabled = true; next.Inputs[0].Processing.DelayMs = 127;
    next.Outputs[0].GainDb = -4; next.Outputs[1].Limiter = false; next.Routes[0].Enabled = false;
    next.Routes[1].ChannelMap = [1, 0]; next.Routes[2].ChannelMatrix = [1, .5f, .25f, 1];
    next.Effects[0].Enabled = true; next.Validate();
    Check(AudioEngine.HasSameDeviceTopology(original, next), "DSP or route change requests a device reopen."); return Task.CompletedTask;
});
await Test("All device and engine format edits require one automatic reconnection", () =>
{
    var original = MixerConfiguration.CreateDefault(2, 2);
    foreach (var edit in new Action<MixerConfiguration>[]
    {
        value => value.SampleRate = 384000, value => value.BlockSize = 1024, value => value.ChannelsPerStrip = 8,
        value => value.Inputs[0].DeviceId = "external", value => value.Inputs[0].ExpectedDeviceName = "custom",
        value => value.Outputs[0].DeviceId = "another-render-id", value => value.Outputs[0].Exclusive = false,
        value => value.Outputs[0].BusAddress = "B1", value => value.Inputs.Reverse(), value => value.Outputs.Reverse()
    }) { var changed = original.Clone(); edit(changed); Check(!AudioEngine.HasSameDeviceTopology(original, changed), "A device/format mutation was treated as DSP-only."); }
    return Task.CompletedTask;
});
await Test("Shrinking explicit channel maps preserves overlap and silences removed sources", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 2); config.ChannelsPerStrip = 8;
    config.Routes[0].ChannelMap = [7, 1, 2, 3, 4, 5, 6, 0];
    config.Routes[1].ChannelMatrix = Enumerable.Range(0, 64).Select(index => index / 8 == index % 8 ? 1f : 0).ToList();
    config.Routes[1].ChannelMatrix![1] = .5f; AudioChannelLayout.ChangeChannelCount(config, 2); config.Validate();
    Check(config.Routes[0].ChannelMap!.SequenceEqual([-1, 1]), "Removed source was not silenced.");
    Check(config.Routes[1].ChannelMatrix!.SequenceEqual([1f, .5f, 0, 1]), "Matrix overlap was not preserved."); return Task.CompletedTask;
});
await Test("Growing layouts preserves custom maps and adds identity for new channels", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 2); config.Routes[0].ChannelMap = [1, 0]; config.Routes[1].ChannelMatrix = [.8f, .2f, .3f, .7f];
    AudioChannelLayout.ChangeChannelCount(config, 8); config.Validate();
    Check(config.Routes[0].ChannelMap!.SequenceEqual([1, 0, 2, 3, 4, 5, 6, 7]), "Map was reset.");
    var matrix = config.Routes[1].ChannelMatrix!; Check(matrix[0] == .8f && matrix[1] == .2f && matrix[8] == .3f && matrix[9] == .7f, "Matrix was reset.");
    for (int i = 2; i < 8; i++) Check(matrix[i * 8 + i] == 1, "New channel is not identity."); return Task.CompletedTask;
});
await Test("Unchanged channel count preserves exact map and matrix objects", () =>
{
    var config = MixerConfiguration.CreateDefault(1, 2); config.Routes[0].ChannelMap = [1, 0]; config.Routes[1].ChannelMatrix = [1, 0, 0, 1];
    var map = config.Routes[0].ChannelMap; var matrix = config.Routes[1].ChannelMatrix; AudioChannelLayout.ChangeChannelCount(config, 2);
    Check(ReferenceEquals(map, config.Routes[0].ChannelMap) && ReferenceEquals(matrix, config.Routes[1].ChannelMatrix), "Rate-only changes rebuild routing unnecessarily."); return Task.CompletedTask;
});
Console.WriteLine($"Hot configuration verification: {passed} passed, {failed} failed. No audio endpoints opened.");
return failed == 0 ? 0 : 1;
