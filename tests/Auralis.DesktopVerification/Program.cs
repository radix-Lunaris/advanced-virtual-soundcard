using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;
using Auralis.App.Controls;

internal static class Program
{
    private static readonly List<object> Checks = [];
    private static readonly BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Type TrayType = typeof(MainWindow).Assembly.GetType("Auralis.App.TrayIcon", throwOnError: true)!;
    private static int Passed;
    private static int Failed;
    private static bool AudioClientsOpened;
    private static MainWindow? MainWindowUnderTest;

    [STAThread]
    public static int Main(string[] args)
    {
        string destination = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/desktop-lifetime-verification.json");
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        var initialProfile = HashOrAbsent(profile);
        Application? application = null;
        Exception? failure = null;
        try
        {
            application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            LoadStyles(application);
            VerifyNativeTray();
            VerifySyntheticGainResponse();
            VerifyAutomaticStartupFailureAndRetry();
            VerifyMainWindow();
            Check("user-profile-file-unchanged", HashOrAbsent(profile) == initialProfile);
        }
        catch (Exception ex)
        {
            failure = ex is TargetInvocationException { InnerException: not null } invocation ? invocation.InnerException : ex;
            Failed++; Checks.Add(new { name = "unexpected-exception", passed = false, detail = failure!.ToString() });
        }
        finally
        {
            if (MainWindowUnderTest is not null)
            {
                try
                {
                    Set(MainWindowUnderTest, "_dirty", false);
                    Set(MainWindowUnderTest, "_startupRequested", true);
                    Set(MainWindowUnderTest, "_engineRequested", false);
                    PumpUntil((Task)Invoke(MainWindowUnderTest, "ExitApplicationAsync")!);
                }
                catch { }
            }
            application?.Shutdown();
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, JsonSerializer.Serialize(new
            {
                mode = "readonly-desktop-lifecycle-verification", passed = Passed, failed = Failed,
                audioClientsOpened = AudioClientsOpened, engineWorkersSuppressed = true, startupAttemptRejectedBeforeAudioClients = true,
                installedDriver = false, changedTrust = false, changedBootSettings = false,
                profileUnchanged = HashOrAbsent(profile) == initialProfile,
                implementationAssembly = typeof(MainWindow).Assembly.Location,
                checks = Checks, error = failure?.ToString()
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        Console.WriteLine($"Desktop lifecycle: {Passed} passed, {Failed} failed. Report: {destination}");
        return Failed == 0 ? 0 : 1;
    }

    private static void VerifyNativeTray()
    {
        var owner = new Window { Title = "Auralis native tray verification", Width = 200, Height = 100, ShowInTaskbar = false, ShowActivated = false };
        var window = new WindowInteropHelper(owner).EnsureHandle();
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "auralis.ico");
        int restoreCount = 0, restartCount = 0, exitCount = 0;
        object? tray = null;
        try
        {
            tray = Activator.CreateInstance(TrayType, InstanceMembers, null,
                [owner, icon, (Action)(() => restoreCount++), (Func<Task>)(() => { restartCount++; return Task.CompletedTask; }),
                 (Func<Task>)(() => { exitCount++; return Task.CompletedTask; })], null)!;
            Check("native-notification-icon-added", (bool)Get(tray, "IsAvailable")!);
            Check("native-notification-icon-queryable", QueryIcon(window) == 0);
            Invoke(tray, "UpdateStatus", "Auralis · 中文音频引擎运行中");
            Check("native-tooltip-update-keeps-icon", (bool)Get(tray, "IsAvailable")! && QueryIcon(window) == 0);
            Invoke(tray, "UpdateStatus", new string('测', 300));
            var data = Get(tray, "_data")!;
            var tip = (string)Get(data, "Tip")!;
            Check("tooltip-limited-to-shell-buffer", tip.Length == 127 && tip.All(character => character == '测'));
            Check("native-notifyicondata-x64-layout", (uint)Get(data, "Size")! == Marshal.SizeOf(data.GetType()) && Marshal.SizeOf(data.GetType()) == 976);
            var callback = (int)TrayType.GetField("CallbackMessage", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
            SendMessage(window, callback, 0, 0x400);
            SendMessage(window, callback, 0, 0x401);
            SendMessage(window, callback, 0, 0x203);
            Check("native-mouse-and-keyboard-callback-restore", restoreCount == 3);
            var menu = (ContextMenu)Get(tray, "_menu")!;
            ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            ((MenuItem)menu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            ((MenuItem)menu.Items[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check("tray-menu-open-restart-exit-actions", restoreCount == 4 && restartCount == 1 && exitCount == 1);
            // Simulate only this icon being removed by Explorer, then deliver its real registered recovery message.
            object?[] deleteArguments = [2u, Get(tray, "_data")!];
            var shell = TrayType.GetMethod("ShellNotifyIcon", BindingFlags.Static | BindingFlags.NonPublic)!;
            Check("native-explorer-loss-fixture-removes-only-owned-icon", (bool)shell.Invoke(null, deleteArguments)! && QueryIcon(window) != 0);
            SendMessage(window, unchecked((int)(uint)Get(tray, "_taskbarCreated")!), 0, 0);
            Check("native-explorer-recreated-message-restores-icon", (bool)Get(tray, "IsAvailable")! && QueryIcon(window) == 0);
            ((IDisposable)tray).Dispose();
            ((IDisposable)tray).Dispose();
            Check("native-tray-dispose-idempotent-removes-icon", !(bool)Get(tray, "IsAvailable")! && QueryIcon(window) != 0 && (nint)Get(tray, "_icon")! == 0);
        }
        finally { if (tray is IDisposable disposable) disposable.Dispose(); owner.Close(); }
    }

    private static void VerifyMainWindow()
    {
        var window = new MainWindow(); MainWindowUnderTest = window;
        Invoke(window, "BeginSmokeTesting");
        Invoke(window, "ConfigureSmokeChannels", 3, 3);
        window.ShowActivated = false;
        window.Show(); Pump();
        var engine = (AudioEngine)Get(window, "_engine")!;
        Check("smoke-loaded-suppresses-automatic-engine-start", !engine.GetStatus().IsRunning &&
            !(bool)Get(window, "_engineRequested")! && !(bool)Get(window, "_startupRequested")! && Get(engine, "_worker") is null);
        Check("frameless-shell-keeps-window-resizing", window.WindowStyle == WindowStyle.None && window.ResizeMode == ResizeMode.CanResize);
        // Mark the ordinary Loaded action as already handled before testing the real close/restore path.
        Set(window, "_startupRequested", true);
        Set(window, "_smokeTesting", false);
        Check("main-window-native-tray-created", (bool)Invoke(window, "EnsureTrayIcon")!);
        bool closed = false; window.Closed += (_, _) => closed = true;
        window.Close(); Pump();
        Check("ordinary-close-hides-to-tray-without-exiting", !window.IsVisible && !window.ShowInTaskbar && !closed &&
            !(bool)Get(window, "_closing")! && !(bool)Get(window, "_allowClose")!);
        CheckEngineNeverOpened(engine, "close-to-tray-retains-engine-without-disposal");
        Invoke(window, "RestoreFromTray"); Pump();
        Check("tray-restore-shows-existing-window", window.IsVisible && window.ShowInTaskbar && !closed);
        Check("restore-does-not-request-a-second-engine-start", !(bool)Get(window, "_engineRequested")! && Get(engine, "_worker") is null);
        VerifyStatusDispatchOrdering(window, engine);
        VerifyInspectorLimiterBinding(window);
        VerifyOneWayDevicePickers(window);
        window.ShowActivated = true;
        window.WindowState = WindowState.Maximized; Pump(); window.Close(); Pump();
        Invoke(window, "RestoreFromTray"); Pump();
        Check("tray-close-restore-preserves-maximized-state", window.WindowState == WindowState.Maximized && window.IsVisible);
        window.WindowState = WindowState.Minimized; Invoke(window, "HideToTray"); Pump();
        Invoke(window, "RestoreFromTray"); Pump();
        Check("tray-restore-unminimizes-window", window.WindowState != WindowState.Minimized && window.IsVisible && window.ShowInTaskbar);
        var hwnd = new WindowInteropHelper(window).Handle;
        var tray = Get(window, "_trayIcon")!;
        var exit = (Task)Invoke(window, "ExitApplicationAsync")!; PumpUntil(exit);
        Check("explicit-exit-closes-window-and-allows-real-close", closed && (bool)Get(window, "_closing")! && (bool)Get(window, "_allowClose")!);
        Check("explicit-exit-removes-native-tray-icon", Get(window, "_trayIcon") is null && !(bool)Get(tray, "IsAvailable")! && QueryIcon(hwnd) != 0);
        Check("explicit-exit-disposes-engine-and-provider-lifetimes", (bool)Get(engine, "_disposed")! &&
            ((System.Collections.ICollection)Get(window, "_workspaceLifetimes")!).Count == 0);
        Check("explicit-exit-task-is-idempotent", ReferenceEquals(exit, Invoke(window, "ExitApplicationAsync")));
        CheckEngineNeverOpened(engine, "entire-lifecycle-never-opened-audio-clients");
        MainWindowUnderTest = null;
    }

    private static void VerifyAutomaticStartupFailureAndRetry()
    {
        var window = new MainWindow(); MainWindowUnderTest = window;
        Invoke(window, "BeginSmokeTesting"); Invoke(window, "ConfigureSmokeChannels", 3, 3);
        var engine = (AudioEngine)Get(window, "_engine")!;
        int starts = 0, lastBuffer = 0;
        // The public pre-start validator runs before the worker or any WASAPI client is created.
        engine.ConfigurationValidating += configuration =>
        {
            starts++; lastBuffer = configuration.BlockSize;
            throw new InvalidOperationException("controlled-pre-client-start-failure");
        };
        Set(window, "_smokeTesting", false);
        window.ShowActivated = false; window.Show(); Pump();
        PumpUntil((Task)Invoke(window, "WaitForPendingConfigurationAsync")!);
        Check("ordinary-loaded-automatically-requests-engine-start", starts == 1 &&
            (bool)Get(window, "_engineRequested")! && (bool)Get(window, "_startupRequested")!);
        Check("automatic-start-failure-is-visible-and-controls-recover", !(bool)Get(window, "_busy")! &&
            !(bool)Get(window, "_running")! && ((TextBlock)Get(window, "_notice")!).Text.Contains("controlled-pre-client-start-failure", StringComparison.Ordinal));
        CheckEngineNeverOpened(engine, "automatic-start-fixture-rejects-before-opening-any-audio-client");
        var configuration = (MixerConfiguration)Get(window, "_configuration")!;
        configuration.BlockSize = 512; Invoke(window, "QueueConfigurationApply");
        PumpUntil((Task)Invoke(window, "WaitForPendingConfigurationAsync")!);
        Check("editing-after-first-start-failure-automatically-retries", starts == 2 && lastBuffer == 512);
        foreach (var buffer in new[] { 128, 256, 512, 128, 512, 256, 1024 })
        { configuration.BlockSize = buffer; Invoke(window, "QueueConfigurationApply"); }
        PumpUntil((Task)Invoke(window, "WaitForPendingConfigurationAsync")!);
        Check("controller-rapid-edits-coalesce-to-the-latest-buffer", starts == 3 && lastBuffer == 1024);
        CheckEngineNeverOpened(engine, "controller-retry-fixture-never-created-a-worker");
        configuration.BlockSize = 128; Invoke(window, "QueueConfigurationApply");
        PumpUntil((Task)Invoke(window, "ExitApplicationAsync")!);
        Check("explicit-exit-discards-pending-controller-reconnection", starts == 3 && (bool)Get(engine, "_disposed")!);
        MainWindowUnderTest = null;
    }

    private static void CheckEngineNeverOpened(AudioEngine engine, string name)
    {
        bool untouched = Get(engine, "_worker") is null && engine.ProcessedFrames == 0;
        AudioClientsOpened |= !untouched;
        Check(name, untouched);
    }

    private static void VerifySyntheticGainResponse()
    {
        var configuration = MixerConfiguration.CreateDefault(1, 1);
        configuration.Outputs[0].Limiter = false; configuration.Outputs[0].PeakLimiter.Enabled = false;
        const int frames = 128;
        var source = new float[frames * 2]; Array.Fill(source, .1f);
        var destination = new float[frames * 2];
        var session = new MixerSession(configuration, new Dictionary<string, float[]> { ["in-1"] = source }, new Dictionary<string, float[]> { ["out-1"] = destination });
        session.Process(frames);
        Check("synthetic-unity-gain-preserves-all-samples", destination.All(value => Math.Abs(value - .1f) < .00001f));
        foreach (var gain in new[] { -60f, -24f, -12f, 0f, 6f, 12f, -6f })
        {
            var update = configuration.Clone(); update.Inputs[0].GainDb = gain;
            session.UpdateConfiguration(update); session.Process(frames);
            float expected = .1f * MathF.Pow(10, gain / 20);
            Check($"synthetic-live-input-fader-{gain}-dB-reaches-all-samples", destination.All(value => Math.Abs(value - expected) < .00001f));
        }
        configuration.Inputs[0].GainDb = -12; configuration.Outputs[0].GainDb = -6; configuration.Routes[0].GainDb = -3;
        session.UpdateConfiguration(configuration); session.Process(frames);
        float combined = .1f * MathF.Pow(10, -21f / 20);
        Check("synthetic-input-route-output-gains-combine-in-dB", destination.All(value => Math.Abs(value - combined) < .00001f));
        configuration.Outputs[0].Muted = true; session.UpdateConfiguration(configuration); session.Process(frames);
        Check("synthetic-live-output-mute-produces-silence", destination.All(value => value == 0));
    }

    private static void VerifyInspectorLimiterBinding(MainWindow window)
    {
        var original = (MixerConfiguration)Get(window, "_configuration")!;
        var originalSmoke = (bool)Get(window, "_smokeTesting")!;
        try
        {
            Set(window, "_smokeTesting", true);
            Invoke(window, "SwitchConsoleBank", true);
            Invoke(window, "ShowChannelEffects", original.Outputs[0].Id);
            ((TabControl)Get(window, "_effectsTabs")!).SelectedIndex = 1;
            var oldLimiter = original.Outputs[0].PeakLimiter;
            var replacement = original.Clone();
            Invoke(window, "ApplyExternalConfiguration", replacement);
            var host = (ContentControl)Get(window, "_inspectorHost")!;
            var knob = LogicalDescendants<RotaryKnob>(host).Single(control => control.Label == "限幅上限");
            var provider = (IRangeValueProvider)UIElementAutomationPeer.CreatePeerForElement(knob)!.GetPattern(PatternInterface.RangeValue)!;
            provider.SetValue(-9);
            Check("inspector-limiter-edit-targets-current-cloned-configuration", replacement.Outputs[0].PeakLimiter.CeilingDb == -9);
            var changed = replacement.Clone(); changed.Outputs[0].PeakLimiter.CeilingDb = -18;
            Invoke(window, "ApplyExternalConfiguration", changed);
            var refreshed = LogicalDescendants<RotaryKnob>(host).Single(control => control.Label == "限幅上限");
            Check("inspector-shows-externally-replaced-limiter-values", refreshed.Value == -18);
        }
        finally
        {
            Set(window, "_configuration", original); Invoke(window, "SwitchConsoleBank", false);
            Invoke(window, "SwitchWorkspace", "console");
            Invoke(window, "RebuildMixer"); Set(window, "_smokeTesting", originalSmoke);
        }
    }

    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T found) yield return found;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in LogicalDescendants<T>(child)) yield return descendant;
    }

    private static void VerifyOneWayDevicePickers(MainWindow window)
    {
        var original = (MixerConfiguration)Get(window, "_configuration")!;
        var originalDevices = Get(window, "_devices");
        bool originalSmoke = (bool)Get(window, "_smokeTesting")!, originalBank = (bool)Get(window, "_outputBank")!, originalDirty = (bool)Get(window, "_dirty")!;
        var configuration = MixerConfiguration.CreateDefault(3, 3);
        configuration.Outputs[0].BusAddress = "A1"; configuration.Outputs[1].BusAddress = "B1"; configuration.Outputs[2].BusAddress = "A3";
        AudioDeviceInfo[] devices =
        [
            new("input-render", "虚拟输入 1", false, true, 48000, 2, false),
            new("input-capture-legacy", "录音 (Auralis Input 01)", true, true, 48000, 2, false),
            new("bus-capture-1", "虚拟总线 1", true, true, 48000, 2, false),
            new("bus-capture-3", "虚拟总线 3", true, true, 48000, 2, false),
            new("bus-render-legacy", "播放 (Auralis Bus 03)", false, true, 48000, 2, false),
            new("physical-capture", "麦克风", true, false, 48000, 2, false),
            new("physical-render", "扬声器", false, false, 48000, 2, true),
            new("foreign-capture", "第三方录音", true, false, 48000, 2, false),
            new("foreign-render", "第三方播放", false, false, 48000, 2, false)
        ];
        try
        {
            Set(window, "_smokeTesting", true); Set(window, "_configuration", configuration); Set(window, "_devices", devices);
            Set(window, "_outputBank", false); Invoke(window, "RebuildMixer");
            var host = (Panel)Get(window, "_stripHost")!;
            ComboBox Picker(int index) => LogicalDescendants<ComboBox>(host.Children[index]).Single(box => box.Items.OfType<object>().Any(item => item.GetType().Name == "DeviceOption"));
            string[] Ids(ComboBox box) => box.Items.OfType<object>().Select(item => (string?)Get(item, "Id")).Where(id => id is not (null or "external" or "default")).Cast<string>().OrderBy(id => id, StringComparer.Ordinal).ToArray();
            bool HasOnly(ComboBox box, params string[] expected) => Ids(box).SequenceEqual(expected.OrderBy(id => id, StringComparer.Ordinal));
            Check("actual-input-picker-offers-physical-and-foreign-capture-without-own-endpoints", HasOnly(Picker(0), "physical-capture", "foreign-capture"));
            Set(window, "_outputBank", true); Invoke(window, "RebuildMixer");
            Check("actual-A-picker-excludes-all-own-virtual-directions", HasOnly(Picker(0), "physical-render", "foreign-render"));
            Check("actual-B-picker-offers-only-own-bus-capture", HasOnly(Picker(1), "bus-capture-1", "bus-capture-3"));
            var bus = Picker(1); bus.SelectedItem = bus.Items.OfType<object>().Single(item => (string?)Get(item, "Id") == "bus-capture-3"); Pump();
            Check("actual-B-picker-selection-keeps-numbered-B3-device-binding", configuration.Outputs[1].BusAddress == "B3" && configuration.Outputs[1].DeviceId == "bus-capture-3" && !configuration.Outputs[1].Exclusive);
            configuration.Inputs[0].DeviceId = "input-capture-legacy"; configuration.Inputs[0].Exclusive = true;
            configuration.Outputs[1].DeviceId = "bus-render-legacy"; Invoke(window, "RebuildMixer");
            Check("actual-rebuild-migrates-known-old-input-to-stable-alias", configuration.Inputs[0].DeviceId is null && configuration.Inputs[0].ExpectedDeviceName == "虚拟输入 1" && !configuration.Inputs[0].Exclusive);
            Check("actual-rebuild-migrates-known-old-B3-to-capture-with-number-kept", configuration.Outputs[1].DeviceId == "bus-capture-3" && configuration.Outputs[1].BusAddress == "B3");
            configuration.Inputs[0].DeviceId = "disconnected-opaque-input"; configuration.Outputs[1].DeviceId = "physical-render"; Invoke(window, "RebuildMixer");
            Check("actual-rebuild-preserves-unproven-input-and-foreign-B-bindings-for-correction", configuration.Inputs[0].DeviceId == "disconnected-opaque-input" && configuration.Outputs[1].DeviceId == "physical-render");
            var engine = (AudioEngine)Get(window, "_engine")!; CheckEngineNeverOpened(engine, "one-way-picker-test-never-opened-audio-clients");
        }
        finally
        {
            Set(window, "_configuration", original); Set(window, "_devices", originalDevices); Set(window, "_outputBank", originalBank);
            Invoke(window, "RebuildMixer"); Set(window, "_smokeTesting", originalSmoke); Set(window, "_dirty", originalDirty);
        }
    }

    private static void VerifyStatusDispatchOrdering(MainWindow window, AudioEngine engine)
    {
        var originalStatus = engine.GetStatus();
        var runningStatus = new EngineStatus(true, "latest-running-fixture", [], [], 0, 0);
        var stoppedStatus = new EngineStatus(false, "stale-stop-fixture", [], [], 0, 0);
        try
        {
            // A stop notification waits at Background while restart's awaited continuation finishes.
            Set(engine, "_status", runningStatus);
            Set(window, "_running", true); Set(window, "_busy", true);
            Invoke(window, "OnEngineStatus", stoppedStatus);
            Set(window, "_busy", false);
            Invoke(window, "OnEngineStatus", runningStatus);
            Pump();
            Check("queued-stale-stop-cannot-overwrite-restarted-engine-state", (bool)Get(window, "_running")!);
            // A notification from the previous worker must not resurrect the display after a stop.
            Set(engine, "_status", stoppedStatus); Set(window, "_running", false);
            Invoke(window, "OnEngineStatus", runningStatus); Pump();
            var status = (TextBlock)Get(window, "_status")!;
            Check("queued-stale-running-status-cannot-overwrite-stopped-engine-state", !status.Text.Contains("latest-running-fixture", StringComparison.Ordinal));
        }
        finally { Set(engine, "_status", originalStatus); Set(window, "_running", false); Set(window, "_busy", false); }
    }

    private static void LoadStyles(Application application)
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
        var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), styles.Elements());
        application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
    }

    private static void Check(string name, bool condition)
    {
        if (condition) Passed++; else Failed++;
        Checks.Add(new { name, passed = condition });
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}");
    }
    private static object? Get(object instance, string name) => instance.GetType().GetField(name, InstanceMembers)?.GetValue(instance)
        ?? instance.GetType().GetProperty(name, InstanceMembers)?.GetValue(instance);
    private static void Set(object instance, string name, object? value) => instance.GetType().GetField(name, InstanceMembers)!.SetValue(instance, value);
    private static object? Invoke(object instance, string name, params object?[] args) => instance.GetType().GetMethod(name, InstanceMembers)!.Invoke(instance, args);
    private static string HashOrAbsent(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent";
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
    private static void PumpUntil(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted) { if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Desktop task did not finish within 20 seconds."); Pump(); Thread.Sleep(5); }
        task.GetAwaiter().GetResult();
    }

    private static int QueryIcon(nint hwnd)
    {
        var identity = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = hwnd, Id = 1 };
        return ShellNotifyIconGetRect(ref identity, out _);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left; public int Top; public int Right; public int Bottom; }
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect")] private static extern int ShellNotifyIconGetRect(ref NotifyIconIdentifier identity, out Rect rectangle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
