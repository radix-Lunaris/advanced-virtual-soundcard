using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Auralis.Core;

namespace Auralis.BridgeAudioIntegrationVerification;

internal static partial class Program
{
    private const int EndpointIndex = 3, Channels = 2, Block = 256;
    private const double SignalSeconds = 1.6, TailSeconds = .6;

    [MTAThread]
    private static int Main(string[] args)
    {
        var report = new IntegrationReport();
        string output = Path.GetFullPath(Path.Combine("artifacts", "virtual-bridge-audio-integration.json"));
        try
        {
            bool selfTest = args.Contains("--self-test", StringComparer.Ordinal);
            bool runAudio = args.Contains("--run-virtual-audio", StringComparer.Ordinal);
            bool runEngine = args.Contains("--run-engine-virtual-audio", StringComparer.Ordinal);
            if (runEngine) output = Path.GetFullPath(Path.Combine("artifacts", "virtual-engine-audio-integration.json"));
            for (int index = 0; index < args.Length; index++)
            {
                if (args[index] is "--self-test" or "--run-virtual-audio" or "--run-engine-virtual-audio") continue;
                if (args[index] == "--output" && index + 1 < args.Length) { output = Path.GetFullPath(args[++index]); continue; }
                throw new ArgumentException($"Unknown or incomplete argument: {args[index]}");
            }
            if ((selfTest ? 1 : 0) + (runAudio ? 1 : 0) + (runEngine ? 1 : 0) != 1) throw new ArgumentException("Specify exactly one mode: --self-test, --run-virtual-audio, or --run-engine-virtual-audio (Input 3 and Bus 3 only).");
            if (selfTest)
            {
                report.Mode = "managed-signal-validation-self-test";
                report.SelfTests = SignalPattern.RunSelfTests().Concat(RunIdentitySelfTests()).Concat(EngineSignal.RunSelfTests()).Concat(RunEngineConfigurationSelfTests()).ToArray();
                report.Stage = "managed-self-tests-completed";
                report.Passed = true;
            }
            else if (runAudio)
            {
                report.Mode = "product-virtual-endpoint-end-to-end-audio";
                VerifyVirtualAudio(report);
                report.Passed = report.Paths.Count == 2 && report.Paths.All(path => path.Validation.Passed);
            }
            else
            {
                report.Mode = "production-engine-virtual-endpoint-audio-and-hot-controls";
                VerifyEngineVirtualAudio(report);
                report.Passed = report.EngineStages.Count == 6 && report.EngineStages.All(stage => stage.Passed) && report.EngineStartCount == 2 && report.EngineStopCount == 2 && report.EngineDisposed;
            }
        }
        catch (Exception error)
        {
            report.Error = error.ToString();
            report.Passed = false;
        }
        report.FinishedAt = DateTimeOffset.Now;
        report.ElapsedSeconds = (report.FinishedAt - report.StartedAt).TotalSeconds;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(output, json);
        Console.WriteLine(json);
        Console.WriteLine("Report: " + output);
        return report.Passed ? 0 : 1;
    }

