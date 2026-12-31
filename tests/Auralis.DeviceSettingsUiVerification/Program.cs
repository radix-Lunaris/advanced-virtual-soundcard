using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
        var report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/device-settings-ui-verification.json");
        try
        {
            var application = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            window = new MainWindow(); Call(window, "BeginSmokeTesting"); Call(window, "ConfigureSmokeChannels", 3, 3);
            var config = (MixerConfiguration)Field(window, "_configuration")!;
            config.Inputs[1].DeviceId = "fixture-microphone"; config.Outputs[2].BusAddress = "B1"; config.Outputs[2].DeviceId = "fixture-bus";
            SetField(window, "_devices", new AudioDeviceInfo[] { new("fixture-dac", "Fixture DAC", false, false, 48000, 2, true), new("fixture-microphone", "Fixture microphone", true, false, 48000, 2, true), new("fixture-input", "虚拟输入 1", false, true, 48000, 2, false), new("fixture-bus", "虚拟总线 1", true, true, 48000, 2, false) });
            var endpointFormats = new Dictionary<string, EndpointDeviceFormat> { ["fixture-input"] = new(48000, DeviceSampleFormat.Pcm16, 16, 16, 2), ["fixture-bus"] = new(48000, DeviceSampleFormat.Pcm16, 16, 16, 2) }; int formatWrites = 0; var requests = new List<(string Device, int Rate, DeviceSampleFormat Bits)>();
            SetField(window, "_readVirtualEndpointFormat", (Func<string, EndpointDeviceFormat>)(device => endpointFormats[device]));
            SetField(window, "_setVirtualEndpointFormat", (Func<string, int, DeviceSampleFormat, EndpointDeviceFormat>)((device, requestedRate, requestedBits) => { formatWrites++; requests.Add((device, requestedRate, requestedBits)); if (requestedRate == 192000) throw new System.Runtime.InteropServices.COMException("Fixture SetDeviceFormat failed (HRESULT 0x80070057).", unchecked((int)0x80070057)); var previous = endpointFormats[device]; var selectedRate = requestedRate == 0 ? previous.SampleRate : requestedRate; var selectedBits = requestedBits == DeviceSampleFormat.Auto ? previous.SampleFormat : requestedBits; return endpointFormats[device] = new(selectedRate, selectedBits, selectedBits == DeviceSampleFormat.Pcm24 ? 24 : 32, 32, 2); }));
            Call(window, "ShowDeviceSettingsForChannel", "out-1");
            var bank = (TabControl)Field(window, "_deviceSettingsTabs")!;
            Check(bank.SelectedIndex == 1, "Output strip format shortcut opens output device tab");
            var page = (FrameworkElement)Field(window, "_deviceSettingsRoot")!;
            page.Measure(new Size(812, 660)); page.Arrange(new Rect(0, 0, 812, 660)); page.UpdateLayout();
            var masterBuffer = Find(page, "Engine Buffer Size");
            var toolbarBuffer = (ComboBox)Field(window, "_bufferChoice")!;
            Choose(masterBuffer, 2048);
            Check(config.BlockSize == 2048 && toolbarBuffer.SelectedItem.ToString()!.StartsWith("2048 samples"), "Master 2048 samples synchronizes the mixer toolbar");
            toolbarBuffer.SelectedIndex = toolbarBuffer.Items.Count - 1;
            Check(config.BlockSize == 4096 && SelectedValue<int>(masterBuffer) == 4096, "Toolbar maximum is 4096 and updates the open master editor");
            config.SampleRate = 384000;
            config.Validate(); Call(window, "RebuildMixer");
            Check(toolbarBuffer.SelectedItem.ToString()!.Contains((4096d * 1000 / 384000).ToString("0.00") + " ms") && config.Outputs[0].DeviceFormat.BufferFrames == 0, "4096 samples at 384 kHz survives mixer rebuild and shows a 10.67 ms block independent of device buffering");
            var persisted = config.Clone(); persisted.Validate();
            Check(persisted.BlockSize == 4096, "4096 samples persists in a scene round trip");
            persisted.BlockSize = 8192;
            try { persisted.Validate(); throw new InvalidOperationException("Engine accepted an unsupported block size"); }
            catch (InvalidDataException) { Passed.Add("An 8192-sample device period is not a valid engine block"); }
            config.SampleRate = 48000; Choose(masterBuffer, 256); Call(window, "RebuildMixer");
            var rate = Find(page, "out-1 Device Sample Rate"); var bits = Find(page, "out-1 Device Bit Depth"); var buffer = Find(page, "out-1 Device Buffer Size");
            Choose(rate, 384000); Choose(bits, DeviceSampleFormat.Pcm24); Choose(buffer, 1024);
            Check(config.Outputs[0].DeviceFormat.SampleRate == 384000 && config.Outputs[0].DeviceFormat.SampleFormat == DeviceSampleFormat.Pcm24 && config.Outputs[0].DeviceFormat.BufferFrames == 1024, "Output rate, bit depth and buffer controls write independent transport fields");
            Check(config.SampleRate == 48000 && config.BlockSize == 256 && config.Outputs[1].DeviceFormat.SampleRate == 0 && config.Outputs[1].DeviceFormat.BufferFrames == 0, "Per-device edits preserve Master format and other buses");
            Choose(bits, DeviceSampleFormat.Pcm16);
            Check(config.Outputs[0].DeviceFormat.SampleRate == 384000 && config.Outputs[0].DeviceFormat.BufferFrames == 1024, "Bit-depth editing preserves the selected rate and buffer");
            Choose(Find(page, "out-1 设备模式"), false);
            Call(window, "RefreshDeviceFormatStatus", new EngineStatus(false, "Fixture only", [], [], 0, 0));
            Check(!config.Outputs[0].Exclusive && Find(page, "out-1 Device Sample Rate").Items[0].ToString() == "Windows 默认", "Shared mode explains its automatic rate without changing the independent request");
            Choose(Find(page, "out-1 设备模式"), true);
            Call(window, "RefreshDeviceFormatStatus", new EngineStatus(false, "Fixture only", [], [], 0, 0));
            Check(config.Outputs[0].Exclusive && Find(page, "out-1 Device Sample Rate").Items[0].ToString() == "跟随 Master" && config.Outputs[0].DeviceFormat.SampleRate == 384000, "Exclusive mode restores Master-following auto label while preserving explicit rate");
            var actual = new TextBlock();
            var exclusive = new DeviceStreamStatus { StripId = "out-1", DeviceName = "Fixture DAC", Exclusive = true, SampleRate = 384000, BitsPerSample = 24, ContainerBits = 32, Channels = 2, BufferFrames = 1024, LatencyMs = 2.67 };
            Call(null, "SetActualDeviceStatus", actual, exclusive, false);
            Check(actual.Text.Contains("384 kHz") && actual.Text.Contains("24-bit PCM (32-bit 容器)") && actual.Text.Contains("1024 samples"), "Exclusive actual readout reports negotiated rate, valid bits and aligned buffer");
            var shared = exclusive with { Exclusive = false, SampleRate = 96000, BitsPerSample = 32, ContainerBits = 32, IsFloat = true, DeviceSampleRate = 48000, DeviceBitsPerSample = 24, DeviceContainerBits = 32, DeviceIsFloat = false };
            Call(null, "SetActualDeviceStatus", actual, shared, false);
            Check(actual.Text.Contains("设备格式：48 kHz / 24-bit PCM") && !actual.Text.Contains("96 kHz") && ((string)actual.ToolTip).Contains("实际 WASAPI 流：96 kHz"), "Shared readout distinguishes Windows endpoint format from stream format");
            Call(null, "SetActualDeviceStatus", actual, shared with { DeviceSampleRate = 0, DeviceBitsPerSample = 0 }, false);
            Check(actual.Text.Contains("Windows 未报告") && !actual.Text.Contains("96 kHz"), "Unknown endpoint properties never claim the stream rate as hardware rate");
            Call(null, "SetActualDeviceStatus", actual, exclusive with { IsVirtualBridge = true, IsActive = false }, false);
            Check(actual.Text.Contains("等待外部应用") && !actual.Text.Contains("384 kHz"), "Idle private bridge reports waiting without inventing an active endpoint format");
            Call(null, "SetActualDeviceStatus", actual, exclusive with { IsVirtualBridge = true, IsActive = true }, false);
            Check(actual.Text.Contains("实际虚拟端点：384 kHz") && !actual.Text.Contains("独占"), "Active private bridge reports its externally negotiated format without claiming WASAPI exclusive ownership");
            Call(window, "ShowDeviceSettingsForChannel", "in-1"); bank = (TabControl)Field(window, "_deviceSettingsTabs")!;
            Check(bank.SelectedIndex == 0, "Input strip format shortcut opens input device tab");
            page = (FrameworkElement)Field(window, "_deviceSettingsRoot")!; page.Measure(new Size(758, 660)); page.Arrange(new Rect(0, 0, 758, 660)); page.UpdateLayout();
            Check(!Descendants<ComboBox>(page).Any(combo => AutomationProperties.GetName(combo) == "in-1 设备模式") && Descendants<TextBlock>(page).Any(text => text.Text == "虚拟桥接"), "Own virtual endpoints expose the private bridge instead of misleading WASAPI mode controls");
            RunUiTask(() => (Task)Call(window, "VerifyReadVirtualEndpointFormatsForSmokeAsync")!);
            var virtualRate = Find(page, "in-1 Windows Sample Rate"); var virtualBits = Find(page, "in-1 Windows Bit Depth");
            Check(virtualRate.IsEnabled && SelectedValue<int>(virtualRate) == 48000 && SelectedValue<DeviceSampleFormat>(virtualBits) == DeviceSampleFormat.Pcm16 && formatWrites == 0, "Virtual format controls load actual Windows defaults without writing them on startup");
            Choose(virtualRate, 384000); Choose(virtualBits, DeviceSampleFormat.Pcm24);
            Check(formatWrites == 0, "Virtual format selections wait for the explicit Apply action");
            Choose(Find(page, "in-1 Bridge Buffer Size"), 1024);
            Check(config.Inputs[0].DeviceFormat.BufferFrames == 1024 && config.Inputs[1].DeviceFormat.BufferFrames == 0 && config.BlockSize == 256 && formatWrites == 0, "Virtual bridge buffer applies independently without changing Windows default format or Engine Buffer Size");
            RunUiTask(() => (Task)Call(window, "VerifyApplyVirtualEndpointFormatForSmokeAsync", "in-1")!);
            Check(formatWrites == 1 && endpointFormats["fixture-input"].SampleRate == 384000 && endpointFormats["fixture-input"].SampleFormat == DeviceSampleFormat.Pcm24 && endpointFormats["fixture-bus"].SampleRate == 48000 && config.SampleRate == 48000, "Apply updates only the selected virtual endpoint default format independently of Master and other endpoints");
            Choose(virtualRate, 192000); RunUiTask(() => (Task)Call(window, "VerifyApplyVirtualEndpointFormatForSmokeAsync", "in-1")!);
            Check(SelectedValue<int>(virtualRate) == 384000 && SelectedValue<DeviceSampleFormat>(virtualBits) == DeviceSampleFormat.Pcm24 && Descendants<TextBlock>(page).Any(text => text.Text.Contains("操作失败：") && text.Text.Contains("0x80070057")), "Rejected Windows format changes restore the reread actual format and expose the real HRESULT");
            Check(requests[^1].Rate == 192000 && requests[^1].Bits == DeviceSampleFormat.Auto, "Changing only virtual sample rate preserves the endpoint current bit depth through the service contract");
            Choose(Find(page, "in-2 Device Bit Depth"), DeviceSampleFormat.Pcm32); Choose(Find(page, "in-2 Device Buffer Size"), 512);
            Check(config.Inputs[1].DeviceFormat.SampleFormat == DeviceSampleFormat.Pcm32 && config.Inputs[1].DeviceFormat.BufferFrames == 512 && config.Outputs[0].DeviceFormat.SampleFormat == DeviceSampleFormat.Pcm16 && endpointFormats["fixture-input"].SampleRate == 384000, "Physical input bit depth and buffer remain independent of output and virtual endpoint formats");
            Call(window, "ShowDeviceSettingsForChannel", "out-3"); page = (FrameworkElement)Field(window, "_deviceSettingsRoot")!; page.Measure(new Size(758, 660)); page.Arrange(new Rect(0, 0, 758, 660)); page.UpdateLayout(); RunUiTask(() => (Task)Call(window, "VerifyReadVirtualEndpointFormatsForSmokeAsync")!);
            Choose(Find(page, "out-3 Bridge Buffer Size"), 512); Choose(Find(page, "out-3 Windows Bit Depth"), DeviceSampleFormat.Pcm32); RunUiTask(() => (Task)Call(window, "VerifyApplyVirtualEndpointFormatForSmokeAsync", "out-3")!);
            Check(config.Outputs[2].DeviceFormat.BufferFrames == 512 && config.Inputs[0].DeviceFormat.BufferFrames == 1024 && endpointFormats["fixture-bus"].SampleRate == 48000 && endpointFormats["fixture-bus"].SampleFormat == DeviceSampleFormat.Pcm32 && endpointFormats["fixture-input"].SampleRate == 384000 && endpointFormats["fixture-input"].SampleFormat == DeviceSampleFormat.Pcm24, "B recording endpoint bit depth and bridge buffer remain independent of virtual Input playback endpoint format");
            Check(requests[^1].Rate == 0 && requests[^1].Bits == DeviceSampleFormat.Pcm32, "Changing only virtual bit depth preserves the endpoint current sample rate through the service contract");
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning && !(bool)Field(window, "_engineRequested")!, "Smoke editing never requests or opens the audio engine");
            SaveSnapshot(page, Path.ChangeExtension(report, "png"));
            Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, openedAudioEndpoints = false, syntheticStatusOnly = true }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Device settings UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); Directory.CreateDirectory(Path.GetDirectoryName(report)!); File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString() })); return 1; }
        finally { window?.DisposeForSmokeTest(); }
    }
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); Console.WriteLine("PASS " + description); }
    private static object? Field(object target, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void SetField(object target, string name, object value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object? target, string method, params object?[] args) => typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(target, args);
    private static ComboBox Find(DependencyObject page, string name) => Descendants<ComboBox>(page).Single(combo => AutomationProperties.GetName(combo) == name);
    private static void Choose(ComboBox combo, object value) => combo.SelectedItem = combo.Items.Cast<object>().Single(item => Equals(item.GetType().GetProperty("Value")!.GetValue(item), value));
    private static T SelectedValue<T>(ComboBox combo) => (T)combo.SelectedItem.GetType().GetProperty("Value")!.GetValue(combo.SelectedItem)!;
    private static void RunUiTask(Func<Task> operation) { var frame = new DispatcherFrame(); Exception? failure = null; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () => { try { await operation(); } catch (Exception error) { failure = error; } finally { frame.Continue = false; } })); Dispatcher.PushFrame(frame); if (failure is not null) throw failure; }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject { for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) { var child = VisualTreeHelper.GetChild(parent, index); if (child is T item) yield return item; foreach (var descendant in Descendants<T>(child)) yield return descendant; } }
    private static void SaveSnapshot(FrameworkElement surface, string path) { var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(surface); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); using var file = File.Create(path); encoder.Save(file); }
}
