using System.IO;
using System.Windows;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private TrayIcon? _trayIcon;
    private Task? _exitTask;
    private bool _startupRequested;
    private bool _loginStartup;

    internal void ConfigureLoginStartup(bool enabled)
    {
        _loginStartup = enabled;
        ShowActivated = !enabled;
        ShowInTaskbar = !enabled;
        Opacity = enabled ? 0 : 1;
    }

    // A hidden HWND receives shell callbacks. Never call Show or wait for Loaded at login.
    internal async Task StartInTrayAsync()
    {
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        await StartSessionAsync();
    }

    private async Task StartSessionAsync()
    {
        if (_smokeTesting || _startupRequested) return;
        _startupRequested = true;
        ReadConsoleStartup();
        if (!EnsureTrayIcon() && _loginStartup) _ = RetryTrayRegistrationAsync();
        WriteStartupState("starting");
        InitializeSystemAudioRouting();
        IsEnabled = false;
        try
        {
            CustomHooks.ValidateFiles();
            await StartEngineOnLaunchAsync();
        }
        catch (Exception ex)
        {
            await StopEngineByRequestAsync();
            WriteStartupState("failed", ex.Message);
            if (_loginStartup) ShowNotice("自动启动未完成，请从托盘查看原因。" + ex.Message, true);
            else
            {
                MessageBox.Show($"启动已停止：{ex.Message}", "Auralis", MessageBoxButton.OK, MessageBoxImage.Error);
                await ExitApplicationAsync();
                Application.Current.Shutdown(1);
            }
        }
        finally { if (!_closing) IsEnabled = true; }
    }

    private void InitializeLifetime()
    {
        Loaded += async (_, _) => await StartSessionAsync();
        IsVisibleChanged += (_, _) => UpdatePresentation();
        StateChanged += (_, _) => UpdatePresentation();
        Activated += (_, _) => UpdatePresentation();
        Deactivated += (_, _) => UpdatePresentation();
        Closed += (_, _) =>
        {
            _trayIcon?.Dispose(); _trayIcon = null;
            if (Application.Current is not null) Application.Current.SessionEnding -= OnSessionEnding;
        };
        if (Application.Current is not null) Application.Current.SessionEnding += OnSessionEnding;
    }

    private bool EnsureTrayIcon()
    {
        if (_trayIcon is not null) return _trayIcon.IsAvailable;
        if (_smokeTesting || _shellSource is null || _closing) return false;
        try
        {
            _trayIcon = new TrayIcon(this, Path.Combine(AppContext.BaseDirectory, "Assets", "auralis.ico"),
                RestoreFromTray, RestartEngineAsync, ExitApplicationAsync);
            UpdateTrayStatus();
            return _trayIcon.IsAvailable;
        }
        catch (Exception ex) { ShowNotice($"托盘图标无法创建：{ex.Message}", true); return false; }
    }

    private async Task RetryTrayRegistrationAsync()
    {
        // Explorer may not have finished creating the notification area at sign-in.
        foreach (int delay in new[] { 500, 1000, 2000, 4000, 8000 })
        {
            await Task.Delay(delay);
            if (_closing || _trayIcon?.IsAvailable == true) return;
            UpdateTrayStatus();
            if (EnsureTrayIcon()) return;
        }
    }

    private void HideToTray()
    {
        if (_closing || _smokeTesting) return;
        if (!EnsureTrayIcon() || _trayIcon is not { IsAvailable: true })
        {
            WindowState = WindowState.Minimized;
            ShowNotice("系统托盘暂不可用，窗口已最小化；音频引擎继续运行。", true);
            return;
        }
        PersistQuietly();
        Hide(); ShowInTaskbar = false;
    }

    private void RestoreFromTray()
    {
        if (_closing) return;
        EnsureConsole();
        Opacity = 1; ShowActivated = true; ShowInTaskbar = true; Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); Focus();
    }

    private void UpdateTrayStatus() => _trayIcon?.UpdateStatus(
        _closing ? "Auralis · 正在退出" : _busy ? "Auralis · 正在应用音频设置" :
        _running ? "Auralis · 音频引擎运行中" : "Auralis · 音频引擎未运行，打开控制台查看原因");

    private Task ExitApplicationAsync() => _exitTask ??= ExitApplicationCoreAsync();

    private async Task ExitApplicationCoreAsync()
    {
        if (_closing) return;
        _closing = true; IsEnabled = false; _saveTimer.Stop(); UpdatePresentation(); UpdateTrayStatus();
        try
        {
            await WaitForPendingConfigurationAsync();
            PersistQuietly();
            RestoreSystemAudioRoutingOnExit();
            try { await _engine.StopAsync(); } catch { }
            try { await DisposeServicesAsync(); } catch { }
        }
        finally
        {
            _engine.StatusChanged -= OnEngineStatus;
            _engine.Dispose(); _trayIcon?.Dispose(); _trayIcon = null;
            _allowClose = true; Close();
        }
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        // Windows owns logoff/shutdown; it must never turn into a tray-only close.
        _closing = true; _allowClose = true; PersistQuietly();
        RestoreSystemAudioRoutingOnExit();
        _trayIcon?.Dispose(); _trayIcon = null;
    }
}
