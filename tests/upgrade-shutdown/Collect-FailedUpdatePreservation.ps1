[CmdletBinding()]
param(
    [string]$BaselinePath = 'artifacts/private-bridge-independent-incident.json',
    [string]$OutputPath = 'artifacts/upgrade-0.3.4-preservation-independent.json'
)

$ErrorActionPreference = 'Stop'
$baseline = Get-Content -LiteralPath $BaselinePath -Raw -Encoding UTF8 | ConvertFrom-Json
$dataPath = Join-Path $env:ProgramData 'Auralis'
$transactionPath = Join-Path $dataPath 'update-transaction.json'
$driverJournalPath = Join-Path $dataPath 'driver-receipt.json.update-recovery.json'
$transaction = Get-Content -LiteralPath $transactionPath -Raw -Encoding UTF8 | ConvertFrom-Json
$driverJournal = Get-Content -LiteralPath $driverJournalPath -Raw -Encoding UTF8 | ConvertFrom-Json
$checks = [System.Collections.Generic.List[object]]::new()

function Add-Check([string]$Name, [bool]$Passed, [object]$Actual) {
    $checks.Add([pscustomobject]@{ name = $Name; passed = $Passed; actual = $Actual })
}

function Get-Evidence([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return [pscustomobject]@{ path = $Path; exists = $false; bytes = $null; sha256 = $null; fileVersion = $null; productVersion = $null }
    }
    $item = Get-Item -LiteralPath $Path
    [pscustomobject]@{
        path = $item.FullName
        exists = $true
        bytes = $item.Length
        sha256 = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
        fileVersion = $item.VersionInfo.FileVersion
        productVersion = $item.VersionInfo.ProductVersion
    }
}

function Test-SameBaselineFile([string]$Name, [string]$BaselineFile, [string]$CurrentFile) {
    $before = @($baseline.fileEvidence | Where-Object { $_.path -eq $BaselineFile })
    $after = Get-Evidence $CurrentFile
    $matched = $before.Count -eq 1 -and $after.exists -and $after.sha256 -eq $before[0].sha256
    Add-Check $Name $matched ([pscustomobject]@{ beforeSha256 = $(if ($before.Count -eq 1) { $before[0].sha256 }); current = $after })
    return $after
}

$entities = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.PNPDeviceID -like '*AURALISCABLE*' } | Sort-Object PNPDeviceID | Select-Object Name, PNPDeviceID, Status, ConfigManagerErrorCode, Service)
$drivers = @(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceID -like '*AURALISCABLE*' } | Sort-Object DeviceID | Select-Object DeviceName, DeviceID, DriverVersion, InfName, IsSigned)
$services = @(Get-CimInstance Win32_SystemDriver -Filter "Name = 'AuralisCable'" | Select-Object Name, State, Started, StartMode, PathName)
$oldIds = @($baseline.signedDrivers.DeviceID | Sort-Object)
$newIds = @($entities.PNPDeviceID | Sort-Object)
Add-Check 'All six original PnP instance IDs retained' ($entities.Count -eq 6 -and ($oldIds -join '|') -eq ($newIds -join '|')) $newIds
Add-Check 'All six devnodes currently report Code 52' ($entities.Count -eq 6 -and @($entities | Where-Object { $_.ConfigManagerErrorCode -ne 52 }).Count -eq 0) $entities
Add-Check 'All six driver bindings restored to 0.3.3.0 / oem76.inf' ($drivers.Count -eq 6 -and @($drivers | Where-Object { $_.DriverVersion -ne '0.3.3.0' -or $_.InfName -ne 'oem76.inf' }).Count -eq 0) $drivers
Add-Check 'Driver is stopped; no working engine asserted' ($services.Count -eq 1 -and -not $services[0].Started -and $services[0].State -eq 'Stopped') $services

