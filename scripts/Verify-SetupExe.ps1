[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$InstallerPath,
    [string]$OutputPath,
    [switch]$SkipSnapshots
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
if (!$OutputPath) { $OutputPath = Join-Path $repository ('artifacts\setup-verification-' + [Guid]::NewGuid().ToString('N')) }
$resolvedInstaller = [IO.Path]::GetFullPath($InstallerPath)
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath)
$checks = New-Object 'System.Collections.Generic.List[object]'
$runs = New-Object 'System.Collections.Generic.List[object]'
$snapshots = New-Object 'System.Collections.Generic.List[object]'
$startedUtc = [DateTime]::UtcNow.ToString('o')
$failure = $null
$installerHash = $null
$driverSigningMode = $null
$driverCertificateSha256 = $null
$driverSignatureReport = $null
$testEnvironmentReport = $null

function Assert-NoReparsePath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if ((Test-Path -LiteralPath $current) -and (((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw "Refusing a reparse path in the verification output: $current" }
        $parent = [IO.Directory]::GetParent($current)
        if ($null -eq $parent) { break }
        $current = $parent.FullName
    }
}
function Assert-Check([bool]$Condition, [string]$Name, [string]$Detail = '') {
    $checks.Add([ordered]@{ name = $Name; passed = $Condition; detail = $Detail })
    if (!$Condition) { throw "FAIL: $Name. $Detail" }
    Write-Output "PASS: $Name"
}
function Quote-ProcessArgument([string]$Value) {
    if ($Value.IndexOf([char]0) -ge 0) { throw 'NUL is not a valid process argument.' }
    # ProcessStartInfo.Arguments uses Windows argv quoting, without a shell.
    # Count literal backslashes: double a run before a quote (then escape the
    # quote), and double the final run before the closing quote.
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
function Invoke-ReadOnlyProcess([string]$Name, [string]$Executable, [string[]]$Arguments) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Executable
    $info.Arguments = (@($Arguments | ForEach-Object { Quote-ProcessArgument $_ }) -join ' ')
    $info.WorkingDirectory = $singleFileDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = Join-Path $resolvedOutput 'runtime-cache'
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    $stdout = ''; $stderr = ''; $timedOut = $false; $exitCode = $null
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        if (!$process.Start()) { throw "Could not start read-only verification: $Name" }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(180000)) {
            $timedOut = $true
            # This is the exact process instance started above. Never search for
            # or terminate unrelated installers, audio applications or workers.
            try { $process.Kill() } catch { }
            [void]$process.WaitForExit(10000)
        }
        if ($process.HasExited) { $exitCode = $process.ExitCode }
        if ($stdoutTask.Wait(5000)) { $stdout = $stdoutTask.GetAwaiter().GetResult() } else { $stdout = '[Output stream did not close within five seconds.]' }
        if ($stderrTask.Wait(5000)) { $stderr = $stderrTask.GetAwaiter().GetResult() } else { $stderr = '[Error stream did not close within five seconds.]' }
    } finally {
        $clock.Stop()
        $process.Dispose()
    }
    $stdoutPath = Join-Path $resolvedOutput ($Name + '.stdout.log')
    $stderrPath = Join-Path $resolvedOutput ($Name + '.stderr.log')
    [IO.File]::WriteAllText($stdoutPath, $stdout, (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($stderrPath, $stderr, (New-Object Text.UTF8Encoding($false)))
    $runs.Add([ordered]@{ name = $Name; exitCode = $exitCode; timedOut = $timedOut; elapsedSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 3); stdout = $stdoutPath; stderr = $stderrPath })
    if ($timedOut) { throw "Read-only verification timed out after 180 seconds: $Name. Only its own process was stopped." }
    if ($exitCode -ne 0) { throw ('Read-only verification returned exit code {0}: {1}. See {2} and its JSON report.' -f $exitCode, $Name, $stderrPath) }
    return [pscustomobject]@{ ExitCode = $exitCode; Stdout = $stdout; Stderr = $stderr }
}
function Read-Report([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Verification process did not produce its JSON report: $Path" }
    return (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json)
}
function Assert-ReadOnlyReport($Report, [string]$Name) {
    Assert-Check ($Report.success -eq $true) ($Name + ': reports success')
    foreach ($property in @('installed', 'registryChanged', 'devicesChanged')) {
        if ($Report.PSObject.Properties.Name -contains $property) { Assert-Check ($Report.$property -eq $false) ($Name + ': ' + $property + ' is false') }
    }
    if ($Report.PSObject.Properties.Name -contains 'checksPassed') { Assert-Check ($Report.checksPassed -eq $true) ($Name + ': internal checks passed') }
    if ($Report.PSObject.Properties.Name -contains 'checks') {
        if ($Report.checks -is [ValueType]) { Assert-Check ([int]$Report.checks -gt 0) ($Name + ': internal check count is nonzero') }
        elseif ($Report.checks -is [array]) {
            Assert-Check (@($Report.checks).Count -gt 0) ($Name + ': internal checks are present')
            foreach ($check in $Report.checks) {
                if ($null -ne $check -and $check.PSObject.Properties.Name -contains 'passed') { Assert-Check ($check.passed -eq $true) ($Name + ': ' + $check.name) }
            }
        }
    }
    if (($Report.PSObject.Properties.Name -contains 'checks') -and ($Report.checks -is [ValueType]) -and ($Report.PSObject.Properties.Name -contains 'passed')) {
        Assert-Check (@($Report.passed).Count -eq [int]$Report.checks) ($Name + ': every listed internal check passed')
    }
}

# Refuse existing outputs rather than clearing directories. Verification retains
# every extracted file, report, screenshot and child log for manual inspection.
if (!(Test-Path -LiteralPath $resolvedInstaller -PathType Leaf) -or [IO.Path]::GetExtension($resolvedInstaller) -ine '.exe') { throw 'InstallerPath must point to an existing EXE.' }
Assert-NoReparsePath $resolvedInstaller
Assert-NoReparsePath $resolvedOutput
if (Test-Path -LiteralPath $resolvedOutput) { throw "Choose a fresh verification output directory: $resolvedOutput" }
[void](New-Item -ItemType Directory -Path $resolvedOutput)
$singleFileDirectory = Join-Path $resolvedOutput 'single-file'
[void](New-Item -ItemType Directory -Path $singleFileDirectory)
$isolatedInstaller = Join-Path $singleFileDirectory ([IO.Path]::GetFileName($resolvedInstaller))
$reportPath = Join-Path $resolvedOutput 'verification.json'
try {
    $slash = [string][char]92
    $quote = [string][char]34
    $argumentCases = @(
        [pscustomobject]@{ Name = 'empty'; Value = ''; Expected = $quote + $quote },
        [pscustomobject]@{ Name = 'spaces'; Value = 'two words'; Expected = $quote + 'two words' + $quote },
        [pscustomobject]@{ Name = 'embedded quote'; Value = 'a' + $quote + 'b'; Expected = $quote + 'a' + $slash + $quote + 'b' + $quote },
        [pscustomobject]@{ Name = 'trailing backslash'; Value = 'C:' + $slash + 'folder with space' + $slash; Expected = $quote + 'C:' + $slash + 'folder with space' + $slash + $slash + $quote },
        [pscustomobject]@{ Name = 'backslashes before quote'; Value = 'a' + $slash + $slash + $quote + 'b'; Expected = $quote + 'a' + ($slash * 5) + $quote + 'b' + $quote },
        [pscustomobject]@{ Name = 'ordinary internal backslashes'; Value = 'C:' + $slash + 'Auralis' + $slash + 'setup.exe'; Expected = $quote + 'C:' + $slash + 'Auralis' + $slash + 'setup.exe' + $quote }
    )
    foreach ($case in $argumentCases) { Assert-Check ((Quote-ProcessArgument $case.Value) -ceq $case.Expected) ('Windows argv quoting: ' + $case.Name) }
    $nulRejected = $false
    try { $null = Quote-ProcessArgument ('bad' + [char]0 + 'argument') } catch { $nulRejected = $true }
    Assert-Check $nulRejected 'Windows argv quoting rejects NUL'
    Copy-Item -LiteralPath $resolvedInstaller -Destination $isolatedInstaller
    Assert-Check (@(Get-ChildItem -LiteralPath $singleFileDirectory -Force).Count -eq 1) 'Isolated launch directory contains only the single EXE'
    $installerHash = (Get-FileHash -LiteralPath $resolvedInstaller -Algorithm SHA256).Hash
    Assert-Check ((Get-FileHash -LiteralPath $isolatedInstaller -Algorithm SHA256).Hash -ceq $installerHash) 'Isolated EXE is byte-identical to the delivery file'

    $packageReportPath = Join-Path $resolvedOutput 'package.json'
    $null = Invoke-ReadOnlyProcess 'verify-package' $isolatedInstaller @('--verify-package', '--report', $packageReportPath)
    $packageReport = Read-Report $packageReportPath
    Assert-ReadOnlyReport $packageReport 'Embedded package'

    $extractedDirectory = Join-Path $resolvedOutput 'extracted-payload'
    $extractionReportPath = Join-Path $resolvedOutput 'extraction.json'
    $null = Invoke-ReadOnlyProcess 'extract-test' $isolatedInstaller @('--extract-test', '--destination', $extractedDirectory, '--report', $extractionReportPath)
    $extractionReport = Read-Report $extractionReportPath
    Assert-ReadOnlyReport $extractionReport 'Verified extraction'
    Assert-Check ($extractionReport.destination -ieq $extractedDirectory) 'Extraction remains inside the requested fresh directory'
    $metadataPath = Join-Path $extractedDirectory 'package.json'
    $metadata = Read-Report $metadataPath
    Assert-Check ($metadata.version -ceq $packageReport.version -and $metadata.appOnly -eq $packageReport.appOnly -and $metadata.includesAsio -eq $packageReport.includesAsio) 'Extracted package metadata matches the EXE manifest'
    $driverSigningMode = if ($metadata.PSObject.Properties.Name -contains 'driverSigningMode') { [string]$metadata.driverSigningMode } elseif ($metadata.appOnly) { 'none' } else { 'trusted' }
    $testSigned = $driverSigningMode -ceq 'test-self-signed'
    if (!$metadata.appOnly) {
        Assert-Check ($driverSigningMode -in @('trusted','test-self-signed')) 'Full package declares a recognized driver signing mode'
        Assert-Check ($packageReport.PSObject.Properties.Name -contains 'driverSigningMode' -and $packageReport.driverSigningMode -ceq $driverSigningMode -and $extractionReport.PSObject.Properties.Name -contains 'driverSigningMode' -and $extractionReport.driverSigningMode -ceq $driverSigningMode) 'Extracted driver signing mode matches both embedded reports'
    }
    if ($testSigned) {
        Assert-Check (!$metadata.appOnly) 'Self-signed test payload is a full driver package'
        $driverCertificateSha256 = [string]$metadata.driverCertificateSha256
        Assert-Check ($driverCertificateSha256 -cmatch '^[0-9A-F]{64}$') 'Package declares a SHA256 test certificate pin'
        Assert-Check ($packageReport.PSObject.Properties.Name -contains 'driverCertificateSha256' -and $packageReport.driverCertificateSha256 -ceq $driverCertificateSha256 -and $extractionReport.PSObject.Properties.Name -contains 'driverCertificateSha256' -and $extractionReport.driverCertificateSha256 -ceq $driverCertificateSha256) 'Test certificate pin matches both embedded reports'
        foreach ($relative in @('driver/AuralisCable.inf','driver/AuralisCable.sys','driver/AuralisCable.cat','driver/Auralis-Test.cer','driver/test-signing.json')) {
            Assert-Check ((Test-Path -LiteralPath (Join-Path $extractedDirectory $relative) -PathType Leaf) -and (Get-Item -LiteralPath (Join-Path $extractedDirectory $relative)).Length -gt 0) ('Self-signed payload includes ' + $relative)
        }
        $privateFiles = @(Get-ChildItem -LiteralPath $extractedDirectory -File -Recurse -Force | Where-Object { $_.Extension -in @('.pfx','.p12','.key','.pvk','.dpapi') -or $_.Name -match '(?i)password' })
        Assert-Check ($privateFiles.Count -eq 0) 'Entire extracted payload contains no private key or password files'
        $driverManifestPath = Join-Path $extractedDirectory 'driver/test-signing.json'
        $driverManifest = Read-Report $driverManifestPath
        Assert-Check ($driverManifest.schemaVersion -eq 1 -and $driverManifest.scheme -ceq 'self-signed-test' -and $driverManifest.certificateFile -ceq 'Auralis-Test.cer' -and $driverManifest.certificateSha256 -ceq $driverCertificateSha256) 'Driver signing manifest matches the pinned package policy'
        Assert-Check ((Get-FileHash -LiteralPath (Join-Path $extractedDirectory 'driver/Auralis-Test.cer') -Algorithm SHA256).Hash -ceq $driverCertificateSha256) 'Public test certificate DER matches the embedded SHA256 pin'
        $helper = Join-Path $extractedDirectory 'helper/Auralis.DeviceSetup.exe'
        $signatureProcess = Invoke-ReadOnlyProcess 'validate-test-driver' $helper @('validate-package','--inf',(Join-Path $extractedDirectory 'driver/AuralisCable.inf'),'--test-signed','--test-manifest',$driverManifestPath)
        $driverSignatureReport = $signatureProcess.Stdout | ConvertFrom-Json
        [IO.File]::WriteAllText((Join-Path $resolvedOutput 'driver-signature.json'), ($driverSignatureReport | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
        Assert-Check ($driverSignatureReport.valid -eq $true -and $driverSignatureReport.signingMode -ceq 'test-self-signed' -and $driverSignatureReport.certificateSha256 -ceq $driverCertificateSha256) 'Extracted production helper cryptographically validates the pinned self-signed driver'
        Assert-Check ($driverSignatureReport.productionTrusted -eq $false -and $driverSignatureReport.systemTrustChanged -eq $false) 'Offline driver validation makes no production trust claim or system trust change'
        $environmentProcess = Invoke-ReadOnlyProcess 'check-test-environment' $helper @('check-test-environment')
        $testEnvironmentReport = $environmentProcess.Stdout | ConvertFrom-Json
        [IO.File]::WriteAllText((Join-Path $resolvedOutput 'test-environment.json'), ($testEnvironmentReport | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
        Assert-Check ($testEnvironmentReport.eligible -is [bool] -and $testEnvironmentReport.changesMade -eq $false -and $testEnvironmentReport.diagnosticOnly -eq $true -and $testEnvironmentReport.usedByInstallation -eq $false) 'Host test-signing query is read-only diagnostics and does not gate installation' ('diagnostic eligible=' + $testEnvironmentReport.eligible)
        if ($testEnvironmentReport.eligible) {
            Assert-Check ($testEnvironmentReport.secureBootEnabled -eq $false -and $testEnvironmentReport.testSigningEnabled -eq $true -and @($testEnvironmentReport.errors).Count -eq 0) 'Eligible host reports active test policy and Secure Boot off'
        }
    }

    $transportReportPath = Join-Path $resolvedOutput 'transport.json'
    $null = Invoke-ReadOnlyProcess 'probe-transport' $isolatedInstaller @('--probe-transport', '--report', $transportReportPath)
    $transportReport = Read-Report $transportReportPath
    Assert-ReadOnlyReport $transportReport 'Elevation transport probe'

    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $backend = Join-Path $extractedDirectory 'scripts\Install-Auralis.ps1'
    $planInstallPath = Join-Path $resolvedOutput 'planned-installation\Auralis'
    foreach ($counts in @(@(1, 1), @(3, 3), @(10, 10), @(3, 10))) {
        $name = 'plan-' + $counts[0] + 'x' + $counts[1]
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $backend, '-Plan', '-PayloadRoot', $extractedDirectory, '-InstallPath', $planInstallPath, '-InputCount', [string]$counts[0], '-OutputCount', [string]$counts[1])
        if ($metadata.appOnly) { $arguments += '-AppOnly' }
        if ($testSigned) { $arguments += '-TestSigned' }
        $planProcess = Invoke-ReadOnlyProcess $name $powerShell $arguments
        $plan = $planProcess.Stdout | ConvertFrom-Json
        [IO.File]::WriteAllText((Join-Path $resolvedOutput ($name + '.json')), ($plan | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
        Assert-Check ($plan.action -ceq 'install' -and $plan.inputCount -eq $counts[0] -and $plan.outputCount -eq $counts[1] -and $plan.appOnly -eq $metadata.appOnly) ($name + ': preserves independent selected channel limits and package scope')
        $expectedDeviceCount = $counts[0] + $counts[1]
        if ($metadata.appOnly) { $expectedDeviceCount = 0 }
        Assert-Check ($plan.virtualDeviceCount -eq $expectedDeviceCount -and @($plan.hardwareIds).Count -eq $expectedDeviceCount) ($name + ': virtual device plan matches package scope')
        Assert-Check (!$plan.changesDefaultAudioDevice -and !$plan.changesWindowsSecurity -and !$plan.registersAsioAutomatically) ($name + ': preserves audio defaults, Windows security and explicit ASIO registration')
        if ($testSigned) {
            Assert-Check ($plan.driverSigningMode -ceq 'test-self-signed' -and $plan.performsEnvironmentPreflight -eq $false -and $plan.driverPolicyEnforcedBy -ceq 'Windows' -and $plan.PSObject.Properties.Name -notcontains 'requiresTestSigningBoot') ($name + ': delegates test-signed driver policy to Windows without an environment preflight or boot prerequisite')
            Assert-Check ($plan.changesBootConfiguration -eq $false -and $plan.changesSecureBoot -eq $false -and $plan.importsTestCertificate -eq $false) ($name + ': read-only plan changes no boot policy, Secure Boot or certificate trust')
        }
    }
    Assert-Check (!(Test-Path -LiteralPath (Split-Path $planInstallPath -Parent))) 'Backend plans created no installation directory'

    if (!$SkipSnapshots) {
        $snapshotDirectory = Join-Path $resolvedOutput 'snapshots'
        [void](New-Item -ItemType Directory -Path $snapshotDirectory)
        $layouts = @(
            [pscustomobject]@{ Name = 'default-3x3'; Inputs = 3; Outputs = 3; Width = $null; Height = $null },
            [pscustomobject]@{ Name = 'maximum-10x10'; Inputs = 10; Outputs = 10; Width = $null; Height = $null },
            [pscustomobject]@{ Name = 'compact-10x10'; Inputs = 10; Outputs = 10; Width = 700; Height = 490 }
        )
        foreach ($layout in $layouts) {
            foreach ($state in @('options', 'progress', 'complete', 'error', 'reboot')) {
                $name = $layout.Name + '-' + $state
                $imagePath = Join-Path $snapshotDirectory ($name + '.png')
                $uiReportPath = Join-Path $snapshotDirectory ($name + '.json')
                $arguments = @('--snapshot', $imagePath, '--preview', $state, '--inputs', [string]$layout.Inputs, '--outputs', [string]$layout.Outputs, '--report', $uiReportPath)
                if ($null -ne $layout.Width) { $arguments += @('--width', [string]$layout.Width, '--height', [string]$layout.Height) }
                $null = Invoke-ReadOnlyProcess ('ui-' + $name) $isolatedInstaller $arguments
                $uiReport = Read-Report $uiReportPath
                Assert-Check ($uiReport.checksPassed -eq $true -and @($uiReport.failures).Count -eq 0 -and $uiReport.mode -ceq 'readonly-ui-preview') ($name + ': actual WPF visual tree checks passed')
                Assert-Check ($uiReport.state -ceq $state -and $uiReport.options.inputCount -eq $layout.Inputs -and $uiReport.options.outputCount -eq $layout.Outputs) ($name + ': preview preserves its state and channel selection')
                Assert-Check ((Test-Path -LiteralPath $imagePath -PathType Leaf) -and (Get-Item -LiteralPath $imagePath).Length -gt 512) ($name + ': rendered PNG exists')
                if ($null -ne $layout.Width) { Assert-Check ([Math]::Abs($uiReport.width - $layout.Width) -le 1 -and [Math]::Abs($uiReport.height - $layout.Height) -le 1) ($name + ': compact window dimensions were applied') }
                $snapshots.Add([ordered]@{ name = $name; image = $imagePath; report = $uiReportPath; width = $uiReport.width; height = $uiReport.height })
            }
        }
    }
} catch {
    $failure = $_
    if (@($checks | Where-Object { !$_.passed }).Count -eq 0) { $checks.Add([ordered]@{ name = 'Verification completed without process or report errors'; passed = $false; detail = $_.Exception.Message }) }
}
$report = [ordered]@{
    success = ($null -eq $failure)
    mode = 'readonly-single-exe-verification'
    startedAtUtc = $startedUtc
    completedAtUtc = [DateTime]::UtcNow.ToString('o')
    installer = $resolvedInstaller
    installerSha256 = $installerHash
    driverSigningMode = $driverSigningMode
    driverCertificateSha256 = $driverCertificateSha256
    driverSignature = $driverSignatureReport
    testEnvironment = $testEnvironmentReport
    isolatedInstaller = $isolatedInstaller
    output = $resolvedOutput
    checks = @($checks.ToArray())
    passed = @($checks | Where-Object { $_.passed }).Count
    failed = @($checks | Where-Object { !$_.passed }).Count
    processRuns = @($runs.ToArray())
    snapshots = @($snapshots.ToArray())
    snapshotsSkipped = [bool]$SkipSnapshots
    installed = $false
    registryChanged = $false
    devicesChanged = $false
    error = $(if ($failure) { $failure.Exception.Message } else { $null })
}
[IO.File]::WriteAllText($reportPath, ($report | ConvertTo-Json -Depth 12), (New-Object Text.UTF8Encoding($false)))
Write-Output ("{0} checks passed; {1} failed. Report: {2}" -f $report.passed, $report.failed, $reportPath)
if ($failure) { throw $failure }
$global:LASTEXITCODE = 0
