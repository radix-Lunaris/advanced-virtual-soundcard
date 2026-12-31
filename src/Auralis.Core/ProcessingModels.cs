namespace Auralis.Core;

public enum EqFilterType { Peak, LowShelf, HighShelf, HighPass, LowPass, Notch }
public enum AuxiliaryEffectKind { Reverb, Delay }

public sealed class ChannelProcessing
{
    public EqualizerSettings Equalizer { get; set; } = new();
    public GateSettings Gate { get; set; } = new();
    public CompressorSettings Compressor { get; set; } = new();
    public DeEsserSettings DeEsser { get; set; } = new();
    public NoiseReductionSettings NoiseReduction { get; set; } = new();
    public ChorusSettings Chorus { get; set; } = new();
    public PitchSettings Pitch { get; set; } = new();
    public MultibandSettings Multiband { get; set; } = new();
    public SpatialSettings Spatial { get; set; } = new();
    public List<ChannelTrimSettings> ChannelTrims { get; set; } = Enumerable.Range(0, 8).Select(_ => new ChannelTrimSettings()).ToList();
    public bool Mono { get; set; }
    public bool InvertLeft { get; set; }
    public bool InvertRight { get; set; }
    public float StereoWidth { get; set; } = 1;
    public float DelayMs { get; set; }
}

public sealed class EqualizerSettings
{
    public bool Enabled { get; set; }
    public List<EqBand> Bands { get; set; } =
    [
        new() { Type = EqFilterType.LowShelf, FrequencyHz = 80 },
        new() { FrequencyHz = 250 },
        new() { FrequencyHz = 1000 },
        new() { FrequencyHz = 3500 },
        new() { FrequencyHz = 8000 },
        new() { Type = EqFilterType.HighShelf, FrequencyHz = 16000 }
    ];
}
public sealed class EqBand
{
    public bool Enabled { get; set; }
    public EqFilterType Type { get; set; } = EqFilterType.Peak;
    public float FrequencyHz { get; set; } = 1000;
    public float GainDb { get; set; }
    public float Q { get; set; } = .707f;
}
public sealed class GateSettings
{
    public bool Enabled { get; set; }
    public float ThresholdDb { get; set; } = -45;
    public float RangeDb { get; set; } = -80;
    public float AttackMs { get; set; } = 2;
    public float HoldMs { get; set; } = 40;
    public float ReleaseMs { get; set; } = 150;
    public float Ratio { get; set; } = 4;
}
public sealed class CompressorSettings
{
    public bool Enabled { get; set; }
    public float ThresholdDb { get; set; } = -18;
    public float Ratio { get; set; } = 3;
    public float KneeDb { get; set; } = 6;
    public float AttackMs { get; set; } = 10;
    public float ReleaseMs { get; set; } = 100;
    public float MakeupDb { get; set; }
}
public sealed class DeEsserSettings
{
    public bool Enabled { get; set; }
    public float FrequencyHz { get; set; } = 6000;
    public float ThresholdDb { get; set; } = -25;
    public float Ratio { get; set; } = 4;
    public float MaxReductionDb { get; set; } = 12;
}
public sealed class NoiseReductionSettings
{
    public bool Enabled { get; set; }
    public float ThresholdDb { get; set; } = -55;
    public float ReductionDb { get; set; } = 12;
}
public sealed class ChorusSettings
{
    public bool Enabled { get; set; }
    public float RateHz { get; set; } = .8f;
    public float DepthMs { get; set; } = 6;
    public float Mix { get; set; } = .2f;
}
public sealed class PitchSettings
{
    public bool Enabled { get; set; }
    public float Semitones { get; set; }
    public float Mix { get; set; } = 1;
}
public sealed class MultibandSettings
{
    public bool Enabled { get; set; }
    public List<float> CrossoverHz { get; set; } = [120, 500, 2000, 8000];
    public List<CompressorSettings> Bands { get; set; } = Enumerable.Range(0, 5).Select(_ => new CompressorSettings()).ToList();
}
/// <summary>Point source panning over the configured speaker layout; elevation and distance add spectral cues.</summary>
public sealed class SpatialSettings
{
    public bool Enabled { get; set; }
    public float AzimuthDegrees { get; set; }
    public float ElevationDegrees { get; set; }
    public float Distance { get; set; } = 1;
    public float LfeSendDb { get; set; } = -60;
}
public sealed class ChannelTrimSettings
{
    public float GainDb { get; set; }
    public float DelayMs { get; set; }
    public bool Invert { get; set; }
}
public sealed class PeakLimiterSettings
{
    public bool Enabled { get; set; }
    public float CeilingDb { get; set; } = -.3f;
    public float LookaheadMs { get; set; } = 3;
    public float ReleaseMs { get; set; } = 80;
}
public sealed class AuxiliaryEffect
{
    public string Id { get; set; } = "fx-1";
    public string Name { get; set; } = "空间混响";
    public AuxiliaryEffectKind Kind { get; set; } = AuxiliaryEffectKind.Reverb;
    public bool Enabled { get; set; }
    public float ReturnGainDb { get; set; }
    public ReverbSettings Reverb { get; set; } = new();
    public DelaySettings Delay { get; set; } = new();
    public static List<AuxiliaryEffect> CreateDefaults() =>
    [
        new() { Id = "fx-1", Name = "空间混响", Kind = AuxiliaryEffectKind.Reverb },
        new() { Id = "fx-2", Name = "节奏延迟", Kind = AuxiliaryEffectKind.Delay }
    ];
}
public sealed class ReverbSettings
{
    public float RoomSize { get; set; } = .55f;
    public float Damping { get; set; } = .4f;
    public float PreDelayMs { get; set; } = 12;
    public float Width { get; set; } = 1;
}
public sealed class DelaySettings
{
    public float TimeMs { get; set; } = 300;
    public float Feedback { get; set; } = .3f;
    public bool PingPong { get; set; } = true;
    public float LowPassHz { get; set; } = 6500;
}

