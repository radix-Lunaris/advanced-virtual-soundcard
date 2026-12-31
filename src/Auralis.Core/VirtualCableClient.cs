using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Auralis.Core;

/// <summary>Private KS PCM bridge. It never opens an opposite Windows audio stream or holds a format lease.</summary>
internal sealed unsafe class VirtualCableClient : ICaptureEndpointStream, IRenderEndpointStream
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly SafeFileHandle _handle;
    private readonly VirtualDeviceRole _role;
    private readonly int _index, _mixRate, _block;
    private readonly DeviceFormatSettings _requested;
    private readonly string _deviceId, _name;
    private nint _value;
    private readonly float[] _nativeSamples = new float[65536 / 2];
    private BridgeInfo _info;
    private WasapiFormat _format;
    private ulong _cursor;
    private bool _formatChanged, _disposed;
    private long _lastQuery, _writeClockStarted, _writtenFrames;
    public int SampleRate => _format.SampleRate;
    public int Channels { get; }
    // This is a bounded native-frame KS transfer/queue buffer. It is not
    // the Windows shared-engine period or the adapter ring total capacity.
    public int BufferFrames => VirtualCableProtocol.TransferFrameLimit(_requested.BufferFrames, _block, _info.MaxTransferBytes, _format.BlockAlign);
    public double LatencyMs => 0;
    public long Discontinuities { get; private set; }
    public bool IsActive => (_info.Flags & 1) != 0;
    public int WritableFrames
    {
        get
        {
            CheckOwner();
            long due = (long)(Stopwatch.GetElapsedTime(_writeClockStarted).TotalSeconds * SampleRate) + BufferFrames * 2L;
            // The public capture client owns the native clock. Pace bridge production instead
            // of pretending an unbounded KS property buffer is free hardware space.
            if (due - _writtenFrames > Math.Max(SampleRate / 10, BufferFrames * 4)) _writtenFrames = due - BufferFrames * 2L;
            return (int)Math.Clamp(due - _writtenFrames, 0, BufferFrames);
        }
    }

    private VirtualCableClient(SafeFileHandle handle, VirtualDeviceRole role, int index, int mixRate, int block, int channels, DeviceFormatSettings settings, string? deviceId, string? name, BridgeInfo info)
    {
        _handle = handle; _role = role; _index = index; _mixRate = mixRate; _block = block; Channels = channels;
        _requested = new() { SampleRate = settings.SampleRate, SampleFormat = settings.SampleFormat, BufferFrames = settings.BufferFrames };
        _deviceId = deviceId ?? $"ks-bridge:{role}:{index}"; _name = name ?? VirtualDeviceNaming.GetName(role, index);
        _info = info; _cursor = info.EndPosition;
        _format = IsActive ? VirtualCableProtocol.ToFormat(info.Format) : FallbackFormat();
        _writeClockStarted = Stopwatch.GetTimestamp();
        _value = Marshal.AllocHGlobal(112 + (int)VirtualCableProtocol.MaximumPcmBytes);
    }

    internal static VirtualCableClient Open(VirtualDeviceRole role, int index, int mixRate, int block, int channels, DeviceFormatSettings settings, string? deviceId = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(settings); settings.Validate();
        if (role is not (VirtualDeviceRole.Input or VirtualDeviceRole.Bus) || index is < 1 or > 10 || channels is not (2 or 4 or 6 or 8) ||
            !MixerConfiguration.SupportedSampleRates.Contains(mixRate) || block <= 0) throw new ArgumentOutOfRangeException(nameof(index));
        var handle = VirtualCableNative.Open(role, index, out var info);
        try { return new(handle, role, index, mixRate, block, channels, settings, deviceId, name, info); }
        catch { handle.Dispose(); throw; }
    }

    private WasapiFormat FallbackFormat() => new() { SampleRate = _mixRate, Channels = Channels, Bits = 32, ValidBits = 32, IsFloat = true, BlockAlign = Channels * 4 };

    public bool RefreshFormat()
    {
        CheckOwner();
        long now = Stopwatch.GetTimestamp();
        if (_lastQuery != 0 && !_formatChanged && Stopwatch.GetElapsedTime(_lastQuery, now).TotalMilliseconds < 15) return false;
        var property = Property(VirtualCableProtocol.Query, false); BridgeInfo info = default;
        if (!VirtualCableNative.DeviceIoControl(_handle, VirtualCableProtocol.IoctlKsProperty, &property, 24, &info, 88, out uint returned, 0)) ThrowNative("查询虚拟音频桥");
        if (returned < 88) throw new InvalidDataException("虚拟音频桥信息响应被截断。");
        _lastQuery = now;
        AdoptInfo(info);
        bool changed = _formatChanged; _formatChanged = false; return changed;
    }

    private void AdoptInfo(in BridgeInfo info)
    {
        VirtualCableProtocol.ValidateInfo(info, _role, _index);
        VirtualCableProtocol.ValidateTransition(_info, info);
        if (info.Generation != _info.Generation)
        {
            _info = info; _cursor = info.EndPosition;
            _format = IsActive ? VirtualCableProtocol.ToFormat(info.Format) : FallbackFormat();
            _writeClockStarted = Stopwatch.GetTimestamp(); _writtenFrames = 0;
            _formatChanged = true; Discontinuities++;
        }
        else _info = info;
    }

    public void Start() { CheckOwner(); _writeClockStarted = Stopwatch.GetTimestamp(); _writtenFrames = 0; }
    public void CheckProgress() => CheckOwner();

    public int Read(Span<float> samples, int maxFrames)
    {
        CheckOwner();
        if (_role != VirtualDeviceRole.Input) throw new InvalidOperationException("只有虚拟输入桥可读取。");
        if (maxFrames < 0 || maxFrames > samples.Length / Channels) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        if (maxFrames == 0 || !IsActive || _formatChanged) return 0;
        int requestedFrames = Math.Min(maxFrames, BufferFrames);
        byte* input = stackalloc byte[56];
        *(BridgeProperty*)input = Property(VirtualCableProtocol.Read, false);
        *(BridgeReadRequest*)(input + 24) = new() { Size = 32, Version = 1, Generation = _info.Generation, Cursor = _cursor, FrameLimit = (uint)requestedFrames };
        if (!VirtualCableNative.DeviceIoControl(_handle, VirtualCableProtocol.IoctlKsProperty, input, 56, (void*)_value, (uint)(112 + requestedFrames * _format.BlockAlign), out uint returned, 0)) ThrowNative("读取虚拟输入");
        if (returned < 112) throw new InvalidDataException("虚拟输入数据头被截断。");
        var result = *(BridgeReadResult*)_value;
        if (result.Size != 112 || result.Version != 1 || result.Status > 4 || result.DataBytes > returned - 112 || result.DataBytes > requestedFrames * _format.BlockAlign)
            throw new InvalidDataException("虚拟输入数据边界无效。");
        ulong oldGeneration = _info.Generation; AdoptInfo(result.Info);
        if (result.Status is 1 or 2 || oldGeneration != _info.Generation) return 0;
        if (result.Status != 0 || result.DataBytes % _format.BlockAlign != 0) throw new InvalidDataException("虚拟输入桥拒绝读取请求。");
        VirtualCableProtocol.ValidateReadCursor(_cursor, result, _format.BlockAlign);
        if (result.Cursor > _cursor + result.DataBytes) Discontinuities++;
        _cursor = result.Cursor; int frames = (int)(result.DataBytes / _format.BlockAlign);
        _format.Decode(_value + 112, samples, frames, Channels);
        return frames;
    }

    public int Write(ReadOnlySpan<float> samples, int frames)
    {
        CheckOwner();
        if (_role != VirtualDeviceRole.Bus) throw new InvalidOperationException("只有虚拟总线桥可写入。");
        if (frames < 0 || frames > samples.Length / Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        if (frames == 0) return 0;
        if (!IsActive) { _writtenFrames += frames; return frames; } // No recording app: discard instead of accumulating obsolete audio.
        if (_formatChanged) return 0;
        int count = Math.Min(frames, BufferFrames);
        int dataBytes = count * _format.BlockAlign;
        *(BridgeWriteRequest*)_value = new() { Size = 24, Version = 1, Generation = _info.Generation, DataBytes = (uint)dataBytes };
        if (_format.Channels == Channels) _format.Encode(samples, _value + 24, count);
        else
        {
            WasapiStream.MapOutputChannels(samples, _nativeSamples, count, Channels, _format.Channels);
            _format.Encode(_nativeSamples, _value + 24, count);
        }
        var property = Property(VirtualCableProtocol.Write, true);
        if (VirtualCableNative.DeviceIoControl(_handle, VirtualCableProtocol.IoctlKsProperty, &property, 24, (void*)_value, (uint)(24 + dataBytes), out _, 0)) { _writtenFrames += count; return count; }
        int error = Marshal.GetLastWin32Error();
        if (error is 21 or 1237) { RefreshFormat(); _formatChanged = true; return 0; }
        throw new Win32Exception(error, $"写入“{_name}”私有音频桥失败 ({error})：{new Win32Exception(error).Message}");
    }

    public DeviceStreamStatus GetStatus(string stripId)
    {
        CheckOwner();
        return new() { StripId = stripId, DeviceId = _deviceId, DeviceName = _name, IsCapture = _role == VirtualDeviceRole.Input, Exclusive = false,
            IsVirtualBridge = true, IsActive = IsActive, RequestedSampleRate = _requested.SampleRate, RequestedSampleFormat = _requested.SampleFormat, RequestedBufferFrames = _requested.BufferFrames,
            SampleRate = SampleRate, SampleFormat = DeviceFormatNegotiation.GetSampleFormat(_format), BitsPerSample = _format.ValidBits, ContainerBits = _format.Bits, IsFloat = _format.IsFloat,
            Channels = _format.Channels, BufferFrames = BufferFrames, DeviceSampleRate = IsActive ? SampleRate : 0, DeviceBitsPerSample = IsActive ? _format.ValidBits : 0, DeviceContainerBits = IsActive ? _format.Bits : 0, DeviceIsFloat = IsActive && _format.IsFloat,
            FormatSource = IsActive ? "私有音频桥 / 外部应用实际格式" : "私有音频桥等待外部应用；格式由 Windows 端点决定" };
    }

    public string GetDiagnostics() => $"KS bridge {_role}{_index} active={IsActive} generation={_info.Generation} {DeviceFormatNegotiation.Describe(_format)} cursor={_cursor}/{_info.EndPosition}";
    private static BridgeProperty Property(uint id, bool set) => new() { Set = VirtualCableProtocol.PropertySet, Id = id, Flags = set ? 2u : 1u };
    private void ThrowNative(string operation) { int error = Marshal.GetLastWin32Error(); throw new Win32Exception(error, $"{operation}“{_name}”失败 ({error})：{new Win32Exception(error).Message}"); }
    private void CheckOwner() { ObjectDisposedException.ThrowIf(_disposed, this); if (_ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("虚拟音频桥必须由创建它的同一线程操作。"); }
    public void Dispose()
    {
        if (_disposed) return; CheckOwner(); _disposed = true; _handle.Dispose();
        if (_value != 0) { Marshal.FreeHGlobal(_value); _value = 0; }
    }
}
