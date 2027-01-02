using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Auralis.Setup;

public sealed record SetupOptions(string InstallPath, int InputCount = 3, int OutputCount = 3, bool CreateShortcuts = true, bool TrustTestCertificate = false, string RecoveryAction = "none", bool RegisterElevatedStartup = false, string? StartupUserSid = null, int? ConfirmedInputCount = null, int? ConfirmedOutputCount = null);
public sealed record SetupProgress(string Stage, string Detail, double? Fraction = null);
public sealed record SetupResult(bool Success, string Message, string? InstalledAppPath = null, string? LogPath = null, bool RebootRequired = false, bool DriverRecoveryPending = false);
public sealed record ExistingInstallation(string InstallPath, int InputCount, int OutputCount, bool AppOnly, string InstallationId);
public sealed record PendingUpdateRecovery(string InstallPath, int InputCount, int OutputCount, string InstallationId, string State, string BackupPath, string RecoveryPath);
public sealed record PayloadFile(string Path, long Length, string Sha256);
public sealed record PayloadMetadata(string Version, bool AppOnly, bool IncludesAsio, long UncompressedBytes, string ZipSha256, PayloadFile[] Files, string DriverSigningMode = "none", string? DriverCertificateSha256 = null, string? BeforeInstall = null, string? AfterInstall = null);
internal sealed record WorkerMessage(string Kind, string? Token = null, SetupProgress? Progress = null, SetupResult? Result = null);

