using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Auralis.Core;
using Auralis.App.Controls;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private const float SignalThreshold = .0005011872f; // −66 dBFS

    private sealed class TopologyPage : DockPanel
    {
        public Action<EngineStatus> UpdateMeters { get; set; } = _ => { };
        public Action<bool> SetLive { get; set; } = _ => { };
        public int ActiveCount { get; set; }
        public bool IsLive { get; set; }
    }

    private sealed class SignalNode(Border card, Button navigation, Brush accent, TextBlock peak, SignalLevelMeter bar,
        TextBlock endpoint, Button appButton, StackPanel apps, TextBlock detail, string channelName,
        string fallback, string summary, bool muted, bool input)
    {
        public Border Card => card;
        public bool IsInput => input;
        public Brush Accent => accent;
        public Button AppsButton => appButton;
        public StackPanel Apps => apps;
        public string? SessionSummary { get; set; }
        public float Level { get; private set; }
        public bool Active { get; private set; }
        public IReadOnlyList<float>? Send { get; private set; }
        private readonly Brush _activeFill = ActiveFill(accent);
        private static readonly Brush MutedFill = Studio.ColorOf("#4C2E38"), MutedEdge = Studio.ColorOf("#FF868C");
        private DeviceStreamStatus? _lastStream;
        private int _lastDb = int.MinValue;
        private long _heldUntil;
        private bool _emphasis, _dimmed;

        public void SetFocus(bool emphasis, bool dimmed)
        {
            _emphasis = emphasis; _dimmed = dimmed;
            Paint();
        }

        private void Paint()
        {
            card.Background = muted ? MutedFill : Active ? _activeFill : Studio.Surface;
            card.BorderBrush = muted ? MutedEdge : Active || _emphasis ? accent : Line;
            card.Opacity = _dimmed ? .36 : 1;
        }

        private static Brush ActiveFill(Brush accent)
        {
            var color = ((SolidColorBrush)accent).Color;
            var fill = new SolidColorBrush(Color.FromRgb((byte)(18 + color.R * .15),
                (byte)(24 + color.G * .15), (byte)(32 + color.B * .15)));
            fill.Freeze();
            return fill;
        }

        public void Update(MeterReading? reading, DeviceStreamStatus? stream)
        {
            Send = reading?.SendPeaks;
            Level = 0;
            if (!muted && reading is not null)
            {
                // Input activity belongs to the processed outlet, not the raw capture.
                if (input) Level = Maximum(Send);
                else Level = Math.Max(Maximum(reading.ChannelPeaks), Math.Max(Safe(reading.PeakLeft), Safe(reading.PeakRight)));
            }
            long now = Environment.TickCount64;
            if (reading is null || muted) _heldUntil = 0;
            else if (Level >= SignalThreshold) _heldUntil = now + 160;
            Active = _heldUntil > now;
            Paint();
            int db = Level > 0 ? (int)Math.Round(20 * Math.Log10(Level)) : -100;
            if (db != _lastDb)
            {
                _lastDb = db;
                peak.Text = muted ? "静音" : db < -66 ? "−∞" : $"{db} dB";
                peak.Foreground = muted || db >= 0 ? MutedEdge : db >= -9 ? Amber : db < -66 ? Muted : accent;
            }
            bar.Update(Level);
            if (Equals(stream, _lastStream)) return;
            _lastStream = stream;
            endpoint.Text = stream?.DeviceName is { Length: > 0 } name ? EndpointCaption(name, channelName) : fallback;
            detail.Text = stream is null ? summary : !stream.IsActive ? "设备未连接" :
                $"{stream.SampleRate / 1000d:0.#} kHz  ·  {stream.Channels} ch  ·  {stream.LatencyMs:0.#} ms";
            navigation.ToolTip = $"{summary}\n{endpoint.Text}\n{detail.Text}\n单击定位到混音台";
        }

        private static float Safe(float value) => float.IsFinite(value) ? Math.Max(0, value) : 0;
        private static float Maximum(IReadOnlyList<float>? values)
        {
            float peak = 0;
            if (values != null) for (int i = 0; i < values.Count; i++) peak = Math.Max(peak, Safe(values[i]));
            return peak;
        }
    }

    private static string EndpointCaption(string endpoint, string channelName)
    {
        if (!VirtualDeviceNaming.TryParse(endpoint, out var role, out var number)) return endpoint;
        string display = VirtualDeviceNaming.GetName(role, number);
        int split = endpoint.LastIndexOf(" (", StringComparison.Ordinal);
        if (split > 0 && endpoint[..split] is not ("播放" or "录音" or "SinkDescription Sample") &&
            endpoint[..split] != display)
            return channelName == display ? endpoint[..split] : $"{endpoint[..split]}  /  {display}";
        if (channelName != display) return display;
        return role == VirtualDeviceRole.Input ? "Windows 播放端点" : "Windows 录音端点";
    }

    private UIElement BuildTopology()
    {
        var page = new TopologyPage { Tag = "topology", Margin = new Thickness(22, 14, 22, 14) };
        var nodes = new Dictionary<string, SignalNode>();
        var sources = new Dictionary<string, string>();
        var inputs = _configuration.Inputs;
        var outputs = _configuration.Outputs;
        var solo = inputs.Any(i => i.Solo);
        bool Silent(InputChannel i) => i.Muted || (solo && !i.Solo);
        string Address(OutputBus o) => OutputBusAddressing.GetAddress(_configuration, o);
        var graph = new RouteBranches(inputs.Count, outputs.Select(Address).ToArray());
        var count = Mono("", 14, Teal);
        var header = Studio.PageHeader("信号拓扑", "全部连接常驻显示；悬停追踪一路，点击通道定位混音台，展开应用查看发声来源。", count);
        header.Margin = new Thickness(0, 0, 0, 10);
        page.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var key = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (text, color) in new[] { ("● 活跃", Teal), ("━ 上游静音", Studio.ColorOf("#FF868C")), ("━ 已连接 · 空闲", Studio.Soft) })
        {
            var item = Studio.Label(text, 11.5, color);
            item.Margin = new Thickness(10, 0, 0, 0);
            key.Children.Add(item);
        }
        key.ToolTip = "连线按上游处理后发送峰值、路由增益和声道映射估算，阈值 −66 dBFS；不包含效果返回或相位抵消。卡片独立显示本节点出口状态。应用发声状态为 Windows 会话峰值抽样。";
        DockPanel.SetDock(key, Dock.Right);
        footer.Children.Add(key);
        var status = Studio.Label("", 12, Studio.Soft);
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        footer.Children.Add(status);
        page.Children.Add(footer);

        var board = new Grid { MinWidth = 715, MinHeight = Math.Max(350, Math.Max(inputs.Count, outputs.Count) * 60 + 32) };
        board.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 223, MaxWidth = 350 });
        board.ColumnDefinitions.Add(new() { Width = new GridLength(1.36, GridUnitType.Star), MinWidth = 260 });
        board.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 223, MaxWidth = 350 });
        board.RowDefinitions.Add(new() { Height = new GridLength(32) });
        board.RowDefinitions.Add(new());
        var mode = Studio.Label("", 12, Studio.Soft, true);
        mode.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(mode, 1);
        board.Children.Add(mode);
        var dots = new DrawingBrush(new GeometryDrawing(Studio.Edge, null, new EllipseGeometry(new Point(0, 0), .85, .85)))
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 18, 18),
            Stretch = Stretch.None, Opacity = .55
        };
        dots.Freeze();
        var grid = new Border { Background = dots, IsHitTestVisible = false, Margin = new Thickness(8, 0, 8, 0) };
        Grid.SetColumn(grid, 1);
        Grid.SetRow(grid, 1);
        board.Children.Add(grid);
        Grid.SetRow(graph, 1);
        Grid.SetColumn(graph, 1);
        board.Children.Add(graph);
        var scroll = Scroll(board);
        scroll.VerticalContentAlignment = VerticalAlignment.Stretch;
        scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        page.Children.Add(scroll);
        var left = Column(0, $"输入源   /   {inputs.Count:00}", Teal, inputs.Count);
        var right = Column(2, $"输出目标   /   {outputs.Count:00}", Amber, outputs.Count);
        for (int i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            InputDeviceRouting.TryResolveInputEndpoint(input, _devices, out var device, out _);
            if (device is { IsCapture: false }) sources[input.Id] = device.Id;
            string kind = input.DeviceId == "external" ? "播放器" : device is { IsCapture: true } ? "硬件输入" : "虚拟输入";
            var source = device is not null ? EndpointCaption(device.Name, input.Name) : (input.DeviceId == "external" ? "内部播放器" : (input.ExpectedDeviceName == input.Name ? "输入设备" : input.ExpectedDeviceName ?? "输入设备") + " · 未连接");
            Node(left, input.Id, $"{i + 1:00}", input.Name, source, kind, Teal, Silent(input), input.GainDb);
        }
        for (int j = 0; j < outputs.Count; j++)
        {
            var output = outputs[j];
            bool virtualOut = OutputBusAddressing.IsVirtual(_configuration, output);
            var device = _devices.FirstOrDefault(d => !d.IsCapture && (output.DeviceId == "default" ? d.IsDefault : d.Id == output.DeviceId));
            if (virtualOut) OutputBusRouting.TryResolveVirtualBusEndpoint(_configuration, output, _devices, out device, out _);
            string destination = output.DeviceId switch
            {
                "external" => "ASIO 软件链路",
                null when !virtualOut => "仅内部混音",
                _ => device is not null ? EndpointCaption(device.Name, output.Name) : (virtualOut ? $"Auralis Output {Address(output)[1..]} · 未连接" : "播放设备未连接")
            };
            Node(right, output.Id, Address(output), output.Name, destination, virtualOut ? "虚拟输出" : "硬件输出",
                virtualOut ? Studio.Violet : Amber, output.Muted, output.GainDb);
        }

        foreach (var route in _configuration.Routes.Where(r => r.Enabled))
        {
            var input = Input(route.InputId);
            var output = Output(route.OutputId);
            graph.Add(route, inputs.IndexOf(input), outputs.IndexOf(output), nodes[input.Id], nodes[output.Id],
                Silent(input), _configuration.ChannelsPerStrip);
        }
        graph.Prepare();
        FocusPaths(null);
        var sessions = new TopologySessions(sources, nodes);
        page.SetLive = live =>
        {
            if (page.IsLive == live) return;
            page.IsLive = live;
            graph.SetLive(live);
            sessions.SetLive(live);
            if (live) page.UpdateMeters(_engine.GetStatus());
        };
        page.Unloaded += (_, _) => page.SetLive(false);
        page.Loaded += (_, _) => { if (ReferenceEquals(page, _workspace.Content)) UpdateWorkspacePolling(); };
        page.UpdateMeters = state =>
        {
            foreach (var (id, node) in nodes)
            {
                MeterReading? meter = null;
                DeviceStreamStatus? stream = null;
                if (state.IsRunning)
                {
                    var readings = node.IsInput ? state.Inputs : state.Outputs;
                    for (int i = 0; i < readings.Count; i++)
                        if (readings[i].Id == id) { meter = readings[i]; break; }
                    if (state.Devices is { } devices)
                        for (int i = 0; i < devices.Count; i++)
                            if (devices[i].StripId == id) { stream = devices[i]; break; }
                }
                node.Update(meter, stream);
            }
            int active = graph.Refresh(state.IsRunning);
            if (page.ActiveCount == active && count.Text.Length != 0) return;
            page.ActiveCount = active;
            count.Text = $"活跃  {active:00}   /   {graph.Total:00}  已连接";
        };
        page.UpdateMeters(_engine.GetStatus());
        return page;

        UniformGrid Column(int col, string caption, Brush color, int n)
        {
            var label = Studio.Label(caption, 14, color, true);
            Grid.SetColumn(label, col);
            board.Children.Add(label);
            var stack = new UniformGrid { Columns = 1, Rows = n };
            Grid.SetColumn(stack, col);
            Grid.SetRow(stack, 1);
            board.Children.Add(stack);
            return stack;
        }

        void Node(Panel column, string id, string code, string name, string device, string kind, Brush color, bool muted, float gain)
        {
            var body = new DockPanel();
            var meter = new SignalLevelMeter { Margin = new Thickness(0, 3, 0, 0) };
            DockPanel.SetDock(meter, Dock.Bottom);
            body.Children.Add(meter);
            var line = new DockPanel();
            var tag = Badge(code, color);
            tag.Padding = new Thickness(4, 0, 4, 1);
            tag.Margin = new Thickness(0, 0, 8, 0);
            line.Children.Add(tag);
            var peak = Mono("", 11, color);
            DockPanel.SetDock(peak, Dock.Right);
            line.Children.Add(peak);
            var title = Studio.Label(name, 14, Studio.Ink, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            line.Children.Add(title);
            string summary = $"{kind}   ·   {GainText(gain)}";
            var navigate = new Button
            {
                Content = line, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(0), MinHeight = 20, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ToolTip = $"{name}   ·   {summary}\n{device}\n单击定位到混音台"
            };
            DockPanel.SetDock(navigate, Dock.Top);
            body.Children.Add(navigate);
            var detail = Studio.Label(summary, 11, Muted);
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            var info = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
            var apps = new StackPanel { Orientation = Orientation.Horizontal };
            apps.Children.Add(Studio.Label("查看应用 ▾", 11, Studio.Soft));
            var appButton = new Button
            {
                Tag = "topology-apps", Content = apps, MinHeight = 18, Padding = new Thickness(2, 0, 2, 0),
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, Margin = new Thickness(0, 0, 6, 0),
                Visibility = sources.ContainsKey(id) ? Visibility.Visible : Visibility.Collapsed,
                ToolTip = "展开此输入的全部应用会话，查看哪些应用正在发声"
            };
            info.Children.Add(appButton);
            var endpoint = Studio.Label(device, 11.5, Studio.Soft);
            endpoint.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Children.Add(endpoint);
            DockPanel.SetDock(info, Dock.Top);
            body.Children.Add(info);
            body.Children.Add(detail);
            var node = new Border
            {
                Tag = id, Child = body, MaxHeight = 112, Margin = new Thickness(0, 3, 0, 3),
                Padding = new Thickness(10, 3, 10, 3), Background = Studio.Surface, BorderBrush = Line,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Cursor = System.Windows.Input.Cursors.Hand
            };
            node.SizeChanged += (_, _) => detail.Visibility = node.ActualHeight < 76 ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(navigate, $"{code} {name} {device}，定位到混音台");
            AutomationProperties.SetName(appButton, $"{name}，查看应用会话");
            var signal = new SignalNode(node, navigate, color, peak, meter, endpoint, appButton, apps, detail,
                name, device, summary, muted, column == left);
            nodes.Add(id, signal);
            signal.SetFocus(false, false);
            node.MouseEnter += (_, _) => FocusPaths(id);
            node.MouseLeave += (_, _) => FocusPaths(null);
            node.IsKeyboardFocusWithinChanged += (_, _) => FocusPaths(node.IsKeyboardFocusWithin ? id : null);
            void Navigate()
            {
                SwitchWorkspace("console");
                SelectChannel(id);
                _stripHost.UpdateLayout();
                _stripBorders[id].BringIntoView();
            }
            navigate.Click += (_, _) => Navigate();
            node.MouseLeftButtonUp += (_, e) => { Navigate(); e.Handled = true; };
            column.Children.Add(node);
        }

        void FocusPaths(string? id)
        {
            var connected = graph.FocusChannel(id);
            foreach (var (key, node) in nodes)
            {
                node.SetFocus(connected.Contains(key), id is not null && !connected.Contains(key));
            }
            mode.Text = id != null ? "单路追踪" : "全部信号路径   →";
            status.Text = id == null ? "A  硬件输出     /     B  虚拟输出" : graph.Describe(id, _configuration);
            status.ToolTip = status.Text;
        }
    }
}
