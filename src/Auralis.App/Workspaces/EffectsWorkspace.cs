using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Auralis.App.Controls;
using Auralis.Core;

namespace Auralis.App.Workspaces;

/// <summary>Edits the two auxiliary processors and their real send/return connections.</summary>
public sealed class EffectsWorkspace : UserControl
{
    private readonly Func<MixerConfiguration> _get;
    private readonly Action _changed;
    private readonly Grid _racks = new();
    private readonly List<UIElement> _rackViews = [];
    private readonly List<Action> _precisionRefreshers = [];
    private readonly Border _rackDivider = new() { Width = 1, Background = Edge, HorizontalAlignment = HorizontalAlignment.Center };
    private bool _refreshing;
    private static readonly Brush Quiet = Brush("#A5B1C2");
    private static readonly Brush Accent = Brush("#64E2C4");
    private static readonly Brush Edge = Brush("#343B46");
    private static readonly Brush Warning = Brush("#F4B15D");
    private static readonly Style SimpleSliderStyle = CreateSimpleSliderStyle();
    private sealed record KindChoice(AuxiliaryEffectKind Kind, string Name);
    private sealed record SendPositionChoice(bool PreFader, string Name);
    private sealed record PresetChoice(string Name, Action<AuxiliaryEffect>? Apply = null, Func<AuxiliaryEffect, bool>? Matches = null);