public static class SetupEngine
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly Lazy<PayloadMetadata> Metadata = new(ReadMetadata);
    public static PayloadMetadata PayloadInfo => Metadata.Value;
    public static string DefaultInstallPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Auralis");
    public static bool CanRegisterElevatedStartup
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return true;
            // A split administrator token hides deny-only groups from Groups.
            // TokenElevationTypeLimited identifies its unelevated account.
            return GetTokenInformation(identity.AccessToken, 18, out var elevationType, sizeof(int), out _) && elevationType == 3;
        }
    }
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int information, int length, out int returnedLength);
    public static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    internal static Stream OpenPayload() => Assembly.GetExecutingAssembly().GetManifestResourceStream("Auralis.Setup.Payload.zip") ?? throw new InvalidDataException("安装包未嵌入应用文件。请使用 Build-Installer.ps1 构建。");
    private static PayloadMetadata ReadMetadata()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Auralis.Setup.Payload.json") ?? throw new InvalidDataException("安装包清单缺失。");
        var info = JsonSerializer.Deserialize<PayloadMetadata>(stream, Json) ?? throw new InvalidDataException("安装包清单无效。");
        if (info.Files is not { Length: > 0 and <= 10000 } || info.UncompressedBytes <= 0 || info.UncompressedBytes > 4L * 1024 * 1024 * 1024 || info.ZipSha256.Length != 64) throw new InvalidDataException("安装包大小或文件清单无效。");
        if (info.Files.Sum(f => f.Length) != info.UncompressedBytes || info.Files.Any(f => f.Length < 0 || f.Sha256.Length != 64)) throw new InvalidDataException("安装包文件长度无效。");
        if (info.DriverSigningMode is not ("none" or "trusted" or "test-self-signed") || (info.AppOnly && info.DriverSigningMode != "none") || (!info.AppOnly && info.DriverSigningMode == "none")) throw new InvalidDataException("驱动签名模式无效。");
        if (info.DriverSigningMode == "test-self-signed" && (info.DriverCertificateSha256 is not { Length: 64 } || !info.DriverCertificateSha256.All(Uri.IsHexDigit))) throw new InvalidDataException("测试证书指纹无效。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in info.Files)
        {
            ValidateEntryPath(file.Path);
            if (!paths.Add(file.Path)) throw new InvalidDataException("安装包包含重复文件。");
        }
        return info;
    }

    public static string ValidateOptions(SetupOptions options, bool checkExisting = true, bool requireChannelConfirmation = false)
    {
        if (options.RecoveryAction is not ("none" or "restore-application" or "recover-driver" or "cleanup-committed")) throw new ArgumentException("恢复操作无效。");
        if (options.RegisterElevatedStartup && options.RecoveryAction != "none") throw new ArgumentException("恢复操作不能新建管理员自启动。");
        if (options.StartupUserSid is not null) _ = new SecurityIdentifier(options.StartupUserSid);
        if (options.InputCount is < 1 or > 10 || options.OutputCount is < 1 or > 10) throw new ArgumentException("输入与输出通道数量必须为 1–10。");
        var raw = options.InstallPath?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.Length > 200) throw new ArgumentException("请选择本地磁盘上的完整安装路径（不超过 200 个字符）。");
        var path = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetFileName(path), "Auralis", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("安装文件夹名称必须为 Auralis。浏览时会自动添加此文件夹。");
        foreach (var part in path[3..].Split(Path.DirectorySeparatorChar))
            if (string.IsNullOrEmpty(part) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith('.') || part.EndsWith(' ')) throw new ArgumentException("安装路径包含不支持的字符或文件夹名称。");
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis");
        if (Overlaps(path, data)) throw new ArgumentException("安装路径不能与 Auralis 的 ProgramData 配置文件夹重叠。");
        AssertNoReparsePath(path);
        if (checkExisting)
        {
            if (options.RecoveryAction != "none")
            {
                var recovery = GetPendingRecovery() ?? throw new IOException("没有待恢复的更新。请重新打开安装程序。");
                if (!path.Equals(recovery.InstallPath, StringComparison.OrdinalIgnoreCase)) throw new IOException("恢复操作只能用于原安装位置：" + recovery.InstallPath);
                if ((recovery.State is "commit-ready" or "committed") != (options.RecoveryAction == "cleanup-committed")) throw new IOException("恢复操作与待处理更新状态不匹配，请重新打开安装程序。");
            }
            else
            {
            var existing = GetExistingInstallation();
            if (existing is not null)
            {
                if (!path.Equals(existing.InstallPath, StringComparison.OrdinalIgnoreCase)) throw new IOException("已安装 Auralis。请沿用原安装位置进行更新：" + existing.InstallPath);
                if (requireChannelConfirmation && ChannelChangeRequest.IsChanged(existing, options) &&
                    (options.ConfirmedInputCount != existing.InputCount || options.ConfirmedOutputCount != existing.OutputCount))
                    throw new IOException("驱动通道配置已变化，请重新核对当前数量并确认后重试。");
                if (!existing.AppOnly && PayloadInfo.AppOnly) throw new IOException("已有完整驱动版本，请使用完整安装包更新。");
            }
            else if (File.Exists(path) || Directory.Exists(path)) throw new IOException("该文件夹缺少匹配的 Auralis 安装记录，已保留原文件。请选择空文件夹或恢复安装记录。");
            }
        }
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed) throw new IOException("请选择可用的本地固定磁盘。");
        return path;
    }
    public static PendingUpdateRecovery? GetPendingRecovery()
    {
        var dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis");
        var transactionPath = Path.Combine(dataPath, "update-transaction.json");
        AssertNoReparsePath(transactionPath);
        if (!File.Exists(transactionPath)) return null;
        try
        {
            using var transaction = JsonDocument.Parse(File.ReadAllText(transactionPath, Encoding.UTF8));
            var record = transaction.RootElement;
            string Field(string name) => record.GetProperty(name).GetString() ?? "";
            var path = Field("installPath");
            var id = Field("installationId");
            var state = Field("state");
            if (record.GetProperty("schemaVersion").GetInt32() != 1 || !Guid.TryParse(id, out _) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.GetFileName(path).Equals("Auralis", StringComparison.OrdinalIgnoreCase) || state is not ("prepared" or "files-replaced" or "application-restored-driver-pending" or "driver-restored" or "files-restored" or "commit-ready" or "committed")) throw new InvalidDataException("更新恢复记录无效。");
            path = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            AssertNoReparsePath(path);
            var parent = Path.GetDirectoryName(path)!;
            var backup = Field("backupPath");
            var suffix = Path.GetFileName(backup);
            const string prefix = "Auralis.UpdateBackup-";
            if (!suffix.StartsWith(prefix, StringComparison.Ordinal) || suffix.Length != prefix.Length + 32 || !suffix[prefix.Length..].All(Uri.IsHexDigit)) throw new InvalidDataException("更新备份目录记录无效。");
            suffix = suffix[prefix.Length..];
            foreach (var entry in new[] { ("backupPath", "Auralis.UpdateBackup-"), ("stagingPath", "Auralis.UpdateStaging-"), ("recoveryPath", "Auralis.UpdateRecovery-") })
            {
                var recorded = Field(entry.Item1);
                var expected = Path.Combine(parent, entry.Item2 + suffix);
                if (!Path.IsPathFullyQualified(recorded) || !Path.GetFullPath(recorded).TrimEnd(Path.DirectorySeparatorChar).Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("恢复目录与原安装位置不匹配。");
                AssertNoReparsePath(recorded);
            }
            var manifestPath = Path.Combine(dataPath, "installation.json");
            AssertNoReparsePath(manifestPath);
            using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            var value = manifest.RootElement;
            if (value.GetProperty("installationId").GetString() != id || !Path.GetFullPath(value.GetProperty("installPath").GetString() ?? "").TrimEnd(Path.DirectorySeparatorChar).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("恢复记录不属于现有安装。");
            int inputs = value.GetProperty("inputCount").GetInt32(), outputs = value.GetProperty("outputCount").GetInt32();
            if (inputs is < 1 or > 10 || outputs is < 1 or > 10) throw new InvalidDataException("恢复通道记录无效。");
            return new(path, inputs, outputs, id, state, backup, Field("recoveryPath"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new IOException("无法安全读取更新恢复记录。尚未更改任何文件，请保留安装目录及其备份。记录：" + transactionPath + "\n" + error.Message, error);
        }
    }
    public static ExistingInstallation? GetExistingInstallation()
    {
        var transaction = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis", "update-transaction.json");
        AssertNoReparsePath(transaction);
        if (File.Exists(transaction))
        {
            string details = "";
            try
            {
                using var pending = JsonDocument.Parse(File.ReadAllText(transaction, Encoding.UTF8));
                static string Field(JsonElement element, string name) => element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "未记录";
                details = "\n状态：" + Field(pending.RootElement, "state") + "\n安装目录：" + Field(pending.RootElement, "installPath") + "\n旧应用备份：" + Field(pending.RootElement, "backupPath") + "\n恢复资料：" + Field(pending.RootElement, "recoveryPath");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            throw new IOException("上次更新保留了记录：" + transaction + details + "\n请保留这些位置的文件，处理恢复或已完成更新的清理后再重试。");
        }
        var manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis", "installation.json");
        AssertNoReparsePath(manifest);
        if (!File.Exists(manifest)) return null;
        using var data = JsonDocument.Parse(File.ReadAllText(manifest, Encoding.UTF8));
        var value = data.RootElement;
        var rawPath = value.GetProperty("installPath").GetString() ?? "";
        if (!Path.IsPathFullyQualified(rawPath) || rawPath.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("已有安装位置记录无效，请保留安装记录以供恢复。");
        string path = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.GetFileName(path).Equals("Auralis", StringComparison.OrdinalIgnoreCase)) throw new IOException("已有安装位置记录无效，请保留安装记录以供恢复。");
        AssertNoReparsePath(path);
        var markerPath = Path.Combine(path, ".auralis-installation.json");
        AssertNoReparsePath(markerPath);
        if (!File.Exists(markerPath)) throw new IOException("已有安装的目录标记缺失，请先恢复安装目录；用户场景与设置已保留。");
        using var marker = JsonDocument.Parse(File.ReadAllText(markerPath, Encoding.UTF8));
        string id = value.GetProperty("installationId").GetString() ?? "";
        int inputs = value.GetProperty("inputCount").GetInt32(), outputs = value.GetProperty("outputCount").GetInt32();
        bool appOnly = value.GetProperty("appOnly").GetBoolean();
        if (value.GetProperty("schemaVersion").GetInt32() != 1 || marker.RootElement.GetProperty("schemaVersion").GetInt32() != 1 || !Guid.TryParse(id, out _) || inputs is < 1 or > 10 || outputs is < 1 or > 10
            || marker.RootElement.GetProperty("installationId").GetString() != id
            || !Path.GetFullPath(marker.RootElement.GetProperty("installPath").GetString() ?? "").TrimEnd(Path.DirectorySeparatorChar).Equals(path, StringComparison.OrdinalIgnoreCase)
            || marker.RootElement.GetProperty("inputCount").GetInt32() != inputs || marker.RootElement.GetProperty("outputCount").GetInt32() != outputs || marker.RootElement.GetProperty("appOnly").GetBoolean() != appOnly)
            throw new IOException("已有安装记录不一致，尚未更改任何文件。请保留 ProgramData\\Auralis 与安装目录以供恢复。");
        if (!appOnly)
        {
            var receiptPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auralis", "driver-receipt.json");
            AssertNoReparsePath(receiptPath);
            using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath, Encoding.UTF8));
            var current = receipt.RootElement;
            if (current.GetProperty("inputCount").GetInt32() != inputs || current.GetProperty("outputCount").GetInt32() != outputs || current.GetProperty("transactionState").GetString() != "complete")
                throw new IOException("驱动收据与安装数量不一致，请先恢复安装记录。");
            // Query the signed package helper during the explicit pre-install check.
            // It reads the current receipt-owned device identities without changing them.
            var probe = new ProcessStartInfo(Path.Combine(path, "helper", "Auralis.DeviceSetup.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "driver-status", "--receipt", receiptPath }) probe.ArgumentList.Add(argument);
            using var process = Process.Start(probe) ?? throw new IOException("无法读取已安装驱动配置。");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000)) { process.Kill(); throw new IOException("读取驱动配置超时，请重试。"); }
            var output = stdout.GetAwaiter().GetResult();
            var error = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new IOException("读取驱动配置失败：" + error);
            using var status = JsonDocument.Parse(output);
            var devices = status.RootElement.GetProperty("devices").EnumerateArray().ToArray();
            var expected = current.GetProperty("devices").EnumerateArray().Select(device => device.GetProperty("instanceId").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (devices.Length != inputs + outputs || expected.Count != devices.Length || devices.Any(device => !device.GetProperty("present").GetBoolean() || !expected.Remove(device.GetProperty("instanceId").GetString())))
                throw new IOException("当前驱动设备与安装收据不一致，请先修复缺失设备。");
        }
        return new(path, inputs, outputs, appOnly, id);
    }
    private static bool Overlaps(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static void AssertNoReparsePath(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
            if ((Directory.Exists(current.FullName) || File.Exists(current.FullName)) && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException("路径中包含符号链接或目录联接：" + current.FullName);
    }
    internal static void ValidateEntryPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 220 || name.Contains('\\') || name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(p => string.IsNullOrEmpty(p) || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.EndsWith('.') || p.EndsWith(' '))) throw new InvalidDataException("安装包包含不安全的相对路径。");
    }

    public static Task<SetupResult> InstallAsync(SetupOptions options, IProgress<SetupProgress> progress) => RunTransportAsync(options, progress, probeOnly: false);
    internal static Task<SetupResult> ProbeTransportAsync(SetupOptions options, IProgress<SetupProgress> progress) => RunTransportAsync(options, progress, probeOnly: true);
    private static async Task<SetupResult> RunTransportAsync(SetupOptions options, IProgress<SetupProgress> progress, bool probeOnly)
    {
        try
        {
            if (!probeOnly && options.RegisterElevatedStartup)
            {
                if (!CanRegisterElevatedStartup) throw new InvalidOperationException("当前登录账户需属于本机管理员组，才能注册管理员自启动。可以取消勾选后继续安装。");
                using var identity = WindowsIdentity.GetCurrent();
                options = options with { StartupUserSid = identity.User!.Value };
            }
            options = options with { InstallPath = ValidateOptions(options, checkExisting: !probeOnly, requireChannelConfirmation: !probeOnly) };
            if (!probeOnly && options.RecoveryAction == "none" && PayloadInfo.DriverSigningMode == "test-self-signed" && !options.TrustTestCertificate) throw new ArgumentException("安装测试签名驱动前，请明确同意信任本安装包的测试证书。");
            if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("此安装程序需要 64 位 Windows。");
            // The visible UI stays unelevated; only this copy of our own EXE runs the transaction.
            progress.Report(probeOnly ? new("传输探针准备", "只验证本地进程通信，不请求管理员权限或执行安装。") : new("等待授权", "请在 Windows 用户帐户控制窗口中允许安装。"));
            var name = "Auralis.Setup." + Guid.NewGuid().ToString("N");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            await using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security);
            using var connectTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var connection = pipe.WaitForConnectionAsync(connectTimeout.Token);
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = !probeOnly, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = probeOnly };
            if (!probeOnly) start.Verb = "runas";
            foreach (var arg in new[] { "--worker", "--pipe", name, "--token", token, "--parent", Environment.ProcessId.ToString(), "--path", options.InstallPath, "--inputs", options.InputCount.ToString(), "--outputs", options.OutputCount.ToString() }) start.ArgumentList.Add(arg);
            if (!options.CreateShortcuts) start.ArgumentList.Add("--no-shortcuts");
            if (options.TrustTestCertificate) start.ArgumentList.Add("--trust-test-certificate");
            if (options.RegisterElevatedStartup) start.ArgumentList.Add("--register-elevated-startup");
            if (options.ConfirmedInputCount is { } confirmedInputs && options.ConfirmedOutputCount is { } confirmedOutputs)
            {
                start.ArgumentList.Add("--confirmed-input-count"); start.ArgumentList.Add(confirmedInputs.ToString());
                start.ArgumentList.Add("--confirmed-output-count"); start.ArgumentList.Add(confirmedOutputs.ToString());
            }
            if (options.StartupUserSid is { } userSid) { start.ArgumentList.Add("--startup-user-sid"); start.ArgumentList.Add(userSid); }
            if (options.RecoveryAction != "none") { start.ArgumentList.Add("--recovery-action"); start.ArgumentList.Add(options.RecoveryAction); }
            if (probeOnly) start.ArgumentList.Add("--transport-probe");
            using var worker = await Task.Run(() => Process.Start(start)) ?? throw new IOException("无法启动安装服务。");
            var exit = worker.WaitForExitAsync();
            if (await Task.WhenAny(connection, exit) != connection) throw new IOException("安装服务启动后提前退出，请重新运行安装程序。");
            await connection;
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) || clientId != worker.Id) throw new IOException("安装进程身份验证失败。");
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            using var helloTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var hello = JsonSerializer.Deserialize<WorkerMessage>(await reader.ReadLineAsync(helloTimeout.Token) ?? "", Json);
            if (hello?.Kind != "hello" || hello.Token != token) throw new IOException("安装进程握手失败。");
            await writer.WriteLineAsync(token);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Length > 65536) throw new InvalidDataException("安装服务消息过长。");
                var message = JsonSerializer.Deserialize<WorkerMessage>(line, Json);
                if (message?.Kind == "progress" && message.Progress != null) progress.Report(message.Progress);
                if (message?.Kind == "result" && message.Result != null) { await exit; return message.Result; }
            }
            throw new IOException("安装服务连接已中断。请检查安装日志后重试。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return new(false, "已取消管理员授权。尚未开始安装，可以重新点击安装。"); }
        catch (Exception ex) { return new(false, ex.Message); }
    }

    internal static async Task<int> RunWorkerAsync(SetupOptions options, string pipeName, string token, int parent, bool probeOnly = false)
    {
        if ((!probeOnly && !IsAdministrator) || !pipeName.StartsWith("Auralis.Setup.", StringComparison.Ordinal) || pipeName.Length != 46 || token.Length != 64 || parent <= 0) return 2;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(30000);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) || serverId != parent) return 3;
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new WorkerMessage("hello", token), CompactJson));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (await reader.ReadLineAsync(timeout.Token) != token) return 3;
        var progress = new DirectProgress(p => { try { writer.WriteLine(JsonSerializer.Serialize(new WorkerMessage("progress", Progress: p), CompactJson)); } catch (IOException) { /* Finish an in-flight transaction even if the UI closes unexpectedly. */ } });
        SetupResult result;
        if (probeOnly)
        {
            // This branch shares the production transport and can never call the installation transaction.
            options = options with { InstallPath = ValidateOptions(options, checkExisting: false) };
            progress.Report(new("传输探针", "客户端与服务器 PID、随机令牌握手已通过。"));
            progress.Report(new("probe-options", JsonSerializer.Serialize(options, CompactJson), 0.5));
            progress.Report(new("传输探针完成", "未创建目录、启动安装脚本或更改系统设置。", 1));
            result = new(true, "只读跨进程传输探针已完成。");
        }
        else result = await InstallElevatedAsync(options, progress);
        result = LimitTransportResult(result);
        try { await writer.WriteLineAsync(JsonSerializer.Serialize(new WorkerMessage("result", Result: result), CompactJson)); } catch (IOException) { }
        return result.Success ? 0 : 1;
    }
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };
    internal static SetupResult LimitTransportResult(SetupResult result)
    {
        // JSON may expand a UTF-16 character to six ASCII bytes. Keep the first
        // Windows error and the log location within the authenticated line limit.
        const int maximumMessageCharacters = 6000;
        if (result.Message.Length <= maximumMessageCharacters) return result;
        return result with { Message = result.Message[..maximumMessageCharacters] + "\n详细信息较长，完整原始错误已保存在安装日志。" + (result.LogPath is null ? "" : "\n日志：" + result.LogPath) };
    }
    private sealed class DirectProgress(Action<SetupProgress> report) : IProgress<SetupProgress> { public void Report(SetupProgress value) => report(value); }

    private static async Task<SetupResult> InstallElevatedAsync(SetupOptions options, IProgress<SetupProgress> progress)
    {
        string? staging = null, logPath = null;
        StreamWriter? log = null;
        try
        {
            options = options with { InstallPath = ValidateOptions(options, requireChannelConfirmation: true) };
            var info = PayloadInfo;
            if (options.RecoveryAction == "none" && info.DriverSigningMode == "test-self-signed" && !options.TrustTestCertificate) throw new InvalidOperationException("尚未同意信任本包的测试证书。");
            var systemDrive = new DriveInfo(Path.GetPathRoot(DefaultInstallPath)!);
            var targetDrive = new DriveInfo(Path.GetPathRoot(options.InstallPath)!);
            var required = info.UncompressedBytes + 128L * 1024 * 1024;
            if (systemDrive.AvailableFreeSpace < required || targetDrive.AvailableFreeSpace < required || (systemDrive.Name.Equals(targetDrive.Name, StringComparison.OrdinalIgnoreCase) && systemDrive.AvailableFreeSpace < 2 * required)) throw new IOException("磁盘可用空间不足。请为解包和安装各保留至少 " + Math.Ceiling(required / 1048576d) + " MB。");
            staging = CreateStagingDirectory();
            logPath = Path.Combine(staging, "setup.log");
            log = new StreamWriter(logPath, false, new UTF8Encoding(false)) { AutoFlush = true };
            await log.WriteLineAsync($"Auralis {info.Version} | {DateTimeOffset.Now:O} | appOnly={info.AppOnly}");
            await log.WriteLineAsync(JsonSerializer.Serialize(options, CompactJson));
            progress.Report(new("校验安装包", "正在验证内嵌安装文件的 SHA-256。"));
            await VerifyArchiveHashAsync();
            var payload = Path.Combine(staging, "payload");
            Directory.CreateDirectory(payload);
            await ExtractVerifiedAsync(payload, progress);
            progress.Report(new("安装应用", "正在复制程序、保存通道配置并创建卸载入口。"));
            var script = Path.Combine(payload, "scripts", "Install-Auralis.ps1");
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\WindowsPowerShell\v1.0\powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            // EncodedCommand is UTF-16LE PowerShell source; values are single-quoted with quote escaping.
            static string Ps(string text) => "'" + text.Replace("'", "''") + "'";
            var recovery = options.RecoveryAction != "none";
            var command = "$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false);try { & " + Ps(script) + " -InputCount " + options.InputCount + " -OutputCount " + options.OutputCount + " -InstallPath " + Ps(options.InstallPath) + " -PayloadRoot " + Ps(payload) + (recovery ? " -RecoveryAction " + Ps(options.RecoveryAction) : (info.AppOnly ? " -AppOnly" : "") + (info.DriverSigningMode == "test-self-signed" ? " -TestSigned -TrustTestCertificate" : "") + (!options.CreateShortcuts ? " -NoShortcut" : "") + (options.ConfirmedInputCount is { } confirmedInputs && options.ConfirmedOutputCount is { } confirmedOutputs ? " -ConfirmChannelChange -ExpectedInputCount " + confirmedInputs + " -ExpectedOutputCount " + confirmedOutputs : "") + (options.RegisterElevatedStartup ? " -RegisterElevatedStartup -StartupUserSid " + Ps(options.StartupUserSid ?? throw new InvalidOperationException("缺少启动项所属用户。")) : "")) + "; exit 0 } catch { [Console]::Error.WriteLine($_.Exception.Message);exit 1 }";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("无法启动安装事务。");
            var errors = process.StandardError.ReadToEndAsync();
            var rebootRequired = false;
            var driverRecoveryPending = false;
            string? startupWarning = null;
            var startupRegistered = false;
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                await BestEffortWriteAsync(log, line);
                if (line.StartsWith("AURALIS_PROGRESS|restart-required|", StringComparison.Ordinal)) rebootRequired = true;
                if (line.StartsWith("AURALIS_STARTUP|warning|", StringComparison.Ordinal)) startupWarning = line[24..];
                if (line.StartsWith("AURALIS_STARTUP|registered|", StringComparison.Ordinal)) startupRegistered = true;
                if (line.StartsWith("AURALIS_RECOVERY|application-restored-driver-pending", StringComparison.Ordinal)) driverRecoveryPending = true;
                if (line.StartsWith("AURALIS_PROGRESS|", StringComparison.Ordinal)) progress.Report(TranslateBackendProgress(line));
            }
            await process.WaitForExitAsync();
            var error = await errors;
            if (!string.IsNullOrWhiteSpace(error)) await BestEffortWriteAsync(log, error);
            if (process.ExitCode != 0) throw new IOException((recovery ? "恢复尚未完成，现有恢复资料已保留。" : "安装未完成，安装事务已尝试回滚。") + (string.IsNullOrWhiteSpace(error) ? "请查看日志。" : "\n" + error.Trim()));
            if (driverRecoveryPending)
            {
                await BestEffortWriteAsync(log, "Previous application restored. Driver recovery remains pending.");
                await BestEffortDisposeAsync(log); log = null;
                return new(false, "旧应用已恢复。驱动恢复尚未完成，音频设备仍可能不可用。新旧驱动包和恢复记录均已保留；可选择“重试驱动恢复”查看 Windows 的实际结果。", LogPath: logPath, RebootRequired: rebootRequired, DriverRecoveryPending: true);
            }
            var app = Path.Combine(options.InstallPath, "app", "Auralis.exe");
            if (!File.Exists(app) || !File.Exists(Path.Combine(options.InstallPath, ".auralis-installation.json"))) throw new IOException("安装服务未生成完整安装记录，请查看日志。");
            // Backend ownership records are committed. Optional diagnostics must not turn success into failure.
            await BestEffortWriteAsync(log, "Installation completed.");
            await BestEffortDisposeAsync(log); log = null;
            var installedLog = Path.Combine(options.InstallPath, "setup.log");
            var logCopied = false;
            try { File.Copy(logPath, installedLog, false); logPath = installedLog; logCopied = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            // Preserve the only available log if moving it into the installed directory failed.
            if (logCopied)
                try { DeleteStagingDirectory(staging); } catch (IOException) { /* A locked staging file can be cleaned after reboot. */ } catch (UnauthorizedAccessException) { }
            progress.Report(new("安装完成", rebootRequired ? "需要重启 Windows，重启后再使用音频设备。" : "通道配置已保存，可启动 Auralis。", 1));
            var completion = options.RecoveryAction == "cleanup-committed" ? "已完成更新的遗留文件已清理。" : recovery ? "旧版 Auralis 与安装记录已恢复。" : "Auralis 已安装完成。";
            if (rebootRequired && !recovery && !string.IsNullOrWhiteSpace(info.AfterInstall))
                completion += "驱动还需重启，未执行收尾命令。重启后不会自动补执行。";
            if (startupRegistered) completion += " 管理员自启动已注册，更新保留已有启动开关。";
            if (startupWarning is not null) completion += " 管理员自启动未注册成功，已有设置已保留。可重新运行安装器并勾选此项重试。详情：" + startupWarning;
            return new(true, completion + (rebootRequired ? "请重启 Windows 后再打开控制台。" : ""), options.RecoveryAction == "cleanup-committed" ? null : app, logPath, rebootRequired);
        }
        catch (Exception ex)
        {
            if (log != null) { await BestEffortWriteAsync(log, ex.ToString()); await BestEffortDisposeAsync(log); }
            return new(false, ex.Message, LogPath: logPath);
        }
    }
    private static async Task BestEffortWriteAsync(StreamWriter log, string message)
    {
        try { await log.WriteLineAsync(message); } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ObjectDisposedException) { }
    }
    private static async Task BestEffortDisposeAsync(StreamWriter log)
    {
        try { await log.DisposeAsync(); } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ObjectDisposedException) { }
    }

    private static SetupProgress TranslateBackendProgress(string line)
    {
        var parts = line.Split('|', 3);
        return (parts.Length > 1 ? parts[1] : "") switch
        {
            "validate" => new("准备安装", "正在验证安装文件并准备安装事务。"),
            "copy" => new("安装应用", "正在复制控制台、音频引擎与自带运行时。"),
            "upgrade-stop" => new("准备更新", "正在正常退出旧版 Auralis 并释放音频设备。"),
            "upgrade-backup" => new("备份旧版本", "保留旧应用与安装记录，用户场景和设置保持原位。"),
            "upgrade-driver" => new("更新虚拟驱动", "正在更新原有设备实例，不重复创建已有通道。"),
            "upgrade-reload" => new("连接音频设备", "正在检查驱动并恢复未启动设备，随后核对通道名称；打开应用后自动连接音频引擎。"),
            "upgrade-rollback" => new("恢复旧应用", "更新未完成，正在恢复旧应用与安装记录。"),
            "recovery-application" => new("恢复旧应用", "只还原应用组件；驱动包与恢复记录保持原位。"),
            "recovery-driver" => new("重试驱动恢复", "由 Windows 恢复旧驱动绑定，保留实际失败原因。"),
            "recovery-complete" => new("恢复旧安装", "正在恢复旧应用与安装记录，用户场景和设置保持原位。"),
            "driver" => new("安装驱动", "正在通过设备安装服务配置音频端点。"),
            "certificate" => new("安装测试证书", "按已确认的证书指纹配置测试驱动信任。"),
            "restart-required" => new("需要重启 Windows", "安装完成后请手动重启，再使用新音频设备。"),
            "shortcuts" => new("创建快捷方式", "正在配置开始菜单与桌面入口。"),
            "startup" => new("注册管理员自启动", "正在为本次安装的用户配置登录启动，保留已有启动开关。"),
            "register" => new("保存安装信息", "正在保存通道上限并注册 Windows 卸载入口。"),
            "complete" => new("完成安装事务", "正在保存日志并清理临时安装文件。"),
            _ => new("安装应用", "正在完成安装事务。")
        };
    }

    internal static string CreateStagingDirectory()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Auralis.Setup-" + Guid.NewGuid().ToString("N"));
        AssertNoReparsePath(path);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("临时目录已经存在。");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(admins);
        foreach (var sid in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        return path;
    }
    internal static void DeleteStagingDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.Equals(Path.GetDirectoryName(full), parent, StringComparison.OrdinalIgnoreCase) || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(full), "^Auralis[.]Setup-[0-9a-f]{32}$")) throw new IOException("临时文件夹清理路径校验失败。");
        AssertNoReparsePath(full);
        foreach (var entry in Directory.EnumerateFileSystemEntries(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })) if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new IOException("临时文件夹中存在符号链接，已保留以供检查。");
        Directory.Delete(full, true);
    }
    internal static async Task VerifyArchiveHashAsync()
    {
        using var stream = OpenPayload();
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
        if (!hash.Equals(PayloadInfo.ZipSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装包完整性校验失败，请重新获取安装程序。");
    }
    internal static async Task ExtractVerifiedAsync(string destination, IProgress<SetupProgress>? progress = null)
    {
        var info = PayloadInfo;
        AssertNoReparsePath(destination);
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var expected = info.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        using var stream = OpenPayload();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count != expected.Count) throw new InvalidDataException("安装包文件数量不匹配。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long done = 0;
        foreach (var entry in archive.Entries)
        {
            ValidateEntryPath(entry.FullName);
            if (!seen.Add(entry.FullName) || !expected.TryGetValue(entry.FullName, out var file) || file.Length != entry.Length) throw new InvalidDataException("安装包条目与清单不匹配：" + entry.FullName);
            var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装包文件越过目标文件夹。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            AssertNoReparsePath(Path.GetDirectoryName(target)!);
            using (var input = entry.Open())
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long copied = 0;
                int count;
                while ((count = await input.ReadAsync(buffer)) > 0)
                {
                    copied += count;
                    if (copied > file.Length) throw new InvalidDataException("安装包文件超过预期长度。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count));
                }
                if (copied != file.Length || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装文件校验失败：" + entry.FullName);
            }
            done += file.Length;
            progress?.Report(new("解包并校验", $"{Math.Round(done / 1048576d):0} / {Math.Ceiling(info.UncompressedBytes / 1048576d):0} MB · {entry.FullName}", (double)done / info.UncompressedBytes));
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
