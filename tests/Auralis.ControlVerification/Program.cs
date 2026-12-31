using Auralis.Core;
using Auralis.Core.Control;
using System.Text.Json;

int pass = 0, fail = 0;
void Test(string name, Action body) { try { body(); Console.WriteLine($"PASS {name}"); pass++; } catch (Exception error) { Console.Error.WriteLine($"FAIL {name}: {error}"); fail++; } }
void Check(bool value, string message) { if (!value) throw new Exception(message); }
void Reject<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
MacroDefinition Macro(params MacroAction[] actions) => new() { Id = "test", Name = "Test", Actions = [.. actions] };

Test("Controls are off by default and serialize", () => { var c = new ControlConfiguration(); c.Validate(MixerConfiguration.CreateDefault()); Check(!c.MidiEnabled && !c.HotkeysEnabled, "Input starts implicitly"); JsonSerializer.Deserialize<ControlConfiguration>(JsonSerializer.Serialize(c))!.Validate(MixerConfiguration.CreateDefault()); });
Test("Macro updates are isolated, relative gains clamp and toggles compose", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1);
    var result = MacroExecutor.Apply(c, Macro(new MacroAction() { Kind = ControlActionKind.InputGain, TargetId = "in-1", Value = -6 }, new() { Kind = ControlActionKind.OutputGain, TargetId = "out-1", Value = -72, Mode = ControlValueMode.Relative }, new() { Kind = ControlActionKind.InputMute, TargetId = "in-1", Mode = ControlValueMode.Toggle }));
    Check(result.ConfigurationChanged && result.Configuration.Inputs[0].GainDb == -6 && result.Configuration.Outputs[0].GainDb == -60 && result.Configuration.Inputs[0].Muted, "Macro does not compose");
    Check(c.Inputs[0].GainDb == 0 && !c.Inputs[0].Muted, "Original config mutated");
});
Test("MIDI normalized values scale to chosen dB range", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); var m = Macro(new MacroAction() { Kind = ControlActionKind.InputGain, TargetId = "in-1", UseMidiValue = true, Minimum = -40, Maximum = 0 });
    Check(MacroExecutor.Apply(c, m, 0.75f).Configuration.Inputs[0].GainDb == -10, "Wrong scaled dB");
    Reject<InvalidOperationException>(() => MacroExecutor.Apply(c, m)); Reject<ArgumentOutOfRangeException>(() => MacroExecutor.Apply(c, m, float.NaN));
});
Test("MIDI boolean controls require Set and follow threshold without toggling", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); var action = new MacroAction { Kind = ControlActionKind.InputMute, TargetId = "in-1", UseMidiValue = true }; var m = Macro(action);
    Check(MacroExecutor.Apply(c, m, 1).Configuration.Inputs[0].Muted && !MacroExecutor.Apply(c, m, 0).Configuration.Inputs[0].Muted, "Boolean MIDI threshold differs");
    action.Mode = ControlValueMode.Toggle; Reject<InvalidDataException>(() => MacroExecutor.Apply(c, m, 1));
});
Test("Host actions are awaited between ordered mixer batches", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); var order = new List<string>(); var gate = new TaskCompletionSource();
    var m = Macro(new MacroAction { Kind = ControlActionKind.InputGain, TargetId = "in-1", Value = -6 }, new() { Kind = ControlActionKind.RecallSnapshot, TargetId = "studio" }, new() { Kind = ControlActionKind.InputMute, TargetId = "in-1", Value = 1 });
    var run = MacroExecutor.RunAsync(() => c, value => { c = value; order.Add(c.Inputs[0].Muted ? "mute" : "gain"); }, m, async request => { order.Add("scene-start"); await gate.Task; c = MixerConfiguration.CreateDefault(1, 1); order.Add("scene-end"); });
    Check(order.SequenceEqual(new[] { "gain", "scene-start" }) && !run.IsCompleted && !c.Inputs[0].Muted, "Host action was not awaited");
    gate.SetResult(); run.GetAwaiter().GetResult(); Check(order.SequenceEqual(new[] { "gain", "scene-start", "scene-end", "mute" }) && c.Inputs[0].Muted && c.Inputs[0].GainDb == 0, "Declared action order differs");
});
Test("Route, solo and external requests execute with fixed vocabulary", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); var result = MacroExecutor.Apply(c, Macro(new MacroAction() { Kind = ControlActionKind.RouteEnabled, TargetId = "in-1", OutputId = "out-1", Value = 0 }, new() { Kind = ControlActionKind.InputSolo, TargetId = "in-1", Value = 1 }, new() { Kind = ControlActionKind.RecallSnapshot, TargetId = "studio" }, new() { Kind = ControlActionKind.EngineStop }));
    Check(!result.Configuration.Routes[0].Enabled && result.Configuration.Inputs[0].Solo && result.ExternalActions.Count == 2 && result.ExternalActions[0].TargetId == "studio", "Action results differ");
});
Test("Invalid macros fail before mutating config", () =>
{
    var c = MixerConfiguration.CreateDefault();
    Reject<InvalidDataException>(() => MacroExecutor.Apply(c, Macro(new MacroAction() { Kind = ControlActionKind.InputGain, TargetId = "in-1", Value = -6 }, new() { Kind = ControlActionKind.InputMute, TargetId = "missing" })));
    Check(c.Inputs[0].GainDb == 0, "Partial action changed original");
    Reject<InvalidDataException>(() => MacroExecutor.Apply(c, Macro(new MacroAction() { Kind = (ControlActionKind)900 })));
    Reject<InvalidDataException>(() => MacroExecutor.Apply(c, Macro(new MacroAction() { Kind = ControlActionKind.InputGain, TargetId = "in-1", Value = float.PositiveInfinity })));
});
Test("Duplicate macros and dangling mappings are rejected", () =>
{
    var c = new ControlConfiguration { Macros = [Macro(new MacroAction() { Kind = ControlActionKind.EngineStop }), Macro(new MacroAction() { Kind = ControlActionKind.EngineStart })] };
    Reject<InvalidDataException>(() => c.Validate(MixerConfiguration.CreateDefault()));
    c.Macros.RemoveAt(1); c.MidiBindings.Add(new() { MacroId = "missing" }); Reject<InvalidDataException>(() => c.Validate(MixerConfiguration.CreateDefault()));
});
Test("MIDI decoder validates short messages and note-on zero is release", () =>
{
    Check(MidiMessage.TryDecode(0x007F07B0, 19, out var cc) && cc.Kind == MidiMessageKind.ControlChange && cc.Channel == 1 && cc.Number == 7 && cc.Value == 127 && cc.TimestampMilliseconds == 19, "CC decode differs");
    Check(MidiMessage.TryDecode(0x00003C92, 0, out var note) && note.Kind == MidiMessageKind.NoteOff && note.Channel == 3, "Zero velocity is not release");
    Check(!MidiMessage.TryDecode(0x008007B0, 0, out _) && !MidiMessage.TryDecode(0x007F07F0, 0, out _), "Invalid bytes accepted");
});
Test("CC buttons trigger once per edge and channel filters apply", () =>
{
    var router = new MidiMappingRouter([new() { MacroId = "press", Kind = MidiMessageKind.ControlChange, Channel = 2, Number = 7, Trigger = MidiTriggerMode.Press }, new() { MacroId = "release", Kind = MidiMessageKind.ControlChange, Channel = 2, Number = 7, Trigger = MidiTriggerMode.Release }]);
    Check(router.Process(new(MidiMessageKind.ControlChange, 1, 7, 127, 0)).Count == 0, "Wrong channel");
    Check(router.Process(new(MidiMessageKind.ControlChange, 2, 7, 127, 0)).Single().MacroId == "press", "Press not routed");
    Check(router.Process(new(MidiMessageKind.ControlChange, 2, 7, 100, 0)).Count == 0, "Repeated press");
    Check(router.Process(new(MidiMessageKind.ControlChange, 2, 7, 0, 0)).Single().MacroId == "release", "Release not routed");
});
Test("Note learn-style mapping accepts release on paired note binding", () =>
{
    var router = new MidiMappingRouter([new() { MacroId = "release", Kind = MidiMessageKind.NoteOn, Channel = 0, Number = 60, Trigger = MidiTriggerMode.Release }]);
    Check(router.Process(new(MidiMessageKind.NoteOn, 16, 60, 100, 0)).Count == 0 && router.Process(new(MidiMessageKind.NoteOff, 16, 60, 0, 0)).Count == 1, "Note pairing differs");
});
Test("Hotkeys reject reserved/ambiguous keys and duplicate combinations", () =>
{
    Reject<InvalidDataException>(() => new HotkeyBinding { Id = 1, MacroId = "x", VirtualKey = 0x7B }.Validate());
    Reject<InvalidDataException>(() => new HotkeyBinding { Id = 1, MacroId = "x", Modifiers = 0, VirtualKey = 0x4D }.Validate());
    new HotkeyBinding { Id = 1, MacroId = "x", Modifiers = 0, VirtualKey = 0x70 }.Validate();
    var c = new ControlConfiguration { Macros = [Macro(new MacroAction() { Kind = ControlActionKind.EngineStop })], Hotkeys = [new() { Id = 1, MacroId = "test" }, new() { Id = 2, MacroId = "test" }] }; Reject<InvalidDataException>(() => c.Validate(MixerConfiguration.CreateDefault()));
    Reject<ArgumentException>(() => new GlobalHotkeyRegistry(0));
});
Test("Actual WinMM MIDI enumeration is callable without opening devices", () => { var devices = MidiInputDevice.Enumerate(); foreach (var device in devices) Console.WriteLine($"  MIDI {device.Id}: {device.Name}"); Check(devices.Select(x => x.Id).Distinct().Count() == devices.Count, "Duplicate MIDI IDs"); Reject<ArgumentOutOfRangeException>(() => MidiInputDevice.Open(uint.MaxValue)); });
Test("MIDI output packing and native enumeration do not send unsolicited notes", () =>
{
    Check(new MidiOutputMessage(MidiMessageKind.ControlChange, 1, 7, 127).Pack() == 0x007F07B0, "Output packed incorrectly");
    Reject<ArgumentOutOfRangeException>(() => new MidiOutputMessage(MidiMessageKind.ControlChange, 0, 7, 127).Pack());
    var devices = MidiOutputDevice.Enumerate(); Check(devices.Select(x => x.Id).Distinct().Count() == devices.Count, "Duplicate output IDs");
    foreach (var device in devices) Console.WriteLine($"  MIDI OUT {device.Id}: {device.Name}");
    Reject<ArgumentOutOfRangeException>(() => MidiOutputDevice.Open(uint.MaxValue));
});
Test("Feedback quantizes gains, suppresses repeats, and sends inverted switch release", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); var f = new MidiFeedbackConfiguration { Bindings = [new() { Source = ControlActionKind.InputGain, TargetId = "in-1", Minimum = -60, Maximum = 0, Number = 7 }, new() { Source = ControlActionKind.InputMute, TargetId = "in-1", Number = 60, Kind = MidiMessageKind.NoteOn, Invert = true }] };
    var router = new MidiFeedbackRouter(); var first = router.Collect(c, f); Check(first.Count == 2 && first.All(x => x.Value == 127), "Initial feedback differs");
    Check(router.Collect(c, f).Count == 0, "Unchanged state repeated"); c.Inputs[0].GainDb = -30; c.Inputs[0].Muted = true; var changed = router.Collect(c, f);
    Check(changed[0].Value == 64 && changed[1].Kind == MidiMessageKind.NoteOff && changed[1].Value == 0, "Quantization/release differs"); Check(router.Collect(c, f, true).Count == 2, "Forced refresh suppressed");
    f.Bindings.Add(new() { TargetId = "in-1", Number = 7 }); Reject<InvalidDataException>(() => f.Validate(c));
});
Test("PTT restores prior mute only after all held sources release", () =>
{
    var c = MixerConfiguration.CreateDefault(1, 1); c.Inputs[0].Muted = true; var state = new PushToTalkState(() => c, value => c = value);
    state.Set("key", "in-1", true); state.Set("midi", "in-1", true); Check(!c.Inputs[0].Muted, "Press did not unmute");
    state.Release("key"); Check(!c.Inputs[0].Muted, "Released while second source held"); state.Release("midi"); Check(c.Inputs[0].Muted, "Prior muted state not restored");
    c.Inputs[0].Muted = false; state.Set("key", "in-1", true); state.Clear(); Check(!c.Inputs[0].Muted, "Prior unmuted state changed");
    var binding = new PushToTalkBinding { InputId = "in-1", Channel = 0 }; binding.Validate(c); Check(binding.Matches(new(MidiMessageKind.NoteOff, 16, 60, 0, 0)) && !PushToTalkBinding.IsPressed(new(MidiMessageKind.NoteOff, 16, 60, 90, 0)), "Note release pairing differs");
    c.Control.PushToTalkBindings.Add(new() { Trigger = PushToTalkTrigger.GlobalHotkey, InputId = "in-1" }); c.Control.PushToTalkBindings.Add(new() { Trigger = PushToTalkTrigger.GlobalHotkey, InputId = "in-1" }); Reject<InvalidDataException>(() => c.Validate());
});
Console.WriteLine($"Control verification: {pass} passed, {fail} failed.");
return fail == 0 ? 0 : 1;
