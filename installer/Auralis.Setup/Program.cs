using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Auralis.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? report = null;
        try
        {
            var command = CommandLine.Parse(args);
            report = command.Get("--report");
            if (command.Has("--worker"))
                return SetupEngine.RunWorkerAsync(command.Options, command.Required("--pipe"), command.Required("--token"), int.Parse(command.Required("--parent")), command.Has("--transport-probe")).GetAwaiter().GetResult();
            if (command.Has("--help"))
            {
                if (report != null) WriteReport(report, new { mode = "help", usage = CommandLine.HelpText });
                else MessageBox.Show(CommandLine.HelpText, "Auralis 安装程序 · 帮助", MessageBoxButton.OK, MessageBoxImage.Information);
                return 0;
            }
            if (command.Has("--probe-transport"))
            {
                var destination = report ?? throw new ArgumentException("诊断模式需要 --report 文件路径。");
                WriteReport(destination, SetupTransportProbe.RunAsync().GetAwaiter().GetResult());
                return 0;
            }
            if (command.Has("--verify-package") || command.Has("--extract-test"))
            {
                var diagnostics = VerifyAsync(command).GetAwaiter().GetResult();
                WriteReport(report ?? throw new ArgumentException("诊断模式需要 --report 文件路径。"), diagnostics);
                return 0;
            }
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (_, e) => { MessageBox.Show(e.Exception.Message, "Auralis 安装程序", MessageBoxButton.OK, MessageBoxImage.Error); e.Handled = true; };
            var window = new MainWindow(command.Options);
            window.Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/auralis-32.png"));
            if (command.Has("--snapshot"))
            {
                window.ShowActivated = false;
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        window.SetPreviewState(command.Get("--preview") ?? "options");
                        if (command.Get("--width") is { } width) window.Width = double.Parse(width, System.Globalization.CultureInfo.InvariantCulture);
                        if (command.Get("--height") is { } height) window.Height = double.Parse(height, System.Globalization.CultureInfo.InvariantCulture);
                        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                        window.UpdateLayout();
                        var failures = window.ValidateUi();
                        var target = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        target.Render(window);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(target));
                        var path = Path.GetFullPath(command.Required("--snapshot"));
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using (var file = File.Create(path)) encoder.Save(file);
                        WriteReport(report ?? Path.ChangeExtension(path, "json"), new { mode = "readonly-ui-preview", state = command.Get("--preview") ?? "options", options = window.CurrentOptions, width = window.ActualWidth, height = window.ActualHeight, workArea = new { SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height }, checksPassed = failures.Count == 0, failures });
                        Environment.ExitCode = failures.Count == 0 ? 0 : 1;
                    }
                    catch (Exception ex) { if (report != null) WriteReport(report, new { success = false, error = ex.ToString() }); Environment.ExitCode = 1; }
                    finally { window.Close(); }
                };
            }
            app.Run(window);
            return Environment.ExitCode;
        }
        catch (Exception ex)
        {
            if (report != null) { try { WriteReport(report, new { success = false, error = ex.ToString() }); } catch { } }
            else if (!args.Contains("--worker")) MessageBox.Show(ex.Message, "Auralis 安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static async Task<object> VerifyAsync(CommandLine command)
    {
        var checks = SetupDiagnostics.RunValidationChecks();
        await SetupEngine.VerifyArchiveHashAsync();
        checks.Add("embedded-zip-sha256");
        var metadata = SetupEngine.PayloadInfo;
        string? destination = null;
        if (command.Has("--extract-test"))
        {
            destination = Path.GetFullPath(command.Required("--destination"));
            if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("解包诊断目标已存在，请选择新的空目标路径。");
            SetupEngine.AssertNoReparsePath(destination);
            Directory.CreateDirectory(destination);
            await SetupEngine.ExtractVerifiedAsync(destination);
            checks.Add("every-entry-path-length-and-sha256");
            foreach (var required in new[] { "app/Auralis.exe", "app/coreclr.dll", "helper/Auralis.DeviceSetup.exe", "scripts/Install-Auralis.ps1", "scripts/Uninstall-Auralis.ps1", "package.json" })
                if (!File.Exists(Path.Combine(destination, required))) throw new InvalidDataException("自包含安装文件缺失：" + required);
            checks.Add("offline-runtime-and-backend-present");
            if (metadata.IncludesAsio)
            {
                foreach (var relative in new[] { "asio/Auralis.VirtualAsio.dll", "asio/Auralis.AsioHost.exe", "scripts/Register-Asio.ps1", "source/Auralis.Asio-Corresponding-Source.zip" })
                    if (!File.Exists(Path.Combine(destination, relative))) throw new InvalidDataException("ASIO 文件缺失：" + relative);
                checks.Add("asio-payload-and-corresponding-source");
            }
            if (metadata.AppOnly && Directory.Exists(Path.Combine(destination, "driver"))) throw new InvalidDataException("应用预览包不应包含驱动目录。");
            if (!metadata.AppOnly)
            {
                foreach (var relative in new[] { "driver/AuralisCable.inf", "driver/AuralisCable.sys", "driver/AuralisCable.cat" })
                    if (!File.Exists(Path.Combine(destination, relative))) throw new InvalidDataException("驱动文件缺失：" + relative);
                if (metadata.DriverSigningMode == "test-self-signed")
                {
                    foreach (var relative in new[] { "driver/Auralis-Test.cer", "driver/test-signing.json", "scripts/TestCertificate.ps1" })
                        if (!File.Exists(Path.Combine(destination, relative))) throw new InvalidDataException("测试签名组件缺失：" + relative);
                    using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(Path.Combine(destination, "driver/Auralis-Test.cer"));
                    if (certificate.HasPrivateKey || certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256) != metadata.DriverCertificateSha256) throw new InvalidDataException("测试证书与安装包指纹不一致。");
                    checks.Add("embedded-test-certificate-pin-and-driver-files");
                }
            }
            if (Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Any(p => Path.GetExtension(p).Equals(".pfx", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(p).Equals(".p12", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".password.dpapi", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("安装载荷不允许携带签名私钥。");
            checks.Add("package-scope-consistent");
        }
        return new { success = true, mode = "readonly-no-system-install", version = metadata.Version, metadata.AppOnly, metadata.IncludesAsio, metadata.DriverSigningMode, metadata.DriverCertificateSha256, fileCount = metadata.Files.Length, metadata.UncompressedBytes, metadata.ZipSha256, destination, checks = checks.Count, passed = checks, installed = false, registryChanged = false, devicesChanged = false };
    }
    internal static void WriteReport(string path, object value)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(value, SetupEngine.Json), new System.Text.UTF8Encoding(false));
    }
}

internal sealed class CommandLine
{
    private readonly Dictionary<string, string?> _arguments = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Flags = ["--worker", "--transport-probe", "--probe-transport", "--verify-package", "--extract-test", "--no-shortcuts", "--trust-test-certificate", "--help"];
    private static readonly HashSet<string> Values = ["--pipe", "--token", "--parent", "--path", "--inputs", "--outputs", "--report", "--snapshot", "--preview", "--width", "--height", "--destination", "--recovery-action"];
    public bool Has(string name) => _arguments.ContainsKey(name);
    public string? Get(string name) => _arguments.GetValueOrDefault(name);
    public string Required(string name) => Get(name) ?? throw new ArgumentException("缺少参数：" + name);
    public SetupOptions Options => new(Get("--path") ?? SetupEngine.DefaultInstallPath, Count("--inputs"), Count("--outputs"), !Has("--no-shortcuts"), Has("--trust-test-certificate"), RecoveryAction());
    private string RecoveryAction() => Get("--recovery-action") is not { } action ? "none" : action is "restore-application" or "recover-driver" or "cleanup-committed" ? action : throw new ArgumentException("恢复操作无效。");
    private int Count(string key) => Get(key) is not { } raw ? 3 : int.TryParse(raw, out var count) && count is >= 1 and <= 10 ? count : throw new ArgumentException("通道数量必须为 1–10。");
    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (result.Has(key)) throw new ArgumentException("重复参数：" + key);
            if (Flags.Contains(key)) result._arguments.Add(key, null);
            else if (Values.Contains(key) && ++i < args.Length) result._arguments.Add(key, args[i]);
            else throw new ArgumentException("未知或不完整的参数：" + key);
        }
        var modes = new[] { "--worker", "--probe-transport", "--verify-package", "--extract-test", "--snapshot", "--help" }.Count(result.Has);
        if (modes > 1) throw new ArgumentException("不能同时选择多个运行模式。");
        if (result.Has("--transport-probe") && !result.Has("--worker")) throw new ArgumentException("--transport-probe 仅适用于内部子进程模式。");
        if (new[] { "--pipe", "--token", "--parent" }.Any(result.Has) && !result.Has("--worker")) throw new ArgumentException("进程通信参数仅适用于内部子进程模式。");
        if (result.Has("--worker") && result.Has("--report")) throw new ArgumentException("内部子进程不接受报告文件路径。");
        if (result.Has("--preview") && !result.Has("--snapshot")) throw new ArgumentException("--preview 仅适用于只读截图模式。");
        _ = result.Options;
        return result;
    }
    internal const string HelpText = "Auralis.Setup.exe\n打开中文安装界面。\n\n只读诊断（均不会执行安装）：\n--verify-package --report <JSON>\n--extract-test --destination <新文件夹> --report <JSON>\n--probe-transport --report <JSON>\n--snapshot <PNG> [--preview options|progress|complete|reboot|error|recovery|recovery-error|recovery-restored|recovery-cleanup|recovery-commit-ready|recovery-cleanup-complete|recovery-complete|recovery-reboot] [--inputs 1-10] [--outputs 1-10] [--report <JSON>]\n\n--probe-transport 使用安装服务相同的 ACL、PID、令牌和进度管道，不提权、不运行安装脚本。\n--help [--report <JSON>] 显示或导出帮助。";
}
