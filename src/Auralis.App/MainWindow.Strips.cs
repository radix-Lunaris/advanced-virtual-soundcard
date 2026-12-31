using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Auralis.Core;
using Auralis.App.Controls;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private Border BuildInputStrip(InputChannel input, int index)
    {
        var id = input.Id; var contents = new StackPanel();
        var name = ChannelName(input.Name); contents.Children.Add(StripHeading(index, name));
        name.TextChanged += (_, _) => { if (_rebuilding) return; Input(id).Name = name.Text; if (_routingInputLabels.TryGetValue(id, out var label)) label.Text = name.Text; ConfigurationChanged(); };
        _controlRefreshers.Add(() => name.Text = Input(id).Name);
        var choices = InputSourceChoices(input, index);
        var source = DevicePicker(choices, input.DeviceId); source.Margin = new Thickness(0, 0, 0, 7);
        System.Windows.Automation.AutomationProperties.SetName(source, $"{id} 输入设备");
        void RefreshSource()
        {
            var previous = _rebuilding; _rebuilding = true;
            try { choices = InputSourceChoices(Input(id), index); source.ItemsSource = choices; source.SelectedItem = choices.Single(option => option.Id == Input(id).DeviceId); }
            finally { _rebuilding = previous; }
        }
        _controlRefreshers.Add(RefreshSource);
        source.SelectionChanged += (_, _) =>
        {
            if (_rebuilding || source.SelectedItem is not DeviceOption option) return;
            var channel = Input(id); channel.DeviceId = option.Id;
            channel.ExpectedDeviceName = option.Id is null
                ? VirtualDeviceNaming.GetInputName(index + 1)
                : option.Id == "external" ? null : _devices.FirstOrDefault(device => device.Id == option.Id)?.Name;
            RefreshSource();
            ConfigurationChanged();
        }; contents.Children.Add(source);
        contents.Children.Add(ProcessorAccess(id, () => Input(id).Processing));
        var trimRow = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) };
        trimRow.Children.Add(Knob("声像", -1, 1, () => Input(id).Pan, value => Input(id).Pan = value, 0, "", "0.00"));
        trimRow.Children.Add(Knob("宽度", 0, 2, () => Input(id).Processing.StereoWidth, value => Input(id).Processing.StereoWidth = value, 1, "", "0.00")); contents.Children.Add(trimRow);
        var fx = new UniformGrid { Columns = 2 };
        foreach (var effect in _configuration.Effects) { var effectId = effect.Id; fx.Children.Add(Knob(effectId == "fx-1" ? "混响" : "延时", -60, 12, () => Input(id).EffectSends.GetValueOrDefault(effectId, -60), value => Input(id).EffectSends[effectId] = value, -60, "dB", "0")); } AddAuxiliaryRow(contents, fx);
        var sendsSection = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        sendsSection.Children.Add(SectionLabel("发送至总线"));
        int count = _configuration.Outputs.Count;
        var sends = new UniformGrid { Columns = count <= 4 ? count : count <= 6 ? 3 : count <= 8 ? 4 : 5, Margin = new Thickness(-2, 4, -2, -2) };
        foreach (var output in _configuration.Outputs)
        {
            var send = MakeSendToggle(id, output.Id, OutputBusAddressing.GetAddress(_configuration, output), Route(id, output.Id).Enabled);
            if (count > 8) send.FontSize = 11;
            send.Margin = new Thickness(count > 8 ? 1 : 2); send.MinHeight = 31; send.Padding = new Thickness(0); sends.Children.Add(send);
        }
        sendsSection.Children.Add(sends);
        return StripShell(id, contents, sendsSection,
            FaderMeter(id, () => Input(id).GainDb, value => Input(id).GainDb = value),
            StateToggle("静音", () => Input(id).Muted, value => Input(id).Muted = value),
            StateToggle("独奏", () => Input(id).Solo, value => Input(id).Solo = value));
    }

    private List<DeviceOption> InputSourceChoices(InputChannel input, int index)
    {
        int automaticInput = VirtualDeviceNaming.TryParse(input.ExpectedDeviceName, out var role, out int number) && role == VirtualDeviceRole.Input ? number : index + 1;
        var choices = new List<DeviceOption> { new(null, $"自动 / {VirtualDeviceNaming.GetInputName(automaticInput)}"), new("external", "播放器 / 网络输入") };
        // Each strip already receives its virtual input through the automatic source.
        // Only physical capture devices belong in the alternate source picker.
        choices.AddRange(_devices.Where(device => device.IsCapture && !device.IsVirtual && !VirtualDeviceNaming.TryParse(device.Name, out _, out _)).Select(device => new DeviceOption(device.Id, device.Name)));
        AddMissingChoice(choices, input.DeviceId);
        return choices;
    }

    private Border BuildOutputStrip(OutputBus output, int index)
    {
        var id = output.Id; var contents = new StackPanel(); var name = ChannelName(output.Name);
        contents.Children.Add(OutputBusHeading(output, name));
        name.TextChanged += (_, _) => { if (!_rebuilding) { Output(id).Name = name.Text; ConfigurationChanged(); } }; _controlRefreshers.Add(() => name.Text = Output(id).Name);
        bool virtualBus = OutputBusAddressing.IsVirtual(_configuration, output);
        var choices = virtualBus
            ? new List<DeviceOption> { new(null, $"自动：虚拟总线 {OutputBusAddressing.GetAddress(_configuration, output)[1..]}"), new("external", "网络 / ASIO 软件链路") }
            : new List<DeviceOption> { new(null, "内部总线（无设备）"), new("default", "系统默认输出"), new("external", "网络 / ASIO 软件链路") };
        choices.AddRange(_devices.Where(device => virtualBus
            ? device.IsCapture && OutputBusRouting.TryGetVirtualBusNumber(device, out _)
            : OutputBusRouting.IsHardwarePlaybackDevice(device)).Select(device => new DeviceOption(device.Id, VirtualDeviceNaming.GetDisplayName(device.Name))));
        AddMissingChoice(choices, output.DeviceId);
        var sink = DevicePicker(choices, output.DeviceId); sink.Margin = new Thickness(0, 0, 0, 7); System.Windows.Automation.AutomationProperties.SetName(sink, $"{OutputBusAddressing.GetAddress(_configuration, output)} 输出设备"); contents.Children.Add(sink);
        contents.Children.Add(ProcessorAccess(id, () => Output(id).Processing));
        var knobs = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) }; knobs.Children.Add(Knob("宽度", 0, 2, () => Output(id).Processing.StereoWidth, value => Output(id).Processing.StereoWidth = value, 1, "", "0.00")); knobs.Children.Add(Knob("延时", 0, 2000, () => Output(id).Processing.DelayMs, value => Output(id).Processing.DelayMs = value, 0, "ms", "0")); contents.Children.Add(knobs);
        var returns = new UniformGrid { Columns = 2 };
        foreach (var effect in _configuration.Effects) { var effectId = effect.Id; returns.Children.Add(Knob(effectId == "fx-1" ? "混响" : "延时", -60, 12, () => Output(id).EffectReturns.GetValueOrDefault(effectId, -60), value => Output(id).EffectReturns[effectId] = value, 0, "dB", "0")); } AddAuxiliaryRow(contents, returns);
        var modeSection = new StackPanel { Margin = new Thickness(0, 10, 0, 0) }; modeSection.Children.Add(SectionLabel("输出模式"));
        var exclusive = new CheckBox { Content = "WASAPI 独占", IsChecked = output.Exclusive, FontSize = 12, Margin = new Thickness(0, 6, 0, 3), Tag = "strip", ToolTip = "WASAPI 独占适用于 A 硬件输出，可绕过 Windows 共享混音。B 虚拟总线及网络 / ASIO 软件链路无需此选项。更改后自动应用，音频可能短暂重连。" }; _topologyControls.Add(exclusive); _exclusiveControls[id] = exclusive;
        exclusive.Checked += (_, _) => { if (!_rebuilding) { Output(id).Exclusive = true; ConfigurationChanged(); } }; exclusive.Unchecked += (_, _) => { if (!_rebuilding) { Output(id).Exclusive = false; ConfigurationChanged(); } }; modeSection.Children.Add(exclusive);
        sink.SelectionChanged += (_, _) =>
        {
            if (_rebuilding || sink.SelectedItem is not DeviceOption option) return;
            var bus = Output(id);
            try
            {
                var device = _devices.FirstOrDefault(device => device.Id == option.Id);
                if (device is not null && VirtualDeviceNaming.TryParse(device.Name, out var role, out int number) && role == VirtualDeviceRole.Bus)
                    OutputBusAddressing.AssignAddress(_configuration, bus, $"B{number}");
                bus.DeviceId = option.Id;
                if (OutputBusAddressing.IsVirtual(_configuration, bus) || option.Id == "external") { bus.Exclusive = false; exclusive.IsChecked = false; }
                ConfigurationChanged();
            }
            catch (Exception ex) { ShowNotice(ex.Message, true); }
            Dispatcher.BeginInvoke(new Action(() => { if (_closing) return; RebuildMixer(); RefreshBusDependentWorkspaces(); }));
        };
        return StripShell(id, contents, modeSection,
            FaderMeter(id, () => Output(id).GainDb, value => Output(id).GainDb = value),
            StateToggle("静音", () => Output(id).Muted, value => Output(id).Muted = value),
            StateToggle("保护", () => Output(id).Limiter, value => Output(id).Limiter = value));
    }

    private Border StripShell(string id, StackPanel tools, UIElement routing, UIElement fader, ToggleButton mute, ToggleButton alternate)
    {
        var layout = new Grid { Margin = new Thickness(10, 10, 10, 11) };
        layout.ColumnDefinitions.Add(new ColumnDefinition()); layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var buttons = new UniformGrid { Columns = 2, Margin = new Thickness(0, 9, 0, 0) };
        mute.Margin = new Thickness(0, 0, 3, 0); mute.Tag = "mute";
        alternate.Margin = new Thickness(3, 0, 0, 0); alternate.Tag = Equals(alternate.Content, "独奏") ? "solo" : "protect";
        buttons.Children.Add(mute); buttons.Children.Add(alternate);
        var console = new Border { Child = fader, Background = Studio.Inset, CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(2, 8, 2, 4) };
        layout.Children.Add(tools); layout.Children.Add(console); layout.Children.Add(buttons); layout.Children.Add(routing);
        Grid.SetRow(console, 1); Grid.SetRow(buttons, 2); Grid.SetRow(routing, 3);
        var border = new Border
        {
            Background = Panel, BorderBrush = Line, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 0, 4, 4), Child = layout, VerticalAlignment = VerticalAlignment.Stretch
        };
        // A single strip or a wide window has space for a second column next to the controls.
        border.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 412;
            var compact = e.NewSize.Width < 164;
            layout.ColumnDefinitions[1].Width = wide ? new GridLength(.95, GridUnitType.Star) : new GridLength(0);
            layout.Margin = wide ? new Thickness(20) : compact ? new Thickness(4, 10, 4, 11) : new Thickness(10, 10, 10, 11);
            Grid.SetColumn(console, wide ? 1 : 0); Grid.SetRow(console, wide ? 0 : 1); Grid.SetRowSpan(console, wide ? 2 : 1);
            Grid.SetColumn(buttons, wide ? 1 : 0); Grid.SetRow(routing, wide ? 1 : 3);
            console.Margin = wide ? new Thickness(18, 0, 0, 0) : new Thickness(0, 8, 0, 0);
            buttons.Margin = new Thickness(wide ? 18 : 0, 9, 0, 0);
        };
        border.PreviewMouseDown += (_, _) => SelectChannel(id); border.GotKeyboardFocus += (_, _) => SelectChannel(id);
        _stripBorders[id] = border; return border;
    }

    private static TextBox ChannelName(string text) => new()
    {
        Text = text, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontWeight = FontWeights.SemiBold,
        Padding = new Thickness(1, 2, 0, 2), FontSize = 15, ToolTip = "单击编辑通道名称", VerticalContentAlignment = VerticalAlignment.Center
    };

    private static Border Badge(string label, Brush color)
    {
        var caption = Text(label, 12, color, FontWeights.Bold); caption.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Child = caption, Background = new SolidColorBrush(((SolidColorBrush)color).Color) { Opacity = .12 },
            CornerRadius = new CornerRadius(5), MinWidth = 32, Padding = new Thickness(5, 4, 5, 4), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    }

    private static UIElement StripHeading(int index, TextBox name)
    {
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 9), Height = 30 };
        heading.Children.Add(Badge($"{index + 1:00}", Teal)); heading.Children.Add(name); return heading;
    }

    private void AddAuxiliaryRow(StackPanel tools, UIElement controls)
    {
        var row = new Border { Child = controls, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(0, 5, 0, 0) };
        row.Visibility = _auxToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _auxRows.Add(row); tools.Children.Add(row);
    }

    private sealed record BusKindOption(bool IsVirtual, string Name) { public override string ToString() => Name; }
    private UIElement OutputBusHeading(OutputBus bus, TextBox name)
    {
        var id = bus.Id; var row = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
        var address = Badge(OutputBusAddressing.GetAddress(_configuration, bus), OutputBusAddressing.IsVirtual(_configuration, bus) ? Studio.Violet : Amber);
        address.ToolTip = BusDescription(id); var title = new DockPanel { Height = 30 }; title.Children.Add(address); title.Children.Add(name); row.Children.Add(title);
        var choices = new[] { new BusKindOption(false, "A 硬件"), new BusKindOption(true, "B 虚拟") };
        var kind = new ComboBox { ItemsSource = choices, SelectedItem = choices.First(choice => choice.IsVirtual == OutputBusAddressing.IsVirtual(_configuration, bus)), MinHeight = 30, FontSize = 12, Margin = new Thickness(0, 7, 0, 0), Tag = "strip", Padding = new Thickness(10, 3, 2, 3), ToolTip = "A：发送到绑定的硬件播放设备。B：Bn 对应“虚拟总线 n”，供会议或录音应用接收。切换类别会清除旧设备绑定；网络 / ASIO 软件链路不创建 Windows 录音设备。更改后自动应用，音频可能短暂重连。" };
        kind.SelectionChanged += (_, _) =>
        {
            if (_rebuilding || kind.SelectedItem is not BusKindOption choice) return;
            try { OutputBusAddressing.AssignKind(_configuration, Output(id), choice.IsVirtual); ConfigurationChanged(); }
            catch (Exception ex) { ShowNotice(ex.Message, true); }
            Dispatcher.BeginInvoke(new Action(() => { if (_closing) return; RebuildMixer(); RefreshBusDependentWorkspaces(); }));
        };
        _topologyControls.Add(kind); row.Children.Add(kind);
        return row;
    }
    private static TextBlock SectionLabel(string text) { var label = Text(text, 11, Muted, FontWeights.Medium); return label; }
    private UIElement ProcessorAccess(string id, Func<ChannelProcessing> get)
    {
        var grid = new UniformGrid { Columns = 2 };
        var effects = Studio.ActionButton("effects", "音效", "调节此通道的音效");
        var format = Studio.ActionButton("format", "格式", "设置此设备的采样率、位深、缓冲和工作模式");
        effects.Click += (_, _) => ShowChannelEffects(id); format.Click += (_, _) => ShowDeviceSettingsForChannel(id);
        effects.Margin = new Thickness(0, 0, 3, 0); format.Margin = new Thickness(3, 0, 0, 0);
        foreach (var button in new[] { effects, format })
        {
            button.Padding = new Thickness(2, 4, 2, 4); button.Foreground = Muted; button.BorderThickness = new Thickness(0); grid.Children.Add(button);
        }
        void Refresh()
        {
            var p = get();
            bool on = p.Equalizer.Enabled || p.Compressor.Enabled || p.Gate.Enabled || p.DeEsser.Enabled || p.NoiseReduction.Enabled ||
                p.Chorus.Enabled || p.Pitch.Enabled || p.Multiband.Enabled || p.Spatial.Enabled;
            effects.Foreground = on ? Teal : Muted; effects.Background = on ? Studio.Active : Studio.Raised;
        }
        Refresh(); _controlRefreshers.Add(Refresh); return grid;
    }
    private UIElement Knob(string label, double min, double max, Func<float> read, Action<float> write, double reset, string unit, string format)
    {
        var knob = new RotaryKnob { Minimum = min, Maximum = max, Value = read(), DefaultValue = reset, Label = label, Unit = unit, DisplayFormat = format, MaxWidth = 72, Height = 78, HorizontalAlignment = HorizontalAlignment.Center };
        knob.ValueChanged += (_, args) => { if (!_rebuilding) { write((float)args.NewValue); ConfigurationChanged(); } }; _controlRefreshers.Add(() => knob.Value = read()); return knob;
    }
    private UIElement FaderMeter(string id, Func<float> read, Action<float> write)
    {
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 160, MaxHeight = 580 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(83) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(49) });
        var fader = new ConsoleFader { Value = read(), MinHeight = 160, Width = 83, HorizontalAlignment = HorizontalAlignment.Center }; fader.ValueChanged += (_, args) => { if (!_rebuilding) { write((float)args.NewValue); ConfigurationChanged(); } }; _controlRefreshers.Add(() => fader.Value = read()); grid.Children.Add(fader);
        var meter = new LedMeter { MinHeight = 160, Width = 49, VerticalAlignment = VerticalAlignment.Stretch }; _meters[id] = meter; Grid.SetColumn(meter, 1); grid.Children.Add(meter); return grid;
    }
    private ToggleButton StateToggle(string text, Func<bool> read, Action<bool> write)
    {
        var toggle = Toggle(text, read()); toggle.Checked += (_, _) => { if (!_rebuilding) { write(true); ConfigurationChanged(); } }; toggle.Unchecked += (_, _) => { if (!_rebuilding) { write(false); ConfigurationChanged(); } }; _controlRefreshers.Add(() => toggle.IsChecked = read()); return toggle;
    }
    private ToggleButton MakeSendToggle(string inputId, string outputId, string label, bool enabled)
    {
        var toggle = Toggle(label, enabled); toggle.Tag = label.StartsWith('B') ? "virtual" : "hardware"; toggle.ToolTip = $"{Input(inputId).Name} → {BusDescription(outputId)}";
        toggle.ToolTipOpening += (_, _) => toggle.ToolTip = $"{Input(inputId).Name} → {BusDescription(outputId)}";
        void Change(bool value) { if (_rebuilding) return; Route(inputId, outputId).Enabled = value; SynchronizeSends(); ConfigurationChanged(); }
        toggle.Checked += (_, _) => Change(true); toggle.Unchecked += (_, _) => Change(false); _sendToggles.Add((toggle, inputId, outputId)); return toggle;
    }
    private void BuildRoutingMatrix()
    {
        _routingGrid.Children.Clear(); _routingGrid.ColumnDefinitions.Clear(); _routingGrid.RowDefinitions.Clear(); _routingInputLabels.Clear();
        _routingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) }); _routingGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        for (int column = 0; column < _configuration.Outputs.Count; column++) { _routingGrid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 118 }); var output = _configuration.Outputs[column]; var outputId = output.Id; var heading = Text(OutputBusAddressing.GetAddress(_configuration, output), 13, OutputBusAddressing.IsVirtual(_configuration, output) ? Studio.Violet : Amber, FontWeights.SemiBold); heading.ToolTip = BusDescription(outputId); heading.ToolTipOpening += (_, _) => heading.ToolTip = BusDescription(outputId); heading.HorizontalAlignment = HorizontalAlignment.Center; Grid.SetColumn(heading, column + 1); _routingGrid.Children.Add(heading); }
        for (int row = 0; row < _configuration.Inputs.Count; row++)
        {
            var inputId = _configuration.Inputs[row].Id; _routingGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(50) }); var label = Text(Input(inputId).Name, 13, Studio.Ink, FontWeights.Medium); label.TextTrimming = TextTrimming.CharacterEllipsis; Grid.SetRow(label, row + 1); _routingGrid.Children.Add(label); _routingInputLabels[inputId] = label;
            for (int column = 0; column < _configuration.Outputs.Count; column++)
            {
                var outputId = _configuration.Outputs[column].Id; var cell = new Grid { Margin = new Thickness(5, 6, 5, 6) }; cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.78, GridUnitType.Star) }); cell.ColumnDefinitions.Add(new ColumnDefinition());
                var send = MakeSendToggle(inputId, outputId, OutputBusAddressing.GetAddress(_configuration, Output(outputId)), Route(inputId, outputId).Enabled); cell.Children.Add(send);
                var gain = new TextBox { Text = Route(inputId, outputId).GainDb.ToString("0.#", CultureInfo.InvariantCulture), FontFamily = new FontFamily("Consolas"), FontSize = 13, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(3, 0, 0, 0), ToolTip = "发送增益 dB（−60 至 +12）。回车应用，上下键微调。" };
                void Apply() { if (_rebuilding) return; var route = _configuration.Routes.FirstOrDefault(item => item.InputId == inputId && item.OutputId == outputId); if (route is null) return; if (float.TryParse(gain.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) && value is >= -60 and <= 12) { route.GainDb = value; ConfigurationChanged(); } else gain.Text = route.GainDb.ToString("0.#", CultureInfo.InvariantCulture); }
                System.Windows.Automation.AutomationProperties.SetName(gain, $"{Input(inputId).Name} 至 {send.Content} 增益 dB");
                gain.LostKeyboardFocus += (_, _) => Apply();
                gain.KeyDown += (_, args) =>
                {
                    if (args.Key == Key.Enter) { Apply(); args.Handled = true; }
                    else if (args.Key is Key.Up or Key.Down && float.TryParse(gain.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
                    {
                        gain.Text = Math.Clamp(db + (args.Key == Key.Up ? .5f : -.5f), -60, 12).ToString("0.#", CultureInfo.InvariantCulture);
                        Apply(); args.Handled = true;
                    }
                };
                _controlRefreshers.Add(() => gain.Text = Route(inputId, outputId).GainDb.ToString("0.#", CultureInfo.InvariantCulture));
                Grid.SetColumn(gain, 1); cell.Children.Add(gain); Grid.SetColumn(cell, column + 1); Grid.SetRow(cell, row + 1); _routingGrid.Children.Add(cell);
            }
        }
    }
    private string BusDescription(string id)
    {
        var output = Output(id); var address = OutputBusAddressing.GetAddress(_configuration, output);
        bool virtualBus = OutputBusAddressing.IsVirtual(_configuration, output);
        var destination = output.DeviceId switch { null when virtualBus => $"自动：虚拟总线 {address[1..]}（端点未连接时不可用）", null => "内部总线（无设备输出）", "external" => "网络 / ASIO 软件链路（非 Windows 录音设备）", "default" => "系统默认播放设备", _ => _devices.FirstOrDefault(device => device.Id == output.DeviceId) is { } device ? VirtualDeviceNaming.GetDisplayName(device.Name) : "设备未连接：" + output.DeviceId };
        var kind = virtualBus ? $"B：{address} 对应“虚拟总线 {address[1..]}”，供其他应用接收" : "A：硬件输出，发送到此总线绑定的播放设备";
        return $"{address} · {output.Name}\n{kind}\n目标：{destination}";
    }
}
