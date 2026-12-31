using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private Grid? _deviceSettingsRoot;
    private TabControl? _deviceSettingsTabs;
    private readonly Dictionary<string, DeviceSettingsRow> _deviceSettingsRows = new(StringComparer.Ordinal);
    private bool _refreshingDeviceSettings;
    private int _deviceSettingsBank;
    private ComboBox? _masterBlockChoice;

    private UIElement BuildDeviceWorkspace()
    {
        _topologyControls.RemoveAll(control => Equals(control.Tag, "format")); _deviceSettingsRows.Clear(); _virtualEndpointEditors.Clear();
        var root = new Grid { Margin = new Thickness(18, 12, 18, 12) }; _deviceSettingsRoot = root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition());
        var heading = Studio.PageHeader("设备与格式", action: Studio.Label("运行中可调节", 12, Teal));
        heading.Margin = new Thickness(0, 0, 0, 2); root.Children.Add(heading);
        static ScrollViewer Devices(UIElement list) => new() { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var systemAudio = BuildSystemAudioRoutingPanel(); Grid.SetRow(systemAudio, 1); root.Children.Add(systemAudio);
        var master = BuildMasterFormatSettings(); Grid.SetRow(master, 2); root.Children.Add(master);
        var tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(0, 10, 0, 0) }; _deviceSettingsTabs = tabs;
        var inputs = new StackPanel(); foreach (var input in _configuration.Inputs) inputs.Children.Add(BuildDeviceSettingsRow(input.Id, true));
        var outputs = new StackPanel(); foreach (var output in _configuration.Outputs) outputs.Children.Add(BuildDeviceSettingsRow(output.Id, false));
        tabs.Items.Add(new TabItem { Header = $"输入设备  {_configuration.Inputs.Count}", Style = (Style)FindResource("ConsoleBankTab"), Content = Devices(inputs) });
        tabs.Items.Add(new TabItem { Header = $"输出设备  {_configuration.Outputs.Count}", Style = (Style)FindResource("ConsoleBankTab"), Content = Devices(outputs) });
        tabs.SelectedIndex = _deviceSettingsBank; tabs.SelectionChanged += (_, args) => { if (ReferenceEquals(args.Source, tabs)) _deviceSettingsBank = tabs.SelectedIndex; }; Grid.SetRow(tabs, 3); root.Children.Add(tabs); UpdateActions(); return root;
    }

    private UIElement BuildMasterFormatSettings()
    {
        var content = new StackPanel();
        var fields = new UniformGrid { Columns = 4 };
        var rates = SettingsChoice(MixerConfiguration.SupportedSampleRates.Select(rate => new FormatChoice<int>(rate, RateLabel(rate))).ToArray(), _configuration.SampleRate, "Master Sample Rate");
        var channels = SettingsChoice(new[] { 2, 4, 6, 8 }.Select(count => new FormatChoice<int>(count, $"{count} ch")).ToArray(), _configuration.ChannelsPerStrip, "Master Channels");
        var blocks = _masterBlockChoice = SettingsChoice(MixerConfiguration.SupportedBlockSizes.Select(count => new FormatChoice<int>(count, $"{count} samples")).ToArray(), _configuration.BlockSize, "Engine Buffer Size");
        fields.Children.Add(SettingsField("混音采样率", rates)); fields.Children.Add(SettingsField("每路声道", channels)); fields.Children.Add(SettingsField("引擎缓冲", blocks));
        var precision = Text("32-bit Float", 12); precision.Margin = new Thickness(7, 6, 0, 6); precision.ToolTip = "内部 DSP 运算精度；下方 Bit Depth 分别控制每个设备的传输格式。"; fields.Children.Add(SettingsField("DSP 精度", precision)); content.Children.Add(fields);
        rates.ToolTip = "混音引擎的采样率。下方可分别设置各设备格式，实际协商结果显示在每台设备下。";
        bool applying = false;
        async Task ApplyMasterAsync()
        {
            if (applying || _refreshingDeviceSettings || _rebuilding || rates.SelectedItem is not FormatChoice<int> rate || channels.SelectedItem is not FormatChoice<int> channel) return;
            applying = true;
            try { await ApplyDeviceFormatAsync(rate.Value, channel.Value); } catch (Exception error) { ShowNotice(error.Message, true); }
            finally { _refreshingDeviceSettings = true; SelectSetting(rates, _configuration.SampleRate); SelectSetting(channels, _configuration.ChannelsPerStrip); _refreshingDeviceSettings = false; applying = false; }
        }
        rates.SelectionChanged += async (_, _) => await ApplyMasterAsync(); channels.SelectionChanged += async (_, _) => await ApplyMasterAsync();
        blocks.SelectionChanged += (_, _) => { if (!_rebuilding && !_refreshingDeviceSettings && blocks.SelectedItem is FormatChoice<int> value) SetEngineBlockSize(value.Value); };
        return new Border { Background = Panel, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 10, 6, 10), Margin = new Thickness(0, 10, 0, 0), Child = content };
    }

    private UIElement BuildDeviceSettingsRow(string id, bool capture)
    {
        DeviceFormatSettings Format() => capture ? Input(id).DeviceFormat : Output(id).DeviceFormat;
        bool Exclusive() => capture ? Input(id).Exclusive : Output(id).Exclusive;
        void SetExclusive(bool value) { if (capture) Input(id).Exclusive = value; else Output(id).Exclusive = value; }
        string? DeviceId() => capture ? Input(id).DeviceId : Output(id).DeviceId;
        bool external = DeviceId() == "external"; var selectedDevice = _devices.FirstOrDefault(device => device.Id == DeviceId());
        bool virtualDevice = capture ? selectedDevice?.IsVirtual == true || (DeviceId() is null && VirtualDeviceNaming.TryParse(Input(id).ExpectedDeviceName ?? "", out _, out _)) : OutputBusAddressing.IsVirtual(_configuration, Output(id));
        var column = new StackPanel(); var header = new Grid(); header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); header.ColumnDefinitions.Add(new ColumnDefinition());
        var address = Text(capture ? $"IN {_configuration.Inputs.FindIndex(input => input.Id == id) + 1}" : OutputBusAddressing.GetAddress(_configuration, Output(id)), 12, capture ? Teal : virtualDevice ? Studio.Violet : Amber, FontWeights.SemiBold); address.Margin = new Thickness(0, 0, 12, 0); header.Children.Add(address);
        var name = Text(DeviceSettingsName(id, capture), 13, null, FontWeights.SemiBold); name.TextTrimming = TextTrimming.CharacterEllipsis; name.ToolTipOpening += (_, _) => name.ToolTip = DeviceSettingsName(id, capture); Grid.SetColumn(name, 1); header.Children.Add(name); column.Children.Add(header);
        var actual = Text("实际格式：尚未打开设备", 12, Muted); actual.TextWrapping = TextWrapping.Wrap; actual.Margin = new Thickness(0, 7, 0, 0); Action refresh = () => name.Text = DeviceSettingsName(id, capture);
        if (virtualDevice && !external)
        {
            column.Children.Add(BuildVirtualEndpointFormatEditor(id, capture, out var refreshBridge)); refresh = () => { name.Text = DeviceSettingsName(id, capture); refreshBridge(); };
        }
        else if (external || (!capture && DeviceId() is null && !virtualDevice))
        {
            var note = Text(external ? "软件链路：ASIO 格式在 ASIO 工作区设置；网络传输使用 Master 格式。" : "内部总线：未绑定播放设备。在混音台的设备下拉框选择硬件输出。", 11, Muted); note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 9, 0, 0); column.Children.Add(note);
        }
        else
        {
            var editors = new UniformGrid { Columns = 4, Margin = new Thickness(0, 9, 0, 0) };
            var mode = SettingsChoice(new[] { new FormatChoice<bool>(false, "WASAPI 共享"), new FormatChoice<bool>(true, "WASAPI 独占") }, Exclusive(), $"{id} 设备模式");
            var rateChoices = new[] { new FormatChoice<int>(0, Exclusive() ? "跟随 Master" : "Windows 默认") }.Concat(MixerConfiguration.SupportedSampleRates.Select(rate => new FormatChoice<int>(rate, RateLabel(rate)))).ToArray();
            var rates = SettingsChoice(rateChoices, Format().SampleRate, $"{id} Device Sample Rate");
            var bits = SettingsChoice(new[] { new FormatChoice<DeviceSampleFormat>(DeviceSampleFormat.Auto, "自动协商"), new(DeviceSampleFormat.Pcm16, "16-bit PCM"), new(DeviceSampleFormat.Pcm24, "24-bit PCM"), new(DeviceSampleFormat.Pcm32, "32-bit PCM"), new(DeviceSampleFormat.Float32, "32-bit Float") }, Format().SampleFormat, $"{id} Device Bit Depth");
            var buffer = SettingsChoice(DeviceFormatSettings.SupportedBufferFrames.Select(frames => new FormatChoice<int>(frames, frames == 0 ? "设备默认" : $"{frames} samples")).ToArray(), Format().BufferFrames, $"{id} Device Buffer Size");
            mode.ToolTip ??= "独占直接请求设备采样率和位深。共享使用 Windows 的端点格式，不支持的显式请求会显示错误。";
            rates.ToolTip = "此设备独立的采样率。自动：独占跟随 Master，共享跟随 Windows。显式请求必须由设备支持。"; bits.ToolTip = "此设备的传输位深，与内部 Float32 DSP 精度无关；显式位深不自动降级。"; buffer.ToolTip = "此设备的请求缓冲，单位 samples/ch，与 Engine Buffer Size 独立。驱动可能按周期对齐，实际值显示在下方。";
            editors.Children.Add(SettingsField("设备模式", mode)); editors.Children.Add(SettingsField("采样率", rates)); editors.Children.Add(SettingsField("位深", bits)); editors.Children.Add(SettingsField("设备缓冲", buffer)); column.Children.Add(editors);
            void Change(Action mutation)
            {
                if (_refreshingDeviceSettings || _rebuilding || _closing) return;
                try { mutation(); RefreshConsoleControls(); ConfigurationChanged(); } catch (Exception error) { ShowNotice(error.Message, true); }
            }
            mode.SelectionChanged += (_, _) => { if (mode.SelectedItem is FormatChoice<bool> value) Change(() => SetExclusive(value.Value)); };
            rates.SelectionChanged += (_, _) => { if (rates.SelectedItem is FormatChoice<int> value) Change(() => Format().SampleRate = value.Value); };
            bits.SelectionChanged += (_, _) => { if (bits.SelectedItem is FormatChoice<DeviceSampleFormat> value) Change(() => Format().SampleFormat = value.Value); };
            buffer.SelectionChanged += (_, _) => { if (buffer.SelectedItem is FormatChoice<int> value) Change(() => Format().BufferFrames = value.Value); };
            refresh = () =>
            {
                name.Text = DeviceSettingsName(id, capture); SelectSetting(mode, Exclusive()); SelectSetting(rates, Format().SampleRate); SelectSetting(bits, Format().SampleFormat); SelectSetting(buffer, Format().BufferFrames);
                var old = rateChoices[0]; string label = Exclusive() ? "跟随 Master" : "Windows 默认";
                if (old.Label != label) { var selected = Format().SampleRate; rateChoices[0] = new(0, label); rates.Items.Refresh(); SelectSetting(rates, selected); }
            };
        }
        column.Children.Add(actual); var surface = new Border { Background = Panel, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 10, 6, 10), Margin = new Thickness(0, 7, 0, 0), Child = column }; _deviceSettingsRows[id] = new(surface, actual, refresh); SetActualDeviceStatus(actual, _engine.GetStatus().Devices?.FirstOrDefault(device => device.StripId == id), external); return surface;
    }

    private string DeviceSettingsName(string id, bool capture)
    {
        string? deviceId = capture ? Input(id).DeviceId : Output(id).DeviceId; if (deviceId == "external") return "ASIO / 网络 / 播放器";
        var device = _devices.FirstOrDefault(item => item.Id == deviceId) ?? (deviceId == "default" ? _devices.FirstOrDefault(item => !item.IsCapture && item.IsDefault) : null); if (device is not null) return VirtualDeviceNaming.GetDisplayName(device.Name);
        if (capture && deviceId is null) return Input(id).ExpectedDeviceName is { Length: > 0 } expected ? VirtualDeviceNaming.GetDisplayName(expected) : "自动输入";
        if (!capture && deviceId is null) return OutputBusAddressing.IsVirtual(_configuration, Output(id)) ? $"虚拟总线 {OutputBusAddressing.GetAddress(_configuration, Output(id))[1..]}" : "未绑定设备"; return "设备不可用";
    }

    private void ShowDeviceSettingsForChannel(string id)
    {
        _deviceSettingsBank = _configuration.Outputs.Any(output => output.Id == id) ? 1 : 0; SwitchWorkspace("devices"); if (_deviceSettingsTabs is not null) _deviceSettingsTabs.SelectedIndex = _deviceSettingsBank;
        Dispatcher.BeginInvoke(new Action(() => { if (!_closing && _deviceSettingsRows.TryGetValue(id, out var row)) row.Surface.BringIntoView(); }));
    }
    private void RefreshDeviceSettingsFromConfiguration() { if (ReferenceEquals(_workspace.Content, _deviceSettingsRoot)) _workspace.Content = BuildDeviceWorkspace(); }
    private void RefreshDeviceFormatStatus(EngineStatus status)
    {
        if (!ReferenceEquals(_workspace.Content, _deviceSettingsRoot)) return; var ids = _configuration.Inputs.Select(input => input.Id).Concat(_configuration.Outputs.Select(output => output.Id)); if (!_deviceSettingsRows.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ids)) { RefreshDeviceSettingsFromConfiguration(); return; }
        _refreshingDeviceSettings = true;
        try { foreach (var (id, row) in _deviceSettingsRows) { row.Refresh(); bool external = _configuration.Inputs.FirstOrDefault(input => input.Id == id)?.DeviceId == "external" || _configuration.Outputs.FirstOrDefault(output => output.Id == id)?.DeviceId == "external"; SetActualDeviceStatus(row.Actual, status.Devices?.FirstOrDefault(device => device.StripId == id), external); } }
        finally { _refreshingDeviceSettings = false; }
    }

    private static void SetActualDeviceStatus(TextBlock label, DeviceStreamStatus? device, bool external)
    {
        label.Foreground = device is null || !device.IsActive ? Muted : Teal; if (device is null) { label.Text = external ? "实际格式：由对应 ASIO / 网络链路报告" : "实际格式：尚未打开设备"; label.ToolTip = null; return; }
        string bits = DeviceBitLabel(device.BitsPerSample, device.ContainerBits, device.IsFloat); string buffer = $"Buffer {device.BufferFrames} samples · {device.BufferFrames * 1000.0 / Math.Max(1, device.SampleRate):0.##} ms";
        if (device.IsVirtualBridge)
        {
            label.Text = device.IsActive ? $"实际虚拟端点：{RateLabel(device.SampleRate)} / {bits} / {device.Channels} ch · Bridge {device.BufferFrames} samples" : "虚拟桥接已就绪，等待外部应用打开端点";
            label.ToolTip = $"{device.DeviceName}\n{device.FormatSource}\n虚拟端点实际格式由外部应用或 Windows 协商，内侧桥接自动转换到 Master 格式。\nBridge Buffer 请求：{(device.RequestedBufferFrames == 0 ? "默认" : device.RequestedBufferFrames + " samples/ch")}；实际 KS 单次传输上限：{device.BufferFrames} samples/ch。该值不是驱动 Ring 总容量或 Windows 共享周期。"; return;
        }
        if (device.Exclusive) label.Text = $"实际：{RateLabel(device.SampleRate)} / {bits} / {device.Channels} ch · 独占 · {buffer}";
        else { string endpoint = device.DeviceSampleRate > 0 && device.DeviceBitsPerSample > 0 ? $"{RateLabel(device.DeviceSampleRate)} / {DeviceBitLabel(device.DeviceBitsPerSample, device.DeviceContainerBits, device.DeviceIsFloat)}" : "Windows 未报告"; label.Text = $"设备格式：{endpoint} · 共享 · {buffer}"; }
        label.ToolTip = $"{device.DeviceName}\n实际 WASAPI 流：{RateLabel(device.SampleRate)} / {bits} / {device.Channels} ch\n实际 Buffer：{device.BufferFrames} samples/ch；设备延迟报告 {device.LatencyMs:0.##} ms\n{device.FormatSource}\n共享模式设备格式来自 Windows 端点属性，不是对物理 DAC 状态的直接测量。";
    }
    private ComboBox SettingsChoice<T>(IReadOnlyList<FormatChoice<T>> options, T selected, string accessibleName, bool track = true)
    {
        var combo = new ComboBox { MinHeight = 32, FontSize = 12, ItemsSource = options, Padding = new Thickness(7, 4, 3, 4), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "format" }; SelectSetting(combo, selected); AutomationProperties.SetName(combo, accessibleName); if (track) _topologyControls.Add(combo); return combo;
    }
    private static UIElement SettingsField(string label, UIElement editor) { var field = new StackPanel { Margin = new Thickness(0, 0, 6, 0) }; var caption = Text(label, 11.5, Muted); caption.Margin = new Thickness(0, 0, 0, 4); field.Children.Add(caption); field.Children.Add(editor); return field; }
    private static void SelectSetting<T>(ComboBox combo, T value) => combo.SelectedItem = combo.Items.OfType<FormatChoice<T>>().FirstOrDefault(choice => EqualityComparer<T>.Default.Equals(choice.Value, value));
    private static string RateLabel(int rate) => $"{rate / 1000.0:0.###} kHz";
    private static string DeviceBitLabel(int validBits, int containerBits, bool floatingPoint) => floatingPoint ? $"{validBits}-bit Float" : containerBits > validBits ? $"{validBits}-bit PCM ({containerBits}-bit 容器)" : $"{validBits}-bit PCM";
    private sealed record FormatChoice<T>(T Value, string Label) { public override string ToString() => Label; }
    private sealed record DeviceSettingsRow(Border Surface, TextBlock Actual, Action Refresh);
}
