using System.Text.Json;

namespace Auralis.Core;

public sealed class MixerConfiguration
{
    public static IReadOnlyList<int> SupportedSampleRates { get; } = Array.AsReadOnly(new[] { 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000, 256000, 352800, 384000 });
    public static IReadOnlyList<int> SupportedBlockSizes { get; } = Array.AsReadOnly(new[] { 128, 256, 512, 1024, 2048, 4096 });
    public int SchemaVersion { get; set; } = 1;
    public int SampleRate { get; set; } = 48000;
    public int BlockSize { get; set; } = 256;
    public int ChannelsPerStrip { get; set; } = 2;
    public Auralis.Core.Network.VbanConfiguration Network { get; set; } = new();
    public Auralis.Core.Control.ControlConfiguration Control { get; set; } = new();
    public List<InputChannel> Inputs { get; set; } = [];
    public List<OutputBus> Outputs { get; set; } = [];
    public List<AudioRoute> Routes { get; set; } = [];
    public List<AuxiliaryEffect> Effects { get; set; } = AuxiliaryEffect.CreateDefaults();

    public static MixerConfiguration CreateDefault(int inputCount = 3, int outputCount = 3)
    {
        if (inputCount is < 1 or > 10 || outputCount is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(inputCount), "输入和输出数量必须为 1–10。");
        var config = new MixerConfiguration();
        for (int i = 1; i <= inputCount; i++)
            config.Inputs.Add(new InputChannel { Id = $"in-{i}", Name = VirtualDeviceNaming.GetInputName(i), ExpectedDeviceName = VirtualDeviceNaming.GetInputName(i) });
        for (int i = 1; i <= outputCount; i++)
            config.Outputs.Add(new OutputBus { Id = $"out-{i}", BusAddress = $"A{i}", Name = $"输出总线 {i}", DeviceId = i == 1 ? "default" : null });
        foreach (var input in config.Inputs)
            foreach (var output in config.Outputs)
                config.Routes.Add(new AudioRoute { InputId = input.Id, OutputId = output.Id, Enabled = output.Id == "out-1" });
        return config;
    }

    public MixerConfiguration Clone() => JsonSerializer.Deserialize<MixerConfiguration>(JsonSerializer.Serialize(this))!;

    public void Validate()
    {
        if (SchemaVersion != 1) throw new InvalidDataException("不支持的配置版本。");
        if (Inputs is null || Outputs is null || Routes is null || Effects is null) throw new InvalidDataException("配置集合不可为空。");
        if (Inputs.Count is < 1 or > 10 || Outputs.Count is < 1 or > 10) throw new InvalidDataException("输入和输出数量必须为 1–10。");
        if (!SupportedSampleRates.Contains(SampleRate)) throw new InvalidDataException("不支持的引擎采样率。");
        if (ChannelsPerStrip is not (2 or 4 or 6 or 8)) throw new InvalidDataException("每条通道必须为 2、4、6 或 8 声道。");
        if (!SupportedBlockSizes.Contains(BlockSize)) throw new InvalidDataException($"Engine Buffer Size 支持 {string.Join("、", SupportedBlockSizes)} samples/ch。");
        var inputIds = new HashSet<string>(StringComparer.Ordinal);
        var outputIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in Inputs)
        {
            if (input is null || string.IsNullOrWhiteSpace(input.Id) || !inputIds.Add(input.Id)) throw new InvalidDataException("输入 ID 必须唯一且非空。");
            CheckGain(input.GainDb);
            if (input.DeviceFormat is null) throw new InvalidDataException("输入设备格式不可为空。");
            input.DeviceFormat.Validate();
            if (!float.IsFinite(input.Pan) || input.Pan is < -1 or > 1) throw new InvalidDataException("声像必须在 -1 到 1 之间。");
            ProcessingValidation.Validate(input.Processing);
        }
        foreach (var output in Outputs)
        {
            if (output is null || string.IsNullOrWhiteSpace(output.Id) || !outputIds.Add(output.Id)) throw new InvalidDataException("输出 ID 必须唯一且非空。");
            CheckGain(output.GainDb);
            if (output.DeviceFormat is null) throw new InvalidDataException("输出设备格式不可为空。");
            output.DeviceFormat.Validate();
            ProcessingValidation.Validate(output.Processing);
            ProcessingValidation.ValidateLimiter(output.PeakLimiter);
        }
        OutputBusAddressing.ValidateAddresses(this);
        var pairs = new HashSet<(string, string)>();
        foreach (var route in Routes)
        {
            if (route is null || !inputIds.Contains(route.InputId) || !outputIds.Contains(route.OutputId) || !pairs.Add((route.InputId, route.OutputId)))
                throw new InvalidDataException("路由必须引用已存在的通道，且不可重复。");
            CheckGain(route.GainDb);
            if (route.ChannelMap is not null && (route.ChannelMap.Count != ChannelsPerStrip || route.ChannelMap.Any(x => x < -1 || x >= ChannelsPerStrip))) throw new InvalidDataException("声道路由映射无效。");
            if (route.ChannelMatrix is not null && (route.ChannelMap is not null || route.ChannelMatrix.Count != ChannelsPerStrip * ChannelsPerStrip || route.ChannelMatrix.Any(x => !float.IsFinite(x) || x is < -4 or > 4))) throw new InvalidDataException("声道路由矩阵无效。");
        }
        ProcessingValidation.ValidateEffects(Effects);
        var effectIds = Effects.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var input in Inputs)
        {
            ProcessingValidation.ValidateSends(input.EffectSends, effectIds);
            if (input.PreFaderEffectSends is null || input.PreFaderEffectSends.Distinct(StringComparer.Ordinal).Count() != input.PreFaderEffectSends.Count || input.PreFaderEffectSends.Any(x => !input.EffectSends.ContainsKey(x))) throw new InvalidDataException("前推子发送必须引用已启用且不重复的效果发送。");
        }
        foreach (var output in Outputs) ProcessingValidation.ValidateSends(output.EffectReturns, effectIds);
        if (Network is null || Control is null) throw new InvalidDataException("网络和控制配置不可为空。");
        Network.Validate(inputIds, outputIds);
        Control.Validate(this);
        var macroIds = Control.Macros.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (Network.Remote.AllowedMacroIds.Any(id => !macroIds.Contains(id))) throw new InvalidDataException("网络远程宏白名单引用了不存在的宏。");
    }

    private static void CheckGain(float value)
    {
        if (!float.IsFinite(value) || value is < -60 or > 12) throw new InvalidDataException("增益必须在 -60 到 +12 dB 之间。");
    }
}

