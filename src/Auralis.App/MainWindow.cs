using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Auralis.Core;
using Auralis.App.Controls;
using Microsoft.Win32;

namespace Auralis.App;

public sealed partial class MainWindow : Window
{
    private readonly AudioEngine _engine = new();
    private MixerConfiguration _configuration;
    private IReadOnlyList<AudioDeviceInfo> _devices = [];
    private readonly StackPanel _stripHost = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _routingGrid = new();
    private readonly List<Control> _topologyControls = [];
    private readonly Dictionary<string, CheckBox> _exclusiveControls = [];
    private readonly Dictionary<string, LedMeter> _meters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _routingInputLabels = new(StringComparer.Ordinal);
    private readonly TextBlock _status = Text("引擎已停止", 12, Muted);
    private readonly TextBlock _stats = Text("引擎时钟未运行", 12, Muted);
    private readonly TextBlock _notice = Text("", 12);
    private readonly TextBlock _driverState = Text("", 12);
    private readonly Button _startButton = Button("重启引擎");
    private readonly Button _stopButton = Button("停止");
    private readonly Button _refreshButton = Button("刷新设备");
    private readonly ComboBox _bufferChoice = new() { Width = 128 };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _meterDecayTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private bool _running;
    private bool _busy;
    private bool _rebuilding;
    private bool _closing;
    private bool _allowClose;
    private bool _dirty;
    private bool _smokeTesting;
    private readonly string? _startupWarning;

    private static readonly Brush Teal = Studio.Mint;
    private static readonly Brush Muted = Studio.Soft;
    private static readonly Brush Amber = Studio.Amber;
    private static readonly Brush Panel = Studio.Surface;

    public MainWindow()
    {
        Title = "Auralis Console · 音频工作站";
        Width = 1040; Height = 792; MinWidth = Math.Min(640, SystemParameters.WorkArea.Width); MinHeight = Math.Min(625, SystemParameters.WorkArea.Height);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"); FontSize = 13;
        Background = Studio.Canvas; Foreground = Studio.Ink; UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        System.Windows.Documents.Typography.SetNumeralAlignment(this, FontNumeralAlignment.Tabular);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _configuration = ProfileStore.LoadOrDefault(out _startupWarning);
        ConfigureWindowShell();
        Content = BuildLayout();
        ConnectAudioServices();
        _engine.StatusChanged += OnEngineStatus;
        _saveTimer.Tick += (_, _) => PersistQuietly();
        _meterDecayTimer.Tick += (_, _) => { if (!_running) { foreach (var meter in _meters.Values) meter.Clear(); _selectedActivity.Clear(); } };
        _meterDecayTimer.Start();
        RefreshDevices();
        RebuildMixer();
        SizeChanged += (_, _) => UpdateStripWidths();
        SourceInitialized += (_, _) => { if (_configuration.Control.MidiEnabled || _configuration.Control.HotkeysEnabled || _configuration.Control.Feedback.Enabled) EnsureControlWorkspace(); };
        UpdateActions();
        if (_startupWarning is not null) ShowNotice(_startupWarning, true);
        Closing += OnClosing;
        InitializeLifetime();
    }

    public void VerifyStartup()
    {
        _configuration.Validate();
        var visibleIds = _outputBank ? _configuration.Outputs.Select(item => item.Id).ToArray() : _configuration.Inputs.Select(item => item.Id).ToArray();
        if (_stripHost.Children.Count != visibleIds.Length || !_stripBorders.Keys.ToHashSet().SetEquals(visibleIds) || !visibleIds.Contains(_selectedId))
            throw new InvalidOperationException("混音台子选项卡未隔离对应的总线，或检查器选中了另一组选项卡的通道。");
        if (_meters.Count != visibleIds.Length)
            throw new InvalidOperationException("电平表数量与通道数不一致。");
        var expectedCells = _configuration.Outputs.Count + _configuration.Inputs.Count + _configuration.Inputs.Count * _configuration.Outputs.Count;
        if (_routingGrid.Children.Count != expectedCells) throw new InvalidOperationException("路由矩阵单元格数量与通道数不一致。");
        ArrangeSmokeSurface();
    }

    internal void ConfigureSmokeChannels(int inputs, int outputs)
    {
        _configuration = MixerConfiguration.CreateDefault(inputs, outputs);
        _media.Configure(_configuration.SampleRate, _configuration.ChannelsPerStrip, _configuration.BlockSize);
        RebuildMixer();
    }

