using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private Func<IReadOnlyList<ChannelLabel>> _readChannelLabels = WindowsChannelLabels.Read;

    private string VirtualLabel(string canonical)
    {
        if (!VirtualDeviceNaming.TryParse(canonical, out var role, out int index)) return canonical;
        var actual = _devices.FirstOrDefault(d => d.IsCapture == (role == VirtualDeviceRole.Bus) &&
            VirtualDeviceNaming.MatchesExpectedName(d.IdentityName, canonical))?.Name;
        if (actual is null) return canonical;
        if (!(actual.EndsWith(')') || actual.EndsWith('）')) ||
            !VirtualDeviceNaming.TryParse(actual, out var namedRole, out int namedIndex) ||
            namedRole != role || namedIndex != index) return actual;
        int split = actual.LastIndexOf(actual.EndsWith(')') ? '(' : '（');
        if (split <= 0) return actual;
        var label = actual[..split].TrimEnd();
        return label is "播放" or "录音" or "SinkDescription Sample" ? canonical : label;
    }

    private UIElement BuildSettingsWorkspace()
    {
        var page = new DockPanel { Margin = new Thickness(20, 14, 20, 16), Tag = "settings" };
        var heading = new StackPanel();
        DockPanel.SetDock(heading, Dock.Top);
        page.Children.Add(heading);
        heading.Children.Add(Studio.PageHeader("设置"));
        heading.Children.Add(Studio.Label("Auralis v" + AppVersion.Current, 13, Studio.Soft));
        heading.Children.Add(BuildStartupPanel());
        var title = Studio.Label("Windows 通道名称", 17, Studio.Ink, true);
        title.Margin = new Thickness(2, 14, 0, 0);
        heading.Children.Add(title);
        page.Children.Add(BuildChannelNames());
        return page;
    }

    private UIElement BuildChannelNames()
    {
        IReadOnlyList<ChannelLabel> labels;
        try { labels = _readChannelLabels(); }
        catch (Exception ex) { return Studio.Label("无法读取系统通道名，请刷新设备。" + ex.Message, 13, Amber); }
        if (labels.Count == 0) return Studio.Label("未找到可用的 Auralis 虚拟端点。安装驱动后请刷新设备。", 13, Muted);

        var page = new DockPanel();
        var summary = Studio.Label("", 13, Muted);
        var defaults = Button("恢复默认名称");
        defaults.Margin = new Thickness(0, 0, 8, 0);
        var cancel = Button("撤销编辑");
        var apply = Studio.ActionButton("restart", "应用并重载");
        apply.Margin = new Thickness(10, 0, 0, 0);
        var toolbar = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(toolbar, Dock.Bottom);
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        toolbar.Children.Add(apply);
        toolbar.Children.Add(cancel);
        DockPanel.SetDock(defaults, Dock.Right);
        toolbar.Children.Add(defaults);
        toolbar.Children.Add(summary);
        page.Children.Add(toolbar);
        var guide = Studio.Label((labels.Any(x => x.LegacyDefault) ? "旧版驱动可点“默认”切换为英文名。悬停查看系统原名。" : "") +
            "括号内为驱动接口名，修改不影响混音台别名和路由。", 12, Studio.Soft);
        guide.TextWrapping = TextWrapping.Wrap;
        guide.Margin = new Thickness(2, 4, 0, 14);
        DockPanel.SetDock(guide, Dock.Top);
        page.Children.Add(guide);

        var resetLegacy = new HashSet<ChannelLabel>();
        var fields = new List<(ChannelLabel Label, TextBox Box)>();
        ChannelEdit[] Changes() => fields.Select(f => new ChannelEdit(f.Label.Role, f.Label.Index, f.Label.Description,
            f.Label.DescriptionFor(f.Box.Text, resetLegacy.Contains(f.Label)))).Where(e => e.Before != e.After).ToArray();

        void Update()
        {
            var edits = Changes();
            defaults.IsEnabled = fields.Any(f => f.Box.Text != f.Label.DefaultName || (f.Label.LegacyDefault && !resetLegacy.Contains(f.Label)));
            cancel.IsEnabled = edits.Length != 0;
            apply.IsEnabled = cancel.IsEnabled && !_smokeTesting;
            summary.Text = edits.Length == 0 ? "没有待应用的修改" : $"已修改 {edits.Length} 个通道，应用时音频会短暂中断";
            summary.Foreground = edits.Length == 0 ? Muted : Teal;
            try { foreach (var change in edits) change.Validate(); }
            catch (ArgumentException error)
            {
                summary.Text = error.Message;
                summary.Foreground = Amber;
                apply.IsEnabled = false;
            }
        }

        var refreshPreviews = new List<Action>();
        Border Column(VirtualDeviceRole role, string caption, Brush accent)
        {
            var panel = new StackPanel();
            var group = labels.Where(x => x.Role == role).OrderBy(x => x.Index).ToArray();
            var title = Studio.Label($"{caption}   {group.Length:00}", 15, accent, true);
            title.Margin = new Thickness(0, 0, 0, 10);
            panel.Children.Add(title);
            foreach (var label in group)
            {
                var line = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
                var tag = Studio.Label($"{label.Index:00}", 13, accent, true);
                tag.Width = 35;
                tag.ToolTip = label.DefaultName;
                line.Children.Add(tag);
                var reset = Button("默认");
                reset.Margin = new Thickness(9, 0, 0, 0);
                reset.VerticalAlignment = VerticalAlignment.Center;
                reset.ToolTip = $"恢复为 {label.DefaultName}";
                AutomationProperties.SetName(reset, reset.ToolTip.ToString());
                DockPanel.SetDock(reset, Dock.Right);
                line.Children.Add(reset);
                var body = new StackPanel();
                var box = new TextBox { Text = label.DisplayName, ToolTip = label.WindowsName, MaxLength = 48, FontSize = 13, MinHeight = 32 };
                AutomationProperties.SetName(box, label.DefaultName + " 系统名称");
                var preview = Studio.Label("", 11.5, Muted);
                preview.Margin = new Thickness(3, 3, 0, 0);
                fields.Add((label, box));
                void Preview()
                {
                    string next = label.DescriptionFor(box.Text, resetLegacy.Contains(label));
                    bool changed = label.Description != next;
                    var windowsName = changed ? $"{next} ({label.AdapterName})" : label.WindowsName;
                    preview.Text = next.Length == 0 ? "请输入通道名" : !changed && label.LegacyDefault
                        ? "Windows 正在使用旧版名称" : windowsName;
                    preview.ToolTip = windowsName;
                    preview.Foreground = changed ? accent : Muted;
                    reset.IsEnabled = box.Text != label.DefaultName || (label.LegacyDefault && !changed);
                }
                reset.Click += (_, _) =>
                {
                    if (label.LegacyDefault) resetLegacy.Add(label);
                    box.Text = label.DefaultName;
                    Preview();
                    Update();
                };
                box.TextChanged += (_, _) => { if (box.Text != label.DefaultName) resetLegacy.Remove(label); Preview(); Update(); };
                refreshPreviews.Add(Preview);
                Preview();
                body.Children.Add(box);
                body.Children.Add(preview);
                line.Children.Add(body);
                panel.Children.Add(line);
            }
            return Studio.Card(panel);
        }
        var groups = Studio.Pair(Column(VirtualDeviceRole.Input, "虚拟输入", Teal),
            Column(VirtualDeviceRole.Bus, "虚拟输出", Studio.Violet), 740);
        page.Children.Add(new ScrollViewer { Content = groups, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        void Restore(bool reset)
        {
            resetLegacy.Clear();
            foreach (var (label, box) in fields)
            {
                if (reset && label.LegacyDefault) resetLegacy.Add(label);
                box.Text = reset ? label.DefaultName : label.DisplayName;
            }
            foreach (var preview in refreshPreviews) preview();
            Update();
        }
        defaults.Click += (_, _) => Restore(true);
        cancel.Click += (_, _) => Restore(false);
        apply.Click += async (_, _) =>
        {
            var changes = Changes();
            if (_smokeTesting || _closing || _driverRecoveryInProgress || _busy || changes.Length == 0) return;
            if (MessageBox.Show(this, $"将修改 {changes.Length} 个 Windows 通道名并重载相应驱动。\n音频会短暂中断，并可能需要管理员授权。继续吗？",
                "应用系统通道名", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { await ApplyChannelNamesAsync(changes); }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) { ShowNotice("已取消重载授权，编辑内容已保留。"); }
            catch (Exception e) { ShowNotice("通道名称未能完成更新。" + e.Message, true); }
        };
        Update();
        return page;
    }

    private async Task ApplyChannelNamesAsync(ChannelEdit[] edits)
    {
        if (_smokeTesting || _closing || _busy || _driverRecoveryInProgress || edits.Length == 0) return;
        var data = ChannelEdit.Encode(edits);
        bool hooks = _hasCustomHooks();
        if (hooks) CustomHooks.ValidateFiles();
        bool resume = false, refresh = false;
        _driverRecoveryInProgress = true;
        IsEnabled = false;
        UpdateActions();
        try
        {
            await (_configurationApplies?.DrainAsync() ?? Task.CompletedTask);
            await _engineTransitions.WaitAsync();
            try
            {
                if (_closing) return;
                var state = await _driverRecoveryClient.ReadStatusAsync();
                if (state is not { Ready: true, RebootRequired: false })
                    throw new InvalidOperationException(state?.DescribeFailure() ?? "请先完整安装驱动和新版安装助手。");
                var current = _readChannelLabels();
                if (edits.Any(e => !current.Any(x => x.Role == e.Role && x.Index == e.Index && x.Description == e.Before)))
                    throw new InvalidOperationException("端点状态已改变，请刷新设备后重新编辑。");
                if (_closing) return;
                resume = _engine.GetStatus().IsRunning;
                if (resume) await _engine.StopAsync();
                if (_closing) return;
                _status.Text = "正在应用通道名并重载驱动…";
                int code = await _driverRecoveryClient.RenameChannelsAsync(data, hooks);
                refresh = true;
                if (_closing) return;
                var after = await _driverRecoveryClient.ReadStatusAsync();
                if (after is not { Ready: true, RebootRequired: false })
                {
                    resume = false;
                    ShowDriverRecoveryFailure(after, "驱动尚未恢复，请检查设备状态。");
                    return;
                }
                _driverRecoveryBlocked = false;
                _driverRetryButton.Visibility = Visibility.Collapsed;
                if (code != 0) throw new InvalidOperationException($"重载或自定义命令失败（退出码 {code}），请核对重新读取的名称。");
                var actual = _readChannelLabels();
                if (!edits.All(e => actual.Any(x => x.Role == e.Role && x.Index == e.Index && x.Description == e.After)))
                    throw new InvalidOperationException("Windows 未确认全部名称，请刷新设备核对。");
            }
            finally { _engineTransitions.Release(); }
        }
        finally
        {
            _driverRecoveryInProgress = false;
            try
            {
                if (!_closing && refresh) { RefreshDevices(); RebuildMixer(); RefreshDeviceSettingsFromConfiguration(); }
            }
            finally
            {
                try { if (resume && !_closing) await StartEngineWithoutDriverRecoveryAsync(); }
                finally
                {
                    IsEnabled = true;
                    if (!_closing && !_driverRecoveryBlocked && !_engine.GetStatus().IsRunning) _status.Text = "引擎已停止";
                    UpdateActions();
                }
            }
        }
        if (!_closing && (!resume || _engine.GetStatus().IsRunning)) ShowNotice($"已更新 {edits.Length} 个系统通道名并重载驱动。");
    }
}
