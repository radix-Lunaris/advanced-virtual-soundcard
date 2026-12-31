using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Auralis.App.Controls;
using Auralis.App.Workspaces;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Checks = [];
    [STAThread]
    private static int Main(string[] args)
    {
        string reportPath = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/effects-persistence-independent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        try
        {
            // These linked controls have no application startup, MainWindow, engine,
            // device enumeration, or ProfileStore path in this executable.
            var current = MixerConfiguration.CreateDefault(10, 10);
            current.Effects[0].Reverb.RoomSize = .73f;
            current.Effects[0].ReturnGainDb = 12;
            current.Inputs[0].EffectSends["fx-1"] = -11;
            current.Outputs[0].EffectReturns["fx-1"] = -4;
            int changed = 0;
            string initial = Json(current);
            var page = new EffectsWorkspace(() => current, () => changed++);
            Check(Json(current) == initial && changed == 0, "Constructing the ten-channel auxiliary editor leaves every model value unchanged");
            page.Refresh();
            Check(Json(current) == initial && changed == 0, "Refresh preserves advanced +12 dB return gain despite the simple control's smaller range");

            var room = Find<Slider>(page, "fx-1 空间大小");
            var preset = Find<ComboBox>(page, "fx-1 预设");
            var existingSend = Find<CheckBox>(page, "fx-1 输入 in-1");
            var newSend = Find<CheckBox>(page, "fx-1 输入 in-10");
            var returnChoice = Find<CheckBox>(page, "fx-1 输出 out-1");
            var precise = Find<RotaryKnob>(page, "fx-1 预延时");
            var obsolete = current; string oldBytes = Json(obsolete);
            current = current.Clone();
            int edits = changed; room.Value = 61;
            Check(Math.Abs(current.Effects[0].Reverb.RoomSize - .61f) < .00001 && changed > edits, "An attached slider resolves the latest cloned model without needing a page rebuild");
            Check(Json(obsolete) == oldBytes, "The previously bound model stays unchanged after a profile replacement");
            precise.Value = 47;
            Check(current.Effects[0].Reverb.PreDelayMs == 47 && Json(obsolete) == oldBytes, "An attached advanced knob also resolves the latest model");
            string routes = Connections(current);
            preset.SelectedIndex = 2;
            Check(!current.Effects[0].Enabled && Connections(current) == routes && Json(obsolete) == oldBytes, "Selecting an auxiliary preset preserves effect power and all routing while editing only the current model");
            Check(current.Effects[0].ReturnGainDb == 12, "An auxiliary sound preset does not overwrite the advanced wet return gain");

            // These captured checkboxes are deliberately from before Refresh.
            // They must resolve each end by identity and preserve an existing gain.
            existingSend.IsChecked = true; existingSend.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            newSend.IsChecked = true; newSend.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(current.Inputs[0].EffectSends["fx-1"] == -11 && current.Inputs[9].EffectSends["fx-1"] == -12, "Simple input routing preserves existing send gain and adds the selected send at -12 dB");
            current.Outputs[0].EffectReturns.Remove("fx-1");
            returnChoice.IsChecked = true; returnChoice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(current.Inputs[0].EffectSends["fx-1"] == -11 && current.Outputs[0].EffectReturns["fx-1"] == 0, "Quick connect preserves an existing send level and adds only the missing return");
            Check(!current.Effects[0].Enabled && Json(obsolete) == oldBytes, "Connecting the wet route does not enable an effect or touch the old model");
            page.Refresh();
            var power = Find<ToggleButton>(page, "fx-1 启用效果");
            power.IsChecked = true; power.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Find<ComboBox>(page, "fx-1 预设").SelectedIndex = 3;
            Check(current.Effects[0].Enabled && !current.Effects[1].Enabled, "Changing a preset keeps an already enabled processor on and the other processor off");
            current.Validate(); var restored = current.Clone(); restored.Validate();
            Check(Json(current) == Json(restored), "The complete edited effect, route, power, and advanced settings survive the production in-memory profile clone");

            foreach (int rate in MixerConfiguration.SupportedSampleRates)
            {
                var processing = new ChannelProcessing();
                processing.Equalizer.Bands[2].Type = EqFilterType.Notch;
                processing.Equalizer.Bands[2].FrequencyHz = 1743;
                processing.Equalizer.Bands[2].Q = 4.7f;
                processing.Compressor.AttackMs = 83.75f;
                processing.Pitch.Mix = .37f;
                var limiter = new PeakLimiterSettings { LookaheadMs = 8, ReleaseMs = 619, CeilingDb = -11.3f };
                bool protection = false; int notifications = 0;
                string before = Json(new { processing, limiter, protection });
                var simple = new EasyProcessingWorkspace(processing, () => notifications++, rate, limiter, () => protection, value => protection = value);
                Check(Json(new { processing, limiter, protection }) == before && notifications == 0, $"{rate} Hz: opening the easy editor preserves every advanced value and effect power");
                Find<Slider>(simple, "effect-chorus-amount").Value = 72;
                Check(Math.Abs(processing.Chorus.Mix - .432f) < .00001 && !processing.Chorus.Enabled && notifications == 1, $"{rate} Hz: simple adjustment changes the real parameter while preserving its disabled state");
                Find<ComboBox>(simple, "effect-eq-preset").SelectedIndex = 3;
                Check(!processing.Equalizer.Enabled && processing.Compressor.AttackMs == 83.75f && processing.Pitch.Mix == .37f && limiter.LookaheadMs == 8 && limiter.ReleaseMs == 619, $"{rate} Hz: a tone preset preserves unrelated advanced processors and remains bypassed");
                Find<ToggleButton>(simple, "effect-chorus-power").IsChecked = true;
                var configuration = MixerConfiguration.CreateDefault(); configuration.SampleRate = rate;
                configuration.Inputs[0].Processing = processing; configuration.Outputs[0].PeakLimiter = limiter; configuration.Outputs[0].Limiter = protection;
                configuration.Validate(); var clone = configuration.Clone(); clone.Validate();
                Check(clone.Inputs[0].Processing.Chorus.Enabled && Math.Abs(clone.Inputs[0].Processing.Chorus.Mix - .432f) < .00001 && !clone.Inputs[0].Processing.Equalizer.Enabled, $"{rate} Hz: real simple-control edits and explicit power survive serialization and validation");
            }
            WriteReport(reportPath, null); Console.WriteLine($"Effects persistence: {Checks.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error) { WriteReport(reportPath, error); Console.Error.WriteLine(error); return 1; }
    }
    private static void WriteReport(string path, Exception? error) => File.WriteAllText(path, JsonSerializer.Serialize(new
    {
        passed = Checks.Count, failed = error is null ? 0 : 1, checks = Checks, error = error?.ToString(),
        sourceHashes = new[] { "src/Auralis.App/Workspaces/EffectsWorkspace.cs", "src/Auralis.App/Workspaces/EasyProcessingWorkspace.cs" }.ToDictionary(file => file, file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))),
        linkedProductionControls = true, openedApplicationWindows = 0, constructedMainWindows = 0,
        startedAudioEngines = 0, openedAudioEndpoints = 0, profileFileReadsOrWrites = 0,
        limitation = "In-memory WPF controls, model validation and serialization only; no device, live audio or disk profile persistence claim."
    }, new JsonSerializerOptions { WriteIndented = true }));
    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
    private static string Connections(MixerConfiguration config) => Json(new { Inputs = config.Inputs.Select(input => new { input.EffectSends, input.PreFaderEffectSends }), Outputs = config.Outputs.Select(output => output.EffectReturns) });
    private static void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); Checks.Add(name); }
    private static T Find<T>(DependencyObject root, string name) where T : DependencyObject => All(root).OfType<T>().Single(item => AutomationProperties.GetName(item) == name);
    private static IEnumerable<DependencyObject> All(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>(); var seen = new HashSet<DependencyObject>(); pending.Push(root);
        while (pending.Count > 0)
        {
            var item = pending.Pop(); if (!seen.Add(item)) continue; yield return item;
            foreach (object child in LogicalTreeHelper.GetChildren(item)) if (child is DependencyObject dependency) pending.Push(dependency);
            if (item is Visual or System.Windows.Media.Media3D.Visual3D) for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) pending.Push(VisualTreeHelper.GetChild(item, i));
        }
    }
}
