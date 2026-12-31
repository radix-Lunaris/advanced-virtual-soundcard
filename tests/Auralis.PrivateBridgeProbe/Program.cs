using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Auralis.Core;
using Microsoft.Win32.SafeHandles;

// Integration diagnostic: only queries this product private KS interfaces.
// It never creates audio pins, starts streams, writes properties or changes defaults.
unsafe
{
    Guid category = new("6994AD04-93EF-11D0-A3CC-00A0C9223196");
    nint devices = Native.SetupDiGetClassDevs(ref category, null, 0, 0x12);
    if (devices == -1) throw new Win32Exception(Marshal.GetLastWin32Error());
    var results = new List<object>();
    int interfaces = 0, bridgeQueriesSucceeded = 0;
    byte* output = stackalloc byte[128];
    try
    {
        for (uint index = 0; ; index++)
        {
            var face = new Native.Interface { Size = (uint)Marshal.SizeOf<Native.Interface>() };
            if (!Native.SetupDiEnumDeviceInterfaces(devices, 0, ref category, index, ref face))
            { if (Marshal.GetLastWin32Error() == 259) break; throw new Win32Exception(Marshal.GetLastWin32Error()); }
            var dev = new Native.Device { Size = (uint)Marshal.SizeOf<Native.Device>() };
            Native.SetupDiGetDeviceInterfaceDetail(devices, ref face, 0, 0, out uint required, ref dev);
            if (required < 6 || required > 65536) continue;
            nint detail = Marshal.AllocHGlobal((int)required);
            try
            {
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                if (!Native.SetupDiGetDeviceInterfaceDetail(devices, ref face, detail, required, out _, ref dev)) continue;
                byte[] hardware = new byte[2048];
                if (!Native.SetupDiGetDeviceRegistryProperty(devices, ref dev, 1, out uint type, hardware, 2048, out uint count) || type != 7 || count > 2048) continue;
                string[] ids = Encoding.Unicode.GetString(hardware, 0, (int)count).Split((char)0, StringSplitOptions.RemoveEmptyEntries);
                if (!ids.Any(value => value.StartsWith("ROOT" + (char)92 + "AuralisCable_", StringComparison.OrdinalIgnoreCase))) continue;
                string path = Marshal.PtrToStringUni(detail + 4)!;
                using var handle = Native.CreateFile(path, 0xC0000000, 3, 0, 3, 0, 0);
                if (handle.IsInvalid) { results.Add(new { hardware = ids, path, openError = Marshal.GetLastWin32Error() }); continue; }
                interfaces++;
                foreach (var request in new[]
                {
                    ("component-get", new Guid("1464EDA5-6A8F-11D1-9AA7-00A0C9223196"), 0u, 1u, 72),
                    ("bridge-support4", VirtualCableProtocol.PropertySet, 1u, 0x200u, 4),
                    ("bridge-support40", VirtualCableProtocol.PropertySet, 1u, 0x200u, 40),
                    ("bridge-query0", VirtualCableProtocol.PropertySet, 1u, 1u, 0),
                    ("bridge-query4", VirtualCableProtocol.PropertySet, 1u, 1u, 4),
                    ("bridge-query40", VirtualCableProtocol.PropertySet, 1u, 1u, 40),
                    ("bridge-query88", VirtualCableProtocol.PropertySet, 1u, 1u, 88),
                    ("bridge-query128", VirtualCableProtocol.PropertySet, 1u, 1u, 128)
                })
                {
                    BridgeProperty property = new() { Set = request.Item2, Id = request.Item3, Flags = request.Item4 };
                    new Span<byte>(output, 128).Fill(0xcc);
                    uint returned = 0;
                    bool success = VirtualCableNative.DeviceIoControl(handle, VirtualCableProtocol.IoctlKsProperty, &property, 24, request.Item5 == 0 ? null : output, (uint)request.Item5, out returned, 0);
                    int error = success ? 0 : Marshal.GetLastWin32Error();
                    object? info = null;
                    if (success && request.Item4 == 1 && request.Item3 == 1 && request.Item5 >= 88 && returned >= 88 && request.Item2 == VirtualCableProtocol.PropertySet)
                    {
                        var value = *(BridgeInfo*)output;
                        bridgeQueriesSucceeded++;
                        info = new { value.Size, value.Version, value.Role, value.Index, value.Flags, value.Generation, value.MaxTransferBytes, value.EndPosition, value.OldestPosition };
                    }
                    results.Add(new { hardware = ids, path, devInstance = dev.Instance, request = request.Item1, outputBytes = request.Item5, success, error, errorText = error == 0 ? null : new Win32Exception(error).Message, returned, firstBytes = Convert.ToHexString(new ReadOnlySpan<byte>(output, Math.Min(request.Item5, 16))), info });
                }
            }
            finally { Marshal.FreeHGlobal(detail); }
        }
    }
    finally { Native.SetupDiDestroyDeviceInfoList(devices); }
    var productionResults = new List<object>();
    foreach (var role in new[] { VirtualDeviceRole.Input, VirtualDeviceRole.Bus })
    {
        try { using var handle = VirtualCableNative.Open(role, 1, out var info); productionResults.Add(new { role = role.ToString(), success = true, info.Size, info.Version, info.Role, info.Index, info.Generation }); }
        catch (Exception error) { productionResults.Add(new { role = role.ToString(), success = false, error = error.ToString() }); }
    }
    string reportPath = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/private-bridge-live-probe.json");
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    var report = new { timestamp = DateTimeOffset.Now, mode = "read-only-private-KS-cross-boundary-query", interfaces, bridgeQueriesSucceeded, audioPinsCreated = 0, audioStreamsStarted = 0, policyWrites = 0, systemDefaultsChanged = false, results, productionResults };
    string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(reportPath, json); Console.WriteLine(json);
    return bridgeQueriesSucceeded > 0 ? 0 : 1;
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct Interface { internal uint Size; internal Guid Category; internal uint Flags; internal nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct Device { internal uint Size; internal Guid Class; internal uint Instance; internal nint Reserved; }
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern nint SetupDiGetClassDevs(ref Guid category, string? enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetupDiEnumDeviceInterfaces(nint devices, nint device, ref Guid category, uint index, ref Interface face);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetupDiGetDeviceInterfaceDetail(nint devices, ref Interface face, nint detail, uint size, out uint required, ref Device device);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetupDiGetDeviceRegistryProperty(nint devices, ref Device device, uint property, out uint type, [Out] byte[] data, uint size, out uint required);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetupDiDestroyDeviceInfoList(nint devices);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
}
