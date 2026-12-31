using System.Diagnostics;
using Auralis.Core;

namespace Auralis.BridgeAudioIntegrationVerification;

internal static partial class Program
{
    private const string EngineInputId = "integration-input-3", EngineBusId = "integration-bus-3";
    private const double EngineSignalSeconds = 1.1;

    private static void VerifyEngineVirtualAudio(IntegrationReport report)
    {
        if (!OperatingSystem.IsWindows() || Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
            throw new InvalidOperationException("Engine integration requires one Windows MTA owner for the external virtual clients.");
        var deadline = Stopwatch.StartNew();
        var devices = GetProductEndpointsMetadata(report);
        var input = GetEndpoint(devices, VirtualDeviceRole.Input, false);
        var bus = GetEndpoint(devices, VirtualDeviceRole.Bus, true);
        report.InputEndpoint = input; report.BusEndpoint = bus;
        report.Stage = "engine-mode-production-query-before-audio";
        using (var inputBridge = OpenBridge(VirtualDeviceRole.Input, input))
        using (var busBridge = OpenBridge(VirtualDeviceRole.Bus, bus))
        {
            report.PrivateBridgesOpened += 2;
            inputBridge.RefreshFormat(); busBridge.RefreshFormat();
            report.BridgePreflight = [inputBridge.GetStatus(EngineInputId), busBridge.GetStatus(EngineBusId)];
        }

        using var render = WasapiStream.OpenRender(input.Id, false, 48000, Block, Channels, new()); report.WasapiStreamsOpened++;
        using var capture = WasapiStream.OpenCapture(bus.Id, false, 48000, Block, Channels, new()); report.WasapiStreamsOpened++;
        capture.Start(); report.WasapiStreamsStarted++; render.Start(); report.WasapiStreamsStarted++;
        report.EnginePublicStreams = [render.GetStatus(EngineInputId), capture.GetStatus(EngineBusId)];
        var config = CreateEngineConfiguration(input.Id, bus.Id);
        var engine = new AudioEngine();
        var eventGate = new object();
        engine.StatusChanged += status =>
        {
            var observation = new EngineStatusObservation(DateTimeOffset.Now, engine.ProcessedFrames, status);
            lock (eventGate)
            {
                if (report.EngineStatusEvents.Count < 1000) report.EngineStatusEvents.Add(observation);
            }
        };
        try
        {
            RecordEngineTransition(report, engine, "start-requested", null);
            StartEngineBounded(engine, config); report.EngineStartCount++;
            RecordEngineTransition(report, engine, "start-completed", null);
            WaitForEngineBridges(engine, input.Id, bus.Id, render, capture, deadline);
            AddEngineStage(report, engine, render, capture, config, "unity-before-hot-controls", 0xE3310001u, false, false, deadline, input.Id, bus.Id);

            config.Inputs[0].GainDb = -6;
            bool reopen = ApplyEngineHotChange(report, engine, config, "input-gain-minus-6dB");
            AddEngineStage(report, engine, render, capture, config, "hot-input-gain-minus-6dB", 0xE3310002u, false, reopen, deadline, input.Id, bus.Id);

            config.Inputs[0].GainDb = 0; config.Inputs[0].Muted = true;
            reopen = ApplyEngineHotChange(report, engine, config, "input-muted");
            AddEngineStage(report, engine, render, capture, config, "hot-input-mute", 0xE3310003u, true, reopen, deadline, input.Id, bus.Id);

            // Route gating must be tested independently from the preceding mute.
            config.Inputs[0].Muted = false; config.Inputs[0].GainDb = 0; config.Routes[0].Enabled = false;
            reopen = ApplyEngineHotChange(report, engine, config, "input-unmuted-route-disabled");
            AddEngineStage(report, engine, render, capture, config, "hot-route-disabled-with-input-unmuted", 0xE3310004u, true, reopen, deadline, input.Id, bus.Id);

            config.Routes[0].Enabled = true;
            reopen = ApplyEngineHotChange(report, engine, config, "route-enabled");
            AddEngineStage(report, engine, render, capture, config, "hot-route-restored-unity", 0xE3310005u, false, reopen, deadline, input.Id, bus.Id);

            RecordEngineTransition(report, engine, "stop-requested-external-clients-remain-open", null);
            StopEngineBounded(engine); report.EngineStopCount++;
            RecordEngineTransition(report, engine, "stop-completed-external-clients-remain-open", null);
            if (engine.GetStatus().IsRunning) throw new InvalidOperationException("Engine reported running after StopAsync completed.");
            PumpQuiet(render, capture, engine, .15, deadline, requireRunning: false);
            RecordEngineTransition(report, engine, "restart-requested-same-external-clients", null);
            StartEngineBounded(engine, config); report.EngineStartCount++;
            RecordEngineTransition(report, engine, "restart-completed-same-external-clients", null);
            WaitForEngineBridges(engine, input.Id, bus.Id, render, capture, deadline);
            AddEngineStage(report, engine, render, capture, config, "unity-after-stop-start-new-seed", 0xE3310006u, false, false, deadline, input.Id, bus.Id);
            report.Stage = "engine-virtual-audio-and-hot-control-stages-completed";
        }
        finally
        {
            try
            {
                RecordEngineTransition(report, engine, "cleanup-stop-requested", null);
                bool running = engine.GetStatus().IsRunning;
                StopEngineBounded(engine); if (running) report.EngineStopCount++;
                RecordEngineTransition(report, engine, "cleanup-stop-completed", null);
                engine.Dispose(); report.EngineDisposed = true;
                RecordEngineTransition(report, engine, "engine-disposed", null);
            }
            catch (Exception error)
            {
                report.CleanupError = error.ToString();
                throw new InvalidOperationException("Production engine cleanup did not complete within its bound. " + error.Message, error);
            }
        }
    }

    private static MixerConfiguration CreateEngineConfiguration(string inputEndpointId, string busEndpointId)
    {
        var configuration = new MixerConfiguration { SampleRate = 48000, BlockSize = Block, ChannelsPerStrip = Channels };
        foreach (var effect in configuration.Effects) effect.Enabled = false;
        configuration.Inputs.Add(new InputChannel { Id = EngineInputId, Name = "Integration source", DeviceId = inputEndpointId, ExpectedDeviceName = null,
            DeviceFormat = new() { BufferFrames = 1024 } });
        configuration.Outputs.Add(new OutputBus { Id = EngineBusId, Name = "Integration destination", BusAddress = "B3", DeviceId = busEndpointId,
            Exclusive = false, DeviceFormat = new() { BufferFrames = 1024 }, Limiter = false, EffectReturns = [] });
        configuration.Routes.Add(new AudioRoute { InputId = EngineInputId, OutputId = EngineBusId, Enabled = true });
        configuration.Validate(); return configuration;
    }

    private static void StartEngineBounded(AudioEngine engine, MixerConfiguration config) =>
        engine.StartAsync(config).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();

    private static void StopEngineBounded(AudioEngine engine) =>
        engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();

    private static bool ApplyEngineHotChange(IntegrationReport report, AudioEngine engine, MixerConfiguration configuration, string action)
    {
        RequireEngineRunning(engine);
        bool reopen = engine.RequiresDeviceReopen(configuration);
        RecordEngineTransition(report, engine, action + "-requested", reopen);
        if (reopen) throw new InvalidOperationException("A DSP-only change unexpectedly required device reopening: " + action);
        engine.UpdateConfiguration(configuration);
        var staged = engine.GetConfiguration() ?? throw new InvalidOperationException("Engine did not expose the staged configuration.");
        if (staged.Inputs[0].GainDb != configuration.Inputs[0].GainDb || staged.Inputs[0].Muted != configuration.Inputs[0].Muted || staged.Routes[0].Enabled != configuration.Routes[0].Enabled)
            throw new InvalidOperationException("Engine did not stage the requested hot control state: " + action);
        RecordEngineTransition(report, engine, action + "-staged-awaiting-waveform", reopen);
        return reopen;
    }

    private static void WaitForEngineBridges(AudioEngine engine, string inputEndpointId, string busEndpointId, WasapiStream render, WasapiStream capture, Stopwatch deadline)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            CheckEngineDeadline(deadline); RequireEngineRunning(engine);
            if (HasExpectedActiveBridges(engine.GetStatus(), inputEndpointId, busEndpointId)) return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 2) throw new TimeoutException("Engine did not report both expected active private bridges by strip ID and public endpoint ID.");
            PumpQuiet(render, capture, engine, .02, deadline, true);
        }
    }

    private static bool HasExpectedActiveBridges(EngineStatus status, string inputEndpointId, string busEndpointId)
    {
        if (!status.IsRunning || status.Devices is not { Count: 2 }) return false;
        var source = status.Devices.SingleOrDefault(device => device.StripId == EngineInputId);
        var sink = status.Devices.SingleOrDefault(device => device.StripId == EngineBusId);
        return source is not null && sink is not null && source.DeviceId == inputEndpointId && sink.DeviceId == busEndpointId &&
            source.IsCapture && !sink.IsCapture && source.IsVirtualBridge && sink.IsVirtualBridge && source.IsActive && sink.IsActive && source.SampleRate > 0 && sink.SampleRate > 0;
    }

    private static void AddEngineStage(IntegrationReport report, AudioEngine engine, WasapiStream render, WasapiStream capture, MixerConfiguration configuration,
        string name, uint seed, bool expectSilence, bool requiredReopen, Stopwatch deadline, string inputEndpointId, string busEndpointId)
    {
        report.Stage = name;
        PumpQuiet(render, capture, engine, .22, deadline, true);
        if (!HasExpectedActiveBridges(engine.GetStatus(), inputEndpointId, busEndpointId)) throw new InvalidOperationException("Engine's active device identities changed before " + name);
        int sourceFrames = (int)Math.Ceiling(render.SampleRate * EngineSignalSeconds);
        var source = EngineSignal.Generate(sourceFrames, Channels, render.SampleRate, seed);
        var captured = new CaptureAccumulator(capture.SampleRate, Channels);
        var packet = new float[checked(Math.Max(8192, capture.BufferFrames) * Channels)];
        var zeros = new float[checked(Math.Max(8192, render.BufferFrames) * Channels)];
        var observations = new List<EngineStatusObservation>();
        var activeInputObservations = new List<ActiveInputObservation>();
        EngineStatus? lastActiveStatus = null;
        long before = engine.ProcessedFrames, finishedAt = -1, nextObservation = 0;
        int sent = 0; var stageClock = Stopwatch.StartNew();
        while (true)
        {
            CheckEngineDeadline(deadline); RequireEngineRunning(engine);
            int vacancy = Math.Min(render.WritableFrames, zeros.Length / Channels);
            if (vacancy > 0)
            {
                if (sent < sourceFrames)
                {
                    int count = Math.Min(vacancy, sourceFrames - sent);
                    sent += render.Write(source.AsSpan(sent * Channels, count * Channels), count);
                }
                else render.Write(zeros.AsSpan(0, vacancy * Channels), vacancy);
            }
            for (int pass = 0; pass < 32; pass++)
            {
                int count = capture.Read(packet, packet.Length / Channels);
                if (count == 0) break;
                captured.Append(packet, count);
            }
            if (stageClock.ElapsedMilliseconds >= nextObservation)
            {
                nextObservation = stageClock.ElapsedMilliseconds + 50;
                var observed = new EngineStatusObservation(DateTimeOffset.Now, engine.ProcessedFrames, engine.GetStatus());
                observations.Add(observed);
                if (stageClock.Elapsed.TotalSeconds is >= .4 and <= .9 && !ReferenceEquals(lastActiveStatus, observed.Status))
                {
                    lastActiveStatus = observed.Status;
                    float inputRms = observed.Status.Inputs.SingleOrDefault(meter => meter.Id == EngineInputId)?.Rms ?? 0;
                    activeInputObservations.Add(new(stageClock.ElapsedMilliseconds, observed.ProcessedFrames, inputRms));
                }
            }
            if (sent == sourceFrames)
            {
                if (finishedAt < 0) finishedAt = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(finishedAt).TotalSeconds >= .3) break;
            }
            if (stageClock.Elapsed.TotalSeconds > 3) throw new TimeoutException("Virtual render did not accept a bounded stage's signal: " + name);
            render.CheckProgress(); Thread.Sleep(1);
        }
        long after = engine.ProcessedFrames;
        float expectedGain = MathF.Pow(10, configuration.Inputs[0].GainDb / 20);
        var stage = new EngineStageReport
        {
            Name = name, Seed = seed, StartedProcessedFrames = before, FinishedProcessedFrames = after,
            SourceRate = render.SampleRate, SinkRate = capture.SampleRate, SourceFrames = sourceFrames, SentFrames = sent, CapturedFrames = captured.Frames,
            InputGainDb = configuration.Inputs[0].GainDb, InputMuted = configuration.Inputs[0].Muted, RouteEnabled = configuration.Routes[0].Enabled,
            ExpectedLinearGain = expectSilence ? 0 : expectedGain, ExpectedSilence = expectSilence, RequiredDeviceReopen = requiredReopen,
            StatusObservations = observations, PublicRenderDiagnostics = render.GetDiagnostics(), PublicCaptureDiagnostics = capture.GetDiagnostics()
        };
        if (expectSilence)
        {
            int start = (int)Math.Ceiling(capture.SampleRate * .4), count = (int)Math.Ceiling(capture.SampleRate * .5);
            stage.Silence = MeasureActiveSilence(captured.Samples, captured.Frames, start, count);
            stage.ActiveInputEvidence = MeasureActiveInputEvidence(activeInputObservations);
            stage.InputSignalObserved = stage.ActiveInputEvidence.Passed;
            stage.Passed = stage.Silence.Passed && stage.InputSignalObserved;
        }
        else
        {
            var reference = ConvertReference(source, sourceFrames, render.SampleRate, capture.SampleRate);
            for (int index = 0; index < reference.Length; index++) reference[index] *= expectedGain;
            stage.Waveform = EngineSignal.Validate(reference, reference.Length / Channels, captured.Samples, captured.Frames, Channels, capture.SampleRate);
            stage.Passed = stage.Waveform.Passed;
        }
        stage.Passed &= after > before && sent == sourceFrames && !requiredReopen &&
            observations.All(observation => HasExpectedActiveBridges(observation.Status, inputEndpointId, busEndpointId));
        report.EngineStages.Add(stage);
        CheckEngineDeadline(deadline);
        RecordEngineTransition(report, engine, name + "-waveform-measured", requiredReopen);
    }

    private static ActiveInputEvidence MeasureActiveInputEvidence(IReadOnlyList<ActiveInputObservation> observations)
    {
        double span = observations.Count < 2 ? 0 : (observations[^1].ElapsedMilliseconds - observations[0].ElapsedMilliseconds) / 1000.0;
        float minimumRms = observations.Count == 0 ? 0 : observations.Min(observation => observation.InputRms);
        bool progress = observations.Count > 1;
        for (int index = 1; index < observations.Count; index++) progress &= observations[index].ProcessedFrames > observations[index - 1].ProcessedFrames;
        bool passed = observations.Count >= 5 && span >= .30 && minimumRms > .00125 && progress;
        return new(passed, observations.Count, span, minimumRms, progress, observations);
    }

    private static SilenceValidation MeasureActiveSilence(ReadOnlySpan<float> samples, int frames, int start, int count)
    {
        if (start < 0 || count <= 0 || start + count > frames) return new(false, start, count, 0, 0, "Insufficient captured samples inside the continuously driven source interval.");
        double energy = 0; float peak = 0;
        foreach (float sample in samples.Slice(start * Channels, count * Channels))
        {
            if (!float.IsFinite(sample)) return new(false, start, count, 0, 0, "Nonfinite captured sample.");
            energy += (double)sample * sample; peak = Math.Max(peak, Math.Abs(sample));
        }
        double rms = Math.Sqrt(energy / (count * Channels));
        return new(rms <= .0000611 && peak <= .0002, start, count, rms, peak, "Stable 500 ms capture window while the source is continuously nonzero; RMS must be <= two PCM16 LSB.");
    }

    private static void PumpQuiet(WasapiStream render, WasapiStream capture, AudioEngine engine, double seconds, Stopwatch deadline, bool requireRunning)
    {
        var zeros = new float[checked(Math.Max(8192, render.BufferFrames) * Channels)];
        var packet = new float[checked(Math.Max(8192, capture.BufferFrames) * Channels)];
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            CheckEngineDeadline(deadline); if (requireRunning) RequireEngineRunning(engine);
            int count = Math.Min(render.WritableFrames, zeros.Length / Channels);
            if (count > 0) render.Write(zeros.AsSpan(0, count * Channels), count);
            for (int pass = 0; pass < 32; pass++) if (capture.Read(packet, packet.Length / Channels) == 0) break;
            Thread.Sleep(1);
        }
    }

    private static void RecordEngineTransition(IntegrationReport report, AudioEngine engine, string action, bool? reopen) =>
        report.EngineTransitions.Add(new(DateTimeOffset.Now, action, engine.ProcessedFrames, engine.GetStatus(), engine.GetConfiguration(), reopen));

    private static void RequireEngineRunning(AudioEngine engine)
    {
        if (!engine.GetStatus().IsRunning) throw new InvalidOperationException("Production engine stopped during the integration test: " + engine.GetStatus().Message);
    }

    private static void CheckEngineDeadline(Stopwatch deadline)
    {
        if (deadline.Elapsed.TotalSeconds > 25) throw new TimeoutException("Virtual-only engine verification exceeded its 25 second deadline.");
    }

    private static IReadOnlyList<string> RunEngineConfigurationSelfTests()
    {
        var passed = new List<string>();
        void Check(string name, bool value) { if (!value) throw new InvalidOperationException("Engine configuration self-test failed: " + name); passed.Add(name); }
        var config = CreateEngineConfiguration("input-3-render-explicit", "bus-3-capture-explicit");
        Check("Engine integration config has exactly one explicit virtual source and B3 destination", config.Inputs.Count == 1 && config.Outputs.Count == 1 &&
            config.Inputs[0].DeviceId == "input-3-render-explicit" && config.Outputs[0].DeviceId == "bus-3-capture-explicit" && config.Outputs[0].BusAddress == "B3");
        Check("Engine integration config has no default, physical A output, insert, FX or limiter path", !config.Outputs[0].Limiter && !config.Outputs[0].PeakLimiter.Enabled &&
            config.Effects.All(effect => !effect.Enabled) && config.Outputs[0].EffectReturns.Count == 0 && config.Inputs[0].EffectSends.Count == 0 && !config.Network.Enabled);
        var original = config.Clone(); config.Inputs[0].GainDb = -6;
        Check("Input gain verification is a real DSP hot change", AudioEngine.HasSameDeviceTopology(original, config));
        config.Inputs[0].GainDb = 0; config.Inputs[0].Muted = true;
        Check("Input mute verification is a real DSP hot change", AudioEngine.HasSameDeviceTopology(original, config));
        config.Inputs[0].Muted = false; config.Routes[0].Enabled = false;
        Check("Route gating is isolated from mute and preserves device topology", !config.Inputs[0].Muted && config.Inputs[0].GainDb == 0 && AudioEngine.HasSameDeviceTopology(original, config));
        var virtualDevices = new[] { new AudioDeviceInfo("input-3-render-explicit", "虚拟输入 3", false, true, 48000, 2, false),
            new AudioDeviceInfo("bus-3-capture-explicit", "虚拟总线 3", true, true, 48000, 2, false),
            new AudioDeviceInfo("physical-default", "Physical default speaker", false, false, 48000, 2, true) };
        Check("Engine test bindings cannot select an available default physical output", InputDeviceRouting.ResolveInputs(original, virtualDevices)[EngineInputId] == "input-3-render-explicit" &&
            OutputBusRouting.ResolveOutputs(original, virtualDevices)[EngineBusId] == "bus-3-capture-explicit" && OutputBusRouting.SelectMasterClock(original, OutputBusRouting.ResolveOutputs(original, virtualDevices)).BusId is null);
        var activeDevices = new DeviceStreamStatus[] { new() { StripId = EngineInputId, DeviceId = "input-id", IsCapture = true, IsVirtualBridge = true, IsActive = true, SampleRate = 48000 },
            new() { StripId = EngineBusId, DeviceId = "bus-id", IsVirtualBridge = true, IsActive = true, SampleRate = 48000 } };
        var status = new EngineStatus(true, "running", [], [], 0, 0, activeDevices);
        Check("Engine actual status is verified by strip IDs, exact endpoint IDs and private active transport", HasExpectedActiveBridges(status, "input-id", "bus-id") && !HasExpectedActiveBridges(status, "foreign", "bus-id"));
        activeDevices[1] = activeDevices[1] with { IsActive = false };
        Check("An inactive private bus cannot satisfy the engine connection check", !HasExpectedActiveBridges(status, "input-id", "bus-id"));
        Check("Silence verification rejects short buffers and nonzero leakage", !MeasureActiveSilence([], 0, 0, 100).Passed && !MeasureActiveSilence(Enumerable.Repeat(.002f, 200).ToArray(), 100, 0, 100).Passed);
        Check("Silence verification accepts bounded PCM16 quantization noise", MeasureActiveSilence(Enumerable.Repeat(1f / 32768, 200).ToArray(), 100, 0, 100).Passed);
        var activity = Enumerable.Range(0, 8).Select(index => new ActiveInputObservation(400 + index * 50, 10000 + index * 2400, .005f)).ToArray();
        Check("Mute proof requires sustained fresh input meters and advancing engine frames", MeasureActiveInputEvidence(activity).Passed && !MeasureActiveInputEvidence(activity.Take(4).ToArray()).Passed);
        var interrupted = activity.ToArray(); interrupted[4] = interrupted[4] with { InputRms = 0 };
        var stalled = activity.ToArray(); stalled[4] = stalled[4] with { ProcessedFrames = stalled[3].ProcessedFrames };
        Check("Interrupted input or a stationary engine cannot satisfy the mute proof", !MeasureActiveInputEvidence(interrupted).Passed && !MeasureActiveInputEvidence(stalled).Passed);
        return passed;
    }
}

