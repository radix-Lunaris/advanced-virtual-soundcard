using System.Diagnostics;

namespace Auralis.Core.Asio;

public enum AsioRoutingMode { HardwareIo, VirtualLoopback, Insert }
public sealed record AsioRoutingStatus(AsioRoutingMode Mode, bool Bypassed, long ReturnedBlocks, long DryFallbackBlocks,
    long CaptureFrames, long RenderFrames, int EstimatedRoundTripFrames);

/// <summary>Routes real ASIO transport to engine hooks. Insert sends dry input before DSP and replaces only selected returns.</summary>
/// <remarks>Create and dispose while the engine is stopped. The selected sample rate must match the mixer.</remarks>
public sealed class AsioAudioRouter : IDisposable
{
    private readonly AudioEngine _engine;
    private readonly AsioBridge _bridge;
    private readonly string[] _inputIds, _outputIds;
    private readonly int _channels, _blockFrames, _rate, _captureChannels, _renderChannels;
    private readonly float[] _capture, _render;
    private readonly bool _master;
    private readonly Func<long>? _previousClock;
    private readonly Func<long> _clock;
    private HashSet<string> _activeStrips = new(StringComparer.Ordinal);
    private int _bypassed = 1;
    private int _discardCaptureBeforeNextBlock = 1;
    private long _returnedBlocks, _fallbackBlocks, _capturedFrames, _renderedFrames;
    private long _lastCallbackCount, _lastCallbackTime;
    private bool _disposed;
    public AsioRoutingMode Mode { get; }
    public bool Bypassed { get => Volatile.Read(ref _bypassed) != 0; set => Volatile.Write(ref _bypassed, value ? 1 : 0); }

    public AsioAudioRouter(AudioEngine engine, AsioBridge bridge, MixerConfiguration configuration,
        AsioRoutingMode mode = AsioRoutingMode.HardwareIo, bool useAsMasterClock = false)
    {
        ArgumentNullException.ThrowIfNull(engine); ArgumentNullException.ThrowIfNull(bridge); ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        if (engine.GetStatus().IsRunning) throw new InvalidOperationException("Stop the engine before configuring ASIO routing.");
        if (bridge.SampleRate != configuration.SampleRate) throw new InvalidOperationException("ASIO and the mixer must use the same sample rate.");
        _engine = engine; _bridge = bridge; Mode = mode;
        _inputIds = configuration.Inputs.Select(x => x.Id).ToArray(); _outputIds = configuration.Outputs.Select(x => x.Id).ToArray();
        _channels = configuration.ChannelsPerStrip; _blockFrames = configuration.BlockSize; _rate = configuration.SampleRate;
        _captureChannels = bridge.CaptureChannels; _renderChannels = bridge.RenderChannels;
        if (mode == AsioRoutingMode.Insert && (_captureChannels != _inputIds.Length * _channels || _renderChannels != _inputIds.Length * _channels))
            throw new ArgumentException("An insert requires one send and return for every configured input channel.", nameof(bridge));
        _capture = new float[_blockFrames * _captureChannels]; _render = new float[_blockFrames * _renderChannels];
        // Reserving the format for the router lifetime closes the DAW rate-change race before the mixer starts.
        bridge.DiscardCaptureBacklog();
        bridge.SetEngineRunning(true);
        bridge.RequestRenderBacklogDiscard();
        _master = useAsMasterClock;
        _clock = () => _bridge.NativeProcessedFrames;
        if (_master) { _previousClock = engine.ExternalClockFramePosition; engine.ExternalClockFramePosition = _clock; }
        _lastCallbackTime = Stopwatch.GetTimestamp();
        engine.ConfigurationValidating += ValidateConfiguration;
        if (mode == AsioRoutingMode.Insert) engine.InputsPreparedBeforeDsp += ProcessInsert;
        else { engine.InputsPreparing += ProcessCapture; engine.OutputsProcessed += ProcessRender; Bypassed = false; }
    }

