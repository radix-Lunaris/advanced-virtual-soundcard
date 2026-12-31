[CmdletBinding(SupportsShouldProcess = $true)]
param([switch]$Plan)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert-NoReparsePath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if ((Test-Path -LiteralPath $current) -and (((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw "Refusing reparse path: $current" }
        $parent = [IO.Directory]::GetParent($current); if ($null -eq $parent) { break }; $current = $parent.FullName
    }
}
function Assert-AuralisNoPendingRecovery([string]$DataPath) {
    Assert-NoReparsePath $DataPath
    foreach ($name in @('update-transaction.json', 'driver-receipt.json.update-recovery.json', 'test-certificate-trust.update-recovery.json')) {
        $path = Join-Path $DataPath $name
        Assert-NoReparsePath $path
        if (Test-Path -LiteralPath $path) { throw "Auralis has pending update recovery information at $path. Complete recovery in the installer before uninstalling. Installation files, drivers and certificate trust were preserved." }
    }
}
function Get-AuralisUninstallFileSnapshot([string]$Path) {
    Assert-NoReparsePath $Path
    $exists = Test-Path -LiteralPath $Path
    if ($exists -and !(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "An installation record is not a regular file: $Path. Refusing uninstall." }
    return [pscustomobject]@{ Path = $Path; Exists = [bool]$exists; ContentBase64 = $(if ($exists) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) } else { $null }) }
}
function Assert-AuralisUninstallFileSnapshots($Snapshots) {
    foreach ($snapshot in $Snapshots) {
        $current = Get-AuralisUninstallFileSnapshot ([string]$snapshot.Path)
        if ($current.Exists -ne $snapshot.Exists -or $current.ContentBase64 -cne $snapshot.ContentBase64) { throw "Installation records changed while waiting to uninstall: $($snapshot.Path). No removal was started. Run the uninstaller again." }
    }
}
function Read-AuralisUninstallSnapshotJson($Snapshot) {
    if (!$Snapshot.Exists) { throw "An installation record is missing: $($Snapshot.Path). Refusing uninstall." }
    return ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([string]$Snapshot.ContentBase64)).TrimStart([char]0xFEFF) | ConvertFrom-Json)
}
function Get-UninstallElevationArguments([string]$ScriptPath) {
    if (!$ScriptPath -or ![IO.Path]::IsPathRooted($ScriptPath) -or $ScriptPath.Contains([string][char]34) -or $ScriptPath.IndexOf([char]0) -ge 0) { throw 'Invalid absolute uninstall script path.' }
    return @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ([string][char]34 + $ScriptPath + [string][char]34))
}
function Assert-UninstallRegistrationOwnership([string]$RegisteredId, [string]$RegisteredPath, [string]$InstallationId, [string]$Path) {
    if ($RegisteredId -cne $InstallationId -or !$RegisteredPath -or ![IO.Path]::GetFullPath($RegisteredPath).TrimEnd('\').Equals([IO.Path]::GetFullPath($Path).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The Windows uninstall entry belongs to another installation. It was preserved.'
    }
}
function Test-OwnedUninstallRegistration([string]$InstallationId, [string]$Path, [switch]$Remove) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($script:uninstallRegistryKey)
        if ($null -eq $key) { return $false }
        try { Assert-UninstallRegistrationOwnership ([string]$key.GetValue('AuralisInstallationId')) ([string]$key.GetValue('InstallLocation')) $InstallationId $Path } finally { $key.Dispose() }
        if ($Remove) { $root.DeleteSubKeyTree($script:uninstallRegistryKey, $false) }
        return $true
    } finally { $root.Dispose() }
}
$uninstallRegistryKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Auralis'
$dataPath = Join-Path $env:ProgramData 'Auralis'
$manifestPath = Join-Path $dataPath 'installation.json'
Assert-AuralisNoPendingRecovery $dataPath
$manifestSnapshot = Get-AuralisUninstallFileSnapshot $manifestPath
$testTrustReceiptPath = Join-Path $dataPath 'test-certificate-trust.json'
$expectedReceipt = Join-Path $dataPath 'driver-receipt.json'
$metadataSnapshots = @($manifestSnapshot, (Get-AuralisUninstallFileSnapshot $testTrustReceiptPath), (Get-AuralisUninstallFileSnapshot $expectedReceipt))
if (!$manifestSnapshot.Exists) { throw 'No Auralis installation manifest was found.' }
$manifest = Read-AuralisUninstallSnapshotJson $manifestSnapshot
if ($manifest.schemaVersion -ne 1 -or $manifest.installationId -notmatch '^[0-9a-fA-F-]{36}$') { throw 'Installation manifest is invalid.' }
$installPath = [IO.Path]::GetFullPath([string]$manifest.installPath).TrimEnd('\')
if ([IO.Path]::GetFileName($installPath) -ine 'Auralis') { throw 'Unsafe installation path in manifest.' }
if ($installPath -ieq $dataPath -or $installPath.StartsWith($dataPath + '\', [StringComparison]::OrdinalIgnoreCase) -or $dataPath.StartsWith($installPath + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Installation path overlaps the Auralis ProgramData folder.' }
Assert-NoReparsePath $installPath
$markerPath = Join-Path $installPath '.auralis-installation.json'
$markerSnapshot = Get-AuralisUninstallFileSnapshot $markerPath
$metadataSnapshots += $markerSnapshot
if (!$markerSnapshot.Exists) { throw 'Installation ownership marker is missing. Refusing file removal.' }
$marker = Read-AuralisUninstallSnapshotJson $markerSnapshot
if ($marker.installationId -ne $manifest.installationId -or $marker.installPath -ine $installPath) { throw 'Installation ownership markers do not match.' }
$testTrustReceipt = $null
if ($manifest.PSObject.Properties.Name -contains 'driverSigningMode' -and $manifest.driverSigningMode -ceq 'test-self-signed') {
    if ($marker.PSObject.Properties.Name -notcontains 'testCertificateTrust' -or $manifest.PSObject.Properties.Name -notcontains 'testCertificateTrust') { throw 'Test certificate trust ownership is missing.' }
    $testTrustReceipt = $manifest.testCertificateTrust
    if ($null -eq $testTrustReceipt -or ($testTrustReceipt | ConvertTo-Json -Compress -Depth 5) -cne ($marker.testCertificateTrust | ConvertTo-Json -Compress -Depth 5)) { throw 'Test certificate trust ownership does not match.' }
    . (Join-Path $PSScriptRoot 'TestCertificate.ps1')
    $testTrustReceipt = Assert-AuralisTestTrustReceipt $testTrustReceipt
    $testCertificate = Read-AuralisTestCertificate (Join-Path $installPath 'driver') -ExpectedPin $testTrustReceipt.certificateSha256 -ForRemoval
    if ($testTrustReceipt.certificateThumbprint -cne $testCertificate.CertificateThumbprint) { throw 'The test certificate trust receipt does not match the installed certificate.' }
}
$hasUninstallRegistration = $manifest.PSObject.Properties.Name -contains 'uninstallRegistryKey'
$uninstallEntryExists = $false
if ($hasUninstallRegistration) {
    if ($manifest.uninstallRegistryKey -cne $uninstallRegistryKey -or $marker.PSObject.Properties.Name -notcontains 'uninstallRegistryKey' -or $marker.uninstallRegistryKey -cne $uninstallRegistryKey) { throw 'Unsafe or mismatched Windows uninstall registry key in installation metadata.' }
    $uninstallEntryExists = Test-OwnedUninstallRegistration ([string]$manifest.installationId) $installPath
}
if (!$manifest.appOnly -and $manifest.driverReceiptPath -ine $expectedReceipt) { throw 'Unsafe driver receipt location in manifest.' }
$allowedShortcuts = @((Join-Path ([Environment]::GetFolderPath('CommonStartMenu', 'DoNotVerify')) 'Programs\Auralis.lnk'), (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory', 'DoNotVerify')) 'Auralis.lnk'))
foreach ($shortcutPath in $manifest.shortcuts) { if ($allowedShortcuts -inotcontains [string]$shortcutPath) { throw 'Unexpected shortcut path in manifest.' } }
foreach ($shortcutPath in $manifest.shortcuts) {
    if (Test-Path -LiteralPath $shortcutPath) {
        Assert-NoReparsePath $shortcutPath
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        if ($shortcut.TargetPath -ine (Join-Path $installPath 'app\Auralis.exe')) { throw "Shortcut ownership mismatch: $shortcutPath" }
    }
}
if (Test-Path -LiteralPath $installPath) {
    $ownedFiles = Get-ChildItem -LiteralPath $installPath -Recurse -Force
    if (@($ownedFiles | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'A reparse point was added inside the installation. Refusing removal.' }
}
$asioDllPath = Join-Path $installPath 'asio/Auralis.VirtualAsio.dll'
foreach ($hive in @([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryHive]::CurrentUser)) {
    $registryRoot = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $inproc = $registryRoot.OpenSubKey('SOFTWARE\Classes\CLSID\{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}\InprocServer32')
        if ($null -ne $inproc) {
            try {
                $registeredPath = [string]$inproc.GetValue('')
                if ($registeredPath -and [IO.Path]::GetFullPath($registeredPath).Equals([IO.Path]::GetFullPath($asioDllPath), [StringComparison]::OrdinalIgnoreCase)) {
                    throw "This installation's virtual ASIO DLL is registered. Close DAWs and explicitly run scripts\Register-Asio.ps1 -Unregister before uninstalling."
                }
            } finally { $inproc.Dispose() }
        }
    } finally { $registryRoot.Dispose() }
}
if ($Plan -or $WhatIfPreference) {
    [ordered]@{ action = 'uninstall'; installPath = $installPath; removeOwnedDriverDevices = !$manifest.appOnly; removeUninstallRegistration = $uninstallEntryExists; removeAddedTestCertificateTrust = ($null -ne $testTrustReceipt); changesBootConfiguration = $false; preserveUserProfiles = $true; shortcuts = $manifest.shortcuts; requiresAdministrator = $true } | ConvertTo-Json -Depth 4
    return
}
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arguments = Get-UninstallElevationArguments $PSCommandPath
    $elevationHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $process = Start-Process -FilePath $elevationHost -Verb RunAs -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Elevated uninstall failed (exit $($process.ExitCode)). Run from elevated PowerShell to view details." }
    return
}
$installationMutex = New-Object Threading.Mutex($false, 'Global\Auralis.Installation')
$installationLockHeld = $false
try {
    try { $installationLockHeld = $installationMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $installationLockHeld = $true }
    if (!$installationLockHeld) { throw 'Another Auralis installation or uninstallation is running.' }
Assert-AuralisNoPendingRecovery $dataPath
Assert-AuralisUninstallFileSnapshots $metadataSnapshots
if ($hasUninstallRegistration -and (Test-OwnedUninstallRegistration ([string]$manifest.installationId) $installPath) -ne $uninstallEntryExists) { throw 'The Windows uninstall registration changed while waiting to uninstall. No removal was started. Run the uninstaller again.' }
$runningApp = Get-Process -Name 'Auralis' -ErrorAction SilentlyContinue
if ($runningApp) { throw 'Close Auralis before uninstalling.' }
if (!$PSCmdlet.ShouldProcess($installPath, 'Remove Auralis devices and installation files')) { return }
if (!$manifest.appOnly) {
    $helper = Join-Path $installPath 'helper\Auralis.DeviceSetup.exe'
    if (!(Test-Path -LiteralPath $helper -PathType Leaf)) { throw 'Device helper is missing. Preserve the installation and driver receipt for recovery.' }
    & $helper remove --receipt $expectedReceipt
    if ($LASTEXITCODE -ne 0) { throw 'Removing virtual devices failed. Installation files and receipt were preserved.' }
}
foreach ($shortcutPath in $manifest.shortcuts) {
    if (Test-Path -LiteralPath $shortcutPath -PathType Leaf) {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        if ($shortcut.TargetPath -ine (Join-Path $installPath 'app\Auralis.exe')) { throw "Shortcut ownership mismatch: $shortcutPath" }
        Remove-Item -LiteralPath $shortcutPath -Force
    }
}
# Trust is removed after all owned devices have been removed successfully.
if ($null -ne $testTrustReceipt) { $null = Remove-AuralisTestTrust $testTrustReceipt }
# Resolve and inspect the final absolute target again immediately before recursive removal.
Assert-NoReparsePath $installPath
$ownedFiles = Get-ChildItem -LiteralPath $installPath -Recurse -Force
if (@($ownedFiles | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'A reparse point was added inside the installation. Refusing recursive removal.' }
# Remove only an entry whose installation ID and folder still match. If this fails,
# retain the installed uninstaller and manifests so the operation can be retried.
if ($hasUninstallRegistration) { $null = Test-OwnedUninstallRegistration ([string]$manifest.installationId) $installPath -Remove }
Remove-Item -LiteralPath $installPath -Recurse -Force
if (Test-Path -LiteralPath $expectedReceipt -PathType Leaf) { Remove-Item -LiteralPath $expectedReceipt -Force }
Remove-Item -LiteralPath $manifestPath -Force
if (Test-Path -LiteralPath $testTrustReceiptPath -PathType Leaf) { Remove-Item -LiteralPath $testTrustReceiptPath -Force }
if (@(Get-ChildItem -LiteralPath $dataPath -Force).Count -eq 0) { Remove-Item -LiteralPath $dataPath -Force }
Write-Output 'Auralis was uninstalled. User profiles under LocalAppData were preserved. The signed package may remain in the Windows Driver Store for safe servicing.'
} finally {
    if ($installationLockHeld) { $installationMutex.ReleaseMutex() }
    $installationMutex.Dispose()
}
