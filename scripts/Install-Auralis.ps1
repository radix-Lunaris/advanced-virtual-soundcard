[CmdletBinding()]
param(
    [ValidateRange(1, 10)][int]$InputCount = 3,
    [ValidateRange(1, 10)][int]$OutputCount = 3,
    [string]$InstallPath = (Join-Path $env:ProgramFiles 'Auralis'),
    [string]$PayloadRoot = (Split-Path $PSScriptRoot -Parent),
    [switch]$AppOnly,
    [switch]$TestSigned,
    [switch]$TrustTestCertificate,
    [switch]$Wizard,
    [switch]$Plan,
    [switch]$NoShortcut,
    [switch]$RegisterElevatedStartup,
    [switch]$ConfirmChannelChange,
    [ValidateRange(0, 10)][int]$ExpectedInputCount,
    [ValidateRange(0, 10)][int]$ExpectedOutputCount,
    [string]$StartupUserSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value,
    [ValidateSet('none', 'restore-application', 'recover-driver', 'cleanup-committed')][string]$RecoveryAction = 'none'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($AppOnly -and ($TestSigned -or $TrustTestCertificate)) { throw 'AppOnly cannot request test-driver trust.' }
if ($TrustTestCertificate -and !$TestSigned) { throw 'TrustTestCertificate requires TestSigned.' }
if ($RegisterElevatedStartup -and $RecoveryAction -cne 'none') { throw 'Recovery cannot request a new startup registration.' }
if ($RegisterElevatedStartup -and $StartupUserSid -notmatch '^S-1-5-21-[0-9-]+$') { throw 'Invalid requesting user SID for startup registration.' }
if ($RegisterElevatedStartup -and $RecoveryAction -cne 'none') { throw 'Recovery cannot request a new startup registration.' }
if ($RegisterElevatedStartup -and $StartupUserSid -notmatch '^S-1-(?:5-21|12-1)-[0-9-]+$') { throw 'Invalid requesting user SID for startup registration.' }

function Assert-NoReparsePath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            if (((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing a reparse point in installation path: $current"
            }
        }
        $parent = [IO.Directory]::GetParent($current)
        if ($null -eq $parent) { break }
        $current = $parent.FullName
    }
}
function Resolve-InstallPath([string]$Path) {
    if (![IO.Path]::IsPathRooted($Path)) { throw 'Installation path must be absolute.' }
    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ([IO.Path]::GetFileName($resolved) -ine 'Auralis') { throw 'Choose a dedicated folder named Auralis, such as C:\Program Files\Auralis.' }
    Assert-NoReparsePath $resolved
    return $resolved
}
function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}
function Set-InstallationDirectorySecurity([string]$Path) {
    Assert-NoReparsePath $Path
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $administrators = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object Security.Principal.SecurityIdentifier('S-1-5-18')
    $users = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
    $inheritance = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($identity in @($administrators, $system)) {
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($identity, [Security.AccessControl.FileSystemRights]::FullControl, $inheritance, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
        [void]$acl.AddAccessRule($rule)
    }
    $readRule = New-Object Security.AccessControl.FileSystemAccessRule($users, [Security.AccessControl.FileSystemRights]::ReadAndExecute, $inheritance, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
    [void]$acl.AddAccessRule($readRule)
    $acl.SetOwner($administrators)
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Quote-Argument([string]$Value) {
    if ($Value.Contains('"')) { throw 'A process argument contains an invalid quotation mark.' }
    return '"' + $Value.TrimEnd('\') + '"'
}
function Invoke-AuralisDeviceInstall([string]$FilePath, [string[]]$Arguments) {
    # Read both streams without PowerShell 5.1 converting native stderr into
    # terminating ErrorRecords before the helper can return its actual result.
    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $FilePath
    $startInfo.Arguments = (@($Arguments | ForEach-Object { Quote-Argument $_ }) -join ' ')
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
    $startInfo.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
    $nativeProcess = New-Object Diagnostics.Process
    $nativeProcess.StartInfo = $startInfo
    try {
        if (!$nativeProcess.Start()) { throw 'Unable to start Windows driver installation.' }
        $outputTask = $nativeProcess.StandardOutput.ReadToEndAsync()
        $errorTask = $nativeProcess.StandardError.ReadToEndAsync()
        $nativeProcess.WaitForExit()
        $nativeOutput = $outputTask.GetAwaiter().GetResult()
        $nativeError = $errorTask.GetAwaiter().GetResult()
        if ($nativeProcess.ExitCode -ne 0) {
            $reason = if (![string]::IsNullOrWhiteSpace($nativeError)) { $nativeError.Trim() } elseif (![string]::IsNullOrWhiteSpace($nativeOutput)) { $nativeOutput.Trim() } else { 'The device helper returned no additional details.' }
            throw ("Windows driver installation failed (helper exit {0}).`n{1}" -f $nativeProcess.ExitCode, $reason)
        }
        return [pscustomobject]@{ Output = $nativeOutput; Diagnostics = $nativeError; ExitCode = $nativeProcess.ExitCode }
    } finally { $nativeProcess.Dispose() }
}
function Get-AuralisCustomRunner([string]$Root) {
    $hooks = Join-Path $Root 'app/custom-hooks'
    if (!(Test-Path -LiteralPath $hooks)) { return }
    $runner = Join-Path $hooks 'Custom-Hooks.ps1'
    if (!(Test-Path -LiteralPath $runner -PathType Leaf) -or
        !(Test-Path -LiteralPath (Join-Path $hooks 'config.json') -PathType Leaf)) {
        throw 'Custom installation files are incomplete.'
    }
    return $runner
}

# The read-only helper reports unhealthy devices in JSON even on exit code 0.
# Return true only when Windows requires a reboot. Never run the second
# command against the old driver during an update awaiting a reboot.
function Complete-AuralisCustomInstall([string]$Root, [string]$Runner, [string]$ReceiptPath, $Receipt) {
    if ($Receipt.rebootRequired -isnot [bool]) { throw 'Invalid driver receipt.' }
    if ($Receipt.rebootRequired) { return $true }
    $helper = Join-Path $Root 'helper/Auralis.DeviceSetup.exe'
    $expected = @($Receipt.devices).Count
    if (!$expected) { throw 'No registered devices in the driver receipt.' }
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if ($attempt) { Start-Sleep -Milliseconds 500 }
        $result = Invoke-AuralisDeviceInstall $helper @('driver-status', '--receipt', $ReceiptPath)
        $status = $result.Output | ConvertFrom-Json
        if ($status.rebootRequired -isnot [bool] -or $status.allStarted -isnot [bool]) { throw 'Invalid driver status.' }
        if ($status.rebootRequired) { return $true }
        $devices = @($status.devices)
        $failed = @($devices | Where-Object {
            $_.present -ne $true -or $_.started -ne $true -or $_.problemCode -ne 0 -or $_.error
        })
        if ($status.allStarted -and $devices.Count -eq $expected -and !$failed.Count) {
            & $Runner -InstallPath $Root -Phase after-install | Out-Host
            return $false
        }
    }
    $details = @($failed | ForEach-Object { "$($_.instanceId) Code $($_.problemCode) $($_.error)" }) -join ', '
    throw "Auralis devices did not start. Post-install command was not run. $details"
}

function Assert-UninstallRegistrationOwnership([string]$RegisteredId, [string]$RegisteredPath, [string]$InstallationId, [string]$Path) {
    if ($RegisteredId -cne $InstallationId -or !$RegisteredPath -or ![IO.Path]::GetFullPath($RegisteredPath).TrimEnd('\').Equals([IO.Path]::GetFullPath($Path).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The Windows uninstall entry belongs to another installation. It was preserved.'
    }
}
function Get-UninstallRegistrationValues([string]$InstallationId, [string]$Path, [string]$Version, [int]$SizeKiB) {
    $uninstallHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $command = (Quote-Argument $uninstallHost) + ' -NoProfile -ExecutionPolicy Bypass -File ' + (Quote-Argument (Join-Path $Path 'scripts\Uninstall-Auralis.ps1'))
    return [ordered]@{ AuralisInstallationId = $InstallationId; InstallLocation = $Path; DisplayName = 'Auralis'; DisplayVersion = $Version; Publisher = 'Auralis Project'; DisplayIcon = (Quote-Argument (Join-Path $Path 'app\Auralis.exe')) + ',0'; UninstallString = $command; EstimatedSize = $SizeKiB; NoModify = 1; NoRepair = 1 }
}
function Remove-OwnedUninstallRegistration([string]$InstallationId, [string]$Path) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($script:uninstallRegistryKey)
        if ($null -eq $key) { return }
        try { Assert-UninstallRegistrationOwnership ([string]$key.GetValue('AuralisInstallationId')) ([string]$key.GetValue('InstallLocation')) $InstallationId $Path } finally { $key.Dispose() }
        $root.DeleteSubKeyTree($script:uninstallRegistryKey, $false)
    } finally { $root.Dispose() }
}
function Assert-UninstallRegistrationAvailable {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $existing = $root.OpenSubKey($script:uninstallRegistryKey)
        if ($null -ne $existing) { $existing.Dispose(); throw 'An Auralis Windows uninstall entry already exists. Uninstall or recover that installation first.' }
    } finally { $root.Dispose() }
}
function New-UninstallRegistration([string]$InstallationId, [string]$Path, [string]$Version) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $existing = $root.OpenSubKey($script:uninstallRegistryKey)
        if ($null -ne $existing) { $existing.Dispose(); throw 'An Auralis Windows uninstall entry already exists. Uninstall or recover that installation first.' }
        $sizeBytes = (Get-ChildItem -LiteralPath $Path -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $values = Get-UninstallRegistrationValues $InstallationId $Path $Version ([int][Math]::Min([int]::MaxValue, [Math]::Ceiling($sizeBytes / 1024.0)))
        $key = $root.CreateSubKey($script:uninstallRegistryKey)
        try {
            # Record ownership before the display fields so rollback can identify this entry.
            $key.SetValue('AuralisInstallationId', $InstallationId, [Microsoft.Win32.RegistryValueKind]::String)
            $key.SetValue('InstallLocation', $Path, [Microsoft.Win32.RegistryValueKind]::String)
            $script:uninstallRegistrationCreated = $true
            foreach ($name in $values.Keys) {
                $kind = [Microsoft.Win32.RegistryValueKind]::String
                if ($name -in @('EstimatedSize', 'NoModify', 'NoRepair')) { $kind = [Microsoft.Win32.RegistryValueKind]::DWord }
                $key.SetValue($name, $values[$name], $kind)
            }
        } finally { $key.Dispose() }
    } finally { $root.Dispose() }
}
function Assert-DesktopRuntime {
    $runtimeCommand = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (!(Test-Path -LiteralPath $runtimeCommand)) { throw '.NET 10 Desktop Runtime (x64) is required for a framework-dependent package. Use a self-contained package or install the runtime from Microsoft.' }
    $installedRuntimes = & $runtimeCommand --list-runtimes
    if ($LASTEXITCODE -ne 0 -or !($installedRuntimes -match '^Microsoft.WindowsDesktop.App 10\.')) {
        throw '.NET 10 Desktop Runtime (x64) is required for a framework-dependent package. Use a self-contained package or install the runtime from Microsoft.'
    }
}
function Show-SetupWizard {
    Add-Type -AssemblyName PresentationFramework
    Add-Type -AssemblyName System.Windows.Forms
    [xml]$markup = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Title="Auralis Setup" Width="590" Height="600" ResizeMode="NoResize" WindowStartupLocation="CenterScreen" Background="#11181D" Foreground="#EDF5F6" FontFamily="Segoe UI">
  <Grid Margin="30"><Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="*"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
    <StackPanel Grid.Row="0"><TextBlock Text="AURALIS" FontSize="28" FontWeight="SemiBold" Foreground="#68E0C2"/><TextBlock Margin="0,8,0,24" Text="Virtual audio routing and mixing" Foreground="#A0B2BC"/></StackPanel>
    <TextBlock Grid.Row="1" Text="Select installed channel limits (1-10 each)" Margin="0,0,0,12"/>
    <Grid Grid.Row="2" Margin="0,0,0,22"><Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition/></Grid.ColumnDefinitions><StackPanel><TextBlock Text="Virtual inputs"/><ComboBox x:Name="Inputs" Margin="0,8,18,0" Height="32"/></StackPanel><StackPanel Grid.Column="1"><TextBlock Text="Output buses"/><ComboBox x:Name="Outputs" Margin="0,8,0,0" Height="32"/></StackPanel></Grid>
    <StackPanel Grid.Row="3"><TextBlock Text="Installation folder (must be named Auralis)"/><DockPanel Margin="0,8,0,18"><Button x:Name="Browse" DockPanel.Dock="Right" Width="80" Content="Browse"/><TextBox x:Name="Destination" Padding="7" Margin="0,0,8,0"/></DockPanel></StackPanel>
    <StackPanel Grid.Row="4"><CheckBox x:Name="AppOnly" Content="Install control app and engine only (no virtual devices)" Foreground="#EDF5F6" Margin="0,0,0,14"/><CheckBox x:Name="ElevatedStartup" Content="Register administrator login startup (keep existing preferences on update)" Foreground="#EDF5F6" Margin="0,0,0,14"/></StackPanel>
    <TextBlock Grid.Row="5" TextWrapping="Wrap" Foreground="#A0B2BC" Text="Full installation requires a trusted signed driver package and administrator approval. No audio defaults or Windows security settings are changed."/>
    <TextBlock Grid.Row="6" x:Name="Status" Margin="0,16,0,8" TextWrapping="Wrap" Foreground="#68E0C2"/>
    <Button Grid.Row="7" x:Name="Install" Content="Install Auralis" Height="42" Background="#68E0C2" Foreground="#0B1717" FontWeight="SemiBold"/>
  </Grid>
</Window>
'@
    $reader = New-Object Xml.XmlNodeReader $markup
    $window = [Windows.Markup.XamlReader]::Load($reader)
    $inputs = $window.FindName('Inputs'); $outputs = $window.FindName('Outputs')
    foreach ($number in 1..10) { [void]$inputs.Items.Add($number); [void]$outputs.Items.Add($number) }
    $inputs.SelectedItem = $InputCount; $outputs.SelectedItem = $OutputCount
    $destination = $window.FindName('Destination'); $destination.Text = $InstallPath
    $appOnlyCheck = $window.FindName('AppOnly'); $appOnlyCheck.IsChecked = [bool]$AppOnly
    $status = $window.FindName('Status'); $installButton = $window.FindName('Install')
    $window.FindName('Browse').Add_Click({
        $dialog = New-Object Windows.Forms.FolderBrowserDialog
        $dialog.Description = 'Choose the parent folder for Auralis'
        if ($dialog.ShowDialog() -eq [Windows.Forms.DialogResult]::OK) { $destination.Text = Join-Path $dialog.SelectedPath 'Auralis' }
        $dialog.Dispose()
    })
    $setupScript = $PSCommandPath
    $wizardPayload = $PayloadRoot
    $wizardTestSigned = [bool]$TestSigned
    $wizardStartupUserSid = $StartupUserSid
    $startupCheck = $window.FindName('ElevatedStartup')
    $startupCheck.IsChecked = [bool]$RegisterElevatedStartup
    $installButton.Add_Click({
        try {
            $installButton.IsEnabled = $false
            $status.Text = 'Validating package and preparing installation...'
            $window.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::Render)
            $parameters = @{ InputCount = [int]$inputs.SelectedItem; OutputCount = [int]$outputs.SelectedItem; InstallPath = $destination.Text; PayloadRoot = $wizardPayload; AppOnly = [bool]$appOnlyCheck.IsChecked; RegisterElevatedStartup = [bool]$startupCheck.IsChecked; StartupUserSid = $wizardStartupUserSid }
            if ($wizardTestSigned -and !$appOnlyCheck.IsChecked) {
                $answer = [Windows.MessageBox]::Show('This package includes a self-signed driver. Windows will install the driver and report the result. Do you explicitly consent to add the bundled Auralis public certificate to LocalMachine Root and TrustedPublisher? Certificate trust does not change driver-loading policy.', 'Auralis driver certificate', [Windows.MessageBoxButton]::YesNo, [Windows.MessageBoxImage]::Warning, [Windows.MessageBoxResult]::No)
                if ($answer -ne [Windows.MessageBoxResult]::Yes) { throw 'Test-certificate trust was not accepted. No installation was started.' }
                $parameters.TestSigned = $true; $parameters.TrustTestCertificate = $true
            }
            & $setupScript @parameters
            $status.Text = 'Installation complete. Launch Auralis from the Start menu.'
            $installButton.Content = 'Installed'
        } catch {
            $status.Text = $_.Exception.Message
            $installButton.IsEnabled = $true
        }
    })
    [void]$window.ShowDialog()
}

