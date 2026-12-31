namespace Auralis.Core.Control;

public enum ControlActionKind
{
    InputGain, OutputGain, InputMute, OutputMute, InputSolo, RouteEnabled, RouteGain,
    RecallSnapshot, EngineStart, EngineStop, RecorderStart, RecorderStop, PlayerPlay, PlayerPause, PlayerStop
}

public enum ControlValueMode { Set, Toggle, Relative }
public enum MidiMessageKind { NoteOff = 8, NoteOn = 9, ControlChange = 11 }
public enum MidiTriggerMode { EveryMessage, Press, Release }

public sealed class MacroAction
{
    public ControlActionKind Kind { get; set; }
    public string TargetId { get; set; } = "";
    public string OutputId { get; set; } = "";
    public ControlValueMode Mode { get; set; }
    public float Value { get; set; }
    public bool UseMidiValue { get; set; }
    public float Minimum { get; set; } = -60;
    public float Maximum { get; set; } = 12;

    public void Validate(MixerConfiguration configuration)
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Mode)) throw new InvalidDataException("不支持的宏操作。");
        if (!float.IsFinite(Value) || !float.IsFinite(Minimum) || !float.IsFinite(Maximum)) throw new InvalidDataException("宏参数必须是有限数。");
        bool input = Kind is ControlActionKind.InputGain or ControlActionKind.InputMute or ControlActionKind.InputSolo or ControlActionKind.RouteEnabled or ControlActionKind.RouteGain;
        bool output = Kind is ControlActionKind.OutputGain or ControlActionKind.OutputMute;
        bool route = Kind is ControlActionKind.RouteEnabled or ControlActionKind.RouteGain;
        bool gain = Kind is ControlActionKind.InputGain or ControlActionKind.OutputGain or ControlActionKind.RouteGain;
        bool boolean = Kind is ControlActionKind.InputMute or ControlActionKind.OutputMute or ControlActionKind.InputSolo or ControlActionKind.RouteEnabled;
        if (input && !configuration.Inputs.Any(x => x.Id == TargetId)) throw new InvalidDataException($"宏引用了不存在的输入：{TargetId}");
        if (output && !configuration.Outputs.Any(x => x.Id == TargetId)) throw new InvalidDataException($"宏引用了不存在的输出：{TargetId}");
        if (route && !configuration.Routes.Any(x => x.InputId == TargetId && x.OutputId == OutputId)) throw new InvalidDataException("宏引用了不存在的路由。");
        if (gain)
        {
            if (Mode == ControlValueMode.Toggle) throw new InvalidDataException("增益操作不能使用切换模式。");
            if (Mode == ControlValueMode.Set && !UseMidiValue && Value is < -60 or > 12) throw new InvalidDataException("宏增益必须为 -60 到 +12 dB。");
            if (Mode == ControlValueMode.Relative && Value is < -72 or > 72) throw new InvalidDataException("宏增益步长必须为 -72 到 +72 dB。");
            if (UseMidiValue && (Minimum < -60 || Maximum > 12 || Minimum > Maximum || Mode != ControlValueMode.Set)) throw new InvalidDataException("MIDI 增益范围必须位于 -60 到 +12 dB，并使用设定模式。");
        }
        if (boolean && (Mode == ControlValueMode.Relative || (!UseMidiValue && Mode == ControlValueMode.Set && Value is not (0 or 1))))
            throw new InvalidDataException("静音、独听和路由开关需要设定为 0/1 或使用切换模式。");
        if (boolean && UseMidiValue && Mode != ControlValueMode.Set) throw new InvalidDataException("MIDI 开关参数必须使用设定模式，避免连续消息重复切换。");
        if (!gain && !boolean && (Mode != ControlValueMode.Set || UseMidiValue)) throw new InvalidDataException("传输和场景宏不能缩放 MIDI 参数。");
        if (Kind == ControlActionKind.RecallSnapshot && (string.IsNullOrWhiteSpace(TargetId) || TargetId.Length > 128)) throw new InvalidDataException("场景宏需要有效的场景 ID。");
    }
}

public sealed class MacroDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新宏";
    public bool Enabled { get; set; } = true;
    public List<MacroAction> Actions { get; set; } = [];
    public void Validate(MixerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 128 || string.IsNullOrWhiteSpace(Name) || Name.Length > 128) throw new InvalidDataException("宏需要有效的 ID 和名称。");
        if (Actions is null || Actions.Count is < 1 or > 64) throw new InvalidDataException("每个宏必须包含 1–64 项操作。");
        foreach (var action in Actions) (action ?? throw new InvalidDataException("宏操作不可为空。")).Validate(configuration);
    }
}

