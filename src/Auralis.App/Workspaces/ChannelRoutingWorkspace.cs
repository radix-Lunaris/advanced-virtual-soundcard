using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App.Workspaces;

/// <summary>Edits actual destination-by-source route coefficients for 2/4/6/8-channel strips.</summary>
public sealed class ChannelRoutingWorkspace : UserControl
{
    private readonly Func<MixerConfiguration> _get;
    private readonly Action _changed;
    private readonly Func<string, string>? _describeBus;
    private readonly ComboBox _input = new() { MinWidth = 85 }, _output = new() { MinWidth = 85 }, _mode = new() { MinWidth = 128 };
    private readonly CheckBox _enabled = new() { Content = "发送此路由", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _gain = new() { Width = 76, TextAlignment = TextAlignment.Right };
    private readonly TextBlock _format = new(), _status = new(), _summary = new(), _matrixTitle = new(), _mapTitle = new();
    private readonly Grid _matrix = new();
    private readonly StackPanel _mapEditors = new();
    private readonly PatchDiagram _diagram = new();
    private readonly Dictionary<TextBox, (int Row, int Column)> _coefficientEditors = [];
    private bool _rebuilding;
    private static readonly Brush Quiet = Paint("#A5B1C2"), Line = Paint("#303A48"), Recess = Paint("#12171F"), Active = Paint("#1D3933"), Teal = Paint("#64E2C4"), Warning = Paint("#F6C478"), Error = Paint("#EF767A");
    private sealed record Choice(string Id, string Label) { public override string ToString() => Label; }
    private sealed record MapChoice(int Index, string Label) { public override string ToString() => Label; }

    public ChannelRoutingWorkspace(Func<MixerConfiguration> get, Action changed, Func<string, string>? describeBus = null)
    {
        _get = get ?? throw new ArgumentNullException(nameof(get));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _describeBus = describeBus;
        Content = Build();
        _input.SelectionChanged += (_, _) => { if (!_rebuilding) RenderRoute(); };
        _output.SelectionChanged += (_, _) => { if (!_rebuilding) RenderRoute(); };
        _mode.SelectionChanged += (_, _) => { if (!_rebuilding) ChangeMode(); };
        _enabled.Click += (_, _) => { Commit(route => route.Enabled = _enabled.IsChecked == true, "路由发送已更新。"); RefreshDiagram(SelectedRoute(), _get().ChannelsPerStrip); };
        _gain.LostKeyboardFocus += (_, _) => CommitGain();
        _gain.KeyDown += (_, args) => { if (args.Key == Key.Enter) { CommitGain(); args.Handled = true; } };
        Loaded += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>Refresh after replacing the scene, renaming strips, or changing the global channel format.</summary>
    public void Refresh()
    {
        var configuration = _get();
        var inputId = (_input.SelectedItem as Choice)?.Id;
        var outputId = (_output.SelectedItem as Choice)?.Id;
        _rebuilding = true;
        try
        {
            _input.ItemsSource = configuration.Inputs.Select((item, index) => new Choice(item.Id, $"{index + 1:00}   {item.Name}")).ToList();
            _output.ItemsSource = configuration.Outputs.Select(item => new Choice(item.Id, $"{OutputBusAddressing.GetAddress(configuration, item)}   {item.Name}")).ToList();
            _input.SelectedItem = _input.Items.Cast<Choice>().FirstOrDefault(item => item.Id == inputId) ?? _input.Items.Cast<Choice>().FirstOrDefault();
            _output.SelectedItem = _output.Items.Cast<Choice>().FirstOrDefault(item => item.Id == outputId) ?? _output.Items.Cast<Choice>().FirstOrDefault();
            _format.Text = $"{configuration.ChannelsPerStrip} 声道格式    /    {configuration.SampleRate / 1000.0:0.###} kHz";
        }
        finally { _rebuilding = false; }
        RenderRoute();
    }

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 12) };
        _format.Foreground = Quiet; _format.FontSize = 12;
        root.Children.Add(Studio.PageHeader("声道矩阵", action: _format));

