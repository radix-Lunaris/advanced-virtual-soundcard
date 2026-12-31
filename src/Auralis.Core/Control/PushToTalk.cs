namespace Auralis.Core.Control;

public enum PushToTalkTrigger { Midi, GlobalHotkey }
public sealed class PushToTalkBinding
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public string InputId { get; set; } = "";
    public PushToTalkTrigger Trigger { get; set; }
    public MidiMessageKind MidiKind { get; set; } = MidiMessageKind.NoteOn;
    public int Channel { get; set; } = 1;
    public int Number { get; set; } = 60;
    public HotkeyModifiers Modifiers { get; set; } = HotkeyModifiers.Control | HotkeyModifiers.Shift;
    public uint VirtualKey { get; set; } = 0x54;
    public void Validate(MixerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 128 || !Enum.IsDefined(Trigger) || !configuration.Inputs.Any(x => x.Id == InputId)) throw new InvalidDataException("按住说话绑定需要有效的输入通道。");
        if (Trigger == PushToTalkTrigger.Midi)
        {
            if (MidiKind is not (MidiMessageKind.ControlChange or MidiMessageKind.NoteOn) || Channel is < 0 or > 16 || Number is < 0 or > 127) throw new InvalidDataException("按住说话 MIDI 参数无效。");
        }
        else new HotkeyBinding { Id = 1, Modifiers = Modifiers, VirtualKey = VirtualKey, MacroId = Id }.Validate();
    }
    public bool Matches(MidiMessage message) => Trigger == PushToTalkTrigger.Midi && Enabled && (Channel == 0 || Channel == message.Channel) && Number == message.Number && (MidiKind == message.Kind || MidiKind == MidiMessageKind.NoteOn && message.Kind == MidiMessageKind.NoteOff);
    public static bool IsPressed(MidiMessage message) => message.Kind == MidiMessageKind.NoteOn || message.Kind == MidiMessageKind.ControlChange && message.Value >= 64;
}

/// <summary>Temporarily unmutes an input and restores its prior mute only after every held source releases.</summary>
public sealed class PushToTalkState
{
    private readonly Func<MixerConfiguration> _get;
    private readonly Action<MixerConfiguration> _set;
    private readonly Dictionary<string, string> _held = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _previous = new(StringComparer.Ordinal);
    public PushToTalkState(Func<MixerConfiguration> getConfiguration, Action<MixerConfiguration> setConfiguration) { _get = getConfiguration; _set = setConfiguration; }
    public bool IsHeld(string token) => _held.ContainsKey(token);
    public void Set(string token, string inputId, bool held)
    {
        if (!held) { Release(token); return; }
        if (_held.TryGetValue(token, out var old)) { if (old == inputId) return; Release(token); }
        var configuration = _get().Clone(); var input = configuration.Inputs.SingleOrDefault(x => x.Id == inputId) ?? throw new InvalidDataException("按住说话的输入已不存在。");
        if (!_previous.ContainsKey(inputId)) _previous[inputId] = input.Muted;
        _held[token] = inputId;
        if (input.Muted) { input.Muted = false; _set(configuration); }
    }
    public void Release(string token)
    {
        if (!_held.Remove(token, out var inputId) || _held.Values.Contains(inputId)) return;
        if (!_previous.Remove(inputId, out bool previous)) return;
        var configuration = _get().Clone(); var input = configuration.Inputs.SingleOrDefault(x => x.Id == inputId);
        if (input is not null && input.Muted != previous) { input.Muted = previous; _set(configuration); }
    }
    public void Clear(bool restorePreviousMute = true)
    {
        if (restorePreviousMute) foreach (var token in _held.Keys.ToArray()) Release(token);
        _held.Clear(); _previous.Clear();
    }
}
