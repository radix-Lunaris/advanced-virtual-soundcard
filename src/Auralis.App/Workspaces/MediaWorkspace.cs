using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Auralis.Core;
using Auralis.Core.Media;
using Microsoft.Win32;

namespace Auralis.App.Workspaces;

/// <summary>Local media deck and explicitly started multibus recording controls.</summary>
public sealed class MediaWorkspace : UserControl, IDisposable
{
    private readonly AudioMediaSession _session;
    private readonly Func<MixerConfiguration> _getConfiguration;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBlock _file = new(), _sourceFormat = new(), _position = new(), _duration = new(), _playState = new();
    private readonly TextBlock _notice = new(), _playHealth = new(), _gainLabel = new(), _engineFormat = new();
    private readonly TextBlock _recordTime = new(), _recordState = new(), _recordHealth = new(), _recordFormat = new();
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true };
    private readonly Slider _gain = new() { Minimum = -60, Maximum = 12, TickFrequency = 1, SmallChange = 1, LargeChange = 3 };
    private readonly ComboBox _input = new(), _encoding = new();
    private readonly CheckBox _loop = new() { Content = "循环播放" };
    private readonly TextBox _recordPath = new() { IsReadOnly = true };
    private readonly WrapPanel _map = new(), _buses = new();
    private readonly List<ComboBox> _channelSelectors = [];
    private readonly Dictionary<string, CheckBox> _busSelectors = new(StringComparer.Ordinal);
    private Button _open = null!, _play = null!, _pause = null!, _stop = null!, _record = null!, _browse = null!;
    private bool _disposed, _busy, _recordBusy, _refreshing, _seeking, _mapping, _allowOverwrite;
    private int _tick, _mapSourceChannels, _mapOutputChannels;
    private string _configurationSignature = "", _mapFile = "";
    private static readonly Brush Quiet = new SolidColorBrush(Color.FromRgb(135, 144, 158));
    private static readonly Brush Edge = new SolidColorBrush(Color.FromRgb(53, 59, 69));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(86, 213, 189));
    private static readonly Brush RecordRed = new SolidColorBrush(Color.FromRgb(238, 119, 123));
    private static readonly Brush Alert = new SolidColorBrush(Color.FromRgb(238, 180, 98));
    private sealed record Target(string Id, string Name);
    private sealed record EncodingChoice(WaveSampleEncoding Value, string Name);
    private sealed record ChannelChoice(int Value, string Name);

    public MediaWorkspace(AudioMediaSession session, Func<MixerConfiguration> getConfiguration)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _getConfiguration = getConfiguration ?? throw new ArgumentNullException(nameof(getConfiguration));
        _seek.Template = SliderTemplate(); _gain.Template = SliderTemplate();
        Content = Build();
        RefreshConfiguration();
        _gain.Value = _session.PlaybackGainDb;
        _gainLabel.Text = _gain.Value.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";
        _loop.IsChecked = _session.Player.Loop;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher);
        _timer.Start();
        RefreshStatus();
    }

    private UIElement Build()
    {
        var body = new StackPanel { Margin = new Thickness(18, 14, 18, 18) };
        _engineFormat.Foreground = Quiet; _engineFormat.FontSize = 12;
        body.Children.Add(Studio.PageHeader("播放与录音", action: _engineFormat));
        var player = new StackPanel();

        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _open = Button("打开音频文件", () => _ = OpenAsync()); _open.MinWidth = 120; DockPanel.SetDock(_open, Dock.Right); fileRow.Children.Add(_open);
        var fileInfo = new StackPanel { Margin = new Thickness(0, 0, 20, 0) };
        _file.FontSize = 17; _file.FontWeight = FontWeights.SemiBold; _file.TextTrimming = TextTrimming.CharacterEllipsis; _file.Text = "选择要播放的本地音频";
        _sourceFormat.Foreground = Quiet; _sourceFormat.FontSize = 11; _sourceFormat.TextWrapping = TextWrapping.Wrap; _sourceFormat.Margin = new Thickness(0, 5, 0, 0); _sourceFormat.Text = "WAV / MP3 / FLAC / AAC / WMA · 可用格式取决于系统解码器";
        _sourceFormat.ToolTip = "文件栏显示解码音频的 Sample Rate 与声道数；播放输出统一为 Float32，不代表原文件位深。";
        fileInfo.Children.Add(_file); fileInfo.Children.Add(_sourceFormat); fileRow.Children.Add(fileInfo); player.Children.Add(fileRow);

        var counter = new DockPanel { Margin = new Thickness(0, 2, 0, 4), LastChildFill = false };
        _position.FontFamily = new FontFamily("Bahnschrift, Segoe UI"); _position.FontSize = 37; _position.FontWeight = FontWeights.Light; _position.Text = "00:00.000"; counter.Children.Add(_position);
        _duration.Foreground = Quiet; _duration.FontFamily = _position.FontFamily; _duration.FontSize = 18; _duration.Margin = new Thickness(15, 0, 0, 7); _duration.VerticalAlignment = VerticalAlignment.Bottom; _duration.Text = "/ 00:00.000"; counter.Children.Add(_duration);
        _playState.Foreground = Quiet; _playState.FontSize = 12; _playState.Margin = new Thickness(24, 0, 0, 10); _playState.VerticalAlignment = VerticalAlignment.Bottom; counter.Children.Add(_playState); player.Children.Add(counter);
        _seek.Margin = new Thickness(0, 0, 0, 10); _seek.ToolTip = "拖动定位；方向键微调位置";
        _seek.PreviewMouseLeftButtonDown += (_, _) => _seeking = true;
        _seek.PreviewMouseLeftButtonUp += (_, _) => CommitSeek();
        _seek.LostMouseCapture += (_, _) => { if (_seeking) CommitSeek(); };
        _seek.PreviewKeyUp += (_, e) => { if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown) CommitSeek(); };
        _seek.ValueChanged += (_, _) => { if (_seeking) _position.Text = Time(TimeSpan.FromSeconds(_seek.Value)); };
        player.Children.Add(_seek);

        var transport = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var controls = new WrapPanel();
        _play = Button("播放", () => Safe(_session.Player.Play)); _play.Content = Studio.SymbolLabel("play", "播放"); _play.MinWidth = 78; _play.Foreground = Accent;
        _pause = Button("暂停", () => Safe(_session.Player.Pause)); _pause.Content = Studio.SymbolLabel("pause", "暂停"); _pause.MinWidth = 75;
        _stop = Button("停止", () => Safe(_session.Player.Stop)); _stop.Content = Studio.SymbolLabel("stop", "停止"); _stop.MinWidth = 75;
        controls.Children.Add(_play); controls.Children.Add(_pause); controls.Children.Add(_stop);
        _loop.Margin = new Thickness(18, 0, 0, 0); _loop.VerticalAlignment = VerticalAlignment.Center;
        _loop.Click += (_, _) => _session.Player.Loop = _loop.IsChecked == true; controls.Children.Add(_loop);
        DockPanel.SetDock(controls, Dock.Left); transport.Children.Add(controls);
        _playHealth.Foreground = Quiet; _playHealth.FontSize = 11; _playHealth.TextWrapping = TextWrapping.Wrap; _playHealth.TextAlignment = TextAlignment.Right; _playHealth.VerticalAlignment = VerticalAlignment.Center;
        _playHealth.ToolTip = "Underrun 按每声道缺失的采样数累计，缺失部分补静音；不是所有声道相加的样本总数。"; transport.Children.Add(_playHealth); player.Children.Add(transport);

        var routing = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        routing.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); routing.ColumnDefinitions.Add(new() { Width = new GridLength(28) }); routing.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var target = new StackPanel(); target.Children.Add(Text("播放到输入通道", 12, FontWeights.SemiBold)); _input.Margin = new Thickness(0, 7, 0, 0); _input.DisplayMemberPath = nameof(Target.Name); _input.SelectionChanged += (_, _) => { if (!_refreshing && _input.SelectedItem is Target choice) _session.PlaybackTargetInputId = choice.Id; }; target.Children.Add(_input);
        target.ToolTip = "在混音台启用此输入的路由，即可送往一个或多个输出总线。"; routing.Children.Add(target);
        var gain = new StackPanel(); Grid.SetColumn(gain, 2);
        var gainHeading = new DockPanel(); _gainLabel.FontSize = 12; _gainLabel.Foreground = Accent; DockPanel.SetDock(_gainLabel, Dock.Right); gainHeading.Children.Add(_gainLabel); gainHeading.Children.Add(Text("播放增益", 12, FontWeights.SemiBold)); gain.Children.Add(gainHeading);
        _gain.Margin = new Thickness(0, 10, 0, 0); _gain.ValueChanged += (_, _) => { _session.PlaybackGainDb = (float)_gain.Value; _gainLabel.Text = _gain.Value.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB"; }; gain.Children.Add(_gain);
        var gainRange = new DockPanel(); var maximumGain = Text("+12 dB", 10, brush: Quiet); DockPanel.SetDock(maximumGain, Dock.Right); gainRange.Children.Add(maximumGain); gainRange.Children.Add(Text("−60 dB", 10, brush: Quiet)); gain.Children.Add(gainRange); routing.Children.Add(gain); player.Children.Add(routing);

        var mappings = new StackPanel();
        mappings.Children.Add(Text("为每个引擎声道选择文件中的来源；空声道输出静音。", 12, brush: Quiet, margin: new Thickness(0, 4, 0, 8)));
        mappings.Children.Add(_map);
        player.Children.Add(new Expander { Header = "文件声道映射", Content = mappings, Margin = new Thickness(0, 8, 0, 0) });

        var recorder = new StackPanel();
        body.Children.Add(Studio.Pair(Studio.Card(player), Studio.Card(recorder)));
        var recordHeading = new DockPanel();
        var recordingTitle = new StackPanel(); recordingTitle.Children.Add(Text("总线录音", 17, FontWeights.SemiBold)); recordingTitle.Children.Add(Text("按下开始后写入文件；多个总线按下列顺序交错为独立声道。", 11, brush: Quiet, margin: new Thickness(0, 5, 0, 0)));
        _recordState.FontSize = 12; _recordState.Foreground = Quiet; _recordState.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(_recordState, Dock.Right); recordHeading.Children.Add(_recordState); recordHeading.Children.Add(recordingTitle); recorder.Children.Add(recordHeading);
        _buses.Margin = new Thickness(0, 8, 0, 4); recorder.Children.Add(_buses);
        _recordFormat.Foreground = Quiet; _recordFormat.FontSize = 11; _recordFormat.TextWrapping = TextWrapping.Wrap; _recordFormat.Margin = new Thickness(0, 0, 0, 12); recorder.Children.Add(_recordFormat);

        var destination = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        _browse = Button("选择保存位置", BrowseRecordingPath); DockPanel.SetDock(_browse, Dock.Right); destination.Children.Add(_browse);
        _recordPath.Margin = new Thickness(0, 0, 10, 0); _recordPath.MinHeight = 32; _recordPath.VerticalContentAlignment = VerticalAlignment.Center; _recordPath.ToolTip = "WAVE 文件；超过 RIFF 大小限制时自动使用 RF64"; destination.Children.Add(_recordPath); recorder.Children.Add(destination);
        var recordControls = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _record = Button("●  开始录音", () => _ = ToggleRecordingAsync()); _record.MinWidth = 130; _record.Foreground = RecordRed; DockPanel.SetDock(_record, Dock.Right); recordControls.Children.Add(_record);
        var formatGroup = new WrapPanel(); formatGroup.Children.Add(Text("文件格式", 12, margin: new Thickness(0, 8, 12, 0)));
        _encoding.DisplayMemberPath = nameof(EncodingChoice.Name); _encoding.MinWidth = 140;
        _encoding.ItemsSource = new[] { new EncodingChoice(WaveSampleEncoding.Float32, "WAVE · Float32"), new EncodingChoice(WaveSampleEncoding.Pcm24, "WAVE · PCM24"), new EncodingChoice(WaveSampleEncoding.Pcm32, "WAVE · PCM32"), new EncodingChoice(WaveSampleEncoding.Pcm16, "WAVE · PCM16") };
        _encoding.ToolTip = "Float32：32-bit 浮点；PCM16 / PCM24 / PCM32：16 / 24 / 32-bit 整数。这里选择从本页开始的新录音的文件格式。";
        _encoding.SelectedIndex = 0; formatGroup.Children.Add(_encoding);
        _recordTime.FontFamily = new FontFamily("Bahnschrift, Segoe UI"); _recordTime.FontSize = 20; _recordTime.Text = "00:00.000"; _recordTime.Margin = new Thickness(12, 0, 0, 0); _recordTime.VerticalAlignment = VerticalAlignment.Center; formatGroup.Children.Add(_recordTime); recordControls.Children.Add(formatGroup); recorder.Children.Add(recordControls);
        _recordHealth.Foreground = Quiet; _recordHealth.FontSize = 11; _recordHealth.TextWrapping = TextWrapping.Wrap;
        _recordHealth.ToolTip = "samples/ch 表示每声道的采样数；所有声道共享同一采样时间轴，不乘以声道数。队列为等待磁盘写入的采样数；总线缺失为至少一条录音总线缺失时的采样数。"; recorder.Children.Add(_recordHealth);
        _notice.Foreground = Alert; _notice.FontSize = 12; _notice.TextWrapping = TextWrapping.Wrap; _notice.Margin = new Thickness(0, 18, 0, 0); body.Children.Add(_notice);
        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private async Task OpenAsync()
    {
        if (_busy || _disposed) return;
        var dialog = new OpenFileDialog { Title = "打开本地音频文件", CheckFileExists = true, Multiselect = false, Filter = "音频文件|*.wav;*.wave;*.mp3;*.flac;*.m4a;*.aac;*.wma;*.aif;*.aiff;*.mp4|WAVE 文件|*.wav;*.wave|所有文件|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        _busy = true; Notice("正在准备文件与播放缓冲…", false); RefreshStatus();
        try
        {
            await _session.Player.OpenAsync(dialog.FileName, _lifetime.Token);
            if (_disposed) return;
            Notice("文件已准备，按播放开始。", false); RefreshStatus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_disposed) Notice("无法打开文件：" + error.Message, true); }
        finally { _busy = false; if (!_disposed) RefreshStatus(); }
    }

    private void BrowseRecordingPath()
    {
        if (_recordBusy || _session.Recorder.GetStatus().IsRecording) return;
        var dialog = new SaveFileDialog { Title = "保存总线录音", Filter = "WAVE / RF64 文件|*.wav", DefaultExt = ".wav", AddExtension = true, OverwritePrompt = true, FileName = string.IsNullOrWhiteSpace(_recordPath.Text) ? "Auralis-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".wav" : Path.GetFileName(_recordPath.Text) };
        if (!string.IsNullOrWhiteSpace(_recordPath.Text)) dialog.InitialDirectory = Path.GetDirectoryName(_recordPath.Text);
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) { _recordPath.Text = dialog.FileName; _recordPath.ToolTip = dialog.FileName; _allowOverwrite = File.Exists(dialog.FileName); }
    }

    private async Task ToggleRecordingAsync()
    {
        if (_recordBusy || _disposed) return;
        bool stopping = _session.Recorder.GetStatus().IsRecording;
        if (!stopping)
        {
            if (_busSelectors.Values.All(x => x.IsChecked != true)) { Notice("请至少选择一个录音总线。", true); return; }
            if (string.IsNullOrWhiteSpace(_recordPath.Text)) BrowseRecordingPath();
            if (string.IsNullOrWhiteSpace(_recordPath.Text)) return;
            else if (File.Exists(_recordPath.Text) && !_allowOverwrite)
            {
                BrowseRecordingPath();
                if (File.Exists(_recordPath.Text) && !_allowOverwrite) return;
            }
        }
        _recordBusy = true; RefreshStatus();
        try
        {
            if (stopping) { await _session.StopRecordingAsync(); if (!_disposed) Notice("录音已停止，文件已完成写入。", false); }
            else
            {
                var ids = _busSelectors.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();
                var encoding = ((EncodingChoice)_encoding.SelectedItem).Value;
                await _session.StartRecordingAsync(_recordPath.Text, ids, encoding, overwrite: _allowOverwrite, cancellationToken: _lifetime.Token);
                _allowOverwrite = false;
                if (!_disposed) Notice("正在录制所选总线。", false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_disposed) Notice("录音操作失败：" + error.Message, true); }
        finally { _recordBusy = false; if (!_disposed) RefreshStatus(); }
    }

    public void RefreshFromConfiguration()
    {
        if (_disposed) return;
        Dispatcher.VerifyAccess();
        RefreshConfiguration();
        RefreshStatus();
    }

    private void RefreshConfiguration()
    {
        var configuration = _getConfiguration();
        _engineFormat.Text = $"引擎 {Rate(_session.SampleRate)} / {_session.ChannelsPerStrip} ch / Float32";
        _engineFormat.ToolTip = configuration.SampleRate != _session.SampleRate || configuration.ChannelsPerStrip != _session.ChannelsPerStrip
            ? $"待应用配置：{Rate(configuration.SampleRate)} / {configuration.ChannelsPerStrip} ch / Float32；媒体当前使用上方格式。" : "媒体按当前引擎采样率、每条通道的声道数与 Float32 内部格式处理；文件编码在录音格式中单独选择。";
        string signature = string.Join("|", configuration.Inputs.Select(x => x.Id + "=" + x.Name)) + ":" + string.Join("|", configuration.Outputs.Select(x => x.Id + "=" + OutputBusAddressing.GetAddress(configuration, x) + "=" + x.Name)) + ":" + configuration.ChannelsPerStrip + ":" + configuration.SampleRate;
        if (signature == _configurationSignature) return;
        _configurationSignature = signature;
        _refreshing = true;
        try
        {
            string selected = _session.PlaybackTargetInputId;
            _input.ItemsSource = configuration.Inputs.Select(x => new Target(x.Id, x.Name)).ToArray();
            _input.SelectedItem = _input.Items.Cast<Target>().FirstOrDefault(x => x.Id == selected) ?? _input.Items.Cast<Target>().FirstOrDefault();
            if (_input.SelectedItem is Target choice) _session.PlaybackTargetInputId = choice.Id;
            var checkedIds = _busSelectors.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            bool first = _busSelectors.Count == 0; _busSelectors.Clear(); _buses.Children.Clear();
            foreach (var bus in configuration.Outputs)
            {
                var selector = new CheckBox { Content = $"{OutputBusAddressing.GetAddress(configuration, bus)}   {bus.Name}", Tag = bus.Id, Margin = new Thickness(0, 0, 22, 8), IsChecked = checkedIds.Contains(bus.Id) || first }; first = false;
                selector.Click += (_, _) => RefreshRecordingFormat(); _busSelectors.Add(bus.Id, selector); _buses.Children.Add(selector);
            }
            RefreshRecordingFormat();
        }
        finally { _refreshing = false; }
    }

    private void RefreshRecordingFormat()
    {
        var selected = _busSelectors.Where(pair => pair.Value.IsChecked == true).ToArray();
        int perBus = _session.ChannelsPerStrip;
        int channels = selected.Length * perBus;
        string order = string.Join("；", selected.Select((pair, index) => $"{pair.Value.Content} → {index * perBus + 1}–{(index + 1) * perBus}"));
        _recordFormat.Text = channels == 0 ? "尚未选择录音总线" : $"{Rate(_session.SampleRate)} / {channels} ch  ·  {order}";
    }

    private void RefreshStatus()
    {
        if (_disposed) return;
        try
        {
            if (++_tick % 10 == 1) RefreshConfiguration();
            var play = _session.Player.GetStatus();
            bool loaded = play.State is not (AudioTransportState.Empty or AudioTransportState.Faulted);
            _open.IsEnabled = !_busy; _open.Content = _busy ? "正在打开…" : "打开音频文件";
            _play.IsEnabled = loaded && !_busy && play.State != AudioTransportState.Playing;
            _pause.IsEnabled = loaded && !_busy && play.State == AudioTransportState.Playing;
            _stop.IsEnabled = loaded && !_busy; _seek.IsEnabled = loaded && !_busy && play.Duration > TimeSpan.Zero;
            _playState.Text = _busy ? "正在准备" : State(play.State); _playState.Foreground = play.State == AudioTransportState.Playing ? Accent : Quiet;
            if (!_seeking && !_seek.IsMouseCaptureWithin) { _seek.Maximum = Math.Max(play.Duration.TotalSeconds, 0.001); _seek.Value = Math.Clamp(play.Position.TotalSeconds, 0, _seek.Maximum); _position.Text = Time(play.Position); }
            _duration.Text = "/ " + Time(play.Duration);
            if (play.FilePath is { } path) { _file.Text = Path.GetFileName(path); _file.ToolTip = path; _sourceFormat.Text = $"文件 {Rate(play.SourceSampleRate)} / {play.SourceChannels} ch  →  播放 {Rate(_session.Player.OutputSampleRate)} / {_session.Player.OutputChannels} ch / Float32"; }
            else if (!_busy) { _file.Text = "选择要播放的本地音频"; _file.ToolTip = null; _sourceFormat.Text = "WAV / MP3 / FLAC / AAC / WMA · 可用格式取决于系统解码器"; }
            _playHealth.Text = _session.RoutingError is { } routingError ? routingError : $"Underrun {play.UnderrunFrames:N0} samples/ch"; _playHealth.Foreground = play.UnderrunFrames > 0 || _session.RoutingError is not null ? Alert : Quiet;
            if (play.SourceChannels != _mapSourceChannels || _session.Player.OutputChannels != _mapOutputChannels || (play.FilePath ?? "") != _mapFile) RebuildChannelMap(play);
            if (!_gain.IsMouseCaptureWithin && Math.Abs(_gain.Value - _session.PlaybackGainDb) > 0.05) _gain.Value = _session.PlaybackGainDb;
            _loop.IsChecked = _session.Player.Loop;
            if (_input.SelectedItem is not Target currentTarget || currentTarget.Id != _session.PlaybackTargetInputId)
            {
                _refreshing = true;
                _input.SelectedItem = _input.Items.Cast<Target>().FirstOrDefault(target => target.Id == _session.PlaybackTargetInputId);
                _refreshing = false;
            }
            if (!string.IsNullOrWhiteSpace(play.Error)) Notice("播放错误：" + play.Error, true);

            var recording = _session.Recorder.GetStatus();
            _record.Content = _recordBusy ? "正在处理…" : recording.IsRecording ? "■  停止录音" : "●  开始录音";
            _record.IsEnabled = !_recordBusy; _browse.IsEnabled = !recording.IsRecording && !_recordBusy; _encoding.IsEnabled = !recording.IsRecording && !_recordBusy;
            foreach (var selector in _busSelectors.Values) selector.IsEnabled = !recording.IsRecording && !_recordBusy;
            _recordState.Text = recording.Error is not null ? "录音错误" : recording.IsRecording ? "● 正在录音" : recording.WrittenFrames > 0 ? "文件已写入" : "待机"; _recordState.Foreground = recording.Error is not null ? Alert : recording.IsRecording ? RecordRed : Quiet;
            _recordTime.Text = Time(recording.Duration);
            _recordHealth.Text = $"已写入 {recording.WrittenFrames:N0} samples/ch    队列 {recording.QueuedFrames:N0} samples/ch    丢失 {recording.DroppedFrames:N0} samples/ch    总线缺失 {recording.MissingBusFrames:N0} samples/ch";
            _recordHealth.Foreground = recording.DroppedFrames > 0 || recording.MissingBusFrames > 0 ? Alert : Quiet;
            if (recording.IsRecording) _recordFormat.Text = $"WAVE / RF64 · {Rate(recording.SampleRate)} / {recording.Channels} ch  ·  {recording.FilePath}";
            else RefreshRecordingFormat();
            if (!string.IsNullOrWhiteSpace(recording.Error)) Notice("录音错误：" + recording.Error, true);
        }
        catch (Exception error) { Notice("媒体状态不可用：" + error.Message, true); }
    }

    private void RebuildChannelMap(AudioPlaybackStatus status)
    {
        _mapSourceChannels = status.SourceChannels; _mapOutputChannels = _session.Player.OutputChannels; _mapFile = status.FilePath ?? "";
        _mapping = true; _channelSelectors.Clear(); _map.Children.Clear();
        try
        {
            if (status.SourceChannels == 0) { _map.Children.Add(Text("打开文件后可设置各声道来源。", 11, brush: Quiet)); return; }
            for (int channel = 0; channel < _mapOutputChannels; channel++)
            {
                var group = new StackPanel { Width = 140, Margin = new Thickness(0, 0, 12, 8) };
                group.Children.Add(Text($"引擎声道 {channel + 1}", 10, brush: Quiet, margin: new Thickness(0, 0, 0, 5)));
                var choices = new[] { new ChannelChoice(-1, "静音") }.Concat(Enumerable.Range(0, status.SourceChannels).Select(index => new ChannelChoice(index, $"文件声道 {index + 1}"))).ToArray();
                var selector = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(ChannelChoice.Name), SelectedValuePath = nameof(ChannelChoice.Value) };
                selector.SelectedValue = status.SourceChannels == 1 && channel < 2 ? 0 : channel < status.SourceChannels ? channel : -1;
                selector.SelectionChanged += (_, _) => ApplyChannelMap(); _channelSelectors.Add(selector); group.Children.Add(selector); _map.Children.Add(group);
            }
        }
        finally { _mapping = false; }
    }

    private void ApplyChannelMap()
    {
        if (_mapping) return;
        Safe(() => _session.Player.SetChannelMap(_channelSelectors.Select(selector => selector.SelectedItem is ChannelChoice choice ? choice.Value : -1).ToArray()));
    }

    private void CommitSeek()
    {
        _seeking = false;
        if (_seek.IsEnabled) Safe(() => _session.Player.Seek(TimeSpan.FromSeconds(_seek.Value)));
    }

    private void Safe(Action action) { try { action(); } catch (Exception error) { Notice(error.Message, true); } }
    private void Notice(string message, bool error) { _notice.Text = message; _notice.Foreground = error ? Alert : Quiet; }
    private static string Time(TimeSpan value) => value.TotalHours >= 1 ? $"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}" : $"{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}";
    private static string Rate(int value) => (value / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " kHz";
    private static string State(AudioTransportState state) => state switch { AudioTransportState.Empty => "未加载", AudioTransportState.Stopped => "已停止", AudioTransportState.Playing => "播放中", AudioTransportState.Paused => "已暂停", AudioTransportState.Completed => "播放完成", AudioTransportState.Faulted => "播放错误", _ => "" };
    private static TextBlock Text(string content, double size, FontWeight? weight = null, Brush? brush = null, Thickness? margin = null)
    {
        var text = new TextBlock { Text = content, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Margin = margin ?? new Thickness(0), TextWrapping = TextWrapping.Wrap };
        if (brush is not null) text.Foreground = brush; return text;
    }
    private static Button Button(string content, Action action)
    {
        var button = new Button { Content = content, Margin = new Thickness(0, 0, 7, 0), Padding = new Thickness(13, 7, 13, 7) }; button.Click += (_, _) => action(); return button;
    }
    private static ControlTemplate SliderTemplate() => (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="{x:Type Slider}">
          <Grid Height="24" Background="Transparent">
            <Track x:Name="PART_Track" Minimum="{TemplateBinding Minimum}" Maximum="{TemplateBinding Maximum}" Value="{Binding Value, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}" IsDirectionReversed="{TemplateBinding IsDirectionReversed}">
              <Track.DecreaseRepeatButton><RepeatButton Command="{x:Static Slider.DecreaseLarge}" Focusable="False"><RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="3" Background="#64E2C4" VerticalAlignment="Center" CornerRadius="1"/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
              <Track.Thumb><Thumb Width="11" Height="18" Background="#EDF2F8"><Thumb.Template><ControlTemplate TargetType="Thumb"><Border x:Name="Handle" Background="{TemplateBinding Background}" BorderBrush="#10141B" BorderThickness="1" CornerRadius="2"/><ControlTemplate.Triggers><Trigger Property="IsDragging" Value="True"><Setter TargetName="Handle" Property="Background" Value="#64E2C4"/></Trigger><Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Handle" Property="BorderBrush" Value="#64E2C4"/></Trigger></ControlTemplate.Triggers></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
              <Track.IncreaseRepeatButton><RepeatButton Command="{x:Static Slider.IncreaseLarge}" Focusable="False"><RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="3" Background="#333E4D" VerticalAlignment="Center" CornerRadius="1"/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
            </Track>
          </Grid>
          <ControlTemplate.Triggers><Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.35"/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _timer.Stop(); _lifetime.Cancel(); _lifetime.Dispose();
    }
}