internal static class ProcessingValidation
{
    public static void ValidateLimiter(PeakLimiterSettings? settings)
    {
        if (settings is null) throw new InvalidDataException("前视限幅设置不可为空。");
        Range(settings.CeilingDb, -24, 0, "限幅上限"); Range(settings.LookaheadMs, .1f, 10, "限幅前视"); Range(settings.ReleaseMs, 5, 1000, "限幅释放");
    }
    public static void Validate(ChannelProcessing? p)
    {
        if (p is null || p.Equalizer is null || p.Gate is null || p.Compressor is null || p.DeEsser is null || p.NoiseReduction is null || p.Chorus is null || p.Pitch is null || p.Multiband is null || p.Spatial is null || p.ChannelTrims is null)
            throw new InvalidDataException("通道处理设置不可为空。");
        if (p.Equalizer.Bands is null || p.Equalizer.Bands.Count != 6) throw new InvalidDataException("参数均衡器必须包含六个频段。");
        foreach (var b in p.Equalizer.Bands)
        {
            if (b is null || !Enum.IsDefined(b.Type)) throw new InvalidDataException("均衡器滤波类型无效。");
            Range(b.FrequencyHz, 20, 22000, "均衡频率"); Range(b.GainDb, -24, 24, "均衡增益"); Range(b.Q, .1f, 20, "均衡 Q");
        }
        Range(p.StereoWidth, 0, 2, "立体声宽度"); Range(p.DelayMs, 0, 2000, "通道延迟");
        var g = p.Gate; Range(g.ThresholdDb, -90, 0, "门限"); Range(g.RangeDb, -100, 0, "门限范围"); Range(g.Ratio, 1, 20, "扩展比率");
        Range(g.AttackMs, .1f, 200, "门限启动"); Range(g.HoldMs, 0, 1000, "门限保持"); Range(g.ReleaseMs, 5, 3000, "门限释放");
        var c = p.Compressor; Range(c.ThresholdDb, -60, 0, "压缩阈值"); Range(c.Ratio, 1, 20, "压缩比率"); Range(c.KneeDb, 0, 24, "压缩拐点");
        Range(c.AttackMs, .1f, 200, "压缩启动"); Range(c.ReleaseMs, 5, 3000, "压缩释放"); Range(c.MakeupDb, -24, 24, "补偿增益");
        var d = p.DeEsser; Range(d.FrequencyHz, 2000, 16000, "齿音频率"); Range(d.ThresholdDb, -60, 0, "齿音阈值"); Range(d.Ratio, 1, 20, "齿音比率"); Range(d.MaxReductionDb, 0, 24, "齿音衰减");
        Range(p.NoiseReduction.ThresholdDb, -90, -10, "降噪阈值"); Range(p.NoiseReduction.ReductionDb, 0, 36, "降噪衰减");
        Range(p.Chorus.RateHz, .05f, 8, "合唱速率"); Range(p.Chorus.DepthMs, 0, 20, "合唱深度"); Range(p.Chorus.Mix, 0, 1, "合唱混合");
        Range(p.Pitch.Semitones, -12, 12, "移调"); Range(p.Pitch.Mix, 0, 1, "移调混合");
        if (p.Multiband.CrossoverHz is null || p.Multiband.CrossoverHz.Count != 4 || p.Multiband.Bands is null || p.Multiband.Bands.Count != 5) throw new InvalidDataException("五段动态必须包含四个分频点和五个频段。");
        float previousFrequency = 0;
        foreach (float frequency in p.Multiband.CrossoverHz)
        {
            Range(frequency, 40, 14000, "动态分频点");
            if (frequency <= previousFrequency * 1.2f) throw new InvalidDataException("动态分频点必须递增并至少相隔 20%。");
            previousFrequency = frequency;
        }
        foreach (var band in p.Multiband.Bands)
        {
            if (band is null) throw new InvalidDataException("动态频段不可为空。");
            Range(band.ThresholdDb, -60, 0, "分段压缩阈值"); Range(band.Ratio, 1, 20, "分段压缩比率"); Range(band.KneeDb, 0, 24, "分段压缩拐点");
            Range(band.AttackMs, .1f, 200, "分段压缩启动"); Range(band.ReleaseMs, 5, 3000, "分段压缩释放"); Range(band.MakeupDb, -24, 24, "分段补偿增益");
        }
        Range(p.Spatial.AzimuthDegrees, -180, 180, "空间方位"); Range(p.Spatial.ElevationDegrees, -90, 90, "空间仰角"); Range(p.Spatial.Distance, .25f, 20, "空间距离"); Range(p.Spatial.LfeSendDb, -60, 0, "低音效果发送");
        if (p.ChannelTrims.Count != 8) throw new InvalidDataException("逐声道校准必须包含八条参数。");
        foreach (var trim in p.ChannelTrims)
        {
            if (trim is null) throw new InvalidDataException("声道校准不可为空。");
            Range(trim.GainDb, -60, 12, "声道校准增益"); Range(trim.DelayMs, 0, 2000, "声道校准延迟");
        }
    }
    public static void ValidateEffects(List<AuxiliaryEffect> effects)
    {
        if (effects.Count != 2) throw new InvalidDataException("必须包含两条辅助效果总线。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fx in effects)
        {
            if (fx is null || fx.Id is not ("fx-1" or "fx-2") || !ids.Add(fx.Id) || !Enum.IsDefined(fx.Kind) || fx.Reverb is null || fx.Delay is null) throw new InvalidDataException("辅助效果设置无效。");
            Range(fx.ReturnGainDb, -60, 12, "效果返回");
            Range(fx.Reverb.RoomSize, 0, 1, "混响空间"); Range(fx.Reverb.Damping, 0, 1, "混响阻尼"); Range(fx.Reverb.PreDelayMs, 0, 250, "混响预延迟"); Range(fx.Reverb.Width, 0, 2, "混响宽度");
            Range(fx.Delay.TimeMs, 0, 2000, "效果延迟"); Range(fx.Delay.Feedback, 0, .95f, "延迟反馈"); Range(fx.Delay.LowPassHz, 100, 22000, "延迟低通");
        }
    }
    public static void ValidateSends(Dictionary<string, float>? sends, HashSet<string> effectIds)
    {
        if (sends is null) throw new InvalidDataException("效果发送设置不可为空。");
        foreach (var send in sends) { if (!effectIds.Contains(send.Key)) throw new InvalidDataException("效果发送引用了不存在的辅助总线。"); Range(send.Value, -60, 12, "效果发送增益"); }
    }
    private static void Range(float value, float minimum, float maximum, string name)
    {
        if (!float.IsFinite(value) || value < minimum || value > maximum) throw new InvalidDataException($"{name}必须在 {minimum} 到 {maximum} 之间。");
    }
}