    /// <summary>Rejects a changed mixer topology before any engine worker or endpoint starts.</summary>
    public void ValidateConfiguration(MixerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.SampleRate != _rate || configuration.ChannelsPerStrip != _channels || configuration.BlockSize != _blockFrames ||
            !configuration.Inputs.Select(x => x.Id).SequenceEqual(_inputIds, StringComparer.Ordinal) ||
            !configuration.Outputs.Select(x => x.Id).SequenceEqual(_outputIds, StringComparer.Ordinal) || _bridge.SampleRate != _rate)
            throw new InvalidOperationException("The mixer format or strip topology changed while ASIO was connected. Disconnect ASIO and reconnect before starting.");
        Volatile.Write(ref _discardCaptureBeforeNextBlock, 1);
        _bridge.RequestRenderBacklogDiscard();
    }

    /// <summary>Enables insert replacement for these input strips. All other strips stay dry and send silence.</summary>
    public void SetActiveStrips(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selected = new HashSet<string>(ids, StringComparer.Ordinal);
        if (selected.Any(id => !_inputIds.Contains(id, StringComparer.Ordinal))) throw new ArgumentException("An insert strip ID does not exist in the mixer.", nameof(ids));
        Volatile.Write(ref _activeStrips, selected);
    }

    public AsioRoutingStatus LastStatus
    {
        get
        {
            int estimate = checked(_bridge.BufferFrames * 2 + _blockFrames + _bridge.CaptureQueuedFrames + _bridge.RenderQueuedFrames);
            return new(Mode, Bypassed, Interlocked.Read(ref _returnedBlocks), Interlocked.Read(ref _fallbackBlocks),
                Interlocked.Read(ref _capturedFrames), Interlocked.Read(ref _renderedFrames), estimate);
        }
    }

    private bool HasLiveClock()
    {
        long callbacks = _bridge.NativeCallbackCount, now = Stopwatch.GetTimestamp();
        if (callbacks != _lastCallbackCount) { _lastCallbackCount = callbacks; _lastCallbackTime = now; }
        // Native PID queries are deliberately kept out of the audio callback.
        return _bridge.NativeRunning && now - _lastCallbackTime < Stopwatch.Frequency / 4;
    }

    private void ProcessCapture(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        if (_disposed || frames <= 0 || frames > _blockFrames || _captureChannels == 0) return;
        if (Interlocked.Exchange(ref _discardCaptureBeforeNextBlock, 0) != 0) _bridge.DiscardCaptureBacklog();
        int received = _bridge.ReadCapture(_capture, frames);
        Interlocked.Add(ref _capturedFrames, received);
        if (Bypassed) return;
        for (int strip = 0; strip < _inputIds.Length; strip++)
        {
            if (!buffers.TryGetValue(_inputIds[strip], out var destination)) continue;
            for (int channel = 0; channel < _channels; channel++)
            {
                int sourceChannel = strip * _channels + channel;
                if (sourceChannel >= _captureChannels) continue;
                for (int f = 0; f < received; f++) destination[f * _channels + channel] += _capture[f * _captureChannels + sourceChannel];
            }
        }
    }
    private void ProcessRender(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        if (_disposed || frames <= 0 || frames > _blockFrames || _renderChannels == 0) return;
        Array.Clear(_render, 0, frames * _renderChannels);
        if (!Bypassed)
            for (int strip = 0; strip < _outputIds.Length; strip++)
            {
                if (!buffers.TryGetValue(_outputIds[strip], out var source)) continue;
                for (int channel = 0; channel < _channels; channel++)
                {
                    int destinationChannel = strip * _channels + channel;
                    if (destinationChannel >= _renderChannels) continue;
                    for (int f = 0; f < frames; f++) _render[f * _renderChannels + destinationChannel] = source[f * _channels + channel];
                }
            }
        Interlocked.Add(ref _renderedFrames, _bridge.WriteRender(_render, frames));
    }

    private void ProcessInsert(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        if (_disposed || frames <= 0 || frames > _blockFrames) return;
        if (Interlocked.Exchange(ref _discardCaptureBeforeNextBlock, 0) != 0) _bridge.DiscardCaptureBacklog();
        bool bypass = Bypassed; var selected = Volatile.Read(ref _activeStrips);
        Array.Clear(_render, 0, frames * _renderChannels);
        if (!bypass)
            for (int strip = 0; strip < _inputIds.Length; strip++)
            {
                if (!selected.Contains(_inputIds[strip]) || !buffers.TryGetValue(_inputIds[strip], out var dry)) continue;
                for (int f = 0; f < frames; f++)
                    dry.AsSpan(f * _channels, _channels).CopyTo(_render.AsSpan(f * _renderChannels + strip * _channels, _channels));
            }
        // Send the dry tap before reading any return, preventing an implicit feedback path.
        Interlocked.Add(ref _renderedFrames, _bridge.WriteRender(_render, frames));
        bool live = HasLiveClock();
        int received = _bridge.ReadCapture(_capture, frames);
        Interlocked.Add(ref _capturedFrames, received);
        if (bypass || selected.Count == 0) return;
        if (!live || received != frames) { Interlocked.Increment(ref _fallbackBlocks); return; }
        for (int strip = 0; strip < _inputIds.Length; strip++)
        {
            if (!selected.Contains(_inputIds[strip]) || !buffers.TryGetValue(_inputIds[strip], out var destination)) continue;
            for (int f = 0; f < frames; f++)
                _capture.AsSpan(f * _captureChannels + strip * _channels, _channels).CopyTo(destination.AsSpan(f * _channels, _channels));
        }
        Interlocked.Increment(ref _returnedBlocks);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_engine.GetStatus().IsRunning) throw new InvalidOperationException("Stop the engine before disposing ASIO routing.");
        _engine.ConfigurationValidating -= ValidateConfiguration;
        if (Mode == AsioRoutingMode.Insert) _engine.InputsPreparedBeforeDsp -= ProcessInsert;
        else { _engine.InputsPreparing -= ProcessCapture; _engine.OutputsProcessed -= ProcessRender; }
        if (_master && ReferenceEquals(_engine.ExternalClockFramePosition, _clock)) _engine.ExternalClockFramePosition = _previousClock;
        _bridge.SetEngineRunning(false);
        _disposed = true;
    }
}
