using System.IO;
using System.Text;
using System.Text.Json;
using Auralis.Core;

namespace Auralis.App;

internal static class ProfileStore
{
    private const long MaximumFileBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Auralis", "profile.json");

    public static (int Inputs, int Outputs) ReadInstalledCounts()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Auralis", "installation.json");
        return ReadInstalledCounts(path);
    }

    internal static (int Inputs, int Outputs) ReadInstalledCounts(string path)
    {
        if (!File.Exists(path)) return (3, 3);

        try
        {
            var installation = ReadJson<InstallationSettings>(path);
            if (installation.InputCount is < 1 or > 10 || installation.OutputCount is < 1 or > 10)
                throw new InvalidDataException("安装配置中的输入和输出数量必须为 1–10。");
            return (installation.InputCount, installation.OutputCount);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("安装配置无法读取，请重新运行安装程序。", exception);
        }
    }

    public static MixerConfiguration LoadOrDefault(out string? warning)
        => LoadOrDefault(DefaultPath, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Auralis", "installation.json"), out warning);

    internal static MixerConfiguration LoadOrDefault(string profilePath, string installationPath, out string? warning)
    {
        warning = null;
        var counts = ReadInstalledCounts(installationPath);
        if (!File.Exists(profilePath)) return MixerConfiguration.CreateDefault(counts.Inputs, counts.Outputs);

        try
        {
            var configuration = ImportCore(profilePath, counts.Inputs, counts.Outputs, out bool expanded);
            if (expanded) warning = $"已按安装设置补齐为 {counts.Inputs} 路输入、{counts.Outputs} 路输出，原有通道设置已保留。新增通道的发送默认关闭，请按需选择目标总线。";
            return configuration;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            warning = $"已载入默认配置。原配置无法读取或不符合当前安装数量，文件已保留：{profilePath}\n{exception.Message}";
            return MixerConfiguration.CreateDefault(counts.Inputs, counts.Outputs);
        }
    }

    public static void Save(MixerConfiguration configuration) => Export(configuration, DefaultPath);

    public static MixerConfiguration Import(string path)
    {
        var counts = ReadInstalledCounts();
        return Import(path, counts.Inputs, counts.Outputs);
    }

    internal static MixerConfiguration Import(string path, int inputs, int outputs)
        => ImportCore(path, inputs, outputs, out _);

    private static MixerConfiguration ImportCore(string path, int inputs, int outputs, out bool expanded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        MixerConfiguration configuration;
        try
        {
            configuration = ReadJson<MixerConfiguration>(path);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("配置文件不是有效的 Auralis JSON。", exception);
        }
        expanded = configuration.Inputs is not null && configuration.Outputs is not null &&
            (configuration.Inputs.Count < inputs || configuration.Outputs.Count < outputs);
        configuration = InstalledChannelTopology.Expand(configuration, inputs, outputs);
        VirtualDeviceNaming.NormalizeLegacyConfigurationNames(configuration);
        return configuration;
    }

    public static void Export(MixerConfiguration configuration, string path)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateForInstallation(configuration);
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            string json = JsonSerializer.Serialize(configuration, JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > MaximumFileBytes)
                throw new InvalidDataException("配置文件不可大于 2 MB。");
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true))
                {
                    writer.Write(json);
                    writer.Flush();
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static void ValidateForInstallation(MixerConfiguration configuration)
    {
        configuration.Validate();
        var counts = ReadInstalledCounts();
        if (configuration.Inputs.Count > counts.Inputs || configuration.Outputs.Count > counts.Outputs)
            throw new InvalidDataException(
                $"此配置需要 {configuration.Inputs.Count} 路输入和 {configuration.Outputs.Count} 路输出，" +
                $"当前安装允许 {counts.Inputs} 路输入和 {counts.Outputs} 路输出。请重新运行安装程序增加通道数量。");
    }

    private static T ReadJson<T>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumFileBytes) throw new InvalidDataException("配置文件不可大于 2 MB。");
        return JsonSerializer.Deserialize<T>(stream, JsonOptions)
            ?? throw new InvalidDataException("配置文件不能为空。");
    }

    private sealed class InstallationSettings
    {
        public InstallationSettings() { }
        public int InputCount { get; set; } = 3;
        public int OutputCount { get; set; } = 3;
    }
}
