using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App.Workspaces;

/// <summary>Plain-language controls over the selected channel's real DSP settings.</summary>
internal sealed class EasyProcessingWorkspace : ScrollViewer
{
    private readonly Action _changed;
    private static readonly Brush Surface = Brush("#1A2029");
    private static readonly Brush Line = Brush("#303A48");
    private static readonly Brush Ink = Brush("#EDF2F8");
    private static readonly Brush Muted = Brush("#A5B1C2");
    private static readonly Brush Accent = Brush("#64E2C4");
    private static readonly Style SliderStyle = CreateSliderStyle();

    public EasyProcessingWorkspace(ChannelProcessing processing, Action changed, int sampleRate = 48000,
        PeakLimiterSettings? limiter = null, Func<bool>? readProtection = null, Action<bool>? writeProtection = null)
    {
        ArgumentNullException.ThrowIfNull(processing); ArgumentNullException.ThrowIfNull(changed);
        if (sampleRate is < 32000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _changed = changed;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto; HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FontFamily = new FontFamily("Segoe UI"); Foreground = Ink; Background = Brush("#10141B"); Cursor = Cursors.Arrow; ForceCursor = true;
        AutomationProperties.SetName(this, "音效简单调节");
        var body = new StackPanel { Margin = new Thickness(0, 0, 9, 14) };
        var rack = new EffectRackPanel(); body.Children.Add(rack);

        var tone = new StackPanel();
        var presets = new[]
        {
            new TonePreset("选择音色预设", null),
            new TonePreset("自然平直", [0, 0, 0, 0, 0, 0]),
            new TonePreset("人声清晰", [-2, -2, 0, 2, 1, 0]),
            new TonePreset("温暖柔和", [3, 1, 0, -1, -2, -2]),
            new TonePreset("低频饱满", [5, 2, 0, 0, 0, 0])
        };
        var preset = new ComboBox { ItemsSource = presets, SelectedIndex = 0, MinHeight = 32, FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(preset, "effect-eq-preset");
        Slider? brightness = null; bool updatingTone = false;
        preset.SelectionChanged += (_, _) =>
        {
            if (preset.SelectedItem is not TonePreset { Gains: { } gains }) return;
            for (int i = 0; i < processing.Equalizer.Bands.Count; i++)
            {
                var band = processing.Equalizer.Bands[i]; band.GainDb = gains[i]; band.Enabled = true;
                band.Type = i == 0 ? EqFilterType.LowShelf : i == 5 ? EqFilterType.HighShelf : EqFilterType.Peak;
                band.FrequencyHz = new[] { 80f, 250, 1000, 3500, 8000, 16000 }[i]; band.Q = .707f;
            }
            if (brightness is not null) { updatingTone = true; try { brightness.Value = gains[^1]; } finally { updatingTone = false; } }
            Changed();
        };
        tone.Children.Add(preset);
        tone.Children.Add(Slide("eq", "brightness", "明亮度", "柔和", "明亮", -8, 8, processing.Equalizer.Bands[^1].GainDb, value =>
        {
            if (updatingTone) return;
            var band = processing.Equalizer.Bands[^1]; band.GainDb = (float)value; band.Enabled = true;
            band.Type = EqFilterType.HighShelf; band.FrequencyHz = Math.Min(8000, sampleRate * .4f);
        }, out brightness, value => value < -1 ? "柔和" : value > 1 ? "明亮" : "自然", notify: () => !updatingTone));
        rack.Children.Add(Module("eq", "音色均衡", "让声音更清晰、温暖，或增加低频。", () => processing.Equalizer.Enabled, value =>
        {
            processing.Equalizer.Enabled = value;
            if (value && processing.Equalizer.Bands.All(band => !band.Enabled)) foreach (var band in processing.Equalizer.Bands) band.Enabled = true;
        }, tone));

        rack.Children.Add(Module("compressor", "人声音量均衡", "缩小忽大忽小的音量差，讲话更平稳。", () => processing.Compressor.Enabled, value => processing.Compressor.Enabled = value,
            Amount("compressor", Inverse(processing.Compressor.Ratio, 1, 6), amount =>
            { processing.Compressor.ThresholdDb = (float)(-6 - 30 * amount); processing.Compressor.Ratio = (float)(1 + 5 * amount); })));
        rack.Children.Add(Module("denoise", "环境底噪抑制", "减轻持续的风扇声、空调声和细微底噪。", () => processing.NoiseReduction.Enabled, value => processing.NoiseReduction.Enabled = value,
            Amount("denoise", processing.NoiseReduction.ReductionDb / 36d, amount => processing.NoiseReduction.ReductionDb = (float)(36 * amount))));
        rack.Children.Add(Module("gate", "停顿时静音", "不讲话时压低背景声音，适合语音聊天。", () => processing.Gate.Enabled, value => processing.Gate.Enabled = value,
            Amount("gate", Inverse(processing.Gate.ThresholdDb, -70, -25), amount => processing.Gate.ThresholdDb = (float)(-70 + 45 * amount))));
        rack.Children.Add(Module("deesser", "刺耳齿音抑制", "柔化“丝、齿”一类过尖的人声。", () => processing.DeEsser.Enabled, value => processing.DeEsser.Enabled = value,
            Amount("deesser", processing.DeEsser.MaxReductionDb / 24d, amount => processing.DeEsser.MaxReductionDb = (float)(24 * amount))));
        rack.Children.Add(Module("chorus", "合唱增厚", "叠加轻微变化的声音，让声音更丰满。", () => processing.Chorus.Enabled, value => processing.Chorus.Enabled = value,
            Amount("chorus", processing.Chorus.Mix / .6d, amount => processing.Chorus.Mix = (float)(.6 * amount))));
        var pitch = Slide("pitch", "semitones", "声音高低", "低沉", "高亢", -12, 12, processing.Pitch.Semitones, value => processing.Pitch.Semitones = (float)value, out _,
            value => Math.Abs(value) < .01 ? "原调" : value < 0 ? $"降低 {Math.Abs(value):0} 半音" : $"升高 {value:0} 半音", step: 1);
        rack.Children.Add(Module("pitch", "变调", "改变音高；中间位置保留原来的声音。", () => processing.Pitch.Enabled, value => processing.Pitch.Enabled = value, pitch));
        rack.Children.Add(Module("multiband", "多频段动态均衡", "分别控制低、中、高频的音量起伏。", () => processing.Multiband.Enabled, value =>
            { processing.Multiband.Enabled = value; if (value && processing.Multiband.Bands.All(band => !band.Enabled)) foreach (var band in processing.Multiband.Bands) band.Enabled = true; },
            Amount("multiband", Inverse(processing.Multiband.Bands.Average(band => band.Ratio), 1, 5), amount =>
            { foreach (var band in processing.Multiband.Bands) { band.ThresholdDb = (float)(-6 - 30 * amount); band.Ratio = (float)(1 + 4 * amount); band.Enabled = true; } })));
        var spatial = new StackPanel();
        spatial.Children.Add(Slide("spatial", "position", "声音方向", "左后方", "右后方", -180, 180, processing.Spatial.AzimuthDegrees, value => processing.Spatial.AzimuthDegrees = (float)value, out _,
            value => Math.Abs(value) < 10 ? "正前方" : Math.Abs(value) > 150 ? "后方" : value < 0 ? "左侧" : "右侧"));
        spatial.Children.Add(Slide("spatial", "distance", "距离感", "近", "远", 0, 100, 100 * Math.Log(Math.Clamp(processing.Spatial.Distance, .25, 20) / .25) / Math.Log(80),
            value => processing.Spatial.Distance = (float)(.25 * Math.Pow(80, value / 100)), out _, value => value < 33 ? "靠近" : value > 66 ? "远处" : "适中"));
        rack.Children.Add(Module("spatial", "空间定位", "为支持的扬声器布局调整方向与远近。", () => processing.Spatial.Enabled, value => processing.Spatial.Enabled = value, spatial));
        if (limiter is not null)
            rack.Children.Add(Module("limiter", "平滑限幅", "压低突然过大的峰值，减少音量突变。", () => limiter.Enabled, value => limiter.Enabled = value,
                Amount("limiter", Inverse(limiter.CeilingDb, -.3, -6), amount => limiter.CeilingDb = (float)(-.3 - 5.7 * amount))));
        if (readProtection is not null && writeProtection is not null)
            rack.Children.Add(Module("protection", "输出峰值保护", "限制超出满幅的瞬时峰值；按需手动开启。", readProtection, writeProtection,
                Text("此效果只有开关，不改变推子音量。", 11, Muted, new Thickness(0, 5, 0, 4))));
        Content = body;
    }

    private UIElement Module(string id, string title, string description, Func<bool> readEnabled, Action<bool> writeEnabled, UIElement controls)
    {
        var body = new StackPanel(); var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(Text(title, 14, Ink, new Thickness(0, 0, 10, 0)));
        bool initial = readEnabled();
        var power = new ToggleButton { Content = initial ? "开启" : "关闭", IsChecked = initial, MinWidth = 62, Height = 29, FontSize = 12, Padding = new Thickness(9, 2, 9, 2), Cursor = Cursors.Arrow, ToolTip = "只有点击此开关才启用或关闭音效；调整滑块不会自动开启。" };
        AutomationProperties.SetName(power, $"effect-{id}-power"); Grid.SetColumn(power, 1); top.Children.Add(power);
        var module = new Border { Background = Surface, BorderBrush = initial ? Accent : Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 12, 14, 13), Child = body };
        AutomationProperties.SetName(module, $"effect-{id}-module");
        void SetPower(bool enabled) { writeEnabled(enabled); power.Content = enabled ? "开启" : "关闭"; module.BorderBrush = enabled ? Accent : Line; Changed(); }
        power.Checked += (_, _) => SetPower(true); power.Unchecked += (_, _) => SetPower(false);
        body.Children.Add(top); body.Children.Add(Text(description, 12, Muted, new Thickness(0, 7, 0, 12))); body.Children.Add(controls);
        return module;
    }

    private UIElement Amount(string id, double initial, Action<double> setter) => Slide(id, "amount", "效果强度", "轻微", "明显", 0, 100, 100 * Math.Clamp(initial, 0, 1),
        value => setter(value / 100), out _, value => $"{value:0}%");

    private UIElement Slide(string id, string name, string title, string left, string right, double minimum, double maximum, double initial,
        Action<double> setter, out Slider slider, Func<double, string> format, Func<bool>? notify = null, double? step = null)
    {
        var body = new StackPanel { Margin = new Thickness(0, 0, 0, 5) };
        var heading = new DockPanel(); var value = Text(format(Math.Clamp(initial, minimum, maximum)), 12, Ink);
        value.HorizontalAlignment = HorizontalAlignment.Right; DockPanel.SetDock(value, Dock.Right); heading.Children.Add(value); heading.Children.Add(Text(title, 12, Ink)); body.Children.Add(heading);
        slider = new Slider { Minimum = minimum, Maximum = maximum, TickFrequency = step ?? 1, IsSnapToTickEnabled = step.HasValue, Value = Math.Clamp(initial, minimum, maximum), SmallChange = step ?? (maximum - minimum) / 100, LargeChange = step ?? (maximum - minimum) / 10,
            MinHeight = 28, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), Cursor = Cursors.Arrow, ForceCursor = true, IsMoveToPointEnabled = true, Style = SliderStyle };
        AutomationProperties.SetName(slider, $"effect-{id}-{name}");
        slider.ValueChanged += (_, args) => { value.Text = format(args.NewValue); if (notify?.Invoke() == false) return; setter(args.NewValue); Changed(); };
        body.Children.Add(slider); var ends = new DockPanel();
        var end = Text(right, 11, Muted); end.HorizontalAlignment = HorizontalAlignment.Right; DockPanel.SetDock(end, Dock.Right); ends.Children.Add(end); ends.Children.Add(Text(left, 11, Muted)); body.Children.Add(ends); return body;
    }