public sealed class InputChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? DeviceId { get; set; }
    public string? ExpectedDeviceName { get; set; }
    public bool Exclusive { get; set; }
    public DeviceFormatSettings DeviceFormat { get; set; } = new();
    public float GainDb { get; set; }
    public float Pan { get; set; }
    public bool Muted { get; set; }
    public bool Solo { get; set; }
    public ChannelProcessing Processing { get; set; } = new();
    /// <summary>Only present effect IDs are enabled sends; gains are in dB.</summary>
    public Dictionary<string, float> EffectSends { get; set; } = new(StringComparer.Ordinal);
    public List<string> PreFaderEffectSends { get; set; } = [];
}

public sealed class OutputBus
{
    public string Id { get; set; } = "";
    /// <summary>Persistent A1–A10 hardware or B1–B10 virtual bus address. Null supports legacy profiles.</summary>
    public string? BusAddress { get; set; }
    public string Name { get; set; } = "";
    public string? DeviceId { get; set; }
    public bool Exclusive { get; set; } = true;
    public DeviceFormatSettings DeviceFormat { get; set; } = new();
    public float GainDb { get; set; }
    public bool Muted { get; set; }
    public bool Limiter { get; set; }
    public PeakLimiterSettings PeakLimiter { get; set; } = new();
    public ChannelProcessing Processing { get; set; } = new();
    public Dictionary<string, float> EffectReturns { get; set; } = new(StringComparer.Ordinal) { ["fx-1"] = 0, ["fx-2"] = 0 };
}

public sealed class AudioRoute
{
    public string InputId { get; set; } = "";
    public string OutputId { get; set; } = "";
    public bool Enabled { get; set; }
    public float GainDb { get; set; }
    /// <summary>Destination-channel to source-channel indices; -1 is silence. Null means identity.</summary>
    public List<int>? ChannelMap { get; set; }
    /// <summary>Optional row-major destination-by-source linear gain matrix. Mutually exclusive with ChannelMap.</summary>
    public List<float>? ChannelMatrix { get; set; }
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsCapture, bool IsVirtual, int MixSampleRate, int Channels, bool IsDefault);
public sealed record MeterReading(string Id, float PeakLeft, float PeakRight, float Rms, long Underruns = 0, long Overruns = 0,
    float CompressorReductionDb = 0, float GateReductionDb = 0, float DeEsserReductionDb = 0, float LimiterReductionDb = 0, IReadOnlyList<float>? ChannelPeaks = null);
public sealed record EngineStatus(bool IsRunning, string Message, IReadOnlyList<MeterReading> Inputs, IReadOnlyList<MeterReading> Outputs, long Xruns, double LatencyMs, IReadOnlyList<DeviceStreamStatus>? Devices = null);
