using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App.Workspaces;
using Auralis.Core;

internal static class Program
{
    private static readonly List<string> Passed = [];
    [STAThread]
    private static int Main(string[] args)
    {
        var reportPath = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/easy-aux-ui-verification.json");
        var screenshotPath = Path.ChangeExtension(reportPath, ".png");
        var wideScreenshotPath = Path.ChangeExtension(reportPath, ".wide.png");
        var profilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "profile.json");
        var profileHash = Hash(profilePath);
        try
        {
            var app = new Application();
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), resources.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            var config = MixerConfiguration.CreateDefault(3, 3);
            config.Effects[0].Enabled = config.Effects[1].Enabled = false;
            config.Effects[0].Reverb.RoomSize = .73f;
            config.Effects[0].ReturnGainDb = -4.5f;
            config.Effects[1].Delay.TimeMs = 471;
            config.Effects[1].Delay.PingPong = false;
            config.Inputs[1].EffectSends["fx-2"] = -9;
            config.Outputs[0].EffectReturns["fx-1"] = 0;
            config.Outputs[1].EffectReturns["fx-1"] = -3;
            config.Outputs[2].EffectReturns.Remove("fx-1");
            var before = JsonSerializer.Serialize(config);
            int changes = 0;
            var page = new EffectsWorkspace(() => config, () => changes++) { Background = new SolidColorBrush(Color.FromRgb(17, 19, 24)), FontFamily = new FontFamily("Segoe UI") };
            Arrange(page, 1000, 800);
            Check(JsonSerializer.Serialize(config) == before && changes == 0, "Constructing and laying out the real WPF auxiliary page preserves all model bytes and raises no edit callback");
            page.Refresh(); Arrange(page, 1000, 800);
            Check(JsonSerializer.Serialize(config) == before && changes == 0, "Refreshing the real page does not overwrite custom parameters, routing, names or effect power states");
            foreach (string id in new[] { "fx-1", "fx-2" })
            {
                Check(!Find<Expander>(page, id + " 高级参数与路由").IsExpanded, id + " advanced numeric parameters and sends/returns begin collapsed");
                var power = Find<ToggleButton>(page, id + " 启用效果");
                Check(power.IsChecked == false && power.Content?.ToString()?.Contains("关闭") == true, id + " has an explicit visible off state");
            }
            var sendsBefore = Connections(config);
            var reverbPreset = Find<ComboBox>(page, "fx-1 预设");
            Check(reverbPreset.SelectedIndex == 0 && reverbPreset.Items.Count >= 4, "Reverb opens with a neutral custom selection and offers practical presets");
            reverbPreset.SelectedIndex = 1;
            Check(config.Effects[0].Reverb.RoomSize != .73f && changes > 0, "Selecting a reverb preset writes real reverb parameters");
            Check(config.Effects.All(effect => !effect.Enabled) && Connections(config) == sendsBefore, "Choosing a reverb preset does not enable any effect or alter send/return routing");
            var delayBefore = JsonSerializer.Serialize(config.Effects[1].Delay);
            var delayPreset = Find<ComboBox>(page, "fx-2 预设"); delayPreset.SelectedIndex = 1;
            Check(JsonSerializer.Serialize(config.Effects[1].Delay) != delayBefore, "Selecting a delay preset writes real delay parameters");
            Check(config.Effects.All(effect => !effect.Enabled) && Connections(config) == sendsBefore, "Choosing a delay preset does not enable effects or add connections");
            int editsBefore = changes;
            Find<Slider>(page, "fx-1 空间大小").Value = 67;
            Check(Math.Abs(config.Effects[0].Reverb.RoomSize - .67f) < .00001 && changes > editsBefore, "The room-size slider changes the production reverb room size and invokes the edit callback");
            var simpleSliders = All<Slider>(page).Where(slider => AutomationProperties.GetName(slider) is "fx-1 空间大小" or "fx-1 余韵柔和度" or "fx-1 音效音量" or "fx-2 回声间隔" or "fx-2 回声次数" or "fx-2 音效音量").ToArray();
            Check(simpleSliders.Length == 6 && simpleSliders.All(slider => { slider.ApplyTemplate(); return slider.Template.FindName("PART_Track", slider) is Track { Thumb: not null }; }), "Every simple slider applies a working PART_Track and Thumb template");
            Check(simpleSliders.All(slider => slider.Cursor == Cursors.Arrow && slider.ForceCursor && ((Track)slider.Template.FindName("PART_Track", slider)).Thumb.Cursor == Cursors.Arrow), "Simple sliders force the normal arrow pointer through their thumb controls");
            var roomSlider = Find<Slider>(page, "fx-1 空间大小");
            double roomBeforeStep = roomSlider.Value; int editsBeforeStep = changes;
            Check(Slider.IncreaseSmall.CanExecute(null, roomSlider) && Slider.DecreaseSmall.CanExecute(null, roomSlider), "Both small-step routed commands remain enabled on the custom room-size slider");
            Slider.IncreaseSmall.Execute(null, roomSlider);
            Check(Math.Abs(roomSlider.Value - roomBeforeStep - roomSlider.SmallChange) < .00001 && Math.Abs(config.Effects[0].Reverb.RoomSize - roomSlider.Value / 100) < .00001 && changes > editsBeforeStep && config.Effects.All(effect => !effect.Enabled), "Increasing the slider by its routed command writes the actual room-size parameter without enabling effects");
            Slider.DecreaseSmall.Execute(null, roomSlider);
            Check(Math.Abs(roomSlider.Value - roomBeforeStep) < .00001 && Math.Abs(config.Effects[0].Reverb.RoomSize - .67f) < .00001 && config.Effects.All(effect => !effect.Enabled), "Decreasing the slider by its routed command restores the actual room-size parameter without enabling effects");
            Arrange(page, 1000, 800);
            var roomTrack = (Track)roomSlider.Template.FindName("PART_Track", roomSlider); var roomThumb = roomTrack.Thumb;
            var thumbCenter = new Point(roomThumb.ActualWidth / 2, roomThumb.ActualHeight / 2);
            var hit = VisualTreeHelper.HitTest(roomThumb, thumbCenter)?.VisualHit;
            Check(roomThumb.IsEnabled && roomThumb.IsHitTestVisible && roomThumb.ActualWidth >= 14 && roomThumb.ActualHeight >= 18 && hit is not null && (ReferenceEquals(hit, roomThumb) || Ancestors(hit).Contains(roomThumb)), "The real room-size thumb has a measured, hit-testable drag area");
            double beforeDrag = roomSlider.Value; int editsBeforeDrag = changes;
            roomThumb.RaiseEvent(new DragDeltaEventArgs(12, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Check(roomSlider.Value > beforeDrag && Math.Abs(config.Effects[0].Reverb.RoomSize - roomSlider.Value / 100) < .00001 && changes > editsBeforeDrag && config.Effects.All(effect => !effect.Enabled) && Connections(config) == sendsBefore, "A thumb drag event follows the real slider handler and edits room size while keeping effects off and routes intact");
            roomSlider.Value = roomBeforeStep;
            Find<Slider>(page, "fx-1 余韵柔和度").Value = 32;
            Check(Math.Abs(config.Effects[0].Reverb.Damping - .32f) < .00001, "The softness slider changes production damping");
            Find<Slider>(page, "fx-2 回声间隔").Value = 525;
            Check(Math.Abs(config.Effects[1].Delay.TimeMs - 525) < .00001, "The echo-interval slider changes production delay time");
            Find<Slider>(page, "fx-2 回声次数").Value = 45;
            Check(Math.Abs(config.Effects[1].Delay.Feedback - .45f) < .00001, "The echo-repeat slider changes production feedback");
            Find<Slider>(page, "fx-1 音效音量").Value = 50;
            Check(Math.Abs(config.Effects[0].ReturnGainDb - 20 * Math.Log10(.5)) < .00001, "The wet-level percentage slider changes the actual auxiliary return gain to the matching decibel value");
            Check(config.Effects.All(effect => !effect.Enabled) && Connections(config) == sendsBefore, "Preparing all simple slider values leaves all effect power states off and routing unchanged");
            var reverbPower = Find<ToggleButton>(page, "fx-1 启用效果"); Click(reverbPower, true);
            Check(config.Effects[0].Enabled && !config.Effects[1].Enabled && reverbPower.Content?.ToString()?.Contains("开启") == true, "Explicitly enabling reverb affects only its own real processor and visible state");
            Click(reverbPower, false);
            Check(config.Effects.All(effect => !effect.Enabled), "Explicitly disabling reverb restores dry processing");
            Check(Find<CheckBox>(page, "fx-1 输入 in-3").IsChecked == false && Find<CheckBox>(page, "fx-1 输出 out-3").IsChecked == false, "Simple multi-select controls accurately show absent input sends and output returns");
            Click(Find<CheckBox>(page, "fx-1 输入 in-3"), true);
            Click(Find<CheckBox>(page, "fx-1 输出 out-3"), true);
            Check(config.Inputs[2].EffectSends.GetValueOrDefault("fx-1", -99) == -12 && config.Outputs[2].EffectReturns.GetValueOrDefault("fx-1", -99) == 0 && config.Effects.All(effect => !effect.Enabled), "Selecting simple input/output connections adds only the chosen send and return without enabling effects");
            Check(config.Inputs[1].EffectSends["fx-2"] == -9 && config.Outputs[1].EffectReturns["fx-1"] == -3 && config.Outputs[0].EffectReturns["fx-1"] == 0, "Simple connection selection preserves all previously configured connection levels and supports multiple outputs");
            Click(Find<CheckBox>(page, "fx-1 输入 in-3"), false);
            Check(!config.Inputs[2].EffectSends.ContainsKey("fx-1") && config.Outputs[2].EffectReturns.ContainsKey("fx-1") && !config.Effects[0].Enabled, "Cancelling one simple input selection leaves output selections and the effect power independent");
            var advanced = Find<Expander>(page, "fx-1 高级参数与路由"); advanced.IsExpanded = true; Arrange(page, 1000, 800);
            Check(Find<TextBox>(page, "fx-1 空间 精确值") is not null && Find<TextBox>(page, "fx-1 返回增益 精确值") is not null, "Advanced editing retains the original precise reverb and return parameters");
            var preciseRoom = Find<TextBox>(page, "fx-1 空间 精确值");
            Check(double.Parse(preciseRoom.Text, System.Globalization.CultureInfo.InvariantCulture) == 67, "Opening advanced controls reflects the room size prepared with the simple slider");
            preciseRoom.Text = "81"; preciseRoom.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, preciseRoom, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Check(Math.Abs(config.Effects[0].Reverb.RoomSize - .81f) < .00001 && !config.Effects[0].Enabled, "Precise advanced edits modify the same processor without enabling it");
            advanced.IsExpanded = false; Arrange(page, 1000, 800);
            Check(Math.Abs(Find<Slider>(page, "fx-1 空间大小").Value - 81) < .00001, "Collapsing advanced controls refreshes the matching simple slider");
            Find<Expander>(page, "fx-1 高级参数与路由").IsExpanded = true; Arrange(page, 1000, 800);
            var send = Find<ToggleButton>(page, "虚拟输入 1 fx-1 启用发送"); Click(send, true);
            Check(config.Inputs[0].EffectSends.ContainsKey("fx-1") && !config.Effects[0].Enabled, "The original input-send connection can be enabled without switching on the effect");
            var position = Find<ComboBox>(page, "虚拟输入 1 fx-1 发送位置"); position.SelectedIndex = 1;
            Check(config.Inputs[0].PreFaderEffectSends.Contains("fx-1") && !config.Effects[0].Enabled, "Advanced pre-fader sends retain their original behavior without enabling the effect");
            Click(send, false);
            Check(!config.Inputs[0].EffectSends.ContainsKey("fx-1") && !config.Inputs[0].PreFaderEffectSends.Contains("fx-1"), "Disabling the send also clears only its associated pre-fader entry");
            var outputName = $"{OutputBusAddressing.GetAddress(config, config.Outputs[0])} · {config.Outputs[0].Name}";
            var receive = Find<ToggleButton>(page, outputName + " fx-1 启用返回"); Click(receive, false);
            Check(!config.Outputs[0].EffectReturns.ContainsKey("fx-1") && config.Outputs[1].EffectReturns.ContainsKey("fx-1") && !config.Effects[0].Enabled, "Output return editing retains independent per-output routing");
            var savedReverb = JsonSerializer.Serialize(config.Effects[0].Reverb);
            Find<ComboBox>(page, "效果 1 类型").SelectedIndex = 1;
            Check(config.Effects[0].Kind == AuxiliaryEffectKind.Delay && Find<Slider>(page, "fx-1 回声间隔") is not null && !config.Effects[0].Enabled && JsonSerializer.Serialize(config.Effects[0].Reverb) == savedReverb, "Changing effect type rebuilds the appropriate simple controls without discarding the alternate processor's parameters or enabling sound");
            Find<ComboBox>(page, "效果 1 类型").SelectedIndex = 0;
            Check(config.Effects[0].Kind == AuxiliaryEffectKind.Reverb && JsonSerializer.Serialize(config.Effects[0].Reverb) == savedReverb, "Returning to reverb preserves its prepared sound parameters");
            config.Effects[1].Enabled = true; before = JsonSerializer.Serialize(config); page.Refresh(); Arrange(page, 1000, 800);
            Check(JsonSerializer.Serialize(config) == before && Find<ToggleButton>(page, "fx-2 启用效果").IsChecked == true, "Refreshing an explicitly enabled existing effect preserves its enabled state and all saved values");
            var previousConfig = config; var previousJson = JsonSerializer.Serialize(previousConfig); config = config.Clone(); config.Effects[0].Reverb.RoomSize = .44f;
            page.Refresh(); Arrange(page, 1000, 800); Find<Slider>(page, "fx-1 空间大小").Value = 53;
            Check(Math.Abs(config.Effects[0].Reverb.RoomSize - .53f) < .00001 && JsonSerializer.Serialize(previousConfig) == previousJson, "Refreshing after configuration replacement binds edits to the new model and leaves the old model unchanged");
            config.Effects[1].Enabled = false; page.Refresh(); Arrange(page, 1000, 800);
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!); SaveImage(page, wideScreenshotPath, 1000, 800);
            Arrange(page, 600, 800);
            var rack1 = Find<FrameworkElement>(page, "fx-1 效果处理器");
            var rack2 = Find<FrameworkElement>(page, "fx-2 效果处理器");
            var bounds1 = rack1.TransformToAncestor(page).TransformBounds(new Rect(new Point(), rack1.RenderSize));
            var bounds2 = rack2.TransformToAncestor(page).TransformBounds(new Rect(new Point(), rack2.RenderSize));
            Check(bounds1.Width <= 600 && bounds2.Width <= 600 && bounds1.Left >= 0 && bounds2.Left >= 0 && bounds1.Right <= 600.1 && bounds2.Right <= 600.1, "Both effect racks stay within the 600-pixel viewport width");
            Check(bounds2.Top > bounds1.Top && Math.Abs(bounds2.Left - bounds1.Left) < 1, "Narrow layout stacks the auxiliary racks vertically");
            Check(All<ScrollViewer>(page).Any(scroll => scroll.Content is Grid) && All<ScrollViewer>(page).Where(scroll => scroll.Content is Grid).All(scroll => scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled), "The simplified auxiliary page never requires horizontal scrolling");
            Check(All<TextBox>(page).All(text => Ancestors(text).Any(ancestor => ancestor is Expander { IsExpanded: false })), "Default simple auxiliary controls do not expose direct parameter text boxes");
            config.Validate();
            Check(true, "All edited auxiliary parameters and route connections remain valid production configuration");
            Check(Hash(profilePath) == profileHash, "The verification leaves real user profile bytes unchanged");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            SaveImage(page, screenshotPath, 600, 800);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 0, checks = Passed, realWpfControls = true, shownApplicationWindows = 0, openedAudioEndpoints = 0, profileUnchanged = true, screenshot = screenshotPath, wideScreenshot = wideScreenshotPath }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Easy auxiliary UI: {Passed.Count} passed, 0 failed."); return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error); Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { passed = Passed.Count, failed = 1, error = error.ToString(), profileUnchanged = Hash(profilePath) == profileHash })); return 1;
        }
    }
    private static void Click(ToggleButton button, bool state) { button.IsChecked = state; button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
    private static string Connections(MixerConfiguration config) => JsonSerializer.Serialize(new { inputs = config.Inputs.Select(input => new { input.Id, input.EffectSends, input.PreFaderEffectSends }), outputs = config.Outputs.Select(output => new { output.Id, output.EffectReturns }) });
    private static void Arrange(FrameworkElement page, double width, double height) { page.Width = width; page.Height = height; page.Measure(new Size(width, height)); page.Arrange(new Rect(0, 0, width, height)); page.UpdateLayout(); Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render); page.UpdateLayout(); }
    private static void SaveImage(FrameworkElement page, string path, int width, int height) { var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(page); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream); }
    private static string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); Passed.Add(description); Console.WriteLine("PASS " + description); }
    private static T Find<T>(DependencyObject root, string name) where T : DependencyObject => All<T>(root).Single(element => AutomationProperties.GetName(element) == name);
    private static IEnumerable<DependencyObject> Nodes(DependencyObject root) { var seen = new HashSet<DependencyObject>(); var pending = new Stack<DependencyObject>(); pending.Push(root); while (pending.Count > 0) { var next = pending.Pop(); if (!seen.Add(next)) continue; yield return next; foreach (object child in LogicalTreeHelper.GetChildren(next)) if (child is DependencyObject dependency) pending.Push(dependency); if (next is Visual or System.Windows.Media.Media3D.Visual3D) for (int i = 0; i < VisualTreeHelper.GetChildrenCount(next); i++) pending.Push(VisualTreeHelper.GetChild(next, i)); } }
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject => Nodes(root).OfType<T>();
    private static IEnumerable<DependencyObject> Ancestors(DependencyObject child) { for (var next = LogicalTreeHelper.GetParent(child) ?? VisualTreeHelper.GetParent(child); next is not null; next = LogicalTreeHelper.GetParent(next) ?? (next is Visual ? VisualTreeHelper.GetParent(next) : null)) yield return next; }
}
