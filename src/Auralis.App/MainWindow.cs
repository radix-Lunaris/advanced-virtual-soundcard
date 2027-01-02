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

namespace Auralis.App;

public sealed partial class MainWindow : Window
{
    private readonly AudioEngine _engine = new();
    private MixerConfiguration _configuration;
    private IReadOnlyList<AudioDeviceInfo> _devices = [];
    private readonly List<Control> _topologyControls = [];
    private readonly Dictionary<string, CheckBox> _exclusiveControls = [];
    private readonly Dictionary<string, LedMeter> _meters = new(StringComparer.Ordinal);
    private readonly TextBlock _status = Text("引擎已停止", 12, Muted);
    private readonly TextBlock _stats = Text("引擎时钟未运行", 12, Muted);
    private readonly TextBlock _notice = Text("", 12);
    private readonly TextBlock _driverState = Text("", 12);
    private readonly Button _startButton = Button("重启引擎");
    private readonly Button _stopButton = Button("停止");
    private readonly Button _refreshButton = Button("刷新设备");
    private readonly ComboBox _bufferChoice = new() { Width = 128 };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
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

    public MainWindow() : this(false) { }

    internal MainWindow(bool deferConsole)
    {
        Title = $"Auralis {AppVersion.Current} · 音频工作站";
        Width = Math.Min(1360, SystemParameters.WorkArea.Width); Height = Math.Min(836, SystemParameters.WorkArea.Height); MinWidth = Math.Min(640, SystemParameters.WorkArea.Width); MinHeight = Math.Min(625, SystemParameters.WorkArea.Height);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"); FontSize = 13;
        Background = Studio.Canvas; Foreground = Studio.Ink; UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        System.Windows.Documents.Typography.SetNumeralAlignment(this, FontNumeralAlignment.Tabular);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _configuration = ProfileStore.LoadOrDefault(out _startupWarning);
        ConfigureWindowShell();
        ConnectAudioServices();
        _engine.StatusChanged += OnEngineStatus;
        _saveTimer.Tick += (_, _) => PersistQuietly();
        RefreshDevices();
        if (deferConsole) NormalizeLegacyBusAddresses(_configuration);
        else EnsureConsole();
        SizeChanged += (_, _) => UpdateStripWidths();
        UpdateActions();
        if (_startupWarning is not null) ShowNotice(_startupWarning, true);
        Closing += OnClosing;
        InitializeLifetime();
    }

    private void EnsureConsole()
    {
        if (Content is not null) return;
        Content = BuildLayout();
        RebuildMixer();
    }

    public void VerifyStartup()
    {
        _configuration.Validate();
        var ids = _configuration.Inputs.Select(i => i.Id).Concat(_configuration.Outputs.Select(o => o.Id)).ToHashSet();
        if (!_stripBorders.Keys.ToHashSet().SetEquals(ids) || !_meters.Keys.ToHashSet().SetEquals(ids) ||
            !ids.Contains(_selectedId) || _sendToggles.Count != _configuration.Inputs.Count * _configuration.Outputs.Count)
            throw new InvalidOperationException("输入、输出、电平或发送数量不一致。");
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
        _saveTimer.Stop();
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
            version = AppVersion.Current,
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

    private volatile bool _presenting;
    private int _statusPending;
    private long _lastBackgroundStatus;

    private void UpdatePresentation()
    {
        _presenting = IsVisible && WindowState != WindowState.Minimized && !_closing;
        UpdateWorkspacePolling();
        if (_presenting) OnEngineStatus(_engine.GetStatus());
    }

    private void OnEngineStatus(EngineStatus status)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        // Keep the safety check for system playback and stopped streams in the tray.
        // A delayed dispatcher only needs the newest snapshot.
        if (!_presenting && status.IsRunning)
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastBackgroundStatus) < 1000) return;
            Interlocked.Exchange(ref _lastBackgroundStatus, now);
        }
        if (Interlocked.Exchange(ref _statusPending, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _statusPending, 0);
            if (_closing) return;
            // Notifications may wait behind an awaited stop/reopen. Always present the
            // current engine snapshot rather than resurrecting an earlier worker state.
            var current = _engine.GetStatus();
            var wasRunning = _running;
            _running = current.IsRunning;
            RefreshSystemAudioRoutingStatus(current);
            if (_presenting)
            {
                if (ReferenceEquals(_workspace.Content, _consoleWorkspace)) RefreshLevels(current);
                else if (_workspace.Content is TopologyPage { IsLive: true } page) page.UpdateMeters(current);
                _stats.Text = $"Float32   ·   估算延迟 {current.LatencyMs:0.0} ms   ·   XRUN {current.Xruns}";
                RefreshDeviceFormatStatus(current);
            }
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
        // Configuration replacement can complete before its old strips are removed.
        foreach (var (id, toggle) in _exclusiveControls)
        {
            var output = _configuration.Outputs.Find(o => o.Id == id);
            toggle.IsEnabled = !busy && output is not null && output.DeviceId != "external" &&
                !OutputBusAddressing.IsVirtual(_configuration, output);
        }
        UpdateTrayStatus();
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
    private sealed record DeviceOption(string? Id, string Name)
    {
        public override string ToString() => Name;
        public string Compact => Name.StartsWith("自动 / ", StringComparison.Ordinal)
            ? CompactName(Name[5..]) : Name.StartsWith("仅内部混音", StringComparison.Ordinal) ? "仅内部混音" : Name;
    }

    private static string CompactName(string name) =>
        name.StartsWith("Auralis ", StringComparison.Ordinal) && VirtualDeviceNaming.TryParse(name, out _, out _) ? name[8..] : name;
    private sealed record BufferOption(int Frames, int SampleRate) { public override string ToString() => $"{Frames} samples · {Frames * 1000.0 / SampleRate:0.00} ms"; }
    private sealed record SampleRateOption(int Hertz) { public override string ToString() => $"{Hertz / 1000.0:0.###} kHz"; }

}
