using System.Runtime.InteropServices;

namespace Auralis.Core;

public sealed record EndpointDeviceFormat(int SampleRate, DeviceSampleFormat SampleFormat, int ValidBits, int ContainerBits, int Channels);

/// <summary>Explicit Windows default-format edits for this product's public Input playback and Bus recording endpoints.</summary>
/// <remarks>PolicyConfig is a Windows compatibility interface, not a published SDK setter. Errors are reported without registry fallbacks.</remarks>
public static class VirtualEndpointFormatService
{
    public static EndpointDeviceFormat Read(string deviceId)
    {
        ValidateDeviceId(deviceId);
        try
        {
            using var backend = new WindowsBackend(deviceId);
            return ReadCore(backend);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            throw NativeException("读取虚拟端点默认格式", error);
        }
    }

    /// <summary>Zero rate preserves the current rate; Auto preserves the current sample representation. No other endpoint is modified.</summary>
    public static EndpointDeviceFormat Set(string deviceId, int sampleRate, DeviceSampleFormat sampleFormat)
    {
        ValidateDeviceId(deviceId);
        ValidateRequest(sampleRate, sampleFormat);
        try
        {
            using var backend = new WindowsBackend(deviceId);
            return SetCore(backend, sampleRate, sampleFormat);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            throw NativeException("设置虚拟端点默认格式", error);
        }
    }

    internal interface IBackend
    {
        EndpointIdentity ReadIdentity();
        EndpointDeviceFormat ReadFormat();
        int SetFormat(EndpointDeviceFormat format);
    }

    internal sealed record EndpointIdentity(string FriendlyName, string InterfaceName, bool IsCapture, bool IsActive);

    internal static EndpointDeviceFormat ReadCore(IBackend backend)
    {
        ValidateIdentity(backend.ReadIdentity());
        return backend.ReadFormat();
    }

