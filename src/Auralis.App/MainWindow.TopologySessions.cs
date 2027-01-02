using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Auralis.Core.Control;

namespace Auralis.App;

public sealed partial class MainWindow
{
    // Lifespan is one topology view. No audio controls, processes or native icons are retained.
    private sealed class TopologySessions
    {
        private readonly Dictionary<string, string> _sources;
        private readonly Dictionary<string, SignalNode> _nodes;
        private readonly HashSet<string> _endpoints;
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        private readonly Dictionary<string, BitmapSource?> _icons = new(StringComparer.OrdinalIgnoreCase);
        private bool _reading;
        private int _generation;

        public TopologySessions(Dictionary<string, string> sources, Dictionary<string, SignalNode> nodes)
        {
            _sources = sources;
            _nodes = nodes;
            _endpoints = sources.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _timer.Tick += (_, _) => Refresh();
            foreach (var id in sources.Keys)
            {
                var button = nodes[id].AppsButton;
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (button.ContextMenu is not { } menu) return;
                    menu.PlacementTarget = button;
                    menu.Placement = PlacementMode.Bottom;
                    menu.IsOpen = true;
                };
            }
        }

        public void SetLive(bool live)
        {
            if (!live)
                foreach (var id in _sources.Keys)
                    if (_nodes[id].AppsButton.ContextMenu is { } menu) menu.IsOpen = false;
            if (live == _timer.IsEnabled || _endpoints.Count == 0) return;
            _generation++;
            if (!live) { _timer.Stop(); return; }
            _timer.Start();
            Refresh();
        }

        private sealed record Session(WindowsAudioSessionInfo Info, BitmapSource? Icon);
        private sealed record EndpointSessions(Session[] Sessions, string? Error);

        private static bool Playing(WindowsAudioSessionInfo s) =>
            s.IsActive && !s.IsMuted && s.Volume > 0 && s.Peak is >= SignalThreshold;

        private static string State(WindowsAudioSessionInfo s) => s.IsMuted || s.Volume == 0 ? "会话静音" :
            Playing(s) ? "正在发声" : s.IsActive && s.Peak is null ? "活动 · 电平不可读" : "当前无信号";

        private async void Refresh()
        {
            if (_reading || !_timer.IsEnabled) return;
            _reading = true;
            int ticket = _generation;
            try
            {
                var data = await Task.Run(() =>
                {
                    var snapshot = new WindowsAudioSessions().ReadSnapshot(_endpoints, includePeaks: true);
                    return snapshot.Endpoints.ToDictionary(e => e.Id, e => new EndpointSessions(e.Sessions
                        .GroupBy(s => (s.ProcessId, s.DisplayName)).Select(group => group
                            .OrderByDescending(Playing).ThenByDescending(s => s.IsActive && !s.IsMuted).First())
                        .OrderByDescending(Playing).ThenByDescending(s => s.IsActive && !s.IsMuted)
                        .ThenBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                        .Select(s => new Session(s, Icon(s.ProcessId))).ToArray(), e.Error), StringComparer.OrdinalIgnoreCase);
                });
                if (ticket != _generation) return;
                foreach (var (id, endpoint) in _sources)
                {
                    var current = data.GetValueOrDefault(endpoint);
                    Show(_nodes[id], current?.Sessions ?? [], current?.Error ?? (current is null ? "输入端点尚未就绪" : null));
                }
            }
            catch (Exception)
            {
                if (ticket == _generation)
                    foreach (var id in _sources.Keys) Show(_nodes[id], [], "暂时无法读取应用会话");
            }
            finally { _reading = false; }
        }