    private static void VerifyVirtualAudio(IntegrationReport report)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This verification requires Windows.");
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA) throw new InvalidOperationException("All clients must be created and released on the same MTA thread.");
        var deadline = Stopwatch.StartNew();
        var devices = GetProductEndpointsMetadata(report);
        var input = GetEndpoint(devices, VirtualDeviceRole.Input, capture: false);
        var bus = GetEndpoint(devices, VirtualDeviceRole.Bus, capture: true);
        report.InputEndpoint = input; report.BusEndpoint = bus;

        // Production Query must work before any WASAPI audio pin is created. In particular,
        // the installed 0.3.3 bridge ABI failure must not be mistaken for a silent PCM path.
        report.Stage = "production-private-bridge-query-before-audio";
        using var inputBridge = OpenBridge(VirtualDeviceRole.Input, input); report.PrivateBridgesOpened++;
        using var busBridge = OpenBridge(VirtualDeviceRole.Bus, bus); report.PrivateBridgesOpened++;
        inputBridge.RefreshFormat(); busBridge.RefreshFormat();
        report.BridgePreflight = [inputBridge.GetStatus("probe-input-3"), busBridge.GetStatus("probe-bus-3")];
        CheckDeadline(deadline);

        report.Stage = "Input3-public-render-to-production-private-read";
        report.Paths.Add(VerifyInput(input, inputBridge, deadline, report));
        CheckDeadline(deadline);
        report.Stage = "production-private-write-to-Bus3-public-capture";
        report.Paths.Add(VerifyBus(bus, busBridge, deadline, report));
        report.Stage = "completed-clients-released-on-owner-thread";
        report.ElapsedSeconds = deadline.Elapsed.TotalSeconds;
    }

    // Metadata enumeration must not Activate IAudioClient on physical endpoints. The
    // production general-purpose enumerator also queries every device's mix format.
    private static IReadOnlyList<AudioDeviceInfo> GetProductEndpointsMetadata(IntegrationReport report)
    {
        bool ownsCom = WasapiNative.InitializeCom();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator();
            var result = new List<AudioDeviceInfo>();
            for (int flow = 0; flow <= 1; flow++)
            {
                WasapiNative.Check(enumerator.EnumAudioEndpoints(flow, WasapiNative.DeviceStateActive, out var collection), "枚举端点元数据");
                try
                {
                    WasapiNative.Check(collection.GetCount(out uint count), "读取端点数量");
                    for (uint index = 0; index < count; index++)
                    {
                        WasapiNative.Check(collection.Item(index, out var device), "读取端点元数据");
                        try
                        {
                            string name = WasapiNative.GetName(device);
                            string interfaceName = ReadInterfaceName(device);
                            if (!TryIdentifyProductEndpoint(name, interfaceName, out var role, out int number) || number != EndpointIndex) continue;
                            WasapiNative.Check(device.GetId(out string id), "读取虚拟端点 ID");
                            report.EndpointIdentities.Add(new(id, name, interfaceName, flow == 1));
                            // A custom user label is presentation only. Route using the
                            // product role/index established by the original KS interface.
                            result.Add(new AudioDeviceInfo(id, VirtualDeviceNaming.GetName(role, number), flow == 1, true, 0, 0, false));
                        }
                        finally { WasapiNative.Release(device); }
                    }
                }
                finally { WasapiNative.Release(collection); }
            }
            return result;
        }
        finally { WasapiNative.Release(enumerator); if (ownsCom) WasapiNative.CoUninitialize(); }
    }

    private static string ReadInterfaceName(IMMDevice device)
    {
        IPropertyStore? properties = null;
        try
        {
            if (device.OpenPropertyStore(0, out properties) < 0) return "";
            var key = new PropertyKey(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
            int result = properties.GetValue(ref key, out var value);
            try { return result >= 0 && value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
            finally { WasapiNative.PropVariantClear(ref value); }
        }
        finally { WasapiNative.Release(properties); }
    }

    // Editable endpoint FriendlyName can never turn a physical interface into a
    // product endpoint. Matching labels are accepted; conflicting product labels fail.
    private static bool TryIdentifyProductEndpoint(string name, string interfaceName, out VirtualDeviceRole role, out int index)
    {
        if (!VirtualDeviceNaming.TryParse(interfaceName, out role, out index)) return false;
        if (VirtualDeviceNaming.TryParse(name, out var labelRole, out int labelIndex) && (labelRole != role || labelIndex != index))
            return false;
        return true;
    }

    private static IReadOnlyList<string> RunIdentitySelfTests()
    {
        var passed = new List<string>();
        void Check(string name, bool value)
        {
            if (!value) throw new InvalidOperationException("Endpoint identity self-test failed: " + name);
            passed.Add(name);
        }
        Check("An editable product label cannot identify a physical interface", !TryIdentifyProductEndpoint("虚拟输入 3", "Realtek(R) Audio", out _, out _));
        Check("A product label cannot replace missing original interface metadata", !TryIdentifyProductEndpoint("虚拟总线 3", "", out _, out _));
        Check("Original Input 3 metadata accepts the matching endpoint label", TryIdentifyProductEndpoint("播放 (虚拟输入 3)", "Auralis Input 03", out var role, out int number) && role == VirtualDeviceRole.Input && number == 3);
        Check("Original Bus 3 metadata accepts a custom endpoint label", TryIdentifyProductEndpoint("直播录音", "虚拟总线 3", out role, out number) && role == VirtualDeviceRole.Bus && number == 3);
        Check("A conflicting product role label is rejected", !TryIdentifyProductEndpoint("虚拟输入 3", "虚拟总线 3", out _, out _));
        Check("A conflicting complete product index label is rejected", !TryIdentifyProductEndpoint("虚拟输入 3", "虚拟输入 10", out _, out _));
        Check("Legacy original interface names preserve the exact product identity", TryIdentifyProductEndpoint("SinkDescription Sample (Auralis Bus 03)", "Auralis Bus 03", out role, out number) && role == VirtualDeviceRole.Bus && number == 3);
        return passed;
    }

    private static AudioDeviceInfo GetEndpoint(IReadOnlyList<AudioDeviceInfo> devices, VirtualDeviceRole role, bool capture)
    {
        var identified = devices.Where(device => VirtualDeviceNaming.TryParse(device.Name, out var candidateRole, out int index) &&
            candidateRole == role && index == EndpointIndex).ToArray();
        if (identified.Any(device => device.IsCapture != capture))
            throw new InvalidOperationException($"{role} {EndpointIndex} still exposes the old opposite-direction endpoint. Install the one-way driver before this test.");
        var matches = identified.Where(device => device.IsCapture == capture && device.IsVirtual).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException($"Expected exactly one product {role} {EndpointIndex} {(capture ? "capture" : "render")} endpoint; found {matches.Length}. No substitute will be opened.");
        return matches[0];
    }

    private static VirtualCableClient OpenBridge(VirtualDeviceRole role, AudioDeviceInfo endpoint) =>
        VirtualCableClient.Open(role, EndpointIndex, 48000, Block, Channels, new DeviceFormatSettings { BufferFrames = 1024 }, endpoint.Id, endpoint.Name);

    private static PathReport VerifyInput(AudioDeviceInfo endpoint, VirtualCableClient bridge, Stopwatch deadline, IntegrationReport report)
    {
        using var render = WasapiStream.OpenRender(endpoint.Id, false, 48000, Block, Channels, new()); report.WasapiStreamsOpened++;
        render.Start(); report.WasapiStreamsStarted++;
        WaitForActiveBridge(bridge, deadline); bridge.Start();
        var publicFormat = render.GetStatus("source-input-3");
        var nativeFormat = bridge.GetStatus("sink-input-3");
        int sourceRate = render.SampleRate, sinkRate = bridge.SampleRate;
        int sourceFrames = (int)Math.Ceiling(sourceRate * SignalSeconds);
        var source = new float[checked(sourceFrames * Channels)];
        SignalPattern.Generate(source, sourceFrames, Channels, sourceRate, 0, 0xA317B04Du);
        var captured = new CaptureAccumulator(sinkRate, Channels);
        var packet = new float[checked(Math.Max(8192, bridge.BufferFrames) * Channels)];
        int sent = 0; long finishedAt = -1;
        while (true)
        {
            CheckDeadline(deadline);
            RequireStableGeneration(bridge);
            if (sent < sourceFrames)
            {
                int count = Math.Min(render.WritableFrames, sourceFrames - sent);
                if (count > 0) sent += render.Write(source.AsSpan(sent * Channels, count * Channels), count);
            }
            DrainBridge(bridge, packet, captured);
            if (sent == sourceFrames)
            {
                if (finishedAt < 0) finishedAt = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(finishedAt).TotalSeconds >= TailSeconds) break;
            }
            render.CheckProgress();
            Thread.Sleep(1);
        }
        var reference = ConvertReference(source, sourceFrames, sourceRate, sinkRate);
        var validation = SignalPattern.Validate(reference, reference.Length / Channels, captured.Samples, captured.Frames, Channels, sinkRate);
        CheckDeadline(deadline);
        return new PathReport
        {
            Direction = "Windows Input 3 render -> driver ring -> production VirtualCableClient.Read",
            PublicStream = publicFormat, PrivateBridge = nativeFormat, SourceFrames = sourceFrames, TransferredFrames = sent, CapturedFrames = captured.Frames,
            SourceRate = sourceRate, SinkRate = sinkRate, Validation = validation,
            Discontinuities = render.Discontinuities + bridge.Discontinuities, Diagnostics = [render.GetDiagnostics(), bridge.GetDiagnostics()]
        };
    }

    private static PathReport VerifyBus(AudioDeviceInfo endpoint, VirtualCableClient bridge, Stopwatch deadline, IntegrationReport report)
    {
        using var capture = WasapiStream.OpenCapture(endpoint.Id, false, 48000, Block, Channels, new()); report.WasapiStreamsOpened++;
        capture.Start(); report.WasapiStreamsStarted++;
        WaitForActiveBridge(bridge, deadline); bridge.Start();
        var publicFormat = capture.GetStatus("sink-bus-3");
        var nativeFormat = bridge.GetStatus("source-bus-3");
        int sourceRate = bridge.SampleRate, sinkRate = capture.SampleRate;
        int sourceFrames = (int)Math.Ceiling(sourceRate * SignalSeconds);
        var source = new float[checked(sourceFrames * Channels)];
        SignalPattern.Generate(source, sourceFrames, Channels, sourceRate, 0, 0xB317C05Eu);
        var captured = new CaptureAccumulator(sinkRate, Channels);
        var packet = new float[checked(Math.Max(8192, capture.BufferFrames) * Channels)];
        int sent = 0; long finishedAt = -1;
        while (true)
        {
            CheckDeadline(deadline);
            RequireStableGeneration(bridge);
            for (int pass = 0; pass < 32 && sent < sourceFrames; pass++)
            {
                int count = Math.Min(bridge.WritableFrames, sourceFrames - sent);
                if (count == 0) break;
                int accepted = bridge.Write(source.AsSpan(sent * Channels, count * Channels), count);
                if (accepted == 0) { RequireStableGeneration(bridge); break; }
                sent += accepted;
            }
            for (int pass = 0; pass < 32; pass++)
            {
                int frames = capture.Read(packet, packet.Length / Channels);
                if (frames == 0) break;
                captured.Append(packet, frames);
            }
            if (sent == sourceFrames)
            {
                if (finishedAt < 0) finishedAt = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(finishedAt).TotalSeconds >= TailSeconds) break;
            }
            Thread.Sleep(1);
        }
        var reference = ConvertReference(source, sourceFrames, sourceRate, sinkRate);
        var validation = SignalPattern.Validate(reference, reference.Length / Channels, captured.Samples, captured.Frames, Channels, sinkRate);
        CheckDeadline(deadline);
        return new PathReport
        {
            Direction = "production VirtualCableClient.Write -> driver ring -> Windows Bus 3 capture",
            PublicStream = publicFormat, PrivateBridge = nativeFormat, SourceFrames = sourceFrames, TransferredFrames = sent, CapturedFrames = captured.Frames,
            SourceRate = sourceRate, SinkRate = sinkRate, Validation = validation,
            Discontinuities = capture.Discontinuities + bridge.Discontinuities, Diagnostics = [capture.GetDiagnostics(), bridge.GetDiagnostics()]
        };
    }

    private static void DrainBridge(VirtualCableClient bridge, float[] packet, CaptureAccumulator target)
    {
        for (int pass = 0; pass < 32; pass++)
        {
            int count = bridge.Read(packet, packet.Length / Channels);
            if (count == 0) { RequireStableGeneration(bridge); break; }
            target.Append(packet, count);
        }
    }

    private static void WaitForActiveBridge(VirtualCableClient bridge, Stopwatch deadline)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            CheckDeadline(deadline); bridge.RefreshFormat();
            if (bridge.IsActive) return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 1.5) throw new TimeoutException("The public virtual stream started, but the private bridge did not become active. " + bridge.GetDiagnostics());
            Thread.Sleep(2);
        }
    }

    private static void RequireStableGeneration(VirtualCableClient bridge)
    {
        if (bridge.RefreshFormat() || !bridge.IsActive)
            throw new InvalidOperationException("The native virtual format changed during this fixed-format waveform verification. " + bridge.GetDiagnostics());
    }

    private static float[] ConvertReference(float[] source, int frames, int sourceRate, int sinkRate)
    {
        if (sourceRate == sinkRate) return source;
        var queue = new StereoRing(checked((int)Math.Ceiling(frames * (double)sinkRate / sourceRate) + 512), Channels);
        new CaptureResampler(sourceRate, sinkRate, Channels).Push(source, frames, queue);
        var converted = new float[checked(queue.Count * Channels)]; queue.Peek(converted, queue.Count); return converted;
    }

    private static void CheckDeadline(Stopwatch deadline)
    {
        if (deadline.Elapsed.TotalSeconds > 12) throw new TimeoutException("Virtual-only audio verification exceeded its 12 second deadline; all clients will be disposed.");
    }
}