    internal static EndpointDeviceFormat SetCore(IBackend backend, int sampleRate, DeviceSampleFormat sampleFormat)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ValidateRequest(sampleRate, sampleFormat);
        var identity = backend.ReadIdentity(); ValidateIdentity(identity);
        var previous = backend.ReadFormat();
        int rate = sampleRate == 0 ? previous.SampleRate : sampleRate;
        var representation = sampleFormat == DeviceSampleFormat.Auto ? previous.SampleFormat : sampleFormat;
        var candidates = GetCandidates(previous, rate, representation);
        if (previous.SampleRate == rate && previous.SampleFormat == representation) return previous;
        var attempts = new List<string>();
        int lastError = unchecked((int)0x88890008);
        foreach (var candidate in candidates)
        {
            // The endpoint identity must still refer to the same public product port when applying.
            ValidateIdentity(backend.ReadIdentity());
            int result = backend.SetFormat(candidate);
            if (result >= 0)
            {
                EndpointDeviceFormat actual;
                try { actual = backend.ReadFormat(); }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Windows 已提交“{identity.FriendlyName}”的格式设置，但重新读取实际格式失败 (0x{unchecked((uint)error.HResult):X8})：{error.Message}", error);
                }
                if (!SameRequestedFormat(candidate, actual))
                    throw new InvalidOperationException($"Windows 返回成功 (HRESULT 0x{unchecked((uint)result):X8})，但未将“{identity.FriendlyName}”切换到请求格式 {Describe(candidate)}；重新读取的实际格式为 {Describe(actual)}。");
                return actual;
            }
            lastError = result;
            attempts.Add($"{Describe(candidate)}：0x{unchecked((uint)result):X8}");
            // A container alternative is justified only for an unsupported-format result.
            // Access, busy, policy and disconnection errors must remain the actual failure.
            if (unchecked((uint)result) is not (0x88890008 or 0x80070057 or 0x80070032)) break;
        }
        string actualDescription;
        try { actualDescription = Describe(backend.ReadFormat()); }
        catch (Exception error) { actualDescription = "无法读取（" + error.Message + "）"; }
        var reason = Marshal.GetExceptionForHR(lastError)?.Message ?? "Windows 音频策略拒绝了此格式。";
        throw new COMException($"设置“{identity.FriendlyName}”的 Windows 端点格式失败 (0x{unchecked((uint)lastError):X8})：{reason} 尝试：{string.Join("；", attempts)}；当前实际格式：{actualDescription}。", lastError);
    }

    internal static IReadOnlyList<EndpointDeviceFormat> GetCandidates(EndpointDeviceFormat current, int rate, DeviceSampleFormat representation)
    {
        if (current.Channels is not (1 or 2 or 4 or 6 or 8)) throw new NotSupportedException("此虚拟端点的声道布局不受支持。");
        return representation switch
        {
            DeviceSampleFormat.Pcm16 => [new(rate, representation, 16, 16, current.Channels)],
            DeviceSampleFormat.Pcm24 => [new(rate, representation, 24, 24, current.Channels), new(rate, representation, 24, 32, current.Channels)],
            DeviceSampleFormat.Pcm32 or DeviceSampleFormat.Float32 => [new(rate, representation, 32, 32, current.Channels)],
            _ => throw new ArgumentOutOfRangeException(nameof(representation), "请选择明确的设备位深。")
        };
    }

    internal static void ValidateIdentity(EndpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!identity.IsActive) throw new InvalidOperationException("虚拟端点未连接，无法修改默认格式。");
        // InterfaceFriendlyName originates at the product's KS interface, unlike the user's editable endpoint label.
        // This scopes edits to the installed product; it is not an anti-spoofing security boundary against an administrator.
        if (!VirtualDeviceNaming.TryParse(identity.InterfaceName, out var role, out int index))
            throw new InvalidOperationException("只能修改 Auralis 公开虚拟输入或虚拟总线的默认格式。");
        if ((role == VirtualDeviceRole.Input && identity.IsCapture) || (role == VirtualDeviceRole.Bus && !identity.IsCapture))
            throw new InvalidOperationException("请选择公开的虚拟输入播放端或虚拟总线录音端；内部传输端不支持此操作。");
        if (VirtualDeviceNaming.TryParse(identity.FriendlyName, out var labelledRole, out int labelledIndex) && (labelledRole != role || labelledIndex != index))
            throw new InvalidOperationException("虚拟端点的显示名称与原始接口标识不一致，请重新选择设备。");
    }

    private static void ValidateDeviceId(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 2048 || deviceId.Any(char.IsControl))
            throw new ArgumentException("音频端点 ID 无效。", nameof(deviceId));
    }

    private static void ValidateRequest(int rate, DeviceSampleFormat representation)
    {
        if (rate != 0 && !MixerConfiguration.SupportedSampleRates.Contains(rate)) throw new ArgumentOutOfRangeException(nameof(rate), "请选择支持的 32–384 kHz 采样率。");
        if (!Enum.IsDefined(representation)) throw new ArgumentOutOfRangeException(nameof(representation));
    }

    private static bool SameRequestedFormat(EndpointDeviceFormat requested, EndpointDeviceFormat actual) =>
        requested.SampleRate == actual.SampleRate && requested.SampleFormat == actual.SampleFormat &&
        requested.ValidBits == actual.ValidBits && requested.Channels == actual.Channels;

    internal static COMException NativeException(string operation, Exception error) =>
        new($"{operation}失败 (0x{unchecked((uint)error.HResult):X8})：{error.Message}", error.HResult);

    internal static string Describe(EndpointDeviceFormat format) =>
        $"{format.SampleRate / 1000.0:0.###} kHz / {format.ValidBits}-bit {(format.SampleFormat == DeviceSampleFormat.Float32 ? "Float" : "PCM")}{(format.ContainerBits == format.ValidBits ? "" : $" ({format.ContainerBits}-bit container)")} / {format.Channels} CH";

    private sealed class WindowsBackend : IBackend, IDisposable
    {
        private static readonly PropertyKey InterfaceFriendlyName = new(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
        private readonly bool _ownsCom;
        private readonly string _deviceId;
        private IMMDeviceEnumerator? _enumerator;
        private IMMDevice? _device;
        private object? _policyObject;
        private IPolicyConfigFormat? _policy;
        private bool _disposed;

        public WindowsBackend(string deviceId)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("设备默认格式设置需要 Windows。");
            _deviceId = deviceId; _ownsCom = WasapiNative.InitializeCom();
            try
            {
                _enumerator = WasapiNative.CreateEnumerator();
                WasapiNative.Check(_enumerator.GetDevice(deviceId, out _device), "读取虚拟音频端点");
            }
            catch { Dispose(); throw; }
        }

        private IPolicyConfigFormat Policy
        {
            get
            {
                if (_policy is not null) return _policy;
                var type = Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"), throwOnError: true)!;
                _policyObject = Activator.CreateInstance(type) ?? throw new COMException("Windows 端点格式策略接口不可用。");
                return _policy = (IPolicyConfigFormat)_policyObject;
            }
        }

        public EndpointIdentity ReadIdentity()
        {
            WasapiNative.Check(_device!.GetState(out uint state), "读取虚拟端点状态");
            WasapiNative.Check(((IMMEndpointFormat)_device).GetDataFlow(out int flow), "读取虚拟端点方向");
            if (flow is not (0 or 1)) throw new InvalidOperationException("无法确定虚拟端点方向。");
            WasapiNative.Check(_device.OpenPropertyStore(0, out var properties), "读取原始虚拟端点标识");
            string interfaceName;
            try
            {
                var key = InterfaceFriendlyName; WasapiNative.Check(properties.GetValue(ref key, out var value), "读取原始接口名称");
                try { interfaceName = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
                finally { WasapiNative.PropVariantClear(ref value); }
            }
            finally { WasapiNative.Release(properties); }
            return new(WasapiNative.GetName(_device), interfaceName, flow == 1, (state & WasapiNative.DeviceStateActive) != 0);
        }

        public EndpointDeviceFormat ReadFormat()
        {
            IntPtr pointer = IntPtr.Zero;
            try
            {
                WasapiNative.Check(Policy.GetDeviceFormat(_deviceId, 0, out pointer), "读取 Windows 当前默认端点格式");
                if (pointer == IntPtr.Zero) throw new InvalidOperationException("Windows 没有返回端点格式。");
                var format = WasapiFormat.Parse(pointer);
                var representation = format.IsFloat ? DeviceSampleFormat.Float32 : format.ValidBits switch
                {
                    16 => DeviceSampleFormat.Pcm16, 24 => DeviceSampleFormat.Pcm24, 32 => DeviceSampleFormat.Pcm32,
                    _ => throw new NotSupportedException($"虚拟端点报告不支持的 {format.ValidBits}-bit PCM。")
                };
                return new(format.SampleRate, representation, format.ValidBits, format.Bits, format.Channels);
            }
            finally { if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer); }
        }

        public int SetFormat(EndpointDeviceFormat format)
        {
            IntPtr endpoint = IntPtr.Zero, mix = IntPtr.Zero;
            try
            {
                endpoint = WasapiFormat.Allocate(format.SampleRate, format.ContainerBits, format.SampleFormat == DeviceSampleFormat.Float32, true, format.Channels, format.ValidBits);
                // The Windows software mixer retains Float32 precision while the endpoint uses the selected PCM/float representation.
                mix = WasapiFormat.Allocate(format.SampleRate, 32, true, true, format.Channels);
                return Policy.SetDeviceFormat(_deviceId, endpoint, mix);
            }
            finally
            {
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                if (endpoint != IntPtr.Zero) Marshal.FreeCoTaskMem(endpoint);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _policy = null; WasapiNative.Release(_policyObject); _policyObject = null;
            WasapiNative.Release(_device); _device = null;
            WasapiNative.Release(_enumerator); _enumerator = null;
            if (_ownsCom) WasapiNative.CoUninitialize();
        }
    }

    [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMEndpointFormat { [PreserveSig] int GetDataFlow(out int flow); }

    // Keep every method before SetDeviceFormat in its native slot. No managed placeholder methods may be omitted.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigFormat
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultPeriod, out long period, out long minimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