        var selectors = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(28), new GridLength(1, GridUnitType.Star), new GridLength(12), GridLength.Auto, new GridLength(12), GridLength.Auto }) selectors.ColumnDefinitions.Add(new() { Width = width });
        selectors.Children.Add(Labeled("输入通道", _input));
        var arrow = Text("→", 21, null, Quiet); arrow.VerticalAlignment = VerticalAlignment.Bottom; arrow.Margin = new Thickness(4, 0, 0, 6); Grid.SetColumn(arrow, 1); selectors.Children.Add(arrow);
        var output = Labeled("目标总线", _output); Grid.SetColumn(output, 2); selectors.Children.Add(output);
        _enabled.Margin = new Thickness(0, 19, 0, 0); Grid.SetColumn(_enabled, 4); selectors.Children.Add(_enabled);
        var gain = Labeled("发送增益 / dB", _gain); Grid.SetColumn(gain, 6); selectors.Children.Add(gain);
        AutomationProperties.SetName(_input, "声道路由输入通道"); AutomationProperties.SetName(_output, "声道路由目标总线"); AutomationProperties.SetName(_gain, "发送增益，负60到12dB");
        DockPanel.SetDock(selectors, Dock.Top); root.Children.Add(selectors);

        var presetBar = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        _mode.Items.Add("一对一映射"); _mode.Items.Add("矩阵混合"); _mode.ToolTip = "映射把一个源声道送往一个目标声道；矩阵允许混合、分配和反相。";
        DockPanel.SetDock(_mode, Dock.Right); presetBar.Children.Add(_mode);
        var presets = new WrapPanel();
        presets.Children.Add(Button("直通 / 重置", () => ApplyPreset(Preset.Identity)));
        presets.Children.Add(Button("交换 L/R", () => ApplyPreset(Preset.Swap)));
        presets.Children.Add(Button("合为单声道", () => ApplyPreset(Preset.Mono)));
        presets.Children.Add(Button("左声道反相", () => ApplyPreset(Preset.InvertLeft)));
        presets.Children.Add(Button("全部静音", () => ApplyPreset(Preset.Silence)));
        presetBar.Children.Add(presets); DockPanel.SetDock(presetBar, Dock.Top); root.Children.Add(presetBar);

        var footer = new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 15, 0, 0), Padding = new Thickness(0, 11, 0, 0) };
        _status.Text = "行是目标声道，列是输入声道。0 为静音，1 为直通，−1 为反相；系数范围 −4 到 +4。"; _status.Foreground = Quiet; _status.TextWrapping = TextWrapping.Wrap; _status.FontSize = 12; footer.Child = _status; DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

        var content = new Grid(); content.ColumnDefinitions.Add(new() { Width = new GridLength(1.2, GridUnitType.Star) }); content.ColumnDefinitions.Add(new() { Width = new GridLength(12) }); content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var matrixPanel = new DockPanel();
        _matrixTitle.FontSize = 13; _matrixTitle.FontWeight = FontWeights.SemiBold; _matrixTitle.Margin = new Thickness(0, 0, 0, 12); DockPanel.SetDock(_matrixTitle, Dock.Top); matrixPanel.Children.Add(_matrixTitle);
        var matrixLegend = Text("每格为线性增益。输入数值后，按回车或移开焦点应用。", 11, null, Quiet); matrixLegend.TextWrapping = TextWrapping.Wrap; matrixLegend.Margin = new Thickness(0, 11, 0, 0); DockPanel.SetDock(matrixLegend, Dock.Bottom); matrixPanel.Children.Add(matrixLegend);
        var matrixScroll = new ScrollViewer { Content = _matrix, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        matrixScroll.Resources[SystemColors.ControlBrushKey] = Recess; matrixPanel.Children.Add(matrixScroll); content.Children.Add(Studio.Card(matrixPanel, 12));
        var inspector = new StackPanel();
        var inspectorHead = new StackPanel();
        inspectorHead.Children.Add(Text("信号连接", 13, FontWeights.SemiBold));
        _diagram.Height = 138; _diagram.Margin = new Thickness(0, 10, 0, 12); inspectorHead.Children.Add(_diagram);
        _summary.Foreground = Quiet; _summary.FontSize = 11; _summary.TextWrapping = TextWrapping.Wrap; _summary.LineHeight = 17; inspectorHead.Children.Add(_summary);
        _mapTitle.Margin = new Thickness(0, 12, 0, 8); _mapTitle.FontSize = 13; _mapTitle.FontWeight = FontWeights.SemiBold; inspectorHead.Children.Add(_mapTitle);
        inspector.Children.Add(inspectorHead); inspector.Children.Add(_mapEditors);
        var connections = Studio.Card(new ScrollViewer { Content = inspector, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 12);
        Grid.SetColumn(connections, 2); content.Children.Add(connections); root.Children.Add(content); return root;
    }

    private AudioRoute? SelectedRoute(bool create = false)
    {
        if (_input.SelectedItem is not Choice input || _output.SelectedItem is not Choice output) return null;
        var configuration = _get();
        var route = configuration.Routes.FirstOrDefault(item => item.InputId == input.Id && item.OutputId == output.Id);
        if (route is null && create) { route = new AudioRoute { InputId = input.Id, OutputId = output.Id }; configuration.Routes.Add(route); }
        return route;
    }

    private void RenderRoute()
    {
        _output.ToolTip = _output.SelectedItem is Choice selectedBus ? _describeBus?.Invoke(selectedBus.Id) ?? selectedBus.Label : null;
        var configuration = _get(); var count = configuration.ChannelsPerStrip;
        if (count is not (2 or 4 or 6 or 8)) { Status("声道格式必须为 2、4、6 或 8。请先在音频设置中更改。", true); return; }
        var route = SelectedRoute();
        _rebuilding = true;
        try
        {
            _enabled.IsChecked = route?.Enabled == true; _gain.Text = (route?.GainDb ?? 0).ToString("0.##", CultureInfo.InvariantCulture);
            _mode.SelectedIndex = route?.ChannelMatrix is null ? 0 : 1;
            BuildMatrix(count, EffectiveMatrix(route, count));
            BuildMapping(count, route);
            RefreshDiagram(route, count);
        }
        finally { _rebuilding = false; }
    }

    private void BuildMatrix(int count, float[] coefficients)
    {
        _matrix.Children.Clear(); _matrix.RowDefinitions.Clear(); _matrix.ColumnDefinitions.Clear(); _coefficientEditors.Clear();
        _matrix.ColumnDefinitions.Add(new() { Width = new GridLength(84) });
        for (int source = 0; source < count; source++) _matrix.ColumnDefinitions.Add(new() { Width = new GridLength(58) });
        _matrix.RowDefinitions.Add(new() { Height = new GridLength(46) });
        AddCell(Text("目标 ↓  /  源 →", 10, null, Quiet), 0, 0, new Thickness(0, 0, 9, 0));
        for (int source = 0; source < count; source++)
        {
            var label = Text(ChannelLabel(source, count), 10, null, Quiet); label.TextAlignment = TextAlignment.Center; AddCell(label, 0, source + 1, new Thickness(0));
        }
        for (int destination = 0; destination < count; destination++)
        {
            _matrix.RowDefinitions.Add(new() { Height = new GridLength(48) });
            AddCell(Text(ChannelLabel(destination, count), 11, null, Quiet), destination + 1, 0, new Thickness(0, 0, 9, 0));
            for (int source = 0; source < count; source++)
            {
                var row = destination; var column = source; var coefficient = coefficients[row * count + column];
                var editor = new TextBox { Text = CoefficientText(coefficient), FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(2, 6, 2, 6), BorderThickness = new Thickness(1), MaxLength = 12, ToolTip = $"{ChannelLabel(source, count)} → {ChannelLabel(destination, count)}，线性增益 −4 至 +4" };
                AutomationProperties.SetName(editor, $"输入声道 {source + 1} 到目标声道 {destination + 1} 的线性增益");
                ColorCoefficient(editor, coefficient);
                editor.LostKeyboardFocus += (_, _) => CommitCoefficient(editor, row, column);
                editor.KeyDown += (_, args) => { if (args.Key == Key.Enter) { CommitCoefficient(editor, row, column); args.Handled = true; } else if (args.Key == Key.Escape) { RestoreCoefficient(editor, row, column); args.Handled = true; } };
                editor.GotKeyboardFocus += (_, _) => editor.SelectAll();
                _coefficientEditors[editor] = (row, column); AddCell(editor, row + 1, column + 1, new Thickness(3));
            }
        }
        _matrixTitle.Text = $"{count} × {count}  线性混合系数";
    }

    private void AddCell(FrameworkElement element, int row, int column, Thickness margin)
    {
        element.Margin = margin; element.VerticalAlignment = VerticalAlignment.Center; Grid.SetRow(element, row); Grid.SetColumn(element, column); _matrix.Children.Add(element);
    }

    private void BuildMapping(int count, AudioRoute? route)
    {
        _mapEditors.Children.Clear(); var matrixMode = route?.ChannelMatrix is not null;
        _mapTitle.Text = matrixMode ? "矩阵混合" : "逐声道映射";
        if (matrixMode)
        {
            var description = Text("矩阵允许多个源声道混入同一目标。编辑左侧系数，连线随配置更新。只有每行包含一个系数 1 或全部为 0 时，才能切换回一对一映射。", 12, null, Quiet); description.TextWrapping = TextWrapping.Wrap; description.LineHeight = 19; _mapEditors.Children.Add(description);
            return;
        }
        for (int destination = 0; destination < count; destination++)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 7) }; row.ColumnDefinitions.Add(new() { Width = new GridLength(84) }); row.ColumnDefinitions.Add(new());
            var label = Text(ChannelLabel(destination, count), 11, null, Quiet); label.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(label);
            var choices = new List<MapChoice> { new(-1, "静音") }; choices.AddRange(Enumerable.Range(0, count).Select(source => new MapChoice(source, ChannelLabel(source, count))));
            var sourceIndex = route?.ChannelMap is { Count: > 0 } map && map.Count == count ? map[destination] : destination;
            var choice = new ComboBox { ItemsSource = choices, SelectedItem = choices.First(item => item.Index == sourceIndex), MinHeight = 28, FontSize = 11 };
            AutomationProperties.SetName(choice, $"目标声道 {destination + 1} 的输入源");
            var target = destination;
            choice.SelectionChanged += (_, _) =>
            {
                if (_rebuilding || choice.SelectedItem is not MapChoice selected) return;
                Commit(item => { var mapping = item.ChannelMap is { Count: > 0 } current && current.Count == count ? current.ToList() : Enumerable.Range(0, count).ToList(); mapping[target] = selected.Index; item.ChannelMap = mapping; item.ChannelMatrix = null; }, $"目标 {target + 1} 的声道映射已更新。");
                RenderRoute();
            };
            Grid.SetColumn(choice, 1); row.Children.Add(choice); _mapEditors.Children.Add(row);
        }
    }

    private void ChangeMode()
    {
        var count = _get().ChannelsPerStrip; var route = SelectedRoute();
        if (_mode.SelectedIndex == 1 && route?.ChannelMatrix is null)
        {
            Commit(item => { item.ChannelMatrix = EffectiveMatrix(item, count).ToList(); item.ChannelMap = null; }, "已切换为矩阵混合，当前声道路由保持不变。"); RenderRoute();
        }
        else if (_mode.SelectedIndex == 0 && route?.ChannelMatrix is not null)
        {
            if (!TryCreateMap(EffectiveMatrix(route, count), count, out var mapping)) { Status("此矩阵包含混合或非单位增益，无法无损转换为映射。可继续编辑矩阵，或点“直通 / 重置”。", true); _rebuilding = true; _mode.SelectedIndex = 1; _rebuilding = false; return; }
            Commit(item => { item.ChannelMap = mapping; item.ChannelMatrix = null; }, "已无损转换为逐声道映射。"); RenderRoute();
        }
    }

    private void CommitCoefficient(TextBox editor, int row, int column)
    {
        if (_rebuilding || !_coefficientEditors.ContainsKey(editor)) return;
        var count = _get().ChannelsPerStrip; if (row >= count || column >= count) { Refresh(); return; }
        if (!TryNumber(editor.Text, out var value) || value is < -4 or > 4) { editor.BorderBrush = Error; Status("混合系数必须是 −4 到 +4 的有限数值。按 Esc 恢复当前值。", true); return; }
        var before = EffectiveMatrix(SelectedRoute(), count);
        if (before[row * count + column] == value) { editor.Text = CoefficientText(value); ColorCoefficient(editor, value); return; }
        if (Commit(route => { var matrix = EffectiveMatrix(route, count); matrix[row * count + column] = value; route.ChannelMatrix = matrix.ToList(); route.ChannelMap = null; }, $"输入 {column + 1} → 目标 {row + 1} 的系数设为 {CoefficientText(value)}。"))
        {
            editor.Text = CoefficientText(value); ColorCoefficient(editor, value);
            _rebuilding = true; _mode.SelectedIndex = 1; BuildMapping(count, SelectedRoute()); _rebuilding = false; RefreshDiagram(SelectedRoute(), count);
        }
        else RestoreCoefficient(editor, row, column);
    }

    private void RestoreCoefficient(TextBox editor, int row, int column)
    {
        var count = _get().ChannelsPerStrip; if (row >= count || column >= count) return; var value = EffectiveMatrix(SelectedRoute(), count)[row * count + column]; editor.Text = CoefficientText(value); ColorCoefficient(editor, value);
    }

    private void CommitGain()
    {
        if (_rebuilding) return;
        if (!TryNumber(_gain.Text, out var gain) || gain is < -60 or > 12) { _gain.BorderBrush = Error; Status("发送增益必须在 −60 到 +12 dB 之间。", true); return; }
        if (Commit(route => route.GainDb = gain, "发送增益已更新。")) { _gain.BorderBrush = Line; _gain.Text = gain.ToString("0.##", CultureInfo.InvariantCulture); RefreshDiagram(SelectedRoute(), _get().ChannelsPerStrip); }
    }

    private enum Preset { Identity, Swap, Mono, InvertLeft, Silence }
    private void ApplyPreset(Preset preset)
    {
        var count = _get().ChannelsPerStrip;
        var applied = Commit(route =>
        {
            route.ChannelMap = null; route.ChannelMatrix = null;
            if (preset == Preset.Identity) return;
            if (preset == Preset.Swap) { route.ChannelMap = Enumerable.Range(0, count).ToList(); route.ChannelMap[0] = 1; route.ChannelMap[1] = 0; return; }
            var matrix = preset == Preset.Silence ? new float[count * count] : EffectiveMatrix(null, count);
            if (preset == Preset.Mono) { matrix[0] = .5f; matrix[1] = .5f; matrix[count] = .5f; matrix[count + 1] = .5f; }
            if (preset == Preset.InvertLeft) matrix[0] = -1;
            route.ChannelMatrix = matrix.ToList();
        }, preset switch { Preset.Identity => "声道路由已重置为直通，发送开关与发送增益保持当前设置。", Preset.Swap => "已交换左右声道，其余声道保持直通。", Preset.Mono => "左、右声道分别接收 0.5L + 0.5R，其余声道保持直通。", Preset.InvertLeft => "左声道已反相，其余声道保持直通。", _ => "矩阵系数已全部清零，此路由不再传输声道信号。" });
        if (applied) RenderRoute();
    }

    private bool Commit(Action<AudioRoute> mutate, string message)
    {
        if (_rebuilding) return false;
        var configuration = _get(); var route = SelectedRoute(true); if (route is null) return false;
        var enabled = route.Enabled; var gain = route.GainDb; var map = route.ChannelMap?.ToList(); var matrix = route.ChannelMatrix?.ToList();
        try
        {
            mutate(route); configuration.Validate(); _changed(); Status(message); return true;
        }
        catch (Exception exception)
        {
            route.Enabled = enabled; route.GainDb = gain; route.ChannelMap = map; route.ChannelMatrix = matrix;
            Status($"声道路由未应用：{exception.Message}", true); return false;
        }
    }

    private void RefreshDiagram(AudioRoute? route, int count)
    {
        var coefficients = EffectiveMatrix(route, count); _diagram.Height = 96 + count * 18; _diagram.SetMatrix(count, coefficients, route?.Enabled == true);
        var connections = coefficients.Count(value => Math.Abs(value) > .000001f);
        var maximumSum = Enumerable.Range(0, count).Max(row => Enumerable.Range(0, count).Sum(column => Math.Abs(coefficients[row * count + column])));
        var gain = route?.GainDb ?? 0; var maximumWithGain = maximumSum * Math.Pow(10, gain / 20.0);
        _summary.Text = $"{connections} 条声道连接    {(route?.Enabled == true ? "路由已发送" : "路由未发送")}\n最大行幅度和 {maximumSum:0.###}，含发送增益 {maximumWithGain:0.###}。";
        if (maximumWithGain > 1.0001) _summary.Text += " 多个满幅信号叠加可能超过 0 dBFS，可降低发送增益或启用总线峰值保护。";
        _summary.Foreground = maximumWithGain > 1.0001 ? Warning : Quiet;
    }

    internal static float[] EffectiveMatrix(AudioRoute? route, int count)
    {
        if (route?.ChannelMatrix is { } matrix && matrix.Count == count * count) return matrix.ToArray();
        var result = new float[count * count];
        for (var destination = 0; destination < count; destination++)
        {
            var source = route?.ChannelMap is { } map && map.Count == count ? map[destination] : destination;
            if (source >= 0 && source < count) result[destination * count + source] = 1;
        }
        return result;
    }

    internal static bool TryCreateMap(float[] matrix, int count, out List<int> mapping)
    {
        mapping = []; if (matrix.Length != count * count) return false;
        for (var destination = 0; destination < count; destination++)
        {
            var selected = -1;
            for (var source = 0; source < count; source++)
            {
                var value = matrix[destination * count + source]; if (value == 0) continue; if (value != 1 || selected != -1) return false; selected = source;
            }
            mapping.Add(selected);
        }
        return true;
    }

    private static bool TryNumber(string text, out float value) => (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) && float.IsFinite(value);
    private static string CoefficientText(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static void ColorCoefficient(TextBox editor, float value) { editor.Background = value == 0 ? Recess : Active; editor.Foreground = value < 0 ? Warning : value != 0 ? Teal : Quiet; editor.BorderBrush = value == 0 ? Line : Paint("#3C6259"); }
    private static string ChannelLabel(int index, int count) => $"{index + 1}  {(index switch { 0 => "L", 1 => "R", 2 when count == 4 => "BL", 3 when count == 4 => "BR", 2 => "C", 3 => "LFE", 4 => "BL", 5 => "BR", 6 => "SL", 7 => "SR", _ => "" })}";
    private void Status(string message, bool warning = false) { _status.Text = message; _status.Foreground = warning ? Warning : Teal; }
    private static UIElement Labeled(string label, UIElement control) { var panel = new StackPanel(); var title = Text(label, 11, null, Quiet); title.Margin = new Thickness(0, 0, 0, 7); panel.Children.Add(title); panel.Children.Add(control); return panel; }
    private static Button Button(string content, Action action) { var button = new Button { Content = content, Margin = new Thickness(0, 0, 6, 5), Padding = new Thickness(8, 6, 8, 6), FontSize = 12 }; button.Click += (_, _) => action(); return button; }
    private static TextBlock Text(string text, double size, FontWeight? weight = null, Brush? brush = null) => new() { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = brush ?? Paint("#EDF2F8") };
    private static SolidColorBrush Paint(string color) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); brush.Freeze(); return brush; }

    private sealed class PatchDiagram : FrameworkElement
    {
        private int _count = 2; private float[] _coefficients = [1, 0, 0, 1]; private bool _active;
        public void SetMatrix(int count, float[] coefficients, bool active) { _count = count; _coefficients = coefficients; _active = active; InvalidateVisual(); }
        protected override void OnRender(DrawingContext drawing)
        {
            base.OnRender(drawing); if (ActualWidth < 100 || ActualHeight < 60) return;
            var left = 38.0; var right = ActualWidth - 38; var top = 26.0; var distance = (ActualHeight - 47) / Math.Max(1, _count - 1);
            DrawText(drawing, "源声道", 0, 0, Quiet); DrawText(drawing, "目标声道", ActualWidth - 61, 0, Quiet);
            for (var destination = 0; destination < _count; destination++)
            {
                for (var source = 0; source < _count; source++)
                {
                    var coefficient = _coefficients[destination * _count + source]; if (Math.Abs(coefficient) < .000001f) continue;
                    var start = new Point(left, top + source * distance); var end = new Point(right, top + destination * distance);
                    var path = new StreamGeometry(); using (var context = path.Open()) { context.BeginFigure(start, false, false); context.BezierTo(new Point(left + (right - left) * .45, start.Y), new Point(right - (right - left) * .45, end.Y), end, true, false); } path.Freeze();
                    var pen = new Pen(_active ? coefficient < 0 ? Warning : Teal : Paint("#4A535E"), Math.Clamp(Math.Abs(coefficient) * 1.4, .8, 3)) { DashStyle = coefficient < 0 ? DashStyles.Dash : DashStyles.Solid };
                    drawing.PushOpacity(_active ? .75 : .5); drawing.DrawGeometry(null, pen, path); drawing.Pop();
                }
            }
            for (var index = 0; index < _count; index++)
            {
                var y = top + index * distance;
                drawing.DrawEllipse(Recess, new Pen(Line, 1), new Point(left, y), 4, 4); drawing.DrawEllipse(Recess, new Pen(Line, 1), new Point(right, y), 4, 4);
                DrawText(drawing, (index + 1).ToString(CultureInfo.InvariantCulture), 13, y - 7, Quiet); DrawText(drawing, (index + 1).ToString(CultureInfo.InvariantCulture), right + 15, y - 7, Quiet);
            }
        }
        private void DrawText(DrawingContext drawing, string text, double x, double y, Brush brush) => drawing.DrawText(new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI, Microsoft YaHei UI"), 10, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));
    }
}
