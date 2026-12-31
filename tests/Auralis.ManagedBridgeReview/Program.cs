using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Auralis.Core;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Core = typeof(AudioEngine).Assembly;
    private static readonly Type ClientType = Type("VirtualCableClient"), ProtocolType = Type("VirtualCableProtocol");
    private static readonly List<object> Results = [];
    private static int passed, failed;
    private delegate int Reader(Span<float> samples, int frames);
    private delegate int Writer(ReadOnlySpan<float> samples, int frames);

    private static int Main(string[] args)
    {
        Check("native-managed-ABI-exact-sizes-and-offsets", () =>
        {
            foreach (var entry in new[] { ("BridgeProperty", 24), ("BridgeFormat", 40), ("BridgeInfo", 88), ("BridgeReadRequest", 32), ("BridgeReadResult", 112), ("BridgeWriteRequest", 24) })
                Require(Marshal.SizeOf(Type(entry.Item1)) == entry.Item2, entry.Item1);
            Require(Marshal.OffsetOf(Type("BridgeInfo"), "Format").ToInt32() == 48, "Info.Format");
            Require(Marshal.OffsetOf(Type("BridgeReadResult"), "Info").ToInt32() == 24, "Read.Info");
            Require(Marshal.OffsetOf(Type("BridgeReadRequest"), "Generation").ToInt32() == 8, "Read.Generation");
        });
        Check("all-supported-professional-formats-validate-without-audio", () =>
        {
            int combinations = 0;
            foreach (int rate in MixerConfiguration.SupportedSampleRates)
            foreach (int channels in new[] { 2, 4, 6, 8 })
            foreach (var encoding in new[] { (16, 16, false), (24, 24, false), (32, 24, false), (32, 32, false), (32, 32, true) })
            { Protocol("ValidateFormat", Format(rate, channels, encoding.Item1, encoding.Item2, encoding.Item3)); combinations++; }
            Require(combinations >= 200, "professional matrix incomplete");
        });
        Check("malformed-info-identity-version-boundaries-rejected", () =>
        {
            foreach (var bad in new (string, object)[] { ("Size", 87u), ("Version", 2u), ("Role", 2u), ("Index", 2u), ("Generation", 0UL), ("MaxTransferBytes", 0u), ("MaxTransferBytes", 65537u), ("Flags", 2u), ("OldestPosition", 10241UL) })
                Reject(() => Protocol("ValidateInfo", With(Info(1, false), bad.Item1, bad.Item2), VirtualDeviceRole.Input, 1), typeof(InvalidDataException));
        });
        Check("malformed-active-native-formats-rejected", () =>
        {
            foreach (var bad in new (string, object)[] { ("SampleRate", uint.MaxValue), ("Channels", uint.MaxValue), ("ContainerBits", 64u), ("ValidBits", 0u), ("ValidBits", 33u), ("FrameBytes", 1u), ("Subformat", Guid.Empty) })
                Reject(() => Protocol("ValidateFormat", With(Format(), bad.Item1, bad.Item2)), typeof(InvalidDataException));
        });
        Check("same-generation-format-state-and-position-mutations-rejected", () =>
        {
            var previous = Info(7, true);
            foreach (var next in new[]
            {
                With(previous, "Flags", 0u), With(previous, "Format", Format(192000)),
                With(previous, "Format", With(Format(), "ChannelMask", 0u)),
                With(previous, "EndPosition", 10232UL)
            }) Reject(() => Protocol("ValidateTransition", previous, next), typeof(InvalidDataException));
            Protocol("ValidateTransition", previous, With(previous, "EndPosition", 10248UL));
            Protocol("ValidateTransition", previous, Info(8, false));
        });
        Check("read-cursor-rejects-replay-partial-overflow-and-outside-window", () =>
        {
            object Result(ulong cursor, uint bytes) => Box("BridgeReadResult", ("Size", 112u), ("Version", 1u), ("Status", 0u), ("DataBytes", bytes), ("Cursor", cursor), ("Info", Info(7, true)));
            Protocol("ValidateReadCursor", 10224UL, Result(10240, 16), 8);
            foreach (var entry in new[] { (10232UL, 10224UL, 0u), (10224UL, 10232UL, 16u), (10224UL, 10241UL, 16u), (10224UL, 10239UL, 8u), (ulong.MaxValue - 7, 0UL, 8u) })
                Reject(() => Protocol("ValidateReadCursor", entry.Item1, Result(entry.Item2, entry.Item3), 8), typeof(InvalidDataException));
        });
        VerifyClient();
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/managed-bridge-review.json");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            mode = "independent-pure-managed-bridge-review", passed, failed,
            nativeTransportInvoked = false, audioEndpointsOpened = false, driverInstalled = false,
            methodology = "Private constructor with invalid non-owning SafeFileHandle; metadata adoption and pre-transport branches only. No Open or native IO method called.",
            implementationAssembly = Core.Location, checks = Results
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Managed bridge: {passed} passed, {failed} failed. Report: {report}");
        return failed == 0 ? 0 : 1;
    }

    private static void VerifyClient()
    {
        var settings = new DeviceFormatSettings { SampleRate = 192000, SampleFormat = DeviceSampleFormat.Pcm24, BufferFrames = 1024 };
        using var inputHandle = new SafeFileHandle(-1, ownsHandle: false);
        using var busHandle = new SafeFileHandle(-1, ownsHandle: false);
        var input = Create(inputHandle, VirtualDeviceRole.Input, settings);
        var bus = Create(busHandle, VirtualDeviceRole.Bus, settings);
        try
        {
            var read = ClientType.GetMethod("Read", Members)!.CreateDelegate<Reader>(input);
            var write = ClientType.GetMethod("Write", Members)!.CreateDelegate<Writer>(bus);
            Check("inactive-input-never-enters-native-transport", () =>
            {
                float[] sentinel = Enumerable.Repeat(.75f, 32).ToArray();
                Require(read(sentinel, 16) == 0 && sentinel.All(x => x == .75f), "inactive input touched samples");
            });
            Check("inactive-bus-discards-obsolete-audio-without-native-transport", () => Require(write(new float[64], 32) == 32, "inactive write not accepted/discarded"));
            Check("span-length-and-negative-frame-guards-precede-native-transport", () =>
            {
                Reject(() => read(new float[1], 1), typeof(ArgumentOutOfRangeException));
                Reject(() => read(new float[32], -1), typeof(ArgumentOutOfRangeException));
                Reject(() => write(new float[1], 1), typeof(ArgumentOutOfRangeException));
                Reject(() => write(new float[32], int.MaxValue), typeof(ArgumentOutOfRangeException));
            });
            Check("wrong-bridge-direction-rejected-before-native-transport", () =>
            {
                var invalidRead = ClientType.GetMethod("Read", Members)!.CreateDelegate<Reader>(bus);
                var invalidWrite = ClientType.GetMethod("Write", Members)!.CreateDelegate<Writer>(input);
                Reject(() => invalidRead(new float[32], 16), typeof(InvalidOperationException));
                Reject(() => invalidWrite(new float[32], 16), typeof(InvalidOperationException));
            });
            Check("generation-adoption-switches-native-rate-width-and-valid-bits", () =>
            {
                Call(input, "AdoptInfo", Info(2, true, VirtualDeviceRole.Input, Format(384000, 8, 32, 24, false)));
                var status = (DeviceStreamStatus)Call(input, "GetStatus", "in-1")!;
                Require(status.SampleRate == 384000 && status.Channels == 8 && status.BitsPerSample == 24 && status.ContainerBits == 32, "actual format not adopted");
                Require((bool)Get(input, "_formatChanged")! && (ulong)Get(input, "_cursor")! == 10240 && (long)Get(input, "Discontinuities")! == 1, "change flag/cursor/discontinuity");
                Require(status.RequestedSampleRate == 192000 && status.RequestedSampleFormat == DeviceSampleFormat.Pcm24, "native adoption overwrote request");
            });
            Check("generation-changed-input-is-blocked-until-converter-reset", () => Require(read(new float[32], 16) == 0, "dirty input crossed transport boundary"));
            Check("generation-changed-bus-is-blocked-until-converter-reset", () =>
            {
                Call(bus, "AdoptInfo", Info(2, true, VirtualDeviceRole.Bus, Format(384000, 8, 32, 32, true)));
                Require(write(new float[32], 16) == 0, "dirty bus crossed transport boundary");
            });
            Check("same-generation-position-progress-keeps-converter-state", () =>
            {
                Set(input, "_formatChanged", false);
                Call(input, "AdoptInfo", With(Info(2, true, VirtualDeviceRole.Input, Format(384000, 8, 32, 24, false)), "EndPosition", 20000UL));
                Require(!(bool)Get(input, "_formatChanged")! && (long)Get(input, "Discontinuities")! == 1, "same generation reset converter");
            });
            Check("inactive-reopen-boundary-resets-native-state-to-fallback", () =>
            {
                Call(input, "AdoptInfo", Info(3, false));
                var status = (DeviceStreamStatus)Call(input, "GetStatus", "in-1")!;
                Require(!status.IsActive && status.SampleRate == 48000 && status.DeviceSampleRate == 0 && status.RequestedSampleRate == 192000, "inactive format/status");
                Require((long)Get(input, "Discontinuities")! == 2, "lastclose generation not reset");
            });
            Check("metadata-query-throttle-returns-before-native-transport", () =>
            {
                Set(input, "_formatChanged", false); Set(input, "_lastQuery", Stopwatch.GetTimestamp());
                Require(!(bool)Call(input, "RefreshFormat")!, "immediate query bypassed throttle");
            });
            Check("software-pacer-bounds-catchup-to-inline-pcm-capacity", () =>
            {
                Set(bus, "_writeClockStarted", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 10); Set(bus, "_writtenFrames", 0L);
                int writable = (int)Get(bus, "WritableFrames")!;
                Require(writable > 0 && writable <= 65536 / 32 && (long)Get(bus, "_writtenFrames")! > 0, "catchup unbounded");
            });
            Check("independent-client-instances-do-not-share-format-or-cursor", () =>
            {
                Require((int)Get(input, "SampleRate")! == 48000 && (int)Get(bus, "SampleRate")! == 384000, "instance format leaked");
                Require((long)Get(input, "Discontinuities")! == 2 && (long)Get(bus, "Discontinuities")! == 1, "instance generation leaked");
            });
            Check("foreign-thread-progress-and-dispose-refused-with-lifetime-intact", () =>
            {
                Task.Run(() => { Reject(() => Call(input, "CheckProgress"), typeof(InvalidOperationException)); Reject(() => ((IDisposable)input).Dispose(), typeof(InvalidOperationException)); }).GetAwaiter().GetResult();
                Require(!(bool)Get(input, "_disposed")! && (nint)Get(input, "_value")! != 0 && !inputHandle.IsClosed, "foreign dispose partially released resources");
            });
        }
        finally { ((IDisposable)input).Dispose(); ((IDisposable)bus).Dispose(); }
        Check("same-thread-dispose-closes-handle-and-frees-unmanaged-transfer-buffer", () => Require((bool)Get(input, "_disposed")! && inputHandle.IsClosed && busHandle.IsClosed && (nint)Get(input, "_value")! == 0 && (nint)Get(bus, "_value")! == 0, "resources retained"));
        Check("dispose-idempotent-and-later-calls-rejected", () =>
        {
            ((IDisposable)input).Dispose(); ((IDisposable)bus).Dispose(); Reject(() => Call(input, "CheckProgress"), typeof(ObjectDisposedException));
        });
    }

    private static object Create(SafeFileHandle handle, VirtualDeviceRole role, DeviceFormatSettings settings) => Activator.CreateInstance(ClientType, Members, null, [handle, role, 1, 48000, 256, 2, settings, "synthetic-endpoint-id", "pure-memory-bridge", Info(1, false, role)], null)!;
    private static object Format(int rate = 48000, int channels = 2, int bits = 32, int valid = 32, bool floating = true) => Box("BridgeFormat", ("SampleRate", (uint)rate), ("Channels", (uint)channels), ("ContainerBits", (uint)bits), ("ValidBits", (uint)valid), ("FrameBytes", (uint)(channels * bits / 8)), ("ChannelMask", channels == 2 ? 3u : 0u), ("Subformat", new Guid(floating ? "00000003-0000-0010-8000-00AA00389B71" : "00000001-0000-0010-8000-00AA00389B71")));
    private static object Info(ulong generation, bool active, VirtualDeviceRole role = VirtualDeviceRole.Input, object? format = null) => Box("BridgeInfo", ("Size", 88u), ("Version", 1u), ("Role", role == VirtualDeviceRole.Input ? 1u : 2u), ("Index", 1u), ("Flags", active ? 1u : 0u), ("MaxTransferBytes", 65536u), ("Generation", generation), ("EndPosition", 10240UL), ("OldestPosition", 0UL), ("Format", format ?? Format()));
    private static Type Type(string name) => Core.GetType("Auralis.Core." + name, true)!;
    private static object Box(string type, params (string, object)[] values) { object box = Activator.CreateInstance(Type(type))!; foreach (var entry in values) Set(box, entry.Item1, entry.Item2); return box; }
    private static object With(object original, string field, object value) { object copy = RuntimeHelpers.GetObjectValue(original); Set(copy, field, value); return copy; }
    private static object? Get(object value, string name) => value.GetType().GetField(name, Members)?.GetValue(value) ?? value.GetType().GetProperty(name, Members)!.GetValue(value);
    private static void Set(object value, string name, object? replacement) => value.GetType().GetField(name, Members)!.SetValue(value, replacement);
    private static object? Call(object instance, string name, params object?[] args) => Invoke(instance.GetType().GetMethod(name, Members)!, instance, args);
    private static object? Protocol(string name, params object?[] args) => Invoke(ProtocolType.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!, null, args);
    private static object? Invoke(MethodInfo method, object? instance, object?[] args) { try { return method.Invoke(instance, args); } catch (TargetInvocationException error) when (error.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; } }
    private static void Reject(Action action, Type expected) { try { action(); } catch (Exception error) when (expected.IsInstanceOfType(error)) { return; } throw new InvalidOperationException("Expected " + expected.Name); }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Check(string name, Action action)
    {
        try { action(); passed++; Results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception error) { failed++; Results.Add(new { name, passed = false, error = error.ToString() }); Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
}
