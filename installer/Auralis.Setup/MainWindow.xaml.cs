using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Auralis.Setup;

public partial class MainWindow : Window
{
    private bool _initialized;
    private bool _installing;
    private bool _preview;
    private bool _completed;
    private bool _rebootRequired;
    private string? _installedAppPath;
    private string? _logPath;
    private ExistingInstallation? _existingInstallation;
    private PendingUpdateRecovery? _pendingRecovery;
    private string? _installationReadError;
    private readonly SetupOptions _previewOptions;
    private string _standardScopeDescription = "";
    private string _standardDriverSummaryDetail = "";
    private bool IsTestSigningBuild => !SetupEngine.PayloadInfo.AppOnly
        && string.Equals(SetupEngine.PayloadInfo.DriverSigningMode, "test-self-signed", StringComparison.Ordinal);

    public MainWindow(SetupOptions? initialOptions = null, bool startInstall = false)
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(920, workArea.Width);
        Height = Math.Min(660, workArea.Height);
        MinWidth = Math.Min(700, workArea.Width);
        MinHeight = Math.Min(490, workArea.Height);
        var options = initialOptions ?? new SetupOptions(SetupEngine.DefaultInstallPath, 3, 3, true);
        _previewOptions = options;
        try
        {
            _pendingRecovery = SetupEngine.GetPendingRecovery();
            if (_pendingRecovery is null) _existingInstallation = SetupEngine.GetExistingInstallation();
        }
        catch (Exception error) { _installationReadError = error.Message; }
        if (_existingInstallation is { } existing)
        {
            options = options with { InstallPath = existing.InstallPath, InputCount = Math.Max(options.InputCount, existing.InputCount), OutputCount = Math.Max(options.OutputCount, existing.OutputCount) };
            PageTitle.Text = "更新 Auralis";
            PageSubtitle.Text = "在原位置更新应用与驱动。用户场景、路由和设置将保留；更新前会正常退出正在运行的 Auralis。";
            InstallButton.Content = "更新";
            InstallPathBox.IsReadOnly = true;
        }
        ConfigureOptions(options);
        var info = SetupEngine.PayloadInfo;
        VersionText.Text = $"安装程序     {info.Version}   ·   x64";
        SpaceText.Text = $"约 {info.UncompressedBytes / (1024d * 1024):N0} MB";
        SpaceText.ToolTip = "安装过程中另需临时解压空间，安装程序会检查可用空间。";
        AsioSummary.Visibility = info.IncludesAsio ? Visibility.Visible : Visibility.Collapsed;
        if (!info.AppOnly)
        {
            DriverSummary.Visibility = Visibility.Visible;
            ScopeTitle.Text = "虚拟声卡驱动";
            ScopeDescription.Text = "此安装包包含驱动。安装时会根据所选数量创建虚拟音频设备，Windows 可能要求重启。";
        }
        if (IsTestSigningBuild)
        {
            Height = Math.Min(824, workArea.Height);
            TestSigningPanel.Visibility = Visibility.Visible;
            ScopeTitle.Text = "完整测试签名版";
            ScopeDescription.Text = "包含应用、音频引擎与测试自签名驱动。安装驱动前需要确认下方的证书授权。";
            DriverSummaryDetail.Text = "测试自签名；按所选数量创建音频设备";
            CertificateHashText.Text = info.DriverCertificateSha256 ?? "安装包未提供证书指纹";
            CertificateHashText.ToolTip = CertificateHashText.Text;
        }
        if (_existingInstallation is not null && !info.AppOnly) DriverSummaryDetail.Text = "更新原有设备；增加上限时创建新通道";
        _standardScopeDescription = ScopeDescription.Text;
        _standardDriverSummaryDetail = DriverSummaryDetail.Text;
        _initialized = true;
        UpdateTopology();
        ClearValidation();
        if (_pendingRecovery is not null) SetRecoveryState();
        else if (_installationReadError is not null) SetInstallationReadError(_installationReadError);
        SourceInitialized += (_, _) => SetDarkTitleBar();
        if (startInstall && _pendingRecovery is null && _installationReadError is null) Loaded += async (_, _) => await BeginInstallAsync();
    }

    public SetupOptions CurrentOptions => ReadOptions();

    private SetupOptions ReadOptions() => new(InstallPathBox.Text.Trim(),
        InputCountBox.SelectedItem is int inputs ? inputs : 3,
        OutputCountBox.SelectedItem is int outputs ? outputs : 3,
        ShortcutsBox.IsChecked == true,
        _pendingRecovery is null && IsTestSigningBuild && TrustCertificateBox.IsChecked == true);

    private void ConfigureOptions(SetupOptions options)
    {
        _initialized = false;
        if (_pendingRecovery is { } recovery)
            options = options with { InstallPath = recovery.InstallPath, InputCount = recovery.InputCount, OutputCount = recovery.OutputCount, TrustTestCertificate = false };
        int minimumInputs = _existingInstallation?.InputCount ?? 1, minimumOutputs = _existingInstallation?.OutputCount ?? 1;
        InputCountBox.ItemsSource = _pendingRecovery is null ? Enumerable.Range(minimumInputs, 11 - minimumInputs).ToArray() : new[] { options.InputCount };
        OutputCountBox.ItemsSource = _pendingRecovery is null ? Enumerable.Range(minimumOutputs, 11 - minimumOutputs).ToArray() : new[] { options.OutputCount };
        InputCountBox.SelectedItem = Math.Clamp(options.InputCount, 1, 10);
        OutputCountBox.SelectedItem = Math.Clamp(options.OutputCount, 1, 10);
        InstallPathBox.Text = options.InstallPath;
        InstallPathBox.IsReadOnly = _pendingRecovery is not null || _existingInstallation is not null;
        ShortcutsBox.IsChecked = options.CreateShortcuts;
        TrustCertificateBox.IsChecked = options.TrustTestCertificate;
        _initialized = true;
    }

    private void CertificateConsent_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized) ClearValidation();
    }

    private void Count_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        UpdateTopology();
        ClearValidation();
    }

    private void Settings_Changed(object sender, TextChangedEventArgs e)
    {
        if (_initialized) ClearValidation();
    }

    private void ClearValidation()
    {
        if (_installing || _completed || _pendingRecovery is not null || _installationReadError is not null) return;
        MessagePanel.Visibility = Visibility.Collapsed;
        StatusText.Text = _existingInstallation is null ? "准备就绪" : "已找到现有安装，将原位更新";
        StatusText.Foreground = (Brush)FindResource("Text");
        StatusDetail.Text = SetupEngine.PayloadInfo.AppOnly
            ? "开发预览：不安装虚拟声卡驱动"
            : IsTestSigningBuild
                ? TrustCertificateBox.IsChecked == true ? "准备将驱动交由 Windows 安装" : "请确认测试证书信任"
                : "安装时将创建虚拟音频设备";
        StatusDetail.ToolTip = StatusDetail.Text;
    }

    private void UpdateTopology()
    {
        var options = ReadOptions();
        DrawAddresses(InputPreview, "IN", options.InputCount, "#64E2C4");
        DrawAddresses(OutputPreview, "A", options.OutputCount, "#F6C478");
        TopologyTitle.Text = _pendingRecovery is null ? "安装后的通道配置" : "保留的通道配置";
        CountSummary.Text = $"{options.InputCount} 个输入通道，{options.OutputCount} 个输出总线；" + (_pendingRecovery is not null ? "恢复期间保留原配置。" : "每组最多 10 个。" + (_existingInstallation is null ? "" : "更新保留现有通道，可增加上限。"));
    }

    private static void DrawAddresses(WrapPanel panel, string prefix, int count, string color)
    {
        panel.Children.Clear();
        var brush = (Brush)new BrushConverter().ConvertFromString(color)!;
        for (var i = 1; i <= count; i++)
        {
            panel.Children.Add(new Border
            {
                Margin = new Thickness(0, 0, 4, 4),
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(prefix == "IN" ? Color.FromRgb(0x1D, 0x38, 0x37) : Color.FromRgb(0x38, 0x2F, 0x21)),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"{prefix}{i}", Foreground = brush, FontFamily = new FontFamily("Consolas"),
                    FontSize = 12, FontWeight = FontWeights.SemiBold, MinWidth = 22, TextAlignment = TextAlignment.Center
                }
            });
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingRecovery is not null || _installationReadError is not null) return;
        if (_existingInstallation is not null) { ShowMessage("更新将沿用现有安装位置，并保留用户场景和设置。", false); return; }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择安装位置的上级文件夹",
            Multiselect = false
        };
        try
        {
            var path = InstallPathBox.Text.Trim();
            var parent = Path.GetDirectoryName(path);
            if (parent is not null && Directory.Exists(parent)) dialog.InitialDirectory = parent;
            if (dialog.ShowDialog(this) == true)
            {
                InstallPathBox.Text = Path.GetFileName(dialog.FolderName.TrimEnd(Path.DirectorySeparatorChar)).Equals("Auralis", StringComparison.OrdinalIgnoreCase)
                    ? dialog.FolderName : Path.Combine(dialog.FolderName, "Auralis");
            }
        }
        catch (Exception exception) { ShowMessage($"无法选择安装位置：{exception.Message}", true); }
    }

    private void SetRecoveryState(string? message = null, bool error = false)
    {
        if (_pendingRecovery is not { } recovery) return;
        _completed = false;
        _rebootRequired = false;
        _installedAppPath = null;
        _existingInstallation = null;
        _installationReadError = null;
        ConfigureOptions(ReadOptions());
        UpdateTopology();
        var committed = recovery.State is "commit-ready" or "committed";
        var commitReady = recovery.State == "commit-ready";
        var applicationRestored = recovery.State == "application-restored-driver-pending";
        var driverRestored = recovery.State is "driver-restored" or "files-restored";
        PageTitle.Text = committed ? "完成上次更新" : "恢复 Auralis 更新";
        PageSubtitle.Text = commitReady ? "更新文件与安装资料已就绪。请完成更新收尾后，再进行新的安装或更新。" : committed ? "上次更新已提交。请完成遗留资料清理后，再进行新的安装或更新。" : "上次更新尚未完成。请先处理恢复，再进行新的安装或更新。";
        RecoveryPanel.Visibility = Visibility.Visible;
        RecoveryPanel.IsEnabled = true;
        RecoveryHeading.Text = commitReady ? "更新资料已就绪，等待收尾" : committed ? "更新已提交，等待清理" : driverRestored ? "驱动恢复已记录，等待收尾" : applicationRestored ? "旧应用已恢复，驱动仍待恢复" : "驱动恢复尚未完成";
        RecoverySummary.Text = commitReady
            ? "完成更新收尾会核对这次更新的最终记录并清理备份与恢复资料，不会恢复旧应用或重复安装驱动。"
            : committed
            ? "完成更新清理仅处理这次更新留下的备份与恢复资料，不会重复安装驱动。"
            : driverRestored
                ? "已记录旧驱动恢复。请继续恢复操作，核对并完成应用与安装资料的恢复。"
                : "恢复旧应用仅还原控制台，不代表驱动已恢复。重试驱动恢复会使用保留的旧驱动包；失败时仍会保留资料并显示具体原因。";
        RecoveryBackupPath.Text = recovery.BackupPath;
        RecoveryBackupPath.ToolTip = recovery.BackupPath;
        RecoveryRecordsPath.Text = recovery.RecoveryPath;
        RecoveryRecordsPath.ToolTip = recovery.RecoveryPath;
        RestoreApplicationButton.Visibility = RecoverDriverButton.Visibility = committed ? Visibility.Collapsed : Visibility.Visible;
        RestoreApplicationButton.IsEnabled = !committed && !applicationRestored && !driverRestored;
        RestoreApplicationButton.ToolTip = applicationRestored || driverRestored ? "旧应用已恢复或正在完成恢复，无需重复此操作。" : "仅恢复旧版控制台，保留驱动包与恢复记录。";
        RecoverDriverButton.IsEnabled = !committed;
        RecoverDriverButton.ToolTip = "使用保留的驱动包继续恢复；不会更改 Windows 启动或安全设置。";
        CleanupCommittedButton.Visibility = committed ? Visibility.Visible : Visibility.Collapsed;
        CleanupCommittedButton.IsEnabled = true;
        CleanupCommittedButton.Content = commitReady ? "完成更新收尾" : "完成更新清理";
        OptionsPanel.IsEnabled = false;
        TestSigningPanel.IsEnabled = false;
        RecoveryTrustNote.Visibility = IsTestSigningBuild ? Visibility.Visible : Visibility.Collapsed;
        if (IsTestSigningBuild) ScopeDescription.Text = "此包包含应用、音频引擎与测试自签名驱动。当前处理已有安装的恢复，不会新增证书信任。";
        if (!SetupEngine.PayloadInfo.AppOnly) DriverSummaryDetail.Text = commitReady ? "更新资料已就绪，等待完成收尾" : committed ? "已有更新已提交，等待清理" : driverRestored ? "旧驱动恢复已记录，等待完成恢复" : "驱动状态仍待恢复确认";
        InstallProgress.Visibility = Visibility.Collapsed;
        InstallProgress.IsIndeterminate = false;
        InstallButton.IsEnabled = false;
        InstallButton.Visibility = Visibility.Collapsed;
        CloseButton.IsEnabled = true;
        CloseButton.Visibility = Visibility.Visible;
        StatusText.Text = commitReady ? "等待完成更新收尾" : committed ? "等待完成更新清理" : driverRestored ? "恢复仍待收尾" : applicationRestored ? "旧应用已恢复；驱动仍待恢复" : "等待选择恢复操作";
        StatusText.Foreground = (Brush)FindResource("Bus");
        StatusDetail.Text = commitReady ? "请保留备份与恢复资料，直至收尾完成" : committed ? "请保留备份与恢复资料，直至清理完成" : "驱动恢复完成前，不会显示安装完成";
        StatusDetail.ToolTip = StatusDetail.Text;
        if (message is null) MessagePanel.Visibility = Visibility.Collapsed;
        else ShowMessage(_logPath is null ? message : $"{message}\n日志：{_logPath}", error);
    }

    private void SetInstallationReadError(string message)
    {
        _installationReadError = message;
        _completed = false;
        _rebootRequired = false;
        _installedAppPath = null;
        OptionsPanel.IsEnabled = TestSigningPanel.IsEnabled = RecoveryPanel.IsEnabled = false;
        InstallButton.IsEnabled = false;
        PageTitle.Text = "无法读取安装状态";
        PageSubtitle.Text = "请保留安装目录、旧版本备份和恢复资料。修复记录后重新打开安装程序。";
        StatusText.Text = "安装状态需要检查";
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x76, 0x7A));
        StatusDetail.Text = "未执行新的安装或恢复操作";
        StatusDetail.ToolTip = StatusDetail.Text;
        InstallProgress.Visibility = Visibility.Collapsed;
        CloseButton.IsEnabled = true;
        CloseButton.Visibility = Visibility.Visible;
        ShowMessage(message, true);
    }

    private async void RestoreApplication_Click(object sender, RoutedEventArgs e) => await BeginRecoveryAsync("restore-application");
    private async void RecoverDriver_Click(object sender, RoutedEventArgs e) => await BeginRecoveryAsync("recover-driver");
    private async void CleanupCommitted_Click(object sender, RoutedEventArgs e) => await BeginRecoveryAsync("cleanup-committed");

    private async Task BeginRecoveryAsync(string action)
    {
        if (_installing || _preview || _pendingRecovery is null || _installationReadError is not null) return;
        var options = ReadOptions() with { RecoveryAction = action, TrustTestCertificate = false };
        try { SetupEngine.ValidateOptions(options); }
        catch (Exception exception)
        {
            try { _pendingRecovery = SetupEngine.GetPendingRecovery(); }
            catch (Exception recoveryError) { SetInstallationReadError($"{exception.Message}\n{recoveryError.Message}"); return; }
            if (_pendingRecovery is not null) SetRecoveryState(exception.Message, true);
            else SetInstallationReadError($"{exception.Message}\n恢复记录已变化，请重新打开安装程序以确认当前状态。");
            return;
        }
        await RunOperationAsync(options);
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_preview || _pendingRecovery is not null || _installationReadError is not null) return;
        if (_completed)
        {
            if (_rebootRequired || _installedAppPath is null)
            {
                Close();
                return;
            }
            try
            {
                if (_installedAppPath is null || !File.Exists(_installedAppPath))
                    throw new FileNotFoundException("没有找到已安装的 Auralis，请检查安装目录。");
                Process.Start(new ProcessStartInfo(_installedAppPath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(_installedAppPath) });
                Close();
            }
            catch (Exception exception) { ShowMessage($"无法打开 Auralis：{exception.Message}", true); }
            return;
        }
        await BeginInstallAsync();
    }

    private async Task BeginInstallAsync()
    {
        if (_installing || _preview || _pendingRecovery is not null || _installationReadError is not null) return;
        var options = ReadOptions();
        try
        {
            SetupEngine.ValidateOptions(options);
            if (!Path.IsPathFullyQualified(options.InstallPath)) throw new ArgumentException(@"请输入完整的安装位置，例如 C:\Program Files\Auralis。");
            if (!Path.GetFileName(Path.GetFullPath(options.InstallPath).TrimEnd(Path.DirectorySeparatorChar)).Equals("Auralis", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请使用名为 Auralis 的专用安装文件夹。");
            if (options.InputCount is < 1 or > 10 || options.OutputCount is < 1 or > 10)
                throw new ArgumentException("输入通道和输出总线数量必须介于 1 到 10。");
        }
        catch (Exception exception)
        {
            ShowMessage(exception.Message, true);
            StatusText.Text = "请检查安装设置";
            InstallPathBox.Focus();
            return;
        }
        if (IsTestSigningBuild && !options.TrustTestCertificate)
        {
            ShowMessage("请在「驱动与证书」中勾选授权，允许安装驱动时将此包的 Auralis 测试证书添加到本机的 Root 与 TrustedPublisher 存储。", true);
            StatusText.Text = "需要确认测试证书信任";
            TrustCertificateBox.Focus();
            TrustCertificateBox.BringIntoView();
            return;
        }
        await RunOperationAsync(options);
    }

    private async Task RunOperationAsync(SetupOptions options)
    {
        _installing = true;
        _logPath = null;
        SetBusyState(options.RecoveryAction);
        try
        {
            var progress = new Progress<SetupProgress>(UpdateProgress);
            var result = await SetupEngine.InstallAsync(options, progress);
            _logPath = result.LogPath;
            _installing = false;
            try { _pendingRecovery = SetupEngine.GetPendingRecovery(); }
            catch (Exception exception) { SetInstallationReadError($"{result.Message}\n{exception.Message}"); return; }
            if (_pendingRecovery is not null) SetRecoveryState(result.Message, !result.Success && !result.DriverRecoveryPending);
            else if (result.DriverRecoveryPending) SetInstallationReadError($"{result.Message}\n恢复资料需要检查，驱动恢复尚未得到确认。请保留安装目录与备份。");
            else if (result.Success) SetCompleteState(result.Message, result.InstalledAppPath, result.RebootRequired, options.RecoveryAction == "none" ? null : options.RecoveryAction == "cleanup-committed" ? "更新清理完成" : "恢复完成");
            else if (options.RecoveryAction != "none") SetInstallationReadError($"{result.Message}\n恢复记录已变化，请重新打开安装程序以确认当前状态。");
            else SetErrorState(result.Message);
        }
        catch (Exception exception)
        {
            _installing = false;
            try { _pendingRecovery = SetupEngine.GetPendingRecovery(); }
            catch (Exception recoveryError) { SetInstallationReadError($"{exception.Message}\n{recoveryError.Message}"); return; }
            if (_pendingRecovery is not null) SetRecoveryState(exception.Message, true);
            else if (options.RecoveryAction != "none") SetInstallationReadError($"{exception.Message}\n请保留安装目录与备份，重新打开安装程序以确认恢复状态。");
            else SetErrorState(exception.Message);
        }
    }

    private void SetBusyState(string recoveryAction = "none")
    {
        PageTitle.Text = recoveryAction switch { "restore-application" => "正在恢复旧应用", "recover-driver" => "正在恢复驱动", "cleanup-committed" => "正在完成更新清理", _ => _existingInstallation is null ? "正在安装 Auralis" : "正在更新 Auralis" };
        PageSubtitle.Text = "正在准备操作。Windows 将请求管理员权限。";
        OptionsPanel.IsEnabled = false;
        TestSigningPanel.IsEnabled = false;
        RecoveryPanel.IsEnabled = false;
        InstallButton.IsEnabled = false;
        InstallButton.Content = _existingInstallation is null ? "正在安装…" : "正在更新…";
        CloseButton.IsEnabled = false;
        CloseButton.Visibility = Visibility.Visible;
        MessagePanel.Visibility = Visibility.Collapsed;
        InstallProgress.Visibility = Visibility.Visible;
        InstallProgress.IsIndeterminate = true;
        StatusText.Foreground = (Brush)FindResource("Text");
        StatusText.Text = recoveryAction == "none" ? "准备安装" : "准备恢复操作";
        StatusDetail.Text = "请保持此窗口打开";
    }

    private void UpdateProgress(SetupProgress progress)
    {
        StatusText.Text = progress.Stage;
        StatusDetail.Text = progress.Detail;
        StatusDetail.ToolTip = progress.Detail;
        PageSubtitle.Text = "请保持此窗口打开。操作完成后会显示后续操作。";
        InstallProgress.IsIndeterminate = !progress.Fraction.HasValue;
        if (progress.Fraction.HasValue) InstallProgress.Value = Math.Clamp(progress.Fraction.Value, 0, 1);
    }

    private void SetCompleteState(string message, string? appPath, bool rebootRequired = false, string? completionTitle = null)
    {
        _completed = true;
        _rebootRequired = rebootRequired;
        _installedAppPath = rebootRequired ? null : appPath;
        ConfigureOptions(ReadOptions());
        ScopeDescription.Text = _standardScopeDescription;
        DriverSummaryDetail.Text = _standardDriverSummaryDetail;
        if (completionTitle is not null && IsTestSigningBuild) ScopeDescription.Text = "此包包含应用、音频引擎与测试自签名驱动。本次恢复未新增证书信任。";
        OptionsPanel.IsEnabled = false;
        TestSigningPanel.IsEnabled = false;
        RecoveryPanel.Visibility = Visibility.Collapsed;
        RecoveryTrustNote.Visibility = Visibility.Collapsed;
        InstallButton.Visibility = Visibility.Visible;
        var completedLabel = completionTitle ?? "安装完成";
        var canLaunch = _installedAppPath is not null;
        PageTitle.Text = rebootRequired ? $"{completedLabel}，需要重启 Windows" : completionTitle ?? (_existingInstallation is null ? "Auralis 已安装" : "Auralis 已更新");
        PageSubtitle.Text = rebootRequired
            ? "请保存其他工作并手动重启 Windows，再打开 Auralis 使用音频设备。"
            : !canLaunch ? $"{completedLabel}。可以关闭安装程序。"
            : completionTitle is null ? "安装完成。打开控制台后，选择音频设备并设置输入至输出总线的路由。" : $"{completionTitle}。可打开控制台查看音频设备与路由。";
        InstallProgress.Visibility = Visibility.Visible;
        InstallProgress.IsIndeterminate = false;
        InstallProgress.Value = 1;
        StatusText.Text = rebootRequired ? $"{completedLabel}，需要重启 Windows" : completedLabel;
        StatusText.Foreground = (Brush)FindResource("Accent");
        StatusDetail.Text = rebootRequired ? "请手动重启后再打开 Auralis" : "";
        StatusDetail.ToolTip = StatusDetail.Text;
        CloseButton.IsEnabled = true;
        CloseButton.Visibility = canLaunch ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = true;
        InstallButton.Content = canLaunch ? "打开 Auralis" : "完成";
        ShowMessage(rebootRequired ? $"{message}\n请手动重启 Windows，再使用 Auralis 音频设备。" : message, false);
    }

    private void SetErrorState(string message)
    {
        if (_pendingRecovery is not null) { SetRecoveryState(message, true); return; }
        _completed = false;
        _rebootRequired = false;
        OptionsPanel.IsEnabled = true;
        TestSigningPanel.IsEnabled = true;
        RecoveryPanel.Visibility = Visibility.Collapsed;
        RecoveryTrustNote.Visibility = Visibility.Collapsed;
        InstallButton.Visibility = Visibility.Visible;
        PageTitle.Text = "安装尚未完成";
        PageSubtitle.Text = "检查下面的原因后，可以调整设置并重新安装。";
        InstallProgress.Visibility = Visibility.Collapsed;
        InstallProgress.IsIndeterminate = false;
        StatusText.Text = "安装未完成";
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x76, 0x7A));
        StatusDetail.Text = "可修正设置后重试";
        CloseButton.IsEnabled = true;
        CloseButton.Visibility = Visibility.Visible;
        InstallButton.IsEnabled = true;
        InstallButton.Content = _existingInstallation is null ? "重新安装" : "重试更新";
        var detail = _logPath is null ? message : $"{message}\n日志：{_logPath}";
        ShowMessage(detail, true);
    }

    private void ShowMessage(string message, bool error)
    {
        MessagePanel.Visibility = Visibility.Visible;
        MessagePanel.Background = (Brush)new BrushConverter().ConvertFromString(error ? "#291D21" : "#172320")!;
        MessagePanel.BorderBrush = (Brush)new BrushConverter().ConvertFromString(error ? "#70414B" : "#31594E")!;
        MessageText.Text = message;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_installing) return;
        e.Cancel = true;
        StatusDetail.Text = "正在处理安装或恢复，请等待操作完成后再关闭窗口。";
    }

    /// <summary>Read-only visual test entry point; preview controls never install or launch files.</summary>
    public void SetPreviewState(string state)
    {
        _preview = true;
        _installing = false;
        _completed = false;
        _rebootRequired = false;
        _installedAppPath = null;
        _logPath = null;
        _pendingRecovery = null;
        _existingInstallation = null;
        _installationReadError = null;
        ConfigureOptions(_previewOptions);
        UpdateTopology();
        ScopeDescription.Text = _standardScopeDescription;
        DriverSummaryDetail.Text = _standardDriverSummaryDetail;
        RecoveryPanel.Visibility = Visibility.Collapsed;
        RecoveryTrustNote.Visibility = Visibility.Collapsed;
        InstallButton.Visibility = Visibility.Visible;
        switch (state.ToLowerInvariant())
        {
            case "options":
                OptionsPanel.IsEnabled = true;
                TestSigningPanel.IsEnabled = true;
                PageTitle.Text = _existingInstallation is null ? "安装 Auralis" : "更新 Auralis";
                PageSubtitle.Text = _existingInstallation is null ? "选择输入和输出数量。安装后，可在混音台分配设备和路由。" : "在原位置更新应用与驱动。用户场景、路由和设置将保留；更新前会正常退出正在运行的 Auralis。";
                InstallProgress.Visibility = Visibility.Collapsed;
                InstallButton.Content = _existingInstallation is null ? "安装" : "更新";
                InstallButton.IsEnabled = CloseButton.IsEnabled = true;
                CloseButton.Visibility = Visibility.Visible;
                MessagePanel.Visibility = Visibility.Collapsed;
                ClearValidation();
                break;
            case "progress":
                if (IsTestSigningBuild) TrustCertificateBox.IsChecked = true;
                SetBusyState();
                UpdateProgress(new SetupProgress("解压安装文件", "正在校验并解压应用与音频引擎…", 0.42));
                break;
            case "complete":
                if (IsTestSigningBuild) TrustCertificateBox.IsChecked = true;
                SetCompleteState(SetupEngine.PayloadInfo.AppOnly
                    ? "应用与音频引擎已安装。此开发预览未安装虚拟声卡驱动。"
                    : IsTestSigningBuild ? "应用、音频引擎和测试签名虚拟设备已安装。若 Windows 要求重启，请重启后使用音频设备。"
                    : "应用、音频引擎和虚拟设备已安装。", Path.Combine(_previewOptions.InstallPath, "app", "Auralis.exe"));
                break;
            case "error":
                SetErrorState("Windows 未能完成驱动更新。旧应用已恢复；请查看具体错误和安装日志后重试。");
                break;
            case "reboot":
                if (IsTestSigningBuild) TrustCertificateBox.IsChecked = true;
                SetCompleteState("应用与驱动文件已安装。Windows 需要重新启动以完成设备配置。", null, true);
                break;
            case "recovery":
            case "recovery-error":
            case "recovery-restored":
            case "recovery-cleanup":
            case "recovery-commit-ready":
                var previewState = state.ToLowerInvariant() switch { "recovery-restored" => "application-restored-driver-pending", "recovery-cleanup" => "committed", "recovery-commit-ready" => "commit-ready", _ => "files-replaced" };
                var parent = Path.GetDirectoryName(_previewOptions.InstallPath) ?? Path.GetPathRoot(SetupEngine.DefaultInstallPath)!;
                const string suffix = "0123456789abcdef0123456789abcdef";
                _pendingRecovery = new PendingUpdateRecovery(_previewOptions.InstallPath, _previewOptions.InputCount, _previewOptions.OutputCount, "01234567-89ab-cdef-0123-456789abcdef", previewState, Path.Combine(parent, "Auralis.UpdateBackup-" + suffix), Path.Combine(parent, "Auralis.UpdateRecovery-" + suffix));
                SetRecoveryState(state.Equals("recovery-error", StringComparison.OrdinalIgnoreCase) ? "Windows 无法验证驱动的数字签名（Code 52）。驱动恢复尚未完成，原有驱动包与恢复记录继续保留。" : previewState == "application-restored-driver-pending" ? "旧版控制台已恢复。驱动恢复尚未完成，原有驱动包与恢复记录继续保留。" : null, state.Equals("recovery-error", StringComparison.OrdinalIgnoreCase));
                break;
            case "recovery-complete":
                SetCompleteState("旧版应用与驱动已恢复，安装记录已核对完成。", Path.Combine(_previewOptions.InstallPath, "app", "Auralis.exe"), false, "恢复完成");
                break;
            case "recovery-cleanup-complete":
                SetCompleteState("上次更新留下的备份与恢复资料已清理。", null, false, "更新清理完成");
                break;
            case "recovery-reboot":
                SetCompleteState("旧版应用与驱动已恢复。Windows 需要重新启动以完成设备配置。", null, true, "恢复完成");
                break;
            default: throw new ArgumentException("Unknown preview state.", nameof(state));
        }
        UpdateLayout();
    }

    /// <summary>Structural assertions used by the snapshot runner; no installation side effects.</summary>
    public IReadOnlyList<string> ValidateUi()
    {
        var errors = new List<string>();
        var options = ReadOptions();
        if (_pendingRecovery is null)
        {
            if (InputCountBox.Items.Count != 11 - (_existingInstallation?.InputCount ?? 1) || OutputCountBox.Items.Count != 11 - (_existingInstallation?.OutputCount ?? 1)) errors.Add("通道数量应覆盖允许的现有上限至 10。");
        }
        else if (InputCountBox.Items.Count != 1 || OutputCountBox.Items.Count != 1) errors.Add("恢复期间不能更改通道上限。");
        if (options.InputCount is < 1 or > 10 || options.OutputCount is < 1 or > 10) errors.Add("通道选择超出范围。");
        if (_existingInstallation is { } existing && (options.InputCount < existing.InputCount || options.OutputCount < existing.OutputCount || !options.InstallPath.Equals(existing.InstallPath, StringComparison.OrdinalIgnoreCase) || !InstallPathBox.IsReadOnly)) errors.Add("更新必须保留原安装路径与现有通道上限。");
        if (InputPreview.Children.Count != options.InputCount || OutputPreview.Children.Count != options.OutputCount) errors.Add("预览地址数量与设置不一致。");
        if (InstallButton.Visibility == Visibility.Visible && (InstallButton.ActualWidth < 100 || InstallButton.ActualHeight < 35)) errors.Add("主操作按钮尺寸不足。");
        if (InputCountBox.ActualWidth < 90 || OutputCountBox.ActualWidth < 90) errors.Add("通道控件被挤压。");
        if (Width > SystemParameters.WorkArea.Width + 1 || Height > SystemParameters.WorkArea.Height + 1) errors.Add("窗口超出工作区。");
        if (SetupEngine.PayloadInfo.AppOnly && !ScopeDescription.Text.Contains("不会新增 Windows 音频设备", StringComparison.Ordinal)) errors.Add("开发预览范围说明缺失。");
        if (IsTestSigningBuild)
        {
            if (TestSigningPanel.Visibility != Visibility.Visible || DriverSummary.Visibility != Visibility.Visible || !ScopeTitle.Text.Contains("完整测试签名版", StringComparison.Ordinal)) errors.Add("测试签名版的范围或驱动说明缺失。");
            if (DriverCertificateTitle.Text != "驱动与证书") errors.Add("驱动与证书区域标题不明确。");
            foreach (var word in new[] { "测试自签名驱动", "由 Windows 安装驱动", "具体原因" })
                if (!TestSigningRequirements.Text.Contains(word, StringComparison.Ordinal)) errors.Add("驱动与证书说明缺失：" + word);
            foreach (var word in new[] { "我同意", "LocalMachine", "Root", "TrustedPublisher" })
                if (!TrustCertificateDescription.Text.Contains(word, StringComparison.Ordinal)) errors.Add("证书信任同意说明缺失：" + word);
            if (options.TrustTestCertificate != (_pendingRecovery is null && TrustCertificateBox.IsChecked == true)) errors.Add("证书信任选项未匹配用户勾选状态。");
            if (CertificateHashText.Text != SetupEngine.PayloadInfo.DriverCertificateSha256) errors.Add("测试证书指纹未与安装包匹配。");
            if (TrustCertificateBox.ActualWidth < 300 || TrustCertificateBox.ActualHeight < 21) errors.Add("证书信任确认控件尺寸不足。");
        }
        else if (TestSigningPanel.Visibility != Visibility.Collapsed || options.TrustTestCertificate) errors.Add("非测试签名包不应显示或传递测试证书授权。");
        if (_pendingRecovery is { } recovery)
        {
            if (_completed || _installedAppPath is not null || InstallButton.IsEnabled || InstallButton.Visibility != Visibility.Collapsed) errors.Add("待恢复状态不能完成安装或打开控制台。");
            if (OptionsPanel.IsEnabled || !InstallPathBox.IsReadOnly || TestSigningPanel.IsEnabled || options.TrustTestCertificate || TrustCertificateBox.IsChecked == true) errors.Add("恢复期间必须锁定普通设置，且不能新增证书授权。");
            if (options.InstallPath != recovery.InstallPath || options.InputCount != recovery.InputCount || options.OutputCount != recovery.OutputCount) errors.Add("恢复选项必须匹配原安装记录。");
            if (RecoveryPanel.Visibility != Visibility.Visible || RecoveryBackupPath.Text != recovery.BackupPath || RecoveryRecordsPath.Text != recovery.RecoveryPath) errors.Add("恢复资料位置未清晰保留。");
            if (IsTestSigningBuild && RecoveryTrustNote.Visibility != Visibility.Visible) errors.Add("恢复操作的证书说明缺失。");
            if (recovery.State is "commit-ready" or "committed")
            {
                if (CleanupCommittedButton.Visibility != Visibility.Visible || RestoreApplicationButton.Visibility != Visibility.Collapsed || RecoverDriverButton.Visibility != Visibility.Collapsed || RestoreApplicationButton.IsEnabled || RecoverDriverButton.IsEnabled) errors.Add("更新提交与收尾阶段只能提供更新收尾或遗留资料清理。");
                if (recovery.State == "commit-ready" && (CleanupCommittedButton.Content is not "完成更新收尾" || !RecoveryHeading.Text.Contains("等待收尾", StringComparison.Ordinal))) errors.Add("准备提交的更新必须提供明确的收尾操作。");
                if (recovery.State == "committed" && (CleanupCommittedButton.Content is not "完成更新清理" || !RecoveryHeading.Text.Contains("已提交", StringComparison.Ordinal))) errors.Add("已提交更新只能提供遗留资料清理。");
            }
            else
            {
                if (RestoreApplicationButton.Visibility != Visibility.Visible || RecoverDriverButton.Visibility != Visibility.Visible || CleanupCommittedButton.Visibility != Visibility.Collapsed) errors.Add("恢复操作入口缺失。");
                if (RestoreApplicationButton.Content is not "恢复旧应用" || RecoverDriverButton.Content is not "重试驱动恢复") errors.Add("应用和驱动恢复操作必须明确区分。");
                if (RestoreApplicationButton.ActualWidth < 120 || RecoverDriverButton.ActualWidth < 135 || RestoreApplicationButton.ActualHeight < 35 || RecoverDriverButton.ActualHeight < 35) errors.Add("恢复操作按钮尺寸不足。");
                if (recovery.State == "application-restored-driver-pending" && (RestoreApplicationButton.IsEnabled || !RecoveryHeading.Text.Contains("驱动仍待恢复", StringComparison.Ordinal))) errors.Add("旧应用恢复后必须保留驱动未恢复提示。");
            }
        }
        if (_installationReadError is not null && (InstallButton.IsEnabled || OptionsPanel.IsEnabled || RecoveryPanel.IsEnabled)) errors.Add("安装记录读取失败时不能继续更改系统。");
        if (_completed && _rebootRequired)
        {
            if (!PageTitle.Text.Contains("需要重启 Windows", StringComparison.Ordinal) || !StatusText.Text.Contains("需要重启 Windows", StringComparison.Ordinal)) errors.Add("安装完成后的重启要求不明确。");
            if (InstallButton.Content is not "完成" || _installedAppPath is not null) errors.Add("需要重启时不应允许直接打开控制台。");
        }
        else if (_completed && _installedAppPath is null)
        {
            if (InstallButton.Content is not "完成") errors.Add("未返回应用路径时应提供完成操作。");
            if (PageSubtitle.Text.Contains("打开控制台", StringComparison.Ordinal) || PageSubtitle.Text.Contains("打开 Auralis", StringComparison.Ordinal)) errors.Add("未返回应用路径时不能提示打开控制台。");
        }
        else if (_completed && InstallButton.Content is not "打开 Auralis") errors.Add("已返回应用路径时缺少打开控制台操作。");
        return errors;
    }

    private void SetDarkTitleBar()
    {
        try
        {
            var enabled = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref enabled, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
