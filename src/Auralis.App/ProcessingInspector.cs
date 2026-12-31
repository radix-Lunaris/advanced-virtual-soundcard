using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Auralis.App.Controls;
using Auralis.Core;

namespace Auralis.App;

/// <summary>Edits the selected channel's real signal-processing configuration.</summary>
internal sealed class ProcessingInspector : ScrollViewer
{
    private readonly ChannelProcessing _processing;
    private readonly Action _changed;
    private readonly StackPanel _bandEditor = new();
    private readonly List<ToggleButton> _bandButtons = [];
    private readonly EqResponseView _response;
    private bool _changingBand;
    private static readonly Brush TextBrush = ColorBrush("#EDF2F8");
    private static readonly Brush MutedBrush = ColorBrush("#A5B1C2");
    private static readonly Brush AccentBrush = ColorBrush("#64E2C4");

    public ProcessingInspector(ChannelProcessing processing, Action changed, int sampleRate = 48000, PeakLimiterSettings? limiter = null)
    {
        if (sampleRate is < 32000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _processing = processing; _changed = changed;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Resources[SystemColors.ControlBrushKey] = ColorBrush("#12151A");
        AutomationProperties.SetName(this, "选中通道的声音处理");
        _response = new EqResponseView(processing.Equalizer, SelectBand, sampleRate);
        var body = new StackPanel();
        var equalizer = new StackPanel();
        equalizer.Children.Add(_response);
        var bands = new UniformGrid { Columns = 6, Margin = new Thickness(0, 7, 0, 7) };
        for (var index = 0; index < processing.Equalizer.Bands.Count; index++)
        {
            var bandIndex = index;
            var button = new ToggleButton { Content = $"{index + 1}", Height = 30, MinWidth = 0, FontSize = 12, Padding = new Thickness(0), Margin = new Thickness(1), ToolTip = $"选择第 {index + 1} 频段" };
            AutomationProperties.SetName(button, $"均衡频段 {index + 1}");
            button.Click += (_, _) => SelectBand(bandIndex);
            _bandButtons.Add(button); bands.Children.Add(button);
        }
        equalizer.Children.Add(bands); equalizer.Children.Add(_bandEditor);
        body.Children.Add(Section("参数均衡", "6 段", equalizer, () => processing.Equalizer.Enabled, value => processing.Equalizer.Enabled = value, true));
        body.Children.Add(BuildCompressor());
        body.Children.Add(BuildMultiband());
        body.Children.Add(BuildGate());
        body.Children.Add(BuildDeEsser());
        body.Children.Add(BuildNoiseReduction());
        body.Children.Add(BuildStereo());
        body.Children.Add(BuildSpatial());
        body.Children.Add(BuildChannelTrims());
        if (limiter is not null) body.Children.Add(BuildPeakLimiter(limiter));
        body.Children.Add(BuildChorus());
        body.Children.Add(BuildPitch());
        var note = Label("双击旋钮恢复默认值。也可点击数值输入精确参数。", 10, MutedBrush);
        note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(10, 12, 10, 16); body.Children.Add(note);
        Content = body; SelectBand(0);
    }

    private UIElement BuildCompressor()
    {
        var c = _processing.Compressor; var body = new StackPanel();
        body.Children.Add(Knobs(
            Knob("阈值", "dB", -60, 0, c.ThresholdDb, -18, value => c.ThresholdDb = (float)value),
            Knob("比率", ":1", 1, 20, c.Ratio, 3, value => c.Ratio = (float)value),
            Knob("补偿", "dB", -24, 24, c.MakeupDb, 0, value => c.MakeupDb = (float)value)));
        body.Children.Add(NumericRow("启动", "ms", .1, 200, () => c.AttackMs, value => c.AttackMs = value));
        body.Children.Add(NumericRow("释放", "ms", 5, 3000, () => c.ReleaseMs, value => c.ReleaseMs = value));
        body.Children.Add(NumericRow("软拐点", "dB", 0, 24, () => c.KneeDb, value => c.KneeDb = value));
        return Section("压缩器", "动态", body, () => c.Enabled, value => c.Enabled = value, true);
    }

    private UIElement BuildGate()
    {
        var g = _processing.Gate; var body = new StackPanel();
        body.Children.Add(Knobs(
            Knob("阈值", "dB", -90, 0, g.ThresholdDb, -45, value => g.ThresholdDb = (float)value),
            Knob("范围", "dB", -100, 0, g.RangeDb, -80, value => g.RangeDb = (float)value),
            Knob("扩展比", ":1", 1, 20, g.Ratio, 4, value => g.Ratio = (float)value)));
        body.Children.Add(NumericRow("启动", "ms", .1, 200, () => g.AttackMs, value => g.AttackMs = value));
        body.Children.Add(NumericRow("保持", "ms", 0, 1000, () => g.HoldMs, value => g.HoldMs = value));
        body.Children.Add(NumericRow("释放", "ms", 5, 3000, () => g.ReleaseMs, value => g.ReleaseMs = value));
        return Section("噪声门 / 扩展", "动态", body, () => g.Enabled, value => g.Enabled = value, false);
    }

    private UIElement BuildMultiband()
    {
        var multiband = _processing.Multiband; var body = new StackPanel();
        var description = Label("四个分频点将信号分为五段；相邻分频点须相隔超过 20%。", 10, MutedBrush);
        description.TextWrapping = TextWrapping.Wrap; description.Margin = new Thickness(0, 0, 0, 7); body.Children.Add(description);
        var bandChoice = new ComboBox { MinHeight = 27, FontSize = 11, Margin = new Thickness(0, 7, 0, 7) };
        AutomationProperties.SetName(bandChoice, "五段动态频段");
        var bandEditor = new StackPanel();
        string BandName(int index)
        {
            var low = index == 0 ? "低频" : $"{multiband.CrossoverHz[index - 1]:0.#} Hz";
            var high = index == 4 ? "高频" : $"{multiband.CrossoverHz[index]:0.#} Hz";
            return $"频段 {index + 1}    {low} – {high}";
        }
        void RebuildBandNames()
        {
            var selection = Math.Max(0, bandChoice.SelectedIndex);
            bandChoice.ItemsSource = Enumerable.Range(0, 5).Select(BandName).ToArray();
            bandChoice.SelectedIndex = selection;
        }
        for (var i = 0; i < multiband.CrossoverHz.Count; i++)
        {
            var crossover = i;
            body.Children.Add(NumericRow($"分频点 {i + 1}", "Hz", 40, 14000, () => multiband.CrossoverHz[crossover],
                value => { multiband.CrossoverHz[crossover] = value; RebuildBandNames(); },
                value => (crossover == 0 || value > multiband.CrossoverHz[crossover - 1] * 1.2f) && (crossover == 3 || multiband.CrossoverHz[crossover + 1] > value * 1.2f)));
        }
        void ShowBand()
        {
            if (bandChoice.SelectedIndex < 0) return;
            bandEditor.Children.Clear(); var band = multiband.Bands[bandChoice.SelectedIndex];
            var enabled = new CheckBox { Content = "启用此频段压缩", IsChecked = band.Enabled, FontSize = 11, Margin = new Thickness(0, 3, 0, 7) };
            AutomationProperties.SetName(enabled, "五段动态选中频段启用");
            enabled.Checked += (_, _) => { band.Enabled = true; Changed(); }; enabled.Unchecked += (_, _) => { band.Enabled = false; Changed(); }; bandEditor.Children.Add(enabled);
            bandEditor.Children.Add(Knobs(
                Knob("分段阈值", "dB", -60, 0, band.ThresholdDb, -18, value => band.ThresholdDb = (float)value),
                Knob("分段比率", ":1", 1, 20, band.Ratio, 3, value => band.Ratio = (float)value),
                Knob("分段补偿", "dB", -24, 24, band.MakeupDb, 0, value => band.MakeupDb = (float)value)));
            bandEditor.Children.Add(NumericRow("分段启动", "ms", .1, 200, () => band.AttackMs, value => band.AttackMs = value));
            bandEditor.Children.Add(NumericRow("分段释放", "ms", 5, 3000, () => band.ReleaseMs, value => band.ReleaseMs = value));
            bandEditor.Children.Add(NumericRow("分段软拐点", "dB", 0, 24, () => band.KneeDb, value => band.KneeDb = value));
        }
        bandChoice.SelectionChanged += (_, _) => ShowBand();
        RebuildBandNames(); body.Children.Add(bandChoice); body.Children.Add(bandEditor);
        return Section("五段动态", "多段压缩", body, () => multiband.Enabled, value => multiband.Enabled = value, false);
    }

    private UIElement BuildSpatial()
    {
        var spatial = _processing.Spatial; var body = new StackPanel();
        var description = Label("将点声源定位到当前扬声器布局；仰角与距离改变音色及衰减。", 10, MutedBrush);
        description.TextWrapping = TextWrapping.Wrap; description.Margin = new Thickness(0, 0, 0, 7); body.Children.Add(description);
        body.Children.Add(Knobs(
            Knob("方位角", "°", -180, 180, spatial.AzimuthDegrees, 0, value => spatial.AzimuthDegrees = (float)value),
            Knob("仰角", "°", -90, 90, spatial.ElevationDegrees, 0, value => spatial.ElevationDegrees = (float)value),
            Knob("距离", "m", .25, 20, spatial.Distance, 1, value => spatial.Distance = (float)value, "0.00")));
        body.Children.Add(NumericRow("低频效果发送", "dB", -60, 0, () => spatial.LfeSendDb, value => spatial.LfeSendDb = value));
        return Section("扬声器空间定位", "声像", body, () => spatial.Enabled, value => spatial.Enabled = value, false);
    }

    private UIElement BuildChannelTrims()
    {
        var body = new StackPanel();
        var description = Label("按标准声道顺序校准增益、延时与极性。仅当前布局包含的声道参与处理。", 10, MutedBrush);
        description.TextWrapping = TextWrapping.Wrap; description.Margin = new Thickness(0, 0, 0, 7); body.Children.Add(description);
        var choice = new ComboBox { ItemsSource = new[] { "1  左前 / L", "2  右前 / R", "3  中置 / C", "4  低频效果 / LFE", "5  左后 / BL", "6  右后 / BR", "7  左侧 / SL", "8  右侧 / SR" }, MinHeight = 27, FontSize = 11, Margin = new Thickness(0, 0, 0, 7) };
        AutomationProperties.SetName(choice, "逐声道校准声道"); body.Children.Add(choice);
        var editor = new StackPanel(); body.Children.Add(editor);
        void ShowTrim()
        {
            if (choice.SelectedIndex < 0) return;
            editor.Children.Clear(); var trim = _processing.ChannelTrims[choice.SelectedIndex];
            editor.Children.Add(NumericRow("声道增益", "dB", -60, 12, () => trim.GainDb, value => trim.GainDb = value));
            editor.Children.Add(NumericRow("声道延时", "ms", 0, 2000, () => trim.DelayMs, value => trim.DelayMs = value));
            var invert = new CheckBox { Content = "反转此声道极性", IsChecked = trim.Invert, FontSize = 11, Margin = new Thickness(0, 7, 0, 3) };
            AutomationProperties.SetName(invert, "逐声道校准反相");
            invert.Checked += (_, _) => { trim.Invert = true; Changed(); }; invert.Unchecked += (_, _) => { trim.Invert = false; Changed(); }; editor.Children.Add(invert);
        }
        choice.SelectionChanged += (_, _) => ShowTrim(); choice.SelectedIndex = 0;
        return Section("逐声道校准", "8 声道", body, null, null, false);
    }

    private UIElement BuildPeakLimiter(PeakLimiterSettings limiter)
    {
        var body = new StackPanel();
        var description = Label("预先检测采样峰值并平滑控制输出增益。开启后增加相应的前视处理延时。", 10, MutedBrush);
        description.TextWrapping = TextWrapping.Wrap; description.Margin = new Thickness(0, 0, 0, 7); body.Children.Add(description);
        body.Children.Add(Knobs(
            Knob("限幅上限", "dB", -24, 0, limiter.CeilingDb, -.3, value => limiter.CeilingDb = (float)value),
            Knob("前视", "ms", .1, 10, limiter.LookaheadMs, 3, value => limiter.LookaheadMs = (float)value),
            Knob("限幅释放", "ms", 5, 1000, limiter.ReleaseMs, 80, value => limiter.ReleaseMs = (float)value)));
        return Section("前视限幅", "采样峰值", body, () => limiter.Enabled, value => limiter.Enabled = value, false);
    }

    private UIElement BuildDeEsser()
    {
        var d = _processing.DeEsser; var body = new StackPanel();
        body.Children.Add(NumericRow("检测频率", "Hz", 2000, 16000, () => d.FrequencyHz, value => d.FrequencyHz = value));
        body.Children.Add(NumericRow("阈值", "dB", -60, 0, () => d.ThresholdDb, value => d.ThresholdDb = value));
        body.Children.Add(NumericRow("比率", ":1", 1, 20, () => d.Ratio, value => d.Ratio = value));
        body.Children.Add(NumericRow("最大衰减", "dB", 0, 24, () => d.MaxReductionDb, value => d.MaxReductionDb = value));
        return Section("齿音抑制", "人声", body, () => d.Enabled, value => d.Enabled = value, false);
    }

    private UIElement BuildNoiseReduction()
    {
        var n = _processing.NoiseReduction; var body = new StackPanel();
        body.Children.Add(NumericRow("阈值", "dB", -90, -10, () => n.ThresholdDb, value => n.ThresholdDb = value));
        body.Children.Add(NumericRow("衰减", "dB", 0, 36, () => n.ReductionDb, value => n.ReductionDb = value));
        return Section("底噪抑制", "人声", body, () => n.Enabled, value => n.Enabled = value, false);
    }

    private UIElement BuildStereo()
    {
        var body = new StackPanel();
        var switches = new UniformGrid { Columns = 3, Margin = new Thickness(0, 3, 0, 8) };
        switches.Children.Add(Switch("单声道", _processing.Mono, value => _processing.Mono = value));
        switches.Children.Add(Switch("反相 L", _processing.InvertLeft, value => _processing.InvertLeft = value));
        switches.Children.Add(Switch("反相 R", _processing.InvertRight, value => _processing.InvertRight = value));
        body.Children.Add(switches);
        body.Children.Add(Knobs(Knob("立体声宽度", "%", 0, 200, _processing.StereoWidth * 100, 100, value => _processing.StereoWidth = (float)value / 100)));
        body.Children.Add(NumericRow("通道延时", "ms", 0, 2000, () => _processing.DelayMs, value => _processing.DelayMs = value));
        return Section("立体声 / 相位", "校准", body, null, null, false);
    }

    private UIElement BuildChorus()
    {
        var c = _processing.Chorus; var body = new StackPanel();
        body.Children.Add(Knobs(
            Knob("速率", "Hz", .05, 8, c.RateHz, .8, value => c.RateHz = (float)value),
            Knob("深度", "ms", 0, 20, c.DepthMs, 6, value => c.DepthMs = (float)value),
            Knob("混合", "%", 0, 100, c.Mix * 100, 20, value => c.Mix = (float)value / 100)));
        return Section("合唱", "调制", body, () => c.Enabled, value => c.Enabled = value, false);
    }

    private UIElement BuildPitch()
    {
        var p = _processing.Pitch; var body = new StackPanel();
        body.Children.Add(Knobs(
            Knob("移调", "半音", -12, 12, p.Semitones, 0, value => p.Semitones = (float)value),
            Knob("混合", "%", 0, 100, p.Mix * 100, 100, value => p.Mix = (float)value / 100)));
        return Section("音高", "变声", body, () => p.Enabled, value => p.Enabled = value, false);
    }

    private void SelectBand(int index)
    {
        if (_changingBand) return;
        _changingBand = true;
        try
        {
            for (var i = 0; i < _bandButtons.Count; i++) _bandButtons[i].IsChecked = i == index;
            _response.SelectedBand = index; _response.InvalidateVisual();
            _bandEditor.Children.Clear();
            var band = _processing.Equalizer.Bands[index];
            var typeRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            typeRow.ColumnDefinitions.Add(new ColumnDefinition()); typeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var type = new ComboBox { ItemsSource = Enum.GetValues<EqFilterType>().Select(value => new FilterChoice(value)).ToList(), MinHeight = 27, FontSize = 11 };
            type.SelectedItem = type.Items.Cast<FilterChoice>().First(value => value.Type == band.Type);
            AutomationProperties.SetName(type, $"频段 {index + 1} 滤波类型");
            type.SelectionChanged += (_, _) => { if (!_changingBand && type.SelectedItem is FilterChoice choice) { band.Type = choice.Type; Changed(); } };
            typeRow.Children.Add(type);
            var enabled = new CheckBox { Content = "启用", IsChecked = band.Enabled, VerticalAlignment = VerticalAlignment.Center, FontSize = 10, Margin = new Thickness(9, 0, 0, 0) };
            enabled.Checked += (_, _) => { band.Enabled = true; Changed(); }; enabled.Unchecked += (_, _) => { band.Enabled = false; Changed(); };
            Grid.SetColumn(enabled, 1); typeRow.Children.Add(enabled); _bandEditor.Children.Add(typeRow);
            _bandEditor.Children.Add(Knobs(
                Knob("频率", "Hz", 20, 22000, band.FrequencyHz, DefaultBandFrequency(index), value => band.FrequencyHz = (float)value, "0"),
                Knob("增益", "dB", -24, 24, band.GainDb, 0, value => band.GainDb = (float)value),
                Knob("Q", "", .1, 20, band.Q, .707, value => band.Q = (float)value, "0.00")));
        }
        finally { _changingBand = false; }
    }

    private UIElement Section(string title, string category, UIElement content, Func<bool>? enabled, Action<bool>? setEnabled, bool expanded)
    {
        var wrapper = new StackPanel();
        var body = new Border { Padding = new Thickness(10, 6, 10, 10), Child = content, Visibility = expanded ? Visibility.Visible : Visibility.Collapsed };
        var header = new Grid { Background = ColorBrush("#252E3A"), Height = 42 };
        header.ColumnDefinitions.Add(new ColumnDefinition()); header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var disclosure = new Button { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(9, 0, 6, 0), HorizontalContentAlignment = HorizontalAlignment.Left };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var arrow = Label(expanded ? "▾" : "▸", 11, MutedBrush); arrow.Margin = new Thickness(0, 0, 6, 0); heading.Children.Add(arrow); heading.Children.Add(Label(title, 12, TextBrush));
        var detail = Label(category, 9, MutedBrush); detail.Margin = new Thickness(7, 1, 0, 0); heading.Children.Add(detail); disclosure.Content = heading;
        disclosure.Click += (_, _) => { var show = body.Visibility != Visibility.Visible; body.Visibility = show ? Visibility.Visible : Visibility.Collapsed; arrow.Text = show ? "▾" : "▸"; };
        AutomationProperties.SetName(disclosure, $"展开或折叠{title}"); header.Children.Add(disclosure);
        if (enabled is not null && setEnabled is not null)
        {
            var power = new ToggleButton { Content = enabled() ? "开" : "旁路", IsChecked = enabled(), Width = 56, Height = 30, MinHeight = 0, FontSize = 12, Padding = new Thickness(2), Margin = new Thickness(0, 0, 9, 0), ToolTip = $"启用或旁路{title}" };
            power.Checked += (_, _) => { setEnabled(true); power.Content = "开"; Changed(); };
            power.Unchecked += (_, _) => { setEnabled(false); power.Content = "旁路"; Changed(); };
            AutomationProperties.SetName(power, $"{title}启用"); Grid.SetColumn(power, 1); header.Children.Add(power);
        }
        wrapper.Children.Add(header); wrapper.Children.Add(body);
        return new Border { BorderBrush = ColorBrush("#303A48"), BorderThickness = new Thickness(0, 0, 0, 1), Child = wrapper };
    }

    private UIElement Knob(string label, string unit, double minimum, double maximum, double initial, double defaultValue, Action<double> setter, string format = "0.0")
    {
        var column = new StackPanel { Margin = new Thickness(1, 0, 1, 0) };
        var knob = new RotaryKnob { Minimum = minimum, Maximum = maximum, Value = initial, DefaultValue = defaultValue, Label = label, Unit = unit, DisplayFormat = format, Height = 78, Width = 73 };
        var precise = new TextBox { Text = initial.ToString(format, CultureInfo.InvariantCulture), FontFamily = new FontFamily("Consolas"), FontSize = 10, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(3, 2, 3, 2), MaxLength = 12, Margin = new Thickness(4, 1, 4, 4) };
        AutomationProperties.SetName(precise, $"{label}，单位{unit}");
        knob.ValueChanged += (_, args) => { setter(args.NewValue); precise.Text = args.NewValue.ToString(format, CultureInfo.InvariantCulture); Changed(); };
        void Apply()
        {
            if (double.TryParse(precise.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= minimum && value <= maximum)
            {
                if (Math.Abs(knob.Value - value) > 1e-8) knob.Value = value;
            }
            precise.Text = knob.Value.ToString(format, CultureInfo.InvariantCulture);
        }
        precise.LostKeyboardFocus += (_, _) => Apply(); precise.KeyDown += (_, args) => { if (args.Key == Key.Enter) { Apply(); args.Handled = true; } };
        column.Children.Add(knob); column.Children.Add(precise); return column;
    }

    private static UIElement Knobs(params UIElement[] knobs)
    {
        var grid = new UniformGrid { Columns = 3, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var knob in knobs) grid.Children.Add(knob);
        return grid;
    }

    private UIElement NumericRow(string label, string unit, double minimum, double maximum, Func<float> getter, Action<float> setter, Func<float, bool>? accepts = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3), Height = 26 };
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(31) });
        var name = Label(label, 11, MutedBrush); name.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(name);
        var field = new TextBox { Text = getter().ToString("0.##", CultureInfo.InvariantCulture), FontFamily = new FontFamily("Consolas"), FontSize = 11, Padding = new Thickness(5, 3, 5, 3), HorizontalContentAlignment = HorizontalAlignment.Right, MaxLength = 12, ToolTip = $"{minimum} 到 {maximum} {unit}" };
        AutomationProperties.SetName(field, $"{label}，单位{unit}");
        void Apply()
        {
            if (float.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) && value >= minimum && value <= maximum && (accepts is null || accepts(value)))
            { if (getter() != value) { setter(value); Changed(); } }
            field.Text = getter().ToString("0.##", CultureInfo.InvariantCulture);
        }
        field.LostKeyboardFocus += (_, _) => Apply(); field.KeyDown += (_, args) => { if (args.Key == Key.Enter) { Apply(); args.Handled = true; } };
        Grid.SetColumn(field, 1); grid.Children.Add(field);
        var units = Label(unit, 9, MutedBrush); units.VerticalAlignment = VerticalAlignment.Center; units.Margin = new Thickness(6, 0, 0, 0); Grid.SetColumn(units, 2); grid.Children.Add(units); return grid;
    }

    private ToggleButton Switch(string label, bool initial, Action<bool> setter)
    {
        var toggle = new ToggleButton { Content = label, IsChecked = initial, Height = 26, FontSize = 10, Padding = new Thickness(2), Margin = new Thickness(1) };
        toggle.Checked += (_, _) => { setter(true); Changed(); }; toggle.Unchecked += (_, _) => { setter(false); Changed(); }; return toggle;
    }

    private void Changed() { _response.InvalidateVisual(); _changed(); }
    private static double DefaultBandFrequency(int index) => new[] { 80d, 250, 1000, 3500, 8000, 16000 }[index];
    private static TextBlock Label(string text, double size, Brush color) => new() { Text = text, FontSize = size, Foreground = color };
    private static SolidColorBrush ColorBrush(string color) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); brush.Freeze(); return brush; }
    private sealed record FilterChoice(EqFilterType Type)
    {
        public override string ToString() => Type switch { EqFilterType.Peak => "峰值", EqFilterType.LowShelf => "低架", EqFilterType.HighShelf => "高架", EqFilterType.HighPass => "高通", EqFilterType.LowPass => "低通", _ => "陷波" };
    }

    private sealed class EqResponseView : FrameworkElement
    {
        private readonly EqualizerSettings _settings;
        private readonly Action<int> _select;
        private readonly int _sampleRate;
        private readonly double _maximumFrequency;
        public int SelectedBand { get; set; }
        public EqResponseView(EqualizerSettings settings, Action<int> select, int sampleRate)
        { _settings = settings; _select = select; _sampleRate = sampleRate; _maximumFrequency = Math.Min(22000, sampleRate * .49); Height = 124; MinWidth = 180; ToolTip = $"当前均衡器在 {sampleRate} Hz 采样率下的理论频率响应。频率上限按引擎限制在采样率的 49%。点击频段节点可选择编辑。"; AutomationProperties.SetName(this, "参数均衡器频率响应图"); }
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var area = new Rect(1, 1, Math.Max(1, ActualWidth - 2), 103);
            dc.DrawRectangle(ColorBrush("#12151A"), new Pen(ColorBrush("#303A48"), 1), new Rect(0, 0, ActualWidth, ActualHeight));
            var fine = new Pen(ColorBrush("#252B32"), 1);
            foreach (var frequency in new[] { 100d, 1000, 10000 }.Where(value => value <= _maximumFrequency)) dc.DrawLine(fine, new Point(X(frequency, area), area.Top), new Point(X(frequency, area), area.Bottom));
            foreach (var gain in new[] { -12d, 0, 12 }) dc.DrawLine(new Pen(ColorBrush(gain == 0 ? "#46515C" : "#252B32"), 1), new Point(area.Left, Y(gain, area)), new Point(area.Right, Y(gain, area)));
            var curve = new StreamGeometry();
            using (var geometry = curve.Open())
            {
                for (var step = 0; step <= 240; step++)
                {
                    var frequency = 20 * Math.Pow(_maximumFrequency / 20, step / 240d);
                    var response = _settings.Enabled ? _settings.Bands.Where(band => band.Enabled).Sum(band => ResponseDb(band, frequency, _sampleRate)) : 0;
                    var point = new Point(X(frequency, area), Y(response, area));
                    if (step == 0) geometry.BeginFigure(point, false, false); else geometry.LineTo(point, true, false);
                }
            }
            curve.Freeze(); dc.DrawGeometry(null, new Pen(_settings.Enabled ? AccentBrush : MutedBrush, 1.5), curve);
            for (var index = 0; index < _settings.Bands.Count; index++)
            {
                var band = _settings.Bands[index];
                var point = new Point(X(band.FrequencyHz, area), Y(band.GainDb, area));
                var radius = index == SelectedBand ? 4 : 3;
                dc.DrawEllipse(index == SelectedBand ? AccentBrush : ColorBrush("#252D34"), new Pen(band.Enabled ? AccentBrush : MutedBrush, 1), point, radius, radius);
            }
            DrawText(dc, "20 Hz", new Point(4, 108)); DrawText(dc, "1 kHz", new Point(X(1000, area) - 12, 108)); DrawText(dc, $"{_maximumFrequency / 1000:0.#} kHz", new Point(Math.Max(1, ActualWidth - 45), 108));
            DrawText(dc, "+24", new Point(4, 4)); DrawText(dc, "−24", new Point(4, 88));
        }
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            var area = new Rect(1, 1, Math.Max(1, ActualWidth - 2), 103); var mouse = e.GetPosition(this);
            var nearest = _settings.Bands.Select((band, index) => new { index, distance = (new Point(X(band.FrequencyHz, area), Y(band.GainDb, area)) - mouse).Length }).MinBy(value => value.distance);
            if (nearest is not null && nearest.distance < 22) { _select(nearest.index); e.Handled = true; }
        }
        private void DrawText(DrawingContext dc, string text, Point point) => dc.DrawText(new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Consolas"), 8, MutedBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip), point);
        private double X(double frequency, Rect area) => area.Left + Math.Log(Math.Clamp(frequency, 20, _maximumFrequency) / 20) / Math.Log(_maximumFrequency / 20) * area.Width;
        private static double Y(double gain, Rect area) => area.Top + (24 - Math.Clamp(gain, -24, 24)) / 48 * area.Height;

        // Match the engine's Audio EQ Cookbook biquads and its 49%-of-sample-rate filter limit.
        private static double ResponseDb(EqBand band, double frequency, int sampleRate = 48000)
        {
            var w0 = 2 * Math.PI * Math.Clamp(band.FrequencyHz, 1, sampleRate * .49) / sampleRate; var cosine = Math.Cos(w0); var alpha = Math.Sin(w0) / (2 * Math.Max(.05, band.Q)); var a = Math.Pow(10, band.GainDb / 40); var root = 2 * Math.Sqrt(a) * alpha;
            double b0, b1, b2, a0, a1, a2;
            switch (band.Type)
            {
                case EqFilterType.LowShelf:
                    b0 = a * ((a + 1) - (a - 1) * cosine + root); b1 = 2 * a * ((a - 1) - (a + 1) * cosine); b2 = a * ((a + 1) - (a - 1) * cosine - root);
                    a0 = (a + 1) + (a - 1) * cosine + root; a1 = -2 * ((a - 1) + (a + 1) * cosine); a2 = (a + 1) + (a - 1) * cosine - root; break;
                case EqFilterType.HighShelf:
                    b0 = a * ((a + 1) + (a - 1) * cosine + root); b1 = -2 * a * ((a - 1) + (a + 1) * cosine); b2 = a * ((a + 1) + (a - 1) * cosine - root);
                    a0 = (a + 1) - (a - 1) * cosine + root; a1 = 2 * ((a - 1) - (a + 1) * cosine); a2 = (a + 1) - (a - 1) * cosine - root; break;
                case EqFilterType.HighPass: b0 = (1 + cosine) / 2; b1 = -(1 + cosine); b2 = b0; a0 = 1 + alpha; a1 = -2 * cosine; a2 = 1 - alpha; break;
                case EqFilterType.LowPass: b0 = (1 - cosine) / 2; b1 = 1 - cosine; b2 = b0; a0 = 1 + alpha; a1 = -2 * cosine; a2 = 1 - alpha; break;
                case EqFilterType.Notch: b0 = 1; b1 = -2 * cosine; b2 = 1; a0 = 1 + alpha; a1 = -2 * cosine; a2 = 1 - alpha; break;
                default: b0 = 1 + alpha * a; b1 = -2 * cosine; b2 = 1 - alpha * a; a0 = 1 + alpha / a; a1 = -2 * cosine; a2 = 1 - alpha / a; break;
            }
            var w = 2 * Math.PI * frequency / sampleRate; var c1 = Math.Cos(w); var s1 = Math.Sin(w); var c2 = Math.Cos(2 * w); var s2 = Math.Sin(2 * w);
            var numerator = Math.Pow(b0 + b1 * c1 + b2 * c2, 2) + Math.Pow(b1 * s1 + b2 * s2, 2);
            var denominator = Math.Pow(a0 + a1 * c1 + a2 * c2, 2) + Math.Pow(a1 * s1 + a2 * s2, 2);
            return 10 * Math.Log10(Math.Max(1e-20, numerator / Math.Max(1e-20, denominator)));
        }
    }
}
