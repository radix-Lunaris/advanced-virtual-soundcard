# In-place updates share the installer's ownership checks and global mutex.
# This file defines functions only; dot-sourcing it never changes the host.
function Get-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($script:uninstallRegistryKey)
        if ($null -eq $key) { throw 'The existing Windows uninstall registration is missing. The installation was preserved.' }
        try {
            Assert-UninstallRegistrationOwnership ([string]$key.GetValue('AuralisInstallationId')) ([string]$key.GetValue('InstallLocation')) $InstallationId $InstallPath
            $values = [ordered]@{}; $kinds = [ordered]@{}
            foreach ($name in $key.GetValueNames()) { $values[$name] = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames); $kinds[$name] = [string]$key.GetValueKind($name) }
            return [pscustomobject]@{ Values = $values; Kinds = $kinds }
        } finally { $key.Dispose() }
    } finally { $root.Dispose() }
}
function Set-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath, $Snapshot) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($script:uninstallRegistryKey, $true)
        if ($null -eq $key) { throw 'The Windows uninstall registration disappeared during the update.' }
        try {
            Assert-UninstallRegistrationOwnership ([string]$key.GetValue('AuralisInstallationId')) ([string]$key.GetValue('InstallLocation')) $InstallationId $InstallPath
            foreach ($name in @($Snapshot.Values.Keys)) { $key.SetValue($name, $Snapshot.Values[$name], [Microsoft.Win32.RegistryValueKind]::$($Snapshot.Kinds[$name])) }
            foreach ($name in $key.GetValueNames()) { if (!$Snapshot.Values.Contains($name)) { $key.DeleteValue($name, $false) } }
        } finally { $key.Dispose() }
    } finally { $root.Dispose() }
}
function Write-AuralisUpdateJson([string]$Path, $Value) {
    Assert-NoReparsePath $Path
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 16), (New-Object Text.UTF8Encoding($false)))
        Move-Item -LiteralPath $temporary -Destination $Path -Force
    } finally { if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary -Force } }
}
function Remove-AuralisUpdateDirectory([string]$Path, [string]$Parent, [string]$Prefix) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if (![IO.Directory]::GetParent($full).FullName.Equals([IO.Path]::GetFullPath($Parent).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or ![IO.Path]::GetFileName($full).StartsWith($Prefix, [StringComparison]::Ordinal)) { throw 'An update cleanup path is outside its owned sibling directory.' }
    Assert-NoReparsePath $full
    if (Test-Path -LiteralPath $full) {
        if (@(Get-ChildItem -LiteralPath $full -Recurse -Force | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Update files contain a reparse point and were preserved for recovery.' }
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
function Get-AuralisOwnedInstallation([string]$InstallPath, [string]$DataPath) {
    Assert-NoReparsePath $InstallPath; Assert-NoReparsePath $DataPath
    $manifestPath = Join-Path $DataPath 'installation.json'
    $markerPath = Join-Path $InstallPath '.auralis-installation.json'
    foreach ($path in @($manifestPath, $markerPath)) { Assert-NoReparsePath $path; if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "An existing installation record is missing: $path. Existing files were preserved." } }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $marker = Get-Content -LiteralPath $markerPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $id = [Guid]::Empty
    if ($manifest.schemaVersion -ne 1 -or $marker.schemaVersion -ne 1 -or ![Guid]::TryParse([string]$manifest.installationId, [ref]$id) -or $manifest.installationId -cne $marker.installationId) { throw 'Existing installation identifiers do not match. No update was started.' }
    foreach ($record in @($manifest, $marker)) {
        if (![IO.Path]::IsPathRooted([string]$record.installPath) -or ![IO.Path]::GetFullPath([string]$record.installPath).TrimEnd('\').Equals($InstallPath, [StringComparison]::OrdinalIgnoreCase)) { throw 'Existing installation paths do not match. No update was started.' }
        if ($record.inputCount -notin 1..10 -or $record.outputCount -notin 1..10 -or $record.appOnly -isnot [bool] -or $record.includesAsio -isnot [bool] -or $record.driverSigningMode -cnotin @('none', 'trusted', 'test-self-signed')) { throw 'Existing channel limits or installation modes are invalid. No update was started.' }
        if (($record.appOnly -and $record.driverSigningMode -cne 'none') -or (!$record.appOnly -and $record.driverSigningMode -ceq 'none')) { throw 'Existing driver installation modes disagree. No update was started.' }
    }
    foreach ($name in @('inputCount', 'outputCount', 'appOnly', 'includesAsio', 'driverReceiptPath', 'driverSigningMode')) { if ([string]$manifest.$name -cne [string]$marker.$name) { throw "Existing installation records disagree about $name. No update was started." } }
    if (($manifest.testCertificateTrust | ConvertTo-Json -Compress -Depth 8) -cne ($marker.testCertificateTrust | ConvertTo-Json -Compress -Depth 8)) { throw 'Existing certificate ownership records do not match.' }
    $registration = Get-AuralisUninstallRegistrationSnapshot $manifest.installationId $InstallPath
    if (!$manifest.appOnly) {
        $receiptPath = Join-Path $DataPath 'driver-receipt.json'
        if (![string]::Equals([IO.Path]::GetFullPath([string]$manifest.driverReceiptPath), $receiptPath, [StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath $receiptPath -PathType Leaf)) { throw 'The existing driver receipt is missing or belongs to another location.' }
        Assert-NoReparsePath $receiptPath
        $driverCounts = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($driverCounts.inputCount -ne $manifest.inputCount -or $driverCounts.outputCount -ne $manifest.outputCount) { throw 'Current driver counts disagree with installation records. No update was started.' }
    } elseif ($null -ne $manifest.driverReceiptPath -or (Test-Path -LiteralPath (Join-Path $DataPath 'driver-receipt.json'))) {
        throw 'An app-only installation has an unexpected driver receipt. It was preserved; resolve the existing driver ownership before updating.'
    }
    $trust = $null
    if ($null -ne $manifest.testCertificateTrust) {
        $trust = Assert-AuralisTestTrustReceipt $manifest.testCertificateTrust
        $trustPath = Join-Path $DataPath 'test-certificate-trust.json'
        Assert-NoReparsePath $trustPath
        if (!(Test-Path -LiteralPath $trustPath -PathType Leaf)) { throw 'The existing test-certificate ownership receipt is missing.' }
        $storedTrust = Assert-AuralisTestTrustReceipt (Get-Content -LiteralPath $trustPath -Raw -Encoding UTF8 | ConvertFrom-Json)
        if (($trust | ConvertTo-Json -Compress) -cne ($storedTrust | ConvertTo-Json -Compress)) { throw 'The existing test-certificate ownership receipt does not match.' }
    }
    return [pscustomobject]@{ Manifest = $manifest; Registration = $registration; Trust = $trust }
}
function Copy-AuralisUpdatePayload([string]$PayloadRoot, [string]$Destination, [bool]$AppOnly, [bool]$IncludesAsio) {
    [void](New-Item -ItemType Directory -Path $Destination)
    Set-InstallationDirectorySecurity $Destination
    foreach ($relative in @('app', 'helper')) { Copy-Item -LiteralPath (Join-Path $PayloadRoot $relative) -Destination (Join-Path $Destination $relative) -Recurse }
    $customFiles = Join-Path $PayloadRoot 'custom-files'
    if (Test-Path -LiteralPath $customFiles -PathType Container) {
        foreach ($file in @(Get-ChildItem -LiteralPath $customFiles -File -Force)) {
            $target = Join-Path $Destination $file.Name
            if (Test-Path -LiteralPath $target) { throw "Custom file conflicts with installation path: $($file.Name)" }
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
    }
    [void](New-Item -ItemType Directory -Path (Join-Path $Destination 'scripts'))
    foreach ($name in @('Uninstall-Auralis.ps1', 'TestCertificate.ps1', 'Auralis.Upgrade.ps1', 'Auralis.Update.ps1', 'Auralis.Startup.ps1')) { Copy-Item -LiteralPath (Join-Path $PayloadRoot ('scripts/' + $name)) -Destination (Join-Path $Destination ('scripts/' + $name)) }
    if (!$AppOnly) { Copy-Item -LiteralPath (Join-Path $PayloadRoot 'driver') -Destination (Join-Path $Destination 'driver') -Recurse }
    if ($IncludesAsio) {
        foreach ($relative in @('asio', 'licenses', 'source')) { Copy-Item -LiteralPath (Join-Path $PayloadRoot $relative) -Destination (Join-Path $Destination $relative) -Recurse }
        Copy-Item -LiteralPath (Join-Path $PayloadRoot 'scripts/Register-Asio.ps1') -Destination (Join-Path $Destination 'scripts/Register-Asio.ps1')
    }
}
function Get-AuralisUpdateShortcuts($Manifest, [string]$InstallPath, [bool]$CreateShortcuts) {
    $paths = New-Object 'System.Collections.Generic.List[string]'
    foreach ($path in @($Manifest.shortcuts)) { if ($path) { $paths.Add([string]$path) } }
    if ($CreateShortcuts) { foreach ($path in @((Join-Path ([Environment]::GetFolderPath('CommonStartMenu', 'DoNotVerify')) 'Programs\Auralis.lnk'), (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory', 'DoNotVerify')) 'Auralis.lnk'))) { if (!$paths.Contains($path)) { $paths.Add($path) } } }
    $shell = $null
    foreach ($path in $paths) {
        Assert-NoReparsePath $path
        if (Test-Path -LiteralPath $path) {
            if (@($Manifest.shortcuts) -notcontains $path) { throw "An unowned shortcut already exists: $path" }
            if ($null -eq $shell) { $shell = New-Object -ComObject WScript.Shell }
            $shortcut = $shell.CreateShortcut($path)
            if (![string]::Equals([IO.Path]::GetFullPath($shortcut.TargetPath), (Join-Path $InstallPath 'app/Auralis.exe'), [StringComparison]::OrdinalIgnoreCase)) { throw "An existing shortcut points to another application: $path" }
        }
    }
    return ,$paths.ToArray()
}
function New-AuralisUpdateShortcut([string]$Path, [string]$InstallPath) {
    if (Test-Path -LiteralPath $Path) { return }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($Path)
    $shortcut.TargetPath = Join-Path $InstallPath 'app/Auralis.exe'
    $shortcut.WorkingDirectory = Join-Path $InstallPath 'app'
    $shortcut.Description = 'Auralis audio routing and mixing'
    $shortcut.Save()
}
function Read-AuralisRecoveryJson([string]$Path) {
    Assert-NoReparsePath $Path
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "A required recovery record is missing: $Path. Existing files were preserved." }
    return (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json)
}
function Assert-AuralisRecoveryTree([string]$Path) {
    Assert-NoReparsePath $Path
    if (Test-Path -LiteralPath $Path) {
        if (@(Get-ChildItem -LiteralPath $Path -Recurse -Force | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw "A recovery directory contains a reparse point: $Path" }
    }
}
function Assert-AuralisRecoveryRecord($Record, [string]$InstallationId, [string]$InstallPath) {
    if ($Record.schemaVersion -ne 1 -or $Record.installationId -cne $InstallationId -or ![IO.Path]::IsPathRooted([string]$Record.installPath) -or ![IO.Path]::GetFullPath([string]$Record.installPath).TrimEnd('\').Equals($InstallPath, [StringComparison]::OrdinalIgnoreCase) -or $Record.inputCount -notin 1..10 -or $Record.outputCount -notin 1..10 -or $Record.appOnly -isnot [bool] -or $Record.includesAsio -isnot [bool]) { throw 'Recovery ownership, installation path or channel limits do not match. No recovery was started.' }
}
function Get-AuralisPendingUpdate([string]$InstallPath, [string]$DataPath) {
    Assert-AuralisRecoveryTree $InstallPath; Assert-NoReparsePath $DataPath
    $transactionPath = Join-Path $DataPath 'update-transaction.json'
    $transaction = Read-AuralisRecoveryJson $transactionPath
    $id = [Guid]::Empty
    if ($transaction.schemaVersion -ne 1 -or ![Guid]::TryParse([string]$transaction.installationId, [ref]$id) -or $transaction.state -cnotin @('prepared', 'files-replaced', 'application-restored-driver-pending', 'driver-restored', 'files-restored', 'commit-ready', 'committed') -or ![IO.Path]::IsPathRooted([string]$transaction.installPath) -or ![IO.Path]::GetFullPath([string]$transaction.installPath).TrimEnd('\').Equals($InstallPath, [StringComparison]::OrdinalIgnoreCase)) { throw 'The pending update does not match this installation. Recovery files were preserved.' }
    $parent = [IO.Directory]::GetParent($InstallPath).FullName
    $backupName = [IO.Path]::GetFileName([string]$transaction.backupPath)
    if ($backupName -cnotmatch '^Auralis.UpdateBackup-([0-9a-f]{32})$') { throw 'The pending update backup name is invalid.' }
    $suffix = $Matches[1]
    foreach ($entry in @(@('backupPath', 'Auralis.UpdateBackup-'), @('stagingPath', 'Auralis.UpdateStaging-'), @('recoveryPath', 'Auralis.UpdateRecovery-'))) {
        $recorded = [string]$transaction.($entry[0]); $expected = Join-Path $parent ($entry[1] + $suffix)
        if (![IO.Path]::IsPathRooted($recorded) -or ![IO.Path]::GetFullPath($recorded).TrimEnd('\').Equals($expected, [StringComparison]::OrdinalIgnoreCase)) { throw 'A recovery path is outside the exact update directories. Existing files were preserved.' }
        Assert-AuralisRecoveryTree $recorded
    }
    $current = Read-AuralisRecoveryJson (Join-Path $DataPath 'installation.json')
    Assert-AuralisRecoveryRecord $current $transaction.installationId $InstallPath
    $registration = Get-AuralisUninstallRegistrationSnapshot $transaction.installationId $InstallPath
    if ($transaction.state -cin @('commit-ready', 'committed')) {
        $null = Get-AuralisOwnedInstallation $InstallPath $DataPath
        if ($transaction.state -ceq 'commit-ready') {
            $targetMarker = Read-AuralisRecoveryJson (Join-Path $InstallPath '.auralis-installation.json')
            if (($targetMarker | ConvertTo-Json -Compress -Depth 16) -cne ($current | ConvertTo-Json -Compress -Depth 16)) { throw 'The target installation marker does not exactly match its committed manifest. Recovery files were preserved.' }
            if ([string]$current.version -cne [string]$transaction.version -or [string]$registration.Values['DisplayVersion'] -cne [string]$transaction.version) { throw 'The update commit records do not agree about the target version. Recovery files were preserved.' }
            if (!$current.appOnly) {
                $targetReceipt = Read-AuralisRecoveryJson (Join-Path $transaction.recoveryPath 'target-driver-receipt.json')
                $actualReceipt = Read-AuralisRecoveryJson (Join-Path $DataPath 'driver-receipt.json')
                Assert-AuralisRestoredDriverReceipt $actualReceipt $targetReceipt
                if ($targetReceipt.inputCount -ne $current.inputCount -or $targetReceipt.outputCount -ne $current.outputCount) { throw 'The update commit driver limits do not match the installation records.' }
            }
        }
        return [pscustomobject]@{ Transaction = $transaction; Manifest = $current; Registration = $registration; TransactionPath = $transactionPath; DriverJournal = (Join-Path $DataPath 'driver-receipt.json.update-recovery.json') }
    }
    $old = Read-AuralisRecoveryJson (Join-Path $transaction.recoveryPath 'installation.json')
    Assert-AuralisRecoveryRecord $old $transaction.installationId $InstallPath
    $markerRoot = if (Test-Path -LiteralPath $transaction.backupPath -PathType Container) { [string]$transaction.backupPath } else { $InstallPath }
    $marker = Read-AuralisRecoveryJson (Join-Path $markerRoot '.auralis-installation.json')
    Assert-AuralisRecoveryRecord $marker $transaction.installationId $InstallPath
    foreach ($name in @('inputCount', 'outputCount', 'appOnly', 'includesAsio', 'driverSigningMode', 'driverReceiptPath')) { if ([string]$marker.$name -cne [string]$old.$name) { throw "The previous installation marker disagrees with the recovery snapshot about $name." } }
    if ($old.driverSigningMode -cnotin @('none', 'trusted', 'test-self-signed')) { throw 'The previous driver signing mode is invalid.' }
    $driverJournal = Join-Path $DataPath 'driver-receipt.json.update-recovery.json'
    Assert-NoReparsePath $driverJournal
    if (Test-Path -LiteralPath $driverJournal) {
        $journal = Read-AuralisRecoveryJson $driverJournal
        if ($journal.schemaVersion -ne 1 -or $journal.state -cnotin @('prepared', 'bound', 'rolling-back', 'recovery-required') -or $journal.previousReceipt.inputCount -ne $old.inputCount -or $journal.previousReceipt.outputCount -ne $old.outputCount) { throw 'The driver recovery journal does not match the previous installation.' }
        foreach ($entry in @(@('newInfPath', (Join-Path $InstallPath 'driver/AuralisCable.inf')), @('previousInfPath', (Join-Path $transaction.backupPath 'driver/AuralisCable.inf')))) {
            if (![IO.Path]::IsPathRooted([string]$journal.($entry[0])) -or ![IO.Path]::GetFullPath([string]$journal.($entry[0])).Equals($entry[1], [StringComparison]::OrdinalIgnoreCase)) { throw 'The driver recovery package paths do not match the pending update.' }
            Assert-NoReparsePath $entry[1]
            if (!(Test-Path -LiteralPath $entry[1] -PathType Leaf)) { throw "A driver recovery package is missing: $($entry[1])" }
        }
    }
    return [pscustomobject]@{ Transaction = $transaction; Manifest = $old; Registration = $registration; TransactionPath = $transactionPath; DriverJournal = $driverJournal }
}
function Test-AuralisRecoveryTreeEqual([string]$Source, [string]$Destination) {
    Assert-AuralisRecoveryTree $Source; Assert-AuralisRecoveryTree $Destination
    if (!(Test-Path -LiteralPath $Source -PathType Container) -or !(Test-Path -LiteralPath $Destination -PathType Container)) { return $false }
    $files = @(Get-ChildItem -LiteralPath $Source -Recurse -File -Force)
    if ($files.Count -ne @(Get-ChildItem -LiteralPath $Destination -Recurse -File -Force).Count) { return $false }
    foreach ($file in $files) {
        $target = Join-Path $Destination $file.FullName.Substring($Source.TrimEnd('\').Length + 1)
        if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-Item -LiteralPath $target).Length -ne $file.Length -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) { return $false }
    }
    return $true
}
function Restore-AuralisApplicationComponent($Pending, [string]$Component) {
    if ($Component -cnotin @('app', 'asio')) { throw 'Unexpected application recovery component.' }
    $transaction = $Pending.Transaction
    $source = Join-Path $transaction.backupPath $Component
    if (!(Test-Path -LiteralPath $source -PathType Container)) { throw "The previous application component is missing: $source" }
    $target = Join-Path $transaction.installPath $Component
    $saved = Join-Path $transaction.recoveryPath ('new-' + $Component)
    $prepared = Join-Path $transaction.recoveryPath ('restore-' + $Component)
    foreach ($path in @($source, $target, $saved, $prepared)) { Assert-AuralisRecoveryTree $path }
    if (Test-Path -LiteralPath $saved) {
        if (Test-Path -LiteralPath $target) {
            if (!(Test-AuralisRecoveryTreeEqual $source $target)) { throw "The restored $Component differs from its verified backup. Files were preserved for recovery." }
            return
        }
    }
    if (!(Test-AuralisRecoveryTreeEqual $source $prepared)) {
        if (Test-Path -LiteralPath $prepared) { Remove-Item -LiteralPath $prepared -Recurse -Force }
        Copy-Item -LiteralPath $source -Destination $prepared -Recurse
        if (!(Test-AuralisRecoveryTreeEqual $source $prepared)) { throw "The copied $Component could not be verified. Existing components were preserved." }
    }
    if (!(Test-Path -LiteralPath $saved) -and (Test-Path -LiteralPath $target)) { Move-Item -LiteralPath $target -Destination $saved }
    Move-Item -LiteralPath $prepared -Destination $target
}
function Restore-AuralisCustomFiles($Pending) {
    $transaction = $Pending.Transaction
    $configPath = Join-Path $transaction.backupPath 'app/custom-hooks/config.json'
    if (!(Test-Path -LiteralPath $configPath -PathType Leaf)) { return }
    $config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $saved = Join-Path $transaction.recoveryPath 'new-custom-files'
    [void][IO.Directory]::CreateDirectory($saved)
    foreach ($entry in @($config.files)) {
        $name = [string]$entry.name
        if (!$name -or [IO.Path]::GetFileName($name) -cne $name -or $name -in @('app','helper','scripts','driver','asio','licenses','source','.auralis-installation.json')) { throw 'Invalid previous custom file name.' }
        $source = Join-Path $transaction.backupPath $name
        $target = Join-Path $transaction.installPath $name
        $preserved = Join-Path $saved $name
        foreach ($path in @($source, $target, $preserved)) { Assert-NoReparsePath $path }
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Previous custom file is missing: $name" }
        if ((Test-Path -LiteralPath $target -PathType Leaf) -and !(Test-Path -LiteralPath $preserved)) { Copy-Item -LiteralPath $target -Destination $preserved }
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
}
function Convert-AuralisRecoveryTimestamp($Value) {
    if ($Value -is [DateTimeOffset]) { return $Value }
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Unspecified) { throw 'The driver receipt timestamp has no time zone.' }
        return [DateTimeOffset]::new($Value)
    }
    $parsed = [DateTimeOffset]::MinValue
    if ([string]$Value -notmatch 'T.*(?:Z|[+-][0-9]{2}:[0-9]{2})$' -or ![DateTimeOffset]::TryParse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsed)) { throw 'The driver receipt timestamp is invalid or has no time zone.' }
    return $parsed
}
function Assert-AuralisRestoredDriverReceipt($Receipt, $Previous) {
    # Device identities and the original installation timestamp must remain exact.
    # RebootRequired is sticky and is the only field the recovery helper may strengthen.
    foreach ($name in @('schemaVersion', 'hardwareId', 'driverInfPath', 'inputCount', 'outputCount', 'transactionState')) {
        if ([string]$Receipt.$name -cne [string]$Previous.$name) { throw "The current driver receipt does not prove restoration of the previous installation: $name." }
    }
    $actualTime = Convert-AuralisRecoveryTimestamp $Receipt.installedAtUtc
    $previousTime = Convert-AuralisRecoveryTimestamp $Previous.installedAtUtc
    if ($actualTime.UtcDateTime.Ticks -ne $previousTime.UtcDateTime.Ticks) { throw 'The current driver receipt does not prove restoration of the previous installation: installedAtUtc.' }
    if (($Receipt.devices | ConvertTo-Json -Compress -Depth 8) -cne ($Previous.devices | ConvertTo-Json -Compress -Depth 8) -or $Receipt.rebootRequired -isnot [bool] -or ([bool]$Previous.rebootRequired -and !$Receipt.rebootRequired)) { throw 'The current driver device identities do not match the previous receipt.' }
}
function Convert-AuralisRegistrationSnapshot($Record) {
    $values = [ordered]@{}; $kinds = [ordered]@{}
    foreach ($entry in $Record.Values.PSObject.Properties) { $values[$entry.Name] = $entry.Value }
    foreach ($entry in $Record.Kinds.PSObject.Properties) { $kinds[$entry.Name] = [string]$entry.Value }
    if ($values.Keys.Count -ne $kinds.Keys.Count) { throw 'The previous registry snapshot is invalid.' }
    return [pscustomobject]@{ Values = $values; Kinds = $kinds }
}
function Invoke-AuralisPendingUpdateRecovery {
    [CmdletBinding()]
    param([string]$InstallPath, [string]$DataPath, [ValidateSet('restore-application', 'recover-driver', 'cleanup-committed')][string]$Action, [string]$HelperPath)
    $pending = Get-AuralisPendingUpdate $InstallPath $DataPath
    $transaction = $pending.Transaction; $old = $pending.Manifest
    $backup = [string]$transaction.backupPath; $recovery = [string]$transaction.recoveryPath; $staging = [string]$transaction.stagingPath
    $parent = [IO.Directory]::GetParent($InstallPath).FullName
    if ($Action -ceq 'cleanup-committed') {
        if ($transaction.state -cnotin @('commit-ready', 'committed')) { throw 'Only a fully committed update without a driver journal can be cleaned up.' }
        if (Test-Path -LiteralPath (Join-Path $DataPath 'test-certificate-trust.update-recovery.json')) { throw 'Certificate recovery remains pending. The committed update and recovery files were preserved.' }
        if (Test-Path -LiteralPath $pending.DriverJournal) {
            if ($transaction.state -cne 'commit-ready') { throw 'Only a fully committed update without a driver journal can be cleaned up.' }
            $null = Invoke-AuralisDeviceInstall $HelperPath @('complete-update', '--receipt', (Join-Path $DataPath 'driver-receipt.json'))
            if (Test-Path -LiteralPath $pending.DriverJournal) { throw 'The driver commit journal remains present. Update recovery files were preserved.' }
        }
        $transaction.state = 'committed'; Write-AuralisUpdateJson $pending.TransactionPath $transaction
        Remove-Item -LiteralPath $pending.TransactionPath -Force
        foreach ($entry in @(@($backup, 'Auralis.UpdateBackup-'), @($staging, 'Auralis.UpdateStaging-'), @($recovery, 'Auralis.UpdateRecovery-'))) { try { Remove-AuralisUpdateDirectory $entry[0] $parent $entry[1] } catch { Write-Warning $_.Exception.Message } }
        if ($old.rebootRequired) { Write-Output 'AURALIS_PROGRESS|restart-required|Windows requires a restart to finish the committed driver configuration.' }
        Write-Output 'AURALIS_PROGRESS|complete|Completed-update recovery information was cleaned up.'
        return
    }
    if ($transaction.state -cin @('commit-ready', 'committed')) { throw 'This update has reached its commit stage. Choose completed-update cleanup.' }
    if ($Action -ceq 'restore-application') {
        if ($transaction.state -cin @('driver-restored', 'files-restored') -or !(Test-Path -LiteralPath $backup -PathType Container)) { throw 'Driver recovery has reached its final stage. Continue driver recovery to finish restoring installation records.' }
        $null = Stop-AuralisForUpgrade -InstallPath $InstallPath
        Write-Output 'AURALIS_PROGRESS|recovery-application|Restoring the previous application while retaining both driver packages and every driver recovery record.'
        Restore-AuralisCustomFiles $pending
        Restore-AuralisApplicationComponent $pending 'app'
        if ($old.includesAsio) { Restore-AuralisApplicationComponent $pending 'asio' }
        $transaction.state = 'application-restored-driver-pending'
        Write-AuralisUpdateJson $pending.TransactionPath $transaction
        $marker = $old | ConvertTo-Json -Depth 16 | ConvertFrom-Json
        $marker | Add-Member -NotePropertyName driverRecoveryPending -NotePropertyValue $true -Force
        $marker | Add-Member -NotePropertyName recoveryTransactionPath -NotePropertyValue $pending.TransactionPath -Force
        Write-AuralisUpdateJson (Join-Path $InstallPath '.auralis-installation.json') $marker
        # No driver, receipt, trust or uninstall registration is changed by this action.
        Write-Output 'AURALIS_RECOVERY|application-restored-driver-pending'
        return
    }
    $null = Stop-AuralisForUpgrade -InstallPath $InstallPath
    $receiptPath = Join-Path $DataPath 'driver-receipt.json'
    $restoredReceiptPath = Join-Path $recovery 'restored-driver-receipt.json'
    $rebootRequired = $false
    if (Test-Path -LiteralPath $pending.DriverJournal) {
        Write-Output 'AURALIS_PROGRESS|recovery-driver|Requesting Windows to restore the previous driver binding.'
        $arguments = @('recover-update', '--receipt', $receiptPath)
        if ($old.driverSigningMode -ceq 'test-self-signed') { $arguments += @('--test-signed', '--test-manifest', (Join-Path $InstallPath 'driver/test-signing.json'), '--previous-test-manifest', (Join-Path $backup 'driver/test-signing.json')) }
        $result = Invoke-AuralisDeviceInstall $HelperPath $arguments
        if ($result.Output) { Write-Output $result.Output }; if ($result.Diagnostics) { Write-Output $result.Diagnostics }
        if (Test-Path -LiteralPath $pending.DriverJournal) { throw 'Windows driver recovery did not complete. The driver journal and both packages were preserved.' }
    }
    # Also handles a successful standalone recover-update followed by installer interruption.
    # It never rebinds devices merely because the outer transaction still exists.
    if (!$old.appOnly) {
        $previousReceipt = Read-AuralisRecoveryJson (Join-Path $recovery 'driver-receipt.json')
        $actualReceipt = Read-AuralisRecoveryJson $receiptPath
        Assert-AuralisRestoredDriverReceipt $actualReceipt $previousReceipt
        $rebootRequired = [bool]$actualReceipt.rebootRequired
        Write-AuralisUpdateJson $restoredReceiptPath $actualReceipt
    } elseif (Test-Path -LiteralPath $receiptPath) { throw 'An app-only recovery has an unexpected driver receipt. Existing devices and records were preserved.' }
    if (!$old.appOnly -and !$rebootRequired -and (Test-Path -LiteralPath (Join-Path $DataPath 'channel-names.json') -PathType Leaf)) {
        $nameState = Get-AuralisUpdateDriverState $HelperPath $receiptPath
        $rebootRequired = [bool]$nameState.rebootRequired
        if (!$rebootRequired -and $nameState.ready) { Restore-AuralisUpdateChannelNames $HelperPath $receiptPath }
        elseif (!$rebootRequired) { throw 'The restored driver is not ready. Saved channel names and update recovery records were retained; retry driver recovery after checking Windows Device Manager.' }
    }
    $transaction.state = 'driver-restored'; Write-AuralisUpdateJson $pending.TransactionPath $transaction
    $fallbackTrustPath = Join-Path $DataPath 'test-certificate-trust.update-recovery.json'
    $deltas = @(); $deltaPaths = @()
    foreach ($deltaPath in @((Join-Path $recovery 'test-certificate-delta.json'), $fallbackTrustPath)) {
        Assert-NoReparsePath $deltaPath
        if (Test-Path -LiteralPath $deltaPath) { $deltas += ,(Assert-AuralisTestTrustReceipt (Read-AuralisRecoveryJson $deltaPath)); $deltaPaths += $deltaPath }
    }
    if ($deltas.Count -gt 0) {
        $delta = $deltas[0]; $stores = @()
        foreach ($entry in $deltas) {
            if ($entry.certificateSha256 -cne $delta.certificateSha256 -or $entry.certificateThumbprint -cne $delta.certificateThumbprint) { throw 'Certificate recovery records disagree. All recovery records were preserved.' }
            $stores += @($entry.storesAdded)
        }
        if ($null -ne $old.testCertificateTrust) {
            $previousTrust = Assert-AuralisTestTrustReceipt $old.testCertificateTrust -ExpectedPin $delta.certificateSha256
            if ($previousTrust.certificateThumbprint -cne $delta.certificateThumbprint -or @($stores | Where-Object { @($previousTrust.storesAdded) -contains $_ }).Count -gt 0) { throw 'Certificate recovery would remove trust owned by the previous installation. Existing trust and recovery files were preserved.' }
        } else {
            $certificate = Read-AuralisTestCertificate (Join-Path $InstallPath 'driver') -ExpectedPin $delta.certificateSha256
            if ($certificate.CertificateThumbprint -cne $delta.certificateThumbprint) { throw 'Certificate recovery does not match the retained driver package.' }
        }
        $null = Remove-AuralisTestTrust (New-AuralisTestTrustReceipt $delta.certificateSha256 $delta.certificateThumbprint @($stores | Select-Object -Unique))
        foreach ($deltaPath in $deltaPaths) { Remove-Item -LiteralPath $deltaPath -Force }
    }
    Write-Output 'AURALIS_PROGRESS|recovery-complete|Restoring the previous application directory and installation records after verified driver recovery.'
    if (Test-Path -LiteralPath $backup -PathType Container) {
        if (Test-Path -LiteralPath $InstallPath) {
            if (Test-Path -LiteralPath $staging) { throw 'The recovery staging directory is already occupied. Existing directories were preserved.' }
            Move-Item -LiteralPath $InstallPath -Destination $staging
        }
        Move-Item -LiteralPath $backup -Destination $InstallPath
    }
    $transaction.state = 'files-restored'; Write-AuralisUpdateJson $pending.TransactionPath $transaction
    $manifest = $old | ConvertTo-Json -Depth 16 | ConvertFrom-Json
    $manifest | Add-Member -NotePropertyName rebootRequired -NotePropertyValue ($rebootRequired -or [bool]$old.rebootRequired) -Force
    foreach ($name in @('driverRecoveryPending', 'recoveryTransactionPath')) { if ($manifest.PSObject.Properties.Name -contains $name) { $manifest.PSObject.Properties.Remove($name) } }
    foreach ($name in @('test-certificate-trust.json')) {
        $snapshotPath = Join-Path $recovery $name; $destination = Join-Path $DataPath $name
        Assert-NoReparsePath $destination
        if (Test-Path -LiteralPath $snapshotPath -PathType Leaf) { [IO.File]::WriteAllBytes($destination, [IO.File]::ReadAllBytes($snapshotPath)) }
        elseif (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Force }
    }
    Write-AuralisUpdateJson (Join-Path $DataPath 'installation.json') $manifest
    Write-AuralisUpdateJson (Join-Path $InstallPath '.auralis-installation.json') $manifest
    $registration = Convert-AuralisRegistrationSnapshot (Read-AuralisRecoveryJson (Join-Path $recovery 'uninstall-registration.json'))
    Set-AuralisUninstallRegistrationSnapshot $old.installationId $InstallPath $registration
    if (Test-Path -LiteralPath $pending.DriverJournal) { throw 'A driver recovery journal appeared before final commit. Recovery directories were retained.' }
    Remove-Item -LiteralPath $pending.TransactionPath -Force
    foreach ($entry in @(@($staging, 'Auralis.UpdateStaging-'), @($recovery, 'Auralis.UpdateRecovery-'))) { try { Remove-AuralisUpdateDirectory $entry[0] $parent $entry[1] } catch { Write-Warning $_.Exception.Message } }
    if ($manifest.rebootRequired) { Write-Output 'AURALIS_PROGRESS|restart-required|Windows requires a restart to finish the recovered driver configuration.' }
    Write-Output 'AURALIS_PROGRESS|complete|The previous application and installation records were restored. User scenes and settings were preserved.'
}
# Driver status is compared with the complete owned receipt before any reload.
function Get-AuralisUpdateDriverState([string]$HelperPath, [string]$ReceiptPath) {
    $receipt = Get-Content -LiteralPath $ReceiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $expected = @($receipt.devices | ForEach-Object { [string]$_.instanceId })
    if ($expected.Count -ne ([int]$receipt.inputCount + [int]$receipt.outputCount) -or @($expected | Select-Object -Unique).Count -ne $expected.Count) { throw 'Invalid owned driver device list.' }
    $result = Invoke-AuralisDeviceInstall $HelperPath @('driver-status', '--receipt', $ReceiptPath)
    $state = $result.Output | ConvertFrom-Json
    if ($state.rebootRequired -isnot [bool] -or $state.allStarted -isnot [bool]) { throw 'Invalid driver status.' }
    $devices = @($state.devices)
    $actual = @($devices | ForEach-Object { [string]$_.instanceId })
    if ($actual.Count -ne $expected.Count -or @($actual | Select-Object -Unique).Count -ne $actual.Count -or @($actual | Where-Object { $expected -notcontains $_ }).Count) { throw 'Driver status does not match every owned device.' }
    $failed = @($devices | Where-Object { $_.present -ne $true -or $_.started -ne $true -or $_.problemCode -ne 0 -or $_.error })
    $state | Add-Member -NotePropertyName ready -NotePropertyValue ([bool]($state.allStarted -and !$failed.Count)) -Force
    return $state
}
function Wait-AuralisUpdateDriverReady([string]$HelperPath, [string]$ReceiptPath) {
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if ($attempt) { Start-Sleep -Milliseconds 500 }
        $state = Get-AuralisUpdateDriverState $HelperPath $ReceiptPath
        if ($state.rebootRequired -or $state.ready) { return $state }
    }
    $details = @($state.devices | Where-Object { $_.present -ne $true -or $_.started -ne $true -or $_.problemCode -ne 0 -or $_.error } | ForEach-Object { "$($_.instanceId) Code $($_.problemCode) $($_.error)" }) -join ', '
    throw "Auralis devices did not become ready. $details Names remain saved in channel-names.json; retry the installer or driver recovery after checking Windows Device Manager."
}
function Restore-AuralisUpdateChannelNames([string]$HelperPath, [string]$ReceiptPath) {
    $namesPath = Join-Path ([IO.Path]::GetDirectoryName($ReceiptPath)) 'channel-names.json'
    Assert-NoReparsePath $namesPath
    if (!(Test-Path -LiteralPath $namesPath -PathType Leaf)) { return }
    $result = Invoke-AuralisDeviceInstall $HelperPath @('restore-channel-names', '--receipt', $ReceiptPath)
    if ($result.Diagnostics) { Write-Output $result.Diagnostics }
    $names = $result.Output | ConvertFrom-Json
    if ($names.pending -isnot [bool] -or $names.pending -or $names.rebootRequired -ne $false) { throw 'Channel names remain pending. The saved names were retained; retry the installer or driver recovery after Windows is ready.' }
}
function Invoke-AuralisInPlaceUpdate {
    [CmdletBinding()]
    param([string]$InstallPath, [string]$PayloadRoot, [string]$DataPath, $PayloadMetadata, [int]$InputCount, [int]$OutputCount, [switch]$AppOnly, [switch]$TestSigned, [switch]$TrustTestCertificate, [switch]$NoShortcut, [switch]$ConfirmChannelChange, [int]$ExpectedInputCount, [int]$ExpectedOutputCount)
    $transactionPath = Join-Path $DataPath 'update-transaction.json'
    $receiptPath = Join-Path $DataPath 'driver-receipt.json'
    $driverJournal = $receiptPath + '.update-recovery.json'
    foreach ($path in @($transactionPath, $driverJournal, (Join-Path $DataPath 'test-certificate-trust.update-recovery.json'))) {
        Assert-NoReparsePath $path
        if (Test-Path -LiteralPath $path) {
            $locations = ''
            if ($path -eq $transactionPath) {
                try { $pending = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json; $locations = " State: $($pending.state). Installation: $($pending.installPath). Previous application: $($pending.backupPath). Recovery records: $($pending.recoveryPath)." } catch { $locations = ' The transaction record could not be read; preserve the installation and its sibling update backup folders.' }
            }
            throw "An earlier update has recovery information at $path.$locations Preserve these locations and resolve the recovery or completed-update cleanup before retrying."
        }
    }
    $old = Get-AuralisOwnedInstallation $InstallPath $DataPath
    $channelChange = $InputCount -ne $old.Manifest.inputCount -or $OutputCount -ne $old.Manifest.outputCount
    if ($channelChange -and (!$ConfirmChannelChange -or $ExpectedInputCount -ne $old.Manifest.inputCount -or $ExpectedOutputCount -ne $old.Manifest.outputCount)) { throw 'Changing driver channel counts requires confirmation of the exact previous input and output counts. No update was started.' }
    if (!$old.Manifest.appOnly -and $AppOnly) { throw 'Use a full driver package to update this existing full installation.' }
    $includesAsio = Test-Path -LiteralPath (Join-Path $PayloadRoot 'asio') -PathType Container
    if ($old.Manifest.includesAsio -and !$includesAsio) { throw 'This installation includes ASIO. Use an update package that also includes ASIO so existing DAW registrations remain valid.' }
    if ($old.Manifest.driverSigningMode -ne 'none' -and !$AppOnly -and $old.Manifest.driverSigningMode -cne $PayloadMetadata.driverSigningMode) { throw 'An in-place update must use the existing driver signing mode. Existing files and devices were preserved.' }
    if ($TestSigned -and !$TrustTestCertificate) { throw 'Explicit consent to the bundled test certificate is required before updating a test-signed driver.' }
    if ($null -ne $old.Trust -and $TestSigned -and $old.Trust.certificateSha256 -cne $PayloadMetadata.driverCertificateSha256) { throw 'This package uses a different test certificate. The existing certificate ownership and installation were preserved; use a package signed by the existing certificate.' }
    if ($PayloadMetadata.version -notmatch '^[0-9]+[.][0-9]+[.][0-9]+(?:-[0-9A-Za-z.-]+)?(?:[+][0-9A-Za-z.-]+)?$') { throw 'Invalid update package version.' }
    $shortcuts = Get-AuralisUpdateShortcuts $old.Manifest $InstallPath (!$NoShortcut)
    $parent = [IO.Directory]::GetParent($InstallPath).FullName
    $transactionId = [Guid]::NewGuid().ToString('N')
    $staging = Join-Path $parent ('Auralis.UpdateStaging-' + $transactionId)
    $backup = Join-Path $parent ('Auralis.UpdateBackup-' + $transactionId)
    $recovery = Join-Path $parent ('Auralis.UpdateRecovery-' + $transactionId)
    $manifestPath = Join-Path $DataPath 'installation.json'
    $trustPath = Join-Path $DataPath 'test-certificate-trust.json'
    $oldMoved = $false; $newMoved = $false; $driverSucceeded = $false; $driverAttempted = $false; $committed = $false; $dataTouched = $false
    $trustDelta = $null; $mergedTrust = $old.Trust; $createdShortcuts = New-Object 'System.Collections.Generic.List[string]'
    $restoredDriverReceiptBytes = $null; $rollbackRebootRequired = $false; $driverUpdateRequired = !$AppOnly
    $snapshots = [ordered]@{}
    try {
        Write-Output 'AURALIS_PROGRESS|copy|Preparing the new application without changing the existing installation.'
        Copy-AuralisUpdatePayload $PayloadRoot $staging ([bool]$AppOnly) $includesAsio
        [void](New-Item -ItemType Directory -Path $recovery); Set-InstallationDirectorySecurity $recovery
        foreach ($path in @($manifestPath, $receiptPath, $trustPath)) {
            Assert-NoReparsePath $path
            $snapshots[$path] = $(if (Test-Path -LiteralPath $path -PathType Leaf) { [IO.File]::ReadAllBytes($path) } else { $null })
            if ($null -ne $snapshots[$path]) { [IO.File]::WriteAllBytes((Join-Path $recovery ([IO.Path]::GetFileName($path))), $snapshots[$path]) }
        }
        Write-AuralisUpdateJson (Join-Path $recovery 'uninstall-registration.json') $old.Registration
        Write-Output 'AURALIS_PROGRESS|upgrade-stop|Requesting a normal shutdown of the existing Auralis application.'
        $null = Stop-AuralisForUpgrade -InstallPath $InstallPath
        if (!$old.Manifest.appOnly) {
            # Use the new helper against the old receipt so the first upgrade from
            # 1.2.0 also captures names edited directly in Windows.
            $newHelper = Join-Path $staging 'helper/Auralis.DeviceSetup.exe'
            $null = Invoke-AuralisDeviceInstall $newHelper @('capture-channel-names', '--receipt', $receiptPath)
            $beforeDriver = Get-AuralisUpdateDriverState $newHelper $receiptPath
            $driverUpdateRequired = $channelChange -or !$beforeDriver.ready -or !(Test-AuralisRecoveryTreeEqual (Join-Path $InstallPath 'driver') (Join-Path $staging 'driver'))
        }
        $transaction = [ordered]@{ schemaVersion = 1; installationId = $old.Manifest.installationId; state = 'prepared'; installPath = $InstallPath; backupPath = $backup; stagingPath = $staging; recoveryPath = $recovery; version = $PayloadMetadata.version; driverUpdateRequired = [bool]$driverUpdateRequired; startedAtUtc = [DateTime]::UtcNow.ToString('o') }
        Write-AuralisUpdateJson $transactionPath $transaction
        Write-Output 'AURALIS_PROGRESS|upgrade-backup|Preserving the old application and installation records before replacement.'
        Move-Item -LiteralPath $InstallPath -Destination $backup; $oldMoved = $true
        Move-Item -LiteralPath $staging -Destination $InstallPath; $newMoved = $true
        $transaction.state = 'files-replaced'; Write-AuralisUpdateJson $transactionPath $transaction
        $rebootRequired = $false
        if (!$AppOnly) {
            if ($TestSigned) {
                $certificate = Read-AuralisTestCertificate (Join-Path $InstallPath 'driver') -ExpectedPin $PayloadMetadata.driverCertificateSha256
                $trustDelta = Add-AuralisTestTrust $certificate -ExpectedPin $PayloadMetadata.driverCertificateSha256
                Write-AuralisUpdateJson (Join-Path $recovery 'test-certificate-delta.json') $trustDelta
                $stores = @($trustDelta.storesAdded)
                if ($null -ne $old.Trust) { $stores += @($old.Trust.storesAdded) }
                $mergedTrust = New-AuralisTestTrustReceipt $trustDelta.certificateSha256 $trustDelta.certificateThumbprint @($stores | Select-Object -Unique)
                $dataTouched = $true; Write-AuralisUpdateJson $trustPath $mergedTrust
            }
            $arguments = @('--inf', (Join-Path $InstallPath 'driver/AuralisCable.inf'), '--input-count', $InputCount, '--output-count', $OutputCount, '--receipt', $receiptPath)
            if (!$old.Manifest.appOnly) {
                $arguments = @('update') + $arguments + @('--previous-inf', (Join-Path $backup 'driver/AuralisCable.inf'))
                if ($channelChange) { $arguments += '--confirm-count-change' }
            } else { $arguments = @('install') + $arguments }
            if ($TestSigned) {
                $arguments += @('--test-signed', '--test-manifest', (Join-Path $InstallPath 'driver/test-signing.json'))
                if (!$old.Manifest.appOnly) { $arguments += @('--previous-test-manifest', (Join-Path $backup 'driver/test-signing.json')) }
            }
            $installedHelper = Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe'
            $hookRunner = Get-AuralisCustomRunner $InstallPath
            if ($hookRunner) { & $hookRunner -InstallPath $InstallPath -Phase before-install | Out-Host }
            if ($driverUpdateRequired) {
                Write-Output 'AURALIS_PROGRESS|upgrade-driver|Updating the selected owned virtual devices.'
                $driverAttempted = $true; $dataTouched = $true
                $result = Invoke-AuralisDeviceInstall $installedHelper $arguments
                if ($result.Output) { Write-Output $result.Output }; if ($result.Diagnostics) { Write-Output $result.Diagnostics }
                $driverSucceeded = $true
            } else {
                Write-Output 'AURALIS_PROGRESS|upgrade-driver|The signed driver package, channel counts and healthy devices are unchanged. Existing bindings were retained.'
            }
            $driverReceipt = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $state = Get-AuralisUpdateDriverState $installedHelper $receiptPath
            $rebootRequired = [bool]($state.rebootRequired -or ($driverAttempted -and $driverReceipt.rebootRequired))
            if (!$rebootRequired -and !$old.Manifest.appOnly) {
                # One readiness/recovery pass shares this round's before/after commands.
                # A forced PROPCHANGE on a healthy, in-use audio node can itself
                # require a reboot. Reopening the app reconnects its engine instead.
                Write-Output 'AURALIS_PROGRESS|upgrade-reload|Checking owned devices once, recovering only stopped devices before reconnecting the application audio engine.'
                $reload = Invoke-AuralisDeviceInstall $installedHelper @('reload-driver', '--receipt', $receiptPath, '--only-stopped')
                $reloadState = $reload.Output | ConvertFrom-Json
                if ($reloadState.rebootRequired -isnot [bool] -or $reloadState.allStarted -isnot [bool]) { throw 'Invalid driver reload status.' }
                Write-Output ('AURALIS_DRIVER_RELOAD|only-stopped|' + ($reloadState | ConvertTo-Json -Depth 8 -Compress))
                $rebootRequired = [bool]$reloadState.rebootRequired
            }
            if (!$rebootRequired) {
                $state = Wait-AuralisUpdateDriverReady $installedHelper $receiptPath
                $rebootRequired = [bool]$state.rebootRequired
            }
            if (!$rebootRequired) {
                Restore-AuralisUpdateChannelNames $installedHelper $receiptPath
                if ($hookRunner) {
                    # An unchanged receipt may retain a historical reboot flag.
                    # The current Windows status above governs this online round.
                    $hookReceipt = $driverReceipt | ConvertTo-Json -Depth 16 | ConvertFrom-Json
                    $hookReceipt.rebootRequired = $false
                    $rebootRequired = Complete-AuralisCustomInstall $InstallPath $hookRunner $receiptPath $hookReceipt
                }
            }
            $driverReceipt = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        foreach ($path in @($shortcuts)) { if (!(Test-Path -LiteralPath $path)) { $createdShortcuts.Add($path); New-AuralisUpdateShortcut $path $InstallPath } }
        $manifest = $old.Manifest | ConvertTo-Json -Depth 16 | ConvertFrom-Json
        $previousVersion = if ($old.Manifest.PSObject.Properties.Name -contains 'version') { [string]$old.Manifest.version } else { [string]$old.Registration.Values['DisplayVersion'] }
        foreach ($entry in @{ version = [string]$PayloadMetadata.version; upgradedFromVersion = $previousVersion; lastUpdatedAtUtc = [DateTime]::UtcNow.ToString('o'); inputCount = $InputCount; outputCount = $OutputCount; appOnly = [bool]$AppOnly; includesAsio = $includesAsio; driverReceiptPath = $(if ($AppOnly) { $null } else { $receiptPath }); driverSigningMode = [string]$PayloadMetadata.driverSigningMode; testCertificateTrust = $mergedTrust; rebootRequired = $rebootRequired; shortcuts = @($shortcuts); selfContained = (Test-Path -LiteralPath (Join-Path $InstallPath 'app/coreclr.dll')) }.GetEnumerator()) { $manifest | Add-Member -NotePropertyName $entry.Key -NotePropertyValue $entry.Value -Force }
        if ($channelChange) {
            $manifest | Add-Member -NotePropertyName channelConfigurationChangedAtUtc -NotePropertyValue ([DateTime]::UtcNow.ToString("o")) -Force
            $manifest | Add-Member -NotePropertyName allowChannelReduction -NotePropertyValue $true -Force
        }
        $size = (Get-ChildItem -LiteralPath $InstallPath -Recurse -File | Measure-Object Length -Sum).Sum
        $values = Get-UninstallRegistrationValues $manifest.installationId $InstallPath $PayloadMetadata.version ([int][Math]::Min([int]::MaxValue, [Math]::Ceiling($size / 1024.0)))
        $newRegistration = [pscustomobject]@{ Values = $values; Kinds = [ordered]@{} }
        foreach ($name in $values.Keys) { $newRegistration.Kinds[$name] = $(if ($name -in @('EstimatedSize', 'NoModify', 'NoRepair')) { 'DWord' } else { 'String' }) }
        $dataTouched = $true
        Write-AuralisUpdateJson (Join-Path $InstallPath '.auralis-installation.json') $manifest
        Write-AuralisUpdateJson $manifestPath $manifest
        Set-AuralisUninstallRegistrationSnapshot $manifest.installationId $InstallPath $newRegistration
        if (!$AppOnly) { Write-AuralisUpdateJson (Join-Path $recovery 'target-driver-receipt.json') $driverReceipt }
        # A durable commit intent proves the target records were written before
        # complete-update removes its inner journal. Recovery can finish either
        # side of that interruption without mistaking a new receipt for the old one.
        $transaction.state = 'commit-ready'; Write-AuralisUpdateJson $transactionPath $transaction
        if ($driverAttempted -and !$old.Manifest.appOnly) { $null = Invoke-AuralisDeviceInstall (Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe') @('complete-update', '--receipt', $receiptPath) }
        $committed = $true
        try { $transaction.state = 'committed'; Write-AuralisUpdateJson $transactionPath $transaction; Remove-Item -LiteralPath $transactionPath -Force } catch { Write-Warning ("The update completed; cleanup could not remove {0}: {1}. Recovery backups were retained at {2} and {3}." -f $transactionPath, $_.Exception.Message, $backup, $recovery) }
        if (!(Test-Path -LiteralPath $transactionPath)) { foreach ($owned in @(@($backup, 'Auralis.UpdateBackup-'), @($recovery, 'Auralis.UpdateRecovery-'))) { try { Remove-AuralisUpdateDirectory $owned[0] $parent $owned[1] } catch { Write-Warning ("The update completed; an old backup was retained at {0}: {1}" -f $owned[0], $_.Exception.Message) } } }
        if ($rebootRequired) { Write-Output 'AURALIS_PROGRESS|restart-required|Windows requires a restart before the updated devices can be used.' }
        Write-Output 'AURALIS_PROGRESS|complete|Update completed. Existing scenes, settings and installation identity were preserved.'
    } catch {
        $original = $_; $rollbackErrors = New-Object 'System.Collections.Generic.List[string]'
        if ($committed) { throw "The update completed but cleanup needs attention: $($original.Exception.Message). Existing backups were retained at $backup and $recovery." }
        # Once rollback starts, target metadata can no longer be used as proof
        # of a pending commit. Persist the rollback direction before touching
        # the driver so interruption always exposes the correct recovery action.
        if (Test-Path -LiteralPath $transactionPath) {
            try {
                $rollbackTransaction = Read-AuralisRecoveryJson $transactionPath
                if ($rollbackTransaction.state -ceq 'commit-ready' -and !(Test-Path -LiteralPath $driverJournal)) { throw 'The target update records are committed and the driver journal is complete. Choose completed-update cleanup; no rollback was started.' }
                if ($rollbackTransaction.state -ceq 'commit-ready') { $rollbackTransaction.state = 'files-replaced'; Write-AuralisUpdateJson $transactionPath $rollbackTransaction }
            } catch { throw "The update could not persist its rollback direction. No driver rollback was started. Preserve $InstallPath, $backup and $recovery. Original error: $($original.Exception.Message). Recovery record error: $($_.Exception.Message)" }
        }
        Write-Output 'AURALIS_PROGRESS|upgrade-rollback|Restoring the previous application and installation records.'
        if ($null -eq $trustDelta -and $original.Exception.Data.Contains('TestTrustReceipt')) { $trustDelta = $original.Exception.Data['TestTrustReceipt'] }
        if ($null -ne $trustDelta) {
            try { Write-AuralisUpdateJson (Join-Path $recovery 'test-certificate-delta.json') $trustDelta } catch {
                try { Write-AuralisUpdateJson (Join-Path $DataPath 'test-certificate-trust.update-recovery.json') $trustDelta } catch { $rollbackErrors.Add('The new certificate ownership receipt could not be persisted: ' + ($trustDelta | ConvertTo-Json -Compress -Depth 8)) }
            }
        }
        if (Test-Path -LiteralPath $driverJournal -PathType Leaf) {
            try {
                $arguments = @('recover-update', '--receipt', $receiptPath)
                if ($TestSigned) { $arguments += @('--test-signed', '--test-manifest', (Join-Path $InstallPath 'driver/test-signing.json'), '--previous-test-manifest', (Join-Path $backup 'driver/test-signing.json')) }
                $null = Invoke-AuralisDeviceInstall (Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe') $arguments
                if (Test-Path -LiteralPath $driverJournal) { throw 'The driver recovery journal still exists after recovery.' }
            } catch { $rollbackErrors.Add($_.Exception.Message) }
        } elseif ($driverSucceeded -and !$old.Manifest.appOnly) { $rollbackErrors.Add('The driver update succeeded but its recovery journal is missing; automatic driver rollback could not be verified.') }
        elseif ($driverAttempted -and $old.Manifest.appOnly -and (Test-Path -LiteralPath $receiptPath)) {
            try {
                $removal = Invoke-AuralisDeviceInstall (Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe') @('remove', '--receipt', $receiptPath)
                if ($removal.Output) {
                    $removalStatus = $removal.Output | ConvertFrom-Json
                    if ($removalStatus.PSObject.Properties.Name -contains 'rebootRequired') { $rollbackRebootRequired = [bool]$removalStatus.rebootRequired }
                }
            } catch { $rollbackErrors.Add($_.Exception.Message) }
        }
        if ($rollbackErrors.Count -eq 0 -and $driverAttempted -and !$old.Manifest.appOnly) {
            try {
                $restored = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($restored.inputCount -ne $old.Manifest.inputCount -or $restored.outputCount -ne $old.Manifest.outputCount) { throw 'The restored driver receipt does not match the previous channel limits.' }
                $restoredDriverReceiptBytes = [IO.File]::ReadAllBytes($receiptPath)
                $rollbackRebootRequired = [bool]$restored.rebootRequired
            } catch { $rollbackErrors.Add($_.Exception.Message) }
        }
        if ($rollbackErrors.Count -eq 0 -and $newMoved -and !$old.Manifest.appOnly -and !$rollbackRebootRequired -and (Test-Path -LiteralPath (Join-Path $DataPath 'channel-names.json') -PathType Leaf)) {
            try {
                $restoredState = Get-AuralisUpdateDriverState (Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe') $receiptPath
                $rollbackRebootRequired = [bool]$restoredState.rebootRequired
                if ($rollbackRebootRequired -and !$driverAttempted) { $restoredDriverReceiptBytes = [IO.File]::ReadAllBytes($receiptPath) }
                if (!$rollbackRebootRequired -and $restoredState.ready) { Restore-AuralisUpdateChannelNames (Join-Path $InstallPath 'helper/Auralis.DeviceSetup.exe') $receiptPath }
                elseif (!$rollbackRebootRequired) { throw 'The owned driver is not ready after the failed update or reload. Saved channel names and recovery records were retained; retry driver recovery.' }
            } catch { $rollbackErrors.Add($_.Exception.Message) }
        }
        if ($rollbackErrors.Count -eq 0) {
            if ($null -ne $trustDelta) { try { $null = Remove-AuralisTestTrust $trustDelta } catch { $rollbackErrors.Add($_.Exception.Message) } }
        }
        if ($rollbackErrors.Count -eq 0) {
            try {
                foreach ($path in $createdShortcuts) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force } }
                if ($newMoved) { Move-Item -LiteralPath $InstallPath -Destination $staging; $newMoved = $false }
                if ($oldMoved) { Move-Item -LiteralPath $backup -Destination $InstallPath; $oldMoved = $false }
                if ($dataTouched) {
                    foreach ($path in $snapshots.Keys) {
                        if ($path -eq $receiptPath -and $null -ne $restoredDriverReceiptBytes) { [IO.File]::WriteAllBytes($path, $restoredDriverReceiptBytes) }
                        elseif ($null -eq $snapshots[$path]) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force } } else { [IO.File]::WriteAllBytes($path, $snapshots[$path]) }
                    }
                    Set-AuralisUninstallRegistrationSnapshot $old.Manifest.installationId $InstallPath $old.Registration
                    if ($rollbackRebootRequired) {
                        $restoredManifest = $old.Manifest | ConvertTo-Json -Depth 16 | ConvertFrom-Json
                        $restoredManifest | Add-Member -NotePropertyName rebootRequired -NotePropertyValue $true -Force
                        Write-AuralisUpdateJson $manifestPath $restoredManifest
                        Write-AuralisUpdateJson (Join-Path $InstallPath '.auralis-installation.json') $restoredManifest
                    }
                }
                $trustRecovery = Join-Path $DataPath 'test-certificate-trust.update-recovery.json'
                if (Test-Path -LiteralPath $trustRecovery -PathType Leaf) { Remove-Item -LiteralPath $trustRecovery -Force }
                if (Test-Path -LiteralPath $transactionPath) { Remove-Item -LiteralPath $transactionPath -Force }
                Remove-AuralisUpdateDirectory $staging $parent 'Auralis.UpdateStaging-'
                Remove-AuralisUpdateDirectory $recovery $parent 'Auralis.UpdateRecovery-'
            } catch { $rollbackErrors.Add($_.Exception.Message) }
        }
        if ($rollbackErrors.Count -gt 0) { throw "$($original.Exception.Message) Update recovery needs attention: $($rollbackErrors -join '; '). Both driver packages and recovery records were retained. Target: $InstallPath. Previous application: $backup. Recovery records: $recovery. Driver journal: $driverJournal. Do not delete these folders." }
        $restartMessage = if ($rollbackRebootRequired) { ' Windows requires a restart to finish restoring the previous driver. Restart Windows before opening Auralis.' } else { '' }
        throw "$($original.Exception.Message) The previous application and installation records were restored; user scenes and settings were preserved.$restartMessage"
    }
}
