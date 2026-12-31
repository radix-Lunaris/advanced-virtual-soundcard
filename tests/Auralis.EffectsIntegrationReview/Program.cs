using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    private static readonly List<object> Layouts = [];
    private static long _blocks;
    private static long _sampleBits;
    private static int _starts;
    [STAThread]
    private static int Main(string[] args)
    {
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/effects-integration-independent.json");
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string? before = Hash(profile); MainWindow? window = null; AudioEngine? engine = null;
        try
        {
            var app = new Application();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            window = new MainWindow(); Call(window, "BeginSmokeTesting");
            var config = MixerConfiguration.CreateDefault(1, 1);
            config.Inputs[0].DeviceId = "external"; config.Inputs[0].ExpectedDeviceName = null;
            config.Outputs[0].DeviceId = "external"; config.Outputs[0].Exclusive = false;
            config.Inputs[0].Processing.Compressor.Enabled = true; config.Inputs[0].Processing.Compressor.Ratio = 7.25f;
            config.Outputs[0].PeakLimiter.Enabled = true; config.Outputs[0].PeakLimiter.CeilingDb = -8.75f; config.Outputs[0].Limiter = true;
            string initial = JsonSerializer.Serialize(config);
            Set(window, "_configuration", config); Set(window, "_devices", Array.Empty<AudioDeviceInfo>()); Call(window, "RebuildMixer");
            Arrange(window, 640);
            Check(!All((DependencyObject)window.Content).Any(item => item.GetType().Name == "ProcessingInspector"), "Console contains no processing inspector or effects sidebar");
            Call(window, "ShowChannelEffects", "in-1"); Arrange(window, 640);
            var tabs = (TabControl)Field(window, "_effectsTabs")!;
            Check(tabs.Items.Cast<TabItem>().Select(tab => tab.Header?.ToString()).SequenceEqual(["简单调节", "高级参数", "混响与延时"]), "Independent effects workspace exposes simple, advanced, and auxiliary subtabs");
            Check(JsonSerializer.Serialize(config) == initial, "Opening effects preserves explicitly saved enabled states and all precise parameters");
            Check(Find<ToggleButton>(Simple(window), "effect-compressor-power").IsChecked == true, "Saved enabled compressor is reflected in the simple controls");
            tabs.SelectedIndex = 1; Arrange(window, 640);
            var inspector = ((ContentControl)Field(window, "_inspectorHost")!).Content as DependencyObject;
            Check(inspector is not null && inspector.GetType().Name == "ProcessingInspector", "Professional processing editor remains reachable from the advanced subtab");
            string[] expected = ["参数均衡", "压缩器", "五段动态", "噪声门 / 扩展", "齿音抑制", "底噪抑制", "扬声器空间定位", "逐声道校准"];
            var labels = Logical(inspector!).OfType<TextBlock>().Select(label => label.Text).ToHashSet();
            Check(expected.All(labels.Contains), "Advanced tab retains the existing professional processor sections");
            tabs.SelectedIndex = 2; Arrange(window, 640);
            Check(((TabItem)tabs.Items[2]).Content?.GetType().Name == "EffectsWorkspace", "Reverb and delay editor is accessible within the effects workspace");
            Check(JsonSerializer.Serialize(config) == initial, "Visiting all effects subtabs does not enable, disable, or rewrite saved effects");
            Call(window, "ShowChannelEffects", "out-1"); Arrange(window, 640);
            Check(Find<ToggleButton>(Simple(window), "effect-limiter-power").IsChecked == true && config.Outputs[0].PeakLimiter.CeilingDb == -8.75f, "Output selection preserves and displays its explicit limiter state");
            Check(Find<ToggleButton>(Simple(window), "effect-protection-power").IsChecked == true, "Saved output peak protection is displayed without changing its state");
            var protectionOnly = config.Clone(); protectionOnly.Outputs[0].Limiter = false; Call(window, "ApplyExternalConfiguration", protectionOnly); config = protectionOnly; Arrange(window, 640);
            Check(Find<ToggleButton>(Simple(window), "effect-protection-power").IsChecked == false, "Flag-only external protection change refreshes the power control even when processor references are reused");
            Call(window, "ShowChannelEffects", "in-1"); Arrange(window, 640);
            Find<ToggleButton>(Simple(window), "effect-compressor-power").IsChecked = false;
            config.Outputs[0].PeakLimiter.Enabled = false; config.Outputs[0].Limiter = false;
            var strength = Find<Slider>(Simple(window), "effect-compressor-amount"); strength.Value = 0; strength.Value = 100;
            Check(!config.Inputs[0].Processing.Compressor.Enabled && config.Inputs[0].Processing.Compressor.Ratio == 6 && config.Inputs[0].Processing.Compressor.ThresholdDb == -36, "Simple strength writes real compressor parameters while leaving its power off");
            engine = (AudioEngine)Field(window, "_engine")!;
            engine.ConfigurationValidating += ValidateSoftwareOnly; engine.InputsPreparing += Supply; engine.OutputsProcessed += Observe;
            Set(window, "_softwareEngineSmokeTesting", true);
            Pump((Task)Call(window, "StartEngineOnLaunchAsync")!);
            Signal(value => Math.Abs(value - .2) < .00005, "External-only software worker starts with dry samples preserved");
            int starts = _starts;
            Find<ToggleButton>(Simple(window), "effect-compressor-power").IsChecked = true;
            Pump((Task)Call(window, "WaitForPendingConfigurationAsync")!);
            Signal(value => value > .001 && value < .07, "Explicit simple power toggle reaches the running DSP compressor and reduces the actual samples");
            Check(_starts == starts && engine.GetConfiguration()!.Inputs[0].Processing.Compressor.Enabled, "Effect power hot-applies without reopening the software worker");
            var retired = config.Inputs[0].Processing;
            var replacement = config.Clone(); replacement.Inputs[0].Processing.Compressor.Ratio = 2;
            Call(window, "ApplyExternalConfiguration", replacement); Pump((Task)Call(window, "WaitForPendingConfigurationAsync")!); Arrange(window, 640);
            strength = Find<Slider>(Simple(window), "effect-compressor-amount"); strength.Value = 25;
            Pump((Task)Call(window, "WaitForPendingConfigurationAsync")!);
            Check(replacement.Inputs[0].Processing.Compressor.Ratio == 2.25f && retired.Compressor.Ratio == 6, "After imported configuration replacement, simple sliders edit only the current processing model");
            Check(engine.GetConfiguration()!.Inputs[0].Processing.Compressor.Ratio == 2.25f && ((MixerConfiguration)Field(window, "_lastAppliedConfiguration")!).Inputs[0].Processing.Compressor.Ratio == 2.25f && _starts == starts, "Current clone edit reaches both running engine and last-applied snapshot without reconnect");
            Find<ToggleButton>(Simple(window), "effect-compressor-power").IsChecked = false; Pump((Task)Call(window, "WaitForPendingConfigurationAsync")!);
            Signal(value => Math.Abs(value - .2) < .00005, "Bypassing the effect restores the actual dry samples without manual restart");
            foreach (int width in new[] { 640, 900 }) VerifyLayout(window, width, report);
            Pump((Task)Call(window, "StopEngineByRequestAsync")!); Set(window, "_softwareEngineSmokeTesting", false);
            Check(!window.IsVisible && !(bool)Field(window, "_startupRequested")! && !engine.GetStatus().IsRunning, "Window stayed hidden, Loaded never started it, and software worker stopped cleanly");
            window.DisposeForSmokeTest(); window = null;
            Check(Hash(profile) == before, "Real user profile bytes remain unchanged");
            Write(new { passed = Passed.Count, failed = 0, checks = Passed, layouts = Layouts, softwareWorkerStarts = _starts, softwareBlocks = Interlocked.Read(ref _blocks), openedAudioEndpoints = false, displayedWindow = false, profileUnchanged = true });
            Console.WriteLine($"Independent effects integration: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); Write(new { passed = Passed.Count, failed = 1, checks = Passed, error = error.ToString(), profileUnchanged = Hash(profile) == before }); return 1; }
        finally { if (window is not null) { if (engine is not null) Pump(engine.StopAsync()); window.DisposeForSmokeTest(); } }
        void Write(object data) { Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })); }
    }
    private static void ValidateSoftwareOnly(MixerConfiguration config)
    {
        if (config.Inputs.Any(input => input.DeviceId != "external") || config.Outputs.Any(output => output.DeviceId != "external") || config.Network.Enabled) throw new InvalidOperationException("Independent fixture refuses all real audio and network devices before worker creation.");
        Interlocked.Increment(ref _starts);
    }
    private static void Supply(IReadOnlyDictionary<string, float[]> buffers, int frames) => buffers["in-1"].AsSpan(0, frames * 2).Fill(.2f);
    private static void Observe(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        if (frames < 1) return; double sum = 0; var buffer = buffers["out-1"]; for (int i = 0; i < frames * 2; i++) sum += buffer[i] * buffer[i];
        Interlocked.Exchange(ref _sampleBits, BitConverter.DoubleToInt64Bits(Math.Sqrt(sum / (frames * 2)))); Interlocked.Increment(ref _blocks);
    }
    private static void Signal(Func<double, bool> matches, string description)
    {
        long before = Interlocked.Read(ref _blocks); var end = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.Read(ref _blocks) <= before || !matches(BitConverter.Int64BitsToDouble(Interlocked.Read(ref _sampleBits))))
        { if (DateTime.UtcNow > end) throw new InvalidOperationException(description + "; actual RMS " + BitConverter.Int64BitsToDouble(Interlocked.Read(ref _sampleBits))); Pump(Task.Delay(10)); }
        Check(true, description);
    }
    private static void VerifyLayout(MainWindow window, int width, string report)
    {
        Arrange(window, width); var root = (FrameworkElement)window.Content;
        foreach (string name in new[] { "_startButton", "_refreshButton", "_bufferChoice", "_status", "_formatReadout", "_effectsBankChoice", "_effectsChannelChoice" })
        {
            var control = (FrameworkElement)Field(window, name)!; var bounds = control.TransformToAncestor(root).TransformBounds(new Rect(0, 0, control.ActualWidth, control.ActualHeight));
            Check(control.Visibility == Visibility.Visible && control.ActualWidth > 10 && bounds.Left >= -.5 && bounds.Right <= width + .5 && bounds.Bottom <= root.ActualHeight + .5, $"{width} DIP: {name} remains visible inside the client area");
        }
        var disable = Find<Button>(root, "关闭全部音效"); var d = disable.TransformToAncestor(root).TransformBounds(new Rect(0, 0, disable.ActualWidth, disable.ActualHeight));
        Check(d.Left >= 62 && d.Right <= width + .5, $"{width} DIP: all-effects bypass button fits beside its heading");
        var simple = (ScrollViewer)Simple(window); Check(simple.ScrollableWidth < .5, $"{width} DIP: simple effect cards require no horizontal scrolling");
        string snapshot = Path.Combine(Path.GetDirectoryName(report)!, $"effects-integration-{width}.png"); Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        var bitmap = new RenderTargetBitmap(width, 850, 96, 96, PixelFormats.Pbgra32); bitmap.Render(root); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var stream = File.Create(snapshot)) encoder.Save(stream);
        Layouts.Add(new { width, height = 850, screenshot = snapshot });
    }
    private static void Arrange(MainWindow window, int width) { window.Width = width; window.Height = 850; var content = (FrameworkElement)window.Content; content.Measure(new Size(width, 850)); content.Arrange(new Rect(0, 0, width, 850)); content.UpdateLayout(); Call(window, "UpdateStripWidths"); content.UpdateLayout(); }
    private static DependencyObject Simple(MainWindow window) => (DependencyObject)((TabItem)Field(window, "_effectsSimpleTab")!).Content;
    private static void Pump(Task task) { if (!task.IsCompleted) { var frame = new DispatcherFrame(); var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background, (_, _) => { if (task.IsCompleted) frame.Continue = false; }, Dispatcher.CurrentDispatcher); timer.Start(); Dispatcher.PushFrame(frame); timer.Stop(); } task.GetAwaiter().GetResult(); }
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); }
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object? value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static T Find<T>(DependencyObject parent, string name) where T : DependencyObject => All(parent).OfType<T>().Single(item => AutomationProperties.GetName(item) == name);
    private static IEnumerable<DependencyObject> All(DependencyObject parent) { yield return parent; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) foreach (var child in All(VisualTreeHelper.GetChild(parent, i))) yield return child; }
    private static IEnumerable<DependencyObject> Logical(DependencyObject parent) { yield return parent; foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>()) foreach (var descendant in Logical(child)) yield return descendant; }
}
