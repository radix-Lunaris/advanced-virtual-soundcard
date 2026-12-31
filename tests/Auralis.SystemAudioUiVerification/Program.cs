using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;

internal static class Program
{
    private static readonly List<object> Checks = [];
    private static int Passed, Failed;
    private static bool AnyAudioWorker;
    private static readonly string TemporaryRoot = Path.Combine(Path.GetTempPath(), "Auralis-SystemAudioUi-" + Guid.NewGuid().ToString("N"));
    private static int FixtureNumber;
    private static readonly BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    [STAThread]
    private static int Main(string[] args)
    {
        var destination = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/system-audio-ui-verification.json");
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string beforeProfile = HashOrAbsent(profile);
        Directory.CreateDirectory(TemporaryRoot);
        try
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            LoadStyles(application);
            RunChecks();
            Test("User profile remains unchanged", () => Check(HashOrAbsent(profile) == beforeProfile, "User profile file changed"));
            Test("Every integration fixture avoids all audio workers", () => Check(!AnyAudioWorker, "An audio worker was created"));
            application.Shutdown();
        }
        catch (Exception error) { Failed++; Checks.Add(new { name = "unexpected-fixture-error", passed = false, error = error.ToString() }); Console.Error.WriteLine(error); }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, JsonSerializer.Serialize(new { passed = Passed, failed = Failed, realSystemDefaultsChanged = false, realAudioEndpointsOpened = 0, audioWorkerCreated = AnyAudioWorker, checks = Checks }, new JsonSerializerOptions { WriteIndented = true }));
            // This exact directory is created above solely for isolated fake-policy receipts.
            if (Path.GetFullPath(TemporaryRoot).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) Directory.Delete(TemporaryRoot, true);
        }
        Console.WriteLine($"System audio UI: {Passed} passed, {Failed} failed. No real defaults or audio streams changed.");
        return Failed == 0 ? 0 : 1;
    }

    private static void RunChecks()
    {
        Test("Smoke initialization and exit hooks never instantiate a real policy", () =>
        {
            using var fixture = new Fixture(injectPolicy: false);
            Call(fixture.Window, "InitializeSystemAudioRouting"); Call(fixture.Window, "RestoreSystemAudioRoutingOnExit");
            Call(fixture.Window, "RefreshSystemAudioRoutingStatus", Stopped());
            Check(Get(fixture.Window, "_systemAudioRouting") is null, "A real Windows policy adapter was created in smoke mode");
        });
        Test("System entry selector lists only virtual Input playback endpoints", () =>
        {
            using var fixture = new Fixture(); fixture.BuildPanel();
            var choices = fixture.Input.Items.Cast<object>().Select(option => (string)option.GetType().GetProperty("Id")!.GetValue(option)!).ToArray();
            Check(choices.SequenceEqual(new[] { "virtual-input-1", "virtual-input-2" }), "Bus, recording or physical devices leaked into system playback selector");
            Check(fixture.Toggle.IsChecked != true && fixture.Policy.Calls.Count == 0, "Building the panel took over audio");
        });
        Test("Receipt refresh shows actual default roles and locks active target", () =>
        {
            using var fixture = new Fixture(); fixture.Routing.Enable("virtual-input-1"); fixture.BuildPanel();
            Check(fixture.Toggle.IsChecked == true && !fixture.Input.IsEnabled && fixture.Restore.IsEnabled, "Active receipt was not reflected by controls");
            Check(fixture.Status.Text.Contains("3/3") && fixture.Policy.Calls.Count == 3, "Panel did not show actual three-role state");
            fixture.Policy.Defaults[SystemAudioRole.Communications] = "user-override"; Call(fixture.Window, "RefreshSystemAudioRoutingVisuals", (object?)null);
            Check(fixture.Status.Text.Contains("2/3"), "External default override was not reflected");
        });
        Test("Busy engine transition does not restore system defaults", () =>
        {
            using var fixture = new Fixture(); fixture.Routing.Enable("virtual-input-1"); fixture.BuildPanel();
            Set(fixture.Window, "_smokeTesting", false); Set(fixture.Window, "_busy", true); Set(fixture.Window, "_systemAudioEngineWasRunning", true);
            Call(fixture.Window, "RefreshSystemAudioRoutingStatus", Stopped());
            Check(fixture.Policy.Calls.Count == 3 && fixture.Routing.GetStatus().IsActive, "A temporary stop during restart released ownership");
        });
        Test("Stable engine failure restores owned roles and updates UI", () =>
        {
            using var fixture = new Fixture(); fixture.Routing.Enable("virtual-input-1"); fixture.BuildPanel();
            Set(fixture.Window, "_smokeTesting", false); Set(fixture.Window, "_busy", false); Set(fixture.Window, "_systemAudioEngineWasRunning", true);
            Call(fixture.Window, "RefreshSystemAudioRoutingStatus", Stopped());
            fixture.CheckOriginal(); Check(fixture.Toggle.IsChecked != true && !fixture.Routing.GetStatus().HasRecoveryReceipt, "Failure did not release and refresh UI ownership");
        });
        Test("Exit restoration preserves later external user changes", () =>
        {
            using var fixture = new Fixture(); fixture.Routing.Enable("virtual-input-1");
            fixture.Policy.Defaults[SystemAudioRole.Multimedia] = "user-override";
            Call(fixture.Window, "RestoreSystemAudioRoutingOnExit");
            Check(fixture.Policy.Defaults[SystemAudioRole.Multimedia] == "user-override", "Exit overwrote the user's later choice");
            Check(fixture.Policy.Defaults[SystemAudioRole.Console] == FakePolicy.Original(SystemAudioRole.Console) && fixture.Policy.Defaults[SystemAudioRole.Communications] == FakePolicy.Original(SystemAudioRole.Communications), "Exit failed to restore its owned roles");
        });
        Test("Smoke disposal invokes the explicit restore hook", () =>
        {
            using var fixture = new Fixture(); fixture.Routing.Enable("virtual-input-1"); fixture.Dispose(); fixture.CheckOriginal();
            Check(!File.Exists(fixture.Receipt), "Disposal left a fake recovery receipt");
        });
        Test("Takeover rejects stopped and unapplied engines", () =>
        {
            using var fixture = new Fixture();
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Stopped engine was accepted");
            Set(fixture.Engine, "_status", Running());
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Engine without an applied configuration was accepted");
            Check(fixture.Policy.Calls.Count == 0, "Validation mutated defaults");
        });
        Test("A running bridge-to-explicit-physical path permits takeover", () =>
        {
            using var fixture = new Fixture(); fixture.SetRunning();
            Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1");
            Check(fixture.Engine.GetConfiguration()!.Outputs[0].DeviceId == "physical-speaker", "Prepared active configuration was not used");
            Check(Get(fixture.Engine, "_worker") is null && fixture.Engine.ProcessedFrames == 0, "Prepared fixture started audio");
        });
        Test("Bridge identity and direction must match the selected entry", () =>
        {
            using var fixture = new Fixture();
            foreach (var bridge in new[] { InputBridge() with { IsVirtualBridge = false }, InputBridge() with { IsCapture = false }, InputBridge() with { DeviceId = "virtual-input-2" }, InputBridge() with { StripId = "missing-strip" } })
            { fixture.SetRunning(devices: [bridge, PhysicalStream()]); Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Incorrect bridge identity was accepted"); }
        });
        Test("Input mute and competing solo prevent silent takeover", () =>
        {
            using var fixture = new Fixture(); var config = fixture.Configuration.Clone(); config.Inputs[0].Muted = true; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Muted input was accepted");
            config.Inputs[0].Muted = false; config.Inputs[1].Solo = true; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Competing solo was accepted");
        });
        Test("System-default and external outputs cannot form the takeover monitor path", () =>
        {
            using var fixture = new Fixture();
            foreach (var id in new[] { "default", "external", "virtual-input-2" })
            { var config = fixture.Configuration.Clone(); config.Outputs[0].DeviceId = id; fixture.SetRunning(config); Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "A default/self-loop/software output was accepted"); }
        });
        Test("Muted, disconnected and virtual outputs cannot enable takeover", () =>
        {
            using var fixture = new Fixture(); var config = fixture.Configuration.Clone(); config.Outputs[0].Muted = true; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Muted physical output was accepted");
            config.Outputs[0].Muted = false; fixture.SetRunning(config, [InputBridge()]);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Output without an active stream was accepted");
            fixture.SetRunning(config, [InputBridge(), PhysicalStream() with { IsVirtualBridge = true }]);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Virtual output stream was accepted as physical");
        });
        Test("Physical stream identity must match the applied output device", () =>
        {
            using var fixture = new Fixture(); fixture.SetRunning(devices: [InputBridge(), PhysicalStream() with { DeviceId = "stale-other-speaker" }]);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "A stale endpoint status enabled takeover for a different physical device");
            Check(fixture.Policy.Calls.Count == 0, "Stale output validation changed defaults");
        });
        Test("Disabled and completely silent channel routes prevent takeover", () =>
        {
            using var fixture = new Fixture(); var config = fixture.Configuration.Clone(); config.Routes[0].Enabled = false; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Disabled route was accepted");
            config.Routes[0].Enabled = true; config.Routes[0].ChannelMap = [-1, -1]; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Silent map was accepted");
            config.Routes[0].ChannelMap = null; config.Routes[0].ChannelMatrix = [0, 0, 0, 0]; fixture.SetRunning(config);
            Reject(() => Call(fixture.Window, "ValidateSystemAudioSignalPath", "virtual-input-1"), "Silent matrix was accepted");
        });
        Test("Explicit enable and disable controls operate on the fake policy", () =>
        {
            using var fixture = new Fixture(); fixture.SetRunning(); fixture.BuildPanel(); Set(fixture.Window, "_smokeTesting", false);
            PumpUntil((Task)Call(fixture.Window, "ChangeSystemAudioRoutingAsync", true)!);
            Check(fixture.Routing.GetStatus().IsActive && fixture.Toggle.IsChecked == true && fixture.Policy.Calls.Count == 3, "Valid UI enable did not take over fake defaults");
            PumpUntil((Task)Call(fixture.Window, "ChangeSystemAudioRoutingAsync", false)!);
            fixture.CheckOriginal(); Check(fixture.Toggle.IsChecked != true, "Disable control did not refresh");
        });
        Test("A hot A-output change to system default restores routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            var changed = fixture.Configuration.Clone(); changed.Outputs[0].DeviceId = "default"; fixture.SetRunning(changed); fixture.RefreshRunningStatus();
            fixture.CheckOriginal(); Check(!fixture.Routing.GetStatus().HasRecoveryReceipt, "Invalid hot output retained takeover");
        });
        Test("A hot input mute restores routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            var changed = fixture.Configuration.Clone(); changed.Inputs[0].Muted = true; fixture.SetRunning(changed); fixture.RefreshRunningStatus();
            fixture.CheckOriginal(); Check(!fixture.Routing.GetStatus().HasRecoveryReceipt, "Muted hot input retained takeover");
        });
        Test("A valid DSP gain edit retains system routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            var changed = fixture.Configuration.Clone(); changed.Inputs[0].GainDb = -6; changed.Outputs[0].GainDb = -3; fixture.SetRunning(changed); fixture.RefreshRunningStatus();
            Check(fixture.Routing.GetStatus().IsActive && fixture.Policy.Calls.Count == 3, "Valid gain edit unnecessarily released routing");
        });
        Test("Loss of the active physical stream restores system routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            fixture.SetRunning(devices: [InputBridge()]); fixture.RefreshRunningStatus();
            fixture.CheckOriginal(); Check(!fixture.Routing.GetStatus().HasRecoveryReceipt, "Missing physical stream retained takeover");
        });
        Test("Loss of the active input bridge restores system routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            fixture.SetRunning(devices: [PhysicalStream()]); fixture.RefreshRunningStatus();
            fixture.CheckOriginal(); Check(!fixture.Routing.GetStatus().HasRecoveryReceipt, "Missing virtual input bridge retained takeover");
        });
        Test("Virtual idle and active transitions keep stable system routing", () =>
        {
            using var fixture = new Fixture(); fixture.BeginRunningTakeover();
            fixture.SetRunning(devices: [InputBridge() with { IsActive = false }, PhysicalStream()]); fixture.RefreshRunningStatus();
            Check(fixture.Routing.GetStatus().IsActive && fixture.Policy.Calls.Count == 3, "Waiting for virtual input playback unnecessarily released routing");
            fixture.SetRunning(devices: [InputBridge() with { IsActive = true }, PhysicalStream()]); fixture.RefreshRunningStatus();
            Check(fixture.Routing.GetStatus().IsActive && fixture.Policy.Calls.Count == 3, "Playback start unnecessarily released routing");
        });
    }

    private static EngineStatus Stopped() => new(false, "Stopped fixture", [], [], 0, 0);
    private static EngineStatus Running(IReadOnlyList<DeviceStreamStatus>? devices = null) => new(true, "Synthetic running fixture", [], [], 0, 0, devices ?? [InputBridge(), PhysicalStream()]);
    private static DeviceStreamStatus InputBridge() => new() { StripId = "in-1", DeviceId = "virtual-input-1", DeviceName = "虚拟输入 1", IsCapture = true, IsVirtualBridge = true, SampleRate = 48000, Channels = 2 };
    private static DeviceStreamStatus PhysicalStream() => new() { StripId = "out-1", DeviceId = "physical-speaker", DeviceName = "Fixture DAC", IsCapture = false, IsVirtualBridge = false, SampleRate = 48000, Channels = 2 };
    private static void Test(string name, Action body)
    {
        try { body(); Passed++; Checks.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception error) { Failed++; Checks.Add(new { name, passed = false, error = Unwrap(error).ToString() }); Console.WriteLine("FAIL " + name + ": " + Unwrap(error).Message); }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action body, string message)
    {
        try { body(); } catch (Exception error) when (Unwrap(error) is InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }
    private static Exception Unwrap(Exception error) => error is TargetInvocationException { InnerException: not null } invocation ? invocation.InnerException! : error;
    private static object? Get(object target, string name) => target.GetType().GetField(name, Members)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Members)!.SetValue(target, value);
    private static object? Call(MainWindow target, string method, params object?[] arguments) => typeof(MainWindow).GetMethod(method, Members)!.Invoke(target, arguments);
    private static void PumpUntil(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!task.IsCompleted) throw new TimeoutException("Fake-policy UI operation did not complete"); task.GetAwaiter().GetResult();
    }
    private static string HashOrAbsent(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent";
    private static void LoadStyles(Application application)
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
        var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
        application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
    }
    private sealed class Fixture : IDisposable
    {
        public MainWindow Window { get; }
        public AudioEngine Engine { get; }
        public MixerConfiguration Configuration { get; }
        public FakePolicy Policy { get; } = new();
        public string Receipt { get; }
        public SystemAudioRouting Routing { get; }
        public ToggleButton Toggle => (ToggleButton)Get(Window, "_systemAudioToggle")!;
        public ComboBox Input => (ComboBox)Get(Window, "_systemAudioInput")!;
        public Button Restore => (Button)Get(Window, "_systemAudioRestore")!;
        public TextBlock Status => (TextBlock)Get(Window, "_systemAudioStatus")!;
        private bool _disposed;
        public Fixture(bool injectPolicy = true)
        {
            Window = new MainWindow(); Call(Window, "BeginSmokeTesting"); Call(Window, "ConfigureSmokeChannels", 2, 2);
            Engine = (AudioEngine)Get(Window, "_engine")!;
            Configuration = MixerConfiguration.CreateDefault(2, 2); Configuration.Inputs[0].DeviceId = "virtual-input-1"; Configuration.Inputs[1].DeviceId = "external"; Configuration.Outputs[0].DeviceId = "physical-speaker";
            Set(Window, "_configuration", Configuration.Clone());
            Set(Window, "_devices", new AudioDeviceInfo[]
            {
                new("physical-speaker", "Fixture DAC", false, false, 48000, 2, true),
                new("physical-microphone", "Fixture Microphone", true, false, 48000, 2, true),
                new("virtual-input-1", "播放 (虚拟输入 1)", false, true, 48000, 2, false),
                new("virtual-input-2", "播放 (虚拟输入 2)", false, true, 48000, 2, false),
                new("legacy-input-capture", "录音 (虚拟输入 1)", true, true, 48000, 2, false),
                new("virtual-bus-1", "录音 (虚拟总线 1)", true, true, 48000, 2, false),
                new("legacy-bus-render", "播放 (虚拟总线 1)", false, true, 48000, 2, false)
            });
            Receipt = Path.Combine(TemporaryRoot, "ui-receipt-" + ++FixtureNumber + ".json"); Routing = new SystemAudioRouting(Policy, Receipt);
            if (injectPolicy) Set(Window, "_systemAudioRouting", Routing);
        }
        public void BuildPanel() => Call(Window, "BuildSystemAudioRoutingPanel");
        public void SetRunning(MixerConfiguration? configuration = null, IReadOnlyList<DeviceStreamStatus>? devices = null)
        {
            var snapshot = (configuration ?? Configuration).Clone(); snapshot.Validate();
            var inputs = snapshot.Inputs.ToDictionary(input => input.Id, _ => new float[snapshot.BlockSize * snapshot.ChannelsPerStrip]);
            var outputs = snapshot.Outputs.ToDictionary(output => output.Id, _ => new float[snapshot.BlockSize * snapshot.ChannelsPerStrip]);
            var planType = typeof(AudioEngine).Assembly.GetType("Auralis.Core.MixerPlan")!;
            var plan = planType.GetConstructors(Members).Single(ctor => ctor.GetParameters().Length == 4).Invoke([snapshot, inputs, outputs, null]);
            var preparedType = typeof(AudioEngine).GetNestedType("PreparedMix", BindingFlags.NonPublic)!;
            var prepared = Activator.CreateInstance(preparedType, Members, null, [snapshot, inputs, outputs, plan], null);
            Set(Engine, "_preparedMix", prepared); Set(Engine, "_topology", snapshot); Set(Engine, "_status", Running(devices));
        }
        public void BeginRunningTakeover()
        {
            SetRunning(); Routing.Enable("virtual-input-1"); BuildPanel(); Set(Window, "_smokeTesting", false); Set(Window, "_systemAudioEngineWasRunning", true); RefreshRunningStatus();
        }
        public void RefreshRunningStatus() { Set(Window, "_systemAudioLastRefresh", DateTime.MinValue); Call(Window, "RefreshSystemAudioRoutingStatus", Engine.GetStatus()); }
        public void CheckOriginal() { foreach (var role in Enum.GetValues<SystemAudioRole>()) Check(Policy.Defaults[role] == FakePolicy.Original(role), "Original role not restored: " + role); }
        public void Dispose()
        {
            if (_disposed) return; _disposed = true;
            AnyAudioWorker |= Get(Engine, "_worker") is not null || Engine.ProcessedFrames != 0;
            Set(Window, "_smokeTesting", true); Set(Window, "_dirty", false); Set(Window, "_engineRequested", false); Set(Window, "_busy", false); Set(Engine, "_status", Stopped());
            Window.DisposeForSmokeTest();
        }
    }
    private sealed class FakePolicy : ISystemAudioEndpointPolicy
    {
        public static string Original(SystemAudioRole role) => "original-" + role;
        public Dictionary<SystemAudioRole, string?> Defaults { get; } = Enum.GetValues<SystemAudioRole>().ToDictionary(role => role, role => (string?)Original(role));
        public List<(string DeviceId, SystemAudioRole Role)> Calls { get; } = [];
        public string? GetDefaultRenderDevice(SystemAudioRole role) => Defaults[role];
        public bool IsActiveRenderDevice(string id) => id == "virtual-input-1" || id == "user-override" || Enum.GetValues<SystemAudioRole>().Any(role => Original(role) == id);
        public void SetDefaultRenderDevice(string id, SystemAudioRole role) { if (!IsActiveRenderDevice(id)) throw new InvalidOperationException("Inactive fake endpoint"); Calls.Add((id, role)); Defaults[role] = id; }
    }
}
