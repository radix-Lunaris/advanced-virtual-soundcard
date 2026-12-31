using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Auralis.Core;
using Auralis.Core.Network;

namespace Auralis.App.Workspaces;

/// <summary>Configures an explicit VBAN session; the host owns the shared service and audio-hook lifetime.</summary>
public sealed class NetworkWorkspace : UserControl, IDisposable
{
    private readonly VbanService _service;
    private readonly Func<MixerConfiguration> _getConfiguration;
    private readonly Action<VbanConfiguration> _saveConfiguration;
    private readonly ObservableCollection<VbanReceiveStream> _receivers = [];
    private readonly ObservableCollection<VbanSendStream> _senders = [];
    private readonly TextBox _bind = new(), _port = new();
    private readonly CheckBox _remoteText = new() { Content = "允许 TEXT 宏调用" }, _remoteMidi = new() { Content = "允许 MIDI Note / CC" };
    private readonly TextBox _remoteSource = new(), _remoteTextName = new(), _remoteMidiName = new(), _remoteRate = new();
    private readonly ListBox _remoteMacros = new() { SelectionMode = SelectionMode.Multiple, MinHeight = 76, MaxHeight = 180 };
    private readonly StackPanel _remoteEditors = new();
    private readonly TextBlock _state = new(), _statistics = new(), _format = new();
    private readonly DataGrid _receiveGrid = new(), _sendGrid = new();
    private readonly Button _start = new() { Content = "启动网络音频" }, _stop = new() { Content = "停止" };
    private readonly List<Button> _streamButtons = [];
    private readonly DispatcherTimer _timer;
    private string? _notice;
    private bool _noticeIsError;
    private bool _busy;
    private bool _disposed;
    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    public NetworkWorkspace(VbanService service, Func<MixerConfiguration> getConfiguration, Action<VbanConfiguration> saveConfiguration)
    {
        _service = service; _getConfiguration = getConfiguration; _saveConfiguration = saveConfiguration;
        Background = Brush("#10141B"); Foreground = Brush("#EDF2F8"); FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 12;
        var config = getConfiguration().Network.Clone(); _bind.Text = config.BindAddress; _port.Text = config.Port.ToString();
        foreach (var receiver in config.Receivers) _receivers.Add(receiver); foreach (var sender in config.Senders) _senders.Add(sender);
        _remoteText.IsChecked = config.Remote.TextEnabled; _remoteMidi.IsChecked = config.Remote.MidiEnabled; _remoteSource.Text = config.Remote.SourceAddress;
        _remoteTextName.Text = config.Remote.TextStreamName; _remoteMidiName.Text = config.Remote.MidiStreamName; _remoteRate.Text = config.Remote.MaximumMessagesPerSecond.ToString();
        RefreshMacroChoices(config.Remote.AllowedMacroIds);
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 18) };
        var save = new Button { Content = "应用网络设置", HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "网络运行中也可更改收发流、路由和监听地址，应用时自动重新连接。" };
        save.Click += async (_, _) => await ApplyAsync(_service.GetStatus().IsRunning);
        root.Children.Add(Studio.PageHeader("网络音频", "VBAN  ·  8 路接收 / 8 路发送", save));
        var connection = new StackPanel();
        var transport = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        AddField(transport, "本地监听地址", _bind, 140); AddField(transport, "端口", _port, 80);
        _start.Margin = new Thickness(0, 20, 8, 0); _stop.Margin = new Thickness(0, 20, 8, 0);
        _start.Click += async (_, _) => await Start(); _stop.Click += async (_, _) => await Stop();
        transport.Children.Add(_start); transport.Children.Add(_stop); connection.Children.Add(transport);
        _state.Margin = new Thickness(0, 12, 0, 4); _state.Foreground = Brush("#64E2C4"); connection.Children.Add(_state);
        _format.Foreground = Brush("#A5B1C2"); _format.FontSize = 12; _format.TextWrapping = TextWrapping.Wrap; connection.Children.Add(_format);
        var card = Studio.Card(connection, 14); card.Margin = new Thickness(0, 0, 0, 16); root.Children.Add(card);
        root.Children.Add(SectionHeader("接收", () => AddReceiver(), () => RemoveSelected(_receiveGrid, _receivers)));
        ConfigureGrid(_receiveGrid, _receivers);
        _receiveGrid.Columns.Add(CheckColumn("开", "Enabled")); _receiveGrid.Columns.Add(TextColumn("流名称", "StreamName", 106));
        _receiveGrid.Columns.Add(TextColumn("源 IPv4", "SourceAddress", 126)); _receiveGrid.Columns.Add(TargetColumn("送入输入", "TargetInputId", true));
        _receiveGrid.Columns.Add(TextColumn("起始声道", "ChannelOffset", 78)); _receiveGrid.Columns.Add(TextColumn("抖动 / ms", "JitterBufferMs", 83)); _receiveGrid.FrozenColumnCount = 1; root.Children.Add(_receiveGrid);
        _receiveGrid.ToolTip = "Jitter 是接收抖动缓冲的目标时长，范围 10–500 ms；不代表实测网络延迟或往返延迟。";
        root.Children.Add(new TextBlock { Text = "流名称、源 IP 和采样率须与发送端一致。输入可选“播放器 / 网络输入”。", FontSize = 12, Foreground = Brush("#A5B1C2"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 20) });
        root.Children.Add(SectionHeader("发送", () => AddSender(), () => RemoveSelected(_sendGrid, _senders)));
        ConfigureGrid(_sendGrid, _senders);
        _sendGrid.Columns.Add(CheckColumn("开", "Enabled")); _sendGrid.Columns.Add(TextColumn("流名称", "StreamName", 106));
        _sendGrid.Columns.Add(TextColumn("目标 IPv4", "DestinationAddress", 126)); _sendGrid.Columns.Add(TextColumn("目标端口", "DestinationPort", 92));
        _sendGrid.Columns.Add(TargetColumn("来自总线", "SourceBusId", false));
        _sendGrid.Columns.Add(new DataGridComboBoxColumn { Header = "位深", ItemsSource = new[] { 16, 24, 32 }, SelectedItemBinding = new Binding("Bits") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 75 });
        _sendGrid.Columns.Add(CheckColumn("Float32", "Float32")); _sendGrid.FrozenColumnCount = 1; root.Children.Add(_sendGrid);
        _sendGrid.ToolTip = "未勾选 Float32 时，位深 16 / 24 / 32 对应 PCM16 / PCM24 / PCM32；勾选 Float32 时位深必须设为 32。";
        root.Children.Add(new TextBlock { Text = "采样率和声道数跟随引擎。请避免把收到的信号发回同一条流。", FontSize = 12, Foreground = Brush("#A5B1C2"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16) });
        var remoteFlags = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) }; _remoteText.Margin = new Thickness(0, 0, 24, 0); remoteFlags.Children.Add(_remoteText); remoteFlags.Children.Add(_remoteMidi); _remoteEditors.Children.Add(remoteFlags);
        var remoteFields = new WrapPanel(); AddField(remoteFields, "允许的源 IPv4", _remoteSource, 160); AddField(remoteFields, "TEXT 流名称", _remoteTextName, 140); AddField(remoteFields, "MIDI 流名称", _remoteMidiName, 140); AddField(remoteFields, "消息上限 / 秒", _remoteRate, 100); _remoteEditors.Children.Add(remoteFields);
        _remoteEditors.Children.Add(new TextBlock { Text = "允许远程调用的宏（按 Ctrl 多选）", Foreground = Brush("#A5B1C2"), Margin = new Thickness(0, 12, 0, 6) });
        _remoteMacros.Background = Brush("#1A2029"); _remoteMacros.Foreground = Brush("#EDF2F8"); _remoteMacros.BorderBrush = Brush("#303A48"); _remoteMacros.DisplayMemberPath = "Name"; _remoteEditors.Children.Add(_remoteMacros);
        _remoteEditors.Children.Add(new TextBlock { Text = "TEXT 接受 UTF-8 JSON：{\"macroId\":\"宏 ID\",\"value\":0.5}，value 可省略。仅执行已启用且在白名单内的宏。MIDI 使用控制页的 Note / CC 映射，不接收 SysEx。源 IP 白名单不提供身份认证；请仅在受信任局域网启用。", Foreground = Brush("#A5B1C2"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16) }); root.Children.Add(new Expander { Header = "远程控制与白名单", Content = _remoteEditors, Margin = new Thickness(0, 0, 0, 12) });
        _statistics.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"); _statistics.FontSize = 12; _statistics.TextWrapping = TextWrapping.Wrap;
        _statistics.ToolTip = "samples/ch 按每声道累计，不是所有声道的样本总数。队列时长由队列采样数 ÷ Sample Rate 估算；不代表实测端到端或往返延迟。"; root.Children.Add(_statistics);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher);
        Loaded += (_, _) => { if (!_disposed) { RefreshMacroChoices(_remoteMacros.SelectedItems.OfType<Target>().Select(value => value.Id).ToArray()); _timer.Start(); RefreshStatus(); } }; Unloaded += (_, _) => _timer.Stop(); RefreshStatus();
    }

    private async Task Start()
    {
        await ApplyAsync(true);
    }
    private async Task Stop()
    {
        await ApplyAsync(false);
    }
    private async Task ApplyAsync(bool enabled)
    {
        if (_busy) return; _busy = true; _notice = null; RefreshStatus();
        try
        {
            var config = ReadConfiguration(enabled); var mixer = _getConfiguration();
            await _service.ApplyConfigurationAsync(config, mixer.SampleRate, mixer.ChannelsPerStrip);
            _saveConfiguration(config); _notice = enabled ? "网络设置已应用" : "网络设置已保存"; _noticeIsError = false;
        }
        catch (Exception error) { ShowError(error); }
        finally { _busy = false; RefreshStatus(); }
    }
    public void RefreshFromConfiguration()
    {
        if (_disposed) return; Dispatcher.VerifyAccess(); var config = _getConfiguration().Network.Clone();
        _bind.Text = config.BindAddress; _port.Text = config.Port.ToString();
        _receivers.Clear(); foreach (var receiver in config.Receivers) _receivers.Add(receiver);
        _senders.Clear(); foreach (var sender in config.Senders) _senders.Add(sender);
        _remoteText.IsChecked = config.Remote.TextEnabled; _remoteMidi.IsChecked = config.Remote.MidiEnabled; _remoteSource.Text = config.Remote.SourceAddress;
        _remoteTextName.Text = config.Remote.TextStreamName; _remoteMidiName.Text = config.Remote.MidiStreamName; _remoteRate.Text = config.Remote.MaximumMessagesPerSecond.ToString();
        RefreshMacroChoices(config.Remote.AllowedMacroIds); var mixer = _getConfiguration();
        foreach (var column in _receiveGrid.Columns.OfType<DataGridComboBoxColumn>()) column.ItemsSource = mixer.Inputs.Select(value => new Target(value.Id, value.Name)).ToArray();
        foreach (var column in _sendGrid.Columns.OfType<DataGridComboBoxColumn>())
            if (column.SelectedValueBinding is Binding { Path.Path: "SourceBusId" }) column.ItemsSource = mixer.Outputs.Select(value => new Target(value.Id, $"{OutputBusAddressing.GetAddress(mixer, value)}   {value.Name}")).ToArray();
        _notice = null; RefreshStatus();
    }
    /// <summary>Refreshes target labels without replacing a stream draft or its selected target.</summary>
    public void RefreshBusLabels()
    {
        if (_disposed) return;
        Dispatcher.VerifyAccess();
        var mixer = _getConfiguration();
        var inputNames = mixer.Inputs.ToDictionary(input => input.Id, input => input.Name, StringComparer.Ordinal);
        var outputNames = mixer.Outputs.ToDictionary(output => output.Id, output => $"{OutputBusAddressing.GetAddress(mixer, output)}   {output.Name}", StringComparer.Ordinal);
        UpdateTargetLabels(_receiveGrid, "TargetInputId", inputNames);
        UpdateTargetLabels(_sendGrid, "SourceBusId", outputNames);
    }
    private static void UpdateTargetLabels(DataGrid grid, string bindingPath, IReadOnlyDictionary<string, string> names)
    {
        foreach (var column in grid.Columns.OfType<DataGridComboBoxColumn>())
        {
            if (column.SelectedValueBinding is not Binding binding || binding.Path?.Path != bindingPath || column.ItemsSource is not IEnumerable<Target> targets) continue;
            // Keep both the ItemsSource and item identities intact so an editing
            // ComboBox retains its selection and never writes a transient null ID.
            foreach (var target in targets)
                if (names.TryGetValue(target.Id, out var name)) target.Name = name;
        }
    }
    private VbanConfiguration ReadConfiguration(bool enabled)
    {
        if (!_receiveGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !_receiveGrid.CommitEdit(DataGridEditingUnit.Row, true) ||
            !_sendGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !_sendGrid.CommitEdit(DataGridEditingUnit.Row, true))
            throw new InvalidDataException("请先修正收发流表格中无效的数值。");
        if (!int.TryParse(_port.Text, out int port)) throw new InvalidDataException("监听端口必须为整数。");
        if (!int.TryParse(_remoteRate.Text, out int rate)) throw new InvalidDataException("远程消息速率必须为整数。");
        var config = new VbanConfiguration { Enabled = enabled, BindAddress = _bind.Text.Trim(), Port = port, Receivers = _receivers.ToList(), Senders = _senders.ToList(), Remote = new() { TextEnabled = _remoteText.IsChecked == true, MidiEnabled = _remoteMidi.IsChecked == true, SourceAddress = _remoteSource.Text.Trim(), TextStreamName = _remoteTextName.Text.Trim(), MidiStreamName = _remoteMidiName.Text.Trim(), MaximumMessagesPerSecond = rate, AllowedMacroIds = _remoteMacros.SelectedItems.OfType<Target>().Select(value => value.Id).ToList() } };
        var mixer = _getConfiguration(); config.Validate(mixer.Inputs.Select(input => input.Id), mixer.Outputs.Select(output => output.Id)); return config.Clone();
    }
    private void AddReceiver()
    {
        if (_receivers.Count >= 8) return; var input = _getConfiguration().Inputs.First();
        _receivers.Add(new() { TargetInputId = input.Id, StreamName = "Auralis-In" + (_receivers.Count + 1) });
    }
    private void AddSender()
    {
        if (_senders.Count >= 8) return; var output = _getConfiguration().Outputs.First();
        _senders.Add(new() { SourceBusId = output.Id, StreamName = "Auralis-Out" + (_senders.Count + 1) });
    }
    private static void RemoveSelected<T>(DataGrid grid, ObservableCollection<T> values) { if (grid.SelectedItem is T item) values.Remove(item); }
    private void RefreshMacroChoices(IEnumerable<string> selected)
    {
        var selectedIds = selected.ToHashSet(StringComparer.Ordinal); var choices = _getConfiguration().Control.Macros.Select(value => new Target(value.Id, value.Name + (value.Enabled ? "" : "（已禁用）") + "  ·  " + value.Id)).ToArray();
        _remoteMacros.ItemsSource = choices; foreach (var choice in choices) if (selectedIds.Contains(choice.Id)) _remoteMacros.SelectedItems.Add(choice);
    }
    private UIElement SectionHeader(string title, Action add, Action remove)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) }; var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var addButton = new Button { Content = "添加流", Margin = new Thickness(8, 0, 0, 0) }; var removeButton = new Button { Content = "移除所选", Margin = new Thickness(8, 0, 0, 0) };
        _streamButtons.Add(addButton); _streamButtons.Add(removeButton);
        addButton.Click += (_, _) => add(); removeButton.Click += (_, _) => remove(); actions.Children.Add(addButton); actions.Children.Add(removeButton); DockPanel.SetDock(actions, Dock.Right); row.Children.Add(actions);
        row.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }); return row;
    }
    private static void AddField(Panel row, string title, TextBox editor, double width)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) }; stack.Children.Add(new TextBlock { Text = title, Foreground = Brush("#A5B1C2"), Margin = new Thickness(0, 0, 0, 5) }); editor.Width = width; editor.Height = 32; editor.VerticalContentAlignment = VerticalAlignment.Center; stack.Children.Add(editor); row.Children.Add(stack);
    }
    private static void ConfigureGrid<T>(DataGrid grid, ObservableCollection<T> source)
    {
        grid.ItemsSource = source; grid.AutoGenerateColumns = false; grid.CanUserAddRows = false; grid.CanUserDeleteRows = false; grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.Background = Brush("#1A2029"); grid.Foreground = Brush("#EDF2F8"); grid.BorderBrush = Brush("#303A48"); grid.RowBackground = Brush("#1A2029"); grid.AlternatingRowBackground = Brush("#252E3A");
        grid.HorizontalGridLinesBrush = Brush("#303A48"); grid.VerticalGridLinesBrush = Brushes.Transparent; grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal; grid.RowHeight = 36; grid.ColumnHeaderHeight = 34; grid.MinHeight = 110; grid.MaxHeight = 325;
        var headerStyle = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)); headerStyle.Setters.Add(new Setter(BackgroundProperty, Brush("#252E3A"))); headerStyle.Setters.Add(new Setter(ForegroundProperty, Brush("#A5B1C2"))); headerStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(8))); headerStyle.Setters.Add(new Setter(BorderBrushProperty, Brush("#303A48"))); grid.ColumnHeaderStyle = headerStyle;
    }
    private static DataGridTextColumn TextColumn(string title, string property, double width) => new() { Header = title, Width = width, Binding = new Binding(property) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus, ValidatesOnExceptions = true } };
    private static DataGridCheckBoxColumn CheckColumn(string title, string property) => new() { Header = title, Width = title == "开" ? 42 : 66, Binding = new Binding(property) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } };
    private DataGridComboBoxColumn TargetColumn(string title, string property, bool input)
    {
        var mixer = _getConfiguration(); var items = input ? mixer.Inputs.Select(value => new Target(value.Id, value.Name)).ToArray() : mixer.Outputs.Select(value => new Target(value.Id, $"{OutputBusAddressing.GetAddress(mixer, value)}   {value.Name}")).ToArray();
        return new() { Header = title, Width = 114, ItemsSource = items, DisplayMemberPath = "Name", SelectedValuePath = "Id", SelectedValueBinding = new Binding(property) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } };
    }
    private void ShowError(Exception error) { _notice = error.Message; _noticeIsError = true; RefreshStatus(); }
    private void RefreshStatus()
    {
        var state = _service.GetStatus(); _state.Text = _notice is null ? state.Message : $"{_notice} · {state.Message}"; _state.Foreground = Brush(_notice is not null && _noticeIsError ? "#F5B75B" : state.IsRunning ? "#64E2C4" : "#A5B1C2");
        var mixer = _getConfiguration();
        int sampleRate = state.IsRunning ? state.SampleRate : mixer.SampleRate;
        int channels = state.IsRunning ? state.Channels : mixer.ChannelsPerStrip;
        _format.Text = $"{(state.IsRunning ? "网络格式" : "待启动格式")}：{Rate(sampleRate)} / {channels} ch · 内部 Float32 · 传输编码由各流选择";
        _format.ToolTip = "网络运行时显示当前会话格式；每条发送流分别使用 PCM16 / PCM24 / PCM32 / Float32。接收使用独立 Jitter Buffer。";
        _start.IsEnabled = !_busy && !state.IsRunning; _stop.IsEnabled = !_busy && state.IsRunning; _bind.IsEnabled = _port.IsEnabled = _receiveGrid.IsEnabled = _sendGrid.IsEnabled = _remoteEditors.IsEnabled = !_busy;
        foreach (var button in _streamButtons) button.IsEnabled = !_busy;
        _statistics.Text = string.Join("\n", state.Streams.Select(stream => $"{(stream.IsReceiver ? "接收" : "发送")} {stream.Name,-16} 包 {stream.Packets:N0}  累计 {stream.Frames:N0} samples/ch  丢包 {stream.LostPackets}  乱序 {stream.ReorderedPackets}  拒绝 {stream.RejectedPackets}  欠载 {stream.Underruns} 次  溢出 {stream.QueueOverruns} 次  队列 {stream.BufferedFrames:N0} samples/ch（约 {Milliseconds(stream.BufferedFrames, sampleRate)} ms）  时钟校正 {stream.DriftCorrection:P2}{(stream.Error is null ? "" : "\n  " + stream.Error)}"));
        if (state.UnmatchedPackets > 0) _statistics.Text += $"\n未匹配 / 非音频包：{state.UnmatchedPackets:N0}";
        if (state.Streams.Count == 0) _statistics.Text = "添加收发流或启用远程控制并启动后，此处显示实际网络统计。尚未自动开放防火墙端口。";
        if (state.Remote is { } remote) _statistics.Text += $"\n远程 TEXT 宏 {remote.TextCommands:N0}  MIDI 消息 {remote.MidiMessages:N0}  拒绝 {remote.RejectedPackets:N0}{(remote.Error is null ? "" : "\n  " + remote.Error)}";
    }
    public void Dispose() { if (_disposed) return; _disposed = true; _timer.Stop(); }
    private static string Rate(int sampleRate) => (sampleRate / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " kHz";
    private static string Milliseconds(int samplesPerChannel, int sampleRate) => (samplesPerChannel * 1000d / Math.Max(1, sampleRate)).ToString("0.00", CultureInfo.InvariantCulture);
    private sealed class Target(string id, string name) : INotifyPropertyChanged
    {
        private string _name = name;
        public string Id { get; } = id;
        public string Name
        {
            get => _name;
            set
            {
                if (string.Equals(_name, value, StringComparison.Ordinal)) return;
                _name = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