public sealed class MidiBinding
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public MidiMessageKind Kind { get; set; } = MidiMessageKind.ControlChange;
    /// <summary>1–16, or zero to accept every MIDI channel.</summary>
    public int Channel { get; set; } = 1;
    public int Number { get; set; }
    public MidiTriggerMode Trigger { get; set; } = MidiTriggerMode.EveryMessage;
    public string MacroId { get; set; } = "";
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || !Enum.IsDefined(Kind) || !Enum.IsDefined(Trigger) || Channel is < 0 or > 16 || Number is < 0 or > 127 || string.IsNullOrWhiteSpace(MacroId)) throw new InvalidDataException("MIDI 映射参数无效。");
    }
}

[Flags]
public enum HotkeyModifiers : uint { None = 0, Alt = 1, Control = 2, Shift = 4 }

public sealed class HotkeyBinding
{
    public int Id { get; set; }
    public bool Enabled { get; set; } = true;
    public HotkeyModifiers Modifiers { get; set; } = HotkeyModifiers.Control | HotkeyModifiers.Shift;
    public uint VirtualKey { get; set; } = 0x4D;
    public string MacroId { get; set; } = "";
    public void Validate()
    {
        if (Id is < 1 or > 0xBFFF || (Modifiers & ~(HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Shift)) != 0 || VirtualKey is < 0x08 or > 0xFE || VirtualKey == 0x7B || string.IsNullOrWhiteSpace(MacroId)) throw new InvalidDataException("全局快捷键参数无效；F12 保留给调试器。");
        if (Modifiers == HotkeyModifiers.None && VirtualKey is not (>= 0x70 and <= 0x87)) throw new InvalidDataException("普通字符快捷键必须包含 Ctrl、Alt 或 Shift。");
    }
}

public sealed class ControlConfiguration
{
    public bool MidiEnabled { get; set; }
    public uint MidiDeviceId { get; set; }
    public bool HotkeysEnabled { get; set; }
    public List<MacroDefinition> Macros { get; set; } = [];
    public List<MidiBinding> MidiBindings { get; set; } = [];
    public List<HotkeyBinding> Hotkeys { get; set; } = [];
    public MidiFeedbackConfiguration Feedback { get; set; } = new();
    public List<PushToTalkBinding> PushToTalkBindings { get; set; } = [];
    public int RemotePushToTalkTimeoutSeconds { get; set; } = 30;
    public void Validate(MixerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Macros is null || MidiBindings is null || Hotkeys is null || Feedback is null || PushToTalkBindings is null || Macros.Count > 128 || MidiBindings.Count > 256 || Hotkeys.Count > 128 || PushToTalkBindings.Count > 64 || RemotePushToTalkTimeoutSeconds is < 1 or > 300) throw new InvalidDataException("宏和控制映射数量超出上限，或网络按住说话时限不在 1–300 秒内。");
        Feedback.Validate(configuration);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var macro in Macros)
        {
            (macro ?? throw new InvalidDataException("宏不可为空。")).Validate(configuration);
            if (!ids.Add(macro.Id)) throw new InvalidDataException("宏 ID 不可重复。");
        }
        var midiIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in MidiBindings)
        {
            (binding ?? throw new InvalidDataException("MIDI 映射不可为空。")).Validate();
            if (!midiIds.Add(binding.Id) || !ids.Contains(binding.MacroId)) throw new InvalidDataException("MIDI 映射 ID 重复或宏不存在。");
        }
        var hotkeyIds = new HashSet<int>();
        var combinations = new HashSet<(HotkeyModifiers, uint)>();
        foreach (var binding in Hotkeys)
        {
            (binding ?? throw new InvalidDataException("快捷键不可为空。")).Validate();
            if (!hotkeyIds.Add(binding.Id) || !combinations.Add((binding.Modifiers, binding.VirtualKey)) || !ids.Contains(binding.MacroId)) throw new InvalidDataException("快捷键 ID/按键组合重复或宏不存在。");
        }
        var talkIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in PushToTalkBindings)
        {
            (binding ?? throw new InvalidDataException("按住说话绑定不可为空。")).Validate(configuration);
            if (!talkIds.Add(binding.Id) || binding.Trigger == PushToTalkTrigger.GlobalHotkey && !combinations.Add((binding.Modifiers, binding.VirtualKey))) throw new InvalidDataException("按住说话绑定 ID 或快捷键重复。");
        }
    }
}