        private static void Show(SignalNode node, Session[] list, string? error = null)
        {
            var summary = string.Join("\n", list.Select(s =>
                $"{s.Info.DisplayName}   ·   PID {s.Info.ProcessId}   ·   {State(s.Info)}   {s.Info.Volume:P0}"));
            summary += "\n" + error;
            if (node.SessionSummary == summary) return;
            node.SessionSummary = summary;
            int playing = list.Count(s => Playing(s.Info));
            var panel = node.Apps;
            panel.Children.Clear();
            foreach (var session in list.Take(2))
            {
                var mark = Mark(session, 14);
                mark.Margin = new Thickness(0, 0, 3, 0);
                mark.Opacity = Playing(session.Info) ? 1 : .55;
                panel.Children.Add(mark);
            }
            panel.Children.Add(Studio.Label(error != null && list.Length == 0 ? "应用 · 暂不可读 ▾" :
                playing > 0 ? $"发声 {playing} / {list.Length} ▾" : $"应用 {list.Length} ▾", 11,
                playing > 0 ? Studio.Mint : Studio.Soft));
            var button = node.AppsButton;
            button.ToolTip = "查看全部应用；发声按 Windows 会话峰值抽样判断，每秒更新。\n" +
                (list.Length == 0 ? error ?? "此输入当前没有应用会话" : summary);
            System.Windows.Automation.AutomationProperties.SetName(button, $"查看全部 {list.Length} 个应用，{playing} 个正在发声");
            var menu = button.ContextMenu ??= new ContextMenu();
            menu.Items.Clear();
            var contents = new StackPanel { MinWidth = 270, MaxWidth = 380 };
            var heading = Studio.Label($"正在发声 {playing}   /   全部应用 {list.Length}", 13, Studio.Ink, true);
            heading.Margin = new Thickness(0, 0, 0, 4);
            contents.Children.Add(heading);
            var hint = Studio.Label("Windows 会话峰值 · 每秒更新", 11, Studio.Soft);
            hint.Margin = new Thickness(0, 0, 0, 9);
            contents.Children.Add(hint);
            if (error != null)
            {
                var message = Studio.Label(error, 11.5, Studio.Amber);
                message.MaxWidth = 360; message.TextWrapping = TextWrapping.Wrap;
                contents.Children.Add(message);
            }
            if (list.Length == 0 && error == null) contents.Children.Add(Studio.Label("此输入当前没有应用会话", 12, Studio.Soft));
            var rows = new StackPanel();
            foreach (var session in list)
            {
                var info = session.Info;
                var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
                var icon = Mark(session, 22);
                icon.Margin = new Thickness(0, 2, 10, 0);
                icon.VerticalAlignment = VerticalAlignment.Top;
                row.Children.Add(icon);
                var text = new StackPanel();
                var title = Studio.Label(info.DisplayName, 12.5, Studio.Ink, true);
                title.MaxWidth = 328; title.TextWrapping = TextWrapping.Wrap;
                text.Children.Add(title);
                text.Children.Add(Studio.Label($"{State(info)}  ·  PID {info.ProcessId}  ·  音量 {info.Volume:P0}", 11,
                    Playing(info) ? Studio.Mint : info.IsMuted || info.Volume == 0 ? Studio.ColorOf("#FF868C") : Studio.Soft));
                row.Children.Add(text);
                rows.Children.Add(row);
            }
            contents.Children.Add(new ScrollViewer
            {
                Content = rows, MaxHeight = 330, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false
            });
            menu.Items.Add(new MenuItem { Header = contents, StaysOpenOnClick = true });
        }

        private static FrameworkElement Mark(Session session, int size) => session.Icon != null
            ? new Image { Source = session.Icon, Width = size, Height = size }
            : Studio.Icon(session.Info.IsSystemSounds ? "devices" : "apps", size, Studio.Soft);

        private BitmapSource? Icon(uint pid)
        {
            if (pid is 0 or > int.MaxValue) return null;
            nint handle = 0;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (process.MainModule?.FileName is not { Length: > 0 } path) return null;
                if (_icons.TryGetValue(path, out var cached)) return cached;
                if (_icons.Count == 32) _icons.Clear();
                if (ExtractIconEx(path, 0, 0, out handle, 1) != 1 || handle == 0) return _icons[path] = null;
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                bitmap.Freeze();
                return _icons[path] = bitmap;
            }
            catch (Exception) { return null; } // Some system sessions do not permit module lookup.
            finally { if (handle != 0) DestroyIcon(handle); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(string path, int index, nint large, out nint small, uint count);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(nint icon);
    }
}
