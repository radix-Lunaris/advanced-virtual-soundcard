using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private Func<string, EndpointDeviceFormat> _readVirtualEndpointFormat = VirtualEndpointFormatService.Read;
    private Func<string, int, DeviceSampleFormat, EndpointDeviceFormat> _setVirtualEndpointFormat = VirtualEndpointFormatService.Set;
    private readonly Dictionary<string, VirtualEndpointFormatEditor> _virtualEndpointEditors = new(StringComparer.Ordinal);

    private UIElement BuildVirtualEndpointFormatEditor(string id, bool input, out Action refresh)
    {
        DeviceFormatSettings Format() => input ? Input(id).DeviceFormat : Output(id).DeviceFormat;
        var endpoint = ResolveVirtualFormatEndpoint(id, input);
        var content = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        var fields = new UniformGrid { Columns = 4 };
        var mode = Text("虚拟桥接", 12); mode.Margin = new Thickness(0, 6, 0, 6); fields.Children.Add(SettingsField("设备模式", mode));
        var rates = SettingsChoice(MixerConfiguration.SupportedSampleRates.Select(rate => new FormatChoice<int>(rate, RateLabel(rate))).ToArray(), 48000, $"{id} Windows Sample Rate", false);
        var bits = SettingsChoice(new[] { new FormatChoice<DeviceSampleFormat>(DeviceSampleFormat.Pcm16, "16-bit PCM"), new(DeviceSampleFormat.Pcm24, "24-bit PCM"), new(DeviceSampleFormat.Pcm32, "32-bit PCM"), new(DeviceSampleFormat.Float32, "32-bit Float") }, DeviceSampleFormat.Pcm16, $"{id} Windows Bit Depth", false);
        rates.SelectedIndex = -1; bits.SelectedIndex = -1; rates.IsEnabled = false; bits.IsEnabled = false;
        rates.ToolTip = "此公开虚拟端点的 Windows 默认采样率；点击应用格式后写入并重新读取。正在运行的应用可自行协商其他格式。";
        bits.ToolTip = "此公开虚拟端点的 Windows 默认传输位深，与内部 Float32 DSP 运算精度独立。";
        fields.Children.Add(SettingsField("系统采样率", rates)); fields.Children.Add(SettingsField("系统位深", bits));
        var buffer = SettingsChoice(DeviceFormatSettings.SupportedBufferFrames.Select(frames => new FormatChoice<int>(frames, frames == 0 ? "引擎默认" : $"{frames} samples")).ToArray(), Format().BufferFrames, $"{id} Bridge Buffer Size");
        buffer.ToolTip = "此端独立的 KS 单次传输上限和引擎队列目标，单位 samples/ch。自动热应用；驱动可能限制实际值，见活动端点状态。此项不修改驱动 Ring 总容量或 Windows 共享模式周期。"; fields.Children.Add(SettingsField("桥接缓冲", buffer)); content.Children.Add(fields);
        buffer.SelectionChanged += (_, _) => { if (!_refreshingDeviceSettings && !_rebuilding && !_closing && buffer.SelectedItem is FormatChoice<int> value) { Format().BufferFrames = value.Value; RefreshConsoleControls(); ConfigurationChanged(); } };
        refresh = () => SelectSetting(buffer, Format().BufferFrames);
        var actions = new DockPanel { Margin = new Thickness(0, 7, 6, 0) };
        var apply = Button("应用格式"); apply.FontSize = 12; apply.Padding = new Thickness(9, 4, 9, 4); apply.IsEnabled = false; AutomationProperties.SetName(apply, $"{id} 应用 Windows 端点格式"); DockPanel.SetDock(apply, Dock.Right); actions.Children.Add(apply);
        var reload = Button("读取"); reload.FontSize = 12; reload.Padding = new Thickness(8, 4, 8, 4); reload.Margin = new Thickness(0, 0, 6, 0); reload.IsEnabled = endpoint is not null; AutomationProperties.SetName(reload, $"{id} 读取 Windows 端点格式"); DockPanel.SetDock(reload, Dock.Right); actions.Children.Add(reload);
        var current = Text(endpoint is null ? "未找到公开虚拟端点；安装驱动后刷新设备。" : _smokeTesting ? "无音频测试：未读取 Windows 默认格式。" : "正在读取 Windows 默认格式…", 11.5, Muted); current.TextWrapping = TextWrapping.Wrap; current.Margin = new Thickness(0, 2, 8, 0); actions.Children.Add(current); content.Children.Add(actions);
        apply.ToolTip = "只修改此端点的 Windows 默认格式。外部应用实际格式独立协商，以下方状态为准。";
        bool operating = false, displaying = false, rateChanged = false, bitChanged = false; EndpointDeviceFormat? lastRead = null;
        void SetEnabled(bool enabled) { rates.IsEnabled = enabled; bits.IsEnabled = enabled; apply.IsEnabled = enabled && (rateChanged || bitChanged); reload.IsEnabled = !operating && endpoint is not null; }
        rates.SelectionChanged += (_, _) => { if (!displaying) { rateChanged = rates.SelectedItem is FormatChoice<int> selected && selected.Value != lastRead?.SampleRate; apply.IsEnabled = !operating && lastRead is not null && (rateChanged || bitChanged); } };
        bits.SelectionChanged += (_, _) => { if (!displaying) { bitChanged = bits.SelectedItem is FormatChoice<DeviceSampleFormat> selected && selected.Value != lastRead?.SampleFormat; apply.IsEnabled = !operating && lastRead is not null && (rateChanged || bitChanged); } };
        void Display(EndpointDeviceFormat value)
        {
            lastRead = value; displaying = true;
            try { SelectSetting(rates, value.SampleRate); SelectSetting(bits, value.SampleFormat); } finally { displaying = false; rateChanged = false; bitChanged = false; }
            current.Text = $"Windows 默认：{RateLabel(value.SampleRate)} / {DeviceBitLabel(value.ValidBits, value.ContainerBits, value.SampleFormat == DeviceSampleFormat.Float32)} / {value.Channels} ch";
            current.Foreground = Teal; current.ToolTip = "已从 Windows 重新读取的默认端点格式；不代表当前应用活动流或物理 DAC 格式。";
        }
        async Task OperateAsync(bool write)
        {
            if (operating || endpoint is null || _closing) return;
            int rate = rateChanged && rates.SelectedItem is FormatChoice<int> selectedRate ? selectedRate.Value : 0;
            var bit = bitChanged && bits.SelectedItem is FormatChoice<DeviceSampleFormat> selectedBit ? selectedBit.Value : DeviceSampleFormat.Auto;
            if (write && (lastRead is null || (!rateChanged && !bitChanged))) return;
            operating = true; SetEnabled(false); current.Text = write ? "正在应用并回读 Windows 端点格式…" : "正在读取 Windows 默认格式…"; current.Foreground = Muted;
            try
            {
                var value = await Task.Run(() => write ? _setVirtualEndpointFormat(endpoint.Id, rate, bit) : _readVirtualEndpointFormat(endpoint.Id));
                if (_closing) return; Display(value);
                if (write) ShowNotice($"{VirtualDeviceNaming.GetDisplayName(endpoint.Name)}的 Windows 默认格式已更新；活动应用格式见设备状态。");
            }
            catch (Exception error)
            {
                string reason = error.Message; EndpointDeviceFormat? actual = null;
                if (write) { try { actual = await Task.Run(() => _readVirtualEndpointFormat(endpoint.Id)); } catch (Exception readError) { reason += "；回读失败：" + readError.Message; } }
                if (_closing) return;
                if (actual is not null) Display(actual); else if (lastRead is not null) Display(lastRead);
                current.Text = (actual is not null ? current.Text + " · " : "") + "操作失败：" + reason; current.Foreground = Amber; current.ToolTip = reason;
                if (write) ShowNotice("虚拟端点格式未应用：" + reason, true);
            }
            finally { operating = false; if (!_closing) SetEnabled(lastRead is not null); }
        }
        apply.Click += async (_, _) => await OperateAsync(true); reload.Click += async (_, _) => await OperateAsync(false);
        var editor = new VirtualEndpointFormatEditor(() => OperateAsync(false), () => OperateAsync(true)); _virtualEndpointEditors[id] = editor;
        if (!_smokeTesting && endpoint is not null) _ = editor.Reload();
        return content;
    }

    private AudioDeviceInfo? ResolveVirtualFormatEndpoint(string id, bool input)
    {
        if (!input) return OutputBusRouting.TryResolveVirtualBusEndpoint(_configuration, Output(id), _devices, out var bus, out _) ? bus : null;
        if (!InputDeviceRouting.TryResolveInputEndpoint(Input(id), _devices, out var endpoint, out _) || endpoint is null || endpoint.IsCapture ||
            !VirtualDeviceNaming.TryParse(endpoint.Name, out var role, out _) || role != VirtualDeviceRole.Input) return null;
        return endpoint;
    }

    private async Task VerifyReadVirtualEndpointFormatsForSmokeAsync()
    {
        if (!_smokeTesting) throw new InvalidOperationException("虚拟端点格式验证只能在 smoke 模式执行。");
        foreach (var editor in _virtualEndpointEditors.Values.ToArray()) await editor.Reload();
    }
    private Task VerifyApplyVirtualEndpointFormatForSmokeAsync(string id)
    {
        if (!_smokeTesting) throw new InvalidOperationException("虚拟端点格式验证只能在 smoke 模式执行。");
        return _virtualEndpointEditors[id].Apply();
    }
    private sealed record VirtualEndpointFormatEditor(Func<Task> Reload, Func<Task> Apply);
}
