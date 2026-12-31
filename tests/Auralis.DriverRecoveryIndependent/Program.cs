using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    private static readonly DriverRecoveryStatus Bad = new(false, false, [new("ROOT\\AURALIS_TEST\\0000", true, false, 52, 0x1802400)]);
    private static readonly DriverRecoveryStatus Good = new(true, false, [new("ROOT\\AURALIS_TEST\\0000", true, true, 0, 0x180200A)]);
    [STAThread]
    private static int Main(string[] args)
    {
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/driver-recovery-independent.json");
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string? before = Hash(profile); MainWindow? window = null;
        try
        {
            var app = new Application();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());

            var backend = new MockBackend { FirstReadGate = Gate<DriverRecoveryProcessResult>() };
            window = Fixture(backend);
            var first = Flow(window, false); var concurrent = Flow(window, true);
            Check(ReferenceEquals(first, concurrent), "Concurrent launch/restart requests share the same in-flight driver flow");
            Check(backend.Reads == 1 && backend.Restarts == 0, "Pending status check does not elevate before the result is known");
            Check((bool)Field(window, "_driverRecoveryInProgress")! && !(bool)Field(window, "_engineRequested")!, "Recovery does not request an engine while checking the driver");
            Set(window, "_busy", false); Call(window, "UpdateActions");
            Check(!((Button)Field(window, "_startButton")!).IsEnabled && !((Button)Field(window, "_refreshButton")!).IsEnabled && !((Button)Field(window, "_driverRetryButton")!).IsEnabled, "Recovery keeps controls disabled even when an older audio operation clears its busy flag");
            string progress = ((TextBlock)Field(window, "_status")!).Text;
            Call(window, "OnEngineStatus", ((AudioEngine)Field(window, "_engine")!).GetStatus()); Pump(Task.Delay(20));
            Check(((TextBlock)Field(window, "_status")!).Text == progress, "Delayed stopped-engine status notifications cannot overwrite recovery progress");
            var config = (MixerConfiguration)Field(window, "_configuration")!; config.Inputs[0].GainDb = -7;
            Call(window, "QueueConfigurationApply");
            Check(Field(window, "_configurationApplies") is null && !(bool)Field(window, "_engineRequested")!, "A configuration edit during recovery cannot queue or start an engine");
            backend.FirstReadGate.SetResult(Json(Bad)); Pump(first);
            Check(backend.Reads == 2 && backend.Restarts == 1, "One failed flow performs one elevation followed by exactly one status reread");
            Check((bool)Field(window, "_driverRecoveryBlocked")! && ((TextBlock)Field(window, "_status")!).Text.Contains("Code 52"), "Code 52 remains a visible blocked state after the bounded retry");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Failed driver recovery never starts or requests an audio engine");
            Check(config.Inputs[0].GainDb == -7, "Edits made during recovery remain in the current configuration");
            Pump(Flow(window, true));
            Check(backend.Reads == 4 && backend.Restarts == 2, "A later explicit retry permits one new attempt without an automatic loop");
            CloseFixture(window); window = null;

            backend = new MockBackend { FirstReadGate = Gate<DriverRecoveryProcessResult>() };
            window = Fixture(backend); first = Flow(window, false);
            Set(window, "_closing", true); var draining = (Task)Call(window, "WaitForPendingConfigurationAsync")!;
            Check(!draining.IsCompleted, "Shutdown waits for an in-flight read through the engine transition boundary");
            backend.FirstReadGate.SetResult(Json(Good)); Pump(Task.WhenAll(first, draining));
            Check(backend.Restarts == 0 && backend.Reads == 1, "Shutdown after status completion does not elevate or perform a second read");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Shutdown during a healthy status check cannot resume the engine");
            Check(!(bool)Field(window, "_driverRecoveryInProgress")!, "Shutdown releases the driver recovery in-progress state");
            CloseFixture(window); window = null;

            backend = new MockBackend { RestartGate = Gate<DriverRecoveryProcessResult>() };
            window = Fixture(backend); first = Flow(window, false);
            Check(backend.Reads == 1 && backend.Restarts == 1, "An abnormal owned device reaches the mock normal-PnP request");
            Set(window, "_closing", true); draining = (Task)Call(window, "WaitForPendingConfigurationAsync")!;
            Check(!draining.IsCompleted, "Shutdown also waits for an already-issued reload request");
            backend.RestartGate.SetResult(new(0)); Pump(Task.WhenAll(first, draining));
            Check(backend.Reads == 1 && backend.Restarts == 1, "Closing during reload suppresses status refresh and all later recovery actions");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Closing during reload cannot start an engine after the helper completes");
            CloseFixture(window); window = null;

            backend = new MockBackend(); window = Fixture(backend); Set(window, "_smokeTesting", true);
            Pump(Flow(window, false)); Pump(Flow(window, true));
            Check(backend.Reads == 0 && backend.Restarts == 0 && backend.ExistenceChecks == 0, "Ordinary smoke windows never query receipts or execute helper processes");
            Set(window, "_softwareEngineSmokeTesting", true);
            var engine = (AudioEngine)Field(window, "_engine")!; int starts = 0;
            engine.ConfigurationValidating += next => { if (next.Inputs.Any(input => input.DeviceId != "external") || next.Outputs.Any(output => output.DeviceId != "external") || next.Network.Enabled) throw new InvalidOperationException("Fixture rejects real endpoint access"); starts++; };
            Pump(Flow(window, false)); Pump(Flow(window, true)); Pump((Task)Call(window, "StopEngineByRequestAsync")!);
            Check(starts == 2 && backend.Reads == 0 && backend.Restarts == 0 && backend.ExistenceChecks == 0, "Software EngineSmoke starts only its external-buffer worker and never invokes the helper");
            Check(!window.IsVisible && !(bool)Field(window, "_startupRequested")!, "No fixture was shown or raised the normal startup path");
            CloseFixture(window); window = null;
            Check(Hash(profile) == before, "Real user profile bytes remain unchanged");
            Write(new { passed = Passed.Count, failed = 0, checks = Passed, displayedWindow = false, openedAudioEndpoints = false, realHelperCalls = 0, profileUnchanged = true });
            Console.WriteLine($"Independent driver recovery integration: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); Write(new { passed = Passed.Count, failed = 1, checks = Passed, error = error.ToString(), profileUnchanged = Hash(profile) == before }); return 1; }
        finally { if (window is not null) CloseFixture(window); }
        void Write(object value) { Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true })); }
    }
    private static MainWindow Fixture(MockBackend backend)
    {
        var window = new MainWindow(); Call(window, "BeginSmokeTesting");
        var config = MixerConfiguration.CreateDefault(1, 1);
        config.Inputs[0].DeviceId = "external"; config.Inputs[0].ExpectedDeviceName = null; config.Outputs[0].DeviceId = "external"; config.Outputs[0].Exclusive = false;
        Set(window, "_configuration", config); Set(window, "_devices", Array.Empty<AudioDeviceInfo>());
        Set(window, "_driverRecoveryClient", new DriverRecoveryClient(backend)); Set(window, "_smokeTesting", false); return window;
    }
    private static void CloseFixture(MainWindow window) { Set(window, "_smokeTesting", true); Set(window, "_softwareEngineSmokeTesting", false); window.DisposeForSmokeTest(); }
    private static Task Flow(MainWindow window, bool restart) => (Task)Call(window, "StartEngineWithDriverRecoveryAsync", restart)!;
    private static DriverRecoveryProcessResult Json(DriverRecoveryStatus status) => new(0, JsonSerializer.Serialize(status, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); Passed.Add(message); Console.WriteLine("PASS " + message); }
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static void Pump(Task operation)
    {
        if (!operation.IsCompleted) { var frame = new DispatcherFrame(); operation.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.FromCurrentSynchronizationContext()); Dispatcher.PushFrame(frame); }
        operation.GetAwaiter().GetResult();
    }
    private sealed class MockBackend : IDriverRecoveryProcessBackend
    {
        public TaskCompletionSource<DriverRecoveryProcessResult>? FirstReadGate { get; init; }
        public TaskCompletionSource<DriverRecoveryProcessResult>? RestartGate { get; init; }
        public int Reads { get; private set; }
        public int Restarts { get; private set; }
        public int ExistenceChecks { get; private set; }
        public bool FileExists(string _) { ExistenceChecks++; return true; }
        public Task<DriverRecoveryProcessResult> RunAsync(ProcessStartInfo start)
        {
            string command = start.ArgumentList[0];
            if (command == "driver-status") { Reads++; return Reads == 1 && FirstReadGate is not null ? FirstReadGate.Task : Task.FromResult(Json(Bad)); }
            if (command == "restart-driver") { Restarts++; return RestartGate?.Task ?? Task.FromResult(new DriverRecoveryProcessResult(0)); }
            throw new InvalidOperationException("Unexpected helper command");
        }
    }
}
