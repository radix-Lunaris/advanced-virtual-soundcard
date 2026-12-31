using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    private static readonly List<object> Layouts = [];
    private static readonly string[] EffectIds = ["eq", "compressor", "gate", "denoise", "deesser", "chorus", "pitch", "multiband", "spatial", "limiter", "protection"];

    [STAThread]
    private static int Main(string[] args)
    {
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/easy-processing-ui-verification.json");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        try
        {
            var app = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            var custom = new ChannelProcessing(); var customLimiter = new PeakLimiterSettings(); bool protection = false; int changes = 0;
            custom.Equalizer.Bands[0].GainDb = 4.25f; custom.Equalizer.Bands[2].FrequencyHz = 1320; custom.Equalizer.Bands[^1].GainDb = -17.5f;
            custom.Compressor.AttackMs = 18.75f; custom.Compressor.Ratio = 18.25f; custom.NoiseReduction.ThresholdDb = -63; custom.Chorus.DepthMs = 7.4f; custom.Chorus.Mix = .92f;
            custom.Pitch.Semitones = -4.5f; custom.Spatial.Distance = 2.5f; customLimiter.CeilingDb = -2.4f;
            string before = JsonSerializer.Serialize(new { custom, customLimiter, protection });
            var panel = Create(custom, () => changes++, customLimiter, () => protection, value => protection = value);
            Arrange(panel, 1000);
            Check(JsonSerializer.Serialize(new { custom, customLimiter, protection }) == before && changes == 0, "Creating and arranging the simple panel preserves every existing processing parameter without firing a change");
            Check(Descendants<TextBox>(panel).Count() == 0, "Simple controls do not require typing raw parameters");
            Check(EffectIds.All(id => Find<ToggleButton>(panel, $"effect-{id}-power").IsChecked == false), "Every default effect is visibly off");
            Check(Descendants<Slider>(panel).All(slider => slider.Cursor == System.Windows.Input.Cursors.Arrow), "Effect sliders retain the ordinary arrow cursor");
            var processing = new ChannelProcessing(); var limiter = new PeakLimiterSettings(); protection = false; changes = 0;
            panel = Create(processing, () => changes++, limiter, () => protection, value => protection = value);
            Arrange(panel, 1000);
            var switches = new Dictionary<string, Func<bool>>
            {
                ["eq"] = () => processing.Equalizer.Enabled, ["compressor"] = () => processing.Compressor.Enabled,
                ["gate"] = () => processing.Gate.Enabled, ["denoise"] = () => processing.NoiseReduction.Enabled,
                ["deesser"] = () => processing.DeEsser.Enabled, ["chorus"] = () => processing.Chorus.Enabled,
                ["pitch"] = () => processing.Pitch.Enabled, ["multiband"] = () => processing.Multiband.Enabled,
                ["spatial"] = () => processing.Spatial.Enabled, ["limiter"] = () => limiter.Enabled, ["protection"] = () => protection
            };
            foreach (string id in EffectIds)
            {
                var toggle = Find<ToggleButton>(panel, $"effect-{id}-power"); int previousChanges = changes;
                toggle.IsChecked = true;
                Check(switches[id]() && changes > previousChanges && toggle.Content?.ToString() == "开启", $"{id}: explicit power turns on the real effect and displays its state");
                toggle.IsChecked = false;
                Check(!switches[id]() && toggle.Content?.ToString() == "关闭", $"{id}: explicit power bypasses the real effect");
            }
            Check(Descendants<Slider>(panel).All(slider => slider.Template.FindName("PART_Track", slider) is Track { Thumb: not null, DecreaseRepeatButton: not null, IncreaseRepeatButton: not null } track && Math.Abs(track.Minimum - slider.Minimum) < .001 && Math.Abs(track.Maximum - slider.Maximum) < .001 && Math.Abs(track.Value - slider.Value) < .001 && track.Thumb.Cursor == System.Windows.Input.Cursors.Arrow), "Custom slider templates contain real synchronized tracks, repeat buttons, and arrow-cursor drag handles");
            var dragSlider = Find<Slider>(panel, "effect-eq-brightness"); var dragTrack = (Track)dragSlider.Template.FindName("PART_Track", dragSlider);
            float gainBeforeDrag = processing.Equalizer.Bands[^1].GainDb;
            dragTrack.Thumb.RaiseEvent(new DragDeltaEventArgs(20, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Check(processing.Equalizer.Bands[^1].GainDb != gainBeforeDrag && !processing.Equalizer.Enabled, "Dragging the actual custom thumb changes the real EQ value without automatically enabling it");
            foreach (string id in EffectIds.Where(id => id != "protection"))
            {
                var slider = Descendants<Slider>(panel).FirstOrDefault(element => AutomationProperties.GetName(element).StartsWith($"effect-{id}-", StringComparison.Ordinal));
                Check(slider is not null, $"{id}: a simple real-parameter slider is available");
                string modelBefore = JsonSerializer.Serialize(new { processing, limiter }); int previousChanges = changes;
                slider!.Value = Math.Abs(slider.Value - slider.Maximum) < .001 ? slider.Minimum : slider.Maximum;
                Check(JsonSerializer.Serialize(new { processing, limiter }) != modelBefore && changes > previousChanges, $"{id}: moving the simple slider changes real DSP settings and notifies the application");
                Check(!switches[id](), $"{id}: preparing an effect strength leaves the effect off");
            }
            var preset = Find<ComboBox>(panel, "effect-eq-preset");
            string eqBefore = JsonSerializer.Serialize(processing.Equalizer); int beforePresetChanges = changes;
            preset.SelectedIndex = preset.SelectedIndex == preset.Items.Count - 1 ? 0 : preset.Items.Count - 1;
            Check(JsonSerializer.Serialize(processing.Equalizer) != eqBefore && changes > beforePresetChanges && !processing.Equalizer.Enabled, "Choosing an EQ preset changes its real bands without automatically enabling the equalizer");
            var configuration = MixerConfiguration.CreateDefault(1, 1); configuration.Inputs[0].Processing = processing; configuration.Outputs[0].PeakLimiter = limiter;
            configuration.Validate(); Check(true, "All simple control extremes and the EQ preset remain valid production audio settings");
            processing.Compressor.Enabled = true; processing.NoiseReduction.Enabled = true; limiter.Enabled = true; protection = true;
            before = JsonSerializer.Serialize(new { processing, limiter, protection }); changes = 0;
            var enabledPanel = Create(processing, () => changes++, limiter, () => protection, value => protection = value); Arrange(enabledPanel, 1000);
            Check(JsonSerializer.Serialize(new { processing, limiter, protection }) == before && changes == 0, "Reopening a panel preserves the user's explicit enabled effects and precise parameters");
            Check(Find<ToggleButton>(enabledPanel, "effect-compressor-power").IsChecked == true && Find<ToggleButton>(enabledPanel, "effect-limiter-power").IsChecked == true, "Existing enabled effects display their actual enabled state");
            var disabledBands = new ChannelProcessing();
            foreach (var band in disabledBands.Equalizer.Bands) band.Enabled = false;
            foreach (var band in disabledBands.Multiband.Bands) band.Enabled = false;
            string disabledBandsBefore = JsonSerializer.Serialize(disabledBands); changes = 0;
            var disabledBandsPanel = Create(disabledBands, () => changes++, new PeakLimiterSettings(), () => false, _ => { }); Arrange(disabledBandsPanel, 1000);
            Check(JsonSerializer.Serialize(disabledBands) == disabledBandsBefore && changes == 0, "All-disabled EQ and multiband bands remain untouched until the user enables their effect");
            Find<ToggleButton>(disabledBandsPanel, "effect-eq-power").IsChecked = true; Find<ToggleButton>(disabledBandsPanel, "effect-multiband-power").IsChecked = true;
            Check(disabledBands.Equalizer.Enabled && disabledBands.Equalizer.Bands.All(band => band.Enabled) && disabledBands.Multiband.Enabled && disabledBands.Multiband.Bands.All(band => band.Enabled), "Explicitly enabling a previously all-disabled EQ or multiband makes its real processing bands usable");
            var mixedBands = new ChannelProcessing();
            foreach (var band in mixedBands.Equalizer.Bands) band.Enabled = false; mixedBands.Equalizer.Bands[0].Enabled = true;
            foreach (var band in mixedBands.Multiband.Bands) band.Enabled = false; mixedBands.Multiband.Bands[0].Enabled = true;
            bool[] expectedEqBands = mixedBands.Equalizer.Bands.Select(band => band.Enabled).ToArray(), expectedDynamicBands = mixedBands.Multiband.Bands.Select(band => band.Enabled).ToArray();
            var mixedBandsPanel = Create(mixedBands, () => { }, new PeakLimiterSettings(), () => false, _ => { }); Arrange(mixedBandsPanel, 1000);
            Find<ToggleButton>(mixedBandsPanel, "effect-eq-power").IsChecked = true;
            Check(mixedBands.Equalizer.Enabled && mixedBands.Equalizer.Bands.Select(band => band.Enabled).SequenceEqual(expectedEqBands), "Enabling an EQ preserves a user's selectively disabled bands");
            Find<ToggleButton>(mixedBandsPanel, "effect-multiband-power").IsChecked = true;
            Check(mixedBands.Multiband.Enabled && mixedBands.Multiband.Bands.Select(band => band.Enabled).SequenceEqual(expectedDynamicBands), "Enabling multiband dynamics preserves a user's selectively disabled bands");
            var defaultPanel = Create(new ChannelProcessing(), () => { }, new PeakLimiterSettings(), () => false, _ => { });
            VerifyLayout(defaultPanel, 600, report); VerifyLayout(defaultPanel, 1000, report);
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, layouts = Layouts, productionSourceLinked = true, opensAudioDevices = false, createsMainWindow = false, readsOrWritesUserProfile = false }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Easy processing UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error); Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString(), checks = Passed }, new JsonSerializerOptions { WriteIndented = true })); return 1;
        }
    }

    private static FrameworkElement Create(ChannelProcessing processing, Action changed, PeakLimiterSettings limiter, Func<bool> readProtection, Action<bool> writeProtection)
    {
        var type = Assembly.GetExecutingAssembly().GetType("Auralis.App.Workspaces.EasyProcessingWorkspace", true)!;
        return (FrameworkElement)Activator.CreateInstance(type, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [processing, changed, 48000, limiter, readProtection, writeProtection], null)!;
    }
    private static void Arrange(FrameworkElement panel, double width) { panel.Measure(new Size(width, 900)); panel.Arrange(new Rect(0, 0, width, 900)); panel.UpdateLayout(); }
    private static void VerifyLayout(FrameworkElement panel, int width, string report)
    {
        Arrange(panel, width); var modules = Descendants<Border>(panel).Where(element => AutomationProperties.GetName(element).EndsWith("-module", StringComparison.Ordinal)).ToArray();
        Check(modules.Length == EffectIds.Length, $"{width} DIP: every effect retains its complete module");
        var viewport = Descendants<ScrollContentPresenter>(panel).First();
        foreach (var module in modules)
        {
            var bounds = module.TransformToAncestor(viewport).TransformBounds(new Rect(0, 0, module.ActualWidth, module.ActualHeight));
            Check(bounds.Left >= -.5 && bounds.Right <= viewport.ActualWidth + .5 && module.ActualHeight > 40, $"{width} DIP: {AutomationProperties.GetName(module)} fits the available width");
        }
        Check(((ScrollViewer)panel).ScrollableWidth < .5, $"{width} DIP: simple controls require no horizontal scrolling");
        string snapshot = Path.Combine(Path.GetDirectoryName(report)!, $"easy-processing-{width}.png");
        var bitmap = new RenderTargetBitmap(width, 900, 96, 96, PixelFormats.Pbgra32); bitmap.Render(panel);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var stream = File.Create(snapshot)) encoder.Save(stream);
        Layouts.Add(new { width, height = 900, moduleCount = modules.Length, snapshot });
    }
    private static T Find<T>(DependencyObject parent, string name) where T : DependencyObject => Descendants<T>(parent).Single(element => AutomationProperties.GetName(element) == name);
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); Console.WriteLine("PASS " + description); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); if (child is T match) yield return match; foreach (var item in Descendants<T>(child)) yield return item;
        }
    }
}
