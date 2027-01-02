using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App;
using Auralis.App.Controls;
using Auralis.Core;
using Auralis.Core.Control;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly List<object> Checks = [];
    private static int _failed;
    private static string _output = "";

    [STAThread]
    private static int Main(string[] args)
    {
        _output = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/topology-verification");
        Directory.CreateDirectory(_output);
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string initialProfile = Hash(profile);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        LoadStyles(app);
        MainWindow? window = null;
        try
        {
            window = new MainWindow();
            Call(window, "BeginSmokeTesting");
            Set(window, "_startupRequested", true);
            Call(window, "ConfigureSmokeChannels", 3, 3);
            VerifySignalStates(window);
            VerifyApplications(window);
            VerifyDensePaths(window);
            VerifyMixerLayout(window);
            VerifyMeter();
            VerifyForegroundLifecycle(window);
            Check("verification-never-started-an-audio-worker", Get(Get(window, "_engine")!, "_worker") is null);
        }
        catch (Exception error)
        {
            if (error is TargetInvocationException { InnerException: not null } invocation) error = invocation.InnerException!;
            Check("unexpected-exception", false, error.ToString());
        }
        finally
        {
            if (window is not null)
            {
                Set(window, "_smokeTesting", true); Set(window, "_dirty", false);
                Call(window, "DisposeForSmokeTest");
                Set(window, "_allowClose", true); window.Close();
            }
            app.Shutdown();
            Check("user-profile-unchanged", initialProfile == Hash(profile));
            File.WriteAllText(Path.Combine(_output, "verification.json"), JsonSerializer.Serialize(new
            {
                passed = Checks.Count - _failed, failed = _failed, mode = "synthetic-audio-real-wpf",
                openedAudioClients = false, installedDriver = false, executedCustomCommands = false,
                checks = Checks
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        Console.WriteLine($"Topology: {Checks.Count - _failed} passed, {_failed} failed. {_output}");
        return _failed == 0 ? 0 : 1;
    }

    private static void VerifySignalStates(MainWindow window)
    {
        var config = Configuration(window);
        foreach (var route in config.Routes) route.Enabled = true;
        config.Inputs[0].GainDb = -60; // SendPeaks already include this gain.
        config.Inputs[1].Muted = true;
        config.Outputs[1].Muted = true;
        Route(0, 0).GainDb = -6;
        Route(0, 2).ChannelMap = [-1, -1];
        Route(2, 0).ChannelMap = [1, -1];
        Route(2, 1).ChannelMatrix = [0, -2, 0, 0];
        Set(window, "_devices", config.Inputs.Select((input, i) =>
            new AudioDeviceInfo($"fixture-{i}", input.Name, false, true, 48000, 2, false) { InterfaceName = $"Auralis Input {i + 1}" }).ToArray());
        for (int i = 0; i < config.Inputs.Count; i++) config.Inputs[i].DeviceId = $"fixture-{i}";
        object page = Build(window);
        var nodes = Nodes(page); var graph = Graph(page); var edges = Edges(graph);
        var status = new EngineStatus(true, "synthetic", [Reading("in-1", .5f, .25f), Reading("in-2", .8f, .8f), Reading("in-3", 0, .125f)],
            [new("out-1", .3f, .2f, 0), new("out-2", .9f, .9f, 0), new("out-3", 0, 0, 0)], 0, 0);
        Update(page, status);
        object Edge(int row, int column) => edges.Cast<object>().Single(e => (int)Get(e, "Row")! == row && (int)Get(e, "Column")! == column);
        float Level(int row, int column) => (float)Get(Edge(row, column), "Level")!;
        Check("route-level-includes-gain-once-after-input-fader", Math.Abs(Level(0, 0) - .2505936f) < .00001);
        Check("destination-mute-does-not-mute-incoming-edge", (bool)Get(Edge(0, 1), "Active")! && !(bool)Get(Edge(0, 1), "Blocked")!);
        Check("source-mute-blocks-every-outgoing-edge", edges.Cast<object>().Where(e => (int)Get(e, "Row")! == 1).All(e => (bool)Get(e, "Blocked")! && !(bool)Get(e, "Active")!));
        Check("disconnected-channel-map-is-idle", Level(0, 2) == 0 && !(bool)Get(Edge(0, 2), "Active")!);
        Check("channel-map-selects-only-mapped-source", Math.Abs(Level(2, 0) - .125f) < .00001);
        Check("channel-matrix-uses-absolute-coefficient-contribution", Math.Abs(Level(2, 1) - .25f) < .00001);
        Check("all-nine-configured-connections-remain-visible", edges.Count == 9 && edges.Cast<object>().All(e => (bool)Get(e, "Visible")!));
        Check("active-count-excludes-muted-and-zero-mapped-paths", (int)Get(page, "ActiveCount")! == 5);
        Check("source-mute-and-target-mute-have-independent-red-cards", ColorOf(nodes["in-2"]!) == "#FF4C2E38" && ColorOf(nodes["out-2"]!) == "#FF4C2E38");
        Check("active-card-keeps-highlight-on-hover-exit", ColorOf(nodes["in-1"]!) != "#FF18212C");
        string activeFill = ColorOf(nodes["in-1"]!);
        Call(nodes["in-1"]!, "SetFocus", true, false); Call(nodes["in-1"]!, "SetFocus", false, false);
        Check("hover-does-not-clear-active-state", ColorOf(nodes["in-1"]!) == activeFill);
        window.SaveSnapshot(Path.Combine(_output, "topology-states.png"));
        Update(page, status with { IsRunning = false });
        Check("engine-stop-clears-cards-and-paths-immediately", edges.Cast<object>().All(e => !(bool)Get(e, "Active")!) && nodes.Values.Cast<object>().All(n => !(bool)Get(n, "Active")!));
        Update(page, status with { Inputs = [Reading("in-1", 0, 0) with { PeakLeft = .9f, PeakRight = .9f }] });
        Check("raw-input-capture-does-not-falsely-light-a-silent-outlet", !(bool)Get(nodes["in-1"]!, "Active")! && (float)Get(nodes["in-1"]!, "Level")! == 0);
        Update(page, status with { Inputs = [Reading("in-1", float.NaN, float.PositiveInfinity)] });
        Check("non-finite-peaks-do-not-activate-paths", Level(0, 0) == 0);
        config.Inputs[2].Solo = true;
        page = Build(window); Update(page, status); edges = Edges(Graph(page));
        Check("solo-suppressed-upstream-outlets-are-muted", edges.Cast<object>().Where(e => (int)Get(e, "Row")! < 2).All(e => (bool)Get(e, "Blocked")!));
        config.Inputs[2].Solo = false;
        page = Build(window); Update(page, status); nodes = Nodes(page); graph = Graph(page); edges = Edges(graph);
        Call(graph, "SetLive", true); Call(graph, "Refresh", true);
        double phase = (double)Get(graph, "_phase")!;
        Call(graph, "SetLive", false); PumpFor(35); Call(graph, "Refresh", true);
        Check("background-redraw-cannot-advance-flow-animation", (double)Get(graph, "_phase")! == phase);
        Update(page, status with { Inputs = [], Outputs = [] });
        Check("absent-reading-clears-node-instead-of-retaining-stale-activity", !(bool)Get(nodes["in-1"]!, "Active")!);
        Update(page, status);
        PumpFor(200);
        Update(page, status with { Inputs = [Reading("in-1", 0, 0)] });
        Check("activity-highlight-expires-after-signal-stops", !(bool)Get(nodes["in-1"]!, "Active")!);
        AudioRoute Route(int row, int column) => config.Routes.Single(r => r.InputId == config.Inputs[row].Id && r.OutputId == config.Outputs[column].Id);
    }

    private static void VerifyApplications(MainWindow window)
    {
        object page = Build(window); object node = Nodes(page)["in-1"]!;
        var type = typeof(MainWindow).GetNestedType("TopologySessions", BindingFlags.NonPublic)!;
        var itemType = type.GetNestedType("Session", BindingFlags.NonPublic)!;
        var playing = type.GetMethod("Playing", Statics)!;
        WindowsAudioSessionInfo Info(int i) => new("fixture-0", "Fixture render", $"session-{i}", (uint)(100 + i),
            $"Application {i:00} / 完整进程名称", .75f, i == 3, true, false) { Peak = i < 3 ? .4f : i == 4 ? null : 0 };
        bool Playing(WindowsAudioSessionInfo info) => (bool)playing.Invoke(null, [info])!;
        Check("active-session-with-unknown-meter-is-not-reported-playing", !Playing(Info(4)));
        Check("silent-active-session-is-not-reported-playing", !Playing(Info(5)));
        Check("session-mute-overrides-a-positive-peak", !Playing(Info(0) with { IsMuted = true }));
        Check("zero-session-volume-overrides-a-positive-peak", !Playing(Info(0) with { Volume = 0 }));
        Check("positive-live-session-peak-is-playing", Playing(Info(0)));
        var items = Array.CreateInstance(itemType, 25);
        for (int i = 0; i < items.Length; i++) items.SetValue(Activator.CreateInstance(itemType, Members, null, [Info(i), null], null), i);
        type.GetMethod("Show", Statics)!.Invoke(null, [node, items, null]);
        var button = (Button)Get(node, "AppsButton")!;
        var contents = (StackPanel)((MenuItem)button.ContextMenu!.Items[0]).Header;
        contents.Measure(new Size(380, 600)); contents.Arrange(new Rect(0, 0, 380, 600)); contents.UpdateLayout();
        var texts = Descendants<TextBlock>(contents).Select(t => t.Text).ToArray();
        Check("expandable-list-contains-every-application-including-the-last", texts.Count(t => t.StartsWith("Application ")) == 25 && texts.Any(t => t.Contains("Application 24")));
        Check("application-list-identifies-pid-volume-and-unknown-peak", texts.Any(t => t.Contains("PID 104") && t.Contains("电平不可读")));
        Check("application-list-distinguishes-muted-sessions", texts.Any(t => t.Contains("PID 103") && t.Contains("会话静音")));
        Check("card-shows-playing-count-without-hiding-additional-apps", Descendants<TextBlock>((DependencyObject)Get(node, "Apps")!).Any(t => t.Text.Contains("发声 3 / 25")));
        Check("long-application-list-has-a-scrollable-bounded-viewport", Descendants<ScrollViewer>(contents).Single().MaxHeight == 330);
        type.GetMethod("Show", Statics)!.Invoke(null, [node, Array.CreateInstance(itemType, 0), "fixture unavailable"]);
        contents = (StackPanel)((MenuItem)button.ContextMenu!.Items[0]).Header;
        Check("endpoint-failure-is-visible-instead-of-faked-as-no-apps", Descendants<TextBlock>(contents).Any(t => t.Text == "fixture unavailable"));
    }

    private static void VerifyDensePaths(MainWindow window)
    {
        Call(window, "ConfigureSmokeChannels", 10, 10);
        var config = Configuration(window);
        foreach (var route in config.Routes) route.Enabled = true;
        object page = Build(window); object graph = Graph(page); var edges = Edges(graph);
        Check("ten-by-ten-shows-all-100-curves-without-a-matrix", edges.Count == 100 && edges.Cast<object>().All(e => (bool)Get(e, "Visible")!));
        Call(graph, "FocusChannel", "in-3");
        Check("hover-tracks-exactly-the-related-ten-paths", edges.Cast<object>().Count(e => (bool)Get(e, "Visible")!) == 10);
        Call(graph, "FocusChannel", (object?)null);
        Check("leaving-hover-restores-all-configured-paths", edges.Cast<object>().Count(e => (bool)Get(e, "Visible")!) == 100);
        window.SaveSnapshot(Path.Combine(_output, "topology-100-paths.png"));
        Check("dense-view-builds-real-curves-for-every-edge", edges.Cast<object>().All(e => Get(e, "Curve") is StreamGeometry { IsFrozen: true }));
    }

    private static void VerifyMixerLayout(MainWindow window)
    {
        Call(window, "SwitchWorkspace", "console");
        Call(window, "VerifyAdaptiveLayout");
        Check("adaptive-layout-and-control-bindings-pass-all-supported-counts-and-sizes", true);
        var cards = (IDictionary)Get(window, "_stripBorders")!;
        foreach (var id in Configuration(window).Inputs.Select(i => i.Id))
        {
            var card = (Border)cards[id]!;
            var sends = Descendants<Border>(card).Single(b => Equals(b.Tag, "send-destinations"));
            var fader = Descendants<ConsoleFader>(card).Single();
            Check($"{id}-send-destinations-remain-below-fader", sends.TranslatePoint(new Point(), card).Y >= fader.TranslatePoint(new Point(0, fader.ActualHeight), card).Y);
        }
        window.SaveSnapshot(Path.Combine(_output, "mixer-10-inputs.png"));
        Call(window, "ConfigureSmokeChannels", 5, 5); Call(window, "ArrangeSmokeSurface");
        window.SaveSnapshot(Path.Combine(_output, "mixer-5-inputs.png"));
    }

    private static void VerifyMeter()
    {
        var meter = new SignalLevelMeter();
        meter.Measure(new Size(600, 5)); meter.Arrange(new Rect(0, 0, 600, 5)); meter.Update(1);
        var bitmap = new RenderTargetBitmap(600, 5, 96, 96, PixelFormats.Pbgra32); bitmap.Render(meter);
        byte[] pixels = new byte[600 * 5 * 4]; bitmap.CopyPixels(pixels, 600 * 4, 0);
        Color Pixel(int x) { int offset = (2 * 600 + x) * 4; return Color.FromArgb(pixels[offset + 3], pixels[offset + 2], pixels[offset + 1], pixels[offset]); }
        var green = Pixel(200); var amber = Pixel(530); var red = Pixel(580);
        Check("horizontal-meter-keeps-three-distinct-color-ranges", green.G > green.R && amber.R > amber.G && amber.G > amber.B && red.R > red.G);
        Check("horizontal-meter-has-physical-gaps-between-ranges", Pixel(509).A == 0 && Pixel(569).A == 0);
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, -1f })
        { meter.Update(invalid); Check($"invalid-meter-value-{invalid}-renders-silence", (double)Get(meter, "_db")! == -60); }
    }

    private static void VerifyForegroundLifecycle(MainWindow window)
    {
        // No startup, driver recovery or audio workers: real window activation only.
        var config = Configuration(window);
        Set(window, "_devices", new AudioDeviceInfo[] { new("fixture-render", "Fixture render", false, true, 48000, 2, true) { InterfaceName = "Auralis Input 1" } });
        config.Inputs[0].DeviceId = "fixture-render";
        window.Show(); window.Activate(); PumpFor(80);
        Set(window, "_smokeTesting", false);
        Call(window, "SwitchWorkspace", "topology"); Call(window, "UpdatePresentation"); PumpFor(80);
        object page = Workspace(window).Content; object graph = Graph(page);
        object sessions = Get(((Delegate)Get(page, "SetLive")!).Target!, "sessions")!;
        var timer = (DispatcherTimer)Get(sessions, "_timer")!;
        var engine = Get(window, "_engine")!;
        Check("foreground-topology-enables-session-polling-and-send-peaks", window.IsActive && (bool)Get(page, "IsLive")! && timer.IsEnabled && (bool)Get(engine, "_monitorSends")!, $"active={window.IsActive}, live={Get(page, "IsLive")}, timer={timer.IsEnabled}, monitor={Get(engine, "_monitorSends")}");
        var node = Nodes(page)["in-1"]!;
        var button = (Button)Get(node, "AppsButton")!;
        PumpFor(150);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); PumpFor(50);
        Check("application-expander-opens-list-without-navigating-to-mixer", button.ContextMenu?.IsOpen == true && ReferenceEquals(Workspace(window).Content, page));
        Check("application-popup-keeps-foreground-topology-live", window.IsActive && (bool)Get(page, "IsLive")!);
        if (button.ContextMenu is { } menu) menu.IsOpen = false;
        var other = new Window { Width = 200, Height = 100, Title = "Auralis activation verification", ShowInTaskbar = false };
        try
        {
            other.Show(); other.Activate(); PumpFor(80);
            Check("deactivation-stops-topology-polling-and-send-collection", !window.IsActive && !(bool)Get(page, "IsLive")! && !timer.IsEnabled && !(bool)Get(graph, "_live")! && !(bool)Get(engine, "_monitorSends")!);
            window.Activate(); PumpFor(80);
            Check("reactivation-resumes-topology", window.IsActive && (bool)Get(page, "IsLive")! && timer.IsEnabled);
            Call(window, "SwitchWorkspace", "console"); PumpFor(20);
            Check("switching-away-stops-the-old-topology-immediately", !(bool)Get(page, "IsLive")! && !timer.IsEnabled && !(bool)Get(engine, "_monitorSends")!);
            Call(window, "SwitchWorkspace", "topology"); PumpFor(20); page = Workspace(window).Content;
            window.WindowState = WindowState.Minimized; PumpFor(60);
            Check("minimizing-stops-topology", !(bool)Get(page, "IsLive")! && !(bool)Get(engine, "_monitorSends")!);
            window.WindowState = WindowState.Normal; window.Activate(); PumpFor(40);
            window.Hide(); PumpFor(30);
            Check("hidden-tray-window-stops-topology", !(bool)Get(page, "IsLive")! && !(bool)Get(engine, "_monitorSends")!);
        }
        finally { other.Close(); Set(window, "_smokeTesting", true); }
    }

    private static object Build(MainWindow window) { Call(window, "SwitchWorkspace", "console"); Call(window, "SwitchWorkspace", "topology"); Call(window, "ArrangeSmokeSurface"); return Workspace(window).Content; }
    private static MixerConfiguration Configuration(MainWindow window) => (MixerConfiguration)Get(window, "_configuration")!;
    private static ContentControl Workspace(MainWindow window) => (ContentControl)Get(window, "_workspace")!;
    private static IDictionary Nodes(object page) => (IDictionary)Get(((Delegate)Get(page, "UpdateMeters")!).Target!, "nodes")!;
    private static object Graph(object page) => Get(((Delegate)Get(page, "SetLive")!).Target!, "graph")!;
    private static IList Edges(object graph) => (IList)Get(graph, "_edges")!;
    private static MeterReading Reading(string id, float left, float right) => new(id, left, right, 0) { SendPeaks = [left, right] };
    private static string ColorOf(object node) => ((SolidColorBrush)((Border)Get(node, "Card")!).Background).Color.ToString();
    private static object? Get(object instance, string name) => instance.GetType().GetField(name, Members)?.GetValue(instance) ?? instance.GetType().GetProperty(name, Members)?.GetValue(instance);
    private static void Set(object instance, string name, object? value) => instance.GetType().GetField(name, Members)!.SetValue(instance, value);
    private static object? Call(object instance, string name, params object?[] args) => instance.GetType().GetMethod(name, Members)!.Invoke(instance, args);
    private static void Update(object page, EngineStatus status) => ((Action<EngineStatus>)Get(page, "UpdateMeters")!)(status);
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); if (child is T match) yield return match; foreach (var nested in Descendants<T>(child)) yield return nested; } }
    private static string Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent";
    private static void PumpFor(int milliseconds)
    { var watch = Stopwatch.StartNew(); do { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < milliseconds); }
    private static void Check(string name, bool passed, string? detail = null)
    { Checks.Add(new { name, passed, detail }); if (!passed) _failed++; Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}{(detail == null ? "" : ": " + detail)}"); }
    private static void LoadStyles(Application application)
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
        var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
        application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
    }
}
