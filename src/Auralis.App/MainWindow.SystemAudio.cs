using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private SystemAudioRouting? _systemAudioRouting;
    private ToggleButton? _systemAudioToggle;
    private Button? _systemAudioRestore;
    private ComboBox? _systemAudioInput;
    private TextBlock? _systemAudioStatus;
    private bool _systemAudioOperation;
    private bool _systemAudioEngineWasRunning;
    private DateTime _systemAudioLastRefresh;
    private string? _systemAudioRecoveryError;
    private string? _systemAudioSignalPathFingerprint;
    private static string SystemAudioReceiptPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "system-audio-routing.json");

    private UIElement BuildSystemAudioRoutingPanel()
    {
        var content = new StackPanel();
        var selection = new DockPanel();
        var label = Text("系统声音接管", 13, null, FontWeights.SemiBold); label.Margin = new Thickness(0, 0, 14, 0); selection.Children.Add(label);
        var toggle = new ToggleButton { Content = "接管系统声音", Padding = new Thickness(12, 5, 12, 5), MinHeight = 32, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
        _systemAudioToggle = toggle; AutomationProperties.SetName(toggle, "接管系统声音");
        var choices = _devices.Where(device => !device.IsCapture && VirtualDeviceNaming.TryParse(device.Name, out var role, out _) && role == VirtualDeviceRole.Input)
            .Select(device => new SystemAudioInputOption(device.Id, VirtualDeviceNaming.GetDisplayName(device.Name))).OrderBy(option => option.Name, StringComparer.Ordinal).ToArray();
        var input = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(SystemAudioInputOption.Name), MinHeight = 32, FontSize = 12, MaxWidth = 210, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 130 };
        _systemAudioInput = input; AutomationProperties.SetName(input, "系统播放入口");
        var restore = Button("恢复原设备"); restore.FontSize = 12; restore.MinHeight = 32; restore.Margin = new Thickness(10, 0, 0, 0); _systemAudioRestore = restore; DockPanel.SetDock(restore, Dock.Right); selection.Children.Add(restore); DockPanel.SetDock(toggle, Dock.Right); selection.Children.Add(toggle); selection.Children.Add(input); content.Children.Add(selection);
        var status = Text("未接管；系统默认设备保持原设置。", 12, Muted); status.TextWrapping = TextWrapping.Wrap; status.Margin = new Thickness(0, 7, 0, 0); _systemAudioStatus = status; content.Children.Add(status);
        label.ToolTip = "将使用系统默认输出的应用送入所选虚拟输入。共享应用仍经过 Windows Audio Engine。关闭接管或退出时恢复原设备。";
        toggle.ToolTip = "启用后把系统、多媒体、通信的默认播放设备切到所选虚拟输入。请先将该输入发送至明确选择的物理 A 输出。";
        restore.ToolTip = "只恢复由 Auralis 修改且仍指向本虚拟输入的默认角色；保留你在 Windows 中后来手动选择的设备。";
        toggle.Click += async (_, _) => await ChangeSystemAudioRoutingAsync(toggle.IsChecked == true);
        restore.Click += (_, _) => { RestoreSystemAudioRoutingOnExit(); RefreshSystemAudioRoutingVisuals(); };
        if (!_smokeTesting) TryInitializeSystemAudioRouting(showRecoveryNotice: false);
        var snapshot = TryGetSystemAudioStatus(); input.SelectedItem = choices.FirstOrDefault(choice => choice.Id == snapshot?.TargetDeviceId) ?? choices.FirstOrDefault();
        RefreshSystemAudioRoutingVisuals(snapshot);
        return new Border { Background = Panel, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 10, 0, 0), Child = content };
    }

    private void InitializeSystemAudioRouting()
    {
        // Ordinary startup only reads an existing exact receipt. A fresh install stays off.
        if (_smokeTesting || !File.Exists(SystemAudioReceiptPath)) return;
        TryInitializeSystemAudioRouting(showRecoveryNotice: true);
    }

    private bool TryInitializeSystemAudioRouting(bool showRecoveryNotice)
    {
        if (_smokeTesting) return false;
        if (_systemAudioRouting is not null) return true;
        try
        {
            _systemAudioRouting = new SystemAudioRouting(new WindowsSystemAudioEndpointPolicy(), SystemAudioReceiptPath); _systemAudioRecoveryError = null;
            if (showRecoveryNotice && _systemAudioRouting.GetStatus().HasRecoveryReceipt)
                ShowNotice("发现上次系统声音接管的恢复记录。可在音频设置中恢复原设备；本次启动未重新修改默认设备。");
            return true;
        }
        catch (Exception error)
        {
            _systemAudioRecoveryError = error.Message;
            if (showRecoveryNotice) ShowNotice(error.Message, true);
            return false;
        }
    }

    private async Task ChangeSystemAudioRoutingAsync(bool enable)
    {
        if (_closing || _smokeTesting || _systemAudioOperation) return;
        _systemAudioOperation = true; RefreshSystemAudioRoutingVisuals();
        try
        {
            if (!TryInitializeSystemAudioRouting(showRecoveryNotice: false)) throw new InvalidOperationException(_systemAudioRecoveryError ?? "无法初始化系统播放策略。");
            if (!enable)
            {
                var restored = _systemAudioRouting!.Restore();
                if (restored.Errors.Count > 0) throw new InvalidOperationException(string.Join("；", restored.Errors));
                ShowNotice("已结束系统声音接管；你在 Windows 中另外选择的设备已保留。");
                return;
            }
            if (_systemAudioInput?.SelectedItem is not SystemAudioInputOption target) throw new InvalidOperationException("未找到可用的虚拟输入播放端点。请先安装驱动并刷新设备。");
            await WaitForPendingConfigurationAsync();
            if (_closing) return;
            ValidateSystemAudioSignalPath(target.Id);
            _systemAudioRouting!.Enable(target.Id); _systemAudioEngineWasRunning = true;
            ShowNotice($"系统声音已接入{target.Name}。已固定选择其他设备的应用仍使用其原设置；部分应用需要重新开始播放。");
        }
        catch (Exception error) { ShowNotice(error.Message, true); }
        finally
        {
            _systemAudioOperation = false; RefreshSystemAudioRoutingVisuals();
            RefreshSystemAudioRoutingStatus(_engine.GetStatus());
        }
    }

    private void ValidateSystemAudioSignalPath(string targetDeviceId)
    {
        var status = _engine.GetStatus();
        var active = _engine.GetConfiguration();
        ValidateSystemAudioSignalPathCore(targetDeviceId, status, active);
    }

    private void ValidateSystemAudioSignalPathCore(string targetDeviceId, EngineStatus status, MixerConfiguration? active)
    {
        if (!status.IsRunning || _busy) throw new InvalidOperationException("请先让音频引擎正常运行，再接管系统声音。");
        if (active is null) throw new InvalidOperationException("引擎尚未应用场景。");
        var capture = status.Devices?.FirstOrDefault(device => device.IsVirtualBridge && device.IsCapture && device.DeviceId == targetDeviceId);
        if (capture is null) throw new InvalidOperationException("当前引擎未连接所选虚拟输入。请在输入条中选择它，再接管系统声音。");
        var input = active.Inputs.FirstOrDefault(input => input.Id == capture.StripId);
        if (input is null || input.Muted || (active.Inputs.Any(item => item.Solo) && !input.Solo))
            throw new InvalidOperationException("所选虚拟输入已静音或被其他输入的独奏排除。请先恢复其播放路径。");
        bool hasOutput = active.Outputs.Any(output => !output.Muted && !OutputBusAddressing.IsVirtual(active, output) &&
            output.DeviceId is { Length: > 0 } id && id is not ("default" or "external") &&
            _devices.Any(device => device.Id == id && !device.IsCapture && !device.IsVirtual) &&
            status.Devices?.Any(device => device.StripId == output.Id && device.DeviceId == id && !device.IsCapture && !device.IsVirtualBridge) == true &&
            active.Routes.Any(route => route.InputId == input.Id && route.OutputId == output.Id && route.Enabled &&
                (route.ChannelMap is null || route.ChannelMap.Any(channel => channel >= 0)) &&
                (route.ChannelMatrix is null || route.ChannelMatrix.Any(gain => gain != 0))));
        if (!hasOutput) throw new InvalidOperationException("请先把此输入发送到未静音的 A 输出，并为该输出明确选择物理设备。接管时不能使用‘系统默认’，以免声音回到虚拟输入形成回路。");
    }

    private void RestoreSystemAudioRoutingOnExit()
    {
        // This hook also runs for smoke windows. Do not create a real policy adapter here.
        if (_systemAudioRouting is null) return;
        try
        {
            var result = _systemAudioRouting.Restore();
            if (result.Errors.Count > 0) { _systemAudioRecoveryError = string.Join("；", result.Errors); ShowNotice("部分系统播放设备未恢复；已保留恢复记录。" + _systemAudioRecoveryError, true); }
            else _systemAudioRecoveryError = null;
        }
        catch (Exception error) { _systemAudioRecoveryError = error.Message; ShowNotice("恢复系统播放设备失败：" + error.Message, true); }
    }

    private void RefreshSystemAudioRoutingStatus(EngineStatus status)
    {
        if (_closing || _smokeTesting || _systemAudioRouting is null || _systemAudioOperation) return;
        bool stoppedAfterAttempt = !status.IsRunning && !_busy && (_systemAudioEngineWasRunning || _engineRequested);
        if (stoppedAfterAttempt)
        {
            var snapshot = TryGetSystemAudioStatus();
            if (snapshot?.HasRecoveryReceipt == true) RestoreSystemAudioRoutingOnExit();
            _systemAudioEngineWasRunning = false; RefreshSystemAudioRoutingVisuals(); return;
        }
        if (status.IsRunning) _systemAudioEngineWasRunning = true;
        if ((DateTime.UtcNow - _systemAudioLastRefresh).TotalSeconds < 1) return;
        _systemAudioLastRefresh = DateTime.UtcNow;
        var current = TryGetSystemAudioStatus();
        if (!_busy && status.IsRunning && current?.IsActive == true && current.TargetDeviceId is { } target)
        {
            var active = _engine.GetConfiguration();
            // Stream identity may change without a scene edit (for example an unplugged DAC).
            // IsActive is intentionally absent: a connected virtual input can be waiting for playback.
            string fingerprint = target + JsonSerializer.Serialize(new
            {
                Configuration = active,
                Streams = status.Devices?.Select(device => new { device.StripId, device.DeviceId, device.IsCapture, device.IsVirtualBridge })
                    .OrderBy(device => device.StripId, StringComparer.Ordinal).ThenBy(device => device.DeviceId, StringComparer.Ordinal)
            });
            if (fingerprint != _systemAudioSignalPathFingerprint)
            {
                try { ValidateSystemAudioSignalPathCore(target, status, active); _systemAudioSignalPathFingerprint = fingerprint; }
                catch (Exception error)
                {
                    RestoreSystemAudioRoutingOnExit(); _systemAudioSignalPathFingerprint = null;
                    ShowNotice("系统声音接管已结束：" + error.Message + (_systemAudioRecoveryError is null ? "" : "；恢复提示：" + _systemAudioRecoveryError), true);
                    current = TryGetSystemAudioStatus();
                }
            }
        }
        RefreshSystemAudioRoutingVisuals(current);
    }

    private SystemAudioRoutingStatus? TryGetSystemAudioStatus()
    {
        try { return _systemAudioRouting?.GetStatus(); }
        catch (Exception error) { _systemAudioRecoveryError = error.Message; return null; }
    }

    private void RefreshSystemAudioRoutingVisuals(SystemAudioRoutingStatus? snapshot = null)
    {
        if (_systemAudioToggle is null || _systemAudioStatus is null) return;
        snapshot ??= TryGetSystemAudioStatus();
        _systemAudioToggle.IsChecked = snapshot?.IsActive == true;
        _systemAudioToggle.IsEnabled = !_systemAudioOperation && !_busy && !_smokeTesting && (_systemAudioInput?.Items.Count > 0 || snapshot?.HasRecoveryReceipt == true);
        if (_systemAudioInput is not null) _systemAudioInput.IsEnabled = !_systemAudioOperation && snapshot?.HasRecoveryReceipt != true;
        if (_systemAudioRestore is not null) _systemAudioRestore.IsEnabled = !_systemAudioOperation && snapshot?.HasRecoveryReceipt == true;
        string? targetName = _devices.FirstOrDefault(device => device.Id == snapshot?.TargetDeviceId)?.Name;
        if (_systemAudioRecoveryError is not null) { _systemAudioStatus.Text = _systemAudioRecoveryError; _systemAudioStatus.Foreground = Amber; }
        else if (snapshot?.IsActive == true) { _systemAudioStatus.Text = $"实际默认播放：{snapshot.ActiveRoles.Count}/3 个系统角色 → {(targetName is null ? "虚拟输入（未连接）" : VirtualDeviceNaming.GetDisplayName(targetName))}"; _systemAudioStatus.Foreground = Teal; }
        else if (snapshot?.HasRecoveryReceipt == true) { _systemAudioStatus.Text = "系统默认设备已改变；保留了上次接管记录，可恢复原设备。"; _systemAudioStatus.Foreground = Amber; }
        else { _systemAudioStatus.Text = "未接管；系统默认设备保持原设置。"; _systemAudioStatus.Foreground = Muted; }
    }
    private sealed record SystemAudioInputOption(string Id, string Name);
}
