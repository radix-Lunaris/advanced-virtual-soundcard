using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Auralis.App.Controls;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private const double InputWidth = 110, OutputWidth = 104;
    private readonly UniformGrid _sources = new();
    private readonly UniformGrid _sinks = new();
    private readonly Button _inputPage = new();
    private readonly Button _outputPage = new();
    private readonly TextBlock _sendHint = Studio.Label("", 12, Muted);
    private string? _lastInput, _lastOutput;
    private bool _showOutputs;
    private static readonly Brush OutputActive = Studio.ColorOf("#403122");

    private void BuildSignalBoard()
    {
        _stripHost.RowDefinitions.Clear();
        _stripHost.RowDefinitions.Add(new() { Height = new GridLength(31) });
        _stripHost.RowDefinitions.Add(new());
        _sources.Children.Clear();
        _sinks.Children.Clear();
        _inputPage.Content = $"输入通道    {_configuration.Inputs.Count:00}";
        _outputPage.Content = $"输出通道    {_configuration.Outputs.Count:00}";
        var summary = new DockPanel { Margin = new Thickness(5, 0, 5, 0) };
        DockPanel.SetDock(_sendHint, Dock.Right);
        summary.Children.Add(_sendHint);
        _pathLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _pathLabel.Margin = new Thickness(0, 0, 10, 0);
        summary.Children.Add(_pathLabel);
        Grid.SetRow(summary, 0);
        _stripHost.Children.Add(summary);
        foreach (var bank in new[] { _sources, _sinks })
        {
            bank.Rows = 1;
            Grid.SetRow(bank, 1);
            _stripHost.Children.Add(bank);
        }
        for (int i = 0; i < _configuration.Inputs.Count; i++)
            _sources.Children.Add(ChannelStrip(_configuration.Inputs[i].Id, $"{i + 1:00}", Teal, true));
        foreach (var bus in _configuration.Outputs)
        {
            var address = OutputBusAddressing.GetAddress(_configuration, bus);
            var accent = OutputBusAddressing.IsVirtual(_configuration, bus) ? Studio.Violet : Amber;
            _sinks.Children.Add(ChannelStrip(bus.Id, address, accent, false));
        }
    }

    private void SelectMixerPage(bool outputs)
    {
        var id = outputs
            ? _configuration.Outputs.FirstOrDefault(o => o.Id == _lastOutput)?.Id ?? _configuration.Outputs[0].Id
            : _configuration.Inputs.FirstOrDefault(i => i.Id == _lastInput)?.Id ?? _configuration.Inputs[0].Id;
        SelectChannel(id);
    }

    private void ShowMixerBank(bool outputs)
    {
        bool changed = outputs != _showOutputs;
        _showOutputs = outputs;
        if (outputs) _lastOutput = _selectedId;
        else _lastInput = _selectedId;
        _sources.Visibility = outputs ? Visibility.Collapsed : Visibility.Visible;
        _sinks.Visibility = outputs ? Visibility.Visible : Visibility.Collapsed;
        _inputPage.Background = outputs ? Brushes.Transparent : Studio.Active;
        _inputPage.Foreground = outputs ? Muted : Teal;
        _outputPage.Background = outputs ? OutputActive : Brushes.Transparent;
        _outputPage.Foreground = outputs ? Amber : Muted;
        _sendHint.Text = outputs ? "滚轮微调  ·  双击归零" : "点击编号发送  ·  右键调节增益";
        if (changed)
        {
            UpdateStripWidths();
            _stripScroll?.ScrollToLeftEnd();
            _stripBorders[_selectedId].BringIntoView();
            Studio.Reveal(outputs ? _sinks : _sources, .78, 5);
            if (_presenting) RefreshLevels(_engine.GetStatus());
        }
    }

    private Border ChannelStrip(string id, string code, Brush accent, bool source)
    {
        _accents[id] = accent;
        var body = new DockPanel { Margin = new Thickness(5, 6, 5, 5) };
        var tools = source ? InputTools(Input(id), int.Parse(code) - 1) : OutputTools(Output(id));
        DockPanel.SetDock(tools, Dock.Top);
        body.Children.Add(tools);
        UniformGrid? sends = null;
        if (source)
        {
            sends = new UniformGrid { Height = 50 };
            foreach (var bus in _configuration.Outputs) sends.Children.Add(SendPoint(id, bus.Id));
            var destinations = new DockPanel();
            var caption = Studio.Label("发送到", 10.5, Studio.Soft);
            caption.Margin = new Thickness(3, 0, 0, 3);
            DockPanel.SetDock(caption, Dock.Top);
            destinations.Children.Add(caption);
            destinations.Children.Add(sends);
            var sendArea = new Border
            {
                Tag = "send-destinations", Child = destinations, Background = Studio.Inset,
                CornerRadius = new CornerRadius(6), Padding = new Thickness(3, 4, 3, 3),
                Margin = new Thickness(0, 5, 0, 0)
            };
            DockPanel.SetDock(sendArea, Dock.Bottom);
            body.Children.Add(sendArea);
        }

        var mute = new ToggleButton { Tag = "mute", Content = "静音", ToolTip = "静音" };
        var alt = new ToggleButton { Tag = source ? "solo" : "limit", Content = source ? "独奏" : "保护", ToolTip = source ? "独奏" : "峰值保护" };
        var switches = new UniformGrid { Margin = new Thickness(0, 2, 0, 2) };
        foreach (var button in new[] { mute, alt })
        {
            button.MinHeight = 22;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(1);
            AutomationProperties.SetName(button, $"{code} {button.ToolTip}");
            switches.Children.Add(button);
        }
        // Sends stay at the foot of the strip; mute/solo sits above them at every size.
        DockPanel.SetDock(switches, Dock.Bottom);
        body.Children.Add(switches);

        var levels = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        levels.ColumnDefinitions.Add(new());
        levels.ColumnDefinitions.Add(new() { Width = new GridLength(.5, GridUnitType.Star) });
        var fader = new ConsoleFader { Accent = accent };
        AutomationProperties.SetName(fader, $"{code} 增益 dB");
        var meter = new LedMeter();
        AutomationProperties.SetName(meter, $"{code} 左右声道峰值 dBFS");
        _meters[id] = meter;
        Grid.SetColumn(meter, 1);
        levels.Children.Add(fader);
        levels.Children.Add(meter);
        body.Children.Add(new Border { Background = Studio.Inset, CornerRadius = new CornerRadius(6), Child = levels, Margin = new Thickness(0, 4, 0, 3) });

        var border = new Border
        {
            Child = body, Background = Studio.Surface, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Margin = new Thickness(2, 1, 2, 2)
        };
        _stripBorders[id] = border;
        void ArrangeStrip(double width, double height)
        {
            switches.Columns = 2;
            switches.Height = height >= 510 ? 38 : 28;
            double space = width - 14;
            if (sends != null)
            {
                int count = sends.Children.Count;
                double available = space - 4;
                sends.Columns = Math.Min(count, Math.Clamp((int)(available / 22), 3, 5));
                sends.Height = Math.Ceiling((double)count / sends.Columns) * (height >= 510 ? 32 : 26);
                foreach (ToggleButton point in sends.Children)
                    point.FontSize = available / sends.Columns >= 28 ? 13 : 10.5;
            }
            levels.Width = Math.Clamp(space, 60, 136);
        }
        ArrangeStrip(InputWidth - 4, 200);
        border.SizeChanged += (_, args) => ArrangeStrip(args.NewSize.Width, args.NewSize.Height);
        border.PreviewMouseLeftButtonDown += (_, _) => SelectChannel(id);
        border.GotKeyboardFocus += (_, _) => SelectChannel(id);
        _channelRefreshers[id] = () =>
        {
            fader.Value = source ? Input(id).GainDb : Output(id).GainDb;
            mute.IsChecked = source ? Input(id).Muted : Output(id).Muted;
            alt.IsChecked = source ? Input(id).Solo : Output(id).Limiter;
        };
        _channelRefreshers[id]();
        fader.ValueChanged += (_, e) =>
        {
            if (_rebuilding) return;
            if (source) Input(id).GainDb = (float)e.NewValue;
            else Output(id).GainDb = (float)e.NewValue;
            ConfigurationChanged();
        };
        void Change(object sender, RoutedEventArgs e)
        {
            if (_rebuilding) return;
            var value = ((ToggleButton)sender).IsChecked == true;
            if (sender == mute)
            {
                if (source) Input(id).Muted = value;
                else Output(id).Muted = value;
            }
            else if (source) Input(id).Solo = value;
            else Output(id).Limiter = value;
            ConfigurationChanged();
        }
        mute.Checked += Change;
        mute.Unchecked += Change;
        alt.Checked += Change;
        alt.Unchecked += Change;
        return border;
    }

    private ToggleButton SendPoint(string input, string output)
    {
        var address = OutputBusAddressing.GetAddress(_configuration, Output(output));
        var point = new ToggleButton
        {
            Tag = address.StartsWith('B') ? "virtual" : "hardware",
            Content = address, FontFamily = new FontFamily("Consolas"), FontSize = 10.5,
            IsChecked = Route(input, output).Enabled, Margin = new Thickness(1),
            Padding = new Thickness(0), MinHeight = 21,
            ToolTip = "切换发送，右键调节发送增益"
        };
        AutomationProperties.SetName(point, $"{Input(input).Name} 发送到 {address}");
        point.ToolTipOpening += (_, _) => point.ToolTip =
            $"{Input(input).Name} → {BusDescription(output)}\n发送增益 {GainText(Route(input, output).GainDb)} · 右键调节";
        point.MouseEnter += (_, _) => HighlightPath(input, output);
        point.MouseLeave += (_, _) => HighlightPath();
        point.GotKeyboardFocus += (_, _) => HighlightPath(input, output);
        point.LostKeyboardFocus += (_, _) => HighlightPath();
        void Change(object sender, RoutedEventArgs args)
        {
            if (_rebuilding) return;
            var target = _configuration.Routes.FirstOrDefault(r => r.InputId == input && r.OutputId == output);
            if (target is null) return;
            target.Enabled = point.IsChecked == true;
            if (point.IsMouseOver || point.IsKeyboardFocused) HighlightPath(input, output);
            else HighlightPath();
            ConfigurationChanged();
        }
        point.Checked += Change;
        point.Unchecked += Change;
        point.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            var target = Route(input, output);
            var menu = new ContextMenu { PlacementTarget = point, Placement = PlacementMode.Bottom };
            var label = Studio.Label("", 13, Studio.Ink, true);
            void Caption() => label.Text = $"{Input(input).Name} → {address}    {GainText(target.GainDb)}";
            Caption();
            var gain = new ConsoleFader { Width = 85, Height = 190, Value = target.GainDb, Accent = _accents[output] };
            gain.ValueChanged += (_, change) =>
            {
                if (!_configuration.Routes.Contains(target)) return;
                target.GainDb = (float)change.NewValue;
                Caption();
                ConfigurationChanged();
            };
            var panel = new StackPanel();
            panel.Children.Add(label);
            panel.Children.Add(gain);
            menu.Items.Add(new MenuItem { Header = panel, StaysOpenOnClick = true });
            menu.IsOpen = true;
        };
        // A non-null menu enables WPF's keyboard and mouse ContextMenuOpening event.
        point.ContextMenu = _sendMenu;
        _sendToggles.Add((point, input, output));
        return point;
    }

    private readonly ContextMenu _sendMenu = new();

    private void HighlightPath(string? input = null, string? output = null)
    {
        if (!_stripBorders.ContainsKey(_selectedId) ||
            (input != null && !_stripBorders.ContainsKey(input)) ||
            (output != null && !_stripBorders.ContainsKey(output))) return;
        var preview = input != null && output != null;
        var linked = new HashSet<string>();
        var count = 0;
        foreach (var send in _sendToggles)
        {
            bool active = send.Button.IsChecked == true;
            if (active) count++;
            var relevant = preview ? send.Input == input && send.Output == output
                : send.Input == _selectedId || send.Output == _selectedId;
            if (active && relevant)
                linked.Add(send.Input == _selectedId ? send.Output : send.Input);
            send.Button.Opacity = relevant || active ? 1 : .76;
        }
        foreach (var (key, strip) in _stripBorders)
        {
            bool selected = preview ? key == input || key == output : key == _selectedId;
            strip.BorderBrush = selected || (!preview && linked.Contains(key)) ? _accents[key] : Line;
            strip.Background = selected ? Studio.Raised : Studio.Surface;
        }
        string Address(string id) => OutputBusAddressing.GetAddress(_configuration, Output(id));
        string Paths(IEnumerable<string> names) => linked.Count == 0 ? "未连接" : string.Join("  ·  ", names);
        if (preview)
        {
            var route = Route(input!, output!);
            _pathLabel.Text = $"{Input(input!).Name}   →   {Address(output!)}  {Output(output!).Name}     {(route.Enabled ? GainText(route.GainDb) : "未连接")}";
        }
        else if (_configuration.Inputs.Any(i => i.Id == _selectedId))
            _pathLabel.Text = $"{Input(_selectedId).Name}   →   {Paths(linked.Select(Address))}";
        else
            _pathLabel.Text = $"{Address(_selectedId)}  {Output(_selectedId).Name}   ←   {Paths(linked.Select(id => Input(id).Name))}";
        _pathLabel.ToolTip = _pathLabel.Text;
        _routeCount.Text = $"已连接  {count} / {_sendToggles.Count}";
    }

    private void RefreshLevels(EngineStatus status)
    {
        if (!status.IsRunning)
        {
            foreach (var meter in _meters.Values) meter.Clear();
            return;
        }
        foreach (var reading in _showOutputs ? status.Outputs : status.Inputs)
            if (_meters.TryGetValue(reading.Id, out var meter))
                meter.Update(reading.PeakLeft, reading.PeakRight, reading.Rms);
    }
}
