[CmdletBinding()]
param([string]$OutputPath = 'artifacts/in-place-update-independent.json')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$runRoot = Join-Path $repository ('artifacts/update-independent-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $runRoot)
$results = New-Object 'System.Collections.Generic.List[object]'
$tokens = $null; $parseErrors = $null
$installerAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repository 'scripts/Install-Auralis.ps1'), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
foreach ($name in @('Assert-NoReparsePath', 'Quote-Argument', 'Assert-UninstallRegistrationOwnership', 'Get-UninstallRegistrationValues', 'Get-AuralisCustomRunner', 'Complete-AuralisCustomInstall')) {
    $definition = $installerAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true)
    if ($null -eq $definition) { throw ('Missing production function ' + $name) }
    . ([ScriptBlock]::Create($definition.Extent.Text))
}
. (Join-Path $repository 'scripts/TestCertificate.ps1')
. (Join-Path $repository 'scripts/Auralis.Update.ps1')
$productionWriteJson = (Get-Item -LiteralPath 'Function:\Write-AuralisUpdateJson').ScriptBlock
function Record([string]$Name, [bool]$Passed, $Details = $null) {
    $results.Add([pscustomobject]@{ scenario = $script:case; name = $Name; passed = $Passed; details = $Details })
}
function Put([string]$Path, [string]$Text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false)))
}
function Json([string]$Path, $Value) { Put $Path ($Value | ConvertTo-Json -Depth 16) }
function Tree([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { return '<missing>' }
    return (@(Get-ChildItem -LiteralPath $Path -File -Recurse -Force | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($Path.Length) + '=' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join [Environment]::NewLine)
}
function FailOnce([string]$Point) {
    if ($script:fault -ceq $Point -and !$script:fired) { $script:fired = $true; throw ('Injected ' + $Point) }
}
function Copy-Map($Value) { $copy = [ordered]@{}; foreach ($key in $Value.Keys) { $copy[$key] = $Value[$key] }; return $copy }
# Only external system effects are substituted. Production NTFS copy, rename,
# JSON writes and rollback execute against actual sandbox files.
function Set-InstallationDirectorySecurity([string]$Path) { Assert-NoReparsePath $Path }
function Get-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath) {
    Assert-UninstallRegistrationOwnership $script:registration.Values['AuralisInstallationId'] $script:registration.Values['InstallLocation'] $InstallationId $InstallPath
    return [pscustomobject]@{ Values = (Copy-Map $script:registration.Values); Kinds = (Copy-Map $script:registration.Kinds) }
}
function Set-AuralisUninstallRegistrationSnapshot([string]$InstallationId, [string]$InstallPath, $Snapshot) {
    Assert-UninstallRegistrationOwnership $script:registration.Values['AuralisInstallationId'] $script:registration.Values['InstallLocation'] $InstallationId $InstallPath
    $script:registration.Values['DisplayVersion'] = $Snapshot.Values['DisplayVersion']
    FailOnce 'registry'
    $script:registration = [pscustomobject]@{ Values = (Copy-Map $Snapshot.Values); Kinds = (Copy-Map $Snapshot.Kinds) }
}
function Stop-AuralisForUpgrade([string]$InstallPath) { $script:stops++; FailOnce 'stop' }
function Get-AuralisUpdateShortcuts($Manifest, [string]$InstallPath, [bool]$CreateShortcuts) { return ,@() }
function New-AuralisUpdateShortcut([string]$Path, [string]$InstallPath) { throw 'Fixture does not request shortcuts.' }
function Write-AuralisUpdateJson([string]$Path, $Value) {
    if ($Path -ceq (Join-Path $script:target '.auralis-installation.json')) {
        if ($script:fault -in @('rollback-driver', 'rollback-file', 'rollback-reboot') -and !$script:fired) { $script:fired = $true; throw 'Injected marker before recovery' }
        FailOnce 'marker'
    }
    if ($Path -ceq (Join-Path $script:data 'installation.json')) { FailOnce 'manifest' }
    & $script:productionWriteJson $Path $Value
}
function Copy-Item {
    [CmdletBinding()] param([string]$LiteralPath, [string]$Destination, [switch]$Recurse, [switch]$Force)
    Microsoft.PowerShell.Management\Copy-Item @PSBoundParameters
    if ($LiteralPath -ceq (Join-Path $script:payload 'app')) { FailOnce 'copy' }
}
function Move-Item {
    [CmdletBinding()] param([string]$LiteralPath, [string]$Destination, [switch]$Force)
    if ([IO.Path]::GetFileName($LiteralPath).StartsWith('Auralis.UpdateStaging-') -and $Destination -ceq $script:target) { FailOnce 'second-move' }
    if ($script:fault -ceq 'rollback-file' -and [IO.Path]::GetFileName($LiteralPath).StartsWith('Auralis.UpdateBackup-') -and $Destination -ceq $script:target) { throw 'Injected rollback-file' }
    Microsoft.PowerShell.Management\Move-Item @PSBoundParameters
}
function Remove-Item {
    [CmdletBinding()] param([string]$LiteralPath, [switch]$Force, [switch]$Recurse)
    if ($LiteralPath -ceq (Join-Path $script:data 'update-transaction.json')) { FailOnce 'commit-cleanup' }
    Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
}
function New-DriverReceipt([int]$Inputs, [int]$Outputs, [string]$Generation) {
    $devices = @()
    foreach ($role in @('input','bus')) {
        $count = if ($role -eq 'input') { $Inputs } else { $Outputs }
        foreach ($number in 1..$count) { $devices += [ordered]@{instanceId=('ROOT\AURALISCABLE\'+$role.ToUpperInvariant()+$number.ToString('00'));hardwareId=('ROOT\AuralisCable_'+$role+$number.ToString('00'));role=$role;index=$number;friendlyName=($role+' '+$number)} }
    }
    return [ordered]@{schemaVersion=1;hardwareId='ROOT\AuralisCable';installedAtUtc='2026-12-30T08:33:30Z';driverInfPath=(Join-Path $script:target 'driver/AuralisCable.inf');inputCount=$Inputs;outputCount=$Outputs;rebootRequired=$false;transactionState='complete';devices=$devices;generation=$Generation}
}
function Driver-Status {
    $receipt=Get-Content -LiteralPath (Join-Path $script:data 'driver-receipt.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $devices=@($receipt.devices | ForEach-Object { [ordered]@{instanceId=$_.instanceId;present=$true;started=$script:driverHealthy;problemCode=0;error=$null} })
    return [pscustomobject]@{Output=([ordered]@{allStarted=$script:driverHealthy;rebootRequired=$script:currentReboot;devices=$devices} | ConvertTo-Json -Depth 6);Diagnostics='';ExitCode=0}
}
function Invoke-AuralisDeviceInstall([string]$FilePath, [string[]]$Arguments) {
    $operation = $Arguments[0]
    $requestedInputs=4
    $requestedOutputs=4
    if ($Arguments -contains '--input-count') { $requestedInputs=[int]$Arguments[[Array]::IndexOf($Arguments,'--input-count')+1] }
    if ($Arguments -contains '--output-count') { $requestedOutputs=[int]$Arguments[[Array]::IndexOf($Arguments,'--output-count')+1] }
    $script:driverCalls.Add($operation)
    $receipt = Join-Path $script:data 'driver-receipt.json'
    $journal = $receipt + '.update-recovery.json'
    switch ($operation) {
        'update' {
            FailOnce 'driver-before'
            if ($script:case -eq 'custom-hooks-update') { Add-Content -LiteralPath (Join-Path $script:target 'hook-order.txt') -Value 'driver-update' -Encoding Ascii }
            Put $journal $script:oldReceipt
            $next=New-DriverReceipt $requestedInputs $requestedOutputs 'new'
            $next.rebootRequired=$script:rebootOnUpdate
            Json $receipt $next
            $script:currentReboot=$script:rebootOnUpdate
            $script:driverHealthy=$true
            $script:driverState = 'new'
            FailOnce 'driver-after'
        }
        'capture-channel-names' {
            $script:captures++
            FailOnce 'capture'
            if ($script:simulateNames) { Json (Join-Path $script:data 'channel-names.json') ([ordered]@{pending=$true;name='QQ music from Windows';role='input';index=3}) }
            return [pscustomobject]@{Output='{"captured":true,"pending":true,"observed":6}';Diagnostics='';ExitCode=0}
        }
        'restore-channel-names' {
            FailOnce 'restore-names'
            $script:nameRestores++
            $names=Get-Content -LiteralPath (Join-Path $script:data 'channel-names.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $names.pending=$false
            Json (Join-Path $script:data 'channel-names.json') $names
            if ($script:traceHooks) { Add-Content -LiteralPath (Join-Path $script:target 'hook-order.txt') -Value 'names-restored' -Encoding Ascii }
            return [pscustomobject]@{Output='{"restored":1,"pending":false,"observed":6,"rebootRequired":false}';Diagnostics='';ExitCode=0}
        }
        'reload-driver' {
            if ($Arguments -notcontains '--only-stopped') { throw 'An update must preserve healthy audio devices instead of forcing a reload.' }
            $script:reloads++
            if ($script:traceHooks) { Add-Content -LiteralPath (Join-Path $script:target 'hook-order.txt') -Value 'driver-reload' -Encoding Ascii }
            FailOnce 'reload'
            if ($script:rebootOnReload) {
                $script:currentReboot=$true
                $changed=Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
                $changed.rebootRequired=$true
                Json $receipt $changed
            }
            return Driver-Status
        }
        'driver-status' { return Driver-Status }
        'complete-update' { FailOnce 'complete-driver'; Microsoft.PowerShell.Management\Remove-Item -LiteralPath $journal -Force; FailOnce 'complete-after-delete' }
        'recover-update' {
            if ($script:fault -ceq 'rollback-driver') { throw 'Injected rollback-driver' }
            Put $receipt ([IO.File]::ReadAllText($journal))
            if ($script:fault -ceq 'rollback-reboot') { $recovered = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json; $recovered.rebootRequired = $true; Json $receipt $recovered }
            Microsoft.PowerShell.Management\Remove-Item -LiteralPath $journal -Force
            $script:driverState = 'old'
            $script:currentReboot=($script:fault -ceq 'rollback-reboot')
        }
        default { throw ('Unexpected helper operation ' + $operation) }
    }
    return [pscustomobject]@{ Output = ''; Diagnostics = ''; ExitCode = 0 }
}
function New-Fixture([string]$Name, [bool]$AppOnly = $false) {
    $script:case = $Name; $script:fault = ''; $script:fired = $false; $script:stops = 0; $script:driverState = 'old'
    $script:driverHealthy=$true; $script:currentReboot=$false; $script:rebootOnUpdate=$false; $script:rebootOnReload=$false
    $script:reloads=0; $script:captures=0; $script:nameRestores=0; $script:simulateNames=$false; $script:traceHooks=$false
    $script:driverCalls = New-Object 'System.Collections.Generic.List[string]'
    $script:fixture = Join-Path $runRoot $Name
    $script:target = Join-Path $script:fixture 'Auralis'
    $script:data = Join-Path $script:fixture 'ProgramData'
    $script:payload = Join-Path $script:fixture 'Payload'
    $script:profile = Join-Path $script:fixture 'LocalAppData/profile.json'
    [void][IO.Directory]::CreateDirectory($script:data)
    Put (Join-Path $script:target 'app/Auralis.exe') 'old exe exact bytes'
    Put (Join-Path $script:target 'app/previous-only.txt') 'obsolete old file'
    Put (Join-Path $script:target 'driver/AuralisCable.inf') 'old INF exact bytes'
    Put $script:profile '{"scene":"user-owned","gainDb":-11.25,"inputCount":3,"busNumber":"B3"}'
    Put (Join-Path $script:data 'user-settings.json') '{"preserved":"custom settings","latencyMs":10}'
    foreach ($relative in @('app/Auralis.exe', 'app/Auralis.runtimeconfig.json', 'helper/Auralis.DeviceSetup.exe', 'driver/AuralisCable.inf', 'scripts/Uninstall-Auralis.ps1', 'scripts/TestCertificate.ps1', 'scripts/Auralis.Upgrade.ps1', 'scripts/Auralis.Update.ps1', 'scripts/Auralis.Startup.ps1')) { Put (Join-Path $script:payload $relative) ('new payload ' + $relative) }
    $script:id = [Guid]::NewGuid().ToString()
    $manifest = [ordered]@{ schemaVersion = 1; installationId = $script:id; installedAtUtc = '2026-12-30T00:00:00Z'; installPath = $script:target; inputCount = 3; outputCount = 3; appOnly = $AppOnly; includesAsio = $false; driverReceiptPath = $(if ($AppOnly) { $null } else { Join-Path $script:data 'driver-receipt.json' }); driverSigningMode = $(if ($AppOnly) { 'none' } else { 'trusted' }); testCertificateTrust = $null; shortcuts = @(); version = '0.3.3'; asioRegisteredAutomatically = $false }
    Json (Join-Path $script:data 'installation.json') $manifest
    Json (Join-Path $script:target '.auralis-installation.json') $manifest
    if (!$AppOnly) { Json (Join-Path $script:data 'driver-receipt.json') (New-DriverReceipt 3 3 'old') }
    $script:oldReceipt = if ($AppOnly) { '' } else { [IO.File]::ReadAllText((Join-Path $script:data 'driver-receipt.json')) }
    $values = Get-UninstallRegistrationValues $script:id $script:target '0.3.3' 123
    $script:registration = [pscustomobject]@{ Values = $values; Kinds = [ordered]@{} }
    foreach ($key in $values.Keys) { $script:registration.Kinds[$key] = $(if ($key -in @('EstimatedSize', 'NoModify', 'NoRepair')) { 'DWord' } else { 'String' }) }
    $script:oldTarget = Tree $script:target; $script:oldData = Tree $script:data
    $script:oldProfile = (Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash
    $script:oldRegistry = $script:registration | ConvertTo-Json -Depth 8 -Compress
}
function Execute-Update([bool]$AppOnly = $false, [int]$InputCount = 4, [int]$OutputCount = 4, [bool]$Confirmed=$true, [int]$ExpectedInputs=3, [int]$ExpectedOutputs=3) {
    $script:errorText = ''
    try {
        $script:progress = @(Invoke-AuralisInPlaceUpdate -InstallPath $script:target -PayloadRoot $script:payload -DataPath $script:data -PayloadMetadata ([pscustomobject]@{ version = '0.3.4'; driverSigningMode = $(if ($AppOnly) { 'none' } else { 'trusted' }); driverCertificateSha256 = '' }) -InputCount $InputCount -OutputCount $OutputCount -AppOnly:$AppOnly -NoShortcut -ConfirmChannelChange:$Confirmed -ExpectedInputCount $ExpectedInputs -ExpectedOutputCount $ExpectedOutputs 3>&1)
    } catch { $script:errorText = $_.Exception.Message; $script:progress = @() }
}
function Verify-Preserved {
    Record 'previous application exact file bytes restored' ((Tree $script:target) -ceq $script:oldTarget)
    Record 'installation records and receipt exact bytes restored' ((Tree $script:data) -ceq $script:oldData)
    Record 'uninstall registration restored' (($script:registration | ConvertTo-Json -Depth 8 -Compress) -ceq $script:oldRegistry)
    Record 'driver external state restored' ($script:driverState -ceq 'old')
    Record 'user profile untouched' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)
    Record 'additional shared user settings preserved' ([IO.File]::ReadAllText((Join-Path $script:data 'user-settings.json')) -ceq '{"preserved":"custom settings","latencyMs":10}')
    Record 'staging backup and recovery removed' (@(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.Update*').Count -eq 0)
}

foreach ($appOnly in @($false, $true)) {
    New-Fixture ('success-' + $appOnly) $appOnly
    Execute-Update $appOnly
    Record 'completed without exception' (!$script:errorText) $script:errorText
    Record 'new executable copied' ([IO.File]::ReadAllText((Join-Path $script:target 'app/Auralis.exe')) -ceq 'new payload app/Auralis.exe')
    Record 'obsolete files removed' (!(Test-Path -LiteralPath (Join-Path $script:target 'app/previous-only.txt')))
    $updated = Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Record 'installation identity preserved' ($updated.installationId -ceq $script:id) @{ expected = $script:id; actual = $updated.installationId }
    Record 'original timestamp preserved' (([DateTimeOffset]$updated.installedAtUtc).UtcDateTime -eq ([DateTimeOffset]::Parse('2026-12-30T00:00:00Z')).UtcDateTime) ([string]$updated.installedAtUtc)
    Record 'limits expanded and version recorded' ($updated.inputCount -eq 4 -and $updated.outputCount -eq 4 -and $updated.version -ceq '0.3.4' -and $updated.upgradedFromVersion -ceq '0.3.3')
    Record 'directory marker equals manifest' (([IO.File]::ReadAllText((Join-Path $script:data 'installation.json'))) -ceq ([IO.File]::ReadAllText((Join-Path $script:target '.auralis-installation.json'))))
    Record 'uninstall display version updated' ($script:registration.Values['DisplayVersion'] -ceq '0.3.4')
    Record 'normal shutdown requested once' ($script:stops -eq 1)
    Record 'driver update then completion only for full package' ((@($script:driverCalls | Where-Object { $_ -in @('update','complete-update') }) -join ',') -ceq $(if ($appOnly) { '' } else { 'update,complete-update' }) -and $script:reloads -eq $(if ($appOnly) {0} else {1}))
    Record 'user profile untouched' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)
    Record 'transaction journals and siblings removed' (!(Test-Path -LiteralPath (Join-Path $script:data 'update-transaction.json')) -and !(Test-Path -LiteralPath (Join-Path $script:data 'driver-receipt.json.update-recovery.json')) -and @(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.Update*').Count -eq 0)
}
foreach ($faultCase in @('copy', 'stop', 'second-move', 'driver-before', 'driver-after', 'marker', 'manifest', 'registry', 'complete-driver')) {
    New-Fixture $faultCase
    $script:fault = $faultCase
    Execute-Update
    Record 'injected failure surfaced' ($script:fired -and $script:errorText.Contains('Injected ' + $faultCase)) $script:errorText
    Record 'failure reports previous installation restored' ($script:errorText.Contains('previous application and installation records were restored'))
    Verify-Preserved
}

New-Fixture 'quota-shrink'
Execute-Update -InputCount 2 -OutputCount 1
Record 'confirmed reduction completes' (!$script:errorText) $script:errorText
$reduced=Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Record 'confirmed counts and profile reconciliation authorization recorded' ($reduced.inputCount -eq 2 -and $reduced.outputCount -eq 1 -and $reduced.allowChannelReduction)
Record 'reduction preserves original user profile bytes' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)

foreach ($unconfirmed in @('missing','stale')) {
    New-Fixture ('confirmation-'+$unconfirmed)
    if ($unconfirmed -eq 'missing') { Execute-Update -InputCount 2 -OutputCount 1 -Confirmed $false }
    else { Execute-Update -InputCount 2 -OutputCount 1 -ExpectedInputs 4 }
    Record 'missing or stale count confirmation is rejected before shutdown' ($script:errorText.Contains('requires confirmation') -and $script:stops -eq 0) $script:errorText
    Verify-Preserved
}

New-Fixture 'marker-owner-mismatch'
$badMarker = Get-Content -LiteralPath (Join-Path $script:target '.auralis-installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$badMarker.installationId = [Guid]::NewGuid().ToString(); Json (Join-Path $script:target '.auralis-installation.json') $badMarker
$script:oldTarget = Tree $script:target
Execute-Update
Record 'foreign marker rejected before shutdown' ($script:errorText.Contains('identifiers do not match') -and $script:stops -eq 0) $script:errorText
Verify-Preserved

New-Fixture 'registry-owner-mismatch'
$script:registration.Values['AuralisInstallationId'] = [Guid]::NewGuid().ToString()
$script:oldRegistry = $script:registration | ConvertTo-Json -Depth 8 -Compress
Execute-Update
Record 'foreign registry entry rejected before shutdown' ($script:errorText.Contains('belongs to another') -and $script:stops -eq 0) $script:errorText
Verify-Preserved

New-Fixture 'legacy-missing-version'
foreach ($path in @((Join-Path $script:target '.auralis-installation.json'), (Join-Path $script:data 'installation.json'))) {
    $legacy = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $legacy.PSObject.Properties.Remove('version'); Json $path $legacy
}
Execute-Update
Record '0.3.3 manifest without version updates successfully' (!$script:errorText) $script:errorText
$updated = Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Record 'previous version recovered from uninstall registration' ($updated.upgradedFromVersion -ceq '0.3.3')

New-Fixture 'repeat-same-version'
foreach ($path in @((Join-Path $script:target '.auralis-installation.json'), (Join-Path $script:data 'installation.json'))) {
    $same = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $same.version = '0.3.4'; Json $path $same
}
$script:registration.Values['DisplayVersion'] = '0.3.4'
Execute-Update -InputCount 3 -OutputCount 3
Record 'same-version same-quota reinstall succeeds' (!$script:errorText) $script:errorText
Record 'same-version reinstall preserves profile' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)

New-Fixture 'commit-cleanup'
$script:fault = 'commit-cleanup'
Execute-Update
Record 'post-commit cleanup failure still reports successful update' (!$script:errorText) $script:errorText
Record 'new executable retained after committed driver update' ([IO.File]::ReadAllText((Join-Path $script:target 'app/Auralis.exe')) -ceq 'new payload app/Auralis.exe' -and $script:driverState -ceq 'new')
Record 'post-commit transaction and backups retained' ((Test-Path -LiteralPath (Join-Path $script:data 'update-transaction.json')) -and @(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.UpdateBackup-*').Count -eq 1 -and @(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.UpdateRecovery-*').Count -eq 1)
Record 'post-commit cleanup leaves profile untouched' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)

foreach ($faultCase in @('rollback-driver', 'rollback-file')) {
    New-Fixture $faultCase
    $script:fault = $faultCase
    Execute-Update
    Record 'rollback failure clearly reports recovery locations' ($script:errorText.Contains('recovery needs attention') -and $script:errorText.Contains('Do not delete')) $script:errorText
    Record 'previous application and recovery folder retained' (@(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.UpdateBackup-*').Count -eq 1 -and @(Get-ChildItem -LiteralPath $script:fixture -Directory | Where-Object Name -Like 'Auralis.UpdateRecovery-*').Count -eq 1)
    Record 'profile untouched during failed recovery' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)
    Record 'transaction journal retained for failed recovery' (Test-Path -LiteralPath (Join-Path $script:data 'update-transaction.json'))
}

New-Fixture 'rollback-reboot'
$script:fault = 'rollback-reboot'
Execute-Update
$recoveredReceipt = Get-Content -LiteralPath (Join-Path $script:data 'driver-receipt.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$recoveredManifest = Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$recoveredMarker = Get-Content -LiteralPath (Join-Path $script:target '.auralis-installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Record 'driver recovery reboot requirement retained' ([bool]$recoveredReceipt.rebootRequired) $script:errorText
Record 'reboot requirement reflected in restored manifest and marker' (($recoveredManifest.PSObject.Properties.Name -contains 'rebootRequired') -and [bool]$recoveredManifest.rebootRequired -and ($recoveredMarker.PSObject.Properties.Name -contains 'rebootRequired') -and [bool]$recoveredMarker.rebootRequired)
Record 'failure message includes recovery restart requirement' ($script:errorText -match '(?i)restart|reboot') $script:errorText
Record 'profile untouched after reboot-required recovery' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)

New-Fixture 'custom-hooks-update'
Put (Join-Path $script:payload 'custom-files/fixture.txt') 'new harmless attachment'
Put (Join-Path $script:payload 'app/custom-hooks/Custom-Hooks.ps1') ([IO.File]::ReadAllText((Join-Path $repository 'scripts/Custom-Hooks.ps1')))
Json (Join-Path $script:payload 'app/custom-hooks/config.json') ([ordered]@{schemaVersion=1;before='echo before-install>>hook-order.txt & exit /b 1';after='echo after-install>>hook-order.txt & exit /b 1';files=@([ordered]@{name='fixture.txt'})})
Execute-Update
Record 'configured update completed successfully' (!$script:errorText) $script:errorText
Record 'configured attachment installed from the new package' ((Test-Path -LiteralPath (Join-Path $script:target 'fixture.txt')) -and [IO.File]::ReadAllText((Join-Path $script:target 'fixture.txt')) -ceq 'new harmless attachment')
$hookTrace=if (Test-Path -LiteralPath (Join-Path $script:target 'hook-order.txt')) {@(Get-Content -LiteralPath (Join-Path $script:target 'hook-order.txt') | ForEach-Object {$_.Trim()})} else {@()}
Record 'new package hooks run once around driver update with success code one' (($hookTrace -join ',') -ceq 'before-install,driver-update,after-install') ($hookTrace -join ',')
Record 'configured update preserves user profile and shared settings' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile -and [IO.File]::ReadAllText((Join-Path $script:data 'user-settings.json')) -ceq '{"preserved":"custom settings","latencyMs":10}')
Record 'configured update uses existing driver instances and verifies readiness' ((@($script:driverCalls | Where-Object {$_ -in @('update','reload-driver','complete-update')}) -join ',') -ceq 'update,reload-driver,complete-update' -and @($script:driverCalls | Where-Object {$_ -eq 'driver-status'}).Count -ge 2)

New-Fixture 'complete-after-journal-delete-throws'
$script:fault = 'complete-after-delete'
Execute-Update
Record 'helper failure after commit journal deletion is visible' ($script:fired -and $script:errorText.Contains('Injected complete-after-delete')) $script:errorText
$commitPath = Join-Path $script:data 'update-transaction.json'
$commit = Get-Content -LiteralPath $commitPath -Raw -Encoding UTF8 | ConvertFrom-Json
Record 'post-complete failure preserves durable forward commit direction' ($commit.state -ceq 'commit-ready' -and !(Test-Path -LiteralPath (Join-Path $script:data 'driver-receipt.json.update-recovery.json')))
Record 'commit receipt snapshot exists before helper completion' (Test-Path -LiteralPath (Join-Path $commit.recoveryPath 'target-driver-receipt.json'))
Record 'post-complete failure never attempts driver rollback' ((@($script:driverCalls | Where-Object {$_ -in @('update','reload-driver','complete-update','recover-update')}) -join ',') -ceq 'update,reload-driver,complete-update' -and $script:driverState -ceq 'new')
Record 'post-complete failure keeps new app and backup for explicit cleanup' ([IO.File]::ReadAllText((Join-Path $script:target 'app/Auralis.exe')) -ceq 'new payload app/Auralis.exe' -and (Test-Path -LiteralPath $commit.backupPath) -and (Test-Path -LiteralPath $commit.recoveryPath))
$targetBeforeCleanup = Tree $script:target
$receiptBeforeCleanup = [IO.File]::ReadAllText((Join-Path $script:data 'driver-receipt.json'))
$cleanupError = ''
try { $null = Invoke-AuralisPendingUpdateRecovery -InstallPath $script:target -DataPath $script:data -Action cleanup-committed -HelperPath (Join-Path $script:fixture 'FakeHelper.exe') } catch { $cleanupError = $_.Exception.Message }
Record 'same full-update files recover through committed cleanup' (!$cleanupError) $cleanupError
Record 'post-complete cleanup retains target and actual receipt exact bytes' ((Tree $script:target) -ceq $targetBeforeCleanup -and [IO.File]::ReadAllText((Join-Path $script:data 'driver-receipt.json')) -ceq $receiptBeforeCleanup)
Record 'post-complete cleanup removes outer journal and backups without helper' (!(Test-Path -LiteralPath $commitPath) -and !(Test-Path -LiteralPath $commit.backupPath) -and !(Test-Path -LiteralPath $commit.recoveryPath) -and (@($script:driverCalls | Where-Object {$_ -in @('update','reload-driver','complete-update','recover-update')}) -join ',') -ceq 'update,reload-driver,complete-update')
Record 'post-complete failure and recovery leave profile untouched' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)


# Real file swaps with a stable 1.2.0 driver must still reload exactly once,
# while avoiding an unnecessary native update journal and bind.
foreach ($scenario in @('unchanged-healthy','same-version-unchanged','unchanged-unhealthy','changed-driver-same-count')) {
    New-Fixture $scenario
    if ($scenario -ne 'changed-driver-same-count') { Put (Join-Path $script:payload 'driver/AuralisCable.inf') 'old INF exact bytes' }
    if ($scenario -eq 'unchanged-unhealthy') { $script:driverHealthy=$false }
    if ($scenario -eq 'same-version-unchanged') {
        foreach ($p in @((Join-Path $script:target '.auralis-installation.json'),(Join-Path $script:data 'installation.json'))) { $m=Get-Content -LiteralPath $p -Raw -Encoding UTF8 | ConvertFrom-Json; $m.version='0.3.4'; Json $p $m }
    }
    Execute-Update -InputCount 3 -OutputCount 3
    Record 'update succeeds and always reloads existing driver once' (!$script:errorText -and $script:reloads -eq 1) $script:errorText
    $requiresBind=$scenario -in @('unchanged-unhealthy','changed-driver-same-count')
    Record 'binding only changes for unhealthy devices or changed driver content' ((@($script:driverCalls | Where-Object {$_ -eq 'update'}).Count -eq [int]$requiresBind) -and (@($script:driverCalls | Where-Object {$_ -eq 'complete-update'}).Count -eq [int]$requiresBind)) ($script:driverCalls -join ',')
    Record 'normal shutdown and capture each occur once' ($script:stops -eq 1 -and $script:captures -eq 1)
    Record 'no pending native or outer journal after success' (!(Test-Path -LiteralPath (Join-Path $script:data 'update-transaction.json')) -and !(Test-Path -LiteralPath (Join-Path $script:data 'driver-receipt.json.update-recovery.json')))
}

foreach ($scenario in @('names-before-reload-after','reboot-from-binding','reboot-from-reload','reboot-already-pending')) {
    New-Fixture $scenario
    $script:simulateNames=$true; $script:traceHooks=$true
    if ($scenario -eq 'reboot-from-binding') { $script:rebootOnUpdate=$true }
    if ($scenario -eq 'reboot-from-reload') { $script:rebootOnReload=$true }
    if ($scenario -eq 'reboot-already-pending') { $script:currentReboot=$true; Put (Join-Path $script:payload 'driver/AuralisCable.inf') 'old INF exact bytes' }
    Put (Join-Path $script:payload 'app/custom-hooks/Custom-Hooks.ps1') ([IO.File]::ReadAllText((Join-Path $repository 'scripts/Custom-Hooks.ps1')))
    Json (Join-Path $script:payload 'app/custom-hooks/config.json') ([ordered]@{schemaVersion=1;before='echo before-install>>hook-order.txt & exit /b 1';after='echo after-install>>hook-order.txt & exit /b 1';files=@()})
    Execute-Update -InputCount 3 -OutputCount 3
    Record 'named update succeeds with explicit reboot status when required' (!$script:errorText) $script:errorText
    $trace=@(Get-Content -LiteralPath (Join-Path $script:target 'hook-order.txt') | ForEach-Object {$_.Trim()}) -join ','
    $needsRestart=$scenario -ne 'names-before-reload-after'
    Record 'same-round commands and name restore have exact order and count' ($trace -ceq $(if (!$needsRestart) {'before-install,driver-reload,names-restored,after-install'} elseif ($scenario -eq 'reboot-from-reload') {'before-install,driver-reload'} else {'before-install'})) $trace
    Record 'online reload stops when restart required' ($script:reloads -eq $(if ($scenario -in @('reboot-from-binding','reboot-already-pending')) {0} else {1}))
    $names=Get-Content -LiteralPath (Join-Path $script:data 'channel-names.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Record 'saved names survive and remain pending only while reboot needed' ($names.name -ceq 'QQ music from Windows' -and $names.pending -eq $needsRestart)
    $manifest=Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Record 'reboot requirement is visible in manifest and progress' ($manifest.rebootRequired -eq $needsRestart -and (@($script:progress | Where-Object {$_ -like 'AURALIS_PROGRESS|restart-required|*'}).Count -gt 0) -eq $needsRestart)
    Record 'profile remains unchanged' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)
}

foreach ($scenario in @('capture-failure','reload-failure-no-bind','restore-failure')) {
    New-Fixture $scenario
    $script:simulateNames=$true
    $script:fault=switch ($scenario) { 'capture-failure' {'capture'} 'reload-failure-no-bind' {'reload'} default {'restore-names'} }
    if ($scenario -eq 'reload-failure-no-bind') { Put (Join-Path $script:payload 'driver/AuralisCable.inf') 'old INF exact bytes' }
    Execute-Update -InputCount 3 -OutputCount 3
    Record 'capture reload or name failure is surfaced instead of success' ([bool]$script:errorText -and $script:fired) $script:errorText
    Record 'failure restores the previous executable' ([IO.File]::ReadAllText((Join-Path $script:target 'app/Auralis.exe')) -ceq 'old exe exact bytes')
    Record 'capture failure precedes all device mutation' ($scenario -ne 'capture-failure' -or (@($script:driverCalls | Where-Object {$_ -in @('update','reload-driver','recover-update')}).Count -eq 0))
    Record 'unchanged bind rollback does not invent a driver recovery journal' ($scenario -ne 'reload-failure-no-bind' -or @($script:driverCalls | Where-Object {$_ -in @('update','complete-update','recover-update')}).Count -eq 0)
    if ($scenario -ne 'capture-failure') { Record 'valid captured names survive rollback' ((Get-Content -LiteralPath (Join-Path $script:data 'channel-names.json') -Raw -Encoding UTF8 | ConvertFrom-Json).name -ceq 'QQ music from Windows') }
    Record 'profile remains unchanged after failure' ((Get-FileHash -LiteralPath $script:profile -Algorithm SHA256).Hash -ceq $script:oldProfile)
}

New-Fixture 'unchanged-reload-reboot-then-registry-failure'
Put (Join-Path $script:payload 'driver/AuralisCable.inf') 'old INF exact bytes'
$script:simulateNames=$true; $script:rebootOnReload=$true; $script:fault='registry'
Execute-Update -InputCount 3 -OutputCount 3
$receiptAfterRollback=Get-Content -LiteralPath (Join-Path $script:data 'driver-receipt.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$manifestAfterRollback=Get-Content -LiteralPath (Join-Path $script:data 'installation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Record 'post-reload metadata failure surfaces and restores previous application' ($script:fired -and [bool]$script:errorText -and [IO.File]::ReadAllText((Join-Path $script:target 'app/Auralis.exe')) -ceq 'old exe exact bytes') $script:errorText
Record 'new reboot flag survives snapshot rollback in receipt and manifest' ($receiptAfterRollback.rebootRequired -and $manifestAfterRollback.rebootRequired)
Record 'rollback does not repeat reload or create a driver transaction' ($script:reloads -eq 1 -and @($script:driverCalls | Where-Object {$_ -in @('update','recover-update','complete-update')}).Count -eq 0)
Record 'saved names wait through reboot-required metadata rollback' ((Get-Content -LiteralPath (Join-Path $script:data 'channel-names.json') -Raw -Encoding UTF8 | ConvertFrom-Json).pending -and $script:nameRestores -eq 0)
Record 'rollback tells the user to restart Windows' ($script:errorText -match 'Windows requires a restart') $script:errorText

$report = [ordered]@{ mode = 'production-powershell-real-filesystem-sandbox'; timestampUtc = [DateTime]::UtcNow.ToString('o'); fixtureRoot = $runRoot; productionScript = 'scripts/Auralis.Update.ps1'; productionSha256 = (Get-FileHash -LiteralPath (Join-Path $repository 'scripts/Auralis.Update.ps1') -Algorithm SHA256).Hash; checks = $results; passed = @($results | Where-Object passed).Count; failed = @($results | Where-Object { !$_.passed }).Count; realEffects = @('NTFS payload copy', 'directory backup and swap', 'JSON manifest/receipt writes and byte-for-byte rollback', 'production ownership and quota checks'); mockedBoundaries = @('HKLM registry', 'driver helper and driver store', 'running application shutdown', 'machine ACL', 'desktop shortcuts'); installedDriverModified = $false; endpointsOpened = 0; defaultAudioPolicyChanged = $false }
$resolvedOutput = if ([IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $repository $OutputPath }
Json $resolvedOutput $report
[pscustomobject]$report | Select-Object mode, fixtureRoot, passed, failed | ConvertTo-Json
if ($report.failed -gt 0) { $results | Where-Object { !$_.passed } | Format-List | Out-String | Write-Output; exit 1 }
