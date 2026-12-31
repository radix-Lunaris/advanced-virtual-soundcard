using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Auralis.Core;

/// <summary>Synchronous audio-thread hook. Buffers are interleaved ChannelsPerStrip floats; callbacks must not block or allocate per block.</summary>
public delegate void AudioBlockProcessor(IReadOnlyDictionary<string, float[]> buffers, int frames);

/// <summary>Owns all audio clients on one MTA thread. Capture and every output have independently clocked bounded queues.</summary>
public sealed class AudioEngine : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _configurationLock = new();
    private CancellationTokenSource? _stop;
    private Thread? _worker;
    private TaskCompletionSource<bool>? _finished;
    private PreparedMix? _preparedMix;
    private MixerConfiguration? _topology;
    private EngineStatus _status = new(false, "引擎未启动", [], [], 0, 0);
    private long _processedFrames;
    private bool _disposed;
    public event Action<EngineStatus>? StatusChanged;
    /// <summary>Control-thread validation before a new worker or device starts. Receives a configuration copy; throw to reject incompatible connected providers. Handlers must not reenter Start/Stop.</summary>
    public event Action<MixerConfiguration>? ConfigurationValidating;
    /// <summary>Called after capture/external zeroing, before channel DSP. Providers may add to allocated input buffers.</summary>
    public event AudioBlockProcessor? InputsPreparing;
    /// <summary>Called after source providers and before strip DSP; intended for ASIO insert send/return replacement.</summary>
    public event AudioBlockProcessor? InputsPreparedBeforeDsp;
    /// <summary>Called after all bus DSP, before device delivery. Consumers must copy data into bounded queues.</summary>
    public event AudioBlockProcessor? OutputsProcessed;
    private Func<long>? _externalClock;
    /// <summary>Optional monotonic cumulative native audio-frame clock. Set only while stopped; the selected clock takes precedence over WASAPI sinks.</summary>
    public Func<long>? ExternalClockFramePosition
    {
        get => Volatile.Read(ref _externalClock);
        set
        {
            lock (_configurationLock)
            {
                if (_worker is { IsAlive: true }) throw new InvalidOperationException("请停止引擎后更改主时钟。");
                Volatile.Write(ref _externalClock, value);
            }
        }
    }
    /// <summary>Master-clock frames mixed since the last start; useful for scheduler diagnostics.</summary>
    public long ProcessedFrames => Interlocked.Read(ref _processedFrames);
    private string _diagnostics = "";
    public string Diagnostics => Volatile.Read(ref _diagnostics);

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WasapiDevices.Enumerate();
    }

    public EngineStatus GetStatus() => Volatile.Read(ref _status);

    /// <summary>Control-thread snapshot of the configuration currently staged for the audio worker.</summary>
    public MixerConfiguration? GetConfiguration()
    {
        lock (_configurationLock) return _preparedMix?.Configuration.Clone();
    }

    /// <summary>Device/format changes need an automatic device reconnection; DSP-only changes do not.</summary>
    public bool RequiresDeviceReopen(MixerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        lock (_configurationLock) return _topology is null || !HasSameDeviceTopology(_topology, configuration);
    }

    public async Task StartAsync(MixerConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        var snapshot = configuration.Clone();
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_worker is { IsAlive: true }) throw new InvalidOperationException("引擎已经运行。");
            ConfigurationValidating?.Invoke(snapshot.Clone());
            // Allocate and configure DSP on the calling control thread before audio starts.
            var inputBlocks = snapshot.Inputs.ToDictionary(x => x.Id, _ => new float[snapshot.BlockSize * snapshot.ChannelsPerStrip]);
            var outputBlocks = snapshot.Outputs.ToDictionary(x => x.Id, _ => new float[snapshot.BlockSize * snapshot.ChannelsPerStrip]);
            var prepared = new PreparedMix(snapshot, inputBlocks, outputBlocks, new MixerPlan(snapshot, inputBlocks, outputBlocks));
            _stop?.Dispose();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stop = _stop.Token;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _processedFrames, 0);
            var finished = _finished;
            lock (_configurationLock) { Volatile.Write(ref _preparedMix, prepared); _topology = snapshot; }
            _worker = new Thread(() => Run(prepared, stop, started, finished))
            {
                IsBackground = true, Name = "Auralis WASAPI", Priority = ThreadPriority.Highest
            };
            _worker.SetApartmentState(ApartmentState.MTA);
            _worker.Start();
            await started.Task.ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    public void UpdateConfiguration(MixerConfiguration configuration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        var copy = configuration.Clone();
        lock (_configurationLock)
        {
            if (_worker is { IsAlive: true } && _topology is not null && !HasSameDeviceTopology(_topology, copy))
                throw new InvalidOperationException("此配置需要重新连接音频设备，请通过自动配置切换应用。");
            if (_worker is { IsAlive: true } && _preparedMix is { } previous)
            {
                // Preparation must not mutate processors currently owned by the audio thread.
                // The DSP plan stages its resource/configuration adoption until a block boundary.
                var plan = previous.Plan.PrepareUpdate(copy);
                Volatile.Write(ref _preparedMix, new PreparedMix(copy, previous.Inputs, previous.Outputs, plan));
            }
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _stop?.Cancel();
            if (_finished is not null) await _finished.Task.ConfigureAwait(false);
            _worker = null;
            _stop?.Dispose(); _stop = null;
            lock (_configurationLock) { _topology = null; Volatile.Write(ref _preparedMix, null); }
        }
        finally { _lifecycle.Release(); }
    }

    private void Run(PreparedMix initial, CancellationToken stop, TaskCompletionSource<bool> started, TaskCompletionSource<bool> finished)
    {
        var config = initial.Configuration;
        var captures = new List<CaptureState>();
        var renders = new List<RenderState>();
        nint mmcss = 0;
        bool began = false;
        string finalMessage = "引擎已停止";
        try
        {
            stop.ThrowIfCancellationRequested();
            var devices = WasapiDevices.Enumerate();
            var resolvedInputs = ResolveInputs(config, devices);
            var resolvedOutputs = ResolveOutputs(config, devices);
            int block = config.BlockSize;
            int channels = config.ChannelsPerStrip;
            int rate = config.SampleRate;
            var externalClock = Volatile.Read(ref _externalClock);
            var clockSelection = OutputBusRouting.SelectMasterClock(config, resolvedOutputs, externalClock is not null);
            string runningMessage = "引擎运行中 · " + clockSelection.Description;
            var inputBlocks = initial.Inputs;
            var outputBlocks = initial.Outputs;
            var allInputs = config.Inputs.Select(x => new MeteredBlock(x.Id, inputBlocks[x.Id], channels)).ToArray();
            var allOutputs = config.Outputs.Select(x => new MeteredBlock(x.Id, outputBlocks[x.Id], channels)).ToArray();
            var externalBlocks = config.Inputs.Where(x => x.DeviceId == "external").Select(x => inputBlocks[x.Id]).ToArray();
            // Configure the hardware master before capture on a duplex adapter can reserve its clock.
            foreach (var output in config.Outputs.OrderBy(output => output.Id == clockSelection.BusId ? 0 : 1))
            {
                if (!resolvedOutputs.TryGetValue(output.Id, out string? id)) continue;
                stop.ThrowIfCancellationRequested();
                var device = devices.First(candidate => candidate.Id == id);
                IRenderEndpointStream stream = OutputBusAddressing.IsVirtual(config, output)
                    ? VirtualCableClient.Open(VirtualDeviceRole.Bus, OutputBusAddressing.GetNumber(config, output), rate, block, channels, output.DeviceFormat, id, device.Name)
                    : new WasapiEndpointStream(WasapiStream.OpenRender(id, output.Exclusive, rate, block, channels, output.DeviceFormat));
                try { renders.Add(new RenderState(output.Id, stream, outputBlocks[output.Id], block, rate, channels, output.Id == clockSelection.BusId)); }
                catch { stream.Dispose(); throw; }
            }
            foreach (var input in config.Inputs)
            {
                stop.ThrowIfCancellationRequested();
                if (!resolvedInputs.TryGetValue(input.Id, out var id)) continue;
                var device = devices.First(candidate => candidate.Id == id);
                ICaptureEndpointStream stream = VirtualDeviceNaming.TryParse(device.Name, out var role, out int index) && role == VirtualDeviceRole.Input
                    ? VirtualCableClient.Open(VirtualDeviceRole.Input, index, rate, block, channels, input.DeviceFormat, id, device.Name)
                    : new WasapiEndpointStream(WasapiStream.OpenCapture(id, input.Exclusive, rate, block, channels, input.DeviceFormat));
                try { captures.Add(new CaptureState(input.Id, stream, inputBlocks[input.Id], block, rate, channels)); }
                catch { stream.Dispose(); throw; }
            }
            // All clients open successfully before any device starts, avoiding partially active routing.
            foreach (var capture in captures) capture.Stream.Start();
            foreach (var render in renders) render.Stream.Start();
            var deviceStatuses = captures.Select(capture => capture.Stream.GetStatus(capture.Id))
                .Concat(renders.Select(render => render.Stream.GetStatus(render.Id))).ToArray();
            try { uint taskIndex = 0; mmcss = AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex); } catch (DllNotFoundException) { }
            var mixer = initial.Plan;
            using var wake = new WasapiTiming();
            var applied = initial;
            var clock = Stopwatch.StartNew();
            long nextStatusMs = 0;
            var master = renders.FirstOrDefault(render => render.IsMaster);
            double latency = captures.Select(x => x.Stream.LatencyMs + x.TargetFrames * 1000.0 / rate).DefaultIfEmpty(0).Max() + renders.Select(x => x.Stream.LatencyMs).DefaultIfEmpty(block * 1000.0 / rate).Max();
            long internalFrames = 0, internalOverruns = 0;
            long externalStart = externalClock?.Invoke() ?? 0;
            long lastExternalPosition = externalStart, lastExternalProgressMs = 0;
            Publish(new EngineStatus(true, runningMessage, [], [], 0, latency, deviceStatuses));
            began = true; started.TrySetResult(true);
            while (!stop.IsCancellationRequested)
            {
                var current = Volatile.Read(ref _preparedMix)!;
                if (!ReferenceEquals(current, applied))
                {
                    current.Plan.ApplyConfiguration();
                    mixer = current.Plan;
                    applied = current;
                }
                // A public virtual endpoint is owned by the external app. Its active native
                // format can change without reconnecting the engine or locking a WASAPI peer.
                foreach (var capture in captures) { capture.RefreshFormat(); capture.Drain(); }
                foreach (var render in renders) render.RefreshFormat();
                // A1 is the preferred hardware clock; the explicitly selected fallback is reported in status.
                // Other sinks follow via small adaptive read-clock corrections.
                // Refill the whole current hardware vacancy, including after delayed scheduler wakes.
                // The bounded pass count prevents a continuously advancing device starving other sinks.
                int maximumPasses = master is null ? Math.Max(16, rate / block / 20) : master.MaximumMixPasses;
                long internalDue;
                if (externalClock is null) internalDue = (long)(clock.ElapsedTicks * (double)rate / Stopwatch.Frequency);
                else
                {
                    long position = externalClock();
                    if (position < lastExternalPosition) throw new InvalidOperationException("外部音频主时钟已重置，请重新启动引擎。");
                    if (position > lastExternalPosition) { lastExternalPosition = position; lastExternalProgressMs = clock.ElapsedMilliseconds; }
                    else if (clock.ElapsedMilliseconds - lastExternalProgressMs > 2000) throw new TimeoutException("外部音频主时钟超过两秒没有推进，请检查 ASIO 主机。");
                    internalDue = position - externalStart;
                }
                if (master is null && internalDue - internalFrames > rate / 4)
                {
                    // A delayed consumer cannot request an unbounded burst of old audio.
                    internalFrames = internalDue - Math.Max(block, rate / 20);
                    internalOverruns++;
                }
                for (int pass = 0; pass < maximumPasses; pass++)
                {
                    master?.PumpMaster();
                    int available = master is null ? (int)Math.Min(block, Math.Max(0, internalDue - internalFrames)) : master.RequiredMixFrames(block);
                    if (available == 0) break;
                    foreach (var buffer in externalBlocks) buffer.AsSpan(0, available * channels).Clear();
                    foreach (var capture in captures) capture.Read(available);
                    InputsPreparing?.Invoke(inputBlocks, available);
                    InputsPreparedBeforeDsp?.Invoke(inputBlocks, available);
                    foreach (var meter in allInputs) meter.Meter.Add(meter.Buffer, available);
                    mixer.Process(available);
                    OutputsProcessed?.Invoke(outputBlocks, available);
                    Interlocked.Add(ref _processedFrames, available);
                    internalFrames += available;
                    foreach (var meter in allOutputs) meter.Meter.Add(meter.Buffer, available);
                    foreach (var render in renders)
                    {
                        render.SubmitMix(available);
                    }
                    master?.PumpMaster();
                }
                for (int index = master is null ? 0 : 1; index < renders.Count; index++) renders[index].PumpSecondary(block);
                if (clock.ElapsedMilliseconds >= nextStatusMs)
                {
                    nextStatusMs = clock.ElapsedMilliseconds + 50;
                    var inputMeters = allInputs.Select(x =>
                    {
                        var capture = captures.Find(c => c.Id == x.Id);
                        return x.Meter.Take(x.Id, capture is null ? 0 : capture.Queue.Underruns + capture.Stream.Discontinuities, capture?.Queue.Overruns ?? 0, mixer.GetReduction(x.Id));
                    }).ToArray();
                    var outputMeters = allOutputs.Select(x =>
                    {
                        var render = renders.Find(r => r.Id == x.Id);
                        return x.Meter.Take(x.Id, render is null ? 0 : render.Queue.Underruns + render.Stream.Discontinuities, render?.Queue.Overruns ?? 0, mixer.GetReduction(x.Id), mixer.GetLimiterReduction(x.Id));
                    }).ToArray();
                    long xruns = internalOverruns + inputMeters.Sum(x => x.Underruns + x.Overruns) + outputMeters.Sum(x => x.Underruns + x.Overruns);
                    foreach (var render in renders) render.Stream.CheckProgress();
                    deviceStatuses = captures.Select(capture => capture.Stream.GetStatus(capture.Id))
                        .Concat(renders.Select(render => render.Stream.GetStatus(render.Id))).ToArray();
                    latency = captures.Select(x => x.Stream.LatencyMs + x.TargetFrames * 1000.0 / rate).DefaultIfEmpty(0).Max() +
                        renders.Select(x => x.Stream.LatencyMs).DefaultIfEmpty(block * 1000.0 / rate).Max();
                    Volatile.Write(ref _diagnostics, string.Join("; ", captures.Select(x => x.Stream.GetDiagnostics()).Concat(renders.Select(x => x.Stream.GetDiagnostics()))));
                    Publish(new EngineStatus(true, runningMessage, inputMeters, outputMeters, xruns, latency, deviceStatuses));
                }
                wake.Wait(stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            started.TrySetCanceled(stop);
        }
        catch (Exception error)
        {
            finalMessage = $"音频引擎错误：{error.Message}";
            started.TrySetException(new InvalidOperationException(finalMessage, error));
        }
        finally
        {
            foreach (var render in renders) { try { render.Stream.Dispose(); } catch { } }
            foreach (var capture in captures) { try { capture.Stream.Dispose(); } catch { } }
            if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
            var previous = GetStatus();
            Publish(previous with { IsRunning = false, Message = finalMessage });
            if (!began && !started.Task.IsCompleted) started.TrySetCanceled(stop);
            finished.TrySetResult(true);
        }
    }

    private sealed record PreparedMix(MixerConfiguration Configuration, Dictionary<string, float[]> Inputs, Dictionary<string, float[]> Outputs, MixerPlan Plan);

    private static Dictionary<string, string> ResolveInputs(MixerConfiguration config, IReadOnlyList<AudioDeviceInfo> devices) =>
        InputDeviceRouting.ResolveInputs(config, devices);

    private static Dictionary<string, string> ResolveOutputs(MixerConfiguration config, IReadOnlyList<AudioDeviceInfo> devices) =>
        OutputBusRouting.ResolveOutputs(config, devices);

    public static bool HasSameDeviceTopology(MixerConfiguration a, MixerConfiguration b)
    {
        if (a.SampleRate != b.SampleRate || a.ChannelsPerStrip != b.ChannelsPerStrip || a.BlockSize != b.BlockSize || a.Inputs.Count != b.Inputs.Count || a.Outputs.Count != b.Outputs.Count) return false;
        for (int i = 0; i < a.Inputs.Count; i++)
            if (a.Inputs[i].Id != b.Inputs[i].Id || a.Inputs[i].DeviceId != b.Inputs[i].DeviceId || a.Inputs[i].ExpectedDeviceName != b.Inputs[i].ExpectedDeviceName ||
                a.Inputs[i].Exclusive != b.Inputs[i].Exclusive || !a.Inputs[i].DeviceFormat.EquivalentTo(b.Inputs[i].DeviceFormat)) return false;
        for (int i = 0; i < a.Outputs.Count; i++)
            if (a.Outputs[i].Id != b.Outputs[i].Id || a.Outputs[i].DeviceId != b.Outputs[i].DeviceId || a.Outputs[i].Exclusive != b.Outputs[i].Exclusive ||
                OutputBusAddressing.GetAddress(a, a.Outputs[i]) != OutputBusAddressing.GetAddress(b, b.Outputs[i]) ||
                !a.Outputs[i].DeviceFormat.EquivalentTo(b.Outputs[i].DeviceFormat)) return false;
        return true;
    }

    private void Publish(EngineStatus status)
    {
        Volatile.Write(ref _status, status);
        var handlers = StatusChanged;
        if (handlers is null) return;
        foreach (Action<EngineStatus> handler in handlers.GetInvocationList())
        {
            try { handler(status); } catch { /* A UI listener cannot terminate the audio thread. */ }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopAsync().GetAwaiter().GetResult();
        _disposed = true;
        _lifecycle.Dispose();
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);

    internal sealed class CaptureState
    {
        public string Id { get; }
        public ICaptureEndpointStream Stream { get; }
        public StereoRing Queue { get; }
        public int TargetFrames { get; private set; }
        private float[] _packet = [];
        private readonly float[] _mix;
        private CaptureResampler _resampler = null!;
        private readonly int _channels, _block, _rate;
        public CaptureState(string id, ICaptureEndpointStream stream, float[] mix, int block, int rate, int channels)
        {
            Id = id; Stream = stream; _mix = mix;
            _channels = channels; _block = block; _rate = rate;
            Queue = new StereoRing(Math.Max(rate / 2, block * 16), channels);
            PrepareFormat();
        }
        private void PrepareFormat()
        {
            Queue.Clear();
            TargetFrames = Math.Max(_block * 2, (int)Math.Ceiling(Stream.BufferFrames * (double)_rate / Stream.SampleRate));
            TargetFrames = Math.Clamp(TargetFrames, _block * 2, Math.Max(_block * 2, _rate / 4));
            _packet = new float[checked(Math.Max(8192, Stream.BufferFrames) * _channels)];
            _resampler = new CaptureResampler(Stream.SampleRate, _rate, _channels);
        }
        public void RefreshFormat()
        {
            if (Stream.RefreshFormat()) PrepareFormat();
        }
        public void Drain()
        {
            for (int packet = 0; packet < 32; packet++)
            {
                int count = Stream.Read(_packet, _packet.Length / _channels);
                if (count == 0)
                {
                    // A bridge transfer can discover a new generation after this wake's
                    // initial query. Do not play one more block from the obsolete queue.
                    RefreshFormat();
                    break;
                }
                _resampler.Push(_packet, count, Queue);
            }
        }
        public void Read(int frames)
        {
            Queue.ReadClocked(_mix, frames, TargetFrames);
        }
    }

    internal sealed class RenderState
    {
        private RenderRateBuffer _rateBuffer = null!;
        private readonly int _channels, _block, _rate;
        private float[] _pending = [];
        private int _pendingFrames, _offset;
        public string Id { get; }
        public IRenderEndpointStream Stream { get; }
        public StereoRing Queue => _rateBuffer.Queue;
        public float[] MixBuffer { get; }
        public bool IsMaster { get; }
        public int MaximumMixPasses { get; private set; }

        public RenderState(string id, IRenderEndpointStream stream, float[] mix, int block, int rate, int channels, bool master)
        {
            Id = id; Stream = stream; MixBuffer = mix; IsMaster = master; _channels = channels; _block = block; _rate = rate;
            PrepareFormat();
        }
        private void PrepareFormat()
        {
            _rateBuffer = new RenderRateBuffer(_rate, Stream.SampleRate, _channels, _block, Stream.BufferFrames);
            _pending = new float[checked(_rateBuffer.DeviceBlockFrames * _channels)];
            _pendingFrames = _offset = 0;
            MaximumMixPasses = Math.Min(4096, (int)Math.Ceiling(Stream.BufferFrames * (double)_rate / Stream.SampleRate / _block) + 4);
        }
        public void RefreshFormat()
        {
            if (Stream.RefreshFormat()) PrepareFormat();
        }

        public void SubmitMix(int frames) => _rateBuffer.Push(MixBuffer.AsSpan(0, frames * _channels), frames);

        public int RequiredMixFrames(int maximumFrames) => _rateBuffer.RequiredMixFrames(Stream.WritableFrames, maximumFrames);

        // The master has already set the engine pace. Preserve its exact rational conversion
        // without the adaptive queue clock used for independently clocked secondary devices.
        public void PumpMaster()
        {
            int passes = Stream.BufferFrames / _rateBuffer.DeviceBlockFrames + 3;
            for (int pass = 0; pass < passes; pass++)
            {
                int count = Math.Min(_rateBuffer.DeviceBlockFrames, Math.Min(Queue.Count, Stream.WritableFrames));
                if (count <= 0) return;
                Queue.Peek(_pending, count);
                int accepted = Stream.Write(_pending.AsSpan(0, count * _channels), count);
                if (accepted == 0 && Stream.RefreshFormat()) { PrepareFormat(); return; }
                Queue.Consume(accepted);
                if (accepted < count) return;
            }
        }

        private void FlushPending()
        {
            if (_pendingFrames == 0) return;
            int written = Stream.Write(_pending.AsSpan(_offset * _channels, _pendingFrames * _channels), _pendingFrames);
            if (written == 0 && Stream.RefreshFormat()) { PrepareFormat(); return; }
            _pendingFrames -= written; _offset += written;
        }

        public void PumpSecondary(int blockFrames)
        {
            int maximumPasses = Stream.BufferFrames / _rateBuffer.DeviceBlockFrames + 3;
            for (int pass = 0; pass < maximumPasses; pass++)
            {
                FlushPending();
                if (_pendingFrames != 0) break;
                int frames = Math.Min(_rateBuffer.DeviceBlockFrames, Stream.WritableFrames);
                if (frames == 0) break;
                Queue.ReadClocked(_pending, frames, _rateBuffer.TargetFrames);
                _offset = 0; _pendingFrames = frames; FlushPending();
            }
        }
    }
    private sealed class MeteredBlock(string id, float[] buffer, int channels)
    {
        public string Id { get; } = id;
        public float[] Buffer { get; } = buffer;
        public MeterAccumulator Meter { get; } = new(channels);
    }

    private sealed class MeterAccumulator(int channels)
    {
        private float _left, _right;
        private readonly float[] _channelPeaks = new float[channels];
        private double _sum;
        private long _samples;
        public void Add(float[] stereo, int frames)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                for (int channel = 0; channel < channels; channel++)
                {
                    float value = Math.Abs(stereo[frame * channels + channel]);
                    _channelPeaks[channel] = Math.Max(_channelPeaks[channel], value);
                    if (channel % 2 == 0) _left = Math.Max(_left, value);
                    else _right = Math.Max(_right, value);
                    _sum += (double)value * value;
                }
            }
            _samples += frames * channels;
        }
        public MeterReading Take(string id, long underruns, long overruns, (float Compressor, float Gate, float DeEsser) reduction = default, float limiterReduction = 0)
        {
            var meter = new MeterReading(id, _left, _right, _samples == 0 ? 0 : (float)Math.Sqrt(_sum / _samples), underruns, overruns, reduction.Compressor, reduction.Gate, reduction.DeEsser, limiterReduction, _channelPeaks.ToArray());
            _left = _right = 0; _sum = 0; _samples = 0;
            _channelPeaks.AsSpan().Clear();
            return meter;
        }
    }
}
