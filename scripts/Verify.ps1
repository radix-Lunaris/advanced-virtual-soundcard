[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [switch]$IncludeNative,
    [switch]$IncludeAsio
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$dotNet = Resolve-AuralisDotNet

# Each console verification project returns a failing exit code on assertions.
# Keep execution sequential: projects share the Core build output.
$verificationProjects = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'tests') -Directory |
    ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj' -File } |
    Sort-Object FullName)
if ($verificationProjects.Count -eq 0) { throw 'No verification projects were found.' }
foreach ($project in $verificationProjects) {
    & $dotNet run --project $project.FullName --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Verification failed: $($project.BaseName)" }
}
& $dotNet run --project (Join-Path $projectRoot 'tests\Auralis.ControlVerification\UiSmoke\Auralis.ControlUiSmoke.csproj') --configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw 'Control / network workspace interaction verification failed.' }
& (Join-Path $projectRoot 'installer\tests\Verify-Installer.ps1')
if ($LASTEXITCODE -ne 0) { throw 'Nonprivileged installer verification failed.' }
& $dotNet build (Join-Path $projectRoot 'installer\Auralis.DeviceSetup\Auralis.DeviceSetup.csproj') --configuration $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw 'Building the device helper verification target failed.' }
& (Join-Path $projectRoot 'installer\Auralis.DeviceSetup\Verify-Helper.ps1') -DotNet $dotNet -Configuration $Configuration
& (Join-Path $projectRoot 'installer\tests\Verify-UninstallPlan.ps1')
$appProject = Join-Path $projectRoot 'src\Auralis.App\Auralis.App.csproj'
foreach ($count in @(1,3,10)) {
    & $dotNet run --project $appProject --configuration $Configuration -- --smoke-test --smoke-inputs $count --smoke-outputs $count --smoke-layout --smoke-workspaces
    if ($LASTEXITCODE -ne 0) { throw "Desktop / workspace smoke check failed for $count inputs and $count buses." }
}
& $dotNet run --project $appProject --configuration $Configuration -- --smoke-test --smoke-inputs 3 --smoke-outputs 10 --smoke-layout --smoke-workspaces
if ($LASTEXITCODE -ne 0) { throw 'Desktop / workspace smoke check failed for asymmetric 3-input / 10-bus configuration.' }
& $dotNet run --project $appProject --configuration $Configuration -- --smoke-test --smoke-inputs 3 --smoke-outputs 3 --smoke-mixed-buses --smoke-layout --smoke-workspaces
if ($LASTEXITCODE -ne 0) { throw 'Desktop / workspace smoke check failed for mixed A/B buses.' }
if ($IncludeNative) {
    & (Join-Path $projectRoot 'driver\tests\run-tests.cmd')
    if ($LASTEXITCODE -ne 0) { throw 'Native PCM transport verification failed.' }
}
if ($IncludeAsio) {
    & (Join-Path $PSScriptRoot 'Build-Asio.ps1') -Test
    if ($LASTEXITCODE -ne 0) { throw 'ASIO native conversion / virtual-driver verification failed.' }
    & $dotNet run --project (Join-Path $projectRoot 'src\Auralis.Asio.Verification\Auralis.Asio.Verification.csproj') --configuration $Configuration -- (Join-Path $projectRoot 'artifacts\asio\Auralis.AsioHost.exe')
    if ($LASTEXITCODE -ne 0) { throw 'ASIO managed bridge / true insert verification failed.' }
    & (Join-Path $projectRoot 'tests\asio\review\Run-BridgeReview.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Independent ASIO bridge boundary review failed.' }
    & $dotNet run --project (Join-Path $projectRoot 'tests\asio\review\LifecycleReview.csproj') --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'ASIO host cleanup failure-path review failed.' }
}
Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1' | ForEach-Object {
    $parseTokens = $null
    $parseErrors = $null
    [void][Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$parseTokens, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) { throw ($parseErrors | Out-String) }
}
Write-Host 'PowerShell syntax and application checks passed.'
