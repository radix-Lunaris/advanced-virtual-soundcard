namespace Auralis.Core.Control;

public sealed class MidiFeedbackBinding
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public ControlActionKind Source { get; set; } = ControlActionKind.InputGain;
    public string TargetId { get; set; } = "";
    public string OutputId { get; set; } = "";
    public MidiMessageKind Kind { get; set; } = MidiMessageKind.ControlChange;
    public int Channel { get; set; } = 1;
    public int Number { get; set; } = 7;
    public float Minimum { get; set; } = -60;
    public float Maximum { get; set; } = 12;
    public bool Invert { get; set; }
    public void Validate(MixerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 128 || Source is < ControlActionKind.InputGain or > ControlActionKind.RouteGain || Kind is not (MidiMessageKind.ControlChange or MidiMessageKind.NoteOn) || !float.IsFinite(Minimum) || !float.IsFinite(Maximum) || Minimum < -60 || Maximum > 12 || Minimum >= Maximum) throw new InvalidDataException("MIDI 反馈参数无效。");
        _ = new MidiOutputMessage(Kind, Channel, Number, 0).Pack();
        new MacroAction { Kind = Source, TargetId = TargetId, OutputId = OutputId }.Validate(configuration);
    }
}
public sealed class MidiFeedbackConfiguration
{
    public bool Enabled { get; set; }
    public uint DeviceId { get; set; }
    public List<MidiFeedbackBinding> Bindings { get; set; } = [];
    public void Validate(MixerConfiguration configuration)
    {
        if (Bindings is null || Bindings.Count > 128) throw new InvalidDataException("MIDI 反馈最多 128 项。");
        var ids = new HashSet<string>(StringComparer.Ordinal); var destinations = new HashSet<(MidiMessageKind, int, int)>();
        foreach (var binding in Bindings) { (binding ?? throw new InvalidDataException("MIDI 反馈不可为空。")).Validate(configuration); if (!ids.Add(binding.Id) || !destinations.Add((binding.Kind, binding.Channel, binding.Number))) throw new InvalidDataException("MIDI 反馈 ID 或目的地址重复。"); }
    }
}

/// <summary>Quantizes control state to seven-bit controller feedback and emits only changes.</summary>
public sealed class MidiFeedbackRouter
{
    private readonly Dictionary<string, int> _sent = new(StringComparer.Ordinal);
    public void Reset() => _sent.Clear();
    public IReadOnlyList<MidiOutputMessage> Collect(MixerConfiguration configuration, MidiFeedbackConfiguration feedback, bool force = false)
    {
        feedback.Validate(configuration);
        var result = new List<MidiOutputMessage>();
        foreach (var b in feedback.Bindings.Where(x => x.Enabled))
        {
            float raw = b.Source switch
            {
                ControlActionKind.InputGain => configuration.Inputs.Single(x => x.Id == b.TargetId).GainDb,
                ControlActionKind.OutputGain => configuration.Outputs.Single(x => x.Id == b.TargetId).GainDb,
                ControlActionKind.InputMute => configuration.Inputs.Single(x => x.Id == b.TargetId).Muted ? 1 : 0,
                ControlActionKind.OutputMute => configuration.Outputs.Single(x => x.Id == b.TargetId).Muted ? 1 : 0,
                ControlActionKind.InputSolo => configuration.Inputs.Single(x => x.Id == b.TargetId).Solo ? 1 : 0,
                ControlActionKind.RouteEnabled => configuration.Routes.Single(x => x.InputId == b.TargetId && x.OutputId == b.OutputId).Enabled ? 1 : 0,
                _ => configuration.Routes.Single(x => x.InputId == b.TargetId && x.OutputId == b.OutputId).GainDb
            };
            bool gain = b.Source is ControlActionKind.InputGain or ControlActionKind.OutputGain or ControlActionKind.RouteGain;
            float normalized = gain ? Math.Clamp((raw - b.Minimum) / (b.Maximum - b.Minimum), 0, 1) : raw;
            int value = (int)MathF.Round((b.Invert ? 1 - normalized : normalized) * 127);
            if (!force && _sent.TryGetValue(b.Id, out int previous) && previous == value) continue;
            _sent[b.Id] = value; result.Add(new(b.Kind == MidiMessageKind.NoteOn && value == 0 ? MidiMessageKind.NoteOff : b.Kind, b.Channel, b.Number, value));
        }
        return result;
    }
}
