using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Auralis.Core.Asio;

public sealed record AsioDriverInfo(string Id, string Name)
{
    public override string ToString() => Name;
}
public sealed record AsioChannelInfo(int Index, bool IsInput, string Name, int SampleType, bool Supported);
public sealed record AsioDriverCapabilities(string Name, int InputChannels, int OutputChannels, double SampleRate,
    int MinimumBufferFrames, int MaximumBufferFrames, int PreferredBufferFrames, int BufferGranularity,
    int InputLatencyFrames, int OutputLatencyFrames, int[] SupportedRates, AsioChannelInfo[] Channels);
public sealed record AsioSessionSettings
{
    public required string DriverId { get; init; }
    public int SampleRate { get; init; } = 48000;
    public int CaptureChannels { get; init; } = 6;
    public int RenderChannels { get; init; } = 6;
    public int BufferFrames { get; init; } = 256;
    public string? HelperPath { get; init; }
}

public static class AsioDriverCatalog
{
    public static IReadOnlyList<AsioDriverInfo> Enumerate()
    {
        var drivers = new Dictionary<string, AsioDriverInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var asio = root.OpenSubKey(@"SOFTWARE\ASIO");
            if (asio is null) continue;
            foreach (string name in asio.GetSubKeyNames())
            {
                using var key = asio.OpenSubKey(name);
                if (key?.GetValue("CLSID") is not string id || !Guid.TryParse(id, out var guid)) continue;
                string canonical = guid.ToString("B").ToUpperInvariant();
                drivers[canonical] = new(canonical, key.GetValue("Description") as string ?? name);
            }
        }
        return drivers.Values.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}

/// <summary>Isolates a third-party ASIO driver in a dedicated x64 native helper process.</summary>
public sealed class AsioHostSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly Process _process;
    private readonly Task<string> _errors;
    private readonly Task<string> _output;
    private bool _disposed;
    public AsioBridge Bridge { get; }
    public bool HasExited => _process.HasExited;
    public string LastError => _errors.IsCompletedSuccessfully ? _errors.Result.Trim() : string.Empty;

    private AsioHostSession(Process process, AsioBridge bridge)
    { _process = process; Bridge = bridge; _errors = process.StandardError.ReadToEndAsync(); _output = process.StandardOutput.ReadToEndAsync(); }

    public static string? FindHelper()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            foreach (string relative in new[] { "Auralis.AsioHost.exe", Path.Combine("asio", "Auralis.AsioHost.exe"), Path.Combine("artifacts", "asio", "Auralis.AsioHost.exe") })
            {
                string path = Path.Combine(directory.FullName, relative);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    public static AsioHostSession Start(AsioSessionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Guid.TryParse(settings.DriverId, out _)) throw new ArgumentException("Select an installed x64 ASIO driver.", nameof(settings));
        string helper = ResolveHelper(settings.HelperPath);
        var bridge = AsioBridge.Open(@"Local\Auralis.Host." + Guid.NewGuid().ToString("N"), settings.SampleRate, settings.CaptureChannels, settings.RenderChannels, settings.BufferFrames);
        try
        {
            bridge.SetEngineRunning(true);
            var info = StartInfo(helper, "--run", "--clsid", settings.DriverId, "--map", bridge.MappingName, "--rate", settings.SampleRate.ToString(),
                "--capture-channels", settings.CaptureChannels.ToString(), "--render-channels", settings.RenderChannels.ToString(), "--block", settings.BufferFrames.ToString());
            var process = Process.Start(info) ?? throw new InvalidOperationException("The ASIO helper could not start.");
            return new(process, bridge);
        }
        catch { bridge.Dispose(); throw; }
    }

    public async Task WaitUntilRunningAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = Bridge.GetStatus();
            if (state.NativeState == AsioNativeState.Running) return;
            if (state.ErrorCode != 0) throw new InvalidOperationException(state.ErrorMessage);
            if (_process.HasExited) throw new InvalidOperationException(string.IsNullOrWhiteSpace(LastError) ? "The ASIO driver exited before starting." : LastError);
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("The ASIO driver did not start within the requested timeout.");
    }

    public static async Task<AsioDriverCapabilities> ProbeAsync(string driverId, string? helperPath = null, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(driverId, out _)) throw new ArgumentException("Invalid ASIO driver ID.", nameof(driverId));
        string json = await RunHelperAsync(ResolveHelper(helperPath), new[] { "--probe", "--clsid", driverId }, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<AsioDriverCapabilities>(json, JsonOptions) ?? throw new InvalidOperationException("The ASIO driver returned no capability report.");
    }

    public static Task OpenControlPanelAsync(string driverId, string? helperPath = null, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(driverId, out _)) throw new ArgumentException("Invalid ASIO driver ID.", nameof(driverId));
        return RunHelperAsync(ResolveHelper(helperPath), new[] { "--control-panel", "--clsid", driverId }, cancellationToken);
    }

    private static async Task<string> RunHelperAsync(string helper, string[] arguments, CancellationToken cancellationToken)
    {
        using var process = Process.Start(StartInfo(helper, arguments)) ?? throw new InvalidOperationException("Cannot start the ASIO helper.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken), error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch { TerminateOwnHelper(process); throw; }
        string text = await output.ConfigureAwait(false), errors = await error.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(errors) ? $"ASIO helper exited with code {process.ExitCode}." : errors.Trim());
        return text;
    }
    private static string ResolveHelper(string? path)
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("The ASIO helper requires an x64 application.");
        path ??= FindHelper();
        if (path is null || !File.Exists(path)) throw new FileNotFoundException("Build or install the Auralis ASIO native component first.", path);
        return Path.GetFullPath(path);
    }
    private static ProcessStartInfo StartInfo(string helper, params string[] arguments)
    {
        var info = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Bridge.RequestStop();
            if (!_process.HasExited && !_process.WaitForExit(2000)) { TerminateOwnHelper(_process); _process.WaitForExit(2000); }
        }
        finally { Bridge.Dispose(); _process.Dispose(); }
    }
    private static void TerminateOwnHelper(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* The helper exited between HasExited and Kill. */ }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
    }
}
