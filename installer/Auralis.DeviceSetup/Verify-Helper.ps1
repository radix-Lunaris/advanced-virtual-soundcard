[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$DotNet,
    [string]$Configuration = 'Release',
    [string]$TestSignedPackagePath
)
$ErrorActionPreference = 'Stop'
$helperPath = Join-Path $PSScriptRoot "bin\$Configuration\net10.0-windows\Auralis.DeviceSetup.dll"
if (-not (Test-Path -LiteralPath $helperPath -PathType Leaf)) { throw 'Build Auralis.DeviceSetup before running this verification.' }
$passes = 0
function Quote-HelperArgument([string]$Value) {
    if ($Value.IndexOf([char]0) -ge 0) { throw 'NUL is not a valid process argument.' }
    $quoted = New-Object Text.StringBuilder
    [void]$quoted.Append([char]34)
    $backslashes = 0
    foreach ($character in $Value.ToCharArray()) {
        if ($character -eq [char]92) { $backslashes++; continue }
        if ($character -eq [char]34) {
            [void]$quoted.Append([char]92, 2 * $backslashes + 1)
            [void]$quoted.Append([char]34)
        } else {
            [void]$quoted.Append([char]92, $backslashes)
            [void]$quoted.Append($character)
        }
        $backslashes = 0
    }
    [void]$quoted.Append([char]92, 2 * $backslashes)
    [void]$quoted.Append([char]34)
    return $quoted.ToString()
}
function Assert-Helper {
    param([string[]]$CommandArguments, [int]$ExpectedExit, [string]$ExpectedPattern = '')
    # Read both UTF-8 streams directly: Windows PowerShell 5.1 otherwise turns
    # expected stderr into terminating NativeCommandError under Stop preference.
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = [IO.Path]::GetFullPath($DotNet)
    $info.Arguments = (@(@($helperPath) + $CommandArguments | ForEach-Object { Quote-HelperArgument $_ }) -join ' ')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
    $info.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    try {
        if (!$process.Start()) { throw 'Could not start the read-only helper verification process.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            # Stop only this exact child process; never enumerate other processes.
            $process.Kill()
            [void]$process.WaitForExit(5000)
            throw 'Read-only helper verification exceeded 30 seconds.'
        }
        if (!$stdout.Wait(5000) -or !$stderr.Wait(5000)) { throw 'Helper verification output streams did not close.' }
        $result = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        $code = $process.ExitCode
    } finally { $process.Dispose() }
    if ($code -ne $ExpectedExit) { throw "Unexpected exit $code for $CommandArguments : $result" }
    if ($ExpectedPattern -and $result -notmatch $ExpectedPattern) { throw "Missing expected output '$ExpectedPattern': $result" }
    $script:passes++
    return $result
}
$defaultPlan = Assert-Helper -CommandArguments @('plan') -ExpectedExit 0 | ConvertFrom-Json
if ($defaultPlan.inputCount -ne 3 -or $defaultPlan.outputCount -ne 3 -or $defaultPlan.devices.Count -ne 6) { throw 'Default plan must provide three inputs and three buses.' }
$maximumPlan = Assert-Helper -CommandArguments @('plan', '--input-count', '10', '--output-count', '10') -ExpectedExit 0 | ConvertFrom-Json
if ($maximumPlan.devices.Count -ne 20 -or @($maximumPlan.devices.instanceId | Select-Object -Unique).Count -ne 20) { throw 'Maximum plan has wrong or duplicate device identities.' }
$inputDisplayName = ([string][char]0x865A) + [char]0x62DF + [char]0x8F93 + [char]0x5165
$busDisplayName = ([string][char]0x865A) + [char]0x62DF + [char]0x603B + [char]0x7EBF
foreach ($device in $maximumPlan.devices) {
    $displayRole = if ($device.role -ceq 'input') { $inputDisplayName } else { $busDisplayName }
    $identityRole = if ($device.role -ceq 'input') { 'Input' } else { 'Bus' }
    $identityIndex = ([int]$device.index).ToString('00')
    if ($device.friendlyName -cne ($displayRole + ' ' + $device.index) -or
        $device.instanceId -cne ('ROOT\AuralisCable\' + $identityRole + $identityIndex) -or
        $device.hardwareId -cne ('ROOT\AuralisCable_' + $identityRole + $identityIndex)) {
        throw 'The helper must emit exact Chinese adapter names with unpadded display indices and unchanged stable identities.'
    }
}
$passes++
$minimumPlan = Assert-Helper -CommandArguments @('plan', '--input-count', '1', '--output-count', '1') -ExpectedExit 0 | ConvertFrom-Json
if ($minimumPlan.devices.Count -ne 2) { throw 'Minimum plan must provide one input and one bus.' }
foreach ($invalidCount in @('0', '11', '-1', 'wrong')) {
    $null = Assert-Helper -CommandArguments @('plan', '--input-count', $invalidCount) -ExpectedExit 1 -ExpectedPattern 'integer from 1 to 10'
}
$null = Assert-Helper -CommandArguments @('plan', '--unknown', '3') -ExpectedExit 1 -ExpectedPattern 'Unexpected option'
$unicodeOption = '--' + [char]0x4E2D + [char]0x6587 + [char]0x76EE + [char]0x5F55
$unicodeError = Assert-Helper -CommandArguments @('plan', $unicodeOption, 'ignored') -ExpectedExit 1 -ExpectedPattern ([regex]::Escape($unicodeOption))
if ($unicodeError.Contains([string][char]0xFFFD)) { throw 'UTF-8 helper stderr lost a non-ASCII argument.' }
$null = Assert-Helper -CommandArguments @('plan', '--input-count', '3', '--input-count', '4') -ExpectedExit 1 -ExpectedPattern 'duplicate option'
$null = Assert-Helper -CommandArguments @('validate-package', '--test-manifest', ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'test-signing.json')))) -ExpectedExit 1 -ExpectedPattern 'requires explicit --test-signed'
$null = Assert-Helper -CommandArguments @('validate-package', '--test-signed', '--test-signed') -ExpectedExit 1 -ExpectedPattern 'duplicate option'
$null = Assert-Helper -CommandArguments @('validate-package', '--test-signed') -ExpectedExit 1 -ExpectedPattern 'requires an absolute path'
$environment = Assert-Helper -CommandArguments @('check-test-environment') -ExpectedExit 0 | ConvertFrom-Json
if ($environment.changesMade -ne $false -or $environment.diagnosticOnly -ne $true -or $environment.usedByInstallation -ne $false -or $null -eq $environment.PSObject.Properties['testSigningEnabled'] -or $null -eq $environment.PSObject.Properties['secureBootEnabled']) { throw 'Optional test-signing diagnostics must declare no installation role or system changes.' }
# Deliberately invalid paths guarantee rejection before receipt creation or PnP,
# including if this read-only verification is run from an elevated shell. Both
# signing modes must reach the ordinary admin/path checks, regardless of this
# host's diagnostic boot-policy result.
foreach ($testMode in @($false, $true)) {
    $invalidInstallArguments = @('install', '--inf', 'relative-never-install.inf', '--receipt', 'relative-never-write.json')
    if ($testMode) { $invalidInstallArguments += '--test-signed' }
    $null = Assert-Helper -CommandArguments $invalidInstallArguments -ExpectedExit 1 -ExpectedPattern 'Auralis device setup: (This command requires an elevated administrator process.|--inf requires an absolute path.)'
}
if ($TestSignedPackagePath) {
    $signedInf = Join-Path ([IO.Path]::GetFullPath($TestSignedPackagePath)) 'AuralisCable.inf'
    $testResult = Assert-Helper -CommandArguments @('validate-package', '--inf', $signedInf, '--test-signed') -ExpectedExit 0 | ConvertFrom-Json
    if ($testResult.signingMode -cne 'test-self-signed' -or $testResult.productionTrusted -ne $false -or $testResult.systemTrustChanged -ne $false) { throw 'Explicit test validation must preserve its separate trust policy.' }
    $null = Assert-Helper -CommandArguments @('validate-test-package', '--inf', $signedInf) -ExpectedExit 0 -ExpectedPattern 'test-self-signed'
}
$temporaryFolder = Join-Path ([System.IO.Path]::GetTempPath()) ('auralis-helper-verify-' + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($temporaryFolder)
try {
    $inf = Join-Path $temporaryFolder 'AuralisCable.inf'
    $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf) -ExpectedExit 1 -ExpectedPattern 'INF is missing'
    $infText = @'
[Version]
Signature="$WINDOWS NT$"
Class=MEDIA
ClassGuid={4d36e96c-e325-11ce-bfc1-08002be10318}
CatalogFile=AuralisCable.cat
[Models.NTamd64]
'@
    foreach ($device in $maximumPlan.devices) { $infText += "`n%Device%=Install," + $device.hardwareId }
    [System.IO.File]::WriteAllText($inf, $infText)
    $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf) -ExpectedExit 1 -ExpectedPattern 'sys is missing'
    [System.IO.File]::WriteAllText((Join-Path $temporaryFolder 'AuralisCable.sys'), 'unsigned test fixture')
    $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf) -ExpectedExit 1 -ExpectedPattern 'cat is missing'
    [System.IO.File]::WriteAllText((Join-Path $temporaryFolder 'AuralisCable.cat'), 'unsigned test fixture')
    $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf) -ExpectedExit 1 -ExpectedPattern 'Windows trust status 0x'
    [System.IO.File]::WriteAllText($inf, $infText.Replace('CatalogFile=AuralisCable.cat', 'CatalogFile=..\outside.cat'))
    $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf) -ExpectedExit 1 -ExpectedPattern 'only catalog'
    if ($TestSignedPackagePath) {
        foreach ($name in @('AuralisCable.inf', 'AuralisCable.sys', 'AuralisCable.cat', 'Auralis-Test.cer', 'test-signing.json')) {
            Copy-Item -LiteralPath (Join-Path ([IO.Path]::GetFullPath($TestSignedPackagePath)) $name) -Destination (Join-Path $temporaryFolder $name) -Force
        }
        $catalogPath = Join-Path $temporaryFolder 'AuralisCable.cat'
        [IO.File]::WriteAllText($catalogPath, 'Deliberately malformed signed catalog fixture')
        $manifestPath = Join-Path $temporaryFolder 'test-signing.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $manifest.files.'AuralisCable.cat' = (Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash
        [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
        $null = Assert-Helper -CommandArguments @('validate-package', '--inf', $inf, '--test-signed') -ExpectedExit 1 -ExpectedPattern 'Cannot decode[\s\S]*CryptQueryObject[\s\S]*Windows error \d+ \(0x[0-9A-F]{8}\): .+'
    }
    [pscustomobject]@{Passed = $passes; MutatingCommandsExecuted = 0; InvalidInstallRequestsRejectedBeforeMutation = 2; TestSignedPositiveFixture = [bool]$TestSignedPackagePath; Note = 'Plan quotas, argument boundaries, optional diagnostics, rejected invalid install requests, missing files, trust and traversal rejection, and top-level native failure details passed.'}
}
finally {
    # Delete only the exact files this test created; never recursively delete a
    # caller-supplied directory or follow a path collected from a receipt.
    foreach ($name in @('AuralisCable.inf', 'AuralisCable.sys', 'AuralisCable.cat', 'Auralis-Test.cer', 'test-signing.json')) {
        $path = Join-Path $temporaryFolder $name
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
    }
    [System.IO.Directory]::Delete($temporaryFolder, $false)
}
