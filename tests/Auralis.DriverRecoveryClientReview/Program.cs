using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Auralis.App;

internal static class Program
{
    private static readonly List<string> Checks = [];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static async Task<int> Main(string[] args)
    {
        string path = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/driver-recovery-client-independent.json");
        try
        {
            var backend = new FakeBackend { ReceiptExists = false };
            var client = new DriverRecoveryClient(backend);
            Check(await client.ReadStatusAsync() is null && backend.Calls.Count == 0, "An app-only installation with no receipt performs no process operation or UAC");
            Check(backend.Files.SequenceEqual([DriverRecoveryClient.ReceiptPath]), "Only the fixed machine-wide driver receipt is tested");
            var good = Status(true, Device(started: true));
            backend.ReceiptExists = true; backend.Result = Result(good);
            var read = await client.ReadStatusAsync();
            Check(read?.Ready == true && backend.Calls.Count == 1, "A healthy response needs only one read-only query");
            var query = backend.Calls.Last();
            Check(Path.IsPathFullyQualified(query.FileName) && query.FileName == DriverRecoveryClient.HelperPath && Path.GetFileName(query.FileName) == "Auralis.DeviceSetup.exe", "Helper execution uses the exact fixed absolute installed-helper path");
            Check(query.ArgumentList.SequenceEqual(["driver-status", "--receipt", DriverRecoveryClient.ReceiptPath]) && string.IsNullOrEmpty(query.Arguments), "Status command has only its fixed verb and argument-list receipt path");
            Check(!query.UseShellExecute && string.IsNullOrEmpty(query.Verb), "The status query never asks for elevation");
            Check(query.RedirectStandardOutput && query.RedirectStandardError && query.StandardOutputEncoding == Encoding.UTF8 && query.StandardErrorEncoding == Encoding.UTF8, "Status captures both UTF8 streams for native diagnostic details");
            Check(query.CreateNoWindow && query.WindowStyle == ProcessWindowStyle.Hidden && query.WorkingDirectory == Path.GetDirectoryName(query.FileName), "Status requests no visible helper console and uses the fixed helper directory");
            backend.Result = new(1, "", "");
            Check(await client.RestartAsync() == 1, "A nonzero restart exit code is retained for a fresh status check");
            var restart = backend.Calls.Last();
            Check(restart.FileName == query.FileName && restart.ArgumentList.SequenceEqual(["restart-driver", "--receipt", DriverRecoveryClient.ReceiptPath]), "The elevated operation exposes only the fixed receipt-scoped restart verb");
            Check(restart.UseShellExecute && restart.Verb == "runas" && !restart.RedirectStandardOutput && !restart.RedirectStandardError, "Restart requests normal Windows UAC without redirected shell streams");
            Check(restart.WindowStyle == ProcessWindowStyle.Hidden && restart.WorkingDirectory == query.WorkingDirectory, "The elevated helper uses a hidden window and the fixed helper directory");
            Check(typeof(DriverRecoveryClient).GetMethods().Where(m => m.DeclaringType == typeof(DriverRecoveryClient) && !m.IsSpecialName).Select(m => m.Name).Order().SequenceEqual(new[] { "ReadStatusAsync", "RestartAsync" }.Order()), "The client API cannot accept an arbitrary command, helper executable, or receipt path");
            backend.Error = new Win32Exception(1223, "User cancelled test UAC");
            var cancelled = await Reject<Win32Exception>(() => client.RestartAsync());
            Check(cancelled.NativeErrorCode == 1223, "UAC cancellation retains native Windows error 1223");
            backend.Error = null; backend.Result = new(0);
            Check(await client.RestartAsync() == 0, "A cancelled attempt does not poison a later explicit retry");
            var code52 = Status(false, Device(started: false, problem: 52, error: "Windows error 5 (0x00000005): Access denied"));
            backend.Result = Result(code52, 1); read = await client.ReadStatusAsync();
            Check(read is { Ready: false, CanRestart: true, HasSignatureFailure: true }, "Code52 is unhealthy but eligible for one normal PnP request");
            Check(read!.DescribeFailure().Contains("Windows 无法验证驱动签名（Code 52）") && read.DescribeFailure().Contains("Windows error 5") && read.DescribeFailure().Contains("PnP Status 0x00000400"), "Code52 has clear Chinese text while preserving native error and status details");
            Check(read.Devices[0].ProblemCode == 52, "Unhealthy JSON remains available even when the helper exits nonzero");
            var missing = Status(false, Device(present: false));
            Check(!missing.Ready && !missing.CanRestart && missing.DescribeFailure().Contains("设备不存在，请重新安装"), "A missing node is described as missing and cannot request recreation or restart");
            var code14 = new DriverRecoveryStatus(false, true, [Device(problem: 14)]);
            Check(!code14.Ready && code14.DescribeFailure().Contains("Code 14") && code14.DescribeFailure().Contains("重新启动计算机"), "Current Code14 accurately preserves the Windows reboot requirement");
            Check(!Status(true).Ready && !Status(true).CanRestart, "An empty response cannot be treated as a healthy installation");
            Check(!Status(true, Device(started: true), Device(problem: 52)).Ready, "A root success flag cannot hide a partially started device inventory");
            Check(!Status(true, Device(present: false, started: true)).Ready, "A missing device cannot be made ready by an inconsistent started flag");
            Check(!Status(true, Device(started: true, problem: 52)).Ready, "A started flag cannot override a current native problem code");
            Check(!Status(true, Device(started: true, error: "post-query failed")).Ready, "A current native error prevents a false all-started result");
            Check(!Status(false, Device(started: true)).Ready, "The helper aggregate failure is not replaced by a local success assumption");
            foreach (var result in new[] { new DriverRecoveryProcessResult(5, "", "Windows error 5: native fixture"), new(1, "null", "null fixture"), new(1, "{}", "shape fixture"), new(1, "{notjson", "parse fixture") })
            {
                backend.Result = result; var failure = await Reject<InvalidOperationException>(() => client.ReadStatusAsync());
                Check(failure.Message.Contains(result.StandardError), "Missing or invalid JSON retains stderr: " + result.StandardError);
            }
            backend.Result = Result(good);
            Check((await client.ReadStatusAsync())?.Ready == true, "A previous diagnostic error does not cache failure or prevent a fresh query");
            Write(new { passed = Checks.Count, failed = 0, checks = Checks, productionSourceHash = Hash("src/Auralis.App/DriverRecovery.cs"), startedRealProcesses = false, openedDevices = false, instantiatedApplication = false, profileTouched = false });
            Console.WriteLine($"Driver recovery client independent review: {Checks.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { Write(new { passed = Checks.Count, failed = 1, checks = Checks, error = error.ToString(), startedRealProcesses = false }); Console.Error.WriteLine(error); return 1; }
        void Write(object report) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })); }
    }
    private static DriverRecoveryDevice Device(bool present = true, bool started = false, uint problem = 0, string? error = null) => new(@"ROOT\AuralisCable\Input01", present, started, problem, started ? 8u : 0x400u, error);
    private static DriverRecoveryStatus Status(bool allStarted, params DriverRecoveryDevice[] devices) => new(allStarted, false, devices);
    private static DriverRecoveryProcessResult Result(DriverRecoveryStatus status, int code = 0) => new(code, JsonSerializer.Serialize(status, Json));
    private static void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); Checks.Add(label); }
    private static async Task<T> Reject<T>(Func<Task> run) where T : Exception { try { await run(); } catch (T expected) { return expected; } throw new InvalidOperationException("Expected rejection " + typeof(T).Name); }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private sealed class FakeBackend : IDriverRecoveryProcessBackend
    {
        internal bool ReceiptExists = true;
        internal DriverRecoveryProcessResult Result = new(0);
        internal Exception? Error;
        internal readonly List<ProcessStartInfo> Calls = [];
        internal readonly List<string> Files = [];
        public bool FileExists(string path) { Files.Add(path); return ReceiptExists; }
        public Task<DriverRecoveryProcessResult> RunAsync(ProcessStartInfo startInfo) { Calls.Add(startInfo); return Error is null ? Task.FromResult(Result) : Task.FromException<DriverRecoveryProcessResult>(Error); }
    }
}