internal sealed class CaptureAccumulator(int sampleRate, int channels)
{
    public float[] Samples { get; } = new float[checked(sampleRate * channels * 5)];
    public int Frames { get; private set; }
    public void Append(ReadOnlySpan<float> packet, int frames)
    {
        if (frames > Samples.Length / channels - Frames) throw new InvalidOperationException("Virtual capture exceeded the bounded five second sample buffer.");
        packet[..(frames * channels)].CopyTo(Samples.AsSpan(Frames * channels)); Frames += frames;
    }
}

internal sealed class IntegrationReport
{
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset FinishedAt { get; set; }
    public string Mode { get; set; } = "argument-validation";
    public bool Passed { get; set; }
    public string Stage { get; set; } = "not-started";
    public string? Error { get; set; }
    public double ElapsedSeconds { get; set; }
    public int EndpointIndex => 3;
    public int TestChannels => 2;
    public int PhysicalAudioStreamsOpened => 0;
    public bool SystemDefaultsChanged => false;
    public bool EndpointFormatPropertiesWritten => false;
    public int? PhysicalAudioClientsActivated => Mode == "production-engine-virtual-endpoint-audio-and-hot-controls" ? null : 0;
    public string PhysicalMetadataAccess => Mode == "production-engine-virtual-endpoint-audio-and-hot-controls"
        ? "Production AudioEngine performs read-only device enumeration with physical IAudioClient Activate/GetMixFormat; no physical stream is initialized or started."
        : "Verifier enumeration reads endpoint properties only; no physical IAudioClient activation.";
    public bool PolicyWrites => false;
    public int PrivateBridgesOpened { get; set; }
    public int WasapiStreamsOpened { get; set; }
    public int WasapiStreamsStarted { get; set; }
    public AudioDeviceInfo? InputEndpoint { get; set; }
    public AudioDeviceInfo? BusEndpoint { get; set; }
    public List<EndpointIdentityReport> EndpointIdentities { get; } = [];
    public IReadOnlyList<DeviceStreamStatus> BridgePreflight { get; set; } = [];
    public IReadOnlyList<string> SelfTests { get; set; } = [];
    public List<PathReport> Paths { get; } = [];
    public bool UserProfileReadOrWritten => false;
    public int EngineStartCount { get; set; }
    public int EngineStopCount { get; set; }
    public bool EngineDisposed { get; set; }
    public string? CleanupError { get; set; }
    public List<EngineStageReport> EngineStages { get; } = [];
    public List<EngineTransitionReport> EngineTransitions { get; } = [];
    public List<EngineStatusObservation> EngineStatusEvents { get; } = [];
    public IReadOnlyList<DeviceStreamStatus> EnginePublicStreams { get; set; } = [];
}

internal sealed record EndpointIdentityReport(string DeviceId, string FriendlyName, string InterfaceName, bool IsCapture);

internal sealed class PathReport
{
    public string Direction { get; init; } = "";
    public DeviceStreamStatus PublicStream { get; init; } = new();
    public DeviceStreamStatus PrivateBridge { get; init; } = new();
    public int SourceRate { get; init; }
    public int SinkRate { get; init; }
    public int SourceFrames { get; init; }
    public int TransferredFrames { get; init; }
    public int CapturedFrames { get; init; }
    public long Discontinuities { get; init; }
    public SignalValidationResult Validation { get; init; } = null!;
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}
