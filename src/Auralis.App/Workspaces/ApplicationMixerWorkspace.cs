using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Auralis.Core.Control;

namespace Auralis.App.Workspaces;

/// <summary>A live view of documented Windows application-session volume controls.</summary>
public sealed class ApplicationMixerWorkspace : UserControl, IDisposable
{
    private readonly WindowsAudioSessions _sessions;
    private readonly StackPanel _endpoints = new();
    private readonly TextBox _search = new() { Width = 166, ToolTip = "筛选应用或播放端点" };
    private readonly CheckBox _activeOnly = new() { Content = "仅活动会话", VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _automatic = new() { Content = "自动刷新", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _summary = new(), _status = new();
    private readonly Button _refresh = new() { Content = "刷新会话", Padding = new Thickness(15, 7, 15, 7) };
    private readonly DispatcherTimer _refreshTimer;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly List<SessionRow> _rows = [];
    private WindowsAudioSessionSnapshot? _snapshot;
    private bool _reading, _disposed;
    private int _pendingWrites;
    private static readonly Brush Quiet = ColorBrush("#929BA7"), Edge = ColorBrush("#37404D"), Recess = ColorBrush("#141921"),
        Accent = ColorBrush("#64E2C4"), Alert = ColorBrush("#F4B15D"), Ink = ColorBrush("#E1E5EB");

    public ApplicationMixerWorkspace() : this(new WindowsAudioSessions()) { }

    public ApplicationMixerWorkspace(WindowsAudioSessions sessions)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        Content = Build();
        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background,
            async (_, _) => { if (_automatic.IsChecked == true && !IsEditing) await RefreshAsync(false); }, Dispatcher);
        _refreshTimer.Stop();
        Loaded += async (_, _) => { if (_disposed) return; _refreshTimer.Start(); await RefreshAsync(true); };
        Unloaded += (_, _) => _refreshTimer.Stop();
    }

