using Auralis.Core.Media;

var directory = Path.Combine(Path.GetTempPath(), "Auralis.MediaVerification", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
int assertions = 0;
try
{
    assertions += await WaveCodecTests.RunAsync(directory);
    await RecorderCases();
    await PlayerCases();
    await SessionCases();
    await SessionReconfigurationCases();
    Console.WriteLine($"PASS: {assertions} media assertions. Only generated numeric PCM fixtures were used.");
}
finally { Directory.Delete(directory, recursive: true); }

void Check(bool passed, string message) { assertions++; if (!passed) throw new InvalidOperationException(message); }
void Near(float actual, float expected, string message, float tolerance = 0.000001f) => Check(MathF.Abs(actual - expected) <= tolerance, $"{message}: {actual} != {expected}");
string FilePath(string name) => Path.Combine(directory, name + ".wav");
void WriteFixture(string path, int rate, int channels, int frames, Func<int, int, float> sample)
{
    using var writer = new WaveAudioWriter(path, rate, channels, WaveSampleEncoding.Float32);
    var block = new float[257 * channels];
    for (int offset = 0; offset < frames; offset += 257)
    {
        int count = Math.Min(257, frames - offset);
        for (int frame = 0; frame < count; frame++) for (int channel = 0; channel < channels; channel++) block[frame * channels + channel] = sample(offset + frame, channel);
        writer.Write(block, count);
    }
}

async Task RecorderCases()
{
    using var recorder = new WaveRecorder();
    string path = FilePath("selected-buses");
    string[] buses = ["a", "b"];
    await recorder.StartAsync(path, buses, maximumBlockFrames: 128, queueBlocks: 16, sampleRate: 96000, channelsPerBus: 8);
    var a = Enumerable.Range(0, 128 * 8).Select(index => index / 8192f).ToArray();
    var b = Enumerable.Range(0, 128 * 8).Select(index => -index / 8192f).ToArray();
    var inputs = new Dictionary<string, float[]> { ["a"] = a, ["b"] = b };
    Check(recorder.TryWriteBuses(inputs, 128), "record accepted first block");
    Check(recorder.TryWriteBuses(inputs, 37), "record accepted short block");
    Check(recorder.TryWriteBuses(new Dictionary<string, float[]> { ["a"] = a }, 23), "record writes absent bus as silence");
    await recorder.StopAsync();
    var status = recorder.GetStatus();
    Check(!status.IsRecording && status.WrittenFrames == 188 && status.QueuedFrames == 0 && status.Error is null, "stop drains all queued frames and finalizes header");
    Check(status.SampleRate == 96000 && status.Channels == 16 && status.MissingBusFrames == 23, "record metadata and missing bus counters");
    using (var reader = new WaveAudioReader(path))
    {
        Check(reader.FrameCount == 188 && reader.Channels == 16, "interleaved file dimensions");
        var samples = new float[188 * 16]; reader.Read(samples, 188);
        for (int channel = 0; channel < 8; channel++)
        {
            Near(samples[29 * 16 + channel], a[29 * 8 + channel], "first bus channel order");
            Near(samples[29 * 16 + 8 + channel], b[29 * 8 + channel], "second bus channel order");
            Near(samples[165 * 16 + 8 + channel], 0, "missing bus is silence");
        }
    }
    try { await recorder.StartAsync(path, buses); Check(false, "record overwrite protection"); }
    catch (IOException) { Check(true, "record overwrite protection"); }
    Check(!recorder.GetStatus().IsRecording, "failed record start is inactive");
    await recorder.StartAsync(FilePath("eight-by-ten"), Enumerable.Range(1, 10).Select(index => $"bus-{index}").ToArray(),
        WaveSampleEncoding.Pcm32, maximumBlockFrames: 128, queueBlocks: 2, sampleRate: 384000, channelsPerBus: 8);
    var eighty = Enumerable.Range(1, 10).ToDictionary(index => $"bus-{index}", index => Enumerable.Repeat(index / 16f, 128 * 8).ToArray());
    Check(recorder.TryWriteBuses(eighty, 128), "80-channel 384 kHz record block");
    Check(!recorder.TryWriteBuses(eighty, 129), "oversized callback rejected truthfully");
    await recorder.StopAsync();
    Check(recorder.GetStatus().DroppedFrames == 129, "oversize drop count");
    using var eightyReader = new WaveAudioReader(FilePath("eight-by-ten"));
    Check(eightyReader.Channels == 80 && eightyReader.SampleRate == 384000 && eightyReader.FrameCount == 128, "80-channel PCM32 WAVE format");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { await recorder.StartAsync(FilePath("cancelled"), buses, cancellationToken: cancelled.Token); Check(false, "cancel start"); }
    catch (OperationCanceledException) { Check(!File.Exists(FilePath("cancelled")), "cancelled start creates no recording"); }
}

async Task PlayerCases()
{
    string path = FilePath("deck-eight-channel");
    WriteFixture(path, 192000, 8, 8192, (frame, channel) => (frame % 1024) / 2048f + channel / 64f);
    using var player = new WaveFilePlayer(); player.ConfigureOutput(192000, 8);
    await player.OpenAsync(path);
    var status = player.GetStatus();
    Check(status.State == AudioTransportState.Stopped && status.SourceSampleRate == 192000 && status.SourceChannels == 8, "open deck stopped with source metadata");
    var block = new float[128 * 8];
    Check(player.ReadInterleaved(block, 128) == 0 && block.All(value => value == 0), "stopped transport is silent");
    player.Play(); await Read(player, block, 128);
    for (int channel = 0; channel < 8; channel++) Near(block[57 * 8 + channel], 57 / 2048f + channel / 64f, "native-rate 8ch passthrough");
    player.Pause(); Array.Fill(block, 1);
    Check(player.ReadInterleaved(block, 128) == 0 && block.All(value => value == 0), "pause emits silence");
    player.Seek(TimeSpan.FromSeconds(2048d / 192000)); player.SetChannelMap(7, 6, 5, 4, 3, 2, 1, -1);
    // Map operation seeks to the current audible position, so set the requested playhead afterwards.
    player.Seek(TimeSpan.FromSeconds(2048d / 192000)); player.Play(); await Read(player, block, 128);
    Near(block[0], 7 / 64f, "seek flushes old queued samples"); Near(block[7], 0, "explicit silent channel map");
    player.Stop();
    Check(player.GetStatus().State == AudioTransportState.Stopped, "stop changes transport state");
    await player.CloseAsync(); Check(player.GetStatus().State == AudioTransportState.Empty, "close clears deck");

    string mono = FilePath("mono"); WriteFixture(mono, 44100, 1, 4410, (_, _) => 0.25f);
    player.ConfigureOutput(48000, 2); await player.OpenAsync(mono); player.Play();
    var stereo = new float[128 * 2]; var all = new List<float>();
    for (int attempt = 0; attempt < 200 && player.GetStatus().State != AudioTransportState.Completed; attempt++)
    {
        int read = player.ReadInterleaved(stereo, 128); if (read != 0) all.AddRange(stereo.Take(read * 2)); else await Task.Delay(5);
    }
    Check(player.GetStatus().State == AudioTransportState.Completed, "resampled player reaches truthful end of file");
    Check(Math.Abs(all.Count / 2 - 4800) <= 2, "44.1 to 48 kHz duration conversion");
    Near(all[500 * 2], 0.25f, "resampler settled constant amplitude", 0.001f);
    Near(all[500 * 2], all[500 * 2 + 1], "mono mapped to both stereo channels");
    player.Loop = true; player.Play();
    int readTotal = 0;
    for (int attempt = 0; attempt < 200 && readTotal < 6000; attempt++)
    {
        int read = player.ReadInterleaved(stereo, 128); readTotal += read; if (read == 0) await Task.Delay(5);
    }
    Check(readTotal >= 6000 && player.GetStatus().State == AudioTransportState.Playing, "loop continues beyond source duration");
    player.Pause(); player.ConfigureOutput(384000, 8); await Task.Delay(100); player.Play();
    await Read(player, block, 128); Check(player.OutputSampleRate == 384000 && player.OutputChannels == 8, "deck follows engine format change");
    await player.CloseAsync();
    string lowRate = FilePath("upsample-48x"); WriteFixture(lowRate, 8000, 1, 80, (_, _) => 0.125f);
    player.Loop = false; player.ConfigureOutput(384000, 8); await player.OpenAsync(lowRate); player.Play();
    int upsampled = 0;
    for (int attempt = 0; attempt < 100 && player.GetStatus().State != AudioTransportState.Completed; attempt++)
    {
        int read = player.ReadInterleaved(block, 128); upsampled += read; if (read == 0) await Task.Delay(5);
    }
    Check(Math.Abs(upsampled - 3840) <= 1, "8 to 384 kHz conversion retains full requested duration");
    await player.CloseAsync();
    // A non-.wav local path deliberately exercises the actual Windows decoder and owned disk cache cleanup.
    string renamed = Path.Combine(directory, "numeric.wave"); File.Copy(mono, renamed);
    await player.OpenAsync(renamed);
    Check(player.GetStatus().FilePath == renamed && player.GetStatus().SourceSampleRate == 44100, "system decoder preserves original metadata/path");
    await player.CloseAsync();
}

async Task SessionCases()
{
    using var session = new AudioMediaSession(); session.Configure(96000, 4, 128);
    string path = FilePath("session-source"); WriteFixture(path, 96000, 4, 4096, (_, channel) => (channel + 1) / 16f);
    await session.Player.OpenAsync(path); session.PlaybackTargetInputId = "external"; session.PlaybackGainDb = -6.0206f; session.Player.Play();
    var destination = Enumerable.Repeat(0.1f, 128 * 4).ToArray();
    var inputs = new Dictionary<string, float[]> { ["external"] = destination };
    session.ProcessInputs(inputs, 128);
    for (int channel = 0; channel < 4; channel++) Near(destination[channel], 0.1f + (channel + 1) / 32f, "deck injection passes selected input with gain", 0.000001f);
    string recorded = FilePath("session-record"); await session.StartRecordingAsync(recorded, ["out"]);
    session.ProcessOutputs(new Dictionary<string, float[]> { ["out"] = destination }, 128);
    try { session.Configure(192000, 8, 128); Check(false, "active recording format change"); }
    catch (InvalidOperationException) { Check(true, "record format cannot change mid-file"); }
    await session.StopRecordingAsync();
    using var reader = new WaveAudioReader(recorded); Check(reader.SampleRate == 96000 && reader.Channels == 4 && reader.FrameCount == 128, "session recorder inherits actual engine format");
    await session.StartRecordingAsync(FilePath("allocation-record"), ["out"]);
    var output = new Dictionary<string, float[]> { ["out"] = destination };
    // Warm the hooks before measuring; file I/O occurs on separate workers.
    for (int attempt = 0; attempt < 4; attempt++) { Array.Clear(destination); session.ProcessInputs(inputs, 128); session.ProcessOutputs(output, 128); }
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int attempt = 0; attempt < 4; attempt++) { Array.Clear(destination); session.ProcessInputs(inputs, 128); session.ProcessOutputs(output, 128); }
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "media audio hooks allocate zero managed bytes");
    await session.StopRecordingAsync();
    Check(session.Recorder.GetStatus().WrittenFrames == 1024, "allocation check exercised active recorder hook");
}

