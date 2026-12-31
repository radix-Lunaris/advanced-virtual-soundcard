namespace Auralis.Core.Media;

/// <summary>Explicitly started, bounded, asynchronous multibus recorder. The audio producer never touches a file or waits for disk.</summary>
public sealed class WaveRecorder : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Recording? _active;
    private Recording? _last;
    private bool _disposed;

    public AudioRecordingStatus GetStatus()
    {
        var state = Volatile.Read(ref _active) ?? Volatile.Read(ref _last);
        return state?.Status() ?? new(false, null, 48000, 0, 0, 0, 0, 0, null);
    }

    public async Task StartAsync(string path, IReadOnlyList<string> busIds, WaveSampleEncoding encoding = WaveSampleEncoding.Float32,
        int maximumBlockFrames = 1024, int queueBlocks = 128, bool overwrite = false, CancellationToken cancellationToken = default,
        int sampleRate = 48000, int channelsPerBus = 2)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(busIds);
        if (busIds.Count is < 1 or > 10 || busIds.Any(string.IsNullOrWhiteSpace) || busIds.Distinct(StringComparer.Ordinal).Count() != busIds.Count)
            throw new ArgumentException("Select one to ten distinct buses.", nameof(busIds));
        if (maximumBlockFrames is < 1 or > 8192 || queueBlocks is < 2 or > 512) throw new ArgumentOutOfRangeException(nameof(maximumBlockFrames));
        if (sampleRate is < 8000 or > 384000 || channelsPerBus is not (2 or 4 or 6 or 8)) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if ((long)maximumBlockFrames * queueBlocks * busIds.Count * channelsPerBus > 33554432) throw new ArgumentException("Recorder queue cannot exceed 128 MiB. Reduce queue blocks or maximum block frames.");
        if (!Enum.IsDefined(encoding)) throw new ArgumentOutOfRangeException(nameof(encoding));
        string fullPath = Path.GetFullPath(path);
        if (!Path.GetExtension(fullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Recording destination must use .wav.", nameof(path));
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_active is { } previous)
            {
                if (Volatile.Read(ref previous.Accepting) && previous.Worker is { IsCompleted: false })
                    throw new InvalidOperationException("A recording is already active. Stop it before starting another.");
                Volatile.Write(ref _active, null);
                await previous.Worker!.ConfigureAwait(false); previous.Wake.Dispose();
            }
            var state = new Recording(fullPath, busIds.ToArray(), maximumBlockFrames, queueBlocks, sampleRate, channelsPerBus);
            state.Worker = Task.Factory.StartNew(() => WriteWorker(state, encoding, overwrite), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try { await state.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch
            {
                Volatile.Write(ref state.Accepting, false); state.Wake.Set();
                await state.Worker.ConfigureAwait(false); state.Wake.Dispose();
                throw;
            }
            Volatile.Write(ref _last, state);
            Volatile.Write(ref _active, state);
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>Audio-thread hook; one producer only. Missing selected buses are written as silence and counted.</summary>
    public bool TryWriteBuses(IReadOnlyDictionary<string, float[]> buses, int frames)
    {
        var state = Volatile.Read(ref _active);
        if (state is null || !Volatile.Read(ref state.Accepting)) return false;
        Interlocked.Increment(ref state.ProducerBusy);
        try
        {
            if (!Volatile.Read(ref state.Accepting)) return false;
            if (frames < 0 || frames > state.MaximumBlockFrames) { Interlocked.Add(ref state.DroppedFrames, Math.Max(0, frames)); return false; }
            if (frames == 0) return true;
            long write = state.WritePosition;
            if (write - Volatile.Read(ref state.ReadPosition) >= state.Blocks.Length) { Interlocked.Add(ref state.DroppedFrames, frames); return false; }
            int slot = (int)(write % state.Blocks.Length);
            var target = state.Blocks[slot];
            bool missing = false;
            for (int bus = 0; bus < state.BusIds.Length; bus++)
            {
                bool valid = buses.TryGetValue(state.BusIds[bus], out var source) && source.Length >= frames * state.ChannelsPerBus;
                if (!valid) missing = true;
                for (int frame = 0; frame < frames; frame++)
                {
                    int destination = frame * state.Channels + bus * state.ChannelsPerBus;
                    if (valid) source!.AsSpan(frame * state.ChannelsPerBus, state.ChannelsPerBus).CopyTo(target.AsSpan(destination, state.ChannelsPerBus));
                    else target.AsSpan(destination, state.ChannelsPerBus).Clear();
                }
            }
            if (missing) Interlocked.Add(ref state.MissingBusFrames, frames);
            state.FrameCounts[slot] = frames;
            Interlocked.Add(ref state.QueuedFrames, frames);
            Volatile.Write(ref state.WritePosition, write + 1);
            return true;
        }
        finally { Interlocked.Decrement(ref state.ProducerBusy); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = Interlocked.Exchange(ref _active, null);
            if (state is null) return;
            Volatile.Write(ref state.Accepting, false);
            state.Wake.Set();
            await state.Worker!.ConfigureAwait(false);
            state.Wake.Dispose();
        }
        finally { _lifecycle.Release(); }
    }

    private static void WriteWorker(Recording state, WaveSampleEncoding encoding, bool overwrite)
    {
        try
        {
            using var writer = new WaveAudioWriter(state.Path, state.SampleRate, state.Channels, encoding, overwrite);
            state.Ready.TrySetResult();
            while (Volatile.Read(ref state.Accepting) || Volatile.Read(ref state.ProducerBusy) != 0 || state.ReadPosition != Volatile.Read(ref state.WritePosition))
            {
                long read = state.ReadPosition;
                if (read == Volatile.Read(ref state.WritePosition)) { state.Wake.WaitOne(5); continue; }
                int slot = (int)(read % state.Blocks.Length), frames = state.FrameCounts[slot];
                writer.Write(state.Blocks[slot].AsSpan(0, frames * state.Channels), frames);
                Interlocked.Exchange(ref state.WrittenFrames, writer.FramesWritten);
                Interlocked.Add(ref state.QueuedFrames, -frames);
                Volatile.Write(ref state.ReadPosition, read + 1);
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref state.Accepting, false);
            while (Volatile.Read(ref state.ProducerBusy) != 0) Thread.Yield();
            Volatile.Write(ref state.Error, error.Message);
            Interlocked.Add(ref state.DroppedFrames, Interlocked.Exchange(ref state.QueuedFrames, 0));
            state.Ready.TrySetException(error);
        }
        finally { Volatile.Write(ref state.Accepting, false); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopAsync().GetAwaiter().GetResult();
        _disposed = true;
        _lifecycle.Dispose();
    }

    private sealed class Recording
    {
        public readonly string Path;
        public readonly string[] BusIds;
        public readonly int Channels, MaximumBlockFrames, SampleRate, ChannelsPerBus;
        public readonly float[][] Blocks;
        public readonly int[] FrameCounts;
        public readonly AutoResetEvent Wake = new(false);
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Worker;
        public bool Accepting = true;
        public int ProducerBusy;
        public long ReadPosition, WritePosition, WrittenFrames, QueuedFrames, DroppedFrames, MissingBusFrames;
        public string? Error;
        public Recording(string path, string[] ids, int maximumBlockFrames, int queueBlocks, int sampleRate, int channelsPerBus)
        {
            Path = path; BusIds = ids; ChannelsPerBus = channelsPerBus; Channels = ids.Length * channelsPerBus; MaximumBlockFrames = maximumBlockFrames; SampleRate = sampleRate;
            Blocks = Enumerable.Range(0, queueBlocks).Select(_ => new float[maximumBlockFrames * Channels]).ToArray();
            FrameCounts = new int[queueBlocks];
        }
        public AudioRecordingStatus Status() => new(Volatile.Read(ref Accepting) && Worker is { IsCompleted: false }, Path, SampleRate, Channels,
            Interlocked.Read(ref WrittenFrames), Interlocked.Read(ref QueuedFrames), Interlocked.Read(ref DroppedFrames), Interlocked.Read(ref MissingBusFrames), Volatile.Read(ref Error));
    }
}
