using System.Runtime.InteropServices;
using System.Diagnostics;

namespace Auralis.Core;

/// <summary>All methods, including disposal, belong to the creating audio worker.</summary>
internal sealed class WasapiStream : IDisposable
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly bool _captureMode;
    private readonly bool _ownsCom;
    private readonly int _channels;
    private IMMDevice? _device;
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private IAudioRenderClient? _render;
    private IAudioClock? _clock;
    private WasapiFormat _format = null!;
    private WasapiFormat? _sharedDeviceFormat;
    private DeviceFormatSettings _requestedFormat = new();
    private string _deviceName = "";
    private float[] _nativeRenderPacket = [];
    private float[] _pending = [];
    private int _pendingOffset, _pendingFrames;
    private bool _exclusive;
    private EventWaitHandle? _renderEvent;
    private float[] _renderPacket = [];
    private int _stagedFrames;
    private bool _packetReady;
    private long _lastSubmission, _lastClockProgress, _lastProgressCheck;
    private ulong _lastClockPosition;
    private long _submittedPackets;
    private long _deviceDefaultPeriod, _deviceMinimumPeriod, _exclusivePeriod;
    private bool _receivedPacket, _started, _disposed;

    public string DeviceId { get; private set; } = "";
    public int SampleRate => _format.SampleRate;
    public int Channels => _channels;
    public int NativeChannels => _format.Channels;
    public int BufferFrames { get; private set; }
    public double LatencyMs { get; private set; }
    public long Discontinuities { get; private set; }
    public string GetDiagnostics()
    {
        CheckOwner();
        uint padding = 0;
        int paddingResult = _exclusive ? 0 : _client!.GetCurrentPadding(out padding);
        ulong frequency = 0, position = 0;
        int clockResult = _clock?.GetPosition(out position, out _) ?? -1;
        _clock?.GetFrequency(out frequency);
        return $"{(_captureMode ? "capture" : "render")} {SampleRate}Hz {Channels}ch/native{NativeChannels} {_format.Bits}bit {(_format.IsFloat ? "float" : "PCM")} {(_exclusive ? "exclusive-event" : "shared")} buffer={BufferFrames} periodMs={_exclusivePeriod / 10000.0:0.###}/default{_deviceDefaultPeriod / 10000.0:0.###}/min{_deviceMinimumPeriod / 10000.0:0.###} padding={padding} paddingHr=0x{paddingResult:X8} staged={_stagedFrames} submitted={_submittedPackets} clock={position}/{frequency} clockHr=0x{clockResult:X8}";
    }

    private WasapiStream(string deviceId, bool capture, int channels)
    {
        if (channels is not (2 or 4 or 6 or 8)) throw new ArgumentOutOfRangeException(nameof(channels), "声道数必须是 2、4、6 或 8。");
        _captureMode = capture;
        _channels = channels;
        _ownsCom = WasapiNative.InitializeCom();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator();
            if (deviceId == "default")
                WasapiNative.Check(enumerator.GetDefaultAudioEndpoint(capture ? 1 : 0, 0, out _device), "打开默认音频设备");
            else
                WasapiNative.Check(enumerator.GetDevice(deviceId, out _device), "打开指定音频设备");
            WasapiNative.Check(_device.GetId(out var resolvedId), "读取设备 ID");
            DeviceId = resolvedId;
            _client = WasapiNative.Activate(_device);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { WasapiNative.Release(enumerator); }
    }

    public static WasapiStream OpenCapture(string deviceId, int blockFrames, int channels = 2) =>
        OpenCapture(deviceId, false, 48000, blockFrames, channels, new DeviceFormatSettings());

    public static WasapiStream OpenCapture(string deviceId, bool exclusive, int engineRate, int engineBlock, int channels, DeviceFormatSettings settings) =>
        Open(deviceId, true, exclusive, engineRate, engineBlock, channels, settings);

    public static WasapiStream OpenRender(string deviceId, bool exclusive, int sampleRate, int blockFrames, int channels = 2) =>
        OpenRender(deviceId, exclusive, sampleRate, blockFrames, channels, new DeviceFormatSettings());

    public static WasapiStream OpenRender(string deviceId, bool exclusive, int engineRate, int engineBlock, int channels, DeviceFormatSettings settings) =>
        Open(deviceId, false, exclusive, engineRate, engineBlock, channels, settings);

    private static WasapiStream Open(string deviceId, bool capture, bool exclusive, int engineRate, int engineBlock, int channels, DeviceFormatSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings); settings.Validate();
        if (!MixerConfiguration.SupportedSampleRates.Contains(engineRate)) throw new ArgumentOutOfRangeException(nameof(engineRate));
        if (engineBlock <= 0) throw new ArgumentOutOfRangeException(nameof(engineBlock));
        var stream = new WasapiStream(deviceId, capture, channels) { _exclusive = exclusive,
            _requestedFormat = new DeviceFormatSettings { SampleRate = settings.SampleRate, SampleFormat = settings.SampleFormat, BufferFrames = settings.BufferFrames } };
        IntPtr pointer = IntPtr.Zero;
        try
        {
            stream._deviceName = WasapiNative.GetName(stream._device!);
            stream._sharedDeviceFormat = exclusive ? null : WasapiNative.TryGetDeviceFormat(stream._device!);
            WasapiNative.Check(stream._client!.GetDevicePeriod(out stream._deviceDefaultPeriod, out stream._deviceMinimumPeriod), "查询设备缓冲周期");
            if (exclusive)
            {
                int rate = settings.SampleRate == 0 ? engineRate : settings.SampleRate;
                pointer = stream.FindExclusiveFormat(rate, channels, settings.SampleFormat);
                stream._format = WasapiFormat.Parse(pointer);
                long period = DeviceFormatNegotiation.RequestedPeriod(settings.BufferFrames, rate, stream._deviceDefaultPeriod, stream._deviceMinimumPeriod);
                stream._exclusivePeriod = period;
                // Capture uses timer-driven packets; render requires complete event-driven packets.
                const uint eventCallback = 0x00040000;
                uint flags = capture ? 0u : eventCallback;
                int hr = stream._client.Initialize(1, flags, period, period, pointer, IntPtr.Zero);
                if (hr == unchecked((int)0x88890019))
                {
                    WasapiNative.Check(stream._client.GetBufferSize(out var alignedFrames), "读取对齐缓冲区大小");
                    WasapiNative.Release(stream._client);
                    stream._client = WasapiNative.Activate(stream._device!);
                    long alignedDuration = (long)Math.Round(10000000.0 * alignedFrames / rate);
                    stream._exclusivePeriod = alignedDuration;
                    hr = stream._client.Initialize(1, flags, alignedDuration, alignedDuration, pointer, IntPtr.Zero);
                }
                WasapiNative.Check(hr, capture ? "初始化独占录音流" : "初始化独占输出流");
                if (!capture)
                {
                    stream._renderEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                    WasapiNative.Check(stream._client.SetEventHandle(stream._renderEvent.SafeWaitHandle.DangerousGetHandle()), "绑定独占输出就绪事件");
                }
            }
            else
            {
                // The actual Windows mix format is the shared stream format. Do not submit an
                // arbitrary engine-rate Float32 stream with Windows SRC and call it hardware rate.
                WasapiNative.Check(stream._client.GetMixFormat(out pointer), capture ? "读取录音设备共享格式" : "读取播放设备共享格式");
                stream._format = WasapiFormat.Parse(pointer);
                DeviceFormatNegotiation.ValidateSharedRequest(settings, stream._format, stream._sharedDeviceFormat);
                long duration = settings.BufferFrames == 0 ? 0 : (long)Math.Ceiling(settings.BufferFrames * 10000000.0 / stream.SampleRate);
                const uint noPersist = 0x00080000;
                WasapiNative.Check(stream._client.Initialize(0, noPersist, duration, 0, pointer, IntPtr.Zero),
                    capture ? "初始化共享录音流" : "初始化共享输出流");
            }
            stream.CompleteInitialization();
            var serviceId = capture ? WasapiNative.CaptureClientId : WasapiNative.RenderClientId;
            WasapiNative.Check(stream._client.GetService(ref serviceId, out var service), capture ? "获取录音缓冲区" : "获取播放缓冲区");
            if (capture)
            {
                stream._capture = (IAudioCaptureClient)service;
                stream._pending = new float[checked(stream.BufferFrames * channels)];
            }
            else
            {
                stream._render = (IAudioRenderClient)service;
                if (exclusive) stream._renderPacket = new float[checked(stream.BufferFrames * channels)];
                if (stream.NativeChannels != channels) stream._nativeRenderPacket = new float[checked(stream.BufferFrames * stream.NativeChannels)];
            }
            return stream;
        }
        catch (Exception error)
        {
            string format = stream._format is null ? "尚未协商" : DeviceFormatNegotiation.Describe(stream._format);
            string request = settings.SampleRate == 0 ? (exclusive ? $"跟随引擎 {engineRate} Hz" : "Windows 共享默认") : $"{settings.SampleRate} Hz";
            string details = $"{(capture ? "录音" : "播放")}设备“{stream._deviceName}”（{deviceId}）{(exclusive ? "独占" : "共享")}打开失败；请求 {request} / {settings.SampleFormat} / Buffer {settings.BufferFrames}，协商 {format}：{error.Message}";
            stream.Dispose();
            if (error is COMException com) throw new COMException(details, com.ErrorCode);
            throw new InvalidOperationException(details, error);
        }
        finally { if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer); }
    }

    private IntPtr FindExclusiveFormat(int sampleRate, int channels, DeviceSampleFormat requested)
    {
        foreach (var candidate in DeviceFormatNegotiation.ExclusiveCandidates(requested, channels))
        {
            var pointer = WasapiFormat.Allocate(sampleRate, candidate.Bits, candidate.IsFloat, candidate.Extensible, channels, candidate.ValidBits);
            int result = _client!.IsFormatSupported(1, pointer, IntPtr.Zero);
            if (result == 0) return pointer;
            Marshal.FreeCoTaskMem(pointer);
            if (result < 0 && result != unchecked((int)0x88890008))
                WasapiNative.Check(result, "协商独占设备格式");
        }
        throw new NotSupportedException($"此设备不支持 {sampleRate} Hz / {requested} / {channels} 声道的独占格式；没有自动降低采样率或位深。");
    }

    internal DeviceStreamStatus GetStatus(string stripId)
    {
        CheckOwner();
        var device = _exclusive ? _format : _sharedDeviceFormat;
        return new DeviceStreamStatus
        {
            StripId = stripId, DeviceId = DeviceId, DeviceName = _deviceName, IsCapture = _captureMode, Exclusive = _exclusive,
            RequestedSampleRate = _requestedFormat.SampleRate, RequestedSampleFormat = _requestedFormat.SampleFormat, RequestedBufferFrames = _requestedFormat.BufferFrames,
            SampleRate = SampleRate, SampleFormat = DeviceFormatNegotiation.GetSampleFormat(_format), BitsPerSample = _format.ValidBits, ContainerBits = _format.Bits,
            IsFloat = _format.IsFloat, Channels = NativeChannels, BufferFrames = BufferFrames, LatencyMs = LatencyMs,
            DeviceSampleRate = device?.SampleRate ?? 0, DeviceBitsPerSample = device?.ValidBits ?? 0, DeviceContainerBits = device?.Bits ?? 0, DeviceIsFloat = device?.IsFloat ?? false,
            FormatSource = _exclusive ? "WASAPI 独占实际格式" : device is null ? "WASAPI 共享流；设备格式未报告" : "WASAPI 共享流 / Windows 设备格式（非 DAC 实测）"
        };
    }
    private void CompleteInitialization()
    {
        WasapiNative.Check(_client!.GetBufferSize(out var frames), "读取音频缓冲区大小");
        if (frames is 0 or > 1048576) throw new InvalidOperationException("设备报告的缓冲区大小异常。");
        BufferFrames = (int)frames;
        WasapiNative.Check(_client.GetStreamLatency(out long latency), "读取音频延迟");
        LatencyMs = latency / 10000.0;
        var clockId = WasapiNative.ClockClientId;
        if (_client.GetService(ref clockId, out var clock) >= 0) _clock = (IAudioClock)clock;
    }

    public int WritableFrames
    {
        get
        {
            CheckOwner();
            if (_captureMode) throw new InvalidOperationException("录音流不能写入。");
            CheckProgress();
            if (_exclusive)
            {
                if (!_started) return 0;
                if (!_packetReady && _renderEvent!.WaitOne(0)) _packetReady = true;
                if (!_packetReady) return 0;
                if (_stagedFrames == BufferFrames)
                {
                    // A transient driver BUFFER_ERROR kept this packet intact.
                    // Retry the entire packet only after the next device event.
                    SubmitExclusivePacket();
                    return 0;
                }
                return BufferFrames - _stagedFrames;
            }
            WasapiNative.Check(_client!.GetCurrentPadding(out var padding), "读取播放缓冲区余量");
            return Math.Max(0, BufferFrames - (int)padding);
        }
    }

    public void Start()
    {
        CheckOwner();
        if (_started) return;
        if (!_captureMode)
        {
            _renderEvent?.Reset();
            _stagedFrames = 0; _packetReady = false;
            int available = _exclusive ? BufferFrames : WritableFrames;
            if (available > 0)
            {
                WasapiNative.Check(_render!.GetBuffer((uint)available, out _), "预填充播放缓冲区");
                WasapiNative.Check(_render.ReleaseBuffer((uint)available, 2), "提交静音预缓冲");
            }
        }
        WasapiNative.Check(_client!.Start(), _captureMode ? "开始录音" : "开始播放");
        _started = true;
        _lastSubmission = _lastClockProgress = _lastProgressCheck = Stopwatch.GetTimestamp();
        _clock?.GetPosition(out _lastClockPosition, out _);
    }

    public int Read(Span<float> samples, int maxFrames)
    {
        CheckOwner();
        if (!_captureMode) throw new InvalidOperationException("播放流不能读取。");
        if (maxFrames < 0 || maxFrames > samples.Length / Channels) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        int total = 0;
        while (total < maxFrames)
        {
            if (_pendingFrames > 0)
            {
                int copy = Math.Min(_pendingFrames, maxFrames - total);
                _pending.AsSpan(_pendingOffset * Channels, copy * Channels).CopyTo(samples.Slice(total * Channels, copy * Channels));
                _pendingOffset += copy; _pendingFrames -= copy; total += copy;
                continue;
            }
            WasapiNative.Check(_capture!.GetNextPacketSize(out var nextFrames), "查询录音数据包");
            if (nextFrames == 0) break;
            int hr = _capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
            WasapiNative.Check(hr, "读取录音缓冲区");
            if (frames == 0) break;
            try
            {
                if (frames > _pending.Length / Channels) throw new InvalidOperationException("录音数据包超过设备声明的缓冲区。");
                if ((flags & 1) != 0 && _receivedPacket) Discontinuities++;
                _receivedPacket = true;
                if ((flags & 2) != 0) _pending.AsSpan(0, (int)frames * Channels).Clear();
                else _format.Decode(data, _pending, (int)frames, Channels);
                _pendingOffset = 0; _pendingFrames = (int)frames;
            }
            finally { WasapiNative.Check(_capture.ReleaseBuffer(frames), "释放录音缓冲区"); }
        }
        return total;
    }

    public int Write(ReadOnlySpan<float> samples, int frames)
    {
        CheckOwner();
        if (_captureMode) throw new InvalidOperationException("录音流不能写入。");
        if (frames < 0 || frames > samples.Length / Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        int count = Math.Min(frames, WritableFrames);
        if (count == 0) return 0;
        if (_exclusive)
        {
            samples[..(count * Channels)].CopyTo(_renderPacket.AsSpan(_stagedFrames * Channels));
            _stagedFrames += count;
            if (_stagedFrames == BufferFrames) SubmitExclusivePacket();
            return count;
        }
        WasapiNative.Check(_render!.GetBuffer((uint)count, out var pointer), "获取播放缓冲区");
        try { EncodeOutput(samples, pointer, count); }
        catch
        {
            _render.ReleaseBuffer((uint)count, 2);
            throw;
        }
        WasapiNative.Check(_render.ReleaseBuffer((uint)count, 0), "提交播放缓冲区");
        _lastSubmission = Stopwatch.GetTimestamp();
        _submittedPackets++;
        return count;
    }

    private void SubmitExclusivePacket()
    {
        int hr = _render!.GetBuffer((uint)BufferFrames, out var pointer);
        if (hr == unchecked((int)0x88890018))
        {
            Discontinuities++;
            _packetReady = false;
            return;
        }
        WasapiNative.Check(hr, "获取完整独占播放缓冲区");
        try { EncodeOutput(_renderPacket, pointer, BufferFrames); }
        catch
        {
            _render.ReleaseBuffer((uint)BufferFrames, 2);
            throw;
        }
        WasapiNative.Check(_render.ReleaseBuffer((uint)BufferFrames, 0), "提交完整独占播放缓冲区");
        _stagedFrames = 0;
        _packetReady = false;
        _lastSubmission = Stopwatch.GetTimestamp();
        _submittedPackets++;
    }

    public void CheckProgress()
    {
        CheckOwner();
        if (!_started || _captureMode) return;
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastProgressCheck, now).TotalMilliseconds < 100) return;
        _lastProgressCheck = now;
        double timeoutSeconds = Math.Max(1.0, BufferFrames * 4.0 / SampleRate);
        if (Stopwatch.GetElapsedTime(_lastSubmission, now).TotalSeconds > timeoutSeconds)
            throw new IOException($"播放设备超过 {timeoutSeconds:0.###} 秒没有接受音频数据；请重新启动引擎或更换设备。{GetDiagnostics()}");
        if (_clock is not null)
        {
            WasapiNative.Check(_clock.GetPosition(out var position, out _), "读取设备播放时钟");
            if (position != _lastClockPosition)
            {
                _lastClockPosition = position;
                _lastClockProgress = now;
            }
            else if (Stopwatch.GetElapsedTime(_lastClockProgress, now).TotalSeconds > timeoutSeconds)
                throw new IOException($"播放设备时钟超过 {timeoutSeconds:0.###} 秒没有前进；请重新启动引擎或更换设备。{GetDiagnostics()}");
        }
    }

    private void EncodeOutput(ReadOnlySpan<float> samples, IntPtr destination, int frames)
    {
        if (NativeChannels == Channels) { _format.Encode(samples, destination, frames); return; }
        MapOutputChannels(samples, _nativeRenderPacket, frames, Channels, NativeChannels);
        _format.Encode(_nativeRenderPacket, destination, frames);
    }

    internal static void MapOutputChannels(ReadOnlySpan<float> source, Span<float> destination, int frames, int sourceChannels, int destinationChannels)
    {
        if (frames < 0 || sourceChannels < 1 || destinationChannels < 1 || frames > source.Length / sourceChannels || frames > destination.Length / destinationChannels)
            throw new ArgumentOutOfRangeException(nameof(frames));
        for (int frame = 0; frame < frames; frame++)
        {
            var output = destination.Slice(frame * destinationChannels, destinationChannels); output.Clear();
            var input = source.Slice(frame * sourceChannels, sourceChannels);
            if (destinationChannels == 1 && sourceChannels >= 2) output[0] = (input[0] + input[1]) * .5f;
            else input[..Math.Min(sourceChannels, destinationChannels)].CopyTo(output);
        }
    }

    public void Stop()
    {
        CheckOwner();
        if (!_started) return;
        WasapiNative.Check(_client!.Stop(), "停止音频流");
        _started = false;
        WasapiNative.Check(_client.Reset(), "重置已停止的音频流");
        _stagedFrames = _pendingOffset = _pendingFrames = 0;
        _packetReady = false;
        _renderEvent?.Reset();
    }

    private void CheckOwner()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("WASAPI 流必须由创建它的同一音频线程使用和释放。");
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("WASAPI 流必须由创建它的同一音频线程释放。");
        _disposed = true;
        if (_started) { _client?.Stop(); _started = false; }
        WasapiNative.Release(_capture); _capture = null;
        WasapiNative.Release(_render); _render = null;
        WasapiNative.Release(_clock); _clock = null;
        WasapiNative.Release(_client); _client = null;
        _renderEvent?.Dispose(); _renderEvent = null;
        WasapiNative.Release(_device); _device = null;
        if (_ownsCom) WasapiNative.CoUninitialize();
    }
}
