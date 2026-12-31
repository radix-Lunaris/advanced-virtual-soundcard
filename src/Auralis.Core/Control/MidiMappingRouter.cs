namespace Auralis.Core.Control;

public readonly record struct MidiMessage(MidiMessageKind Kind, int Channel, int Number, int Value, uint TimestampMilliseconds)
{
    public float NormalizedValue => Value / 127f;
    public static bool TryDecode(uint packed, uint timestampMilliseconds, out MidiMessage message)
    {
        message = default;
        int status = (int)(packed & 255), first = (int)((packed >> 8) & 255), second = (int)((packed >> 16) & 255);
        if (status is < 0x80 or > 0xEF || first > 127 || second > 127) return false;
        int type = status >> 4;
        if (type is not (8 or 9 or 11)) return false;
        if (type == 9 && second == 0) type = 8;
        message = new((MidiMessageKind)type, (status & 15) + 1, first, second, timestampMilliseconds);
        return true;
    }
}

public sealed record MidiMacroTrigger(string MacroId, float NormalizedValue);

/// <summary>Use one router on the MIDI dispatch thread. Press/release uses edge detection for CC buttons.</summary>
public sealed class MidiMappingRouter
{
    private readonly MidiBinding[] _bindings;
    private readonly Dictionary<(int Channel, int Number), bool> _ccPressed = [];
    public MidiMappingRouter(IEnumerable<MidiBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        _bindings = bindings.Select(x => new MidiBinding { Id = x.Id, Enabled = x.Enabled, Kind = x.Kind, Channel = x.Channel, Number = x.Number, Trigger = x.Trigger, MacroId = x.MacroId }).ToArray();
        if (_bindings.Length > 256) throw new InvalidDataException("MIDI 映射不可超过 256 项。");
        foreach (var binding in _bindings) binding.Validate();
    }
    public IReadOnlyList<MidiMacroTrigger> Process(MidiMessage message)
    {
        if (!Enum.IsDefined(message.Kind) || message.Channel is < 1 or > 16 || message.Number is < 0 or > 127 || message.Value is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(message));
        bool press = message.Kind == MidiMessageKind.NoteOn, release = message.Kind == MidiMessageKind.NoteOff;
        if (message.Kind == MidiMessageKind.ControlChange)
        {
            var key = (message.Channel, message.Number);
            _ccPressed.TryGetValue(key, out bool previous);
            bool current = message.Value >= 64;
            press = current && !previous; release = !current && previous;
            _ccPressed[key] = current;
        }
        List<MidiMacroTrigger>? results = null;
        foreach (var binding in _bindings)
        {
            bool kindMatches = binding.Kind == message.Kind || binding.Kind == MidiMessageKind.NoteOn && message.Kind == MidiMessageKind.NoteOff;
            if (!binding.Enabled || !kindMatches || binding.Channel != 0 && binding.Channel != message.Channel || binding.Number != message.Number) continue;
            if (binding.Trigger == MidiTriggerMode.Press && !press || binding.Trigger == MidiTriggerMode.Release && !release) continue;
            (results ??= []).Add(new(binding.MacroId, message.NormalizedValue));
        }
        return results is null ? Array.Empty<MidiMacroTrigger>() : results;
    }
}