    internal void BeginSmokeTesting() { _smokeTesting = true; _dirty = false; _saveTimer.Stop(); }

    internal void VerifyWorkspaces()
    {
        foreach (var key in _navigation.Select(item => item.Key).ToArray())
        {
            SwitchWorkspace(key);
            if (_workspace.Content is null) throw new InvalidOperationException($"工作区未创建：{key}");
            ArrangeSmokeSurface();
        }
        SwitchWorkspace("console"); VerifyStartup();
    }

    internal void SelectWorkspaceForSmoke(string key)
    {
        if (!_navigation.Any(item => item.Key == key)) throw new ArgumentException("不存在的工作区：" + key);
        SwitchWorkspace(key);
    }

    public void DisposeForSmokeTest()
    {
        _saveTimer.Stop(); _meterDecayTimer.Stop();
        RestoreSystemAudioRoutingOnExit();
        _engine.StatusChanged -= OnEngineStatus;
        DisposeServicesAsync().GetAwaiter().GetResult();
        _engine.Dispose();
    }

    public void SaveSnapshot(string path)
    {
        // Render the real WPF control tree used by the desktop window.
        var surface = (FrameworkElement)Content;
        ArrangeSmokeSurface();
        Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var fullPath = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var stream = File.Create(fullPath); encoder.Save(stream);
    }

