[CmdletBinding()]
param([string]$HelperPath, [string]$PackagePath, [string]$AsioPayloadPath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$installer = Join-Path $repository 'scripts\Install-Auralis.ps1'
$passed = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "FAIL: $Message" }
    $script:passed++
    Write-Output "PASS: $Message"
}
foreach ($name in @('Install-Auralis.ps1', 'Uninstall-Auralis.ps1', 'Package-Auralis.ps1', 'Package-AsioPayload.ps1', 'Register-Asio.ps1', 'Auralis.Upgrade.ps1', 'Auralis.Update.ps1')) {
    $tokens = $null; $errors = $null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $repository ('scripts\' + $name)), [ref]$tokens, [ref]$errors)
    Assert-True (@($errors).Count -eq 0) "PowerShell syntax: $name"
}
$plan = (& $installer -Plan | Out-String | ConvertFrom-Json)
Assert-True ($plan.inputCount -eq 3 -and $plan.outputCount -eq 3 -and $plan.virtualDeviceCount -eq 6) 'Default plan creates three input and three output devices'
Assert-True (@($plan.hardwareIds).Count -eq 6 -and $plan.hardwareIds[0] -ceq 'ROOT\AuralisCable_Input01' -and $plan.hardwareIds[5] -ceq 'ROOT\AuralisCable_Bus03') 'Default plan selects exact scoped model hardware IDs'
Assert-True (!$plan.changesDefaultAudioDevice -and !$plan.changesWindowsSecurity) 'Plan leaves audio defaults and Windows security unchanged'
Assert-True (!$plan.performsEnvironmentPreflight -and $plan.driverPolicyEnforcedBy -ceq 'Windows' -and $plan.PSObject.Properties.Name -notcontains 'requiresTestSigningBoot') 'Install plan delegates driver policy to Windows without a boot-mode prerequisite or environment preflight'
Assert-True (!$plan.registersAsioAutomatically) 'Setup does not automatically register ASIO'
Assert-True ($plan.supportsInPlaceUpdate -and $plan.preservesUserProfiles -and !$plan.updateAllowsQuotaReduction) 'Install plan supports in-place updates while preserving profiles and existing channel limits'
Assert-True ($plan.uninstallRegistryKey -ceq 'HKLM64\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Auralis') 'Install plan declares its one fixed 64-bit Windows uninstall entry'
# Load only selected function definitions from the AST, never the installer
# body. Registration checks below do not open writable registry keys.
$installerAst = [Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$null)
foreach ($functionName in @('Quote-Argument', 'Invoke-AuralisDeviceInstall', 'Get-UninstallRegistrationValues')) {
    $definition = $installerAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $functionName }, $true)
    if ($null -eq $definition) { throw "Missing installer function: $functionName" }
    . ([scriptblock]::Create($definition.Extent.Text))
}
# Exercise only the extracted process wrapper. The child is a Windows
# PowerShell 5.1 fixture that writes UTF-8 bytes and exits; it cannot install
# a device, import a certificate, or change the host configuration.
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('Auralis 进程 夹具 ' + [Guid]::NewGuid().ToString('N'))
$fixturePath = Join-Path $fixtureRoot '原生 helper 输出.ps1'
$fixtureCreated = $false
$fixtureDirectoryCreated = $false
try {
    if (Test-Path -LiteralPath $fixtureRoot) { throw 'The unique native-process fixture directory already exists.' }
    [void][IO.Directory]::CreateDirectory($fixtureRoot)
    $fixtureDirectoryCreated = $true
    $fixtureSource = @'
param([string]$Case, [string]$EchoValue)
$ErrorActionPreference = 'Stop'
$encoding = New-Object Text.UTF8Encoding($false)
$stdout = [Console]::OpenStandardOutput()
$stderr = [Console]::OpenStandardError()
function Write-FixtureBytes([IO.Stream]$Stream, [string]$Value) {
    $bytes = $encoding.GetBytes($Value)
    $Stream.Write($bytes, 0, $bytes.Length)
    $Stream.Flush()
}
switch ($Case) {
    'success' {
        Write-FixtureBytes $stdout (([ordered]@{ installed = $false; message = '中文成功'; argument = $EchoValue } | ConvertTo-Json -Compress) + "`r`n")
        exit 0
    }
    'diagnostic' {
        Write-FixtureBytes $stderr "只读诊断：允许标准错误流。`r`n第二行保留。`r`n"
        Write-FixtureBytes $stdout (([ordered]@{ installed = $false; message = '成功伴诊断'; argument = $EchoValue } | ConvertTo-Json -Compress) + "`r`n")
        exit 0
    }
    'failure' {
        $detail = [string]::Join("`r`n", @(1..2048 | ForEach-Object { '中文长错误第{0:0000}行：Windows 拒绝了驱动，错误码 577 (0x00000241)，保持完整诊断。' -f $_ }))
        # Either stream exceeds a native pipe buffer. A reader that drains
        # stdout before starting stderr would hang on this write order.
        Write-FixtureBytes $stderr ("设备安装失败：错误码 577 (0x00000241)。`r`n" + $detail + "`r`n末行：真实驱动错误结束。`r`n")
        Write-FixtureBytes $stdout ('stdout-must-not-replace-stderr-' * 8192)
        exit 37
    }
    'stdout-failure' {
        Write-FixtureBytes $stdout "仅标准输出包含失败详情：错误码 87。`r`n"
        exit 23
    }
    'empty-failure' { exit 19 }
    default { exit 91 }
}
'@
    # Own the exact prospective file before writing so even a partial I/O
    # failure is cleaned up inside this newly created private fixture folder.
    $fixtureCreated = $true
    [IO.File]::WriteAllText($fixturePath, $fixtureSource, (New-Object Text.UTF8Encoding($true)))
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $fixtureArgument = "中文 参数 O'Brien"
    $fixtureArguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $fixturePath)
    $successResult = Invoke-AuralisDeviceInstall $windowsPowerShell ($fixtureArguments + @('-Case', 'success', '-EchoValue', $fixtureArgument))
    $successOutput = $successResult.Output | ConvertFrom-Json
    Assert-True ($successResult.ExitCode -eq 0 -and !$successOutput.installed -and $successOutput.message -ceq '中文成功' -and $successOutput.argument -ceq $fixtureArgument -and [string]::IsNullOrEmpty($successResult.Diagnostics)) 'Native process wrapper reads successful JSON and preserves Chinese, spaces, and apostrophes through a Chinese fixture path'
    $diagnosticResult = Invoke-AuralisDeviceInstall $windowsPowerShell ($fixtureArguments + @('-Case', 'diagnostic', '-EchoValue', $fixtureArgument))
    $diagnosticOutput = $diagnosticResult.Output | ConvertFrom-Json
    Assert-True ($diagnosticResult.ExitCode -eq 0 -and $diagnosticOutput.message -ceq '成功伴诊断' -and $diagnosticOutput.argument -ceq $fixtureArgument -and $diagnosticResult.Diagnostics -ceq "只读诊断：允许标准错误流。`r`n第二行保留。`r`n") 'Native process wrapper preserves stderr diagnostics on exit zero without converting them into a failure'
    $failureMessage = $null
    try { $null = Invoke-AuralisDeviceInstall $windowsPowerShell ($fixtureArguments + @('-Case', 'failure')) } catch { $failureMessage = $_.Exception.Message }
    $expectedDetail = [string]::Join("`r`n", @(1..2048 | ForEach-Object { '中文长错误第{0:0000}行：Windows 拒绝了驱动，错误码 577 (0x00000241)，保持完整诊断。' -f $_ }))
    $expectedFailure = "Windows driver installation failed (helper exit 37).`n设备安装失败：错误码 577 (0x00000241)。`r`n" + $expectedDetail + "`r`n末行：真实驱动错误结束。"
    Assert-True ($failureMessage -ceq $expectedFailure -and $failureMessage.Length -gt 100000 -and !$failureMessage.Contains('stdout-must-not-replace-stderr')) 'Native process wrapper drains both large streams and reports the exact helper exit code and complete multiline Chinese stderr'
    $fallbackMessage = $null
    try { $null = Invoke-AuralisDeviceInstall $windowsPowerShell ($fixtureArguments + @('-Case', 'stdout-failure')) } catch { $fallbackMessage = $_.Exception.Message }
    Assert-True ($fallbackMessage -ceq "Windows driver installation failed (helper exit 23).`n仅标准输出包含失败详情：错误码 87。") 'Native process wrapper uses actual stdout details when a failing helper has no stderr'
    $emptyFailureMessage = $null
    try { $null = Invoke-AuralisDeviceInstall $windowsPowerShell ($fixtureArguments + @('-Case', 'empty-failure')) } catch { $emptyFailureMessage = $_.Exception.Message }
    Assert-True ($emptyFailureMessage -ceq "Windows driver installation failed (helper exit 19).`nThe device helper returned no additional details.") 'Native process wrapper retains the exit code when a failing helper has no output'
} finally {
    # Remove only the exact file and empty directory created by this test.
    if ($fixtureCreated -and [IO.File]::Exists($fixturePath)) { [IO.File]::Delete($fixturePath) }
    if ($fixtureDirectoryCreated -and [IO.Directory]::Exists($fixtureRoot)) { [IO.Directory]::Delete($fixtureRoot, $false) }
}
Assert-True (!(Test-Path -LiteralPath $fixtureRoot)) 'Native process fixtures are removed without recursive or wildcard cleanup'
$registrationId = [Guid]::NewGuid().ToString('D')
$registrationPath = Join-Path ([IO.Path]::GetPathRoot($repository)) 'Program Files\Auralis'
$registration = Get-UninstallRegistrationValues $registrationId $registrationPath '0.2.0' 123456
$expectedCommand = '"' + (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') + '" -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $registrationPath 'scripts\Uninstall-Auralis.ps1') + '"'
Assert-True ($registration.UninstallString -ceq $expectedCommand -and $registration.AuralisInstallationId -ceq $registrationId -and $registration.InstallLocation -ceq $registrationPath) 'Windows uninstall command quotes both absolute paths and records installation ownership'
Assert-True ($registration.DisplayName -ceq 'Auralis' -and $registration.DisplayVersion -ceq '0.2.0' -and $registration.EstimatedSize -eq 123456 -and $registration.NoModify -eq 1 -and $registration.NoRepair -eq 1 -and !$registration.Contains('WindowsInstaller') -and !$registration.Contains('QuietUninstallString')) 'Uninstall display metadata describes supported actions without claiming MSI or silent uninstall support'
$quoteRejected = $false
try { $null = Get-UninstallRegistrationValues $registrationId ($registrationPath + '"injection') '0.2.0' 1 } catch { $quoteRejected = $true }
Assert-True $quoteRejected 'Uninstall command rejects quotation marks in an argument'
foreach ($scriptName in @('Install-Auralis.ps1', 'Uninstall-Auralis.ps1')) {
    $scriptAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repository ('scripts\' + $scriptName)), [ref]$null, [ref]$null)
    $definition = $scriptAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-UninstallRegistrationOwnership' }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
    Assert-UninstallRegistrationOwnership $registrationId ($registrationPath.ToUpperInvariant() + '\') $registrationId $registrationPath
    Assert-True $true "$scriptName accepts only matching uninstall ownership with canonical folder comparison"
    foreach ($foreign in @(@([Guid]::NewGuid().ToString('D'), $registrationPath), @($registrationId, ($registrationPath + '-foreign')), @('', $registrationPath), @($registrationId, ''))) {
        $foreignRejected = $false
        try { Assert-UninstallRegistrationOwnership $foreign[0] $foreign[1] $registrationId $registrationPath } catch { $foreignRejected = $_.Exception.Message -match 'belongs to another installation' }
        Assert-True $foreignRejected "$scriptName preserves foreign or missing uninstall ownership ($($foreign[0]), $($foreign[1]))"
    }
}
$packagePlanDirectory = Join-Path $repository ('artifacts\plan-only-' + [Guid]::NewGuid().ToString('N'))
$packagePlan = (& (Join-Path $repository 'scripts\Package-Auralis.ps1') -Plan -AppOnly -IncludeAsio -OutputPath $packagePlanDirectory | Out-String | ConvertFrom-Json)
Assert-True ($packagePlan.appOnly -and $packagePlan.selfContained -and $packagePlan.targetFramework -ceq 'net10.0-windows') 'Package plan defaults to a self-contained .NET 10 app'
Assert-True ($packagePlan.includesAsioCorrespondingSource -and !$packagePlan.registersAsioAutomatically -and !$packagePlan.installsKernelDriver) 'Optional ASIO packaging requires source and performs no registration or kernel installation'
Assert-True (!(Test-Path -LiteralPath $packagePlanDirectory)) 'Package plan does not create output directories'
# The test-signing contracts must be inspectable with no package payload,
# certificate import, elevation, output directory, or boot-setting change.
$testContractRoot = Join-Path $repository ('artifacts\test-signing-contract-' + [Guid]::NewGuid().ToString('N'))
$testInstallPath = Join-Path $testContractRoot 'Auralis'
$missingPayloadPath = Join-Path $testContractRoot 'missing-payload'
$testPlanArguments = @{ Plan = $true; TestSigned = $true; InstallPath = $testInstallPath; PayloadRoot = $missingPayloadPath }
$testSignedPlan = (& $installer @testPlanArguments | Out-String | ConvertFrom-Json)
Assert-True (!$testSignedPlan.appOnly -and $testSignedPlan.driverSigningMode -ceq 'test-self-signed' -and !$testSignedPlan.performsEnvironmentPreflight -and $testSignedPlan.driverPolicyEnforcedBy -ceq 'Windows' -and $testSignedPlan.PSObject.Properties.Name -notcontains 'requiresTestSigningBoot' -and $testSignedPlan.virtualDeviceCount -eq 6) 'Test-signed install plan declares full driver mode with Windows enforcing policy during installation'
Assert-True (!$testSignedPlan.importsTestCertificate -and !$testSignedPlan.changesWindowsSecurity) 'Test-signed plan without consent does not request certificate trust'
Assert-True (!$testSignedPlan.changesBootConfiguration -and !$testSignedPlan.changesSecureBoot -and !$testSignedPlan.changesDefaultAudioDevice) 'Test-signed plan never changes BCD, Secure Boot, or default audio devices'
$testTrustPlan = (& $installer @testPlanArguments -TrustTestCertificate | Out-String | ConvertFrom-Json)
Assert-True ($testTrustPlan.importsTestCertificate -and $testTrustPlan.changesWindowsSecurity -and $testTrustPlan.driverSigningMode -ceq 'test-self-signed') 'Explicit test-certificate consent is accurately declared as a trust and Windows security change'
Assert-True (!$testTrustPlan.performsEnvironmentPreflight -and $testTrustPlan.driverPolicyEnforcedBy -ceq 'Windows' -and $testTrustPlan.PSObject.Properties.Name -notcontains 'requiresTestSigningBoot' -and !$testTrustPlan.changesBootConfiguration -and !$testTrustPlan.changesSecureBoot -and !$testTrustPlan.changesDefaultAudioDevice) 'Consenting test-signed plan delegates policy to Windows and leaves BCD, Secure Boot, and audio defaults unchanged'
Assert-True (!(Test-Path -LiteralPath $testContractRoot)) 'Both test-signed install plans leave the missing payload and installation folders absent'
foreach ($invalidCombination in @(
    @{ Name = 'AppOnly with TestSigned'; Arguments = @{ AppOnly = $true; TestSigned = $true }; Error = 'AppOnly cannot request test-driver trust.' },
    @{ Name = 'AppOnly with TrustTestCertificate'; Arguments = @{ AppOnly = $true; TrustTestCertificate = $true }; Error = 'AppOnly cannot request test-driver trust.' },
    @{ Name = 'AppOnly with both test-signing flags'; Arguments = @{ AppOnly = $true; TestSigned = $true; TrustTestCertificate = $true }; Error = 'AppOnly cannot request test-driver trust.' },
    @{ Name = 'TrustTestCertificate without TestSigned'; Arguments = @{ TrustTestCertificate = $true }; Error = 'TrustTestCertificate requires TestSigned.' }
)) {
    $rejectionMessage = $null
    $invalidArguments = $invalidCombination.Arguments
    try { $null = & $installer -Plan -InstallPath $testInstallPath -PayloadRoot $missingPayloadPath @invalidArguments } catch { $rejectionMessage = $_.Exception.Message }
    Assert-True ($rejectionMessage -ceq $invalidCombination.Error) ("Install rejects {0} before reading a payload or installing" -f $invalidCombination.Name)
}
$consentRejection = $null
try { $null = & $installer -TestSigned -InstallPath $testInstallPath -PayloadRoot $missingPayloadPath } catch { $consentRejection = $_.Exception.Message }
Assert-True ($consentRejection -ceq 'Explicit consent is required: use the EXE checkbox or -TestSigned -TrustTestCertificate to trust this package certificate in LocalMachine Root and TrustedPublisher.') 'Real test-signed invocation without consent rejects before attempting to read missing package metadata'
Assert-True (!(Test-Path -LiteralPath $testContractRoot)) 'Rejected test-signing combinations and unconsented invocation create no payload or installation artifacts'
$testPackageDirectory = Join-Path $testContractRoot 'package'
$testPackagePlan = (& (Join-Path $repository 'scripts\Package-Auralis.ps1') -Plan -TestSigned -IncludeAsio -OutputPath $testPackageDirectory | Out-String | ConvertFrom-Json)
Assert-True (!$testPackagePlan.appOnly -and $testPackagePlan.testSigned -and !$testPackagePlan.performsEnvironmentPreflight -and $testPackagePlan.driverPolicyEnforcedBy -ceq 'Windows' -and $testPackagePlan.PSObject.Properties.Name -notcontains 'requiresTestSigningBoot' -and !$testPackagePlan.requiresTrustedDriverPackage) 'Test-signed package plan delegates policy to Windows without declaring a boot prerequisite or production driver trust'
Assert-True ($testPackagePlan.outputPath -ceq $testPackageDirectory -and $testPackagePlan.selfContained -and $testPackagePlan.includesAsioCorrespondingSource -and !$testPackagePlan.registersAsioAutomatically -and !$testPackagePlan.installsKernelDriver) 'Test-signed package plan accurately declares output, runtime, ASIO source, and no installation side effects'
$rejectionMessage = $null
try { $null = & (Join-Path $repository 'scripts\Package-Auralis.ps1') -Plan -AppOnly -TestSigned -OutputPath $testPackageDirectory } catch { $rejectionMessage = $_.Exception.Message }
Assert-True ($rejectionMessage -ceq 'AppOnly and TestSigned cannot be combined.') 'Package plan rejects AppOnly combined with TestSigned'
Assert-True (!(Test-Path -LiteralPath $testContractRoot)) 'Test-signed package plan and rejected combination produce no files or directories'
$minimum = (& $installer -Plan -InputCount 1 -OutputCount 1 | Out-String | ConvertFrom-Json)
$maximum = (& $installer -Plan -InputCount 10 -OutputCount 10 | Out-String | ConvertFrom-Json)
Assert-True ($minimum.virtualDeviceCount -eq 2 -and $maximum.virtualDeviceCount -eq 20) 'Minimum and maximum channel limits are accepted'
$appOnly = (& $installer -Plan -AppOnly -InputCount 10 -OutputCount 10 | Out-String | ConvertFrom-Json)
Assert-True ($appOnly.appOnly -and $appOnly.virtualDeviceCount -eq 0) 'App-only plan creates no virtual devices'
foreach ($invalid in @(0, 11)) {
    $rejected = $false
    try { $null = & $installer -Plan -InputCount $invalid } catch { $rejected = $true }
    Assert-True $rejected "Reject input count $invalid"
    $rejected = $false
    try { $null = & $installer -Plan -OutputCount $invalid } catch { $rejected = $true }
    Assert-True $rejected "Reject output count $invalid"
}
$rejected = $false
try { $null = & $installer -Plan -InstallPath ([IO.Path]::GetPathRoot($repository)) } catch { $rejected = $true }
Assert-True $rejected 'Reject installing directly in a volume root'
if ($HelperPath) {
    $helper = [IO.Path]::GetFullPath($HelperPath)
    if (Test-Path -LiteralPath (Join-Path (Split-Path $helper -Parent) 'coreclr.dll')) {
        $helperProcessPath = $helper
        $helperProcessPrefix = @()
        $helperPlan = & $helper plan --input-count 10 --output-count 10 | Out-String | ConvertFrom-Json
    } else {
        . (Join-Path $repository 'scripts\Resolve-DotNet.ps1')
        $dotnet = Resolve-AuralisDotNet
        $helperProcessPath = $dotnet
        $helperProcessPrefix = @([IO.Path]::ChangeExtension($helper, '.dll'))
        $helperPlan = & $dotnet ([IO.Path]::ChangeExtension($helper, '.dll')) plan --input-count 10 --output-count 10 | Out-String | ConvertFrom-Json
    }
    Assert-True ($LASTEXITCODE -eq 0 -and @($helperPlan.devices).Count -eq 20) 'Device helper produces twenty scoped devices at maximum limits'
    $ids = @($helperPlan.devices | ForEach-Object { $_.instanceId })
    Assert-True (@($ids | Select-Object -Unique).Count -eq 20) 'Device plan uses distinct stable instance IDs'
    $allowedIds = @()
    foreach ($index in 1..10) { $allowedIds += ('ROOT\AuralisCable\Input{0:00}' -f $index); $allowedIds += ('ROOT\AuralisCable\Bus{0:00}' -f $index) }
    Assert-True (@($ids | Where-Object { $allowedIds -cnotcontains $_ }).Count -eq 0) 'Every device ID belongs to the explicit Auralis allowlist'
    $hardwareIds = @($helperPlan.devices | ForEach-Object { $_.hardwareId })
    Assert-True (@($hardwareIds | Select-Object -Unique).Count -eq 20 -and $hardwareIds[0] -ceq 'ROOT\AuralisCable_Input01' -and $hardwareIds[19] -ceq 'ROOT\AuralisCable_Bus10') 'Helper maps distinct model hardware IDs to the twenty stable instances'
    $unicodeHelperError = $null
    try { $null = Invoke-AuralisDeviceInstall $helperProcessPath ($helperProcessPrefix + @('plan', '--中文目录', 'ignored')) } catch { $unicodeHelperError = $_.Exception.Message }
    Assert-True ($unicodeHelperError -and $unicodeHelperError.Contains('helper exit 1') -and $unicodeHelperError.Contains('Unexpected option: --中文目录')) 'Real helper read-only option rejection preserves Unicode stderr through the native process wrapper'
}
if ($PackagePath) {
    $package = [IO.Path]::GetFullPath($PackagePath)
    foreach ($relative in @('Setup.cmd', 'app\Auralis.exe', 'app\Auralis.runtimeconfig.json', 'helper\Auralis.DeviceSetup.exe', 'scripts\Install-Auralis.ps1', 'scripts\Uninstall-Auralis.ps1', 'package.json')) {
        Assert-True (Test-Path -LiteralPath (Join-Path $package $relative) -PathType Leaf) "Package includes $relative"
    }
    $metadata = Get-Content -LiteralPath (Join-Path $package 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($metadata.inputCountDefault -eq 3 -and $metadata.outputCountDefault -eq 3 -and $metadata.inputCountMaximum -eq 10 -and $metadata.outputCountMaximum -eq 10) 'Package declares channel defaults and maximums'
    if ($metadata.PSObject.Properties.Name -contains 'includesAsio' -and $metadata.includesAsio) { $AsioPayloadPath = $package }
}
if ($AsioPayloadPath) {
    $payload = [IO.Path]::GetFullPath($AsioPayloadPath)
    foreach ($relative in @('asio/Auralis.AsioHost.exe', 'asio/Auralis.VirtualAsio.dll', 'asio/payload.json', 'asio/README.md', 'scripts/Register-Asio.ps1', 'licenses/asio/GPL-3.0.txt', 'licenses/asio/Steinberg-ASIO-SDK-LICENSE.txt', 'licenses/asio/NOTICE.txt', 'source/Auralis.Asio-Corresponding-Source.zip')) {
        Assert-True (Test-Path -LiteralPath (Join-Path $payload $relative) -PathType Leaf) "Optional ASIO payload includes $relative"
    }
    $asioMetadata = Get-Content -LiteralPath (Join-Path $payload 'asio/payload.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($asioMetadata.license -ceq 'GPL-3.0-only' -and !$asioMetadata.registeredAutomatically) 'ASIO payload declares its license and manual registration requirement'
    foreach ($name in @('Auralis.AsioHost.exe', 'Auralis.VirtualAsio.dll')) {
        Assert-True ((Get-FileHash -LiteralPath (Join-Path $payload ('asio/' + $name)) -Algorithm SHA256).Hash -ceq $asioMetadata.binaries.$name) "ASIO binary integrity: $name"
    }
    Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $payload 'asio') -File | Where-Object { $_.Extension -in @('.obj', '.lib', '.exp') -or $_.Name -eq 'VirtualDriverTest.exe' }).Count -eq 0) 'ASIO payload excludes native build and test artifacts'
    $sourceArchivePath = Join-Path $payload $asioMetadata.sourceArchive
    Assert-True ((Get-FileHash -LiteralPath $sourceArchivePath -Algorithm SHA256).Hash -ceq $asioMetadata.sourceSha256) 'Corresponding source archive matches its manifest hash'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($sourceArchivePath)
    try {
        $entries = @{}
        foreach ($entry in $archive.Entries) { $entries[$entry.FullName.Replace([char]92, [char]47)] = $entry }
        $requiredSourceFiles = @('scripts/Build-Asio.ps1', 'scripts/Get-AsioSdk.ps1', 'scripts/Register-Asio.ps1', 'tools/asio/asiosdk.zip', 'docs/asio.md')
        $nativeSourcePath = Join-Path $repository 'src/Auralis.Asio'
        foreach ($file in Get-ChildItem -LiteralPath $nativeSourcePath -Recurse -File) { $requiredSourceFiles += 'src/Auralis.Asio/' + $file.FullName.Substring($nativeSourcePath.Length).TrimStart([char]92, [char]47).Replace([char]92, [char]47) }
        foreach ($relative in $requiredSourceFiles) {
            $entryName = 'Source/' + $relative
            if (!$entries.ContainsKey($entryName)) { throw "Missing corresponding source: $entryName" }
            $stream = $entries[$entryName].Open()
            $sha256 = [Security.Cryptography.SHA256]::Create()
            try { $hash = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '') } finally { $sha256.Dispose(); $stream.Dispose() }
            if ($hash -cne (Get-FileHash -LiteralPath (Join-Path $repository $relative) -Algorithm SHA256).Hash) { throw "Corresponding source differs from the package build input: $relative" }
        }
        Assert-True ($requiredSourceFiles.Count -gt 5) 'Corresponding source preserves every native source file, scripts, documentation and pinned SDK byte for byte'
        Assert-True ($asioMetadata.sdkSha256 -ceq 'EF5C3D2D6CE0EE83ADFD90DAD9FC1C77A7E0E82E46218312FF610919503D8DA6') 'Corresponding source pins the reviewed original ASIO 2.3.5 SDK archive'
    } finally { $archive.Dispose() }
    $registrationPlan = & (Join-Path $payload 'scripts/Register-Asio.ps1') -Plan
    $unregistrationPlan = & (Join-Path $payload 'scripts/Register-Asio.ps1') -Plan -Unregister
    Assert-True (!$registrationPlan.ChangesMade -and !$unregistrationPlan.ChangesMade -and $registrationPlan.Operation -eq 'Register' -and $unregistrationPlan.Operation -eq 'Unregister') 'Explicit ASIO registration and unregistration plans perform no changes'
}
Write-Output "$passed installer checks passed. No system audio devices were installed or removed."
