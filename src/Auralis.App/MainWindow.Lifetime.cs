using System.IO;
using System.Windows;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private TrayIcon? _trayIcon;
    private Task? _exitTask;
    private bool _startupRequested;

    private void InitializeLifetime()
    {
        Loaded += async (_, _) =>
        {
            if (_smokeTesting || _startupRequested) return;
            _startupRequested = true;
            EnsureTrayIcon();
            InitializeSystemAudioRouting();
            try { await StartEngineOnLaunchAsync(); }
            catch (Exception ex) { ShowNotice($"音频引擎启动失败：{ex.Message}", true); }
        };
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
        if (_smokeTesting || !IsLoaded || _closing) return false;
        try
        {
            _trayIcon = new TrayIcon(this, Path.Combine(AppContext.BaseDirectory, "Assets", "auralis.ico"),
                RestoreFromTray, RestartEngineAsync, ExitApplicationAsync);
            UpdateTrayStatus();
            return _trayIcon.IsAvailable;
        }
        catch (Exception ex) { ShowNotice($"托盘图标无法创建：{ex.Message}", true); return false; }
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
        ShowInTaskbar = false; Hide();
    }

    private void RestoreFromTray()
    {
        if (_closing) return;
        ShowInTaskbar = true; Show();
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
        _closing = true; IsEnabled = false; _saveTimer.Stop(); _meterDecayTimer.Stop(); UpdateTrayStatus();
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
