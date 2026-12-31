[CmdletBinding()]
param([string]$OutputPath = 'artifacts/uninstall-pending-guard-verification.json')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$sourcePath = Join-Path $repository 'scripts/Uninstall-Auralis.ps1'
$fixtureRoot = Join-Path $repository ('artifacts/uninstall-pending-guard-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixtureRoot)
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
foreach ($name in @('Assert-NoReparsePath', 'Assert-AuralisNoPendingRecovery', 'Get-AuralisUninstallFileSnapshot', 'Assert-AuralisUninstallFileSnapshots', 'Read-AuralisUninstallSnapshotJson')) {
    $definition = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true)
    if ($null -eq $definition) { throw ('Missing production function: ' + $name) }
    . ([ScriptBlock]::Create($definition.Extent.Text))
}
$results = New-Object 'System.Collections.Generic.List[object]'
function Record([string]$Name, [bool]$Passed, [string]$Detail = '') { $results.Add([pscustomobject]@{ name=$Name; passed=$Passed; detail=$Detail }) }
function Put([string]$Path, [string]$Text) { [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)); [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false))) }
function Must-Reject([scriptblock]$Action, [string]$Name, [string]$Message) {
    try { & $Action; Record $Name $false 'Unexpected success' } catch { Record $Name ($_.Exception.Message -like ('*' + $Message + '*')) $_.Exception.Message }
}
function Fingerprint([string]$Root) { return (@(Get-ChildItem -LiteralPath $Root -File -Recurse -Force | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($Root.Length) + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join '|') }

# Only extracted production functions and the early refusal path execute. Tests
# never reach host registry, native helpers, trust stores or a real installation.
$empty = Join-Path $fixtureRoot 'empty'
[void][IO.Directory]::CreateDirectory($empty)
try { Assert-AuralisNoPendingRecovery $empty; Record 'no pending records allow validation' $true } catch { Record 'no pending records allow validation' $false $_.Exception.Message }
foreach ($pendingName in @('update-transaction.json', 'driver-receipt.json.update-recovery.json', 'test-certificate-trust.update-recovery.json')) {
    foreach ($kind in @('malformed-file', 'directory')) {
        $dataRoot = Join-Path $fixtureRoot ($pendingName + '-' + $kind)
        [void][IO.Directory]::CreateDirectory($dataRoot)
        $pendingPath = Join-Path $dataRoot $pendingName
        if ($kind -ceq 'directory') { [void][IO.Directory]::CreateDirectory($pendingPath); Put (Join-Path $pendingPath 'keep.txt') 'Recovery data must remain.' } else { Put $pendingPath '{malformed recovery JSON' }
        Put (Join-Path $dataRoot 'installation.json') 'old installation metadata'
        $before = Fingerprint $dataRoot
        Must-Reject { Assert-AuralisNoPendingRecovery $dataRoot } ($pendingName + ' ' + $kind + ' rejected without parsing') 'pending update recovery'
        Record ($pendingName + ' ' + $kind + ' preserves every file') ((Fingerprint $dataRoot) -ceq $before)
    }
}

$metadataRoot = Join-Path $fixtureRoot 'metadata'
$metadataPaths = @('installation.json', '.auralis-installation.json', 'test-certificate-trust.json', 'driver-receipt.json') | ForEach-Object { Join-Path $metadataRoot $_ }
foreach ($path in $metadataPaths) { Put $path '{"old":"exact bytes"}' }
$snapshots = @($metadataPaths | ForEach-Object { Get-AuralisUninstallFileSnapshot $_ })
try { Assert-AuralisUninstallFileSnapshots $snapshots; Record 'unchanged metadata snapshots accepted' $true } catch { Record 'unchanged metadata snapshots accepted' $false $_.Exception.Message }
foreach ($path in $metadataPaths) {
    Put $path '{"new":"same length!"}'
    Must-Reject { Assert-AuralisUninstallFileSnapshots $snapshots } ((Split-Path $path -Leaf) + ' changed bytes rejected') 'records changed'
    Put $path '{"old":"exact bytes"}'
    Remove-Item -LiteralPath $path -Force
    Must-Reject { Assert-AuralisUninstallFileSnapshots $snapshots } ((Split-Path $path -Leaf) + ' disappeared metadata rejected') 'records changed'
    Put $path '{"old":"exact bytes"}'
}
$absentPath = Join-Path $metadataRoot 'previously-absent.json'
$absent = Get-AuralisUninstallFileSnapshot $absentPath
Put $absentPath '{}'
Must-Reject { Assert-AuralisUninstallFileSnapshots @($absent) } 'previously absent metadata appears and rejects stale state' 'records changed'
$directoryRecord = Join-Path $metadataRoot 'directory-record'
[void][IO.Directory]::CreateDirectory($directoryRecord)
Must-Reject { Get-AuralisUninstallFileSnapshot $directoryRecord } 'directory metadata is refused' 'not a regular file'
$bomPath = Join-Path $metadataRoot 'bom.json'
[IO.File]::WriteAllText($bomPath, '{"appOnly":true}', (New-Object Text.UTF8Encoding($true)))
$bomSnapshot = Get-AuralisUninstallFileSnapshot $bomPath
Record 'UTF8 BOM snapshot parses exact captured bytes' ((Read-AuralisUninstallSnapshotJson $bomSnapshot).appOnly -eq $true)
Put $bomPath '{"appOnly":false}'
Record 'JSON parsing uses captured snapshot rather than raced live contents' ((Read-AuralisUninstallSnapshotJson $bomSnapshot).appOnly -eq $true)

# Execute the real script with only a sandbox ProgramData value. The deliberately
# absent manifest proves pending refusal occurs before metadata reads or UAC.
$originalProgramData = $env:ProgramData
try {
    foreach ($pendingName in @('update-transaction.json', 'driver-receipt.json.update-recovery.json', 'test-certificate-trust.update-recovery.json')) {
        $programData = Join-Path $fixtureRoot ('entry-' + $pendingName)
        Put (Join-Path $programData ('Auralis/' + $pendingName)) 'not JSON'
        $env:ProgramData = $programData
        Must-Reject { & $sourcePath -Plan } ($pendingName + ' actual Plan early refusal') 'pending update recovery'
        Must-Reject { & $sourcePath -WhatIf } ($pendingName + ' actual WhatIf early refusal') 'pending update recovery'
    }
} finally { $env:ProgramData = $originalProgramData }

$source = [IO.File]::ReadAllText($sourcePath)
$guardCalls = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Assert-AuralisNoPendingRecovery' }, $true))
$snapshotCalls = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Assert-AuralisUninstallFileSnapshots' }, $true))
$lockOffset = $source.IndexOf('$installationMutex.WaitOne(0)', [StringComparison]::Ordinal)
$shouldProcessOffset = $source.IndexOf('$PSCmdlet.ShouldProcess(', [StringComparison]::Ordinal)
$planOffset = $source.IndexOf('if ($Plan -or $WhatIfPreference)', [StringComparison]::Ordinal)
$metadataReadOffset = $source.IndexOf('$manifestSnapshot = Get-AuralisUninstallFileSnapshot', [StringComparison]::Ordinal)
Record 'early pending guard precedes initial metadata snapshot and Plan/WhatIf/elevation' ($guardCalls.Count -eq 2 -and $guardCalls[0].Extent.StartOffset -lt $metadataReadOffset -and $guardCalls[0].Extent.StartOffset -lt $planOffset)
Record 'second pending guard runs after mutex acquisition before removal consent/native operations' ($guardCalls.Count -eq 2 -and $guardCalls[1].Extent.StartOffset -gt $lockOffset -and $guardCalls[1].Extent.StartOffset -lt $shouldProcessOffset)
Record 'metadata freshness check runs under mutex before removal consent/native operations' ($snapshotCalls.Count -eq 1 -and $snapshotCalls[0].Extent.StartOffset -gt $lockOffset -and $snapshotCalls[0].Extent.StartOffset -lt $shouldProcessOffset)
Record 'uninstall registration ownership is rechecked under mutex' ($source.IndexOf('if ($hasUninstallRegistration -and (Test-OwnedUninstallRegistration', [StringComparison]::Ordinal) -gt $lockOffset)

$report = [ordered]@{ mode='isolated-production-uninstall-pending-guards'; sourceSha256=(Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash; fixtureRoot=$fixtureRoot; passed=@($results | Where-Object passed).Count; failed=@($results | Where-Object { !$_.passed }).Count; checks=$results.ToArray() }
$output = if ([IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $repository $OutputPath }
Put $output ($report | ConvertTo-Json -Depth 8)
[pscustomobject]@{ mode=$report.mode; passed=$report.passed; failed=$report.failed; report=$output } | ConvertTo-Json
if ($report.failed) { $results | Where-Object { !$_.passed } | Format-List; exit 1 }
