using System.Runtime.InteropServices;

namespace Auralis.Core;

internal static class WasapiNative
{
    internal const uint ClsctxAll = 23;
    internal const uint DeviceStateActive = 1;
    internal static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    internal static readonly Guid CaptureClientId = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    internal static readonly Guid RenderClientId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    internal static readonly Guid ClockClientId = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    internal static PropertyKey FriendlyNameKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    internal static PropertyKey DeviceFormatKey = new(new Guid("F19F064D-082C-4E27-BC73-6882A1BB8E4C"), 0);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")]
    internal static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    internal static extern int PropVariantClear(ref PropVariant variant);

    internal static bool InitializeCom()
    {
        int hr = CoInitializeEx(IntPtr.Zero, 0);
        // A WPF dispatcher already owns an STA. Enumeration is valid there,
        // while streams are deliberately created and used on their worker.
        if (hr == unchecked((int)0x80010106)) return false;
        Check(hr, "初始化 COM");
        return true;
    }

    internal static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    internal static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    internal static void Check(int hr, string operation)
    {
        if (hr >= 0) return;
        string reason = unchecked((uint)hr) switch
        {
            0x88890004 => "音频设备已断开或配置已改变，请重新选择设备并启动。",
            0x88890008 => "设备不支持请求的音频格式。",
            0x8889000A => "设备被其他程序占用；请关闭占用程序后重试。",
            0x8889000E => "设备禁止独占模式；请在 Windows 设备属性中允许独占，或明确选择共享模式。",
            0x8889000F => "Windows 无法创建此音频端点；驱动或当前设备格式拒绝了音频流，请查看本错误中的实际格式和设备信息。",
            0x88890010 => "Windows 音频服务没有运行。",
            0x88890019 => "设备要求不同的缓冲区对齐。",
            0x80070005 => "访问被拒绝；请检查麦克风隐私权限和设备访问权限。",
            _ => Marshal.GetExceptionForHR(hr)?.Message ?? "音频接口调用失败。"
        };
        throw new COMException($"{operation}失败 (0x{unchecked((uint)hr):X8})：{reason}", hr);
    }

    internal static IAudioClient Activate(IMMDevice device)
    {
        var id = AudioClientId;
        Check(device.Activate(ref id, ClsctxAll, IntPtr.Zero, out object client), "打开音频客户端");
        return (IAudioClient)client;
    }

    internal static string GetName(IMMDevice device)
    {
        Check(device.OpenPropertyStore(0, out var properties), "读取设备属性");
        try
        {
            var key = FriendlyNameKey;
            Check(properties.GetValue(ref key, out var value), "读取设备名称");
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "未命名音频设备" : "未命名音频设备"; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(properties); }
    }

    /// <summary>Read-only Windows shared-endpoint format; it is not an independent DAC measurement.</summary>
    internal static WasapiFormat? TryGetDeviceFormat(IMMDevice device)
    {
        IPropertyStore? properties = null;
        try
        {
            if (device.OpenPropertyStore(0, out properties) < 0) return null;
            var key = DeviceFormatKey;
            if (properties.GetValue(ref key, out var value) < 0) return null;
            try
            {
                if (value.Type != 65 || value.BlobSize < 18 || value.BlobData == IntPtr.Zero) return null;
                if ((ushort)Marshal.ReadInt16(value.BlobData) == 0xFFFE && value.BlobSize < 40) return null;
                return WasapiFormat.Parse(value.BlobData);
            }
            catch (NotSupportedException) { return null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(properties); }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey(Guid formatId, uint propertyId)
{
    public Guid FormatId = formatId;
    public uint PropertyId = propertyId;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public IntPtr Pointer;
    [FieldOffset(8)] public uint BlobSize;
    [FieldOffset(16)] public IntPtr BlobData;
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumerator { }

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDevice device);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid interfaceId, uint clsctx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetState(out uint state);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
    [PreserveSig] int Commit();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
internal interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7")]
internal interface IAudioClock
{
    [PreserveSig] int GetFrequency(out ulong frequency);
    [PreserveSig] int GetPosition(out ulong position, out ulong qpcPosition);
    [PreserveSig] int GetCharacteristics(out uint characteristics);
}
