using System.IO;
using System.Text.Json;

namespace Auralis.Setup;

/// <summary>Exercises the production pipe transport without entering the installation transaction.</summary>
internal static class SetupTransportProbe
{
    internal static async Task<object> RunAsync()
    {
        // Spaces, Unicode and apostrophes prove ProcessStartInfo argument boundaries survive a round trip.
        var options = new SetupOptions(Path.Combine(Path.GetPathRoot(SetupEngine.DefaultInstallPath)!, "Auralis 探针's 临时", "Auralis"), 1, 10, false, true);
        var existed = Directory.Exists(options.InstallPath) || File.Exists(options.InstallPath);
        var messages = new List<SetupProgress>();
        var progress = new SynchronousProgress(messages.Add);
        var result = await SetupEngine.ProbeTransportAsync(options, progress);
        if (!result.Success) throw new IOException("只读传输探针失败：" + result.Message);
        var echoed = messages.SingleOrDefault(p => p.Stage == "probe-options") ?? throw new InvalidDataException("没有收到子进程的设置回传。");
        var actual = JsonSerializer.Deserialize<SetupOptions>(echoed.Detail, SetupEngine.Json);
        if (actual != options || echoed.Fraction != 0.5) throw new InvalidDataException("子进程设置或进度数值与发送值不一致。");
        if (!messages.Any(p => p.Stage == "传输探针") || !messages.Any(p => p.Stage == "传输探针完成" && p.Fraction == 1)) throw new InvalidDataException("子进程的握手后进度或完成进度缺失。");
        if (!existed && (Directory.Exists(options.InstallPath) || File.Exists(options.InstallPath))) throw new InvalidDataException("只读探针意外创建了安装目录。");
        if (result.InstalledAppPath != null || result.LogPath != null) throw new InvalidDataException("只读探针不应生成已安装应用或日志路径。");
        return new
        {
            success = true,
            mode = "readonly-cross-process-production-transport",
            elevated = false,
            installed = false,
            registryChanged = false,
            devicesChanged = false,
            checks = 7,
            passed = new[] { "production-pipe-acl-and-local-process-launch", "parent-and-worker-pid-authentication", "random-token-handshake", "unicode-space-apostrophe-and-channel-options-roundtrip", "progress-stage-and-fraction-roundtrip", "result-and-worker-exit-roundtrip", "no-install-directory-created" },
            options = actual,
            progress = messages
        };
    }

    private sealed class SynchronousProgress(Action<SetupProgress> report) : IProgress<SetupProgress>
    {
        public void Report(SetupProgress value) => report(value);
    }
}
