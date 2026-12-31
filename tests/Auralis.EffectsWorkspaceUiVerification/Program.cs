using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    [STAThread]
    private static int Main(string[] args)
    {
        MainWindow? window = null;
        string directory = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/effects-workspace-ui-verification");
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string? before = Hash(profile);
        Directory.CreateDirectory(directory);
        try
        {
            var app = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            window = new MainWindow(); Call(window, "BeginSmokeTesting"); Call(window, "ConfigureSmokeChannels", 3, 3);
            var config = Config(window); AudioEffectDefaults.DisableAll(config);
            Set(window, "_devices", new AudioDeviceInfo[] { new("fixture-microphone", "测试麦克风", true, false, 48000, 2, true), new("fixture-speaker", "测试扬声器", false, false, 48000, 2, true) });
            Call(window, "RebuildMixer"); window.VerifyStartup();
            Check(window.Width <= 700, "Three-channel console adapts to a compact window without reserving the old processing sidebar");
            Check(!Tree((DependencyObject)window.Content).Any(item => item.GetType().Name is "ProcessingInspector" or "EasyProcessingWorkspace"), "Mixing workspace contains no processing sidebar or sound-effect editors");
            window.SaveSnapshot(Path.Combine(directory, "01-console-three-channels.png"));
            foreach (int width in new[] { 640, 900 })
            {
                window.Width = width; window.Height = 880; Call(window, "ArrangeSmokeSurface");
                var surface = (FrameworkElement)window.Content;
                var status = (TextBlock)Field(window, "_status")!; var restart = (Button)Field(window, "_startButton")!; var refresh = (Button)Field(window, "_refreshButton")!;
                Check(status.Visibility == Visibility.Visible && status.ActualWidth >= 100 && Bounds(status, surface).Right <= width, $"Engine status remains readable at {width}px");
                Check(Bounds(restart, surface).Left >= 0 && Bounds(refresh, surface).Right <= width && restart.ActualWidth > 50 && refresh.ActualWidth > 40, $"Restart and device refresh remain visible at {width}px");
            }
            string untouched = JsonSerializer.Serialize(config);
            Call(window, "ShowChannelEffects", "in-2"); Call(window, "ArrangeSmokeSurface");
            var tabs = (TabControl)Field(window, "_effectsTabs")!;
            Check(tabs.Items.Cast<TabItem>().Select(tab => tab.Header!.ToString()).SequenceEqual(new[] { "简单调节", "高级参数", "混响与延时" }), "Sound effects have an independent parent workspace with three clear child tabs");
            Check(tabs.SelectedIndex == 0 && Tree((DependencyObject)window.Content).Any(item => item.GetType().Name == "EasyProcessingWorkspace"), "Opening sound effects defaults to simple controls for the selected channel");
            Check(Field(window, "_effectsChannelId") as string == "in-2" && !(bool)Field(window, "_outputBank")!, "Strip shortcut selects the intended effect channel without changing the mixer bank");
            Check(((ContentControl)Field(window, "_inspectorHost")!).Content is null && Field(window, "_auxiliaryEffectsWorkspace") is null, "Advanced and auxiliary editors are created only when their child tabs are opened");
            Check(JsonSerializer.Serialize(config) == untouched, "Opening or browsing the effect workspace does not change or enable any processing");
            window.Width = 1000; window.Height = 900; window.SaveSnapshot(Path.Combine(directory, "02-effects-simple-1000.png"));
            window.Width = 640; window.SaveSnapshot(Path.Combine(directory, "03-effects-simple-640.png"));
            var page = (DependencyObject)Field(window, "_effectsRoot")!;
            var compressor = Find<ToggleButton>(page, "effect-compressor-power"); compressor.IsChecked = true;
            Check(config.Inputs[1].Processing.Compressor.Enabled && !config.Inputs[0].Processing.Compressor.Enabled, "A simple power switch modifies only the selected channel");
            var amount = Find<Slider>(page, "effect-compressor-amount"); amount.Value = 78;
            Check(config.Inputs[1].Processing.Compressor.Ratio > 4 && ReferenceEquals(amount, Find<Slider>(page, "effect-compressor-amount")), "Dragging a simple amount control changes live parameters without rebuilding the active control");
            var replacement = config.Clone(); replacement.Inputs[1].Processing.Compressor.Ratio = 2;
            Call(window, "ApplyExternalConfiguration", replacement); config = Config(window);
            var replacedAmount = Find<Slider>(page, "effect-compressor-amount"); replacedAmount.Value = 60;
            Check(!ReferenceEquals(replacedAmount, amount) && Math.Abs(config.Inputs[1].Processing.Compressor.Ratio - 4) < .01, "Replacing a profile binds the simple controls to the current processing object");
            double preserved = config.Inputs[1].Processing.NoiseReduction.ReductionDb;
            Check(!config.Inputs[1].Processing.NoiseReduction.Enabled && preserved == replacement.Inputs[1].Processing.NoiseReduction.ReductionDb, "Unedited modules retain their parameter values and remain disabled");
            string beforeAdvanced = JsonSerializer.Serialize(config); tabs.SelectedIndex = 1; Call(window, "ArrangeSmokeSurface");
            Check(((ContentControl)Field(window, "_inspectorHost")!).Content?.GetType().Name == "ProcessingInspector", "All professional parameters remain reachable through the advanced child tab");
            Check(JsonSerializer.Serialize(config) == beforeAdvanced, "Opening advanced parameters does not enable effects or rewrite parameter values");
            window.Width = 1000; window.SaveSnapshot(Path.Combine(directory, "04-effects-advanced-1000.png"));
            tabs.SelectedIndex = 0;
            var bank = (ComboBox)Field(window, "_effectsBankChoice")!; bank.SelectedIndex = 1;
            Check(Field(window, "_effectsChannelId") as string == "out-1", "Output effects are selected independently from input effects");
            config = Config(window); var protectedReplacement = config.Clone(); protectedReplacement.Outputs[0].Limiter = !config.Outputs[0].Limiter;
            Call(window, "ApplyExternalConfiguration", protectedReplacement); config = Config(window);
            Check(Find<ToggleButton>(page, "effect-protection-power").IsChecked == config.Outputs[0].Limiter, "External changes to the output protection flag refresh its simple switch");
            tabs.SelectedIndex = 2; Call(window, "ArrangeSmokeSurface");
            Check(Field(window, "_auxiliaryEffectsWorkspace") is not null, "Reverb and delay remain available on their own child tab");
            var wet = Find<Slider>(page, "fx-1 音效音量"); wet.Value = 35;
            Call(window, "RefreshEffectsWorkspace", false);
            Check(ReferenceEquals(wet, Find<Slider>(page, "fx-1 音效音量")) && !config.Effects[0].Enabled, "Auxiliary slider edits remain disabled and retain the active control through refresh");
            window.Width = 1000; window.SaveSnapshot(Path.Combine(directory, "05-effects-auxiliary-1000.png"));
            window.Width = 640; window.SaveSnapshot(Path.Combine(directory, "06-effects-auxiliary-640.png"));
            var disable = Find<Button>(page, "关闭全部音效"); disable.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!config.Inputs[1].Processing.Compressor.Enabled && !config.Outputs[0].Limiter && config.Effects.All(effect => !effect.Enabled), "Only the explicit disable-all action turns off effects across channels and auxiliary processors");
            Call(window, "SwitchWorkspace", "console"); Call(window, "ArrangeSmokeSurface");
            Check(!Tree((DependencyObject)window.Content).Any(item => item.GetType().Name is "ProcessingInspector" or "EasyProcessingWorkspace"), "Returning to mixing keeps the effect editors out of the console");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Effect UI acceptance never starts or requests an audio engine");
            window.DisposeForSmokeTest(); window = null;
            Check(Hash(profile) == before, "The real user profile remains byte-for-byte unchanged");
            File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, openedAudioEndpoints = false, syntheticFixture = true, profileUnchanged = true }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Effects workspace UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString(), profileUnchanged = Hash(profile) == before })); return 1; }
        finally { window?.DisposeForSmokeTest(); }
    }
    private static void Check(bool valid, string description) { if (!valid) throw new InvalidOperationException(description); Passed.Add(description); Console.WriteLine("PASS " + description); }
    private static MixerConfiguration Config(MainWindow window) => (MixerConfiguration)Field(window, "_configuration")!;
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string method, params object?[] args) => typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Rect Bounds(FrameworkElement item, FrameworkElement root) => new(item.TranslatePoint(new Point(), root), new Size(item.ActualWidth, item.ActualHeight));
    private static T Find<T>(DependencyObject page, string name) where T : DependencyObject => Tree(page).OfType<T>().Single(item => AutomationProperties.GetName(item) == name);
    private static IEnumerable<DependencyObject> Tree(DependencyObject parent) { yield return parent; foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>()) foreach (var item in Tree(child)) yield return item; }
}
