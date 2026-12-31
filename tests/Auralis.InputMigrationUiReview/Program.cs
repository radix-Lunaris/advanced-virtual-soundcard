using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using Auralis.App;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    private const string OldRender = "{0.0.0.00000000}.{a5831e09-4153-490a-bde4-038e1543f9e3}";
    private const string MissingCapture = "{0.0.1.00000000}.{a5831e09-4153-490a-bde4-038e1543f9e3}";
    [STAThread]
    private static int Main(string[] args)
    {
        var report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/input-migration-ui-independent.json");
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        var before = Hash(profile);
        MainWindow? window = null;
        try
        {
            var app = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            window = new MainWindow(); Call(window, "BeginSmokeTesting");
            AudioDeviceInfo[] devices =
            [
                new("fresh-input-1", "虚拟输入 1", false, true, 48000, 2, false),
                new("fresh-input-2", "虚拟输入 2", false, true, 48000, 2, false),
                new("physical-mic", "Fixture microphone", true, false, 48000, 2, true),
                new("bus-1", "虚拟总线 1", true, true, 48000, 2, false)
            ];
            Set(window, "_devices", devices);
            var config = MixerConfiguration.CreateDefault(3, 3);
            config.Inputs[0].DeviceId = OldRender; config.Inputs[0].ExpectedDeviceName = "Auralis Input 02"; config.Inputs[0].Exclusive = true;
            config.Inputs[1].DeviceId = "external"; config.Inputs[1].ExpectedDeviceName = null;
            config.Inputs[2].DeviceId = "physical-mic"; config.Inputs[2].ExpectedDeviceName = "虚拟输入 1";
            Set(window, "_configuration", config); Call(window, "RebuildMixer"); window.VerifyStartup();
            Check(config.Inputs[0].DeviceId is null && config.Inputs[0].ExpectedDeviceName == "虚拟输入 2" && !config.Inputs[0].Exclusive, "Disappeared Windows render GUID reaches App normalization and becomes the saved Input 2 alias");
            Check(Find(window, "in-1 输入设备").SelectedItem.ToString() == "自动 / 虚拟输入 2", "WPF source picker shows the recovered cross-strip virtual source");
            var resolved = InputDeviceRouting.ResolveInputs(config, devices);
            Check(resolved.Count == 2 && resolved["in-1"] == "fresh-input-2" && resolved["in-3"] == "physical-mic" && !resolved.ContainsKey("in-2"), "Engine-side resolver uses the same recovered source, keeps present physical binding, and skips external");
            Check(config.Inputs[2].DeviceId == "physical-mic" && config.Inputs[2].ExpectedDeviceName == "虚拟输入 1", "Migration never changes a present physical endpoint despite a stale virtual alias");
            var bad = config.Clone(); bad.Inputs[0].DeviceId = MissingCapture; bad.Inputs[0].ExpectedDeviceName = "虚拟输入 2";
            Call(window, "ApplyExternalConfiguration", bad);
            Check(bad.Inputs[0].DeviceId == MissingCapture && SelectedId(Find(window, "in-1 输入设备")) == MissingCapture, "Same-strip-ID external configuration preserves a missing capture ID for correction");
            Check(Find(window, "in-1 输入设备").SelectedItem.ToString() == "设备不可用 · 请重新选择" && Call(window, "ResolveVirtualFormatEndpoint", "in-1", true) is null, "Missing physical source is visibly unavailable and cannot expose a virtual format editor");
            bad = bad.Clone(); bad.Inputs[0].DeviceId = "bus-1";
            Call(window, "ApplyExternalConfiguration", bad);
            Check(bad.Inputs[0].DeviceId == "bus-1" && Find(window, "in-1 输入设备").SelectedItem.ToString() == "设备不可用 · 请重新选择", "Invalid own Bus input remains an unavailable binding rather than being silently rerouted");
            var picker = Find(window, "in-1 输入设备");
            Check(picker.Items.Cast<object>().Count(item => SelectedId(item) == "bus-1") == 1 && !picker.Items.Cast<object>().Any(item => item.ToString() == "虚拟总线 1"), "Invalid own endpoint is represented once by the generic fault placeholder, never as an offered own device");
            bad = bad.Clone(); bad.Inputs[0].DeviceId = OldRender; bad.Inputs[0].ExpectedDeviceName = "虚拟输入 1";
            Call(window, "ApplyExternalConfiguration", bad);
            Check(bad.Inputs[0].DeviceId is null && bad.Inputs[0].ExpectedDeviceName == "虚拟输入 1" && Find(window, "in-1 输入设备").SelectedItem.ToString() == "自动 / 虚拟输入 1", "Applying another old render GUID through the normal external-config path refreshes the existing WPF picker");
            Check(((AudioDeviceInfo)Call(window, "ResolveVirtualFormatEndpoint", "in-1", true)!).Id == "fresh-input-1", "Recovered selection and virtual format controls resolve the same endpoint");
            Check(!window.IsVisible && !(bool)Field(window, "_startupRequested")! && !(bool)Field(window, "_engineRequested")! && !((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning, "Window was never shown, Loaded never requested startup, and engine was never requested or running");
            window.DisposeForSmokeTest(); window = null;
            Check(Hash(profile) == before, "Real user profile bytes remain unchanged");
            Write(new { passed = Passed.Count, failed = 0, checks = Passed, openedAudioEndpoints = false, displayedWindow = false, profileUnchanged = true });
            Console.WriteLine($"Independent input migration UI: {Passed.Count} passed, 0 failed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); Write(new { passed = Passed.Count, failed = 1, error = error.ToString(), profileUnchanged = Hash(profile) == before }); return 1; }
        finally { window?.DisposeForSmokeTest(); }
        void Write(object data) { Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })); }
    }
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); }
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object? value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static string? SelectedId(object item) => (string?)item.GetType().GetProperty("Id")!.GetValue(item);
    private static string? SelectedId(ComboBox picker) => SelectedId(picker.SelectedItem);
    private static ComboBox Find(MainWindow window, string name) => Descendants((DependencyObject)window.Content).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == name);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent) { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; } }
}