    private bool IsEditing => _pendingWrites != 0 || _rows.Any(x => x.Delay.IsEnabled || x.Volume.IsMouseCaptureWithin || x.Volume.IsKeyboardFocusWithin);

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 12), LastChildFill = true };
        _refresh.Click += async (_, _) => await RefreshAsync(true);
        root.Children.Add(Studio.PageHeader("应用混音器", "按播放设备调节每个应用的音量和静音。", _refresh));
        var toolbar = new StackPanel { Margin = new Thickness(0, 0, 0, 12) }; DockPanel.SetDock(toolbar, Dock.Top);
        var filters = new WrapPanel { VerticalAlignment = VerticalAlignment.Center }; toolbar.Children.Add(filters);
        filters.Children.Add(Studio.Label("筛选   ", 12, Quiet));
        _activeOnly.Foreground = _automatic.Foreground = Ink; _refresh.Foreground = Ink; _refresh.Background = Recess; _refresh.BorderBrush = Edge;
        _search.Foreground = Ink; _search.Background = Recess; _search.BorderBrush = Edge; _search.CaretBrush = Accent;
        _search.Margin = new Thickness(0, 0, 16, 0); _search.Padding = new Thickness(9, 6, 9, 6); AutomationProperties.SetName(_search, "筛选应用或端点");
        _search.TextChanged += (_, _) => Render(); filters.Children.Add(_search);
        _activeOnly.Margin = new Thickness(0, 0, 16, 0); _activeOnly.Click += (_, _) => Render(); filters.Children.Add(_activeOnly); filters.Children.Add(_automatic);
        _summary.Margin = new Thickness(0, 12, 0, 0); _summary.FontSize = 12; _summary.TextWrapping = TextWrapping.Wrap; _summary.Foreground = Quiet; _summary.VerticalAlignment = VerticalAlignment.Center; _summary.Text = "正在读取 Windows 音频会话…"; toolbar.Children.Add(_summary); root.Children.Add(toolbar);
        var footer = new StackPanel { Margin = new Thickness(0, 14, 0, 0) }; DockPanel.SetDock(footer, Dock.Bottom);
        _status.Foreground = Quiet; _status.TextWrapping = TextWrapping.Wrap; _status.FontSize = 12; footer.Children.Add(_status);
        footer.Children.Add(Text("音量作用于应用当前会话。若需让应用进入 Auralis，请在应用或 Windows 声音设置中选择对应虚拟播放端点。", 11, null, Quiet));
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = _endpoints, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        return root;
    }

    private async Task RefreshAsync(bool explicitRefresh)
    {
        if (_disposed || _reading || (!explicitRefresh && IsEditing)) return;
        if (_pendingWrites != 0) { if (explicitRefresh) Status("正在应用会话音量，完成后会刷新。"); return; }
        _reading = true; _refresh.IsEnabled = false;
        try
        {
            var snapshot = await Task.Run(_sessions.ReadSnapshot);
            if (_disposed) return;
            // Keep a drag or keyboard adjustment intact if it began during enumeration.
            if (IsEditing) return;
            _snapshot = snapshot; Render();
            var failed = snapshot.Endpoints.Count(x => x.Error is not null);
            Status(failed == 0 ? $"上次刷新 {snapshot.CapturedAt:HH:mm:ss} · 自动刷新间隔 2 秒" : $"已读取会话；{failed} 个端点有部分读取错误，详情见对应端点。", failed != 0);
        }
        catch (Exception error) { if (!_disposed) Status(error.Message, true); }
        finally { _reading = false; if (!_disposed) _refresh.IsEnabled = true; }
    }

    private void Render()
    {
        foreach (var row in _rows) row.Delay.Stop(); _rows.Clear(); _endpoints.Children.Clear();
        if (_snapshot is null) return;
        int all = _snapshot.Sessions.Count, active = _snapshot.Sessions.Count(x => x.IsActive), visible = 0;
        _summary.Text = $"{_snapshot.Endpoints.Count} 个端点  /  {all} 个会话  /  {active} 个活动会话";
        string query = _search.Text.Trim();
        foreach (var endpoint in _snapshot.Endpoints)
        {
            var sessions = endpoint.Sessions.Where(x => (_activeOnly.IsChecked != true || x.IsActive) &&
                (query.Length == 0 || x.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) || endpoint.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || x.ProcessId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal))).ToArray();
            if (sessions.Length == 0 && (query.Length != 0 || _activeOnly.IsChecked == true) && endpoint.Error is null) continue;
            visible += sessions.Length;
            var card = new StackPanel();
            var cardHead = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var count = Text($"{sessions.Length} 个会话", 11, null, Quiet); DockPanel.SetDock(count, Dock.Right); cardHead.Children.Add(count);
            var title = Text(endpoint.Name, 14, FontWeights.SemiBold); title.TextTrimming = TextTrimming.CharacterEllipsis; title.ToolTip = endpoint.Id; cardHead.Children.Add(title); card.Children.Add(cardHead);
            if (endpoint.Error is not null) { var error = Text(endpoint.Error, 11, null, Alert); error.TextWrapping = TextWrapping.Wrap; error.Margin = new Thickness(0, 0, 0, 10); card.Children.Add(error); }
            if (sessions.Length == 0) card.Children.Add(Text("此端点尚无应用会话。应用开始播放后会在这里出现。", 12, null, Quiet));
            else
            {
                var labels = RowGrid(); labels.Children.Add(Cell(Text("应用 / 进程", 10, FontWeights.SemiBold, Quiet), 0)); labels.Children.Add(Cell(Text("会话状态", 10, FontWeights.SemiBold, Quiet), 1)); labels.Children.Add(Cell(Text("音量", 10, FontWeights.SemiBold, Quiet), 2)); card.Children.Add(labels);
                foreach (var info in sessions) card.Children.Add(BuildSession(info));
            }
            _endpoints.Children.Add(new Border { Child = card, Background = Studio.Surface, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 14, 16, 12), Margin = new Thickness(0, 0, 0, 12) });
        }
        if (_endpoints.Children.Count == 0)
        {
            var empty = new StackPanel { Margin = new Thickness(20, 42, 20, 20) }; empty.Children.Add(Text(_snapshot.Endpoints.Count == 0 ? "没有可用的播放端点" : "没有符合筛选条件的会话", 18, FontWeights.SemiBold));
            var hint = Text(_snapshot.Endpoints.Count == 0 ? "连接播放设备或安装 Auralis 虚拟驱动后刷新。" : "清空筛选或取消“仅活动会话”以查看暂停中的应用。", 12, null, Quiet); hint.Margin = new Thickness(0, 8, 0, 0); empty.Children.Add(hint); _endpoints.Children.Add(Studio.Card(empty, 24));
        }
        if (query.Length != 0 || _activeOnly.IsChecked == true) _summary.Text += $"  /  显示 {visible}";
    }

    private UIElement BuildSession(WindowsAudioSessionInfo info)
    {
        var grid = RowGrid(); grid.Margin = new Thickness(0, 8, 0, 8);
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var title = Text(info.DisplayName, 13, FontWeights.Medium); title.TextTrimming = TextTrimming.CharacterEllipsis; title.ToolTip = info.SessionInstanceId; name.Children.Add(title);
        name.Children.Add(Text(info.IsSystemSounds ? "WINDOWS SYSTEM" : $"PID {info.ProcessId}", 10, null, Quiet)); grid.Children.Add(Cell(name, 0));
        var state = Text(info.IsActive ? "● 活动" : "○ 空闲", 11, null, info.IsActive ? Accent : Quiet); state.VerticalAlignment = VerticalAlignment.Center; state.ToolTip = "Windows 报告的会话运行状态；活动会话仍可能输出静音样本。"; grid.Children.Add(Cell(state, 1));
        var volume = new Slider { Minimum = 0, Maximum = 100, Value = info.Volume * 100, SmallChange = 1, LargeChange = 5, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MinWidth = 85 };
        AutomationProperties.SetName(volume, $"{info.DisplayName} 在 {info.EndpointName} 的音量");
        var percent = Text($"{info.Volume * 100:0}%", 12, null, Ink); percent.Width = 45; percent.TextAlignment = TextAlignment.Right; percent.VerticalAlignment = VerticalAlignment.Center;
        var mute = new CheckBox { Content = "静音", Foreground = Ink, IsChecked = info.IsMuted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) }; AutomationProperties.SetName(mute, $"{info.DisplayName} 静音");
        var controls = new Grid(); controls.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); controls.ColumnDefinitions.Add(new() { Width = new GridLength(72) });
        controls.Children.Add(volume); Grid.SetColumn(percent, 1); controls.Children.Add(percent); Grid.SetColumn(mute, 2); controls.Children.Add(mute); grid.Children.Add(Cell(controls, 2));
        var row = new SessionRow(info, volume, mute, new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) }); _rows.Add(row);
        row.Delay.Tick += async (_, _) => { row.Delay.Stop(); await CommitAsync(row, (float)(volume.Value / 100), null); };
        volume.ValueChanged += (_, _) => { percent.Text = $"{volume.Value:0}%"; row.Delay.Stop(); row.Delay.Start(); };
        mute.Click += async (_, _) => await CommitAsync(row, null, mute.IsChecked == true);
        return new Border { Child = grid, BorderBrush = Edge, BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    private async Task CommitAsync(SessionRow row, float? volume, bool? mute)
    {
        if (_disposed) return;
        _pendingWrites++;
        try
        {
            await _writes.WaitAsync();
            try
            {
                if (_disposed) return;
                await Task.Run(() =>
                {
                    if (volume.HasValue) _sessions.SetVolume(row.Info.EndpointId, row.Info.SessionInstanceId, volume.Value);
                    if (mute.HasValue) _sessions.SetMute(row.Info.EndpointId, row.Info.SessionInstanceId, mute.Value);
                });
                if (!_disposed) Status($"已更新 {row.Info.DisplayName} · {row.Info.EndpointName}");
            }
            finally { _writes.Release(); }
        }
        catch (Exception error)
        {
            if (!_disposed)
            {
                row.Volume.IsEnabled = row.Mute.IsEnabled = false;
                Status($"{row.Info.DisplayName}：{error.Message} 刷新后可重试。", true);
            }
        }
        finally { _pendingWrites--; }
    }

    private void Status(string text, bool error = false) { _status.Text = text; _status.Foreground = error ? Alert : Quiet; }
    private static Grid RowGrid()
    {
        var grid = new Grid(); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1.1, GridUnitType.Star), MinWidth = 110 });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(82) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1.5, GridUnitType.Star), MinWidth = 210 }); return grid;
    }
    private static UIElement Cell(UIElement element, int column) { Grid.SetColumn(element, column); return element; }
    private static TextBlock Text(string value, double size, FontWeight? weight = null, Brush? color = null) => new() { Text = value, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = color ?? Ink };
    private static Brush ColorBrush(string value) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)); brush.Freeze(); return brush; }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _refreshTimer.Stop(); foreach (var row in _rows) row.Delay.Stop(); _rows.Clear();
        // Pending operations release the semaphore themselves; no COM references are retained.
    }
    private sealed record SessionRow(WindowsAudioSessionInfo Info, Slider Volume, CheckBox Mute, DispatcherTimer Delay);
}
