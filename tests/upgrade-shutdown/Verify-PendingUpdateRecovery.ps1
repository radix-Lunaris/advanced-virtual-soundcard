[CmdletBinding()]
param([string]$OutputPath = 'artifacts/pending-update-recovery-independent.json')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$runRoot = Join-Path $repository ('artifacts/pending-recovery-independent-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runRoot)
$results = New-Object 'System.Collections.Generic.List[object]'
$tokens = $null; $parseErrors = $null
$installerAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repository 'scripts/Install-Auralis.ps1'), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
foreach ($name in @('Assert-NoReparsePath', 'Assert-UninstallRegistrationOwnership', 'Get-UninstallRegistrationValues', 'Quote-Argument')) {
    $definition = $installerAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true)
    if ($null -eq $definition) { throw ('Missing production function ' + $name) }
    . ([ScriptBlock]::Create($definition.Extent.Text))
}
. (Join-Path $repository 'scripts/TestCertificate.ps1')
. (Join-Path $repository 'scripts/Auralis.Update.ps1')
$productionWriteJson = (Get-Item -LiteralPath 'Function:\Write-AuralisUpdateJson').ScriptBlock
function Put([string]$Path, [string]$Text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false)))
}
function Json([string]$Path, $Value) { Put $Path ($Value | ConvertTo-Json -Depth 16) }
function Read-Json([string]$Path) { Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json }
function Tree([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { return '<missing>' }
    return (@(Get-ChildItem -LiteralPath $Path -File -Recurse -Force | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($Path.Length) + '=' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join [Environment]::NewLine)
}
function Hash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Copy-Map($Value) { $copy = [ordered]@{}; foreach ($key in $Value.Keys) { $copy[$key] = $Value[$key] }; return $copy }
function Record([string]$Name, [bool]$Passed, $Details = $null) { $results.Add([pscustomobject]@{ scenario = $script:case; name = $Name; passed = $Passed; details = $Details }) }
function FailOnce([string]$Point) { if ($script:fault -ceq $Point -and !$script:fired) { $script:fired = $true; throw ('Injected ' + $Point) } }

# Real NTFS files, copy/rename, JSON production code, ownership validation and
# cleanup run unchanged. Only external machine boundaries are substituted.
function Get-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath) {
    Assert-UninstallRegistrationOwnership $script:registration.Values['AuralisInstallationId'] $script:registration.Values['InstallLocation'] $InstallationId $InstallPath
    return [pscustomobject]@{ Values = (Copy-Map $script:registration.Values); Kinds = (Copy-Map $script:registration.Kinds) }
}
function Set-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath, $Snapshot) {
    Assert-UninstallRegistrationOwnership $script:registration.Values['AuralisInstallationId'] $script:registration.Values['InstallLocation'] $InstallationId $InstallPath
    $script:registration = [pscustomobject]@{ Values = (Copy-Map $Snapshot.Values); Kinds = (Copy-Map $Snapshot.Kinds) }
}
function Stop-AuralisForUpgrade([string]$InstallPath) { $script:stops++ }
function Remove-AuralisTestTrust($Receipt) {
    $script:trustRemovals++; $script:removedTrust = $Receipt
    if ($script:trustFailure) { throw 'Injected certificate-store removal failure' }
    return $true
}
function Read-AuralisTestCertificate([string]$DriverDirectory, [string]$ExpectedPin) {
    $script:certificateReads++
    if ($ExpectedPin -cne $script:certificatePin) { throw 'Fixture package pin mismatch' }
    return [pscustomobject]@{ CertificateSha256 = $script:certificatePin; CertificateThumbprint = $script:certificateThumbprint }
}
function Move-Item {
    [CmdletBinding()] param([string]$LiteralPath, [string]$Destination, [switch]$Force)
    if ($LiteralPath -ceq (Join-Path $script:recovery 'restore-app') -and $Destination -ceq (Join-Path $script:target 'app')) { FailOnce 'second-app-move' }
    if ($LiteralPath -ceq $script:backup -and $Destination -ceq $script:target) { FailOnce 'second-root-move' }
    Microsoft.PowerShell.Management\Move-Item @PSBoundParameters
}
function Write-AuralisUpdateJson([string]$Path, $Value) {
    & $script:productionWriteJson $Path $Value
    if ($Path -ceq $script:transactionPath -and $Value.state -ceq 'files-restored') { FailOnce 'after-files-restored' }
}
function Invoke-AuralisDeviceInstall([string]$FilePath, [string[]]$Arguments) {
    $script:driverCalls.Add([pscustomobject]@{ helper = $FilePath; arguments = $Arguments })
    if ($script:helperMode -ceq 'fail') { throw 'Injected Windows Code 52 recovery failure' }
    if ($Arguments[0] -ceq 'complete-update') {
        if ($script:helperMode -cne 'keep-journal') { Microsoft.PowerShell.Management\Remove-Item -LiteralPath $script:journalPath -Force }
        return [pscustomobject]@{ Output = '{"completed":true}'; Diagnostics = ''; ExitCode = 0 }
    }
    if ($Arguments[0] -cne 'recover-update') { throw ('Unexpected real-driver operation in fixture: ' + $Arguments[0]) }
    if ($script:helperMode -cne 'keep-journal') {
        $receipt = Read-Json (Join-Path $script:recovery 'driver-receipt.json')
        $receipt.rebootRequired = $true
        Json $script:receiptPath $receipt
        Microsoft.PowerShell.Management\Remove-Item -LiteralPath $script:journalPath -Force
    }
    return [pscustomobject]@{ Output = '{"recovered":true,"rebootRequired":true}'; Diagnostics = ''; ExitCode = 0 }
}