    public void WriteDiagnostics(string path)
    {
        var fullPath = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var report = new
        {
            application = "Auralis",
            runtime = Environment.Version.ToString(),
            installedCounts = new { inputs = ProfileStore.ReadInstalledCounts().Inputs, outputs = ProfileStore.ReadInstalledCounts().Outputs },
            configuredInputs = _configuration.Inputs.Count,
            configuredOutputs = _configuration.Outputs.Count,
            routingCells = _configuration.Routes.Count,
            sampleRate = _configuration.SampleRate,
            channelsPerStrip = _configuration.ChannelsPerStrip,
            workspaceCount = _navigation.Count,
            actualMeterCount = _meters.Count,
            layout = GetLayoutDiagnostics(),
            media = new { player = _media.Player.GetStatus(), recorder = _media.Recorder.GetStatus() },
            network = _network.GetStatus(),
            state = _engine.GetStatus(),
            startupWarning = _startupWarning,
            deviceEnumerationMessage = _notice.Text,
            devices = _devices
        };
        File.WriteAllText(fullPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private Task StartEngineAsync() => StartEngineOnLaunchAsync();

    private Task StopEngineAsync() => StopEngineByRequestAsync();

    private void ConfigurationChanged()
    {
        if (_rebuilding || _closing) return;
        if (!_smokeTesting) { _dirty = true; _saveTimer.Stop(); _saveTimer.Start(); }
        QueueConfigurationApply();
    }

    private void OnEngineStatus(EngineStatus status)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_closing) return;
            // Notifications may wait behind an awaited stop/reopen. Always present the
            // current engine snapshot rather than resurrecting an earlier worker state.
            var current = _engine.GetStatus();
            var wasRunning = _running;
            _running = current.IsRunning;
            foreach (var reading in current.Inputs.Concat(current.Outputs)) { if (_meters.TryGetValue(reading.Id, out var meter)) meter.Update(reading.PeakLeft, reading.PeakRight, reading.Rms); if (reading.Id == _selectedId) _selectedActivity.Update(reading); }
            _stats.Text = $"Float32   ·   估算延迟 {current.LatencyMs:0.0} ms   ·   XRUN {current.Xruns}";
            RefreshDeviceFormatStatus(current);
            RefreshSystemAudioRoutingStatus(current);
            if (!_busy && !_driverRecoveryInProgress && !_driverRecoveryBlocked)
            {
                _status.Text = current.IsRunning ? current.Message : "引擎已停止";
                _status.Foreground = current.IsRunning ? Teal : Amber;
                if (wasRunning && !current.IsRunning && !string.IsNullOrWhiteSpace(current.Message)) ShowNotice(current.Message, true);
            }
            if (wasRunning != current.IsRunning) UpdateActions();
        });
    }

    private void UpdateActions()
    {
        bool busy = _busy || _driverRecoveryInProgress || _closing;
        _startButton.IsEnabled = !busy; _stopButton.IsEnabled = false; _refreshButton.IsEnabled = !busy;
        _driverRetryButton.IsEnabled = !busy;
        foreach (var control in _topologyControls) control.IsEnabled = !busy;
        foreach (var pair in _exclusiveControls) pair.Value.IsEnabled = !busy && !OutputBusAddressing.IsVirtual(_configuration, Output(pair.Key));
        UpdateTrayStatus();
    }

    private async Task ImportProfileAsync()
    {
        if (_busy) return;
        var dialog = new OpenFileDialog { Title = "导入 Auralis 场景", Filter = "Auralis 场景 (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try { var imported = ProfileStore.Import(dialog.FileName); ValidateNetworkConfigurationReplacement(imported); ApplyExternalConfiguration(imported); RefreshReplacedConfiguration(); _sceneName.Text = Path.GetFileNameWithoutExtension(dialog.FileName); ProfileStore.Save(_configuration); _dirty = false; ShowNotice($"已导入场景：{Path.GetFileName(dialog.FileName)}"); }
        catch (Exception ex) { ShowNotice($"导入失败：{ex.Message}", true); }
        await Task.CompletedTask;
    }

    private void ExportProfile()
    {
        var dialog = new SaveFileDialog { Title = "导出 Auralis 场景", FileName = "Auralis-scene.json", Filter = "Auralis 场景 (*.json)|*.json", DefaultExt = ".json", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try { ProfileStore.Export(_configuration, dialog.FileName); ShowNotice($"场景已导出：{dialog.FileName}"); }
        catch (Exception ex) { ShowNotice($"导出失败：{ex.Message}", true); }
    }

    private void SaveProfile()
    {
        try { ProfileStore.Save(_configuration); _dirty = false; _saveTimer.Stop(); ShowNotice("当前场景已保存，下次打开时自动恢复。"); }
        catch (Exception ex) { ShowNotice($"保存失败：{ex.Message}", true); }
    }

    private void PersistQuietly()
    {
        _saveTimer.Stop(); if (!_dirty) return;
        try { ProfileStore.Save(_configuration); _dirty = false; } catch (Exception ex) { ShowNotice($"自动保存失败：{ex.Message}", true); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (!_closing) HideToTray();
    }

    private ComboBox DevicePicker(List<DeviceOption> options, string? selectedId)
    {
        var combo = new ComboBox { ItemsSource = options, Tag = "strip", ToolTip = "选择设备后自动应用" };
        combo.SelectedItem = options.First(option => option.Id == selectedId); _topologyControls.Add(combo); return combo;
    }

    private static void AddMissingChoice(List<DeviceOption> options, string? id)
    {
        if (id is not null && options.All(option => option.Id != id)) options.Add(new DeviceOption(id, "设备不可用 · 请重新选择"));
    }

    private void ShowNotice(string text, bool warning = false) { _notice.Text = text; _notice.Foreground = warning ? Amber : Teal; }
    private static TextBlock Paragraph(string text, double size) => new() { Text = text, FontSize = size, Foreground = Muted, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.65, Margin = new Thickness(0, 8, 0, 0) };
    private static string GainText(float value) => value <= -60 ? "−60 dB" : $"{value:+0.0;-0.0;0.0} dB";
    private static string PanText(float value) => Math.Abs(value) < .01 ? "L       ●       R" : value < 0 ? $"L {Math.Abs(value) * 100:0}%" : $"R {value * 100:0}%";
    private static TextBlock Text(string text, double size, Brush? color = null, FontWeight? weight = null) => new() { Text = text, FontSize = size, Foreground = color ?? Studio.Ink, FontWeight = weight ?? FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
    private static Button Button(string text) => new() { Content = text };
    private static ToggleButton Toggle(string text, bool value) => new() { Content = text, IsChecked = value, MinHeight = 32, FontSize = 12 };
    private static SolidColorBrush Brush(string hex) { var result = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); result.Freeze(); return result; }
    private sealed record DeviceOption(string? Id, string Name) { public override string ToString() => Name; }
    private sealed record BufferOption(int Frames, int SampleRate) { public override string ToString() => $"{Frames} samples · {Frames * 1000.0 / SampleRate:0.00} ms"; }
    private sealed record SampleRateOption(int Hertz) { public override string ToString() => $"{Hertz / 1000.0:0.###} kHz"; }

}
