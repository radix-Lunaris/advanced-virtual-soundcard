[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$artifacts = Join-Path $repository 'artifacts'
$fixturePath = Join-Path $artifacts ('installer-uninstall-plan-' + [Guid]::NewGuid().ToString('N'))
$unicodeFolder = ([string][char]0x4E2D + [string][char]0x6587 + ' path')
$dataParent = Join-Path $fixturePath ('ProgramData-' + $unicodeFolder)
$dataPath = Join-Path $dataParent 'Auralis'
$installPath = Join-Path (Join-Path $fixturePath ('installation-' + $unicodeFolder)) 'Auralis'
$manifestPath = Join-Path $dataPath 'installation.json'
$markerPath = Join-Path $installPath '.auralis-installation.json'
$uninstaller = Join-Path $repository 'scripts/Uninstall-Auralis.ps1'
$originalProgramData = $env:ProgramData
$passed = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "FAIL: $Message" }
    $script:passed++
    Write-Output "PASS: $Message"
}
function Write-Fixture($Manifest, $Marker) {
    # Match the installer: real Unicode JSON, encoded as UTF-8 without a BOM.
    [IO.File]::WriteAllText($manifestPath, ($Manifest | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($markerPath, ($Marker | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
}
function Assert-PlanRejects([string]$ExpectedPattern, [string]$Message) {
    $rejected = $false
    try { $null = & $uninstaller -Plan } catch { $rejected = $_.Exception.Message -match $ExpectedPattern }
    Assert-True $rejected $Message
    if (!(Test-Path -LiteralPath $manifestPath) -or !(Test-Path -LiteralPath $markerPath)) { throw 'A plan changed its fixture files.' }
}
function Get-ReadonlyFixtureState {
    $entries = foreach ($root in @($dataPath, $installPath)) {
        foreach ($file in @(Get-ChildItem -LiteralPath $root -Recurse -Force -File | Sort-Object FullName)) {
            '{0}|{1}|{2}' -f $file.FullName, $file.Length, (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    return ($entries -join [char]10)
}
function Write-TestTrustFixture($Receipt, $MarkerReceipt = $Receipt) {
    $manifest.testCertificateTrust = $Receipt
    $marker = [ordered]@{}
    foreach ($key in $manifest.Keys) { $marker[$key] = $manifest[$key] }
    $marker.testCertificateTrust = $MarkerReceipt
    Write-Fixture $manifest $marker
    [IO.File]::WriteAllText($testTrustReceiptPath, ($Receipt | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
}
function Assert-TestTrustRejects($Receipt, [string]$ExpectedPattern, [string]$Message, $MarkerReceipt = $Receipt) {
    Write-TestTrustFixture $Receipt $MarkerReceipt
    $before = Get-ReadonlyFixtureState
    foreach ($mode in @('Plan', 'WhatIf')) {
        $rejected = $false
        try {
            if ($mode -ceq 'WhatIf') { $null = & $uninstaller -WhatIf }
            else { $null = & $uninstaller -Plan }
        } catch { $rejected = $_.Exception.Message -match $ExpectedPattern }
        Assert-True $rejected ($Message + ' (' + $mode + ')')
        Assert-True ((Get-ReadonlyFixtureState) -ceq $before) ($mode + ' rejection preserves all certificate, script and ownership fixture bytes')
    }
}
# Exercise only the pure argument builder. No elevation process is started.
$uninstallerAst = [Management.Automation.Language.Parser]::ParseFile($uninstaller, [ref]$null, [ref]$null)
$argumentBuilder = $uninstallerAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Get-UninstallElevationArguments' }, $true)
. ([scriptblock]::Create($argumentBuilder.Extent.Text))
$argumentFixture = Join-Path ([IO.Path]::GetPathRoot($repository)) 'Program Files\Auralis\scripts\Uninstall-Auralis.ps1'
$elevationArguments = @(Get-UninstallElevationArguments $argumentFixture)
Assert-True ($elevationArguments.Count -eq 5 -and $elevationArguments[0] -ceq '-NoProfile' -and $elevationArguments[1] -ceq '-ExecutionPolicy' -and $elevationArguments[2] -ceq 'Bypass' -and $elevationArguments[3] -ceq '-File' -and $elevationArguments[4] -ceq ([string][char]34 + $argumentFixture + [string][char]34)) 'Elevated uninstall explicitly sets execution policy and quotes its absolute script path'
foreach ($invalidArgumentPath in @('relative\Uninstall-Auralis.ps1', ($argumentFixture + [char]34 + 'injection'), ('bad' + [char]0 + 'path'))) {
    $invalidArgumentRejected = $false
    try { $null = Get-UninstallElevationArguments $invalidArgumentPath } catch { $invalidArgumentRejected = $true }
    Assert-True $invalidArgumentRejected 'Elevated uninstall rejects a relative, quoted or NUL-containing script path'
}
try {
    [void](New-Item -ItemType Directory -Path $dataPath -Force)
    [void](New-Item -ItemType Directory -Path $installPath -Force)
    # Override only this process's environment so all manifest reads stay inside
    # the task-created fixture. Every invocation below includes -Plan or -WhatIf.
    $env:ProgramData = $dataParent
    $manifest = [ordered]@{ schemaVersion = 1; installationId = [Guid]::NewGuid().ToString('D'); inputCount = 3; outputCount = 3; installPath = $installPath; appOnly = $true; includesAsio = $false; driverReceiptPath = $null; shortcuts = @() }
    Write-Fixture $manifest $manifest
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
    $markerHash = (Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash
    $plan = & $uninstaller -Plan | Out-String | ConvertFrom-Json
    Assert-True ($plan.action -eq 'uninstall' -and $plan.installPath -eq $installPath -and !$plan.removeOwnedDriverDevices -and $plan.preserveUserProfiles) 'Valid app-only uninstall plan is bounded to its installation and preserves profiles'
    $whatIf = & $uninstaller -WhatIf | Out-String | ConvertFrom-Json
    Assert-True ($whatIf.action -eq 'uninstall') 'WhatIf returns the same read-only uninstall plan'
    Assert-True ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ceq $manifestHash -and (Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -ceq $markerHash) 'Plan and WhatIf preserve manifest and ownership marker bytes'
    $fixtureBytes = [IO.File]::ReadAllBytes($manifestPath)
    $fixtureJson = [IO.File]::ReadAllText($manifestPath, [Text.Encoding]::UTF8)
    Assert-True (!($fixtureBytes[0] -eq 0xEF -and $fixtureBytes[1] -eq 0xBB -and $fixtureBytes[2] -eq 0xBF) -and $fixtureJson.Contains($unicodeFolder)) 'Fixture contains actual Chinese path characters in UTF-8 without a BOM'
    # Run the actual Windows PowerShell 5.1 executable, independently of the
    # shell running this test. The child can only request Plan or WhatIf.
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $childScript = Join-Path $fixturePath 'readonly-plan-child.ps1'
    $childSource = @'
param([string]$Uninstaller, [string]$ReportPath, [switch]$WhatIf)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5) { throw 'Expected Windows PowerShell 5.1.' }
if ($WhatIf) { $plan = & $Uninstaller -WhatIf | Out-String | ConvertFrom-Json }
else { $plan = & $Uninstaller -Plan | Out-String | ConvertFrom-Json }
$report = [ordered]@{ edition = $PSVersionTable.PSEdition; version = $PSVersionTable.PSVersion.ToString(); plan = $plan }
[IO.File]::WriteAllText($ReportPath, ($report | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
'@
    [IO.File]::WriteAllText($childScript, $childSource, [Text.Encoding]::ASCII)
    foreach ($mode in @('Plan', 'WhatIf')) {
        $childReportPath = Join-Path $fixturePath ('windows-powershell-' + $mode + '.json')
        $childArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $childScript, '-Uninstaller', $uninstaller, '-ReportPath', $childReportPath)
        if ($mode -ceq 'WhatIf') { $childArguments += '-WhatIf' }
        & $windowsPowerShell @childArguments
        if ($LASTEXITCODE -ne 0) { throw "Windows PowerShell $mode child failed with exit code $LASTEXITCODE." }
        $childReport = Get-Content -LiteralPath $childReportPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-True ($childReport.edition -ceq 'Desktop' -and $childReport.version.StartsWith('5.1.') -and $childReport.plan.action -ceq 'uninstall' -and $childReport.plan.installPath -ceq $installPath -and !$childReport.plan.removeOwnedDriverDevices) ("Windows PowerShell 5.1 $mode preserves the exact Chinese installation path")
    }
    Assert-True ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ceq $manifestHash -and (Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -ceq $markerHash -and (Test-Path -LiteralPath $installPath -PathType Container)) 'Windows PowerShell Plan and WhatIf preserve fixture bytes and installation folder'
    $marker = [ordered]@{}
    foreach ($key in $manifest.Keys) { $marker[$key] = $manifest[$key] }
    $marker.installationId = [Guid]::NewGuid().ToString('D')
    Write-Fixture $manifest $marker
    Assert-PlanRejects 'do not match' 'Uninstall refuses mismatched installation ownership'
    $manifest.shortcuts = @((Join-Path $fixturePath 'foreign.lnk'))
    Write-Fixture $manifest $manifest
    Assert-PlanRejects 'Unexpected shortcut' 'Uninstall refuses shortcut paths outside its exact allowlist'
    $manifest.shortcuts = @(); $manifest.appOnly = $false; $manifest.driverReceiptPath = Join-Path $fixturePath 'foreign.json'
    Write-Fixture $manifest $manifest
    Assert-PlanRejects 'Unsafe driver receipt' 'Uninstall refuses a driver receipt outside its ProgramData path'
    $manifest.appOnly = $true; $manifest.driverReceiptPath = $null; $manifest.installPath = $dataPath
    Write-Fixture $manifest $manifest
    Assert-PlanRejects 'overlaps' 'Uninstall refuses installation and manifest directory overlap'
    $manifest.installPath = $fixturePath
    Write-Fixture $manifest $manifest
    Assert-PlanRejects 'Unsafe installation path' 'Uninstall refuses an installation folder without the dedicated Auralis name'
    $manifest.installPath = $installPath
    $manifest.uninstallRegistryKey = 'SOFTWARE\ForeignProduct'
    Write-Fixture $manifest $manifest
    Assert-PlanRejects 'Unsafe or mismatched Windows uninstall registry key' 'Uninstall refuses registry locations outside its exact fixed key'
    $manifest.uninstallRegistryKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Auralis'
    $marker = [ordered]@{}
    foreach ($key in $manifest.Keys) { if ($key -cne 'uninstallRegistryKey') { $marker[$key] = $manifest[$key] } }
    Write-Fixture $manifest $marker
    Assert-PlanRejects 'Unsafe or mismatched Windows uninstall registry key' 'Uninstall requires the ownership marker to agree before touching its Windows uninstall entry'

    # Exercise the installed script layout and the actual public certificate.
    # No helper executable exists in this fixture: every invocation is bounded
    # to Plan or WhatIf and must return before certificate/device removal.
    $driverPath = Join-Path $installPath 'driver'
    $scriptsPath = Join-Path $installPath 'scripts'
    [void](New-Item -ItemType Directory -Path $driverPath -Force)
    [void](New-Item -ItemType Directory -Path $scriptsPath -Force)
    $packageDriverPath = Join-Path $repository 'driver/package'
    foreach ($name in @('Auralis-Test.cer', 'test-signing.json')) { Copy-Item -LiteralPath (Join-Path $packageDriverPath $name) -Destination (Join-Path $driverPath $name) }
    Copy-Item -LiteralPath (Join-Path $repository 'scripts/TestCertificate.ps1') -Destination (Join-Path $scriptsPath 'TestCertificate.ps1')
    Copy-Item -LiteralPath $uninstaller -Destination (Join-Path $scriptsPath 'Uninstall-Auralis.ps1')
    $uninstaller = Join-Path $scriptsPath 'Uninstall-Auralis.ps1'
    $testTrustReceiptPath = Join-Path $dataPath 'test-certificate-trust.json'
    $driverReceiptPath = Join-Path $dataPath 'driver-receipt.json'
    [IO.File]::WriteAllText($driverReceiptPath, '{"schemaVersion":1,"devices":[]}', [Text.Encoding]::ASCII)
    $certificateMetadata = Get-Content -LiteralPath (Join-Path $driverPath 'test-signing.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $validTrustReceipt = [ordered]@{ certificateSha256 = $certificateMetadata.certificateSha256; certificateThumbprint = $certificateMetadata.certificateThumbprint; storesAdded = @('Root', 'TrustedPublisher') }
    $manifest = [ordered]@{ schemaVersion = 1; installationId = [Guid]::NewGuid().ToString('D'); inputCount = 3; outputCount = 3; installPath = $installPath; appOnly = $false; includesAsio = $false; driverSigningMode = 'test-self-signed'; driverReceiptPath = $driverReceiptPath; testCertificateTrust = $validTrustReceipt; shortcuts = @() }
    Write-TestTrustFixture $validTrustReceipt
    $signedFixtureState = Get-ReadonlyFixtureState
    foreach ($mode in @('Plan', 'WhatIf')) {
        if ($mode -ceq 'WhatIf') { $signedPlan = & $uninstaller -WhatIf | Out-String | ConvertFrom-Json }
        else { $signedPlan = & $uninstaller -Plan | Out-String | ConvertFrom-Json }
        Assert-True ($signedPlan.action -ceq 'uninstall' -and $signedPlan.installPath -ceq $installPath -and $signedPlan.removeOwnedDriverDevices -and $signedPlan.removeAddedTestCertificateTrust -and !$signedPlan.changesBootConfiguration -and $signedPlan.preserveUserProfiles) ($mode + ' accepts an exact self-signed certificate trust receipt without changing boot configuration')
        Assert-True ((Get-ReadonlyFixtureState) -ceq $signedFixtureState) ($mode + ' preserves every self-signed installation fixture file')
        $childReportPath = Join-Path $fixturePath ('windows-powershell-signed-' + $mode + '.json')
        $childArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $childScript, '-Uninstaller', $uninstaller, '-ReportPath', $childReportPath)
        if ($mode -ceq 'WhatIf') { $childArguments += '-WhatIf' }
        & $windowsPowerShell @childArguments
        if ($LASTEXITCODE -ne 0) { throw "Windows PowerShell self-signed $mode child failed with exit code $LASTEXITCODE." }
        $childReport = Get-Content -LiteralPath $childReportPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-True ($childReport.edition -ceq 'Desktop' -and $childReport.version.StartsWith('5.1.') -and $childReport.plan.installPath -ceq $installPath -and $childReport.plan.removeOwnedDriverDevices -and $childReport.plan.removeAddedTestCertificateTrust -and !$childReport.plan.changesBootConfiguration) ("Windows PowerShell 5.1 self-signed $mode validates the real public CER and Unicode installation path")
        Assert-True ((Get-ReadonlyFixtureState) -ceq $signedFixtureState) ("Windows PowerShell 5.1 self-signed $mode preserves scripts, public CER, manifests and receipts")
    }
    foreach ($stores in @(@('Root', 'My'), @('root'), @('Root', 'Root'), @('Root', 'TrustedPublisher', 'My'))) {
        $receipt = [ordered]@{ certificateSha256 = $validTrustReceipt.certificateSha256; certificateThumbprint = $validTrustReceipt.certificateThumbprint; storesAdded = $stores }
        Assert-TestTrustRejects $receipt 'unapproved store|Invalid certificate-store receipt' 'Uninstall rejects an unapproved, duplicate or oversized store list before returning a plan'
    }
    $receipt = [ordered]@{ certificateSha256 = ('0' * 64); certificateThumbprint = $validTrustReceipt.certificateThumbprint; storesAdded = @('Root') }
    Assert-TestTrustRejects $receipt 'package certificate pin' 'Uninstall rejects a valid-length receipt pin that differs from the installed public CER'
    $receipt = [ordered]@{ certificateSha256 = 'invalid'; certificateThumbprint = $validTrustReceipt.certificateThumbprint; storesAdded = @('Root') }
    Assert-TestTrustRejects $receipt 'Invalid test-certificate hash' 'Uninstall rejects a malformed certificate pin'
    $receipt = [ordered]@{ certificateSha256 = $validTrustReceipt.certificateSha256; certificateThumbprint = ('0' * 40); storesAdded = @('Root') }
    Assert-TestTrustRejects $receipt 'does not match the installed certificate' 'Uninstall rejects a receipt thumbprint that differs from the installed public CER'
    $receipt = [ordered]@{ certificateSha256 = $validTrustReceipt.certificateSha256; certificateThumbprint = 'invalid'; storesAdded = @('Root') }
    Assert-TestTrustRejects $receipt 'Invalid test-certificate hash' 'Uninstall rejects a malformed certificate thumbprint'
    $markerReceipt = [ordered]@{ certificateSha256 = $validTrustReceipt.certificateSha256; certificateThumbprint = $validTrustReceipt.certificateThumbprint; storesAdded = @('Root') }
    Assert-TestTrustRejects $validTrustReceipt 'trust ownership does not match' 'Uninstall rejects marker and manifest trust ownership disagreement' $markerReceipt
    $preexistingReceipt = [ordered]@{ certificateSha256 = $validTrustReceipt.certificateSha256; certificateThumbprint = $validTrustReceipt.certificateThumbprint; storesAdded = @() }
    Write-TestTrustFixture $preexistingReceipt
    $preexistingState = Get-ReadonlyFixtureState
    $preexistingPlan = & $uninstaller -Plan | Out-String | ConvertFrom-Json
    Assert-True ($preexistingPlan.action -ceq 'uninstall' -and $preexistingPlan.removeOwnedDriverDevices) 'Uninstall accepts an empty store receipt when trust existed before this installation'
    Assert-True ((Get-ReadonlyFixtureState) -ceq $preexistingState) 'An empty trust-ownership plan preserves every fixture file'
    Write-Output "$passed uninstall plan checks passed. No system installation, registry entries or audio devices were changed."
} finally {
    $env:ProgramData = $originalProgramData
    $resolvedFixture = [IO.Path]::GetFullPath($fixturePath)
    if (![IO.Directory]::GetParent($resolvedFixture).FullName.Equals([IO.Path]::GetFullPath($artifacts), [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolvedFixture) -notmatch '^installer-uninstall-plan-[0-9a-f]{32}$') { throw 'Unsafe uninstall verification cleanup path.' }
    if (Test-Path -LiteralPath $resolvedFixture) {
        $items = @((Get-Item -LiteralPath $resolvedFixture -Force)) + @(Get-ChildItem -LiteralPath $resolvedFixture -Recurse -Force)
        if (@($items | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Uninstall verification fixture contains a reparse point; fixture was preserved.' }
        Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
    }
}