internal sealed record EngineStatusObservation(DateTimeOffset At, long ProcessedFrames, EngineStatus Status);
internal sealed record EngineTransitionReport(DateTimeOffset At, string Action, long ProcessedFrames, EngineStatus Status, MixerConfiguration? StagedConfiguration, bool? RequiresDeviceReopen);
internal sealed record SilenceValidation(bool Passed, int CaptureStartFrame, int VerifiedFrames, double Rms, float Peak, string Message);
internal sealed record ActiveInputObservation(long ElapsedMilliseconds, long ProcessedFrames, float InputRms);
internal sealed record ActiveInputEvidence(bool Passed, int FreshStatusCount, double ObservationSpanSeconds, float MinimumInputRms, bool FramesStrictlyAdvance, IReadOnlyList<ActiveInputObservation> Observations);
internal sealed class EngineStageReport
{
    public string Name { get; init; } = "";
    public uint Seed { get; init; }
    public bool Passed { get; set; }
    public long StartedProcessedFrames { get; init; }
    public long FinishedProcessedFrames { get; init; }
    public int SourceRate { get; init; }
    public int SinkRate { get; init; }
    public int SourceFrames { get; init; }
    public int SentFrames { get; init; }
    public int CapturedFrames { get; init; }
    public float InputGainDb { get; init; }
    public bool InputMuted { get; init; }
    public bool RouteEnabled { get; init; }
    public float ExpectedLinearGain { get; init; }
    public bool ExpectedSilence { get; init; }
    public bool RequiredDeviceReopen { get; init; }
    public bool InputSignalObserved { get; set; }
    public EngineSignalValidation? Waveform { get; set; }
    public SilenceValidation? Silence { get; set; }
    public ActiveInputEvidence? ActiveInputEvidence { get; set; }
    public IReadOnlyList<EngineStatusObservation> StatusObservations { get; init; } = [];
    public string PublicRenderDiagnostics { get; init; } = "";
    public string PublicCaptureDiagnostics { get; init; } = "";
}
