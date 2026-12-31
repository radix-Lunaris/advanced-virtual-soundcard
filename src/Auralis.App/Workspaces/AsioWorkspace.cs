using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Auralis.Core;
using Auralis.Core.Asio;

namespace Auralis.App.Workspaces;

/// <summary>Owns ASIO connections; device changes run through the shared audio transition coordinator.</summary>
public sealed class AsioWorkspace : UserControl, IDisposable
{
    private const string VirtualDriverId = "{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}";
    private readonly AudioEngine _engine;
    private readonly Func<MixerConfiguration> _getConfiguration;
    private readonly Func<Func<Task>, Func<Task>?, Task> _audioTransition;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _applyTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ComboBox _driver = new() { MinWidth = 200, MaxWidth = 320 }, _buffer = new() { MinWidth = 120 }, _capture = new() { MinWidth = 110 }, _render = new() { MinWidth = 110 };
    private readonly Button _refresh = new() { Content = "刷新设备" }, _probe = new() { Content = "读取能力" }, _panel = new() { Content = "驱动面板" };
    private readonly Button _connect = new() { Content = "连接 ASIO 硬件" }, _disconnect = new() { Content = "断开连接" };
    private readonly CheckBox _master = new() { Content = "使用 ASIO 硬件作为主时钟", IsChecked = true }, _bypass = new() { Content = "全局旁路：保留干声", IsChecked = true };
    private readonly TextBlock _format = new(), _description = new(), _status = new(), _notice = new(), _capability = new(), _clock = new(), _registration = new();
    private readonly TextBlock _callbacks = new(), _processed = new(), _captureQueue = new(), _renderQueue = new(), _xruns = new(), _roundTrip = new(), _insertStatus = new();
    private readonly TextBlock _flowSource = new(), _flowCenter = new(), _flowDestination = new(), _flowDetail = new();
    private readonly StackPanel _hardware = new(), _insert = new();
    private readonly UniformGrid _strips = new() { Columns = 2 };
    private readonly DataGrid _mapping = new(), _channels = new();
    private readonly Dictionary<string, CheckBox> _stripChoices = new(StringComparer.Ordinal);
    private readonly Dictionary<AsioRoutingMode, ToggleButton> _modeButtons = [];
    private readonly TextBox _registrationCommand = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 38 };
    private AsioRoutingMode _mode;
    private AsioDriverCapabilities? _capabilities;
    private string? _probedDriverId;
    private AsioHostSession? _session;
    private AsioBridge? _bridge;
    private AsioAudioRouter? _router;
    private MixerConfiguration? _connectedConfiguration;
    private ConnectionSettings? _connectionSettings;
    private bool _busy, _updating, _disposed;
    private static readonly Brush Quiet = Paint("#A5B1C2"), Teal = Paint("#64E2C4"), Line = Paint("#303A48"), Panel = Paint("#1A2029"), Warning = Paint("#E1B775");

    public AsioWorkspace(AudioEngine engine, Func<MixerConfiguration> getConfiguration, Func<Func<Task>, Func<Task>?, Task> audioTransition)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _getConfiguration = getConfiguration ?? throw new ArgumentNullException(nameof(getConfiguration));
        _audioTransition = audioTransition ?? throw new ArgumentNullException(nameof(audioTransition));
        Background = Paint("#10141B"); Foreground = Paint("#EDF2F8");
        Content = Build();
        _driver.SelectionChanged += (_, _) => { if (!_updating) { _capabilities = null; _probedDriverId = null; _channels.ItemsSource = null; Refresh(); QueueConnectionChange(); } };
        _capture.SelectionChanged += (_, _) => { if (!_updating) { UpdateMapping(); QueueConnectionChange(); } };
        _render.SelectionChanged += (_, _) => { if (!_updating) { UpdateMapping(); QueueConnectionChange(); } };
        _master.Click += (_, _) => QueueConnectionChange();
        _refresh.Click += (_, _) => RefreshDrivers();
        _probe.Click += async (_, _) => await Guard(ProbeAsync);
        _panel.Click += async (_, _) => await Guard(OpenPanelAsync);
        _connect.Click += async (_, _) => await Guard(ConnectAsync);
        _disconnect.Click += async (_, _) => await Guard(DisconnectAsync);
        _bypass.Click += (_, _) => { if (_router is not null) _router.Bypassed = _bypass.IsChecked == true; RefreshStatus(); };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher);
        _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _applyTimer.Tick += async (_, _) => { _applyTimer.Stop(); await Guard(ConnectAsync); };
        Loaded += (_, _) => { if (!_disposed) { Refresh(); _timer.Start(); } };
        Unloaded += (_, _) => _timer.Stop();
        RefreshDrivers(); SetMode(AsioRoutingMode.HardwareIo);
    }

    private UIElement Build()
    {
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 18) };
        _format.Foreground = Quiet; _format.FontSize = 12;
        root.Children.Add(Studio.PageHeader("ASIO", action: _format));

        var modes = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var item in new[] { (AsioRoutingMode.HardwareIo, "硬件 I/O"), (AsioRoutingMode.VirtualLoopback, "DAW 回环"), (AsioRoutingMode.Insert, "外部 Insert") })
        {
            var button = new ToggleButton { Content = item.Item2, MinWidth = 126, Margin = new Thickness(0, 0, 8, 4), HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => SetMode(item.Item1); _modeButtons[item.Item1] = button; modes.Children.Add(button);
        }
        root.Children.Add(modes); _description.Foreground = Quiet; _description.TextWrapping = TextWrapping.Wrap; _description.MaxWidth = 1050; _description.HorizontalAlignment = HorizontalAlignment.Left; root.Children.Add(_description);

        var flow = new Grid();
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(1.4, GridUnitType.Star), GridLength.Auto, new GridLength(1, GridUnitType.Star) }) flow.ColumnDefinitions.Add(new() { Width = width });
        foreach (var item in new[] { (_flowSource, 0), (_flowCenter, 2), (_flowDestination, 4) }) { item.Item1.FontSize = 14; item.Item1.VerticalAlignment = VerticalAlignment.Center; item.Item1.Padding = new Thickness(6, 12, 6, 12); item.Item1.TextAlignment = TextAlignment.Center; item.Item1.TextWrapping = TextWrapping.Wrap; Grid.SetColumn(item.Item1, item.Item2); flow.Children.Add(item.Item1); }
        _flowCenter.Foreground = Teal;
        foreach (int column in new[] { 1, 3 }) { var arrow = Text("→", 21, null, Quiet); arrow.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(arrow, column); flow.Children.Add(arrow); }
        var path = Studio.Card(flow, 4); path.Margin = new Thickness(0, 12, 0, 4); root.Children.Add(path); _flowDetail.FontSize = 12; _flowDetail.Foreground = Quiet; _flowDetail.TextWrapping = TextWrapping.Wrap; _flowDetail.Margin = new Thickness(0, 5, 0, 20); root.Children.Add(_flowDetail);

        var connection = new StackPanel(); root.Children.Add(Studio.Card(connection, 14));
        var devices = new WrapPanel(); devices.Children.Add(Field("已安装的 x64 ASIO 驱动", _driver));
        foreach (var button in new[] { _refresh, _probe, _panel }) { button.Margin = new Thickness(0, 22, 8, 0); button.MinHeight = 32; devices.Children.Add(button); }
        _hardware.Children.Add(devices); _capability.Foreground = Quiet; _capability.Margin = new Thickness(0, 10, 0, 14); _capability.TextWrapping = TextWrapping.Wrap; _hardware.Children.Add(_capability); connection.Children.Add(_hardware);

        var settings = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var bufferText = new FrameworkElementFactory(typeof(TextBlock)); bufferText.SetBinding(TextBlock.TextProperty, new Binding { StringFormat = "{0} samples" }); _buffer.ItemTemplate = new DataTemplate { VisualTree = bufferText };
        _buffer.SelectionChanged += (_, _) => { UpdateBufferReadout(); if (!_updating) QueueConnectionChange(); };
        settings.Children.Add(Field("ASIO Buffer Size", _buffer)); settings.Children.Add(Field("送入调音台 / 声道", _capture)); settings.Children.Add(Field("调音台送出 / 声道", _render));
        _master.Margin = new Thickness(5, 24, 0, 0); _master.VerticalAlignment = VerticalAlignment.Center; settings.Children.Add(_master); connection.Children.Add(settings);
        _clock.FontSize = 12; _clock.Foreground = Quiet; _clock.TextWrapping = TextWrapping.Wrap; _clock.Margin = new Thickness(0, 0, 0, 16); connection.Children.Add(_clock);
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _connect.Background = Teal; _connect.Foreground = Paint("#0B211B"); _connect.FontWeight = FontWeights.SemiBold; _connect.MinHeight = 35; _connect.MinWidth = 150;
        _disconnect.Margin = new Thickness(8, 0, 0, 0); _disconnect.MinHeight = 35; actions.Children.Add(_connect); actions.Children.Add(_disconnect); connection.Children.Add(actions);
        _status.FontSize = 14; _status.Foreground = Teal; _status.TextWrapping = TextWrapping.Wrap; _status.Margin = new Thickness(0, 5, 0, 4); connection.Children.Add(_status);
        _notice.Foreground = Warning; _notice.TextWrapping = TextWrapping.Wrap; _notice.Margin = new Thickness(0, 0, 0, 10); connection.Children.Add(_notice);

        _insert.Children.Add(Section("Insert 返回选择"));
        _bypass.Margin = new Thickness(0, 0, 0, 8); _insert.Children.Add(_bypass);
        _insert.Children.Add(Text("准备连接时全部保留干声。连接 DAW 并配置同号发送 / 返回后，选择通道，再关闭全局旁路。返回不完整或 DAW 停止时自动保留干声。", 12, null, Quiet));
        _strips.Margin = new Thickness(0, 10, 0, 8); _insert.Children.Add(_strips); _insertStatus.Foreground = Quiet; _insertStatus.Margin = new Thickness(0, 0, 0, 16); _insert.Children.Add(_insertStatus); root.Children.Add(_insert);

        root.Children.Add(Section("传输监测"));
        var metrics = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 5) };
        metrics.Children.Add(Metric("ASIO 回调 / 次", _callbacks)); metrics.Children.Add(Metric("采样位置 / samples/ch", _processed)); metrics.Children.Add(Metric("缓冲路径估算 / ms", _roundTrip));
        metrics.Children.Add(Metric("输入队列 / samples/ch", _captureQueue)); metrics.Children.Add(Metric("输出队列 / samples/ch", _renderQueue)); metrics.Children.Add(Metric("欠载 / 溢出 / samples/ch", _xruns)); root.Children.Add(metrics);
        metrics.ToolTip = "samples/ch 为每声道采样点数；欠载与溢出累计缺失或丢弃的采样点数，并非发生次数。路径估算包含 ASIO 双缓冲、一个引擎缓冲与当前双向队列，未计入转换器、DAW 插件及设备额外延迟；未经回环实测，不能视为设备 Round-trip Latency。";
        root.Children.Add(Section("声道对应")); ConfigureTable(_mapping, 330);
        _mapping.Columns.Add(Column("信号方向", "Direction", 128)); _mapping.Columns.Add(Column("调音台目标", "Target", 150)); _mapping.Columns.Add(Column("ASIO 声道", "Channels", 104)); _mapping.Columns.Add(Column("分配", "Detail", 164)); root.Children.Add(_mapping);

        ConfigureTable(_channels, 240); _channels.Columns.Add(Column("方向", "Direction", 90)); _channels.Columns.Add(Column("序号", "Index", 65)); _channels.Columns.Add(Column("驱动声道名称", "Name", 260)); _channels.Columns.Add(Column("PCM 格式", "Format", 180));
        root.Children.Add(new Expander { Header = "驱动报告的硬件声道", Content = _channels, Margin = new Thickness(0, 16, 0, 0), Foreground = Quiet });
        var registration = new StackPanel(); _registration.TextWrapping = TextWrapping.Wrap; _registration.Foreground = Quiet; _registration.Margin = new Thickness(0, 8, 0, 8); registration.Children.Add(_registration);
        registration.Children.Add(Text("DAW 通过已注册的 Auralis Virtual Audio 驱动连接。需要时，在管理员 PowerShell 中执行下列注册命令，然后重新打开 DAW。", 12, null, Quiet));
        _registrationCommand.Margin = new Thickness(0, 8, 0, 8); registration.Children.Add(_registrationCommand);
        var copy = new Button { Content = "复制注册命令", HorizontalAlignment = HorizontalAlignment.Left }; copy.Click += (_, _) => { try { Clipboard.SetText(_registrationCommand.Text); _notice.Text = "注册命令已复制。请在管理员 PowerShell 中手动执行。"; } catch (Exception error) { ShowError(error); } }; registration.Children.Add(copy);
        root.Children.Add(new Expander { Header = "DAW 虚拟驱动注册说明", Content = registration, Margin = new Thickness(0, 16, 0, 8), Foreground = Quiet });
        return new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    public void Refresh()
    {
        if (_disposed) return;
        var configuration = _getConfiguration(); _format.Text = $"{(_bridge?.SampleRate ?? configuration.SampleRate) / 1000.0:0.###} kHz   /   内部 Float32   /   每条 {(_connectedConfiguration?.ChannelsPerStrip ?? configuration.ChannelsPerStrip)} 声道";
        _updating = true;
        try
        {
            int preferred = _buffer.SelectedItem is int selected ? selected : configuration.BlockSize;
            var sizes = _mode == AsioRoutingMode.HardwareIo && _capabilities is not null ? ValidBuffers(_capabilities).ToArray() : new[] { 128, 256, 512, 1024, 2048, 4096 };
            _buffer.ItemsSource = sizes; _buffer.SelectedItem = sizes.Contains(preferred) ? preferred : sizes.Contains(configuration.BlockSize) ? configuration.BlockSize : sizes.FirstOrDefault();
            int inputs = configuration.Inputs.Count * configuration.ChannelsPerStrip, outputs = configuration.Outputs.Count * configuration.ChannelsPerStrip;
            int maxCapture = _mode == AsioRoutingMode.HardwareIo ? Math.Min(inputs, _capabilities?.InputChannels ?? inputs) : inputs;
            int maxRender = _mode == AsioRoutingMode.Insert ? inputs : _mode == AsioRoutingMode.HardwareIo ? Math.Min(outputs, _capabilities?.OutputChannels ?? outputs) : outputs;
            int capture = _capture.SelectedItem is int currentCapture ? Math.Min(currentCapture, maxCapture) : maxCapture;
            int render = _render.SelectedItem is int currentRender ? Math.Min(currentRender, maxRender) : maxRender;
            _capture.ItemsSource = Enumerable.Range(0, maxCapture + 1).ToArray(); _capture.SelectedItem = _mode == AsioRoutingMode.HardwareIo ? capture : inputs;
            _render.ItemsSource = Enumerable.Range(0, maxRender + 1).ToArray(); _render.SelectedItem = _mode == AsioRoutingMode.HardwareIo ? render : maxRender;
            if (_bridge is null) RebuildInsertStrips(configuration);
        }
        finally { _updating = false; }
        _capability.Text = _capabilities is null ? "读取驱动能力后选择可用声道与 Buffer Size。Sample Rate 跟随混音引擎的全局设置。" : $"{_capabilities.Name}    输入 {_capabilities.InputChannels} / 输出 {_capabilities.OutputChannels}    当前 {_capabilities.SampleRate / 1000.0:0.###} kHz\n驱动报告 Input Latency：{SamplesWithTime(_capabilities.InputLatencyFrames, _capabilities.SampleRate)}；Output Latency：{SamplesWithTime(_capabilities.OutputLatencyFrames, _capabilities.SampleRate)}";
        UpdateBufferReadout(); UpdateMapping(); RefreshStatus();
    }

    /// <summary>Call before starting the shared engine; a connected route owns its original format and channel layout.</summary>
    public void ValidateConfigurationForEngineStart()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bridge is null) return;
        if (!ConnectionMatchesConfiguration()) throw new InvalidOperationException("ASIO 连接尚未采用新的音频格式。");
        if (_mode == AsioRoutingMode.HardwareIo)
        {
            var status = _bridge.GetStatus();
            if (!status.NativeProcessAlive || status.NativeState != AsioNativeState.Running)
                throw new InvalidOperationException("ASIO 硬件传输未运行，请重新连接设备。");
        }
    }

    private bool ConnectionMatchesConfiguration()
    {
        if (_connectedConfiguration is null) return true;
        var current = _getConfiguration(); var connected = _connectedConfiguration;
        return current.SampleRate == connected.SampleRate && current.BlockSize == connected.BlockSize && current.ChannelsPerStrip == connected.ChannelsPerStrip &&
            current.Inputs.Select(item => item.Id).SequenceEqual(connected.Inputs.Select(item => item.Id)) &&
            current.Outputs.Select(item => item.Id).SequenceEqual(connected.Outputs.Select(item => item.Id));
    }

    private void SetMode(AsioRoutingMode mode)
    {
        if (_busy) { foreach (var item in _modeButtons) item.Value.IsChecked = item.Key == _mode; return; }
        SetModeControls(mode);
        QueueConnectionChange();
    }

    private void SetModeControls(AsioRoutingMode mode)
    {
        _mode = mode; foreach (var item in _modeButtons) item.Value.IsChecked = item.Key == mode;
        _hardware.Visibility = mode == AsioRoutingMode.HardwareIo ? Visibility.Visible : Visibility.Collapsed;
        _insert.Visibility = mode == AsioRoutingMode.Insert ? Visibility.Visible : Visibility.Collapsed;
        _master.Visibility = mode == AsioRoutingMode.HardwareIo ? Visibility.Visible : Visibility.Collapsed;
        (_flowSource.Text, _flowCenter.Text, _flowDestination.Text, _description.Text) = mode switch
        {
            AsioRoutingMode.HardwareIo => ("ASIO 硬件输入", "调音台输入与输出总线", "ASIO 硬件输出", "通过设备厂商的 ASIO 驱动访问硬件。物理输出走 ASIO 时绕过 Windows 共享混音；每个输入和输出按连续声道分配。"),
            AsioRoutingMode.VirtualLoopback => ("DAW 输出", "调音台输入与输出总线", "DAW 输入", "让 DAW 与调音台双向交换音频。DAW 输出进入输入通道；输出总线送到 DAW 输入。物理播放设备仍由调音台输出设置决定。"),
            _ => ("输入通道干声", "DAW 外部处理", "同号返回，再进入通道 DSP", "为每条输入提供独立的外部发送和返回。返回替换 DSP 之前的干声；只有明确启用的输入会参与，其他输入保持原路径。")
        };
        _flowDetail.Text = mode == AsioRoutingMode.Insert ? "同号发送 / 返回占用完整输入声道数；未启用的通道发送静音。DAW 与调音台必须使用相同采样率。" : "声道从 1 开始连续编号；每条可承载 2 / 4 / 6 / 8 声道，单方向最多 80 声道。";
        _connect.Content = mode switch { AsioRoutingMode.HardwareIo => "连接 ASIO 硬件", AsioRoutingMode.VirtualLoopback => "打开 DAW 回环", _ => "准备外部 Insert" };
        _notice.Text = ""; _updating = true;
        try { _capture.SelectedItem = null; _render.SelectedItem = null; } finally { _updating = false; }
        Refresh();
    }

    private void RefreshDrivers()
    {
        try
        {
            string? previous = (_driver.SelectedItem as AsioDriverInfo)?.Id; var drivers = AsioDriverCatalog.Enumerate();
            _updating = true; _driver.ItemsSource = drivers.Where(item => !string.Equals(item.Id, VirtualDriverId, StringComparison.OrdinalIgnoreCase)).ToArray();
            _driver.SelectedItem = _driver.Items.Cast<AsioDriverInfo>().FirstOrDefault(item => item.Id == previous) ?? _driver.Items.Cast<AsioDriverInfo>().FirstOrDefault(); _updating = false;
            _capabilities = null; _probedDriverId = null;
            string? file = FindVirtualDriver(); bool registered = drivers.Any(item => string.Equals(item.Id, VirtualDriverId, StringComparison.OrdinalIgnoreCase));
            _registration.Text = $"虚拟 ASIO 驱动：{(registered ? "已注册" : "尚未注册")}。{(file is null ? "尚未找到 Auralis.VirtualAsio.dll，请先构建或安装原生 ASIO 组件。" : "文件：" + file)}";
            _registrationCommand.Text = $"& \"{Path.Combine(Environment.SystemDirectory, "regsvr32.exe")}\" \"{file ?? Path.Combine(AppContext.BaseDirectory, "Auralis.VirtualAsio.dll")}\"";
            Refresh();
        }
        catch (Exception error) { _updating = false; ShowError(error); }
    }

    private async Task ProbeAsync()
    {
        if (_bridge is not null) { _capabilities = null; _probedDriverId = null; await ConnectAsync(); return; }
        await _audioTransition(ProbeStoppedAsync, null);
    }

    private async Task ProbeStoppedAsync()
    {
        EnsureStopped(); var driver = SelectedDriver();
        _capabilities = await AsioHostSession.ProbeAsync(driver.Id, cancellationToken: _lifetime.Token); _probedDriverId = driver.Id;
        _updating = true; try { _capture.SelectedItem = null; _render.SelectedItem = null; } finally { _updating = false; }
        _channels.ItemsSource = _capabilities.Channels.Select(channel => new ChannelRow(channel.IsInput ? "设备输入" : "设备输出", channel.Index + 1, channel.Name, SampleFormat(channel.SampleType, channel.Supported))).ToArray();
        _notice.Text = _capabilities.SupportedRates.Contains(_getConfiguration().SampleRate) ? "驱动能力已读取。" : "此设备不支持引擎当前采样率，请先调整全局音频格式。"; Refresh();
    }

    private async Task OpenPanelAsync()
    {
        ConnectionSettings? previous = null;
        await _audioTransition(async () =>
        {
            previous = SnapshotConnection();
            await DisconnectStoppedAsync();
            await AsioHostSession.OpenControlPanelAsync(SelectedDriver().Id, cancellationToken: _lifetime.Token);
            _capabilities = null; _probedDriverId = null;
            if (previous is not null) await ConnectStoppedAsync(previous);
            _notice.Text = "驱动面板已关闭，音频连接已恢复。";
        }, () => RestoreConnectionStoppedAsync(previous));
    }

    private async Task ConnectAsync()
    {
        ConnectionSettings? previous = null;
        await _audioTransition(async () =>
        {
            previous = SnapshotConnection();
            await DisconnectStoppedAsync();
            if (_mode == AsioRoutingMode.HardwareIo && (_capabilities is null || _probedDriverId != SelectedDriver().Id)) await ProbeStoppedAsync();
            await ConnectStoppedAsync(ReadDesiredConnection(_getConfiguration().Clone(), previous));
            _notice.Text = _mode == AsioRoutingMode.Insert ? "Insert 已准备；返回选择和旁路立即生效。" : "ASIO 连接已应用，混音引擎自动继续运行。";
            UpdateMapping();
        }, () => RestoreConnectionStoppedAsync(previous));
    }

    private async Task DisconnectAsync()
    {
        _applyTimer.Stop();
        ConnectionSettings? previous = null;
        await _audioTransition(async () => { previous = SnapshotConnection(); await DisconnectStoppedAsync(); }, () => RestoreConnectionStoppedAsync(previous));
        _notice.Text = "ASIO 已断开，混音引擎继续运行。"; Refresh();
    }

    private async Task RestoreConnectionStoppedAsync(ConnectionSettings? previous)
    {
        EnsureStopped(); await DisconnectStoppedAsync();
        if (previous is not null) { await ConnectStoppedAsync(previous); RestoreConnectionControls(previous); }
        Refresh();
    }

    private async Task DisconnectStoppedAsync()
    {
        EnsureStopped(); _router?.Dispose(); _router = null;
        var session = _session; var bridge = _bridge; _session = null; _bridge = null; _connectedConfiguration = null;
        _connectionSettings = null;
        if (session is not null) await Task.Run(session.Dispose); else bridge?.Dispose();
    }

    /// <summary>Called by the audio coordinator after the mixer stops and before starting its next format.</summary>
    public async Task ReconfigureForEngineAsync(MixerConfiguration next)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); ArgumentNullException.ThrowIfNull(next);
        EnsureStopped();
        var previous = SnapshotConnection();
        if (previous is null || SameConnectionFormat(previous.Configuration, next)) return;
        var desired = previous with
        {
            Configuration = next.Clone(),
            CaptureChannels = previous.Mode == AsioRoutingMode.HardwareIo ? Math.Min(previous.CaptureChannels, next.Inputs.Count * next.ChannelsPerStrip) : next.Inputs.Count * next.ChannelsPerStrip,
            RenderChannels = previous.Mode == AsioRoutingMode.HardwareIo ? Math.Min(previous.RenderChannels, next.Outputs.Count * next.ChannelsPerStrip) : (previous.Mode == AsioRoutingMode.Insert ? next.Inputs.Count : next.Outputs.Count) * next.ChannelsPerStrip,
            ActiveStrips = previous.ActiveStrips.Where(id => next.Inputs.Any(input => input.Id == id)).ToArray()
        };
        await DisconnectStoppedAsync();
        try { await ConnectStoppedAsync(desired); _notice.Text = "ASIO 已跟随全局音频格式更新。"; }
        catch (Exception error) { await RestoreConnectionAfterFailureAsync(previous, error); throw; }
        Refresh();
    }

    private ConnectionSettings ReadDesiredConnection(MixerConfiguration configuration, ConnectionSettings? previous)
    {
        int capture = _mode == AsioRoutingMode.HardwareIo ? SelectedNumber(_capture, "输入声道") : configuration.Inputs.Count * configuration.ChannelsPerStrip;
        int render = _mode == AsioRoutingMode.HardwareIo ? SelectedNumber(_render, "输出声道") : (_mode == AsioRoutingMode.Insert ? configuration.Inputs.Count : configuration.Outputs.Count) * configuration.ChannelsPerStrip;
        bool preserveInsert = _mode == AsioRoutingMode.Insert && previous?.Mode == AsioRoutingMode.Insert;
        return new(_mode, _mode == AsioRoutingMode.HardwareIo ? SelectedDriver().Id : null, SelectedNumber(_buffer, "缓冲"), capture, render,
            _mode == AsioRoutingMode.HardwareIo && _master.IsChecked == true, preserveInsert ? _bypass.IsChecked == true : true,
            preserveInsert ? _stripChoices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray() : [], configuration);
    }

    private ConnectionSettings? SnapshotConnection() => _connectionSettings is null ? null : _connectionSettings with
    {
        Bypassed = _router?.Bypassed ?? _connectionSettings.Bypassed,
        ActiveStrips = _stripChoices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray()
    };

    private async Task ConnectStoppedAsync(ConnectionSettings settings)
    {
        EnsureStopped();
        try
        {
            var configuration = settings.Configuration;
            if (settings.Mode == AsioRoutingMode.HardwareIo)
            {
                if (settings.CaptureChannels + settings.RenderChannels == 0) throw new InvalidOperationException("至少分配一个输入或输出声道。");
                var capabilities = _capabilities is not null && _probedDriverId == settings.DriverId ? _capabilities :
                    await AsioHostSession.ProbeAsync(settings.DriverId!, cancellationToken: _lifetime.Token);
                if (!capabilities.SupportedRates.Contains(configuration.SampleRate)) throw new InvalidOperationException($"ASIO 设备不支持 {configuration.SampleRate / 1000.0:0.###} kHz。");
                if (!ValidBuffers(capabilities).Contains(settings.BufferFrames)) throw new InvalidOperationException("ASIO 设备不支持选择的 Buffer Size。");
                if (settings.CaptureChannels > capabilities.InputChannels || settings.RenderChannels > capabilities.OutputChannels) throw new InvalidOperationException("选择的 ASIO 声道数超过设备能力。");
                _capabilities = capabilities; _probedDriverId = settings.DriverId;
                _session = AsioHostSession.Start(new() { DriverId = settings.DriverId!, SampleRate = configuration.SampleRate, CaptureChannels = settings.CaptureChannels, RenderChannels = settings.RenderChannels, BufferFrames = settings.BufferFrames });
                _bridge = _session.Bridge; await _session.WaitUntilRunningAsync(TimeSpan.FromSeconds(8), _lifetime.Token);
            }
            else _bridge = AsioBridge.OpenVirtual(configuration.SampleRate, settings.CaptureChannels, settings.RenderChannels, settings.BufferFrames);
            _router = new AsioAudioRouter(_engine, _bridge, configuration, settings.Mode, settings.MasterClock);
            _connectedConfiguration = configuration.Clone(); _connectionSettings = settings;
            if (settings.Mode == AsioRoutingMode.Insert)
            {
                _updating = true;
                try { RebuildInsertStrips(configuration); _bypass.IsChecked = settings.Bypassed; foreach (var item in _stripChoices) item.Value.IsChecked = settings.ActiveStrips.Contains(item.Key, StringComparer.Ordinal); }
                finally { _updating = false; }
                _router.Bypassed = settings.Bypassed; _router.SetActiveStrips(settings.ActiveStrips);
            }
        }
        catch { await DisconnectStoppedAsync(); throw; }
    }

    private async Task RestoreConnectionAfterFailureAsync(ConnectionSettings? previous, Exception error)
    {
        if (previous is null) return;
        try { await ConnectStoppedAsync(previous); RestoreConnectionControls(previous); }
        catch (Exception restoreError) { throw new AggregateException("ASIO 修改失败，恢复原连接也失败。", error, restoreError); }
    }

    private void RestoreConnectionControls(ConnectionSettings settings)
    {
        SetModeControls(settings.Mode); _updating = true;
        try
        {
            if (settings.DriverId is not null) _driver.SelectedItem = _driver.Items.Cast<AsioDriverInfo>().FirstOrDefault(item => item.Id == settings.DriverId);
            _buffer.SelectedItem = settings.BufferFrames; _capture.SelectedItem = settings.CaptureChannels; _render.SelectedItem = settings.RenderChannels; _master.IsChecked = settings.MasterClock;
        }
        finally { _updating = false; }
        Refresh();
    }

    private void QueueConnectionChange()
    {
        if (_updating || _busy || _disposed || _bridge is null) return;
        _applyTimer.Stop(); _applyTimer.Start();
    }

    private static bool SameConnectionFormat(MixerConfiguration current, MixerConfiguration next) =>
        current.SampleRate == next.SampleRate && current.BlockSize == next.BlockSize && current.ChannelsPerStrip == next.ChannelsPerStrip &&
        current.Inputs.Select(item => item.Id).SequenceEqual(next.Inputs.Select(item => item.Id)) &&
        current.Outputs.Select(item => item.Id).SequenceEqual(next.Outputs.Select(item => item.Id));

    private async Task Guard(Func<Task> action)
    {
        if (_busy || _disposed) return;
        _busy = true; _notice.Text = ""; RefreshStatus();
        try { await action(); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) { ShowError(error); }
        finally { _busy = false; if (!_disposed) RefreshStatus(); }
    }

    private void RebuildInsertStrips(MixerConfiguration configuration)
    {
        var selected = _stripChoices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        _strips.Children.Clear(); _stripChoices.Clear();
        for (int index = 0; index < configuration.Inputs.Count; index++)
        {
            var input = configuration.Inputs[index]; int first = index * configuration.ChannelsPerStrip + 1, last = first + configuration.ChannelsPerStrip - 1;
            var check = new CheckBox { Content = $"{input.Name}    发送 / 返回 {first}–{last}", IsChecked = selected.Contains(input.Id), Margin = new Thickness(0, 4, 0, 4) };
            check.Click += (_, _) => { _router?.SetActiveStrips(_stripChoices.Where(item => item.Value.IsChecked == true).Select(item => item.Key)); RefreshStatus(); };
            _stripChoices[input.Id] = check; _strips.Children.Add(check);
        }
    }

    private void RefreshStatus()
    {
        if (_disposed) return;
        bool engineRunning = _engine.GetStatus().IsRunning, connected = _bridge is not null, canConfigure = !_busy;
        foreach (var mode in _modeButtons.Values) mode.IsEnabled = canConfigure;
        _driver.IsEnabled = _refresh.IsEnabled = canConfigure; _probe.IsEnabled = _panel.IsEnabled = canConfigure && _driver.SelectedItem is AsioDriverInfo;
        _buffer.IsEnabled = _master.IsEnabled = canConfigure; _capture.IsEnabled = _render.IsEnabled = canConfigure && _mode == AsioRoutingMode.HardwareIo && _capabilities is not null;
        _connect.IsEnabled = canConfigure && (_mode != AsioRoutingMode.HardwareIo || _driver.SelectedItem is AsioDriverInfo); _disconnect.IsEnabled = connected && !_busy;
        _connect.Content = connected ? "重新连接" : _mode switch { AsioRoutingMode.HardwareIo => "连接 ASIO 硬件", AsioRoutingMode.VirtualLoopback => "打开 DAW 回环", _ => "准备外部 Insert" };
        _bypass.IsEnabled = connected && !_busy; foreach (var check in _stripChoices.Values) check.IsEnabled = connected && !_busy;
        _clock.Text = _mode == AsioRoutingMode.HardwareIo ? "采样率跟随混音引擎，修改设备或缓冲后自动切换。" : "修改格式后自动重连，DAW 占用时保留原连接。";
        _clock.ToolTip = _mode == AsioRoutingMode.HardwareIo ? "设备、Buffer Size 与主时钟均可运行中修改，连接会自动切换。ASIO 采样率跟随全局设置。" : "连接和路由可运行中修改；格式变化会自动重连。若 DAW 正占用另一种格式，将保留原连接并显示原因。";
        if (!connected)
        {
            _status.Text = _busy ? "正在配置 ASIO…" : _mode == AsioRoutingMode.HardwareIo && _driver.Items.Count == 0 ? "未发现硬件 ASIO 驱动。请安装设备厂商的 x64 驱动，或使用 DAW 回环。" : "尚未连接 ASIO";
            _status.Foreground = Quiet; _callbacks.Text = _processed.Text = _captureQueue.Text = _renderQueue.Text = _xruns.Text = _roundTrip.Text = "—"; _insertStatus.Text = "尚未启用外部返回。"; return;
        }
        try
        {
            var status = _bridge!.GetStatus(); var route = _router?.LastStatus;
            _status.Text = status.NativeState switch
            {
                AsioNativeState.Faulted => "ASIO 传输错误：" + status.ErrorMessage,
                AsioNativeState.Running => engineRunning ? (_mode == AsioRoutingMode.HardwareIo ? "硬件 ASIO 与混音引擎运行中" : "DAW 与混音引擎传输中") : "ASIO 已连接；等待混音引擎启动",
                AsioNativeState.Ready => "DAW 已打开驱动；等待开始音频回调",
                _ => _mode == AsioRoutingMode.HardwareIo ? "ASIO 硬件连接已停止，请重新连接。" : "虚拟桥已准备；等待 DAW 打开 Auralis Virtual Audio"
            };
            _status.Foreground = status.NativeState == AsioNativeState.Faulted ? Warning : status.NativeProcessAlive ? Teal : Quiet;
            if (!ConnectionMatchesConfiguration()) { _status.Text = "正在应用全局音频格式…"; _status.Foreground = Warning; }
            _callbacks.Text = status.Callbacks.ToString("N0"); _processed.Text = status.ProcessedFrames.ToString("N0");
            _captureQueue.Text = status.CaptureQueuedFrames.ToString("N0"); _renderQueue.Text = status.RenderQueuedFrames.ToString("N0");
            _xruns.Text = $"{status.CaptureUnderruns + status.RenderUnderruns:N0} / {status.CaptureOverruns + status.RenderOverruns:N0}";
            int estimate = route?.EstimatedRoundTripFrames ?? status.BufferFrames * 2 + _getConfiguration().BlockSize + status.CaptureQueuedFrames + status.RenderQueuedFrames;
            _roundTrip.Text = $"≈ {estimate * 1000.0 / status.SampleRate:0.00} ms";
            _insertStatus.Text = route is null ? "" : $"{(route.Bypassed ? "全局旁路" : "返回已启用")}    返回 {route.ReturnedBlocks:N0} buffers    干声回退 {route.DryFallbackBlocks:N0} buffers    参与输入 {_stripChoices.Values.Count(item => item.IsChecked == true)} 条";
        }
        catch (Exception error) { ShowError(error); }
    }

    private void UpdateMapping()
    {
        var configuration = _getConfiguration(); int width = configuration.ChannelsPerStrip;
        int capture = _bridge?.CaptureChannels ?? (_capture.SelectedItem as int? ?? configuration.Inputs.Count * width);
        int render = _bridge?.RenderChannels ?? (_render.SelectedItem as int? ?? (_mode == AsioRoutingMode.Insert ? configuration.Inputs.Count : configuration.Outputs.Count) * width);
        var rows = new List<MappingRow>();
        for (int index = 0; index < configuration.Inputs.Count; index++)
        {
            int count = Math.Clamp(capture - index * width, 0, width); string range = count == 0 ? "未分配" : $"{index * width + 1}–{index * width + count}";
            rows.Add(new(_mode == AsioRoutingMode.Insert ? "同号发送 / 返回" : _mode == AsioRoutingMode.HardwareIo ? "设备输入 → 调音台" : "DAW 输出 → 调音台", configuration.Inputs[index].Name, range, _mode == AsioRoutingMode.Insert ? "逐条选择返回，默认干声" : $"{count} / {width} 声道"));
        }
        if (_mode != AsioRoutingMode.Insert) for (int index = 0; index < configuration.Outputs.Count; index++)
        {
            int count = Math.Clamp(render - index * width, 0, width); rows.Add(new(_mode == AsioRoutingMode.HardwareIo ? "调音台 → 设备输出" : "调音台 → DAW 输入", $"{OutputBusAddressing.GetAddress(configuration, configuration.Outputs[index])} · {configuration.Outputs[index].Name}", count == 0 ? "未分配" : $"{index * width + 1}–{index * width + count}", $"{count} / {width} 声道"));
        }
        _mapping.ItemsSource = rows;
    }

    private void EnsureStopped() { if (_engine.GetStatus().IsRunning) throw new InvalidOperationException("ASIO 设备切换必须通过音频协调器执行。"); }
    private AsioDriverInfo SelectedDriver() => _driver.SelectedItem as AsioDriverInfo ?? throw new InvalidOperationException("请选择已安装的 x64 ASIO 驱动。");
    private static int SelectedNumber(ComboBox field, string name) => field.SelectedItem is int number ? number : throw new InvalidOperationException("请选择" + name + "。");
    private void ShowError(Exception error) { _notice.Text = error.Message; _notice.Foreground = Warning; }
    private void ReleaseConnection() { _router?.Dispose(); _router = null; var session = _session; var bridge = _bridge; _session = null; _bridge = null; _connectedConfiguration = null; _connectionSettings = null; if (session is not null) session.Dispose(); else bridge?.Dispose(); }
    public void Dispose() { if (_disposed) return; EnsureStopped(); _timer.Stop(); _applyTimer.Stop(); _lifetime.Cancel(); ReleaseConnection(); _lifetime.Dispose(); _disposed = true; }
    private static IEnumerable<int> ValidBuffers(AsioDriverCapabilities capability)
    {
        int minimum = Math.Max(1, capability.MinimumBufferFrames), maximum = Math.Min(8192, capability.MaximumBufferFrames);
        if (capability.BufferGranularity == 0) { if (capability.PreferredBufferFrames >= minimum && capability.PreferredBufferFrames <= maximum) yield return capability.PreferredBufferFrames; yield break; }
        for (int frames = minimum; frames <= maximum; frames++) if (capability.BufferGranularity == -1 ? (frames & (frames - 1)) == 0 : capability.BufferGranularity > 0 && (frames - minimum) % capability.BufferGranularity == 0) yield return frames;
    }
    private static string? FindVirtualDriver()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            foreach (string relative in new[] { "Auralis.VirtualAsio.dll", Path.Combine("asio", "Auralis.VirtualAsio.dll"), Path.Combine("artifacts", "asio", "Auralis.VirtualAsio.dll") }) { string path = Path.Combine(directory.FullName, relative); if (File.Exists(path)) return path; }
        return null;
    }
    private void UpdateBufferReadout() { if (_buffer.SelectedItem is int samples) { var rate = _bridge?.SampleRate ?? _getConfiguration().SampleRate; _buffer.ToolTip = $"{SamplesWithTime(samples, rate)} @ {rate / 1000.0:0.###} kHz\nASIO 单缓冲时长，不是实测端到端或往返延迟。与主栏 Engine Buffer Size 分别设置。"; } }
    private static string SamplesWithTime(long samples, double rate) => $"{samples:N0} samples/ch · {samples * 1000.0 / Math.Max(1, rate):0.00} ms";
    private static string SampleFormat(int type, bool supported) => !supported ? "不支持的格式" : type switch { 19 or 3 => "32-bit Float", 20 or 4 => "64-bit Float", 16 or 0 => "16-bit PCM", 17 or 1 => "24-bit PCM", 18 or 2 => "32-bit PCM", 8 or 24 => "PCM32 / 16 有效位", 9 or 25 => "PCM32 / 18 有效位", 10 or 26 => "PCM32 / 20 有效位", 11 or 27 => "PCM32 / 24 有效位", _ => "驱动格式编号 " + type };
    private static SolidColorBrush Paint(string color) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); brush.Freeze(); return brush; }
    private static TextBlock Text(string text, double size = 12, FontWeight? weight = null, Brush? foreground = null) => new() { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = foreground ?? Paint("#EDF2F8"), TextWrapping = TextWrapping.Wrap };
    private static UIElement Section(string title) => new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 18, 0, 12), Padding = new Thickness(0, 15, 0, 0), Child = Text(title, 16, FontWeights.SemiBold) };
    private static UIElement Field(string title, Control editor) { var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 0) }; panel.Children.Add(Text(title, 11, null, Quiet)); editor.Margin = new Thickness(0, 5, 0, 0); editor.MinHeight = 32; AutomationProperties.SetName(editor, title); panel.Children.Add(editor); return panel; }
    private static UIElement Metric(string title, TextBlock value) { var panel = new StackPanel { Margin = new Thickness(0, 0, 18, 14) }; panel.Children.Add(Text(title, 11, null, Quiet)); value.FontSize = 21; value.Margin = new Thickness(0, 4, 0, 0); panel.Children.Add(value); return panel; }
    private static DataGridTextColumn Column(string title, string path, double width) => new() { Header = title, Width = width, Binding = new Binding(path), IsReadOnly = true };
    private static void ConfigureTable(DataGrid grid, double maximumHeight)
    {
        grid.AutoGenerateColumns = false; grid.IsReadOnly = true; grid.CanUserAddRows = false; grid.CanUserDeleteRows = false; grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.Background = Panel; grid.Foreground = Paint("#EDF2F8"); grid.BorderBrush = Line; grid.BorderThickness = new Thickness(0, 1, 0, 1); grid.RowBackground = Panel; grid.AlternatingRowBackground = Paint("#1E2229");
        grid.HorizontalGridLinesBrush = Line; grid.VerticalGridLinesBrush = Brushes.Transparent; grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal; grid.RowHeight = 34; grid.ColumnHeaderHeight = 34; grid.MinHeight = 68; grid.MaxHeight = maximumHeight;
        var header = new Style(typeof(DataGridColumnHeader)); header.Setters.Add(new Setter(BackgroundProperty, Paint("#252E3A"))); header.Setters.Add(new Setter(ForegroundProperty, Quiet)); header.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 0, 8, 0))); header.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0))); grid.ColumnHeaderStyle = header;
        var cell = new Style(typeof(DataGridCell)); cell.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 0, 8, 0))); cell.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0))); cell.Setters.Add(new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Center)); grid.CellStyle = cell;
    }
    private sealed record MappingRow(string Direction, string Target, string Channels, string Detail);
    private sealed record ConnectionSettings(AsioRoutingMode Mode, string? DriverId, int BufferFrames, int CaptureChannels, int RenderChannels, bool MasterClock, bool Bypassed, string[] ActiveStrips, MixerConfiguration Configuration);
    private sealed record ChannelRow(string Direction, int Index, string Name, string Format);
}