$profilePath = Join-Path $env:LOCALAPPDATA 'Auralis/profile.json'
$manifestPath = Join-Path $dataPath 'installation.json'
$receiptPath = Join-Path $dataPath 'driver-receipt.json'
$originalInstallPath = [string]$transaction.installPath
$backupPath = [string]$transaction.backupPath
$recoveryPath = [string]$transaction.recoveryPath
$fileEvidence = [System.Collections.Generic.List[object]]::new()
$fileEvidence.Add((Test-SameBaselineFile 'User profile unchanged byte for byte' $profilePath $profilePath))
$fileEvidence.Add((Test-SameBaselineFile 'Original ProgramData installation manifest retained' $manifestPath $manifestPath))
$fileEvidence.Add((Test-SameBaselineFile 'Original driver receipt retained' $receiptPath $receiptPath))
$fileEvidence.Add((Test-SameBaselineFile 'Recovery manifest snapshot retained' $manifestPath (Join-Path $recoveryPath 'installation.json')))
$fileEvidence.Add((Test-SameBaselineFile 'Recovery driver receipt snapshot retained' $receiptPath (Join-Path $recoveryPath 'driver-receipt.json')))
$relativeOldFiles = @('.auralis-installation.json', 'app/Auralis.exe', 'app/Auralis.Core.dll', 'driver/AuralisCable.sys', 'driver/AuralisCable.inf')
foreach ($relative in $relativeOldFiles) {
    $fileEvidence.Add((Test-SameBaselineFile ('Previous backup retains ' + $relative) (Join-Path $originalInstallPath $relative) (Join-Path $backupPath $relative)))
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$backupMarker = Get-Content -LiteralPath (Join-Path $backupPath '.auralis-installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$registry = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Auralis'
$registration = [pscustomobject]@{ installationId = $registry.AuralisInstallationId; displayVersion = $registry.DisplayVersion; installLocation = $registry.InstallLocation }
Add-Check 'Original installation identity retained across manifest / marker / transaction' ($manifest.installationId -eq $backupMarker.installationId -and $manifest.installationId -eq $transaction.installationId -and $manifest.installationId -eq '496a7566-0b7b-408f-b483-20bf46e4d59a') $manifest.installationId
Add-Check 'Original uninstall version and location retained' ($registry.DisplayVersion -eq $baseline.registration.displayVersion -and $registry.InstallLocation -eq $baseline.registration.installLocation) $registration
Add-Check 'Both original endpoint quotas retained' ($manifest.inputCount -eq 3 -and $manifest.outputCount -eq 3 -and $driverJournal.previousReceipt.inputCount -eq 3 -and $driverJournal.previousReceipt.outputCount -eq 3) ([pscustomobject]@{ inputCount = $manifest.inputCount; outputCount = $manifest.outputCount })
Add-Check 'Pending application transaction records files-replaced rather than success' ($transaction.state -eq 'files-replaced' -and $transaction.version -eq '0.3.4') $transaction
Add-Check 'Driver recovery journal records unresolved recovery and restart' ($driverJournal.state -eq 'recovery-required' -and $driverJournal.rebootRequired -eq $true -and @($driverJournal.errors).Count -gt 0) ([pscustomobject]@{ state = $driverJournal.state; rebootRequired = $driverJournal.rebootRequired; errorCount = @($driverJournal.errors).Count })
Add-Check 'New and previous package INF paths both retained exactly as journaled' ((Test-Path -LiteralPath $driverJournal.newInfPath -PathType Leaf) -and (Test-Path -LiteralPath $driverJournal.previousInfPath -PathType Leaf) -and $driverJournal.previousInfPath -eq (Join-Path $backupPath 'driver/AuralisCable.inf')) ([pscustomobject]@{ newInfPath = $driverJournal.newInfPath; previousInfPath = $driverJournal.previousInfPath })
Add-Check 'Recovery snapshots include uninstall registration and certificate trust records' ((Test-Path -LiteralPath (Join-Path $recoveryPath 'uninstall-registration.json') -PathType Leaf) -and (Test-Path -LiteralPath (Join-Path $recoveryPath 'test-certificate-trust.json') -PathType Leaf) -and (Test-Path -LiteralPath (Join-Path $recoveryPath 'test-certificate-delta.json') -PathType Leaf)) @(Get-ChildItem -LiteralPath $recoveryPath -Force | Select-Object Name, Length)

$targetExe = Get-Evidence (Join-Path $originalInstallPath 'app/Auralis.exe')
$fileEvidence.Add($targetExe)
$fileEvidence.Add((Get-Evidence $transactionPath))
$fileEvidence.Add((Get-Evidence $driverJournalPath))
Add-Check 'Uncommitted target contains 0.3.4 app while old backup is retained' ($targetExe.productVersion -eq '0.3.4' -and (Test-Path -LiteralPath $backupPath -PathType Container)) $targetExe
Add-Check 'Uncommitted target has no success ownership marker yet' (-not (Test-Path -LiteralPath (Join-Path $originalInstallPath '.auralis-installation.json'))) (Join-Path $originalInstallPath '.auralis-installation.json')
$processes = @(Get-Process -Name Auralis -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path)
Add-Check 'No normal Auralis application is running' ($processes.Count -eq 0) $processes

$passed = @($checks | Where-Object passed).Count
$failed = @($checks | Where-Object { -not $_.passed }).Count
$report = [ordered]@{
    observedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    mode = 'read-only-post-failed-production-update-preservation-audit'
    driverInstallOrStateChanges = $false
    applicationStarted = $false
    kernelQueriesIssued = 0
    audioPinsCreated = 0
    audioStreamsStarted = 0
    securityPolicyChanged = $false
    passed = $passed
    failed = $failed
    checks = @($checks)
    entities = $entities
    drivers = $drivers
    services = $services
    registration = $registration
    fileEvidence = @($fileEvidence)
    transaction = $transaction
    driverRecovery = [ordered]@{ state = $driverJournal.state; previousInfPath = $driverJournal.previousInfPath; newInfPath = $driverJournal.newInfPath; rebootRequired = $driverJournal.rebootRequired; errorCount = @($driverJournal.errors).Count }
    conclusion = 'The failed update retained the original profile, installation records, six instance IDs, previous application/driver files, new package, and durable recovery records. The six devices remain Code 52 and the driver is stopped. This is a preserved unresolved recovery state, not a successful update or working audio result.'
}
$report | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
[pscustomobject]@{ passed = $passed; failed = $failed; report = (Resolve-Path -LiteralPath $OutputPath).Path } | ConvertTo-Json
if ($failed -gt 0) { exit 1 }
