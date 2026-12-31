[CmdletBinding()]
param(
    [string]$Version = '0.4.0',
    [string]$OutputPath,
    [switch]$AppOnly,
    [switch]$TestSigned,
    [switch]$NoBuild,
    [switch]$FrameworkDependent,
    [string]$AppPublishPath,
    [string]$HelperPublishPath,
    [switch]$IncludeAsio,
    [switch]$Plan
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
if ($AppOnly -and $TestSigned) { throw 'AppOnly and TestSigned cannot be combined.' }
if ($Version -notmatch '^\d+\.\d+\.\d+([-.][A-Za-z0-9.]+)?$') { throw 'Version must have the form 0.1.0 or 0.1.0-preview.1.' }
if (!$OutputPath) { $OutputPath = Join-Path $repository ("artifacts\Auralis-$Version-win-x64" + $(if ($AppOnly) { '-app-only' } else { '' })) }
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath).TrimEnd('\')
if ($Plan) {
    [ordered]@{ action = 'package'; version = $Version; outputPath = $resolvedOutput; appOnly = [bool]$AppOnly; testSigned = [bool]$TestSigned; selfContained = !$FrameworkDependent; includesAsio = [bool]$IncludeAsio; includesAsioCorrespondingSource = [bool]$IncludeAsio; registersAsioAutomatically = $false; installsKernelDriver = $false; requiresTrustedDriverPackage = (!$AppOnly -and !$TestSigned); performsEnvironmentPreflight = $false; driverPolicyEnforcedBy = 'Windows'; targetFramework = 'net10.0-windows'; architecture = 'x64' } | ConvertTo-Json
    return
}
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$dotnet = Resolve-AuralisDotNet
if (Test-Path -LiteralPath $resolvedOutput) { throw "Output already exists; choose a new package directory: $resolvedOutput" }
$parent = [IO.Directory]::GetParent($resolvedOutput)
if ($null -eq $parent) { throw 'Unsafe package output path.' }
if (!(Test-Path -LiteralPath $parent.FullName)) { [void](New-Item -ItemType Directory -Path $parent.FullName -Force) }
[void](New-Item -ItemType Directory -Path $resolvedOutput)
try {
    $appProject = Join-Path $repository 'src\Auralis.App\Auralis.App.csproj'
    $helperProject = Join-Path $repository 'installer\Auralis.DeviceSetup\Auralis.DeviceSetup.csproj'
    if ($NoBuild) {
        $builtApp = if ($AppPublishPath) { [IO.Path]::GetFullPath($AppPublishPath) } else { Join-Path $repository 'artifacts\app' }
        $builtHelper = if ($HelperPublishPath) { [IO.Path]::GetFullPath($HelperPublishPath) } else { Join-Path $repository 'artifacts\helper' }
        foreach ($builtDirectory in @($builtApp, $builtHelper)) { if (!(Test-Path -LiteralPath $builtDirectory -PathType Container)) { throw "Missing build directory: $builtDirectory" } }
        Copy-Item -LiteralPath $builtApp -Destination (Join-Path $resolvedOutput 'app') -Recurse
        Copy-Item -LiteralPath $builtHelper -Destination (Join-Path $resolvedOutput 'helper') -Recurse
    } else {
        $selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
        & $dotnet publish $appProject -c Release -r win-x64 --self-contained $selfContained -p:UseAppHost=true -o (Join-Path $resolvedOutput 'app')
        if ($LASTEXITCODE -ne 0) { throw 'Publishing the control app failed.' }
        & $dotnet publish $helperProject -c Release -r win-x64 --self-contained $selfContained -p:UseAppHost=true -o (Join-Path $resolvedOutput 'helper')
        if ($LASTEXITCODE -ne 0) { throw 'Publishing the device helper failed.' }
    }
    foreach ($relative in @('app/Auralis.exe', 'app/Auralis.dll', 'app/Auralis.runtimeconfig.json', 'helper/Auralis.DeviceSetup.exe', 'helper/Auralis.DeviceSetup.dll', 'helper/Auralis.DeviceSetup.runtimeconfig.json')) {
        $requiredOutput = Join-Path $resolvedOutput $relative
        if (!(Test-Path -LiteralPath $requiredOutput -PathType Leaf) -or (Get-Item -LiteralPath $requiredOutput).Length -eq 0) { throw "Incomplete publish output: $relative" }
    }
    $isSelfContained = (Test-Path -LiteralPath (Join-Path $resolvedOutput 'app\coreclr.dll') -PathType Leaf) -and (Test-Path -LiteralPath (Join-Path $resolvedOutput 'helper\coreclr.dll') -PathType Leaf)
    if (!$FrameworkDependent -and !$isSelfContained) { throw 'The copied publish outputs are framework dependent. Publish self-contained outputs or use -FrameworkDependent to label the runtime prerequisite accurately.' }
    if (!$AppOnly) {
        $driverSource = Join-Path $repository 'driver\package'
        $driverDestination = Join-Path $resolvedOutput 'driver'
        [void](New-Item -ItemType Directory -Path $driverDestination)
        $driverFiles = @('AuralisCable.inf', 'AuralisCable.sys', 'AuralisCable.cat')
        if ($TestSigned) { $driverFiles += @('Auralis-Test.cer', 'test-signing.json') }
        foreach ($driverFile in $driverFiles) {
            $sourceFile = Join-Path $driverSource $driverFile
            if (!(Test-Path -LiteralPath $sourceFile -PathType Leaf)) { throw "A full package requires signed driver outputs. Missing: $sourceFile. Use -AppOnly for a clearly labelled app-only package." }
            Copy-Item -LiteralPath $sourceFile -Destination (Join-Path $driverDestination $driverFile)
        }
        $validationArguments = @('validate-package', '--inf', (Join-Path $driverDestination 'AuralisCable.inf'))
        if ($TestSigned) { $validationArguments += @('--test-signed', '--test-manifest', (Join-Path $driverDestination 'test-signing.json')) }
        & $dotnet (Join-Path $resolvedOutput 'helper\Auralis.DeviceSetup.dll') @validationArguments
        if ($LASTEXITCODE -ne 0) { throw 'Refusing to package an untrusted or incomplete driver.' }
    }
    [void](New-Item -ItemType Directory -Path (Join-Path $resolvedOutput 'scripts'))
    foreach ($script in @('Install-Auralis.ps1', 'Uninstall-Auralis.ps1', 'TestCertificate.ps1', 'Auralis.Upgrade.ps1', 'Auralis.Update.ps1')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination (Join-Path $resolvedOutput ('scripts\' + $script)) }
    if ($IncludeAsio) {
        . (Join-Path $PSScriptRoot 'Package-AsioPayload.ps1')
        Copy-AuralisAsioPayload -Repository $repository -PackagePath $resolvedOutput
    }
    $launcher = '@echo off' + "`r`n" + 'powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0scripts\Install-Auralis.ps1" -Wizard' + $(if ($AppOnly) { ' -AppOnly' } elseif ($TestSigned) { ' -TestSigned' } else { '' }) + "`r`n"
    [IO.File]::WriteAllText((Join-Path $resolvedOutput 'Setup.cmd'), $launcher, [Text.Encoding]::ASCII)
    $mode = if ($AppOnly) { 'APP AND ENGINE ONLY - no virtual audio driver is included.' } elseif ($TestSigned) { 'FULL SELF-SIGNED PACKAGE - self-signed driver included. This is not a Microsoft production-signed driver.' } else { 'FULL PACKAGE - signed virtual audio driver included.' }
    $trustReadme = if ($TestSigned) { 'Setup requires explicit consent to add this package public certificate to LocalMachine Root and TrustedPublisher. Only entries added by this installation are removed on rollback/uninstall. Setup calls Windows device installation directly and reports the actual result; no boot-policy preflight blocks installation.' } else { 'Windows audio defaults and security settings are never changed by setup.' }
    $readme = @"
Auralis $Version (Windows x64)
$mode

$(if ($isSelfContained) { 'Includes the .NET 10 runtime; no separate runtime installation is required.' } else { 'Requires .NET 10 Desktop Runtime (x64).' })
Run Setup.cmd to choose 1-10 virtual inputs and 1-10 output buses (default 3 each).
An existing installation updates in place at its original path, preserving per-user scenes and settings.
Keep or increase the existing channel limits when updating. The installer normally exits the old Auralis app before replacing files.
Existing virtual devices are updated in place; only newly selected channels create additional device instances.
If an update fails, setup restores the previous app and records the actual driver recovery result. Do not delete any retained recovery folders.
Full setup requires administrator approval and a trusted signed driver.
App-only setup stores channel limits but creates no virtual audio devices.
$(if ($IncludeAsio) { 'Optional native ASIO components, GPLv3 notices, and complete corresponding source are included. ASIO registration is a separate explicit step; see asio/README.md.' } else { 'Optional native ASIO components are not included in this package.' })
Start the installed app from the Start menu. The audio engine starts automatically.
The close button keeps audio running in the system tray; use the tray Exit command to stop.
Optional system-sound routing is off by default and can be enabled in Audio Settings.
To uninstall, run the installed scripts\Uninstall-Auralis.ps1 from PowerShell.
Uninstallation preserves per-user profiles and Windows audio defaults.
$trustReadme

Command line plan, without installing:
powershell.exe -NoProfile -File scripts\Install-Auralis.ps1 -Plan -InputCount 3 -OutputCount 3$(if ($AppOnly) { ' -AppOnly' } elseif ($TestSigned) { ' -TestSigned' } else { '' })

Command line install:
powershell.exe -NoProfile -File scripts\Install-Auralis.ps1 -InputCount 3 -OutputCount 3$(if ($AppOnly) { ' -AppOnly' } elseif ($TestSigned) { ' -TestSigned -TrustTestCertificate' } else { '' })

Package signatures are verified before installation. Windows determines whether
the kernel driver is eligible to load. Certificate trust does not replace that
decision, and setup does not change Windows boot security settings.
"@
    [IO.File]::WriteAllText((Join-Path $resolvedOutput 'README.txt'), $readme, (New-Object Text.UTF8Encoding($false)))
    $certificateHash = $null
    if ($TestSigned) { $certificateHash = (Get-Content -LiteralPath (Join-Path $resolvedOutput 'driver/test-signing.json') -Raw -Encoding UTF8 | ConvertFrom-Json).certificateSha256 }
    [ordered]@{ version = $Version; appOnly = [bool]$AppOnly; driverSigningMode = $(if ($AppOnly) { 'none' } elseif ($TestSigned) { 'test-self-signed' } else { 'trusted' }); driverCertificateSha256 = $certificateHash; selfContained = $isSelfContained; includesAsio = [bool]$IncludeAsio; asioRegisteredAutomatically = $false; targetFramework = 'net10.0-windows'; architecture = 'x64'; inputCountDefault = 3; outputCountDefault = 3; inputCountMaximum = 10; outputCountMaximum = 10; builtAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $resolvedOutput 'package.json') -Encoding UTF8
    Write-Output "Package created: $resolvedOutput"
} catch {
    Write-Warning "Package generation failed. Partial files were retained for diagnosis: $resolvedOutput"
    throw
}
