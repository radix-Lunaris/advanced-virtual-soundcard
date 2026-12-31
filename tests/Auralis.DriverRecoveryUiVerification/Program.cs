using System.ComponentModel;
using System.Diagnostics;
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
    private static readonly List<string> Passed = [];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    [STAThread]
    private static int Main(string[] args)
    {
        string directory = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/driver-recovery-ui-verification"); Directory.CreateDirectory(directory);
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json"); string? before = Hash(profile);
        MainWindow? window = null;
        try
        {
            var app = new Application(); SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher)); XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements()).ToString());
            var absent = new Backend { HasReceipt = false };
            Check(Run(new DriverRecoveryClient(absent).ReadStatusAsync()) is null && absent.Commands.Count == 0, "Application-only installation performs no helper process or UAC request");
            var healthy = new Backend(); healthy.Statuses.Enqueue(Status(0));
            Check(Run(new DriverRecoveryClient(healthy).ReadStatusAsync())!.Ready && healthy.Restarts == 0, "Healthy driver status requires no elevated restart");
            var query = healthy.Commands.Single();
            Check(!query.UseShellExecute && query.Verb == "" && query.RedirectStandardOutput && query.RedirectStandardError && query.ArgumentList.SequenceEqual(new[] { "driver-status", "--receipt", DriverRecoveryClient.ReceiptPath }), "Status command is non-elevated, redirects both streams, and uses only the installed receipt");
            Check(query.FileName == DriverRecoveryClient.HelperPath && Path.GetFileName(query.FileName) == "Auralis.DeviceSetup.exe", "Helper executable path is fixed to the installed helper sibling directory");
            Check(!new DriverRecoveryStatus(true, false, []).Ready && !Status(52)!.Ready, "Malformed empty or signature-failed status cannot claim that the driver is ready");
            var native = new Backend(); native.Statuses.Enqueue(Status(10) with { Devices = [new(@"ROOT\AURALIS\0001", true, false, 10, 0x400, "CM error 31 / native 0x0000001F")] });
            Check(Run(new DriverRecoveryClient(native).ReadStatusAsync())!.DescribeFailure().Contains("native 0x0000001F"), "Native driver status errors survive JSON decoding and user-facing formatting");

            window = new MainWindow(); Call(window, "BeginSmokeTesting"); Call(window, "ConfigureSmokeChannels", 3, 3);
            var backend = new Backend(); backend.Statuses.Enqueue(Status(52)); backend.Statuses.Enqueue(Status(52));
            Set(window, "_driverRecoveryClient", new DriverRecoveryClient(backend));
            Run(Recovery(window));
            Check(backend.Restarts == 1 && backend.Queries == 2, "One startup flow performs exactly one normal driver reload and one final status read");
            var restart = backend.Commands.Single(command => command.ArgumentList[0] == "restart-driver");
            Check(restart.UseShellExecute && restart.Verb == "runas" && restart.WindowStyle == ProcessWindowStyle.Hidden && !restart.RedirectStandardOutput && restart.ArgumentList.SequenceEqual(new[] { "restart-driver", "--receipt", DriverRecoveryClient.ReceiptPath }), "Reload uses a fixed receipt-scoped runas command without output redirection or policy arguments");
            var status = (TextBlock)Field(window, "_status")!; var notice = (TextBlock)Field(window, "_notice")!; var retry = (Button)Field(window, "_driverRetryButton")!;
            Check(status.Text == "Windows 无法验证驱动签名（Code 52）" && notice.Text.Contains("PnP Status 0x00000400") && retry.Visibility == Visibility.Visible && retry.IsEnabled, "Code 52 remains explicit, preserves PnP details, and exposes a usable retry button");
            Check(!(bool)Field(window, "_engineRequested")! && !((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning, "An unsuccessful reload never requests or starts the audio engine");
            foreach (int width in new[] { 640, 900 })
            {
                window.Width = width; window.Height = 860; Call(window, "ArrangeSmokeSurface"); var surface = (FrameworkElement)window.Content;
                Rect bounds = Bounds(retry, surface);
                Check(bounds.Left >= 0 && bounds.Right <= width && bounds.Bottom <= 102 && status.ActualWidth > 140, $"The driver retry action and full status allocation remain usable at {width}px");
                window.SaveSnapshot(Path.Combine(directory, $"driver-code52-{width}.png"));
            }
            backend.Statuses.Enqueue(Status(52)); backend.Statuses.Enqueue(Status(52)); Run(Recovery(window, restart: true));
            Check(backend.Restarts == 2 && backend.Queries == 4, "A later explicit retry permits one fresh attempt without an automatic retry loop");
            var cancelled = new Backend { CancelElevation = true }; cancelled.Statuses.Enqueue(Status(52)); Set(window, "_driverRecoveryClient", new DriverRecoveryClient(cancelled));
            Run(Recovery(window, restart: true));
            Check(cancelled.Restarts == 1 && status.Text == "已取消驱动重载" && notice.Text.Contains("1223") && !notice.Text.Contains("Code 52"), "UAC cancellation is reported separately from the earlier signature failure and does not repeat");
            var missing = new Backend(); missing.Statuses.Enqueue(new(false, false, [new(@"ROOT\AURALIS\0001", false, false, 0, 0, "设备已删除")]));
            Set(window, "_driverRecoveryClient", new DriverRecoveryClient(missing)); Run(Recovery(window));
            Check(missing.Restarts == 0 && notice.Text.Contains("设备不存在，请重新安装"), "Missing receipt-owned devices are reported directly without trying to create or reload them");
            var untouched = new Backend(); Set(window, "_driverRecoveryClient", new DriverRecoveryClient(untouched));
            Run((Task)Call(window, "StartEngineWithDriverRecoveryAsync", false)!);
            Set(window, "_softwareEngineSmokeTesting", true); Set(window, "_driverRecoveryBlocked", true);
            Run((Task)Call(window, "StartEngineWithDriverRecoveryAsync", false)!); Set(window, "_softwareEngineSmokeTesting", false);
            Check(untouched.Commands.Count == 0, "Both UI smoke and software-engine smoke skip every real driver status or elevation process");
            var startFailure = new Backend(); startFailure.Statuses.Enqueue(Status(0)); Set(window, "_driverRecoveryClient", new DriverRecoveryClient(startFailure));
            var safeConfiguration = (MixerConfiguration)Field(window, "_configuration")!;
            foreach (var input in safeConfiguration.Inputs) input.DeviceId = "external";
            foreach (var output in safeConfiguration.Outputs) output.DeviceId = "external"; safeConfiguration.Network.Enabled = false;
            var engine = (AudioEngine)Field(window, "_engine")!;
            void RejectSoftwareStart(MixerConfiguration configuration) { if (configuration.Inputs.Any(input => input.DeviceId != "external") || configuration.Outputs.Any(output => output.DeviceId != "external")) throw new InvalidOperationException("Unexpected real endpoint request"); throw new InvalidOperationException("Injected endpoint initialization failure"); }
            bool unhandled = false; void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs error) { unhandled = true; error.Handled = true; }
            engine.ConfigurationValidating += RejectSoftwareStart; Dispatcher.CurrentDispatcher.UnhandledException += OnUnhandled;
            try
            {
                Set(window, "_smokeTesting", false); retry.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Set(window, "_smokeTesting", true); Set(window, "_softwareEngineSmokeTesting", true);
                var end = DateTime.UtcNow.AddSeconds(5);
                while (Field(window, "_driverRecoveryFlow") is Task { IsCompleted: false } && DateTime.UtcNow < end) Run(Task.Delay(10));
                Run(Task.Delay(30));
                Check(startFailure.Queries == 1 && startFailure.Restarts == 0 && notice.Text.Contains("Injected endpoint initialization failure") && !unhandled, "A retry-button click with a healthy driver reports a later engine initialization failure without an unhandled async event exception");
            }
            finally { engine.ConfigurationValidating -= RejectSoftwareStart; Dispatcher.CurrentDispatcher.UnhandledException -= OnUnhandled; Set(window, "_softwareEngineSmokeTesting", false); }
            Check(!((AudioEngine)Field(window, "_engine")!).GetStatus().IsRunning, "All driver recovery acceptance paths leave real audio endpoints unopened");
            window.DisposeForSmokeTest(); window = null;
            Check(Hash(profile) == before, "The real profile remains byte-for-byte unchanged");
            File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, realDriverActions = false, realHelperProcesses = false, openedAudioEndpoints = false, profileUnchanged = true }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Driver recovery UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString(), profileUnchanged = Hash(profile) == before })); return 1; }
        finally { if (window is not null) { Set(window, "_smokeTesting", true); window.DisposeForSmokeTest(); } }
    }
    private static DriverRecoveryStatus Status(uint code) => new(code == 0, false, [new(@"ROOT\AURALIS\0001", true, code == 0, code, 0x400)]);
    private static Task Recovery(MainWindow window, bool restart = false) { Set(window, "_smokeTesting", false); var task = (Task)Call(window, "StartEngineWithDriverRecoveryAsync", restart)!; Set(window, "_smokeTesting", true); return task; }
    private static T Run<T>(Task<T> task) { Run((Task)task); return task.GetAwaiter().GetResult(); }
    private static void Run(Task task) { if (!task.IsCompleted) { var frame = new DispatcherFrame(); task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.FromCurrentSynchronizationContext()); Dispatcher.PushFrame(frame); } task.GetAwaiter().GetResult(); }
    private static void Check(bool condition, string text) { if (!condition) throw new InvalidOperationException(text); Passed.Add(text); Console.WriteLine("PASS " + text); }
    private static object? Field(MainWindow window, string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
    private static void Set(MainWindow window, string name, object value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
    private static object? Call(MainWindow window, string name, params object[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static Rect Bounds(FrameworkElement item, FrameworkElement root) => new(item.TranslatePoint(new Point(), root), new Size(item.ActualWidth, item.ActualHeight));
    private sealed class Backend : IDriverRecoveryProcessBackend
    {
        public bool HasReceipt = true, CancelElevation; public int Restarts, Queries; public List<ProcessStartInfo> Commands = []; public Queue<DriverRecoveryStatus> Statuses = [];
        public bool FileExists(string path) => HasReceipt;
        public async Task<DriverRecoveryProcessResult> RunAsync(ProcessStartInfo info)
        {
            Commands.Add(info); await Task.Yield();
            if (info.ArgumentList[0] == "restart-driver") { Restarts++; if (CancelElevation) throw new Win32Exception(1223); return new(1); }
            Queries++; var status = Statuses.Dequeue(); return new(status.Ready ? 0 : 1, JsonSerializer.Serialize(status, JsonOptions));
        }
    }
}
