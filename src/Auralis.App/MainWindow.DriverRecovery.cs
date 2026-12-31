using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private DriverRecoveryClient _driverRecoveryClient = new();
    private Task? _driverRecoveryFlow;
    private bool _driverRecoveryInProgress;
    private bool _driverRecoveryBlocked;
    private readonly Button _driverRetryButton = Button("重试加载驱动");

    private UIElement BuildDriverRecoveryStatus()
    {
        var row = new Grid(); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _status.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(_status);
        _driverRetryButton.Visibility = Visibility.Collapsed; _driverRetryButton.FontSize = 12; _driverRetryButton.Padding = new Thickness(7, 1, 7, 1);
        _driverRetryButton.MinHeight = 30; _driverRetryButton.Margin = new Thickness(0, 2, 2, 0);
        _driverRetryButton.ToolTip = "通过 Windows 设备管理器的正常 PnP 流程重新加载一次，只处理异常的 Auralis 设备。";
        AutomationProperties.SetName(_driverRetryButton, "重试加载驱动");
        _driverRetryButton.Click += async (_, _) => await RestartEngineAsync();
        Grid.SetColumn(_driverRetryButton, 1); row.Children.Add(_driverRetryButton);
        return row;
    }

    private Task StartEngineWithDriverRecoveryAsync(bool restart)
    {
        // The complete check/reload/start flow is shared by Loaded, tray and retry buttons.
        if (_driverRecoveryFlow is { IsCompleted: false }) return _driverRecoveryFlow;
        return _driverRecoveryFlow = StartEngineWithDriverRecoveryCoreAsync(restart);
    }

    private async Task StartEngineWithDriverRecoveryCoreAsync(bool restart)
    {
        if (_closing || AudioConfigurationSuppressed) return;
        // Software-engine verification may start its generated-buffer worker, never a helper process.
        if (_smokeTesting)
        {
            if (restart) await ExecuteAudioTransitionAsync(() => Task.CompletedTask);
            else await StartEngineWithoutDriverRecoveryAsync();
            return;
        }
        _driverRecoveryInProgress = true; _engineRequested = false; _busy = true;
        _status.Text = "正在检查虚拟声卡驱动…"; _status.Foreground = Amber; UpdateActions();
        bool ready = false;
        try
        {
            await (_configurationApplies?.DrainAsync() ?? Task.CompletedTask);
            await _engineTransitions.WaitAsync();
            try
            {
                if (_closing) return;
                var status = await _driverRecoveryClient.ReadStatusAsync();
                if (_closing) return;
                if (status is null || status.Ready) ready = true;
                else
                {
                    await _engine.StopAsync(); _running = false;
                    if (_closing) return;
                    if (!status.CanRestart) { ShowDriverRecoveryFailure(status); return; }
                    _status.Text = "正在重新加载虚拟声卡驱动…";
                    ShowNotice("检测到虚拟声卡驱动异常，正在请求 Windows 正常重新加载一次。");
                    int exitCode;
                    try { exitCode = await _driverRecoveryClient.RestartAsync(); }
                    catch (Win32Exception error) when (error.NativeErrorCode == 1223)
                    {
                        ShowDriverRecoveryFailure(null, "已取消驱动重载授权（Windows 1223）；点击“重试加载驱动”可重新尝试。"); return;
                    }
                    if (_closing) return;
                    var after = await _driverRecoveryClient.ReadStatusAsync();
                    if (_closing) return;
                    RefreshDevices(allowWhileBusy: true); RebuildMixer();
                    if (after?.Ready == true) ready = true;
                    else { ShowDriverRecoveryFailure(after ?? status, $"驱动重载后未能正常启动（安装助手退出码 {exitCode}）。"); return; }
                }
                if (ready) { _driverRecoveryBlocked = false; _driverRetryButton.Visibility = Visibility.Collapsed; }
            }
            finally { _engineTransitions.Release(); }
        }
        catch (Exception error)
        {
            if (!_closing) ShowDriverRecoveryFailure(null, "驱动检查或重新加载失败：" + error.Message);
        }
        finally
        {
            _driverRecoveryInProgress = false; _busy = false;
            if (!_closing) UpdateActions();
        }
        if (!ready || _closing) return;
        if (restart) await ExecuteAudioTransitionAsync(() => Task.CompletedTask);
        else await StartEngineWithoutDriverRecoveryAsync();
    }

    private void ShowDriverRecoveryFailure(DriverRecoveryStatus? status, string? reason = null)
    {
        _driverRecoveryBlocked = true; _engineRequested = false;
        _driverRetryButton.Visibility = Visibility.Visible;
        _status.Text = status?.HasSignatureFailure == true ? "Windows 无法验证驱动签名（Code 52）" : reason?.StartsWith("已取消", StringComparison.Ordinal) == true ? "已取消驱动重载" : "虚拟声卡驱动未能加载";
        _status.Foreground = Amber;
        ShowNotice(string.Join("；", new[] { reason, status?.DescribeFailure() }.Where(text => !string.IsNullOrWhiteSpace(text))), true);
    }
}
