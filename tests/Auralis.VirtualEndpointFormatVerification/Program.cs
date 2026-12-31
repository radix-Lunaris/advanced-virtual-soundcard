using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Auralis.Core;

var checks = new List<string>();
void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks.Add(message); Console.WriteLine("PASS " + message); }
TException Reject<TException>(Action operation, string message) where TException : Exception
{
    try { operation(); } catch (TException error) { checks.Add(message); Console.WriteLine("PASS " + message); return error; }
    throw new Exception("Expected rejection: " + message);
}

var fixture = new FakeBackend();
var read = VirtualEndpointFormatService.ReadCore(fixture);
Check(read == fixture.Format && fixture.Sets.Count == 0, "Read returns actual policy data without mutations");
foreach (var role in Enum.GetValues<VirtualDeviceRole>()) foreach (int index in Enumerable.Range(1, 10))
{
    var original = role == VirtualDeviceRole.Input ? $"Auralis Input {index:00}" : $"Auralis Bus {index:00}";
    fixture = new() { Identity = new("用户自定义名称", original, role == VirtualDeviceRole.Bus, true) };
    var changed = VirtualEndpointFormatService.SetCore(fixture, 384000, DeviceSampleFormat.Pcm32);
    Check(changed.SampleRate == 384000 && changed.SampleFormat == DeviceSampleFormat.Pcm32 && fixture.Sets.Count == 1, $"Public {role}{index} keeps custom labels and accepts explicit 384 kHz PCM32");
}
foreach (var representation in new[] { DeviceSampleFormat.Pcm16, DeviceSampleFormat.Pcm24, DeviceSampleFormat.Pcm32, DeviceSampleFormat.Float32 })
{
    fixture = new(); var actual = VirtualEndpointFormatService.SetCore(fixture, 0, representation);
    Check(actual.SampleRate == 48000 && actual.SampleFormat == representation, $"Bit-only {representation} keeps the real sample rate");
}
fixture = new();
Check(VirtualEndpointFormatService.SetCore(fixture, 192000, DeviceSampleFormat.Auto) == new EndpointDeviceFormat(192000, DeviceSampleFormat.Pcm16, 16, 16, 2), "Rate-only change keeps the real sample representation");
fixture = new();
Check(VirtualEndpointFormatService.SetCore(fixture, 0, DeviceSampleFormat.Auto) == fixture.Format && fixture.Sets.Count == 0, "Unchanged format performs no policy write");
fixture = new() { RefusePacked24 = true };
var packedFallback = VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm24);
Check(packedFallback.ContainerBits == 32 && packedFallback.ValidBits == 24 && fixture.Sets.Select(format => format.ContainerBits).SequenceEqual([24, 32]), "PCM24 tries packed format then 24 valid bits in a 32-bit container");
fixture = new() { Format = new(48000, DeviceSampleFormat.Float32, 32, 32, 8) };
Check(VirtualEndpointFormatService.SetCore(fixture, 352800, DeviceSampleFormat.Pcm24).Channels == 8, "Rate and bit edits preserve the existing eight-channel layout");
fixture = new() { NormalizedContainer = true };
var normalized = VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm24);
Check(normalized.ContainerBits == 32 && normalized.ValidBits == 24, "Successful result is reread data including Windows-normalized container size");
fixture = new() { ReportSuccessWithoutApplying = true };
var mismatch = Reject<InvalidOperationException>(() => VirtualEndpointFormatService.SetCore(fixture, 384000, DeviceSampleFormat.Pcm24), "A successful HRESULT cannot disguise an unchanged actual format");
Check(mismatch.Message.Contains("48 kHz") && mismatch.Message.Contains("384 kHz"), "Mismatch failure identifies both actual and requested formats");
Check(mismatch.Message.Contains("HRESULT 0x00000000"), "An unchanged format reports the returned success HRESULT accurately");
fixture = new() { Failure = unchecked((int)0x80070005) };
var denied = Reject<COMException>(() => VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm24), "Access refusal is reported without trying alternate format or endpoint");
Check(denied.HResult == unchecked((int)0x80070005) && denied.Message.Contains("0x80070005") && denied.Message.Contains("48 kHz") && fixture.Sets.Count == 1, "Policy failure keeps original HRESULT and rereads the actual format");
fixture = new() { Failure = unchecked((int)0x88890008) };
var unsupported = Reject<COMException>(() => VirtualEndpointFormatService.SetCore(fixture, 384000, DeviceSampleFormat.Pcm24), "Unsupported PCM24 reports refusal after both container attempts");
Check(unsupported.HResult == unchecked((int)0x88890008) && fixture.Sets.Count == 2 && unsupported.Message.Contains("32-bit container"), "Format refusal preserves driver code and candidate details");
fixture = new() { FailReadAfterSet = true };
var rereadFailure = Reject<InvalidOperationException>(() => VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm16), "A failed reread after success is reported without claiming the requested format is actual");
Check(rereadFailure.Message.Contains("0x88890004"), "A failed reread retains the native HRESULT in the UI message");
var activationFailure = VirtualEndpointFormatService.NativeException("读取虚拟端点默认格式", new InvalidCastException("Interface unavailable"));
Check(activationFailure.HResult == unchecked((int)0x80004002) && activationFailure.Message.Contains("0x80004002"), "Policy activation or QueryInterface errors retain the original HRESULT in the UI message");
foreach (var identity in new VirtualEndpointFormatService.EndpointIdentity[]
{
    new("虚拟输入 1", "Realtek Audio", false, true),
    new("扬声器", "Realtek Audio", false, true),
    new("录音 (虚拟输入 1)", "虚拟输入 1", true, true),
    new("播放 (虚拟总线 1)", "虚拟总线 1", false, true),
    new("播放 (虚拟输入 2)", "虚拟输入 1", false, true),
    new("播放 (虚拟输入 1)", "虚拟输入 1", false, false),
    new("播放 (虚拟输入 1)", "", false, true)
})
{
    fixture = new() { Identity = identity };
    Reject<InvalidOperationException>(() => VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm24), "Physical, hidden, conflicting or disconnected identity is rejected before writing: " + identity.InterfaceName + "/" + identity.FriendlyName);
    Check(fixture.Sets.Count == 0, "Rejected identity did not call the policy writer");
}
fixture = new() { IdentityChangesOnSecondRead = true };
Reject<InvalidOperationException>(() => VirtualEndpointFormatService.SetCore(fixture, 96000, DeviceSampleFormat.Pcm24), "Identity is checked again immediately before a policy write");
Check(fixture.Sets.Count == 0, "Changed endpoint identity cannot receive a format write");
foreach (int rate in new[] { -1, 8000, 12345, 768000 })
{
    fixture = new();
    Reject<ArgumentOutOfRangeException>(() => VirtualEndpointFormatService.SetCore(fixture, rate, DeviceSampleFormat.Pcm16), "Invalid requested rate is rejected: " + rate);
    Check(fixture.Sets.Count == 0 && fixture.Reads == 0, "Invalid rate does not access policy format state");
}
Reject<ArgumentOutOfRangeException>(() => VirtualEndpointFormatService.SetCore(new FakeBackend(), 48000, (DeviceSampleFormat)999), "Unknown sample encoding is rejected");
Reject<ArgumentException>(() => VirtualEndpointFormatService.Set("", 48000, DeviceSampleFormat.Pcm16), "Empty endpoint ID is rejected without COM activation");
Reject<ArgumentException>(() => VirtualEndpointFormatService.Read("bad\nendpoint"), "Control-character endpoint ID is rejected without COM activation");
var policy = typeof(VirtualEndpointFormatService).GetNestedType("IPolicyConfigFormat", BindingFlags.NonPublic)!;
var nativeSlots = policy.GetMethods().OrderBy(method => method.MetadataToken).Select(method => method.Name).ToArray();
Check(nativeSlots.SequenceEqual(new[] { "GetMixFormat", "GetDeviceFormat", "ResetDeviceFormat", "SetDeviceFormat", "GetProcessingPeriod", "SetProcessingPeriod", "GetShareMode", "SetShareMode", "GetPropertyValue", "SetPropertyValue", "SetDefaultEndpoint", "SetEndpointVisibility" }), "PolicyConfig ABI keeps every native vtable slot in order");
Check(policy.GetMethods().All(method => method.ReturnType == typeof(int) && method.MethodImplementationFlags.HasFlag(MethodImplAttributes.PreserveSig)), "PolicyConfig methods preserve original HRESULT returns");
var reportPath = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine("artifacts", "virtual-endpoint-format-verification.json"));
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
File.WriteAllText(reportPath, JsonSerializer.Serialize(new { mode = "pure-policy-adapter-and-ABI-verification", passed = checks.Count, failed = 0, systemSettingsChanged = false, audioClientsOpened = 0, realPolicyWrites = 0, checks }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Verification: {checks.Count} passed, 0 failed. No real policy writes or audio clients.");

sealed class FakeBackend : VirtualEndpointFormatService.IBackend
{
    public VirtualEndpointFormatService.EndpointIdentity Identity { get; init; } = new("播放 (虚拟输入 1)", "虚拟输入 1", false, true);
    public EndpointDeviceFormat Format { get; set; } = new(48000, DeviceSampleFormat.Pcm16, 16, 16, 2);
    public List<EndpointDeviceFormat> Sets { get; } = [];
    public int Reads { get; private set; }
    public int Failure { get; init; }
    public bool RefusePacked24 { get; init; }
    public bool NormalizedContainer { get; init; }
    public bool ReportSuccessWithoutApplying { get; init; }
    public bool FailReadAfterSet { get; init; }
    public bool IdentityChangesOnSecondRead { get; init; }
    private int _identityReads;
    public VirtualEndpointFormatService.EndpointIdentity ReadIdentity() =>
        IdentityChangesOnSecondRead && ++_identityReads > 1 ? Identity with { InterfaceName = "Realtek Audio" } : Identity;
    public EndpointDeviceFormat ReadFormat()
    {
        Reads++;
        if (FailReadAfterSet && Sets.Count > 0) throw new COMException("已断开 0x88890004", unchecked((int)0x88890004));
        return Format;
    }
    public int SetFormat(EndpointDeviceFormat format)
    {
        Sets.Add(format);
        if (Failure < 0) return Failure;
        if (RefusePacked24 && format.SampleFormat == DeviceSampleFormat.Pcm24 && format.ContainerBits == 24) return unchecked((int)0x88890008);
        if (!ReportSuccessWithoutApplying) Format = NormalizedContainer ? format with { ContainerBits = 32 } : format;
        return 0;
    }
}