    private void Changed() => _changed();
    private static double Inverse(double value, double minimum, double maximum) => Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
    private static TextBlock Text(string text, double size, Brush color, Thickness? margin = null) => new() { Text = text, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
    private static SolidColorBrush Brush(string hex) { var value = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); value.Freeze(); return value; }
    private sealed record TonePreset(string Name, float[]? Gains) { public override string ToString() => Name; }
    private static Style CreateSliderStyle() => (Style)XamlReader.Parse("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="{x:Type Slider}">
          <Setter Property="Template"><Setter.Value>
            <ControlTemplate TargetType="{x:Type Slider}">
              <Border x:Name="FocusRing" BorderThickness="1" BorderBrush="Transparent" CornerRadius="3" Padding="2,0" Background="Transparent">
                <Track x:Name="PART_Track" Minimum="{TemplateBinding Minimum}" Maximum="{TemplateBinding Maximum}" Value="{TemplateBinding Value}" IsDirectionReversed="{TemplateBinding IsDirectionReversed}" Orientation="Horizontal" VerticalAlignment="Center">
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command="{x:Static Slider.DecreaseLarge}" Focusable="False" IsTabStop="False" Cursor="Arrow">
                      <RepeatButton.Template><ControlTemplate TargetType="{x:Type RepeatButton}"><Border Height="4" Background="#64E2C4" CornerRadius="2" VerticalAlignment="Center" /></ControlTemplate></RepeatButton.Template>
                    </RepeatButton>
                  </Track.DecreaseRepeatButton>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command="{x:Static Slider.IncreaseLarge}" Focusable="False" IsTabStop="False" Cursor="Arrow">
                      <RepeatButton.Template><ControlTemplate TargetType="{x:Type RepeatButton}"><Border Height="4" Background="#3E4651" CornerRadius="2" VerticalAlignment="Center" /></ControlTemplate></RepeatButton.Template>
                    </RepeatButton>
                  </Track.IncreaseRepeatButton>
                  <Track.Thumb>
                    <Thumb Width="14" Height="18" Cursor="Arrow">
                      <Thumb.Template><ControlTemplate TargetType="{x:Type Thumb}"><Border x:Name="Handle" Background="#EDF2F8" BorderBrush="#10141B" BorderThickness="1" CornerRadius="4" /><ControlTemplate.Triggers><Trigger Property="IsDragging" Value="True"><Setter TargetName="Handle" Property="Background" Value="#64E2C4" /></Trigger><Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Handle" Property="Background" Value="#64E2C4" /></Trigger></ControlTemplate.Triggers></ControlTemplate></Thumb.Template>
                    </Thumb>
                  </Track.Thumb>
                </Track>
              </Border>
              <ControlTemplate.Triggers><Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="FocusRing" Property="BorderBrush" Value="#64E2C4" /></Trigger></ControlTemplate.Triggers>
            </ControlTemplate>
          </Setter.Value></Setter>
        </Style>
        """);

    /// <summary>Keep the sliders readable as the console grows.</summary>
    private sealed class EffectRackPanel : Panel
    {
        private const double Gap = 12;
        private static int LaneCount(double width) => width >= 1100 ? 4 : width >= 824 ? 3 : width >= 516 ? 2 : 1;
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : 800;
            int columns = LaneCount(width); double lane = Math.Max(0, (width - (columns - 1) * Gap) / columns); double height = 0;
            for (int i = 0; i < InternalChildren.Count; i += columns)
            {
                double row = 0;
                for (int j = 0; j < columns && i + j < InternalChildren.Count; j++) { var child = InternalChildren[i + j]; child.Measure(new Size(lane, double.PositiveInfinity)); row = Math.Max(row, child.DesiredSize.Height); }
                if (i > 0) height += Gap; height += row;
            }
            return new Size(width, height);
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            int columns = LaneCount(finalSize.Width); double lane = Math.Max(0, (finalSize.Width - (columns - 1) * Gap) / columns), top = 0;
            for (int i = 0; i < InternalChildren.Count; i += columns)
            {
                double row = 0; for (int j = 0; j < columns && i + j < InternalChildren.Count; j++) row = Math.Max(row, InternalChildren[i + j].DesiredSize.Height);
                for (int j = 0; j < columns && i + j < InternalChildren.Count; j++) InternalChildren[i + j].Arrange(new Rect(j * (lane + Gap), top, lane, row));
                top += row + Gap;
            }
            return finalSize;
        }
    }
}
