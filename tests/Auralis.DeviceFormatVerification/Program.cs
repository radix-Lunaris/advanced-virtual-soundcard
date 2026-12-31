using System.Runtime.InteropServices;
using System.Text.Json;
using Auralis.Core;

int passed = 0, failed = 0;
void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
void Test(string name, Action body)
{
    try { body(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
}
void Reject(Action body, string message)
{
    try { body(); } catch (Exception error) when (error is InvalidDataException or NotSupportedException or ArgumentException) { return; }
    throw new InvalidOperationException(message);
}
WasapiFormat Format(int rate, int bits, bool floating = false, int channels = 2, int valid = 0)
{
    var pointer = WasapiFormat.Allocate(rate, bits, floating, true, channels, valid);
    try { return WasapiFormat.Parse(pointer); } finally { Marshal.FreeCoTaskMem(pointer); }
}

Test("Endpoint rate, bit depth and buffer independently clone and trigger reopening", () =>
{
    var initial = MixerConfiguration.CreateDefault();
    var next = initial.Clone(); next.Outputs[0].DeviceFormat.SampleRate = 384000; next.Outputs[0].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm24; next.Outputs[0].DeviceFormat.BufferFrames = 1024;
    next.Inputs[1].DeviceFormat.SampleRate = 44100; next.Inputs[1].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm16; next.Inputs[1].DeviceFormat.BufferFrames = 512; next.Validate();
    Check(initial.Outputs[0].DeviceFormat.SampleRate == 0 && next.SampleRate == 48000, "Endpoint overrides changed the original or mix rate");
    Check(!AudioEngine.HasSameDeviceTopology(initial, next), "Endpoint format change was invisible to hot reload");
    foreach (var mutate in new Action<MixerConfiguration>[] { c => c.Outputs[0].DeviceFormat.SampleRate = 384000, c => c.Outputs[0].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm16, c => c.Outputs[0].DeviceFormat.BufferFrames = 2048, c => c.Inputs[0].Exclusive = true, c => c.Inputs[0].DeviceFormat.SampleRate = 96000, c => c.Inputs[0].DeviceFormat.SampleFormat = DeviceSampleFormat.Pcm24, c => c.Inputs[0].DeviceFormat.BufferFrames = 128 })
    { var copy = initial.Clone(); mutate(copy); Check(!AudioEngine.HasSameDeviceTopology(initial, copy), "Independent override did not require device transition"); }
});
Test("Older profiles receive independent safe transport defaults", () =>
{
    const string old = "{\"id\":\"in-1\",\"name\":\"custom\"}";
    var input = JsonSerializer.Deserialize<InputChannel>(old, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    Check(!input.Exclusive && input.DeviceFormat.SampleRate == 0 && input.DeviceFormat.SampleFormat == DeviceSampleFormat.Auto && input.DeviceFormat.BufferFrames == 0, "Legacy shared capture defaults changed");
    var c = MixerConfiguration.CreateDefault(); Check(!ReferenceEquals(c.Inputs[0].DeviceFormat, c.Inputs[1].DeviceFormat), "Settings instances were shared");
});
Test("Invalid endpoint settings are rejected before devices open", () =>
{
    foreach (int rate in new[] { -1, 12345, 768000 }) Reject(() => new DeviceFormatSettings { SampleRate = rate }.Validate(), "Bad rate accepted");
    foreach (int buffer in new[] { -1, 1, 63, 127, 999, 16384 }) Reject(() => new DeviceFormatSettings { BufferFrames = buffer }.Validate(), "Bad buffer accepted");
    Reject(() => new DeviceFormatSettings { SampleFormat = (DeviceSampleFormat)99 }.Validate(), "Unknown bit encoding accepted");
    var c = MixerConfiguration.CreateDefault(); c.Inputs[0].DeviceFormat = null!; Reject(c.Validate, "Null settings accepted");
});
Test("Explicit exclusive bit depth never falls back to another bit depth", () =>
{
    foreach (var requested in new[] { DeviceSampleFormat.Pcm16, DeviceSampleFormat.Pcm24, DeviceSampleFormat.Pcm32, DeviceSampleFormat.Float32 })
    foreach (int channels in new[] { 2, 4, 6, 8 })
    foreach (var candidate in DeviceFormatNegotiation.ExclusiveCandidates(requested, channels))
    {
        var format = Format(384000, candidate.Bits, candidate.IsFloat, channels, candidate.ValidBits);
        Check(DeviceFormatNegotiation.GetSampleFormat(format) == requested, "Explicit bit format silently changed");
        Check(channels == 2 || candidate.Extensible, "Multichannel tried legacy format");
    }
});
Test("Shared mode cannot claim a requested384k stream changed48k hardware", () =>
{
    var mix = Format(48000, 32, true); var device = Format(48000, 24);
    DeviceFormatNegotiation.ValidateSharedRequest(new(), mix, device);
    Reject(() => DeviceFormatNegotiation.ValidateSharedRequest(new() { SampleRate = 384000 }, mix, device), "384k request falsely accepted against48k endpoint");
    Reject(() => DeviceFormatNegotiation.ValidateSharedRequest(new() { SampleFormat = DeviceSampleFormat.Pcm16 }, mix, device), "Bit mismatch falsely accepted");
    DeviceFormatNegotiation.ValidateSharedRequest(new() { SampleRate = 48000, SampleFormat = DeviceSampleFormat.Pcm24 }, mix, device);
    Reject(() => DeviceFormatNegotiation.ValidateSharedRequest(new() { SampleFormat = DeviceSampleFormat.Pcm24 }, mix, null), "Unknown hardware bit depth falsely confirmed");
});
Test("Endpoint format matrix includes all rates and24-in32 PCM", () =>
{
    int count = 0;
    foreach (int rate in MixerConfiguration.SupportedSampleRates)
    foreach (int channels in new[] { 2, 4, 6, 8 })
    foreach (var format in new[] { DeviceSampleFormat.Pcm16, DeviceSampleFormat.Pcm24, DeviceSampleFormat.Pcm32, DeviceSampleFormat.Float32 })
    foreach (var candidate in DeviceFormatNegotiation.ExclusiveCandidates(format, channels).Where(c => c.Extensible))
    { var parsed = Format(rate, candidate.Bits, candidate.IsFloat, channels, candidate.ValidBits); Check(parsed.SampleRate == rate && parsed.Channels == channels && parsed.ValidBits == candidate.ValidBits, "Header mismatch"); count++; }
    Check(count == 240, "Missing professional format coverage");
});
Test("24-bit PCM in32-bit containers preserves alignment and valid precision", () =>
{
    var format = Format(384000, 32, false, 2, 24); var memory = Marshal.AllocCoTaskMem(32);
    try
    {
        float[] values = [-1, 1, .25f, -.5f, 0.1234567f, -0.1234567f, 0, 1f / 8388608];
        format.Encode(values, memory, 4);
        for (int i = 0; i < values.Length; i++) Check((Marshal.ReadInt32(memory, i * 4) & 0xff) == 0, "Padding bits contain audio");
        var decoded = new float[8]; format.Decode(memory, decoded, 4);
        for (int i = 0; i < values.Length; i++) Check(Math.Abs(values[i] - decoded[i]) <= 1.3e-7, "Valid-bit quantization damaged audio");
    } finally { Marshal.FreeCoTaskMem(memory); }
});
Test("Per-device buffer requests use their own native sample rate and minimum", () =>
{
    Check(DeviceFormatNegotiation.RequestedPeriod(1024, 384000, 100000, 10000) == 26667, "Explicit buffer ignored for device default");
    Check(DeviceFormatNegotiation.RequestedPeriod(1024, 48000, 100000, 10000) == 213333, "Buffer inherited global sample rate");
    Check(DeviceFormatNegotiation.RequestedPeriod(64, 384000, 100000, 10000) == 10000, "Driver minimum violated");
    Check(DeviceFormatNegotiation.RequestedPeriod(0, 384000, 100000, 10000) == 100000, "Default option did not request device default");
});
Test("Shared native-channel mapping never reads past mix source", () =>
{
    float[] stereo = [.2f, .4f, -.8f, .6f]; var surround = new float[16];
    WasapiStream.MapOutputChannels(stereo, surround, 2, 2, 8);
    Check(surround[0] == .2f && surround[1] == .4f && surround[8] == -.8f && surround[9] == .6f && surround.Where((_, i) => i % 8 >= 2).All(x => x == 0), "Speaker order or silent tail corrupted");
    var mono = new float[2]; WasapiStream.MapOutputChannels(stereo, mono, 2, 2, 1); Check(Math.Abs(mono[0] - .3f) < 1e-6 && Math.Abs(mono[1] + .1f) < 1e-6, "Mono folding incorrect");
});
Test("Actual status distinguishes Windows device format from shared stream", () =>
{
    var state = new EngineStatus(true, "running", [], [], 0, 0, [new() { StripId = "out-1", SampleRate = 48000, SampleFormat = DeviceSampleFormat.Float32, BitsPerSample = 32, DeviceSampleRate = 48000, DeviceBitsPerSample = 24, RequestedSampleRate = 0, Exclusive = false }]);
    var clone = JsonSerializer.Deserialize<EngineStatus>(JsonSerializer.Serialize(state))!;
    Check(clone.Devices![0].BitsPerSample == 32 && clone.Devices[0].DeviceBitsPerSample == 24 && !clone.Devices[0].Exclusive, "Status conflates physical endpoint and stream precision");
});

BridgeInfo BridgeSnapshot() => new()
{
    Size = 88, Version = 1, Role = 1, Index = 3, Flags = 1, MaxTransferBytes = 65536, Generation = 5, EndPosition = 4096, OldestPosition = 0,
    Format = new() { SampleRate = 48000, Channels = 2, ContainerBits = 32, ValidBits = 32, FrameBytes = 8, ChannelMask = 3, Subformat = new("00000003-0000-0010-8000-00AA00389B71") }
};
Test("Managed private bridge ABI matches fixed driver header offsets", () =>
{
    Check(Marshal.SizeOf<BridgeProperty>() == 24 && Marshal.SizeOf<BridgeFormat>() == 40 && Marshal.SizeOf<BridgeInfo>() == 88 &&
        Marshal.SizeOf<BridgeReadRequest>() == 32 && Marshal.SizeOf<BridgeReadResult>() == 112 && Marshal.SizeOf<BridgeWriteRequest>() == 24, "Bridge header size mismatch");
    Check(Marshal.OffsetOf<BridgeInfo>(nameof(BridgeInfo.Generation)).ToInt32() == 24 && Marshal.OffsetOf<BridgeInfo>(nameof(BridgeInfo.Format)).ToInt32() == 48 &&
        Marshal.OffsetOf<BridgeReadResult>(nameof(BridgeReadResult.Info)).ToInt32() == 24 && Marshal.OffsetOf<BridgeWriteRequest>(nameof(BridgeWriteRequest.DataBytes)).ToInt32() == 16, "Bridge field offset mismatch");
});
Test("Private bridge rejects invalid identity, native frame sizes and unaligned bounds", () =>
{
    var value = BridgeSnapshot(); VirtualCableProtocol.ValidateInfo(value, VirtualDeviceRole.Input, 3);
    foreach (var mutate in new ActionBox<BridgeInfo>[]
    {
        (ref BridgeInfo v) => v.Role = 2, (ref BridgeInfo v) => v.Index = 4, (ref BridgeInfo v) => v.Version = 2,
        (ref BridgeInfo v) => v.Size = 80, (ref BridgeInfo v) => v.Generation = 0, (ref BridgeInfo v) => v.MaxTransferBytes = 65537,
        (ref BridgeInfo v) => v.MaxTransferBytes = 1, (ref BridgeInfo v) => v.Format.FrameBytes = 4, (ref BridgeInfo v) => v.Format.SampleRate = 768000,
        (ref BridgeInfo v) => v.Format.ValidBits = 20, (ref BridgeInfo v) => v.EndPosition = 4095, (ref BridgeInfo v) => v.OldestPosition = 1, (ref BridgeInfo v) => v.Flags = 3
    })
    { var bad = value; mutate(ref bad); Reject(() => VirtualCableProtocol.ValidateInfo(bad, VirtualDeviceRole.Input, 3), "Invalid bridge response accepted"); }
    value.Flags = 0; value.Format = default; VirtualCableProtocol.ValidateInfo(value, VirtualDeviceRole.Input, 3);
});
Test("Private bridge native format and active state only change with generation", () =>
{
    var previous = BridgeSnapshot(); var next = previous; next.EndPosition += 1024; VirtualCableProtocol.ValidateTransition(previous, next);
    foreach (var mutate in new ActionBox<BridgeInfo>[]
    {
        (ref BridgeInfo v) => v.Flags = 0, (ref BridgeInfo v) => v.Format.SampleRate = 384000, (ref BridgeInfo v) => v.Format.Channels = 8,
        (ref BridgeInfo v) => v.Format.Subformat = Guid.Empty, (ref BridgeInfo v) => v.EndPosition = 1024
    })
    { var bad = previous; mutate(ref bad); Reject(() => VirtualCableProtocol.ValidateTransition(previous, bad), "Format mutation without generation accepted"); }
    next = previous; next.Generation++; next.Flags = 0; next.EndPosition = 0; next.Format = default; VirtualCableProtocol.ValidateTransition(previous, next);
});
Test("Private bridge read cursors cannot rewind, repeat or escape PCM bounds", () =>
{
    var result = new BridgeReadResult { Info = BridgeSnapshot(), Cursor = 1536, DataBytes = 512 };
    VirtualCableProtocol.ValidateReadCursor(1024, result, 8);
    result.Cursor = 2048; VirtualCableProtocol.ValidateReadCursor(1024, result, 8); // legal dropped stale frames
    foreach (ulong cursor in new ulong[] { 512, 1024, 1535, 8192 })
    { result.Cursor = cursor; Reject(() => VirtualCableProtocol.ValidateReadCursor(1024, result, 8), "Invalid read cursor accepted"); }
});
Test("Independent bridge transfer buffers honor requested native samples and64 KiB limit", () =>
{
    Check(VirtualCableProtocol.TransferFrameLimit(64, 512, 65536, 32) == 64, "Small explicit bridge buffer was ignored");
    Check(VirtualCableProtocol.TransferFrameLimit(0, 512, 65536, 8) == 512, "Default bridge buffer did not follow engine block size");
    Check(VirtualCableProtocol.TransferFrameLimit(8192, 512, 65536, 32) == 2048, "8-channel bridge transfer exceeded driver maximum");
    Check(VirtualCableProtocol.TransferFrameLimit(8192, 512, 65536, 4) == 8192, "Stereo buffer incorrectly inherited surround limit");
});
Test("Private bridge memory-access failures report actual Query errors instead of claiming an old driver", () =>
{
    string memory = VirtualCableNative.DescribeOpenFailure(true, "Query", 998);
    Check(memory.Contains("998") && memory.Contains("Query") && !memory.Contains("安装当前") && !memory.Contains("检查驱动版本"), "Memory access failure was misidentified as a missing bridge");
    Check(VirtualCableNative.DescribeOpenFailure(true, "Query", 1170).Contains("驱动没有返回"), "Unsupported property lost version context");
    Check(VirtualCableNative.DescribeOpenFailure(true, "打开 KS 接口", 5).Contains("Windows 5"), "Open access failure lost the native code");
});

var outputPath = args.FirstOrDefault() ?? Path.Combine("artifacts", "device-formats-verification.json");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
File.WriteAllText(outputPath, JsonSerializer.Serialize(new { passed, failed, audioDevicesOpened = 0, covers = new[] { "independent-endpoint-settings", "exclusive-exact-bit-candidates", "shared-no-fake-hardware-rate", "240-professional-headers", "24-valid-bits-in32", "independent-buffers", "native-channel-safety", "actual-format-report", "private-bridge-abi", "strict-native-format-boundaries", "private-bridge-generation", "non-rewinding-read-cursors" } }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Device formats: {passed} passed, {failed} failed. No audio endpoints opened.");
return failed == 0 ? 0 : 1;

delegate void ActionBox<T>(ref T value);
