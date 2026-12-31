using System.IO;

namespace Auralis.Setup;

internal static class SetupDiagnostics
{
    internal static List<string> RunValidationChecks()
    {
        var passed = new List<string>();
        void Reject(string name, Action action)
        {
            try { action(); } catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException) { passed.Add(name); return; }
            throw new InvalidOperationException("未拒绝不安全参数：" + name);
        }
        foreach (var path in new[] { "../escape.exe", "app/../../escape.exe", "/absolute", "C:/absolute", @"app\escape", "app//duplicate", "app/./file", "app/end.", "app/end " })
            Reject("reject-archive-path:" + path, () => SetupEngine.ValidateEntryPath(path));
        SetupEngine.ValidateEntryPath("app/runtimes/win-x64/native/hostfxr.dll");
        passed.Add("allow-normal-archive-path");
        Reject("reject-relative-install", () => SetupEngine.ValidateOptions(new("relative/Auralis"), false));
        Reject("reject-shared-data-overlap", () => SetupEngine.ValidateOptions(new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis")), false));
        Reject("reject-wrong-install-leaf", () => SetupEngine.ValidateOptions(new(@"C:\Windows"), false));
        Reject("reject-network-install", () => SetupEngine.ValidateOptions(new(@"\\localhost\c$\Auralis"), false));
        Reject("reject-zero-input", () => SetupEngine.ValidateOptions(new(SetupEngine.DefaultInstallPath, 0, 3), false));
        Reject("reject-eleven-output", () => SetupEngine.ValidateOptions(new(SetupEngine.DefaultInstallPath, 3, 11), false));
        foreach (var count in new[] { 1, 3, 10 })
        {
            _ = SetupEngine.ValidateOptions(new(SetupEngine.DefaultInstallPath, count, count), false);
            passed.Add("allow-channel-count:" + count);
        }
        Reject("reject-conflicting-modes", () => CommandLine.Parse(["--worker", "--snapshot", "x.png"]));
        Reject("reject-duplicate-arguments", () => CommandLine.Parse(["--inputs", "1", "--inputs", "10"]));
        Reject("reject-cli-count", () => CommandLine.Parse(["--outputs", "11"]));
        Reject("reject-unknown-arguments", () => CommandLine.Parse(["--silent-install"]));
        if (CommandLine.Parse([]).Options.TrustTestCertificate || !CommandLine.Parse(["--trust-test-certificate"]).Options.TrustTestCertificate) throw new InvalidOperationException("证书信任必须显式选择。");
        passed.Add("test-certificate-consent-default-off-and-explicit-roundtrip");
        var longFailure = SetupEngine.LimitTransportResult(new(false, "Windows Code 52\n" + new string('错', 100000), LogPath: @"C:\ProgramData\Auralis\setup.log", DriverRecoveryPending: true));
        var serializedFailure = System.Text.Json.JsonSerializer.Serialize(new WorkerMessage("result", Result: longFailure));
        if (serializedFailure.Length >= 65536 || !longFailure.Message.StartsWith("Windows Code 52", StringComparison.Ordinal) || longFailure.LogPath != @"C:\ProgramData\Auralis\setup.log" || !longFailure.DriverRecoveryPending || longFailure.Success) throw new InvalidOperationException("长错误必须保留 Windows 原因、日志位置和恢复状态。");
        passed.Add("long-worker-error-preserves-cause-log-and-state-within-pipe-limit");
        Reject("reject-unsafe-cleanup-root", () => SetupEngine.DeleteStagingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Reject("reject-unsafe-cleanup-other-folder", () => SetupEngine.DeleteStagingDirectory(SetupEngine.DefaultInstallPath));
        return passed;
    }
}
