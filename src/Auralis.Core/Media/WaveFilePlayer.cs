namespace Auralis.Core.Media;

/// <summary>Streaming WAV deck. File access and sample-rate conversion run on its decoder worker, never on the audio callback.</summary>
public sealed class WaveFilePlayer : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Playback? _playback;
    private OutputFormat _format = new(48000, 2);
    private int _loop;
    private bool _disposed;
    public bool Loop { get => Volatile.Read(ref _loop) != 0; set => Volatile.Write(ref _loop, value ? 1 : 0); }
    public int OutputSampleRate => Volatile.Read(ref _format).SampleRate;
    public int OutputChannels => Volatile.Read(ref _format).Channels;

    public void ConfigureOutput(int sampleRate, int channels)
    {
        if (sampleRate is < 8000 or > 384000 || channels is not (2 or 4 or 6 or 8)) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        var old = Volatile.Read(ref _format);
        if (old.SampleRate != sampleRate || old.Channels != channels) Volatile.Write(ref _format, new(sampleRate, channels));
    }

    public AudioPlaybackStatus GetStatus()
    {
        var playback = Volatile.Read(ref _playback);
        if (playback is null) return new(AudioTransportState.Empty, null, TimeSpan.Zero, TimeSpan.Zero, 0, 0, 0, null);
        var queue = Volatile.Read(ref playback.Current);
        double position = queue is null ? 0 : queue.StartSourceFrame / (double)playback.SampleRate + Interlocked.Read(ref queue.ConsumedFrames) / (double)queue.Format.SampleRate;
        if (Loop && playback.FrameCount > 0) position %= playback.FrameCount / (double)playback.SampleRate;
        if ((AudioTransportState)Volatile.Read(ref playback.Transport) == AudioTransportState.Completed) position = playback.FrameCount / (double)playback.SampleRate;
        return new((AudioTransportState)Volatile.Read(ref playback.Transport), playback.Path,
            TimeSpan.FromSeconds(Math.Clamp(position, 0, playback.FrameCount / (double)Math.Max(playback.SampleRate, 1))),
            TimeSpan.FromSeconds(playback.FrameCount / (double)Math.Max(playback.SampleRate, 1)), playback.SampleRate, playback.Channels,
            Interlocked.Read(ref playback.UnderrunFrames), Volatile.Read(ref playback.Error));
    }

    public async Task OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
            if (!File.Exists(fullPath)) throw new FileNotFoundException("找不到要播放的音频文件。", fullPath);
            string? ownedCache = null;
            if (!Path.GetExtension(fullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                string directory = Path.Combine(Path.GetTempPath(), "Auralis", "MediaCache");
                Directory.CreateDirectory(directory);
                ownedCache = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav");
                try { await MediaFoundationDecode.DecodeToWaveAsync(fullPath, ownedCache, cancellationToken: cancellationToken).ConfigureAwait(false); }
                catch { TryDeleteCache(ownedCache); throw; }
            }
            var playback = new Playback(fullPath, ownedCache);
            playback.Worker = Task.Factory.StartNew(() => DecodeWorker(playback), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try { await playback.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch
            {
                playback.Cancel.Cancel(); playback.Signal();
                await playback.Worker.ConfigureAwait(false);
                playback.Dispose();
                throw;
            }
            Volatile.Write(ref _playback, playback);
        }
        finally { _lifecycle.Release(); }
    }

    public void Play()
    {
        var playback = RequirePlayback();
        if ((AudioTransportState)Volatile.Read(ref playback.Transport) == AudioTransportState.Faulted) throw new InvalidOperationException(playback.Error);
        if ((AudioTransportState)Volatile.Read(ref playback.Transport) == AudioTransportState.Completed) RequestSeek(playback, 0);
        Volatile.Write(ref playback.Transport, (int)AudioTransportState.Playing);
        playback.Signal();
    }

    public void Pause()
    {
        var playback = RequirePlayback();
        Interlocked.CompareExchange(ref playback.Transport, (int)AudioTransportState.Paused, (int)AudioTransportState.Playing);
    }

    public void Stop()
    {
        var playback = RequirePlayback();
        if ((AudioTransportState)Volatile.Read(ref playback.Transport) == AudioTransportState.Faulted) return;
        Volatile.Write(ref playback.Transport, (int)AudioTransportState.Stopped);
        RequestSeek(playback, 0);
    }

    public void Seek(TimeSpan position)
    {
        var playback = RequirePlayback();
        if (!double.IsFinite(position.TotalSeconds) || position < TimeSpan.Zero || position.TotalSeconds > playback.FrameCount / (double)playback.SampleRate)
            throw new ArgumentOutOfRangeException(nameof(position));
        RequestSeek(playback, Math.Clamp((long)Math.Round(position.TotalSeconds * playback.SampleRate), 0, playback.FrameCount));
        Interlocked.CompareExchange(ref playback.Transport, (int)AudioTransportState.Paused, (int)AudioTransportState.Completed);
    }

    /// <summary>Select source channels for a stereo output. Use SetChannelMap(params int[]) for multichannel output.</summary>
    public void SetChannelMap(int leftChannel, int rightChannel)
        => SetChannelMap([leftChannel, rightChannel]);

    /// <summary>Map each output channel to a source channel; minus one emits silence.</summary>
    public void SetChannelMap(params int[] sourceChannels)
    {
        var playback = RequirePlayback();
        if (sourceChannels.Length != OutputChannels || sourceChannels.Any(index => index < -1 || index >= playback.Channels)) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        Volatile.Write(ref playback.ChannelMap, sourceChannels.ToArray());
        RequestSeek(playback, (long)(GetStatus().Position.TotalSeconds * playback.SampleRate));
    }

    /// <summary>Single audio consumer. Fills the whole requested region, using silence on pause or underrun.</summary>
    public int ReadStereo(Span<float> stereo, int frames)
    {
        if (OutputChannels != 2) throw new InvalidOperationException("Use ReadInterleaved for multichannel playback.");
        return ReadInterleaved(stereo, frames);
    }

    public int ReadInterleaved(Span<float> samples, int frames)
    {
        var format = Volatile.Read(ref _format);
        if (frames < 0 || frames > samples.Length / format.Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        samples[..(frames * format.Channels)].Clear();
        var playback = Volatile.Read(ref _playback);
        if (playback is null || (AudioTransportState)Volatile.Read(ref playback.Transport) != AudioTransportState.Playing) return 0;
        var queue = Volatile.Read(ref playback.Current);
        if (queue is null || queue.Format != format || !ReferenceEquals(queue.Request, Volatile.Read(ref playback.PendingSeek))) return 0;
        int count = queue.Samples.Read(samples, frames);
        Interlocked.Add(ref queue.ConsumedFrames, count);
        if (count < frames)
        {
            if (Volatile.Read(ref queue.EndOfFile) && queue.Samples.Count == 0)
                Interlocked.CompareExchange(ref playback.Transport, (int)AudioTransportState.Completed, (int)AudioTransportState.Playing);
            else Interlocked.Add(ref playback.UnderrunFrames, frames - count);
        }
        return count;
    }

    public async Task CloseAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await CloseCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseCoreAsync()
    {
        var playback = Interlocked.Exchange(ref _playback, null);
        if (playback is null) return;
        playback.Cancel.Cancel(); playback.Signal();
        await playback.Worker!.ConfigureAwait(false);
        playback.Dispose();
    }

    private Playback RequirePlayback()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Volatile.Read(ref _playback) ?? throw new InvalidOperationException("Open an audio file first.");
    }

    private static void RequestSeek(Playback playback, long frame)
    {
        Volatile.Write(ref playback.PendingSeek, new(frame));
        playback.Signal();
    }

    private void DecodeWorker(Playback playback)
    {
        try
        {
            using var reader = new WaveAudioReader(playback.DecodedPath);
            playback.SampleRate = reader.SampleRate; playback.Channels = reader.Channels; playback.FrameCount = reader.FrameCount;
            const int nativeFrames = 1024;
            var native = new float[nativeFrames * reader.Channels];
            var format = Volatile.Read(ref _format);
            playback.ChannelMap = DefaultMap(reader.Channels, format.Channels);
            var mapped = new float[nativeFrames * format.Channels];
            int maximumConvertedFrames = (int)Math.Ceiling(nativeFrames * format.SampleRate / (double)reader.SampleRate) + 4;
            var converted = new float[maximumConvertedFrames * format.Channels];
            var resampler = new MediaResampler(reader.SampleRate, format.SampleRate, format.Channels);
            var request = Volatile.Read(ref playback.PendingSeek);
            var queue = new PlaybackQueue(0, format, maximumConvertedFrames, request);
            Volatile.Write(ref playback.Current, queue);
            bool ready = false;
            while (!playback.Cancel.IsCancellationRequested)
            {
                var requestedSeek = Volatile.Read(ref playback.PendingSeek);
                long seekFrame = ReferenceEquals(requestedSeek, request) ? -1 : requestedSeek.Frame;
                request = requestedSeek;
                var requestedFormat = Volatile.Read(ref _format);
                if (requestedFormat != format)
                {
                    if (seekFrame < 0) seekFrame = queue.StartSourceFrame + (long)(Interlocked.Read(ref queue.ConsumedFrames) * (double)reader.SampleRate / format.SampleRate);
                    format = requestedFormat;
                    playback.ChannelMap = DefaultMap(reader.Channels, format.Channels);
                    mapped = new float[nativeFrames * format.Channels];
                    maximumConvertedFrames = (int)Math.Ceiling(nativeFrames * format.SampleRate / (double)reader.SampleRate) + 4;
                    converted = new float[maximumConvertedFrames * format.Channels];
                }
                if (seekFrame >= 0)
                {
                    seekFrame = Math.Clamp(seekFrame, 0, reader.FrameCount);
                    reader.Seek(seekFrame);
                    resampler = new MediaResampler(reader.SampleRate, format.SampleRate, format.Channels);
                    queue = new PlaybackQueue(seekFrame, format, maximumConvertedFrames, request);
                    Volatile.Write(ref playback.Current, queue);
                }
                if (queue.Samples.FreeFrames < maximumConvertedFrames) { playback.Wake.WaitOne(20); continue; }
                int count = reader.Read(native, nativeFrames);
                if (count == 0)
                {
                    if (Loop && reader.FrameCount != 0)
                    {
                        reader.Seek(0);
                        Volatile.Write(ref queue.EndOfFile, false);
                        continue;
                    }
                    Volatile.Write(ref queue.EndOfFile, true);
                    if (!ready) { ready = true; playback.Ready.TrySetResult(); }
                    playback.Wake.WaitOne(20);
                    continue;
                }
                var map = Volatile.Read(ref playback.ChannelMap);
                for (int frame = 0; frame < count; frame++)
                {
                    for (int channel = 0; channel < format.Channels; channel++)
                        mapped[frame * format.Channels + channel] = map[channel] < 0 ? 0 : native[frame * reader.Channels + map[channel]];
                }
                int convertedFrames = resampler.Process(mapped, count, converted);
                if (queue.Samples.Write(converted, convertedFrames) != convertedFrames) throw new InvalidOperationException("Playback decoder queue capacity exceeded.");
                if (!ready && queue.Samples.Count >= Math.Min(Math.Max(4096, format.SampleRate / 10), reader.FrameCount * (double)format.SampleRate / reader.SampleRate))
                { ready = true; playback.Ready.TrySetResult(); }
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref playback.Error, error.Message);
            Volatile.Write(ref playback.Transport, (int)AudioTransportState.Faulted);
            playback.Ready.TrySetException(error);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        CloseAsync().GetAwaiter().GetResult();
        _disposed = true; _lifecycle.Dispose();
    }

    private static int[] DefaultMap(int sourceChannels, int outputChannels)
        => Enumerable.Range(0, outputChannels).Select(index => sourceChannels == 1 && index < 2 ? 0 : index < sourceChannels ? index : -1).ToArray();
    private sealed record OutputFormat(int SampleRate, int Channels);
    private static void TryDeleteCache(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private sealed record SeekRequest(long Frame);
    private sealed class PlaybackQueue(long startSourceFrame, OutputFormat format, int maximumBlockFrames, SeekRequest request)
    {
        public readonly InterleavedTransferQueue Samples = new(Math.Max(maximumBlockFrames * 2, Math.Min(192000, format.SampleRate * 2)), format.Channels);
        public readonly OutputFormat Format = format;
        public readonly SeekRequest Request = request;
        public readonly long StartSourceFrame = startSourceFrame;
        public long ConsumedFrames;
        public bool EndOfFile;
    }
    private sealed class Playback(string path, string? ownedCache) : IDisposable
    {
        public readonly string Path = path;
        public readonly string DecodedPath = ownedCache ?? path;
        public readonly CancellationTokenSource Cancel = new();
        public readonly AutoResetEvent Wake = new(false);
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Worker;
        public int SampleRate, Channels, Transport = (int)AudioTransportState.Stopped;
        public long FrameCount, UnderrunFrames;
        public SeekRequest PendingSeek = new(0);
        public string? Error;
        public PlaybackQueue? Current;
        public int[] ChannelMap = [0, 1];
        public void Signal() { try { Wake.Set(); } catch (ObjectDisposedException) { } }
        public void Dispose() { Cancel.Dispose(); Wake.Dispose(); if (ownedCache is not null) TryDeleteCache(ownedCache); }
    }
}