async Task SessionReconfigurationCases()
{
    using var session = new AudioMediaSession();
    session.Configure(48000, 2, 128);
    string path = FilePath("live-format");
    string occupied = FilePath("live-format-part-002");
    byte[] marker = [7, 4, 1, 9];
    File.WriteAllBytes(occupied, marker);
    await session.StartRecordingAsync(path, ["a", "b"], WaveSampleEncoding.Pcm24);
    var stereo = new Dictionary<string, float[]>
    {
        ["a"] = Enumerable.Repeat(.125f, 128 * 2).ToArray(),
        ["b"] = Enumerable.Repeat(-.25f, 128 * 2).ToArray()
    };
    session.ProcessOutputs(stereo, 32);
    Check(await session.ReconfigureAsync(48000, 2, 64) is null, "smaller engine block keeps active recording file");
    Check(session.Recorder.GetStatus().IsRecording && session.Recorder.GetStatus().FilePath == path, "block decrease retains recording transport");
    Check(await session.ReconfigureAsync(48000, 2, 128) is null, "recorder accepts previous preallocated block capacity without segmentation");
    try { await session.ReconfigureAsync(96000, 3, 128); Check(false, "invalid live media format rejected"); }
    catch (ArgumentOutOfRangeException) { Check(session.Recorder.GetStatus().IsRecording && session.SampleRate == 48000, "invalid format leaves active file and engine media format intact"); }
    string? notification = await session.ReconfigureAsync(96000, 4, 256);
    string part3 = FilePath("live-format-part-003");
    Check(notification?.Contains("live-format-part-003.wav") == true, "format transition reports automatic new recording part");
    Check(File.ReadAllBytes(occupied).SequenceEqual(marker), "automatic segmentation never overwrites an existing part");
    Check(session.Recorder.GetStatus().IsRecording && session.Recorder.GetStatus().FilePath == part3, "recording resumes automatically in next available part");
    Check(session.SampleRate == 96000 && session.ChannelsPerStrip == 4 && session.Player.OutputSampleRate == 96000 && session.Player.OutputChannels == 4, "player and media scratch format follow live change");
    using (var first = new WaveAudioReader(path))
    {
        Check(first.SampleRate == 48000 && first.Channels == 4 && first.FrameCount == 32, "first recording part has finalized old-format WAV header");
        var samples = new float[32 * 4]; first.Read(samples, 32);
        Near(samples[0], .125f, "first part preserves first bus", .000001f);
        Near(samples[2], -.25f, "first part preserves selected bus order", .000001f);
    }
    var quad = new Dictionary<string, float[]>
    {
        ["a"] = Enumerable.Repeat(.375f, 256 * 4).ToArray(),
        ["b"] = Enumerable.Repeat(-.5f, 256 * 4).ToArray()
    };
    session.ProcessOutputs(quad, 47);
    await session.ReconfigureAsync(384000, 8, 512);
    string part4 = FilePath("live-format-part-004");
    using (var second = new WaveAudioReader(part3))
    {
        Check(second.SampleRate == 96000 && second.Channels == 8 && second.FrameCount == 47, "intermediate format is separately finalized");
        var samples = new float[47 * 8]; second.Read(samples, 47);
        Near(samples[0], .375f, "next recording part preserves first bus", .000001f);
        Near(samples[4], -.5f, "next recording part preserves second bus at new channel offset", .000001f);
    }
    Check(session.Recorder.GetStatus().IsRecording && session.Recorder.GetStatus().FilePath == part4, "second format change increments part number");
    var eight = new Dictionary<string, float[]>
    {
        ["a"] = new float[512 * 8],
        ["b"] = new float[512 * 8]
    };
    session.ProcessOutputs(eight, 59);
    await session.StopRecordingAsync();
    using (var last = new WaveAudioReader(part4))
        Check(last.SampleRate == 384000 && last.Channels == 16 && last.FrameCount == 59, "last live recording segment supports 384 kHz and multibus channels");
    Check(await session.ReconfigureAsync(192000, 2, 128) is null && !session.Recorder.GetStatus().IsRecording, "format change after explicit recorder stop does not start a new file");

    string blockPath = FilePath("live-block-growth");
    await session.StartRecordingAsync(blockPath, ["a"]);
    session.ProcessOutputs(new Dictionary<string, float[]> { ["a"] = new float[128 * 2] }, 13);
    Check(await session.ReconfigureAsync(192000, 2, 256) is not null, "growing beyond active recorder capacity automatically segments");
    session.ProcessOutputs(new Dictionary<string, float[]> { ["a"] = new float[256 * 2] }, 211);
    await session.StopRecordingAsync();
    using var grown = new WaveAudioReader(FilePath("live-block-growth-part-002"));
    Check(grown.FrameCount == 211 && session.Recorder.GetStatus().DroppedFrames == 0, "block growth continuation accepts full new block without dropped frames");
}

static async Task<int> Read(WaveFilePlayer player, float[] samples, int frames)
{
    for (int attempt = 0; attempt < 200; attempt++) { int read = player.ReadInterleaved(samples, frames); if (read > 0) return read; await Task.Delay(5); }
    throw new TimeoutException("Decoder did not deliver frames: " + player.GetStatus());
}