function New-Fixture([string]$Name, [bool]$WithDriverJournal = $true) {
    $script:case = $Name; $script:fault = ''; $script:fired = $false; $script:stops = 0; $script:trustRemovals = 0; $script:helperMode = 'success'
    $script:trustFailure = $false; $script:removedTrust = $null; $script:certificateReads = 0
    $script:certificatePin = ('A' * 64); $script:certificateThumbprint = ('B' * 40)
    $script:driverCalls = New-Object 'System.Collections.Generic.List[object]'
    $script:fixture = Join-Path $runRoot $Name
    $script:target = Join-Path $script:fixture 'Auralis'
    $suffix = [Guid]::NewGuid().ToString('N')
    $script:backup = Join-Path $script:fixture ('Auralis.UpdateBackup-' + $suffix)
    $script:staging = Join-Path $script:fixture ('Auralis.UpdateStaging-' + $suffix)
    $script:recovery = Join-Path $script:fixture ('Auralis.UpdateRecovery-' + $suffix)
    $script:data = Join-Path $script:fixture 'ProgramData'
    $script:profile = Join-Path $script:fixture 'LocalAppData/profile.json'
    $script:transactionPath = Join-Path $script:data 'update-transaction.json'
    $script:receiptPath = Join-Path $script:data 'driver-receipt.json'
    $script:journalPath = $script:receiptPath + '.update-recovery.json'
    foreach ($root in @($script:target, $script:backup)) {
        $version = if ($root -ceq $script:target) { 'new 0.3.4' } else { 'old 0.3.3' }
        foreach ($relative in @('app/Auralis.exe', 'app/Auralis.Core.dll', 'asio/AuralisAsio.dll', 'driver/AuralisCable.inf', 'driver/AuralisCable.sys', 'helper/Auralis.DeviceSetup.exe', 'scripts/Auralis.Update.ps1')) { Put (Join-Path $root $relative) ($version + ' exact bytes ' + $relative) }
    }
    Put $script:profile '{"scene":"user-owned","masterRate":48000,"gainDb":-11.25,"exclusiveA1":true}'
    $script:id = [Guid]::NewGuid().ToString()
    $manifest = [ordered]@{ schemaVersion = 1; installationId = $script:id; installedAtUtc = '2026-12-30T00:00:00Z'; installPath = $script:target; inputCount = 3; outputCount = 3; appOnly = $false; includesAsio = $true; driverReceiptPath = $script:receiptPath; driverSigningMode = 'trusted'; testCertificateTrust = $null; shortcuts = @(); version = '0.3.3'; asioRegisteredAutomatically = $false; rebootRequired = $false }
    Json (Join-Path $script:data 'installation.json') $manifest
    Json (Join-Path $script:backup '.auralis-installation.json') $manifest
    Json (Join-Path $script:recovery 'installation.json') $manifest
    $devices = @()
    foreach ($role in @('Input', 'Bus')) { foreach ($index in 1..3) { $devices += [ordered]@{ instanceId = ('ROOT\AuralisCable\' + $role + $index.ToString('00')); hardwareId = ('ROOT\AuralisCable_' + $role + $index.ToString('00')); role = $role.ToLowerInvariant(); index = $index; friendlyName = $role + ' ' + $index } } }
    $receipt = [ordered]@{ schemaVersion = 1; hardwareId = 'ROOT\AuralisCable'; installedAtUtc = '2026-12-30T00:00:00Z'; driverInfPath = (Join-Path $script:target 'driver/AuralisCable.inf'); inputCount = 3; outputCount = 3; rebootRequired = $false; transactionState = 'complete'; devices = $devices }
    Json (Join-Path $script:recovery 'driver-receipt.json') $receipt
    $receipt.rebootRequired = !$WithDriverJournal
    Json $script:receiptPath $receipt
    if ($WithDriverJournal) { Json $script:journalPath ([ordered]@{ schemaVersion = 1; state = 'recovery-required'; previousReceipt = $receipt; newInfPath = (Join-Path $script:target 'driver/AuralisCable.inf'); previousInfPath = (Join-Path $script:backup 'driver/AuralisCable.inf'); rebootRequired = $true; errors = @('Code 52') }) }
    $transaction = [ordered]@{ schemaVersion = 1; installationId = $script:id; state = 'files-replaced'; installPath = $script:target; backupPath = $script:backup; stagingPath = $script:staging; recoveryPath = $script:recovery; version = '0.3.4'; startedAtUtc = '2026-12-30T08:33:28Z' }
    Json $script:transactionPath $transaction
    $values = Get-UninstallRegistrationValues $script:id $script:target '0.3.3' 123
    $script:registration = [pscustomobject]@{ Values = $values; Kinds = [ordered]@{} }
    foreach ($key in $values.Keys) { $script:registration.Kinds[$key] = $(if ($key -in @('EstimatedSize', 'NoModify', 'NoRepair')) { 'DWord' } else { 'String' }) }
    Json (Join-Path $script:recovery 'uninstall-registration.json') $script:registration
    $script:oldBackup = Tree $script:backup; $script:newTarget = Tree $script:target
    $script:oldApp = Tree (Join-Path $script:backup 'app'); $script:oldAsio = Tree (Join-Path $script:backup 'asio')
    $script:oldProfile = Hash $script:profile
    $script:oldReceipt = Hash $script:receiptPath
    $script:oldRegistry = $script:registration | ConvertTo-Json -Depth 8 -Compress
    $script:oldTargetDriver = Tree (Join-Path $script:target 'driver'); $script:oldBackupDriver = Tree (Join-Path $script:backup 'driver')
}
function Recover([string]$Action) {
    $script:errorText = ''; $script:progress = @()
    try { $script:progress = @(Invoke-AuralisPendingUpdateRecovery -InstallPath $script:target -DataPath $script:data -Action $Action -HelperPath (Join-Path $script:fixture 'FakeHelper.exe')) }
    catch { $script:errorText = $_.Exception.Message }
}
function Set-CommitReady {
    $transaction = Read-Json $script:transactionPath; $transaction.state = 'commit-ready'; Json $script:transactionPath $transaction
    $manifest = Read-Json (Join-Path $script:data 'installation.json'); $manifest.version = '0.3.4'; $manifest.rebootRequired = $true
    Json (Join-Path $script:data 'installation.json') $manifest
    Json (Join-Path $script:target '.auralis-installation.json') $manifest
    $script:registration.Values['DisplayVersion'] = '0.3.4'
    $receipt = Read-Json $script:receiptPath; $receipt.installedAtUtc = '2026-12-30T08:33:30Z'; $receipt.rebootRequired = $true
    Json $script:receiptPath $receipt
    Json (Join-Path $script:recovery 'target-driver-receipt.json') $receipt
}
function Write-TrustDelta([string]$Path, [string[]]$Stores, [string]$Thumbprint = $script:certificateThumbprint) {
    Json $Path (New-AuralisTestTrustReceipt $script:certificatePin $Thumbprint $Stores)
}
function Check-Profile { Record 'user profile stays byte for byte unchanged' ((Hash $script:profile) -ceq $script:oldProfile) }
function Check-DriverPackages {
    Record 'new driver package kept at the journal absolute path' ((Tree (Join-Path $script:target 'driver')) -ceq $script:oldTargetDriver)
    Record 'previous driver package kept at the journal absolute path' ((Tree (Join-Path $script:backup 'driver')) -ceq $script:oldBackupDriver)
}
function Check-Completed {
    Record 'pending recovery completed successfully' (!$script:errorText) $script:errorText
    Record 'previous application exact bytes restored' ((Tree (Join-Path $script:target 'app')) -ceq $script:oldApp)
    Record 'previous ASIO component exact bytes restored' ((Tree (Join-Path $script:target 'asio')) -ceq $script:oldAsio)
    $receipt = Read-Json $script:receiptPath
    $manifest = Read-Json (Join-Path $script:data 'installation.json')
    $marker = Read-Json (Join-Path $script:target '.auralis-installation.json')
    Record 'actual recovered receipt retains reboot=true and all six identities' ($receipt.rebootRequired -eq $true -and @($receipt.devices).Count -eq 6)
    Record 'restored marker and manifest agree with old identity and reboot=true' ($marker.installationId -ceq $script:id -and $marker.rebootRequired -eq $true -and ($marker | ConvertTo-Json -Depth 16 -Compress) -ceq ($manifest | ConvertTo-Json -Depth 16 -Compress))
    Record 'old uninstall registration values and types restored' (($script:registration | ConvertTo-Json -Depth 8 -Compress) -ceq $script:oldRegistry)
    Record 'durable journals and recovery directories removed only after completion' (!(Test-Path -LiteralPath $script:transactionPath) -and !(Test-Path -LiteralPath $script:journalPath) -and !(Test-Path -LiteralPath $script:backup) -and !(Test-Path -LiteralPath $script:staging) -and !(Test-Path -LiteralPath $script:recovery))
    Record 'restart requirement visible in progress result' (($script:progress -join '|').Contains('restart-required'))
    Check-Profile
}

New-Fixture 'already-recovered-driver-outer-files-replaced' $false
$actualReceiptHash = Hash $script:receiptPath
Recover 'recover-driver'
Check-Completed
Record 'standalone helper recovery is not repeated' ($script:driverCalls.Count -eq 0)
Record 'actual recovered receipt exact bytes retained' ((Hash $script:receiptPath) -ceq $actualReceiptHash)

New-Fixture 'restore-app-repeat-driver-failure-then-success'
$driverJournalHash = Hash $script:journalPath
Recover 'restore-application'
Record 'application-only restoration succeeds' (!$script:errorText) $script:errorText
Record 'application-only restoration restores old app and ASIO' ((Tree (Join-Path $script:target 'app')) -ceq $script:oldApp -and (Tree (Join-Path $script:target 'asio')) -ceq $script:oldAsio)
Record 'application-only restoration sets pending marker and transaction state' ((Read-Json $script:transactionPath).state -ceq 'application-restored-driver-pending' -and (Read-Json (Join-Path $script:target '.auralis-installation.json')).driverRecoveryPending -eq $true)
Record 'application-only restoration does not call helper or alter receipt' ($script:driverCalls.Count -eq 0 -and (Hash $script:receiptPath) -ceq $script:oldReceipt)
Record 'application-only restoration keeps driver journal unchanged' ((Hash $script:journalPath) -ceq $driverJournalHash)
Check-DriverPackages
$restoredTree = Tree $script:target
Recover 'restore-application'
Record 'repeated application restoration is idempotent' (!$script:errorText -and (Tree $script:target) -ceq $restoredTree) $script:errorText
$script:helperMode = 'fail'
Recover 'recover-driver'
Record 'driver recovery failure surfaces original reason' ($script:errorText.Contains('Code 52')) $script:errorText
Record 'driver recovery failure preserves all journals and recovery directories' ((Test-Path -LiteralPath $script:journalPath) -and (Test-Path -LiteralPath $script:transactionPath) -and (Test-Path -LiteralPath $script:backup) -and (Test-Path -LiteralPath $script:recovery))
Record 'driver recovery failure preserves restored app and full backup' ((Tree $script:target) -ceq $restoredTree -and (Tree $script:backup) -ceq $script:oldBackup)
Check-DriverPackages
Check-Profile
$script:helperMode = 'success'
Recover 'recover-driver'
Check-Completed
Record 'failed then successful helper operations both use recover-update only' ($script:driverCalls.Count -eq 2 -and @($script:driverCalls | Where-Object { $_.arguments[0] -cne 'recover-update' }).Count -eq 0)

New-Fixture 'restore-app-second-move-interruption'
$script:fault = 'second-app-move'
Recover 'restore-application'
Record 'second application move failure is observable' ($script:fired -and $script:errorText.Contains('second-app-move')) $script:errorText
Record 'interrupted application replacement retains new and prepared old apps' ((Test-Path -LiteralPath (Join-Path $script:recovery 'new-app/Auralis.exe')) -and (Test-Path -LiteralPath (Join-Path $script:recovery 'restore-app/Auralis.exe')) -and !(Test-Path -LiteralPath (Join-Path $script:target 'app')))
Check-DriverPackages
Recover 'restore-application'
Record 'application restoration resumes from between the two moves' (!$script:errorText -and (Tree (Join-Path $script:target 'app')) -ceq $script:oldApp) $script:errorText
Record 'application interruption never calls driver helper' ($script:driverCalls.Count -eq 0)
Check-Profile

foreach ($faultCase in @('second-root-move', 'after-files-restored')) {
    New-Fixture $faultCase $false
    $script:fault = $faultCase
    Recover 'recover-driver'
    Record 'interruption point is reached and surfaced' ($script:fired -and $script:errorText.Contains($faultCase)) $script:errorText
    Record 'outer journal and recovery snapshot survive interrupted finalization' ((Test-Path -LiteralPath $script:transactionPath) -and (Test-Path -LiteralPath (Join-Path $script:recovery 'driver-receipt.json')))
    Recover 'recover-driver'
    Check-Completed
    Record 'resuming finalization never repeats standalone driver recovery' ($script:driverCalls.Count -eq 0)
}

New-Fixture 'helper-success-with-journal-still-present'
$script:helperMode = 'keep-journal'
Recover 'recover-driver'
Record 'helper success cannot mask a retained driver journal' ($script:errorText.Contains('journal') -and $script:errorText.Contains('preserved')) $script:errorText
Record 'unverified helper result leaves original directories and journal intact' ((Tree $script:target) -ceq $script:newTarget -and (Tree $script:backup) -ceq $script:oldBackup -and (Test-Path -LiteralPath $script:journalPath))
Check-Profile

New-Fixture 'missing-journal-new-receipt-not-proven-restored' $false
$differentReceipt = Read-Json $script:receiptPath
$differentReceipt.installedAtUtc = '2026-12-30T08:33:30Z'
Json $script:receiptPath $differentReceipt
Recover 'recover-driver'
Record 'missing journal does not prove driver restoration with same endpoint counts' ($script:errorText.Contains('installedAtUtc')) $script:errorText
Record 'unproven receipt retains both packages and outer journal' ((Tree $script:target) -ceq $script:newTarget -and (Tree $script:backup) -ceq $script:oldBackup -and (Test-Path -LiteralPath $script:transactionPath))
Record 'unproven receipt does not invoke a guessed driver rebind' ($script:driverCalls.Count -eq 0)
Check-Profile

New-Fixture 'cleanup-uncommitted-refused'
Recover 'cleanup-committed'
Record 'cleanup rejects uncommitted driver recovery' ($script:errorText.Contains('Only a fully committed')) $script:errorText
Record 'refused cleanup leaves all application and recovery bytes intact' ((Tree $script:target) -ceq $script:newTarget -and (Tree $script:backup) -ceq $script:oldBackup -and (Test-Path -LiteralPath $script:journalPath))
Check-Profile

New-Fixture 'same-instant-driver-receipt-offset-normalized' $false
$savedReceipt = Read-Json (Join-Path $script:recovery 'driver-receipt.json')
$savedReceipt.installedAtUtc = '2026-12-30T08:00:00+08:00'
Json (Join-Path $script:recovery 'driver-receipt.json') $savedReceipt
$actualReceipt = Read-Json $script:receiptPath
$actualReceipt.installedAtUtc = '2026-12-30T00:00:00+00:00'
Json $script:receiptPath $actualReceipt
$actualReceiptHash = Hash $script:receiptPath
Recover 'recover-driver'
Check-Completed
Record 'same UTC instant with different source offsets permits recovery' (!$script:errorText -and $script:driverCalls.Count -eq 0) $script:errorText
Record 'offset-equivalent recovery preserves actual receipt bytes' ((Hash $script:receiptPath) -ceq $actualReceiptHash)

New-Fixture 'driver-receipt-timestamp-one-second-different' $false
$savedReceipt = Read-Json (Join-Path $script:recovery 'driver-receipt.json')
$savedReceipt.installedAtUtc = '2026-12-30T08:00:00+08:00'
Json (Join-Path $script:recovery 'driver-receipt.json') $savedReceipt
$actualReceipt = Read-Json $script:receiptPath
$actualReceipt.installedAtUtc = '2026-12-30T00:00:01+00:00'
Json $script:receiptPath $actualReceipt
$preTimestampTarget = Tree $script:target; $preTimestampData = Tree $script:data
Recover 'recover-driver'
Record 'a one-second difference fails old-receipt proof' ($script:errorText.Contains('installedAtUtc') -and $script:driverCalls.Count -eq 0) $script:errorText
Record 'timestamp proof failure preserves target backup and all records' ((Tree $script:target) -ceq $preTimestampTarget -and (Tree $script:data) -ceq $preTimestampData -and (Tree $script:backup) -ceq $script:oldBackup)
Check-Profile

New-Fixture 'cleanup-committed-with-driver-journal-refused'
$committed = Read-Json $script:transactionPath
$committed.state = 'committed'
Json $script:transactionPath $committed
$committedManifest = Read-Json (Join-Path $script:data 'installation.json')
$committedManifest.version = '0.3.4'
Json (Join-Path $script:data 'installation.json') $committedManifest
Json (Join-Path $script:target '.auralis-installation.json') $committedManifest
$script:registration.Values['DisplayVersion'] = '0.3.4'
$preCleanupTarget = Tree $script:target; $preCleanupData = Tree $script:data
Recover 'cleanup-committed'
Record 'committed state cannot authorize cleanup while a driver journal exists' ($script:errorText.Contains('Only a fully committed')) $script:errorText
Record 'refused committed cleanup preserves target, backup and every recovery record' ((Tree $script:target) -ceq $preCleanupTarget -and (Tree $script:data) -ceq $preCleanupData -and (Tree $script:backup) -ceq $script:oldBackup -and (Test-Path -LiteralPath $script:recovery))
Check-Profile

foreach ($hasJournal in @($false, $true)) {
    New-Fixture ('commit-ready-complete-' + $hasJournal) $hasJournal
    Set-CommitReady
    $beforeApp = Tree (Join-Path $script:target 'app'); $beforeReceipt = Hash $script:receiptPath
    Recover 'cleanup-committed'
    Record 'commit-ready cleanup completes' (!$script:errorText) $script:errorText
    Record 'commit-ready keeps target application and receipt byte exact' ((Tree (Join-Path $script:target 'app')) -ceq $beforeApp -and (Hash $script:receiptPath) -ceq $beforeReceipt)
    Record 'commit-ready never rebinds or recovers devices' ($script:driverCalls.Count -eq [int]$hasJournal -and @($script:driverCalls | Where-Object { $_.arguments[0] -cne 'complete-update' }).Count -eq 0)
    Record 'commit-ready removes journals and owned recovery trees after completion' (!(Test-Path -LiteralPath $script:transactionPath) -and !(Test-Path -LiteralPath $script:journalPath) -and !(Test-Path -LiteralPath $script:backup) -and !(Test-Path -LiteralPath $script:recovery))
    Record 'commit-ready retains restart notice' (($script:progress -join '|').Contains('restart-required'))
    Check-Profile
}
foreach ($mutation in @('receipt-time', 'device-identity', 'marker-version', 'registry-version')) {
    New-Fixture ('commit-ready-mismatch-' + $mutation) $false
    Set-CommitReady
    switch ($mutation) {
        'receipt-time' { $record = Read-Json $script:receiptPath; $record.installedAtUtc = '2026-12-30T08:33:31Z'; Json $script:receiptPath $record }
        'device-identity' { $record = Read-Json $script:receiptPath; $record.devices[0].instanceId += '-FOREIGN'; Json $script:receiptPath $record }
        'marker-version' { $record = Read-Json (Join-Path $script:target '.auralis-installation.json'); $record.version = '0.3.3'; Json (Join-Path $script:target '.auralis-installation.json') $record }
        'registry-version' { $script:registration.Values['DisplayVersion'] = '0.3.3' }
    }
    $beforeTarget = Tree $script:target; $beforeData = Tree $script:data; $beforeRecovery = Tree $script:recovery
    Recover 'cleanup-committed'
    Record 'mismatched target proof refuses commit cleanup before helper' ([bool]$script:errorText -and $script:driverCalls.Count -eq 0) $script:errorText
    Record 'mismatched proof preserves application metadata and recovery bytes' ((Tree $script:target) -ceq $beforeTarget -and (Tree $script:data) -ceq $beforeData -and (Tree $script:recovery) -ceq $beforeRecovery -and (Tree $script:backup) -ceq $script:oldBackup)
    Check-Profile
}
foreach ($mode in @('fail', 'keep-journal')) {
    New-Fixture ('commit-ready-helper-' + $mode)
    Set-CommitReady; $script:helperMode = $mode
    $beforeTarget = Tree $script:target; $beforeData = Tree $script:data; $beforeRecovery = Tree $script:recovery
    Recover 'cleanup-committed'
    Record 'incomplete helper commit is reported and uses complete only' ([bool]$script:errorText -and $script:driverCalls.Count -eq 1 -and $script:driverCalls[0].arguments[0] -ceq 'complete-update') $script:errorText
    Record 'incomplete helper commit preserves all durable recovery bytes' ((Tree $script:target) -ceq $beforeTarget -and (Tree $script:data) -ceq $beforeData -and (Tree $script:recovery) -ceq $beforeRecovery -and (Tree $script:backup) -ceq $script:oldBackup)
    $script:helperMode = 'success'; Recover 'cleanup-committed'
    Record 'helper commit can resume successfully without a rebind' (!$script:errorText -and @($script:driverCalls | Where-Object { $_.arguments[0] -cne 'complete-update' }).Count -eq 0 -and !(Test-Path -LiteralPath $script:transactionPath)) $script:errorText
    Check-Profile
}
foreach ($action in @('recover-driver', 'restore-application')) {
    New-Fixture ('commit-ready-refuses-' + $action) $false
    Set-CommitReady; $beforeTarget = Tree $script:target; $beforeData = Tree $script:data
    Recover $action
    Record 'commit stage refuses rollback actions without mutation' ($script:errorText.Contains('commit stage') -and $script:driverCalls.Count -eq 0 -and $script:stops -eq 0 -and (Tree $script:target) -ceq $beforeTarget -and (Tree $script:data) -ceq $beforeData) $script:errorText
}
foreach ($deltaMode in @('fallback-only', 'two-delta-union', 'remove-failure', 'different-thumbprint', 'previous-owned-store')) {
    New-Fixture ('trust-' + $deltaMode) $false
    $fallback = Join-Path $script:data 'test-certificate-trust.update-recovery.json'
    $primary = Join-Path $script:recovery 'test-certificate-delta.json'
    Write-TrustDelta $fallback @('Root')
    if ($deltaMode -in @('two-delta-union', 'remove-failure', 'different-thumbprint')) { Write-TrustDelta $primary @('TrustedPublisher') }
    if ($deltaMode -ceq 'different-thumbprint') { Write-TrustDelta $primary @('TrustedPublisher') ('C' * 40) }
    if ($deltaMode -ceq 'remove-failure') { $script:trustFailure = $true }
    if ($deltaMode -ceq 'previous-owned-store') {
        $oldManifest = Read-Json (Join-Path $script:recovery 'installation.json')
        $oldManifest.testCertificateTrust = New-AuralisTestTrustReceipt $script:certificatePin $script:certificateThumbprint @('Root')
        Json (Join-Path $script:recovery 'installation.json') $oldManifest
        Json (Join-Path $script:backup '.auralis-installation.json') $oldManifest
    }
    $fallbackHash = Hash $fallback; $beforeTarget = Tree $script:target; $beforeBackup = Tree $script:backup
    Recover 'recover-driver'
    if ($deltaMode -in @('fallback-only', 'two-delta-union')) {
        Check-Completed
        $expectedStores = if ($deltaMode -ceq 'fallback-only') { 'Root' } else { 'Root,TrustedPublisher' }
        Record 'only exact ownership delta stores are removed once' ($script:trustRemovals -eq 1 -and (@($script:removedTrust.storesAdded | Sort-Object) -join ',') -ceq $expectedStores)
        Record 'retained package certificate validates orphan delta ownership' ($script:certificateReads -eq 1)
        Record 'fallback ownership record removed only after success' (!(Test-Path -LiteralPath $fallback))
    } else {
        Record 'unsafe or failed certificate recovery remains visible' ([bool]$script:errorText) $script:errorText
        Record 'certificate recovery failure preserves both packages and outer transaction' ((Tree $script:target) -ceq $beforeTarget -and (Tree $script:backup) -ceq $beforeBackup -and (Test-Path -LiteralPath $script:transactionPath))
        Record 'certificate recovery failure retains exact fallback ownership bytes' ((Test-Path -LiteralPath $fallback) -and (Hash $fallback) -ceq $fallbackHash)
        if ($deltaMode -cne 'remove-failure') { Record 'conflicting ownership cannot remove certificate trust' ($script:trustRemovals -eq 0) }
        else {
            Record 'failed removal retains primary delta too' (Test-Path -LiteralPath $primary)
            $script:trustFailure = $false; Recover 'recover-driver'; Check-Completed
            Record 'certificate failure resumes with both stores recorded' ($script:trustRemovals -eq 2 -and (@($script:removedTrust.storesAdded | Sort-Object) -join ',') -ceq 'Root,TrustedPublisher')
        }
        Check-Profile
    }
}
New-Fixture 'commit-ready-fallback-trust-pending-refused' $false
Set-CommitReady
$fallback = Join-Path $script:data 'test-certificate-trust.update-recovery.json'; Write-TrustDelta $fallback @('Root')
$beforeTarget = Tree $script:target; $beforeData = Tree $script:data
Recover 'cleanup-committed'
Record 'pending fallback trust prevents committed cleanup' ($script:errorText.Contains('Certificate recovery remains pending') -and $script:driverCalls.Count -eq 0 -and $script:trustRemovals -eq 0) $script:errorText
Record 'pending fallback cleanup refusal preserves all records' ((Tree $script:target) -ceq $beforeTarget -and (Tree $script:data) -ceq $beforeData -and (Test-Path -LiteralPath $script:backup) -and (Test-Path -LiteralPath $script:recovery))
Check-Profile

$report = [ordered]@{
    mode = 'production-pending-recovery-real-NTFS-independent-sandbox'
    timestampUtc = [DateTime]::UtcNow.ToString('o')
    fixtureRoot = $runRoot
    productionScript = 'scripts/Auralis.Update.ps1'
    productionSha256 = (Get-FileHash -LiteralPath (Join-Path $repository 'scripts/Auralis.Update.ps1') -Algorithm SHA256).Hash
    checks = $results
    passed = @($results | Where-Object passed).Count
    failed = @($results | Where-Object { !$_.passed }).Count
    realEffects = @('NTFS app/ASIO copying and replacement', 'interrupted real directory moves and resume', 'production marker/transaction/manifest JSON writes', 'receipt identity proof and reboot preservation', 'production path/ownership validation and directory cleanup')
    mockedBoundaries = @('driver helper and DriverStore', 'HKLM registry', 'normal application shutdown', 'certificate trust removal')
    installedDriverModified = $false
    audioEndpointsOpened = 0
    applicationStarted = $false
    securityPolicyChanged = $false
}
$resolvedOutput = if ([IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $repository $OutputPath }
Json $resolvedOutput $report
[pscustomobject]$report | Select-Object mode, fixtureRoot, passed, failed | ConvertTo-Json
if ($report.failed -gt 0) { $results | Where-Object { !$_.passed } | Format-List | Out-String | Write-Output; exit 1 }