if ($Wizard) { Show-SetupWizard; return }
$resolvedInstallPath = Resolve-InstallPath $InstallPath
$resolvedPayload = [IO.Path]::GetFullPath($PayloadRoot)
$dataPath = Join-Path $env:ProgramData 'Auralis'
$manifestPath = Join-Path $dataPath 'installation.json'
$helperPath = Join-Path $resolvedPayload 'helper\Auralis.DeviceSetup.exe'
$appPath = Join-Path $resolvedPayload 'app\Auralis.exe'
$infPath = Join-Path $resolvedPayload 'driver\AuralisCable.inf'
$testManifestPath = Join-Path $resolvedPayload 'driver/test-signing.json'
$testTrustScript = Join-Path $resolvedPayload 'scripts/TestCertificate.ps1'
$includesAsio = Test-Path -LiteralPath (Join-Path $resolvedPayload 'asio') -PathType Container
$uninstallRegistryKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Auralis'
$plannedHardwareIds = @()
if (!$AppOnly) {
    foreach ($index in 1..$InputCount) { $plannedHardwareIds += ('ROOT\AuralisCable_Input{0:00}' -f $index) }
    foreach ($index in 1..$OutputCount) { $plannedHardwareIds += ('ROOT\AuralisCable_Bus{0:00}' -f $index) }
}
$installPlan = [ordered]@{ action = 'install'; inputCount = $InputCount; outputCount = $OutputCount; installPath = $resolvedInstallPath; payloadRoot = $resolvedPayload; appOnly = [bool]$AppOnly; includesAsio = $includesAsio; registersAsioAutomatically = $false; requiresAdministrator = $true; hardwareIds = $plannedHardwareIds; virtualDeviceCount = $(if ($AppOnly) { 0 } else { $InputCount + $OutputCount }); uninstallRegistryKey = ('HKLM64\' + $uninstallRegistryKey); changesDefaultAudioDevice = $false; changesWindowsSecurity = $false }
$installPlan.driverSigningMode = $(if ($AppOnly) { 'none' } elseif ($TestSigned) { 'test-self-signed' } else { 'trusted' })
$installPlan.performsEnvironmentPreflight = $false
$installPlan.driverPolicyEnforcedBy = 'Windows'
$installPlan.supportsInPlaceUpdate = $true
$installPlan.registerElevatedStartup = [bool]$RegisterElevatedStartup
$installPlan.startupUserSid = $(if ($RegisterElevatedStartup) { $StartupUserSid } else { $null })
$installPlan.preservesExistingStartup = $true
$installPlan.preservesUserProfiles = $true
$installPlan.updateAllowsQuotaReduction = $true
$installPlan.channelChangeRequiresConfirmation = $true
$installPlan.recoveryAction = $RecoveryAction
$installPlan.recoveryChangesDriverBindings = ($RecoveryAction -ceq 'recover-driver')
$installPlan.importsTestCertificate = [bool]($TestSigned -and $TrustTestCertificate)
$installPlan.changesBootConfiguration = $false
$installPlan.changesSecureBoot = $false
$installPlan.changesWindowsSecurity = [bool]($TestSigned -and $TrustTestCertificate)
if ($Plan) { $installPlan | ConvertTo-Json -Depth 4; return }
if ($RecoveryAction -ceq 'none' -and $TestSigned -and !$TrustTestCertificate) { throw 'Explicit consent is required: use the EXE checkbox or -TestSigned -TrustTestCertificate to trust this package certificate in LocalMachine Root and TrustedPublisher.' }
$payloadMetadata = Get-Content -LiteralPath (Join-Path $resolvedPayload 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($RecoveryAction -ceq 'none' -and $payloadMetadata.appOnly -and !$AppOnly) { throw 'An app-only package cannot install virtual drivers.' }
$payloadTestSigned = !$AppOnly -and $payloadMetadata.PSObject.Properties.Name -contains 'driverSigningMode' -and $payloadMetadata.driverSigningMode -ceq 'test-self-signed'
if ($RecoveryAction -ceq 'none' -and [bool]$payloadTestSigned -ne [bool]$TestSigned) { throw 'The requested driver signing mode does not match package.json.' }
Write-Output 'AURALIS_PROGRESS|validate|Checking package and installation requirements.'
if ([Environment]::Is64BitOperatingSystem -eq $false -or [Environment]::Is64BitProcess -eq $false) { throw 'Run the x64 installer on 64-bit Windows.' }
if (!(Test-Path -LiteralPath (Join-Path $resolvedPayload 'app\coreclr.dll') -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $resolvedPayload 'helper\coreclr.dll') -PathType Leaf)) { Assert-DesktopRuntime }
foreach ($requiredFile in @($helperPath, $appPath, (Join-Path $resolvedPayload 'app\Auralis.runtimeconfig.json'), $testTrustScript, (Join-Path $resolvedPayload 'scripts\Uninstall-Auralis.ps1'), (Join-Path $resolvedPayload 'scripts\Auralis.Upgrade.ps1'), (Join-Path $resolvedPayload 'scripts\Auralis.Update.ps1'), (Join-Path $resolvedPayload 'scripts\Auralis.Startup.ps1'))) {
    if (!(Test-Path -LiteralPath $requiredFile -PathType Leaf)) { throw "Incomplete package. Missing: $requiredFile. Run scripts\Package-Auralis.ps1 first." }
}
if ($includesAsio) {
    foreach ($relative in @('asio/Auralis.AsioHost.exe', 'asio/Auralis.VirtualAsio.dll', 'asio/payload.json', 'scripts/Register-Asio.ps1', 'licenses/asio/GPL-3.0.txt', 'licenses/asio/Steinberg-ASIO-SDK-LICENSE.txt', 'source/Auralis.Asio-Corresponding-Source.zip')) {
        if (!(Test-Path -LiteralPath (Join-Path $resolvedPayload $relative) -PathType Leaf)) { throw "Incomplete optional ASIO payload: $relative" }
    }
    $asioMetadata = Get-Content -LiteralPath (Join-Path $resolvedPayload 'asio/payload.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($asioMetadata.license -cne 'GPL-3.0-only' -or $asioMetadata.registeredAutomatically -or $asioMetadata.sourceArchive -cne 'source/Auralis.Asio-Corresponding-Source.zip' -or $asioMetadata.sdkSha256 -cne 'EF5C3D2D6CE0EE83ADFD90DAD9FC1C77A7E0E82E46218312FF610919503D8DA6') { throw 'Optional ASIO payload metadata is invalid.' }
    foreach ($name in @('Auralis.AsioHost.exe', 'Auralis.VirtualAsio.dll')) {
        if ((Get-FileHash -LiteralPath (Join-Path $resolvedPayload ('asio/' + $name)) -Algorithm SHA256).Hash -cne $asioMetadata.binaries.$name) { throw "Optional ASIO binary does not match its package manifest: $name" }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $resolvedPayload $asioMetadata.sourceArchive) -Algorithm SHA256).Hash -cne $asioMetadata.sourceSha256) { throw 'Optional ASIO corresponding source archive does not match its package manifest.' }
}
if ($RecoveryAction -ceq 'none' -and !$AppOnly) {
    $validationArguments = @('validate-package', '--inf', $infPath)
    if ($TestSigned) { $validationArguments += @('--test-signed', '--test-manifest', $testManifestPath) }
    & $helperPath @validationArguments
    if ($LASTEXITCODE -ne 0) { throw 'Driver package validation failed. A signed, trusted INF/SYS/CAT package is required.' }
    if ($TestSigned) {
        if (!(Test-Path -LiteralPath $testTrustScript -PathType Leaf)) { throw 'The test certificate management script is missing.' }
        . $testTrustScript
        $testCertificate = Read-AuralisTestCertificate (Join-Path $resolvedPayload 'driver') -ExpectedPin $payloadMetadata.driverCertificateSha256
    }
}
if (!(Test-Administrator)) {
    if ($RegisterElevatedStartup) {
        . (Join-Path $PSScriptRoot 'Auralis.Startup.ps1')
        if ($StartupUserSid -eq [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -and !(Test-AuralisStartupAccount)) { throw 'Administrator startup requires the signed-in user to belong to local Administrators.' }
    }
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Quote-Argument $PSCommandPath), '-InputCount', $InputCount, '-OutputCount', $OutputCount, '-InstallPath', (Quote-Argument $resolvedInstallPath), '-PayloadRoot', (Quote-Argument $resolvedPayload))
    if ($AppOnly) { $arguments += '-AppOnly' }; if ($NoShortcut) { $arguments += '-NoShortcut' }
    if ($TestSigned) { $arguments += @('-TestSigned', '-TrustTestCertificate') }
    if ($RecoveryAction -cne 'none') { $arguments += @('-RecoveryAction', $RecoveryAction) }
    if ($RegisterElevatedStartup) { $arguments += @('-RegisterElevatedStartup', '-StartupUserSid', $StartupUserSid) }
    if ($ConfirmChannelChange) { $arguments += @('-ConfirmChannelChange', '-ExpectedInputCount', $ExpectedInputCount, '-ExpectedOutputCount', $ExpectedOutputCount) }
    $elevationHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $process = Start-Process -FilePath $elevationHost -Verb RunAs -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Elevated setup failed (exit $($process.ExitCode)). Run setup from an elevated PowerShell window to view the detailed error." }
    return
}
$installationMutex = New-Object Threading.Mutex($false, 'Global\Auralis.Installation')
$installationLockHeld = $false
try {
    try { $installationLockHeld = $installationMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $installationLockHeld = $true }
    if (!$installationLockHeld) { throw 'Another Auralis installation or uninstallation is running.' }
Assert-NoReparsePath $dataPath
if ($resolvedInstallPath -ieq $dataPath -or $resolvedInstallPath.StartsWith($dataPath + '\', [StringComparison]::OrdinalIgnoreCase) -or $dataPath.StartsWith($resolvedInstallPath + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'The installation folder must not overlap the Auralis ProgramData folder.' }
. (Join-Path $PSScriptRoot 'Auralis.Upgrade.ps1')
. (Join-Path $PSScriptRoot 'Auralis.Update.ps1')
. (Join-Path $PSScriptRoot 'Auralis.Startup.ps1')
. $testTrustScript
if ($RecoveryAction -cne 'none') {
    Invoke-AuralisPendingUpdateRecovery -InstallPath $resolvedInstallPath -DataPath $dataPath -Action $RecoveryAction -HelperPath $helperPath
    return
}
if ((Test-Path -LiteralPath $manifestPath -PathType Leaf) -or (Test-Path -LiteralPath (Join-Path $dataPath 'update-transaction.json'))) {
    Invoke-AuralisInPlaceUpdate -InstallPath $resolvedInstallPath -PayloadRoot $resolvedPayload -DataPath $dataPath -PayloadMetadata $payloadMetadata -InputCount $InputCount -OutputCount $OutputCount -AppOnly:$AppOnly -TestSigned:$TestSigned -TrustTestCertificate:$TrustTestCertificate -NoShortcut:$NoShortcut -ConfirmChannelChange:$ConfirmChannelChange -ExpectedInputCount $ExpectedInputCount -ExpectedOutputCount $ExpectedOutputCount
    if ($RegisterElevatedStartup) { Complete-AuralisStartupRegistration $resolvedInstallPath $StartupUserSid }
    return
}
if ((Test-Path -LiteralPath $manifestPath) -or (Test-Path -LiteralPath $resolvedInstallPath)) { throw 'An installation or target folder already exists. Uninstall Auralis first, or choose another empty dedicated folder named Auralis.' }
if ((Test-Path -LiteralPath $dataPath) -and @(Get-ChildItem -LiteralPath $dataPath -Force).Count -gt 0) { throw 'The Auralis ProgramData folder contains files from an existing or incomplete installation. Preserve its receipt and resolve that installation before continuing.' }
$installationId = [Guid]::NewGuid().ToString('D')
$receiptPath = Join-Path $dataPath 'driver-receipt.json'
if (Test-Path -LiteralPath $receiptPath) { throw 'An earlier driver receipt exists. Resolve that installation before continuing.' }
Assert-UninstallRegistrationAvailable
$createdTarget = $false; $createdData = $false; $driverInstalled = $false; $driverAttempted = $false; $rebootRequired = $false
$testTrustReceipt = $null
$testTrustReceiptPath = Join-Path $dataPath 'test-certificate-trust.json'
$uninstallRegistrationCreated = $false
$temporaryManifest = $null
$manifestCreated = $false
$packageVersion = '0.0.0'
if (Test-Path -LiteralPath (Join-Path $resolvedPayload 'package.json') -PathType Leaf) {
    $packageMetadata = Get-Content -LiteralPath (Join-Path $resolvedPayload 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($packageMetadata.version -notmatch '^[0-9]+[.][0-9]+[.][0-9]+(?:-[0-9A-Za-z.-]+)?(?:[+][0-9A-Za-z.-]+)?$') { throw 'Invalid package display version.' }
    $packageVersion = [string]$packageMetadata.version
}
$shortcutPaths = New-Object 'System.Collections.Generic.List[string]'
try {
    Write-Output 'AURALIS_PROGRESS|copy|Copying the application, audio engine and bundled components.'
    [void](New-Item -ItemType Directory -Path $resolvedInstallPath)
    $createdTarget = $true
    Set-InstallationDirectorySecurity $resolvedInstallPath
    Copy-Item -LiteralPath (Join-Path $resolvedPayload 'app') -Destination (Join-Path $resolvedInstallPath 'app') -Recurse
    Copy-Item -LiteralPath (Join-Path $resolvedPayload 'helper') -Destination (Join-Path $resolvedInstallPath 'helper') -Recurse
    $customFiles = Join-Path $resolvedPayload 'custom-files'
    if (Test-Path -LiteralPath $customFiles -PathType Container) {
        foreach ($file in @(Get-ChildItem -LiteralPath $customFiles -File -Force)) {
            $target = Join-Path $resolvedInstallPath $file.Name
            if (Test-Path -LiteralPath $target) { throw "Custom file conflicts with installation path: $($file.Name)" }
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
    }
    [void](New-Item -ItemType Directory -Path (Join-Path $resolvedInstallPath 'scripts'))
    Copy-Item -LiteralPath (Join-Path $resolvedPayload 'scripts\Uninstall-Auralis.ps1') -Destination (Join-Path $resolvedInstallPath 'scripts\Uninstall-Auralis.ps1')
    Copy-Item -LiteralPath $testTrustScript -Destination (Join-Path $resolvedInstallPath 'scripts/TestCertificate.ps1')
    foreach ($name in @('Auralis.Upgrade.ps1', 'Auralis.Update.ps1', 'Auralis.Startup.ps1')) { Copy-Item -LiteralPath (Join-Path $resolvedPayload ('scripts/' + $name)) -Destination (Join-Path $resolvedInstallPath ('scripts/' + $name)) }
    if ($includesAsio) {
        foreach ($relative in @('asio', 'licenses', 'source')) { Copy-Item -LiteralPath (Join-Path $resolvedPayload $relative) -Destination (Join-Path $resolvedInstallPath $relative) -Recurse }
        Copy-Item -LiteralPath (Join-Path $resolvedPayload 'scripts/Register-Asio.ps1') -Destination (Join-Path $resolvedInstallPath 'scripts/Register-Asio.ps1')
    }
    if (!(Test-Path -LiteralPath $dataPath)) { [void](New-Item -ItemType Directory -Path $dataPath); $createdData = $true }
    Set-InstallationDirectorySecurity $dataPath
    if (!$AppOnly) {
        Write-Output 'AURALIS_PROGRESS|driver|Installing the trusted virtual audio driver and selected devices.'
        Copy-Item -LiteralPath (Join-Path $resolvedPayload 'driver') -Destination (Join-Path $resolvedInstallPath 'driver') -Recurse
        $installedHelper = Join-Path $resolvedInstallPath 'helper\Auralis.DeviceSetup.exe'
        $driverArguments = @('install', '--inf', (Join-Path $resolvedInstallPath 'driver/AuralisCable.inf'), '--input-count', $InputCount, '--output-count', $OutputCount, '--receipt', $receiptPath)
        if ($TestSigned) {
            Write-Output 'AURALIS_PROGRESS|certificate|Trusting only this package test certificate with explicit user consent.'
            $testTrustReceipt = Add-AuralisTestTrust $testCertificate -ExpectedPin $payloadMetadata.driverCertificateSha256
            [IO.File]::WriteAllText($testTrustReceiptPath, ($testTrustReceipt | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
            $driverArguments += @('--test-signed', '--test-manifest', (Join-Path $resolvedInstallPath 'driver/test-signing.json'))
        }
        $hookRunner = Get-AuralisCustomRunner $resolvedInstallPath
        if ($hookRunner) { & $hookRunner -InstallPath $resolvedInstallPath -Phase before-install | Out-Host }
        $driverAttempted = $true
        $driverResult = Invoke-AuralisDeviceInstall $installedHelper $driverArguments
        if ($driverResult.Output) { Write-Output $driverResult.Output }
        if ($driverResult.Diagnostics) { Write-Output $driverResult.Diagnostics }
        $driverInstalled = $true
        $driverReceipt = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $rebootRequired = if ($hookRunner) { Complete-AuralisCustomInstall $resolvedInstallPath $hookRunner $receiptPath $driverReceipt } else { [bool]$driverReceipt.rebootRequired }
    }
    if (!$NoShortcut) {
        Write-Output 'AURALIS_PROGRESS|shortcuts|Creating Start menu and desktop shortcuts.'
        $shell = New-Object -ComObject WScript.Shell
        foreach ($shortcutPath in @((Join-Path ([Environment]::GetFolderPath('CommonStartMenu', 'DoNotVerify')) 'Programs\Auralis.lnk'), (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory', 'DoNotVerify')) 'Auralis.lnk'))) {
            if (Test-Path -LiteralPath $shortcutPath) { throw "A shortcut already exists: $shortcutPath" }
            $shortcut = $shell.CreateShortcut($shortcutPath)
            $shortcut.TargetPath = Join-Path $resolvedInstallPath 'app\Auralis.exe'
            $shortcut.WorkingDirectory = Join-Path $resolvedInstallPath 'app'
            $shortcut.Description = 'Auralis audio routing and mixing'
            $shortcut.Save()
            $shortcutPaths.Add($shortcutPath)
        }
    }
    Write-Output 'AURALIS_PROGRESS|register|Registering Windows uninstall information and channel limits.'
    New-UninstallRegistration $installationId $resolvedInstallPath $packageVersion
    $manifest = [ordered]@{ schemaVersion = 1; installationId = $installationId; installedAtUtc = [DateTime]::UtcNow.ToString('o'); inputCount = $InputCount; outputCount = $OutputCount; installPath = $resolvedInstallPath; appOnly = [bool]$AppOnly; includesAsio = $includesAsio; asioRegisteredAutomatically = $false; uninstallRegistryKey = $uninstallRegistryKey; driverReceiptPath = $(if ($AppOnly) { $null } else { $receiptPath }); shortcuts = @($shortcutPaths.ToArray()); runtime = 'Microsoft.WindowsDesktop.App 10.x x64'; selfContained = (Test-Path -LiteralPath (Join-Path $resolvedInstallPath 'app\coreclr.dll')) }
    $manifest.driverSigningMode = $installPlan.driverSigningMode
    $manifest.version = $packageVersion
    $manifest.testCertificateTrust = $testTrustReceipt
    $manifest.rebootRequired = $rebootRequired
    $json = $manifest | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $resolvedInstallPath '.auralis-installation.json'), $json, (New-Object Text.UTF8Encoding($false)))
    $temporaryManifest = Join-Path $dataPath ($installationId + '.tmp')
    [IO.File]::WriteAllText($temporaryManifest, $json, (New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temporaryManifest -Destination $manifestPath
    $manifestCreated = $true
    if ($rebootRequired) { Write-Output 'AURALIS_PROGRESS|restart-required|Windows must be restarted before using the new audio devices.' }
    Write-Output 'AURALIS_PROGRESS|complete|Installation completed.'
    if ($AppOnly) { Write-Output 'Installed Auralis app and engine only. No virtual audio driver or virtual devices were installed.' }
    elseif ($rebootRequired) { Write-Output "Installed Auralis with $InputCount virtual inputs and $OutputCount output buses. Windows requires a restart to finish driver activation." }
    else { Write-Output "Installed Auralis with $InputCount virtual inputs and $OutputCount output buses. Audio devices are ready to use." }
} catch {
    $originalError = $_
    $rollbackErrors = New-Object 'System.Collections.Generic.List[string]'
    if ($null -eq $testTrustReceipt -and $originalError.Exception.Data.Contains('TestTrustReceipt')) {
        $testTrustReceipt = $originalError.Exception.Data['TestTrustReceipt']
        try { [IO.File]::WriteAllText($testTrustReceiptPath, ($testTrustReceipt | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false))) } catch { $rollbackErrors.Add('Unable to persist the test certificate recovery receipt.') }
    }
    if ($uninstallRegistrationCreated) {
        try { Remove-OwnedUninstallRegistration $installationId $resolvedInstallPath } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($driverAttempted -and !$driverInstalled -and (Test-Path -LiteralPath $receiptPath -PathType Leaf)) { $rollbackErrors.Add("A driver recovery receipt remains at $receiptPath. Installation files and helper were retained. Run the retained helper remove --receipt command as administrator before retrying setup.") }
    if ($driverInstalled) {
        try {
            & (Join-Path $resolvedInstallPath 'helper\Auralis.DeviceSetup.exe') remove --receipt $receiptPath
            if ($LASTEXITCODE -ne 0) { throw 'Driver rollback failed; receipt was retained for recovery.' }
        } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($rollbackErrors.Count -eq 0 -and $null -ne $testTrustReceipt) {
        try { $null = Remove-AuralisTestTrust $testTrustReceipt; if (Test-Path -LiteralPath $testTrustReceiptPath) { Remove-Item -LiteralPath $testTrustReceiptPath -Force } } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    foreach ($shortcutPath in $shortcutPaths) { try { Remove-Item -LiteralPath $shortcutPath -Force } catch { $rollbackErrors.Add($_.Exception.Message) } }
    if ($rollbackErrors.Count -eq 0) {
        if ($manifestCreated -and (Test-Path -LiteralPath $manifestPath)) { Remove-Item -LiteralPath $manifestPath -Force }
        if ($temporaryManifest -and (Test-Path -LiteralPath $temporaryManifest)) { Remove-Item -LiteralPath $temporaryManifest -Force }
        if ($driverInstalled -and (Test-Path -LiteralPath $receiptPath)) { Remove-Item -LiteralPath $receiptPath -Force }
        if ($createdTarget) {
            Assert-NoReparsePath $resolvedInstallPath
            if (@(Get-ChildItem -LiteralPath $resolvedInstallPath -Recurse -Force | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Rollback encountered a reparse point; installation files were preserved for recovery.' }
            Remove-Item -LiteralPath $resolvedInstallPath -Recurse -Force
        }
        if ($createdData -and (Test-Path -LiteralPath $dataPath) -and @(Get-ChildItem -LiteralPath $dataPath -Force).Count -eq 0) { Remove-Item -LiteralPath $dataPath -Force }
    }
    if ($rollbackErrors.Count -gt 0) { throw "$($originalError.Exception.Message) Rollback needs attention: $($rollbackErrors -join '; ')" }
    throw $originalError
}
if ($RegisterElevatedStartup) { Complete-AuralisStartupRegistration $resolvedInstallPath $StartupUserSid }
} finally {
    if ($installationLockHeld) { $installationMutex.ReleaseMutex() }
    $installationMutex.Dispose()
}
