namespace Auralis.Core.Control;

public sealed record ExternalControlRequest(ControlActionKind Kind, string TargetId);
public sealed record MacroExecutionResult(MixerConfiguration Configuration, bool ConfigurationChanged, IReadOnlyList<ExternalControlRequest> ExternalActions);

/// <summary>Runs the fixed action vocabulary only. External transport actions require an explicit host handler.</summary>
public static class MacroExecutor
{
    /// <summary>Runs contiguous mixer edits atomically and awaits host actions in their declared order.</summary>
    public static async Task RunAsync(Func<MixerConfiguration> getConfiguration, Action<MixerConfiguration> setConfiguration, MacroDefinition macro, Func<ExternalControlRequest, Task> externalAction, float? normalizedMidiValue = null)
    {
        ArgumentNullException.ThrowIfNull(getConfiguration); ArgumentNullException.ThrowIfNull(setConfiguration); ArgumentNullException.ThrowIfNull(externalAction); ArgumentNullException.ThrowIfNull(macro);
        var initial = getConfiguration(); initial.Validate(); macro.Validate(initial);
        if (!macro.Enabled) return;
        if (normalizedMidiValue.HasValue && (!float.IsFinite(normalizedMidiValue.Value) || normalizedMidiValue.Value is < 0 or > 1)) throw new ArgumentOutOfRangeException(nameof(normalizedMidiValue));
        if (macro.Actions.Any(x => x.UseMidiValue) && !normalizedMidiValue.HasValue) throw new InvalidOperationException("此宏需要 MIDI 控制值。");
        var pending = new List<MacroAction>();
        void Flush()
        {
            if (pending.Count == 0) return;
            var result = Apply(getConfiguration(), new MacroDefinition { Id = macro.Id, Name = macro.Name, Actions = [.. pending] }, normalizedMidiValue);
            if (result.ConfigurationChanged) setConfiguration(result.Configuration);
            pending.Clear();
        }
        // Copy before awaiting: the editor may be changed while a host transport action is in progress.
        var actions = macro.Actions.Select(x => new MacroAction { Kind = x.Kind, TargetId = x.TargetId, OutputId = x.OutputId, Mode = x.Mode, Value = x.Value, UseMidiValue = x.UseMidiValue, Minimum = x.Minimum, Maximum = x.Maximum }).ToArray();
        foreach (var action in actions)
        {
            if (action.Kind is <= ControlActionKind.RouteGain) pending.Add(action);
            else { Flush(); await externalAction(new(action.Kind, action.TargetId)); }
        }
        Flush();
    }

    public static MacroExecutionResult Apply(MixerConfiguration configuration, MacroDefinition macro, float? normalizedMidiValue = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(macro);
        configuration.Validate();
        macro.Validate(configuration);
        if (normalizedMidiValue.HasValue && (!float.IsFinite(normalizedMidiValue.Value) || normalizedMidiValue.Value is < 0 or > 1)) throw new ArgumentOutOfRangeException(nameof(normalizedMidiValue));
        if (macro.Actions.Any(x => x.UseMidiValue) && !normalizedMidiValue.HasValue) throw new InvalidOperationException("此宏需要 MIDI 控制值。");
        var result = configuration.Clone();
        var external = new List<ExternalControlRequest>();
        bool changed = false;
        if (!macro.Enabled) return new(result, false, external);
        foreach (var action in macro.Actions)
        {
            float value = action.UseMidiValue ? action.Minimum + (action.Maximum - action.Minimum) * normalizedMidiValue!.Value : action.Value;
            bool Bool(bool current) => action.Mode == ControlValueMode.Toggle ? !current : action.UseMidiValue ? normalizedMidiValue!.Value >= 0.5f : action.Value != 0;
            float Gain(float current) => Math.Clamp(action.Mode == ControlValueMode.Relative ? current + value : value, -60, 12);
            switch (action.Kind)
            {
                case ControlActionKind.InputGain: { var c = result.Inputs.Single(x => x.Id == action.TargetId); c.GainDb = Gain(c.GainDb); break; }
                case ControlActionKind.OutputGain: { var c = result.Outputs.Single(x => x.Id == action.TargetId); c.GainDb = Gain(c.GainDb); break; }
                case ControlActionKind.InputMute: { var c = result.Inputs.Single(x => x.Id == action.TargetId); c.Muted = Bool(c.Muted); break; }
                case ControlActionKind.OutputMute: { var c = result.Outputs.Single(x => x.Id == action.TargetId); c.Muted = Bool(c.Muted); break; }
                case ControlActionKind.InputSolo: { var c = result.Inputs.Single(x => x.Id == action.TargetId); c.Solo = Bool(c.Solo); break; }
                case ControlActionKind.RouteEnabled: { var c = result.Routes.Single(x => x.InputId == action.TargetId && x.OutputId == action.OutputId); c.Enabled = Bool(c.Enabled); break; }
                case ControlActionKind.RouteGain: { var c = result.Routes.Single(x => x.InputId == action.TargetId && x.OutputId == action.OutputId); c.GainDb = Gain(c.GainDb); break; }
                default: external.Add(new(action.Kind, action.TargetId)); continue;
            }
            changed = true;
        }
        result.Validate();
        return new(result, changed, external);
    }
}
