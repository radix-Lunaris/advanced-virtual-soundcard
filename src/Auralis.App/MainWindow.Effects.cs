using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Auralis.App.Workspaces;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private FrameworkElement? _effectsRoot;
    private ComboBox? _effectsBankChoice;
    private ComboBox? _effectsChannelChoice;
    private TabControl? _effectsTabs;
    private TabItem? _effectsSimpleTab;
    private TabItem? _effectsAdvancedTab;
    private TabItem? _effectsAuxiliaryTab;
    private EffectsWorkspace? _auxiliaryEffectsWorkspace;
    private string _effectsChannelId = "in-1";
    private string _effectsInputId = "in-1";
    private string _effectsOutputId = "out-1";
    private bool _effectsOutputBank;
    private bool _refreshingEffects;
    private ChannelProcessing? _effectsBoundProcessing;
    private PeakLimiterSettings? _effectsBoundLimiter;
    private int _effectsBoundRate;
    private string? _effectsBoundChannel;
    private int _effectsBoundTab = -1;
    private bool? _effectsBoundProtection;
    private string? _effectsAuxiliarySnapshot;
    private sealed record EffectChannelChoice(string Id, string Name) { public override string ToString() => Name; }

    private UIElement BuildEffectsWorkspace()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 12), LastChildFill = true };
        AutomationProperties.SetName(root, "音效工作台");
        var disable = Button("关闭全部音效"); disable.Padding = new Thickness(10, 6, 10, 6); disable.VerticalAlignment = VerticalAlignment.Top;
        disable.ToolTip = "关闭所有通道处理和辅助效果，音量与路由保持当前设置。";
        AutomationProperties.SetName(disable, "关闭全部音效");
        disable.Click += (_, _) =>
        {
            AudioEffectDefaults.DisableAll(_configuration);
            RefreshEffectsWorkspace(true); OnWorkspaceConfigurationChanged();
        };
        root.Children.Add(Studio.PageHeader("音效", "选择通道后单独开启音效。调节参数不会自动开启。", disable));
        var selection = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        selection.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) }); selection.ColumnDefinitions.Add(new ColumnDefinition());
        _effectsBankChoice = new ComboBox { ItemsSource = new[] { "输入通道", "输出总线" }, MinHeight = 32, Margin = new Thickness(0, 0, 8, 0), SelectedIndex = _effectsOutputBank ? 1 : 0 };
        AutomationProperties.SetName(_effectsBankChoice, "音效通道类别"); selection.Children.Add(_effectsBankChoice);
        _effectsChannelChoice = new ComboBox { MinHeight = 32 }; AutomationProperties.SetName(_effectsChannelChoice, "音效目标通道"); Grid.SetColumn(_effectsChannelChoice, 1); selection.Children.Add(_effectsChannelChoice);
        _effectsBankChoice.SelectionChanged += (_, _) =>
        {
            if (_refreshingEffects) return;
            _effectsOutputBank = _effectsBankChoice.SelectedIndex == 1;
            _effectsChannelId = _effectsOutputBank ? _effectsOutputId : _effectsInputId;
            RefreshEffectsWorkspace();
        };
        _effectsChannelChoice.SelectionChanged += (_, _) =>
        {
            if (_refreshingEffects || _effectsChannelChoice.SelectedItem is not EffectChannelChoice choice) return;
            _effectsChannelId = choice.Id;
            if (_effectsOutputBank) _effectsOutputId = choice.Id; else _effectsInputId = choice.Id;
            RefreshEffectsWorkspace();
        };
        DockPanel.SetDock(selection, Dock.Top); root.Children.Add(selection);
        _effectsTabs = new TabControl { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetName(_effectsTabs, "音效调节方式");
        _effectsSimpleTab = new TabItem { Header = "简单调节", Style = (Style)FindResource("ConsoleBankTab") };
        _effectsAdvancedTab = new TabItem { Header = "高级参数", Style = (Style)FindResource("ConsoleBankTab"), Content = _inspectorHost };
        _effectsAuxiliaryTab = new TabItem { Header = "混响与延时", Style = (Style)FindResource("ConsoleBankTab") };
        _effectsTabs.Items.Add(_effectsSimpleTab); _effectsTabs.Items.Add(_effectsAdvancedTab); _effectsTabs.Items.Add(_effectsAuxiliaryTab); _effectsTabs.SelectedIndex = 0;
        _effectsTabs.SelectionChanged += (_, args) => { if (!_refreshingEffects && ReferenceEquals(args.Source, _effectsTabs)) RefreshEffectsWorkspace(); };
        root.Children.Add(_effectsTabs); _effectsRoot = root; RefreshEffectsWorkspace(); return root;
    }

    private void ShowChannelEffects(string id)
    {
        bool output = _configuration.Outputs.Any(bus => bus.Id == id);
        if (!output && !_configuration.Inputs.Any(input => input.Id == id)) return;
        _effectsChannelId = id; _effectsOutputBank = output;
        if (output) _effectsOutputId = id; else _effectsInputId = id;
        SwitchWorkspace("effects");
        if (_effectsTabs is not null) _effectsTabs.SelectedIndex = 0;
        RefreshEffectsWorkspace();
    }

    private void RefreshEffectsWorkspace(bool force = false)
    {
        if (_effectsRoot is null || _refreshingEffects || _effectsBankChoice is null || _effectsChannelChoice is null || _effectsTabs is null) return;
        _refreshingEffects = true;
        try
        {
            var choices = _effectsOutputBank
                ? _configuration.Outputs.Select(bus => new EffectChannelChoice(bus.Id, $"{OutputBusAddressing.GetAddress(_configuration, bus)} · {bus.Name}")).ToArray()
                : _configuration.Inputs.Select((input, index) => new EffectChannelChoice(input.Id, $"输入 {index + 1} · {input.Name}")).ToArray();
            if (!choices.Any(choice => choice.Id == _effectsChannelId)) _effectsChannelId = choices[0].Id;
            if (_effectsOutputBank) _effectsOutputId = _effectsChannelId; else _effectsInputId = _effectsChannelId;
            _effectsBankChoice.SelectedIndex = _effectsOutputBank ? 1 : 0;
            _effectsChannelChoice.ItemsSource = choices; _effectsChannelChoice.SelectedItem = choices.Single(choice => choice.Id == _effectsChannelId);
            var input = _configuration.Inputs.FirstOrDefault(channel => channel.Id == _effectsChannelId);
            var output = _configuration.Outputs.FirstOrDefault(bus => bus.Id == _effectsChannelId);
            var processing = input?.Processing ?? output!.Processing;
            var limiter = output?.PeakLimiter; int tab = _effectsTabs.SelectedIndex;
            bool changed = force || !ReferenceEquals(processing, _effectsBoundProcessing) || !ReferenceEquals(limiter, _effectsBoundLimiter) || _effectsBoundProtection != output?.Limiter ||
                _effectsBoundRate != _configuration.SampleRate || _effectsBoundChannel != _effectsChannelId || _effectsBoundTab != tab;
            if (tab == 2)
            {
                string snapshot = CaptureAuxiliaryEffectUiState();
                if (_auxiliaryEffectsWorkspace is null)
                {
                    _auxiliaryEffectsWorkspace = new EffectsWorkspace(() => _configuration, () => { _effectsAuxiliarySnapshot = CaptureAuxiliaryEffectUiState(); OnWorkspaceConfigurationChanged(); });
                    _effectsAuxiliaryTab!.Content = _auxiliaryEffectsWorkspace;
                }
                else if (force || snapshot != _effectsAuxiliarySnapshot) _auxiliaryEffectsWorkspace.Refresh();
                _effectsAuxiliarySnapshot = snapshot;
            }
            else if (changed)
            {
                var boundId = _effectsChannelId;
                bool StillCurrent() => ReferenceEquals(processing, _configuration.Inputs.FirstOrDefault(channel => channel.Id == boundId)?.Processing ?? _configuration.Outputs.FirstOrDefault(bus => bus.Id == boundId)?.Processing);
                void Changed() { if (StillCurrent()) OnWorkspaceConfigurationChanged(); }
                if (tab == 1) _inspectorHost.Content = new ProcessingInspector(processing, Changed, _configuration.SampleRate, limiter);
                else _effectsSimpleTab!.Content = new EasyProcessingWorkspace(processing, Changed, _configuration.SampleRate, limiter,
                    output is null ? null : () => _configuration.Outputs.FirstOrDefault(bus => bus.Id == boundId)?.Limiter == true,
                    output is null ? null : value => { if (StillCurrent() && _configuration.Outputs.FirstOrDefault(bus => bus.Id == boundId) is { } bus) bus.Limiter = value; });
            }
            _effectsBoundProcessing = processing; _effectsBoundLimiter = limiter; _effectsBoundRate = _configuration.SampleRate; _effectsBoundChannel = _effectsChannelId; _effectsBoundTab = tab; _effectsBoundProtection = output?.Limiter;
        }
        finally { _refreshingEffects = false; }
    }

    private string CaptureAuxiliaryEffectUiState() => System.Text.Json.JsonSerializer.Serialize(new
    {
        _configuration.Effects,
        Inputs = _configuration.Inputs.Select(channel => new { channel.Id, channel.Name, channel.EffectSends, channel.PreFaderEffectSends }),
        Outputs = _configuration.Outputs.Select(bus => new { bus.Id, bus.Name, Address = OutputBusAddressing.GetAddress(_configuration, bus), bus.EffectReturns })
    });
}
