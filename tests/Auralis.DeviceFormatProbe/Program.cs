using System.Runtime.InteropServices;
using System.Text.Json;
using Auralis.Core;

// Read-only diagnostic. Optional capture probe is limited to this product's named virtual endpoints.
bool probeCapture = args.Contains("--probe-virtual-capture");
bool owns = WasapiNative.InitializeCom();
IMMDeviceEnumerator? enumerator = null;
var results = new List<object>();
try
{
    enumerator = WasapiNative.CreateEnumerator();
    foreach (var info in WasapiDevices.Enumerate().Where(device => device.IsVirtual))
    {
        IMMDevice? device = null; IAudioClient? client = null; nint pointer = 0;
        try
        {
            WasapiNative.Check(enumerator.GetDevice(info.Id, out device), "GetDevice");
            var physical = WasapiNative.TryGetDeviceFormat(device);
            client = WasapiNative.Activate(device);
            WasapiNative.Check(client.GetMixFormat(out pointer), "GetMixFormat");
            var mix = WasapiFormat.Parse(pointer);
            string? openError = null; DeviceStreamStatus? opened = null;
            if (probeCapture && info.IsCapture && VirtualDeviceNaming.TryParse(info.Name, out _, out _))
            {
                try { using var stream = WasapiStream.OpenCapture(info.Id, false, 48000, 256, 2, new()); opened = stream.GetStatus("probe"); }
                catch (Exception error) { openError = $"0x{unchecked((uint)error.HResult):X8} {error.Message}"; }
            }
            results.Add(new { info.Id, info.Name, info.IsCapture, info.IsDefault, mix = DeviceFormatNegotiation.Describe(mix), device = physical is null ? null : DeviceFormatNegotiation.Describe(physical), captureOpened = opened, openError });
        }
        catch (Exception error) { results.Add(new { info.Id, info.Name, error = error.ToString() }); }
        finally { if (pointer != 0) Marshal.FreeCoTaskMem(pointer); WasapiNative.Release(client); WasapiNative.Release(device); }
    }
}
finally { WasapiNative.Release(enumerator); if (owns) WasapiNative.CoUninitialize(); }
var output = Path.GetFullPath(Path.Combine("artifacts", "virtual-device-format-probe.json"));
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var report = new { mode = "read-only-virtual-endpoint-format-diagnostic", physicalStreamsOpened = 0, virtualCaptureProbed = probeCapture, virtualCaptureStarted = false, systemSettingsChanged = false, devices = results };
File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
