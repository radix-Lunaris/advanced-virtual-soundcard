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
    [STAThread]
    private static int Main(string[] args)
    {
        MainWindow? window = null;
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/input-picker-ui-verification.json");
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        string? before = Hash(profile);
        try
        {
            var app = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            window = new MainWindow(); Call(window, "BeginSmokeTesting"); Call(window, "ConfigureSmokeChannels", 3, 3);
            var config = (MixerConfiguration)Field(window, "_configuration")!;
            AudioDeviceInfo[] devices =
            [
                new("input-1", "虚拟输入 1", false, true, 48000, 2, false),
                new("input-2", "SinkDescription Sample (Auralis Input 02)", false, true, 48000, 2, false),
                new("input-3", "虚拟输入 3", false, true, 48000, 2, false),
                new("old-input-capture", "Auralis Input 01", true, true, 48000, 2, false),
                new("bus-capture", "虚拟总线 1", true, true, 48000, 2, false),
                new("old-bus-render", "Auralis Bus 01", false, true, 48000, 2, false),
                new("microphone", "Fixture microphone", true, false, 48000, 2, true),
                new("speakers", "Fixture speakers", false, false, 48000, 2, true)
            ];
            SetField(window, "_devices", devices);
            config.Inputs[0].DeviceId = "input-1"; config.Inputs[0].Exclusive = true;
            config.Inputs[2].DeviceId = "input-2";
            Call(window, "NormalizeLegacyInputEndpoints", config);
            Check(config.Inputs[0].DeviceId is null && config.Inputs[0].ExpectedDeviceName == "虚拟输入 1" && !config.Inputs[0].Exclusive, "Existing own virtual endpoint becomes a stable automatic alias without remaining in the picker");
            Check(config.Inputs[2].DeviceId is null && config.Inputs[2].ExpectedDeviceName == "虚拟输入 2", "Legacy cross-input binding retains its actual virtual source number");
            Call(window, "RebuildMixer"); window.VerifyStartup();
            var picker = Find(window, "in-1 输入设备");
            var ids = picker.Items.Cast<object>().Select(Id).ToArray();
            Check(ids.SequenceEqual(new string?[] { null, "external", "microphone" }), "Input picker offers automatic, player/network, and physical capture only; own Input/Bus endpoints and playback devices are absent");
            Check(Id(picker.SelectedItem) is null && picker.SelectedItem.ToString() == "自动 / 虚拟输入 1", "Previously selected own virtual input displays as the numbered automatic source");
            Check(((AudioDeviceInfo)Call(window, "ResolveVirtualFormatEndpoint", "in-1", true)!).Id == "input-1", "Automatic source still resolves its native virtual endpoint for format controls");
            Choose(picker, "microphone");
            Check(config.Inputs[0].DeviceId == "microphone" && config.Inputs[0].ExpectedDeviceName == "Fixture microphone", "Choosing a physical input replaces stale virtual ExpectedDeviceName with the physical name");
            Check(Call(window, "ResolveVirtualFormatEndpoint", "in-1", true) is null, "Physical input selection cannot expose a virtual endpoint format editor");
            Choose(picker, "external");
            Check(config.Inputs[0].DeviceId == "external" && config.Inputs[0].ExpectedDeviceName is null, "Player/network input clears the old device alias");
            Choose(picker, null);
            Check(config.Inputs[0].DeviceId is null && config.Inputs[0].ExpectedDeviceName == "虚拟输入 1", "Returning to automatic restores this strip's own numbered virtual source");
            var cross = Find(window, "in-3 输入设备");
            Check(cross.SelectedItem.ToString() == "自动 / 虚拟输入 2", "Preserved legacy cross-input alias is accurately displayed");
            Choose(cross, "microphone"); Choose(cross, null);
            Check(config.Inputs[2].ExpectedDeviceName == "虚拟输入 3" && cross.SelectedItem.ToString() == "自动 / 虚拟输入 3", "Selecting automatic again restores this strip's number in both configuration and visible label");
            Check(config.Inputs[1].DeviceId is null && config.Inputs[1].ExpectedDeviceName == "虚拟输入 2", "Source changes leave other input strips unchanged");
            var replacement = config.Clone(); replacement.Inputs[0].DeviceId = "microphone"; replacement.Inputs[0].ExpectedDeviceName = "Fixture microphone";
            Call(window, "ApplyExternalConfiguration", replacement);
            picker = Find(window, "in-1 输入设备");
            Check(Id(picker.SelectedItem) == "microphone", "Imported or remote physical source changes refresh the existing picker");
            replacement = replacement.Clone(); replacement.Inputs[0].DeviceId = "external"; replacement.Inputs[0].ExpectedDeviceName = null;
            Call(window, "ApplyExternalConfiguration", replacement);
            picker = Find(window, "in-1 输入设备");
            Check(Id(picker.SelectedItem) == "external", "Imported or remote player/network source changes refresh the picker");
            replacement = replacement.Clone(); replacement.Inputs[0].DeviceId = null; replacement.Inputs[0].ExpectedDeviceName = "虚拟输入 2";
            Call(window, "ApplyExternalConfiguration", replacement);
            config = (MixerConfiguration)Field(window, "_configuration")!; picker = Find(window, "in-1 输入设备");
            Check(Id(picker.SelectedItem) is null && picker.SelectedItem.ToString() == "自动 / 虚拟输入 2", "Imported automatic aliases refresh both selection and the actual virtual input number");
            config.Inputs[0].DeviceId = "{0.0.1.00000000}.{a5831e09-4153-490a-bde4-038e1543f9e3}"; config.Inputs[0].ExpectedDeviceName = "虚拟输入 1";
            Check(Call(window, "ResolveVirtualFormatEndpoint", "in-1", true) is null, "A missing physical endpoint with a stale virtual alias cannot edit the virtual endpoint's format");
            config.Inputs[0].DeviceId = null;
            SetField(window, "_devices", devices.Append(new AudioDeviceInfo("duplicate-input-1", "Auralis Input 01", false, true, 48000, 2, false)).ToArray());
            Check(Call(window, "ResolveVirtualFormatEndpoint", "in-1", true) is null, "Duplicate virtual source identities do not arbitrarily choose a format endpoint");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Source picker smoke never starts or requests the audio engine");
            window.DisposeForSmokeTest(); window = null;
            Check(Hash(profile) == before, "Real user profile bytes remain unchanged");
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, openedAudioEndpoints = false, fixtureDevicesOnly = true, profileUnchanged = true }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Input picker UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString(), profileUnchanged = Hash(profile) == before })); return 1; }
        finally { window?.DisposeForSmokeTest(); }
    }
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); Console.WriteLine("PASS " + description); }
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void SetField(object target, string name, object value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string method, params object?[] args) => typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static string? Id(object option) => (string?)option.GetType().GetProperty("Id")!.GetValue(option);
    private static void Choose(ComboBox combo, string? id) => combo.SelectedItem = combo.Items.Cast<object>().Single(option => Id(option) == id);
    private static ComboBox Find(MainWindow window, string name) => Descendants<ComboBox>((DependencyObject)window.Content).Single(combo => AutomationProperties.GetName(combo) == name);
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); if (child is T match) yield return match; foreach (var item in Descendants<T>(child)) yield return item; } }
}
