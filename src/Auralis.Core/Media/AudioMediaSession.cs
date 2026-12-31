namespace Auralis.Core.Media;

/// <summary>Engine integration for an explicitly operated file deck and bus recorder.</summary>
public sealed class AudioMediaSession : IDisposable
{
    private readonly SemaphoreSlim _recordingLifecycle = new(1, 1);
    private MediaFormat _format = new(48000, 2, 1024);
    private PlaybackRouting _routing = new("in-1", 0, 1);
    private string? _routingError;
    private bool _disposed;
    private RecordingRequest? _recordingRequest;
    public WaveFilePlayer Player { get; } = new();
    public WaveRecorder Recorder { get; } = new();
    public int SampleRate => Volatile.Read(ref _format).SampleRate;
    public int ChannelsPerStrip => Volatile.Read(ref _format).Channels;
    public string? RoutingError => Volatile.Read(ref _routingError);

    public string PlaybackTargetInputId
    {
        get => Volatile.Read(ref _routing).InputId;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            var current = Volatile.Read(ref _routing);
            Volatile.Write(ref _routing, current with { InputId = value });
        }
    }

    public float PlaybackGainDb
    {
        get => Volatile.Read(ref _routing).GainDb;
        set
        {
            if (!float.IsFinite(value) || value is < -60 or > 12) throw new ArgumentOutOfRangeException(nameof(value));
            var current = Volatile.Read(ref _routing);
            Volatile.Write(ref _routing, current with { GainDb = value, LinearGain = MathF.Pow(10, value / 20) });
        }
    }

    /// <summary>Control thread, while the engine is stopped. No audio callback may overlap format changes.</summary>
    public void Configure(int sampleRate, int channelsPerStrip, int maximumBlockFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFormat(sampleRate, channelsPerStrip, maximumBlockFrames);
        var previous = Volatile.Read(ref _format);
        if (Recorder.GetStatus().IsRecording && (previous.SampleRate != sampleRate || previous.Channels != channelsPerStrip || previous.MaximumBlockFrames != maximumBlockFrames))
            throw new InvalidOperationException("请先停止录音，再更改引擎采样率或声道格式。");
        Player.ConfigureOutput(sampleRate, channelsPerStrip);
        Volatile.Write(ref _format, new(sampleRate, channelsPerStrip, maximumBlockFrames));
    }

    /// <summary>Control-thread transition while engine callbacks are suspended. Active recordings continue in a new, separately finalized WAV when their file format must change.</summary>
    public async Task<string?> ReconfigureAsync(int sampleRate, int channelsPerStrip, int maximumBlockFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFormat(sampleRate, channelsPerStrip, maximumBlockFrames);
        await _recordingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = Volatile.Read(ref _format);
            if (previous.SampleRate == sampleRate && previous.Channels == channelsPerStrip && previous.MaximumBlockFrames == maximumBlockFrames) return null;
            // Allocate before stopping a recording: a failed allocation leaves its old format intact.
            var nextFormat = new MediaFormat(sampleRate, channelsPerStrip, maximumBlockFrames);
            var recording = Recorder.GetStatus();
            bool split = recording.IsRecording && (previous.SampleRate != sampleRate || previous.Channels != channelsPerStrip ||
                maximumBlockFrames > (_recordingRequest?.MaximumBlockFrames ?? previous.MaximumBlockFrames));
            var request = _recordingRequest;
            if (split && request is null)
                throw new InvalidOperationException("此录音未通过媒体会话创建，无法自动保留其总线和编码设置。");
            var next = split ? NextRecordingPart(request!, maximumBlockFrames) : null;
            if (split) await Recorder.StopAsync().ConfigureAwait(false);
            Player.ConfigureOutput(sampleRate, channelsPerStrip);
            Volatile.Write(ref _format, nextFormat);
            if (!split) return null;
            try
            {
                await StartRecorderCoreAsync(next!.CurrentPath, next.BusIds, next.Encoding, false, nextFormat, CancellationToken.None).ConfigureAwait(false);
                _recordingRequest = next;
                return $"录音格式已自动切换，前一段已保存，继续录制：{System.IO.Path.GetFileName(next.CurrentPath)}";
            }
            catch (Exception error)
            {
                _recordingRequest = null;
                throw new InvalidOperationException($"前一段录音已保存：{recording.FilePath}。新分段录音无法开始：{error.Message}", error);
            }
        }
        finally { _recordingLifecycle.Release(); }
    }

    /// <summary>Single engine audio-thread hook, after capture and before strip DSP and routing.</summary>
    public void ProcessInputs(IReadOnlyDictionary<string, float[]> inputs, int frames)
    {
        var format = Volatile.Read(ref _format);
        if (frames < 0 || frames > format.MaximumBlockFrames) return;
        int sampleCount = frames * format.Channels;
        int read = Player.ReadInterleaved(format.Scratch.AsSpan(0, sampleCount), frames);
        if (read == 0) return;
        var routing = Volatile.Read(ref _routing);
        if (!inputs.TryGetValue(routing.InputId, out var destination) || destination.Length < sampleCount)
        {
            Volatile.Write(ref _routingError, "播放目标输入不存在或声道格式不匹配。");
            return;
        }
        Volatile.Write(ref _routingError, null);
        for (int sample = 0; sample < read * format.Channels; sample++) destination[sample] += format.Scratch[sample] * routing.LinearGain;
    }

    /// <summary>Single engine audio-thread hook, after output bus DSP. It never writes to disk.</summary>
    public void ProcessOutputs(IReadOnlyDictionary<string, float[]> outputs, int frames)
        => Recorder.TryWriteBuses(outputs, frames);

    public async Task StartRecordingAsync(string path, IReadOnlyList<string> busIds, WaveSampleEncoding encoding = WaveSampleEncoding.Float32,
        bool overwrite = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(busIds);
        await _recordingLifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var format = Volatile.Read(ref _format);
            var ids = busIds.ToArray();
            string fullPath = System.IO.Path.GetFullPath(path);
            await StartRecorderCoreAsync(fullPath, ids, encoding, overwrite, format, cancellationToken).ConfigureAwait(false);
            _recordingRequest = new(fullPath, fullPath, ids, encoding, 1, format.MaximumBlockFrames);
        }
        finally { _recordingLifecycle.Release(); }
    }

    public async Task StopRecordingAsync()
    {
        await _recordingLifecycle.WaitAsync().ConfigureAwait(false);
        try { await Recorder.StopAsync().ConfigureAwait(false); _recordingRequest = null; }
        finally { _recordingLifecycle.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _recordingLifecycle.Wait();
        try { if (_disposed) return; Player.Dispose(); Recorder.Dispose(); _recordingRequest = null; _disposed = true; }
        finally { _recordingLifecycle.Release(); }
    }

    private Task StartRecorderCoreAsync(string path, string[] busIds, WaveSampleEncoding encoding, bool overwrite, MediaFormat format, CancellationToken cancellationToken)
    {
        int channels = checked(Math.Max(1, busIds.Length) * format.Channels);
        int queueBlocks = Math.Clamp(33554432 / (format.MaximumBlockFrames * channels), 2, 128);
        return Recorder.StartAsync(path, busIds, encoding, format.MaximumBlockFrames, queueBlocks, overwrite, cancellationToken, format.SampleRate, format.Channels);
    }

    private static RecordingRequest NextRecordingPart(RecordingRequest previous, int maximumBlockFrames)
    {
        string directory = System.IO.Path.GetDirectoryName(previous.BasePath)!;
        string stem = System.IO.Path.GetFileNameWithoutExtension(previous.BasePath);
        for (int index = previous.Part + 1; index <= 999999; index++)
        {
            string path = System.IO.Path.Combine(directory, $"{stem}-part-{index:000}.wav");
            if (!System.IO.File.Exists(path) && !System.IO.Directory.Exists(path))
                return previous with { CurrentPath = path, Part = index, MaximumBlockFrames = maximumBlockFrames };
        }
        throw new System.IO.IOException("找不到可用的分段录音文件名。");
    }

    private static void ValidateFormat(int sampleRate, int channelsPerStrip, int maximumBlockFrames)
    {
        if (sampleRate is < 8000 or > 384000 || channelsPerStrip is not (2 or 4 or 6 or 8) || maximumBlockFrames is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
    }

    private sealed record RecordingRequest(string BasePath, string CurrentPath, string[] BusIds, WaveSampleEncoding Encoding, int Part, int MaximumBlockFrames);
    private sealed record PlaybackRouting(string InputId, float GainDb, float LinearGain);
    private sealed class MediaFormat(int sampleRate, int channels, int maximumBlockFrames)
    {
        public readonly int SampleRate = sampleRate, Channels = channels, MaximumBlockFrames = maximumBlockFrames;
        public readonly float[] Scratch = new float[maximumBlockFrames * channels];
    }
}