    public EffectsWorkspace(Func<MixerConfiguration> get, Action changed)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(changed);
        _get = get; _changed = changed;
        AutomationProperties.SetName(this, "辅助效果与发送返回");
        Content = Build();
        SizeChanged += (_, _) => ArrangeRacks();
        Loaded += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>Re-reads the current configuration after loading a profile or changing channels.</summary>
    public void Refresh()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            _racks.Children.Clear();
            _rackViews.Clear();
            _precisionRefreshers.Clear();
            var configuration = _get();
            for (var index = 0; index < 2; index++)
            {
                var id = $"fx-{index + 1}";
                var effect = configuration.Effects.FirstOrDefault(value => value.Id == id);
                var rack = effect is null ? MissingRack(id) : BuildRack(configuration, effect, index);
                Grid.SetColumn(rack, index * 2);
                _rackViews.Add(rack);
                _racks.Children.Add(rack);
            }
            Grid.SetColumn(_rackDivider, 1); _racks.Children.Add(_rackDivider);
            ArrangeRacks();
        }
        finally { _refreshing = false; }
    }

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 12), Cursor = Cursors.Arrow };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        heading.Children.Add(Text("混响与延时", 21, FontWeights.SemiBold));
        var introduction = Text("选择预设，再拖动滑块调整听感。准备好后，手动开启需要的音效。", 12, null, Quiet);
        introduction.TextWrapping = TextWrapping.Wrap; introduction.Margin = new Thickness(0, 5, 0, 0); heading.Children.Add(introduction);
        DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
        var footer = Text("只有手动点击“开启”才会启用音效。精确参数和完整的发送 / 返回设置，可在每路的高级设置中调节。", 11, null, Quiet);
        footer.TextWrapping = TextWrapping.Wrap;
        var footerLine = new Border { BorderBrush = Edge, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0), Margin = new Thickness(0, 12, 0, 0), Child = footer };
        DockPanel.SetDock(footerLine, Dock.Bottom); root.Children.Add(footerLine);
        _racks.ColumnDefinitions.Add(new ColumnDefinition());
        _racks.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(25) });
        _racks.ColumnDefinitions.Add(new ColumnDefinition());
        _racks.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _racks.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new ScrollViewer { Content = _racks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) });
        return root;
    }

    private void ArrangeRacks()
    {
        if (_racks.ColumnDefinitions.Count != 3) return;
        bool stacked = Math.Max(0, ActualWidth - 60) < 740;
        _racks.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        _racks.ColumnDefinitions[1].Width = new GridLength(stacked ? 0 : 25);
        _racks.ColumnDefinitions[2].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        _rackDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        for (int index = 0; index < _rackViews.Count; index++)
        {
            Grid.SetColumn(_rackViews[index], stacked ? 0 : index * 2);
            Grid.SetRow(_rackViews[index], stacked ? index : 0);
            if (_rackViews[index] is FrameworkElement element) element.Margin = new Thickness(0, 0, 0, stacked ? 24 : 8);
        }
    }

    private UIElement BuildRack(MixerConfiguration configuration, AuxiliaryEffect effect, int index)
    {
        var id = effect.Id;
        var rack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(rack, $"{id} 效果处理器");
        var advanced = new StackPanel();
        var identity = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var enabled = Switch(effect.Enabled ? "开启" : "关闭", effect.Enabled, value => EditEffect(id, current => current.Enabled = value));
        enabled.Click += (_, _) => enabled.Content = enabled.IsChecked == true ? "开启" : "关闭";
        AutomationProperties.SetName(enabled, $"{id} 启用效果");
        enabled.MinWidth = 76; enabled.FontSize = 13; DockPanel.SetDock(enabled, Dock.Right); identity.Children.Add(enabled);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(Text(effect.Name, 17, FontWeights.SemiBold));
        titles.Children.Add(Text(effect.Kind == AuxiliaryEffectKind.Reverb ? "让声音有自然的空间感" : "为声音加入重复的回声", 11, null, Quiet));
        identity.Children.Add(titles); rack.Children.Add(identity);

        var name = new TextBox { Text = effect.Name, Margin = new Thickness(0, 0, 0, 9), MaxLength = 80, ToolTip = "效果总线名称" };
        AutomationProperties.SetName(name, $"效果 {index + 1} 名称");
        name.LostKeyboardFocus += (_, _) => SaveName();
        name.KeyDown += (_, args) => { if (args.Key == Key.Enter) { SaveName(); Keyboard.ClearFocus(); args.Handled = true; } };
        void SaveName()
        {
            var trimmed = name.Text.Trim();
            if (trimmed.Length == 0) { name.Text = FindEffect(id)?.Name ?? id; return; }
            if (trimmed == FindEffect(id)?.Name) return;
            EditEffect(id, current => current.Name = trimmed);
        }
        advanced.Children.Add(Text("音效名称", 11, null, Quiet)); advanced.Children.Add(name);

        var kind = new ComboBox
        {
            ItemsSource = new[] { new KindChoice(AuxiliaryEffectKind.Reverb, "混响"), new KindChoice(AuxiliaryEffectKind.Delay, "延时 / 回声") },
            DisplayMemberPath = nameof(KindChoice.Name),
            SelectedValuePath = nameof(KindChoice.Kind), SelectedValue = effect.Kind,
            Margin = new Thickness(0, 0, 0, 5), ToolTip = "选择此辅助总线的效果类型；两种类型的参数分别保留。"
        };
        AutomationProperties.SetName(kind, $"效果 {index + 1} 类型");
        kind.SelectionChanged += (_, _) =>
        {
            if (_refreshing || kind.SelectedItem is not KindChoice selected || selected.Kind == FindEffect(id)?.Kind) return;
            EditEffect(id, current => current.Kind = selected.Kind);
            Refresh();
        };
        rack.Children.Add(kind);
        rack.Children.Add(BuildSimpleControls(effect));
        rack.Children.Add(BuildQuickConnections(configuration, effect));

        advanced.Children.Add(SectionTitle("声音塑形", effect.Kind == AuxiliaryEffectKind.Reverb ? "Reverb" : "Delay"));
        var parameters = new UniformGrid { Columns = 4 };
        if (effect.Kind == AuxiliaryEffectKind.Reverb)
        {
            parameters.Children.Add(Parameter(id, "空间", "%", 0, 100, 55, current => current.Reverb.RoomSize * 100, (current, value) => current.Reverb.RoomSize = value / 100));
            parameters.Children.Add(Parameter(id, "阻尼", "%", 0, 100, 40, current => current.Reverb.Damping * 100, (current, value) => current.Reverb.Damping = value / 100));
            parameters.Children.Add(Parameter(id, "预延时", "ms", 0, 250, 12, current => current.Reverb.PreDelayMs, (current, value) => current.Reverb.PreDelayMs = value));
            parameters.Children.Add(Parameter(id, "立体声宽度", "%", 0, 200, 100, current => current.Reverb.Width * 100, (current, value) => current.Reverb.Width = value / 100));
        }
        else
        {
            parameters.Children.Add(Parameter(id, "延时时间", "ms", 0, 2000, 300, current => current.Delay.TimeMs, (current, value) => current.Delay.TimeMs = value, "0.0", 1));
            parameters.Children.Add(Parameter(id, "反馈", "%", 0, 95, 30, current => current.Delay.Feedback * 100, (current, value) => current.Delay.Feedback = value / 100));
            parameters.Children.Add(Parameter(id, "反馈低通", "Hz", 100, 22000, 6500, current => current.Delay.LowPassHz, (current, value) => current.Delay.LowPassHz = value, "0", 100));
            var ping = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 3, 0) };
            var pingPong = Switch("乒乓", effect.Delay.PingPong, value => EditEffect(id, current => current.Delay.PingPong = value));
            AutomationProperties.SetName(pingPong, $"{id} 乒乓延时"); ping.Children.Add(pingPong);
            var pingNote = Text("左右交替", 10, null, Quiet); pingNote.HorizontalAlignment = HorizontalAlignment.Center; pingNote.Margin = new Thickness(0, 7, 0, 0); ping.Children.Add(pingNote); parameters.Children.Add(ping);
        }
        advanced.Children.Add(parameters);
        var returnRow = new DockPanel { Margin = new Thickness(0, 15, 0, 4) };
        var returnGain = Parameter(id, "返回增益", "dB", -60, 12, 0, current => current.ReturnGainDb, (current, value) => current.ReturnGainDb = value);
        returnGain.Width = 100; DockPanel.SetDock(returnGain, Dock.Right); returnRow.Children.Add(returnGain);
        var returnDescription = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        returnDescription.Children.Add(Text("效果总返回", 13, FontWeights.SemiBold));
        var returnNote = Text("先调节整体湿声，再为每个输出设置独立返回量。关闭效果会停止该总线的湿声。", 11, null, Quiet); returnNote.TextWrapping = TextWrapping.Wrap; returnDescription.Children.Add(returnNote); returnRow.Children.Add(returnDescription); advanced.Children.Add(returnRow);

        advanced.Children.Add(SectionTitle("输入发送", "Send"));
        var sendNote = Text("推子后跟随输入音量；推子前独立于输入推子，静音和独听仍生效。", 11, null, Quiet);
        sendNote.TextWrapping = TextWrapping.Wrap; advanced.Children.Add(sendNote);
        foreach (var input in configuration.Inputs)
            advanced.Children.Add(ConnectionRow(id, input.Id, input.Name, true));
        advanced.Children.Add(SectionTitle("输出返回", "Return"));
        var outputNote = Text("选择接收湿声的总线；与主路由分别调节。", 11, null, Quiet); outputNote.TextWrapping = TextWrapping.Wrap; advanced.Children.Add(outputNote);
        foreach (var output in configuration.Outputs)
            advanced.Children.Add(ConnectionRow(id, output.Id, $"{OutputBusAddressing.GetAddress(configuration, output)} · {output.Name}", false));
        var disclosure = new Expander { Header = "高级参数与发送 / 返回", IsExpanded = false, Content = advanced, Foreground = Brush("#EDF2F8"), FontSize = 12, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(0, 8, 0, 0) };
        disclosure.Expanded += (_, _) => RefreshPrecisionControls();
        disclosure.Collapsed += (_, _) => { if (!_refreshing) Refresh(); };
        AutomationProperties.SetName(disclosure, $"{id} 高级参数与路由"); rack.Children.Add(disclosure);
        return rack;
    }

    private UIElement BuildSimpleControls(AuxiliaryEffect effect)
    {
        string id = effect.Id;
        var panel = new StackPanel();
        PresetChoice[] presets = effect.Kind == AuxiliaryEffectKind.Reverb
            ? [new("自定义 / 保留当前"), ReverbPreset("小房间", .18f, .65f, 7, .8f), ReverbPreset("录音棚", .36f, .55f, 12, 1), ReverbPreset("大厅", .8f, .3f, 25, 1.25f)]
            : [new("自定义 / 保留当前"), DelayPreset("短回声", 100, .15f, 9000, false), DelayPreset("节奏回声", 300, .35f, 6500, true), DelayPreset("悠长回声", 600, .55f, 4800, true)];
        var preset = new ComboBox { ItemsSource = presets, DisplayMemberPath = nameof(PresetChoice.Name), SelectedItem = presets.FirstOrDefault(item => item.Matches?.Invoke(effect) == true) ?? presets[0], MinHeight = 31, Margin = new Thickness(0, 4, 0, 9), ToolTip = "预设只准备声音参数，不会自动开启音效或连接其他通道。" };
        AutomationProperties.SetName(preset, $"{id} 预设");
        preset.SelectionChanged += (_, _) =>
        {
            if (_refreshing || preset.SelectedItem is not PresetChoice { Apply: not null } selected) return;
            EditEffect(id, selected.Apply); Refresh();
        };
        panel.Children.Add(Text("听感预设", 11, null, Quiet)); panel.Children.Add(preset);
        void Custom() { if (preset.SelectedIndex != 0) preset.SelectedIndex = 0; }
        if (effect.Kind == AuxiliaryEffectKind.Reverb)
        {
            panel.Children.Add(SimpleSlider(id, "空间大小", 0, 100, current => current.Reverb.RoomSize * 100, (current, value) => current.Reverb.RoomSize = value / 100, value => $"{value:0}%", "紧凑", "宽阔", Custom));
            panel.Children.Add(SimpleSlider(id, "余韵柔和度", 0, 100, current => current.Reverb.Damping * 100, (current, value) => current.Reverb.Damping = value / 100, value => $"{value:0}%", "明亮", "柔和", Custom));
        }
        else
        {
            panel.Children.Add(SimpleSlider(id, "回声间隔", 0, 2000, current => current.Delay.TimeMs, (current, value) => current.Delay.TimeMs = value, value => $"{value / 1000:0.00} 秒", "紧凑", "舒缓", Custom));
            panel.Children.Add(SimpleSlider(id, "回声次数", 0, 95, current => current.Delay.Feedback * 100, (current, value) => current.Delay.Feedback = value / 100, value => $"{value:0}%", "少", "多", Custom));
        }
        panel.Children.Add(SimpleSlider(id, "音效音量", 0, 100, current => Math.Clamp(MathF.Pow(10, current.ReturnGainDb / 20) * 100, 0, 100), (current, value) => current.ReturnGainDb = value <= 0 ? -60 : Math.Clamp(20 * MathF.Log10(value / 100), -60, 0), value => $"{value:0}%", "轻微", "明显", () => { }));
        return panel;
    }

    private UIElement SimpleSlider(string id, string label, double minimum, double maximum, Func<AuxiliaryEffect, float> read, Action<AuxiliaryEffect, float> write, Func<double, string> display, string low, string high, Action custom)
    {
        double initial = FindEffect(id) is { } effect ? Math.Clamp(read(effect), minimum, maximum) : minimum;
        var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 7) };
        var heading = new DockPanel(); var amount = Text(display(initial), 12, FontWeights.SemiBold, Accent); DockPanel.SetDock(amount, Dock.Right); heading.Children.Add(amount); heading.Children.Add(Text(label, 12)); panel.Children.Add(heading);
        var slider = new Slider { Minimum = minimum, Maximum = maximum, Value = initial, SmallChange = (maximum - minimum) / 100, LargeChange = (maximum - minimum) / 10, IsMoveToPointEnabled = true, Height = 28, Cursor = Cursors.Arrow, ForceCursor = true, Style = SimpleSliderStyle, Margin = new Thickness(0, 2, 0, 0) };
        AutomationProperties.SetName(slider, $"{id} {label}");
        slider.ValueChanged += (_, args) =>
        {
            if (_refreshing) return;
            amount.Text = display(args.NewValue);
            EditEffect(id, current => write(current, (float)args.NewValue));
            custom(); RefreshPrecisionControls();
        };
        panel.Children.Add(slider); var endpoints = new DockPanel(); var right = Text(high, 10, null, Quiet); DockPanel.SetDock(right, Dock.Right); endpoints.Children.Add(right); endpoints.Children.Add(Text(low, 10, null, Quiet)); panel.Children.Add(endpoints);
        return panel;
    }

    private UIElement BuildQuickConnections(MixerConfiguration configuration, AuxiliaryEffect effect)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        var fields = new UniformGrid { Columns = 2 };
        var sourceColumn = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        var outputColumn = new StackPanel();
        sourceColumn.Children.Add(Text("处理哪些输入", 11, FontWeights.SemiBold));
        outputColumn.Children.Add(Text("返回哪些输出", 11, FontWeights.SemiBold));
        var sources = new StackPanel(); var targets = new StackPanel();
        foreach (var input in configuration.Inputs) sources.Children.Add(Choice(input.Id, input.Name, true));
        foreach (var output in configuration.Outputs) targets.Children.Add(Choice(output.Id, $"{OutputBusAddressing.GetAddress(configuration, output)} · {output.Name}", false));
        sourceColumn.Children.Add(new ScrollViewer { Content = sources, MaxHeight = 135, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 5, 0, 0) });
        outputColumn.Children.Add(new ScrollViewer { Content = targets, MaxHeight = 135, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 5, 0, 0) });
        fields.Children.Add(sourceColumn); fields.Children.Add(outputColumn); panel.Children.Add(fields);
        bool hasInput = configuration.Inputs.Any(input => input.EffectSends.ContainsKey(effect.Id));
        bool hasOutput = configuration.Outputs.Any(output => output.EffectReturns.ContainsKey(effect.Id));
        var note = Text(!hasInput ? "先勾选需要处理的输入，再手动开启音效。" : !hasOutput ? "请勾选接收音效的输出。" : "已连接；上方开关控制音效是否生效。", 11, null, hasInput && hasOutput ? Quiet : Warning);
        note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 8, 0, 0); panel.Children.Add(note);
        return panel;

        CheckBox Choice(string channelId, string name, bool send)
        {
            var label = Text(name, 11); label.TextTrimming = TextTrimming.CharacterEllipsis;
            var choice = new CheckBox { Content = label, IsChecked = Connection(effect.Id, channelId, send)?.ContainsKey(effect.Id) == true, MinHeight = 26, Margin = new Thickness(0, 2, 3, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = name + "：只连接此路声音，不会自动开启音效。" };
            AutomationProperties.SetName(choice, $"{effect.Id} {(send ? "输入" : "输出")} {channelId}");
            choice.Click += (_, _) =>
            {
                if (_refreshing || Connection(effect.Id, channelId, send) is not { } connections) return;
                bool edited;
                if (choice.IsChecked == true) edited = connections.TryAdd(effect.Id, send ? -12 : 0);
                else
                {
                    edited = connections.Remove(effect.Id);
                    if (send) edited |= _get().Inputs.FirstOrDefault(input => input.Id == channelId)?.PreFaderEffectSends.RemoveAll(id => id == effect.Id) > 0;
                }
                if (edited) _changed();
                Refresh();
            };
            return choice;
        }
    }

    private static PresetChoice ReverbPreset(string name, float size, float damping, float preDelay, float width) => new(name,
        effect => { effect.Reverb.RoomSize = size; effect.Reverb.Damping = damping; effect.Reverb.PreDelayMs = preDelay; effect.Reverb.Width = width; },
        effect => Near(effect.Reverb.RoomSize, size) && Near(effect.Reverb.Damping, damping) && Near(effect.Reverb.PreDelayMs, preDelay) && Near(effect.Reverb.Width, width));
    private static PresetChoice DelayPreset(string name, float time, float feedback, float lowPass, bool pingPong) => new(name,
        effect => { effect.Delay.TimeMs = time; effect.Delay.Feedback = feedback; effect.Delay.LowPassHz = lowPass; effect.Delay.PingPong = pingPong; },
        effect => Near(effect.Delay.TimeMs, time) && Near(effect.Delay.Feedback, feedback) && Near(effect.Delay.LowPassHz, lowPass) && effect.Delay.PingPong == pingPong);
    private static bool Near(float left, float right) => Math.Abs(left - right) < .0001f;
    private void RefreshPrecisionControls()
    {
        bool previous = _refreshing; _refreshing = true;
        try { foreach (var refresh in _precisionRefreshers) refresh(); } finally { _refreshing = previous; }
    }

    private StackPanel Parameter(string effectId, string label, string unit, double minimum, double maximum, double defaultValue, Func<AuxiliaryEffect, float> read, Action<AuxiliaryEffect, float> write, string format = "0.0", double smallChange = .5)
    {
        var initial = FindEffect(effectId) is { } effect ? read(effect) : defaultValue;
        return NumericKnob($"{effectId} {label}", label, unit, minimum, maximum, initial, defaultValue, value => EditEffect(effectId, current => write(current, value)), () => FindEffect(effectId) is { } current ? read(current) : initial, format, smallChange);
    }

    private UIElement ConnectionRow(string effectId, string channelId, string name, bool isSend)
    {
        var row = new DockPanel { Margin = new Thickness(0, 7, 0, 0), LastChildFill = true };
        var current = Connection(effectId, channelId, isSend);
        var present = current?.ContainsKey(effectId) == true;
        ComboBox? sendPosition = null;
        float Read() => Connection(effectId, channelId, isSend)?.GetValueOrDefault(effectId, -60) ?? -60;
        var parameters = NumericKnob($"{name} {effectId} {(isSend ? "发送" : "返回")}增益", isSend ? "发送量" : "返回量", "dB", -60, 12, present ? Read() : 0, 0, value =>
        {
            var connections = Connection(effectId, channelId, isSend);
            if (connections is null || !connections.ContainsKey(effectId)) return;
            connections[effectId] = value; _changed();
        }, () => Read(), "0.0", .5);
        parameters.Width = 85; parameters.IsEnabled = present; DockPanel.SetDock(parameters, Dock.Right); row.Children.Add(parameters);
        var connection = Switch(isSend ? "发送" : "接收", present, value =>
        {
            var connections = Connection(effectId, channelId, isSend);
            if (connections is null) return;
            if (value) connections[effectId] = 0; else connections.Remove(effectId);
            if (isSend && !value) _get().Inputs.FirstOrDefault(input => input.Id == channelId)?.PreFaderEffectSends.RemoveAll(id => id == effectId);
            if (sendPosition is not null)
            {
                sendPosition.IsEnabled = value;
                if (!value) sendPosition.SelectedValue = false;
            }
            parameters.IsEnabled = value; _changed();
            // The knob is initialized to unity when an absent connection is enabled.
            if (value && parameters is StackPanel panel)
            {
                if (panel.Children[0] is RotaryKnob knob) knob.Value = 0;
                if (panel.Children[1] is TextBox numeric) numeric.Text = "0.0";
            }
        });
        AutomationProperties.SetName(connection, $"{name} {effectId} {(isSend ? "启用发送" : "启用返回")}");
        connection.MinWidth = 58; connection.VerticalAlignment = VerticalAlignment.Center; connection.Margin = new Thickness(10, 0, 12, 0); DockPanel.SetDock(connection, Dock.Right); row.Children.Add(connection);
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var channelName = Text(name, 12, FontWeights.SemiBold); channelName.TextTrimming = TextTrimming.CharacterEllipsis; channelName.ToolTip = name; label.Children.Add(channelName);
        label.Children.Add(Text(channelId.ToUpperInvariant(), 9, null, Quiet)); row.Children.Add(label);
        if (isSend)
        {
            sendPosition = new ComboBox
            {
                ItemsSource = new[] { new SendPositionChoice(false, "推子后"), new SendPositionChoice(true, "推子前") },
                DisplayMemberPath = nameof(SendPositionChoice.Name), SelectedValuePath = nameof(SendPositionChoice.PreFader),
                SelectedValue = _get().Inputs.FirstOrDefault(input => input.Id == channelId)?.PreFaderEffectSends.Contains(effectId) == true,
                IsEnabled = present, MinHeight = 27, FontSize = 10, MinWidth = 92, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 7, 0, 0), ToolTip = "推子前不受输入增益推子和声像影响；输入静音和独听仍有效。"
            };
            AutomationProperties.SetName(sendPosition, $"{name} {effectId} 发送位置");
            sendPosition.SelectionChanged += (_, _) =>
            {
                if (_refreshing || !sendPosition.IsEnabled || sendPosition.SelectedItem is not SendPositionChoice choice) return;
                var configuration = _get();
                var input = configuration.Inputs.FirstOrDefault(input => input.Id == channelId);
                if (input is null || !configuration.Effects.Any(effect => effect.Id == effectId)) return;
                // A pre-fader entry must always refer to an enabled send. Resolve the
                // latest profile here because the workspace may survive profile loads.
                var connected = input.EffectSends.ContainsKey(effectId);
                if (!connected)
                {
                    if (!choice.PreFader) return;
                    input.EffectSends[effectId] = 0;
                    connection.IsChecked = true; parameters.IsEnabled = true;
                }
                var wasPreFader = input.PreFaderEffectSends.Contains(effectId);
                if (choice.PreFader == wasPreFader && connected) return;
                if (choice.PreFader) input.PreFaderEffectSends.Add(effectId);
                else input.PreFaderEffectSends.RemoveAll(id => id == effectId);
                _changed();
            };
            label.Children.Add(sendPosition);
        }
        return new Border { Child = row, BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 5) };
    }

    private StackPanel NumericKnob(string automationName, string label, string unit, double minimum, double maximum, double value, double defaultValue, Action<float> write, Func<double> read, string format, double smallChange)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var knob = new RotaryKnob { Minimum = minimum, Maximum = maximum, Value = value, DefaultValue = defaultValue, SmallChange = smallChange, Label = label, Unit = unit, DisplayFormat = format, Width = 78, Height = 86 };
        AutomationProperties.SetName(knob, automationName);
        var number = new TextBox { Text = value.ToString(format, CultureInfo.InvariantCulture), FontSize = 10, Width = 66, Padding = new Thickness(3, 2, 3, 2), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 4, 0, 0), ToolTip = $"精确输入，范围 {minimum}–{maximum} {unit}；Enter 应用，Esc 取消。" };
        AutomationProperties.SetName(number, automationName + " 精确值");
        var normalBorder = number.BorderBrush;
        bool Commit()
        {
            if (_refreshing) return true;
            if (!double.TryParse(number.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var entered) || !double.IsFinite(entered) || entered < minimum || entered > maximum)
            {
                number.BorderBrush = Warning; return false;
            }
            number.BorderBrush = normalBorder;
            if (Math.Abs(entered - read()) > .000001) write((float)entered);
            knob.Value = entered; number.Text = entered.ToString(format, CultureInfo.InvariantCulture); return true;
        }
        knob.ValueChanged += (_, args) =>
        {
            if (_refreshing) return;
            var next = (float)args.NewValue;
            number.BorderBrush = normalBorder; number.Text = next.ToString(format, CultureInfo.InvariantCulture);
            if (Math.Abs(next - read()) > .000001) write(next);
        };
        number.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) { if (Commit()) Keyboard.ClearFocus(); args.Handled = true; }
            else if (args.Key == Key.Escape) { number.Text = read().ToString(format, CultureInfo.InvariantCulture); number.BorderBrush = normalBorder; Keyboard.ClearFocus(); args.Handled = true; }
        };
        number.LostKeyboardFocus += (_, _) => Commit();
        _precisionRefreshers.Add(() => { double current = read(); knob.Value = current; number.Text = current.ToString(format, CultureInfo.InvariantCulture); number.BorderBrush = normalBorder; });
        stack.Children.Add(knob); stack.Children.Add(number); return stack;
    }

    private Dictionary<string, float>? Connection(string effectId, string channelId, bool isSend)
    {
        var configuration = _get();
        if (!configuration.Effects.Any(effect => effect.Id == effectId)) return null;
        return isSend ? configuration.Inputs.FirstOrDefault(input => input.Id == channelId)?.EffectSends : configuration.Outputs.FirstOrDefault(output => output.Id == channelId)?.EffectReturns;
    }

    private AuxiliaryEffect? FindEffect(string id) => _get().Effects.FirstOrDefault(effect => effect.Id == id);
    private void EditEffect(string id, Action<AuxiliaryEffect> edit)
    {
        if (_refreshing || FindEffect(id) is not { } current) return;
        edit(current); _changed();
    }

    private static ToggleButton Switch(string name, bool value, Action<bool> write)
    {
        var toggle = new ToggleButton { Content = name, IsChecked = value, FontSize = 11, MinHeight = 29, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(7, 4, 7, 4) };
        AutomationProperties.SetName(toggle, name); toggle.Click += (_, _) => write(toggle.IsChecked == true); return toggle;
    }
    private static UIElement SectionTitle(string title, string caption)
    {
        var row = new DockPanel();
        var code = Text(caption, 9, FontWeights.SemiBold, Quiet); code.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(code, Dock.Right); row.Children.Add(code); row.Children.Add(Text(title, 13, FontWeights.SemiBold));
        return new Border { BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 8), Margin = new Thickness(0, 17, 0, 12), Child = row };
    }
    private static UIElement MissingRack(string id)
    {
        var text = Text($"配置缺少 {id} 辅助总线，请重新载入有效配置。", 13, null, Warning); text.TextWrapping = TextWrapping.Wrap; return text;
    }
    private static Style CreateSimpleSliderStyle() => (Style)XamlReader.Parse("""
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

    private static TextBlock Text(string text, double size, FontWeight? weight = null, Brush? brush = null) => new() { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = brush ?? Brush("#EDF2F8") };
    private static SolidColorBrush Brush(string color) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); brush.Freeze(); return brush; }
}
