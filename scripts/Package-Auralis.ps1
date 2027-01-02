[CmdletBinding()]
param(
    [string]$Version,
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
. (Join-Path $PSScriptRoot 'Auralis.Version.ps1')
if (!$Version) { $Version = Get-AuralisSourceVersion }
if ($AppOnly -and $TestSigned) { throw 'AppOnly and TestSigned cannot be combined.' }
if ($Version -notmatch '^[0-9]+[.][0-9]+[.][0-9]+(?:-[0-9A-Za-z.-]+)?(?:[+][0-9A-Za-z.-]+)?$') { throw 'Version must have the form 0.1.0 or 0.1.0-preview.1.' }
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
        & $dotnet publish $appProject -c Release -r win-x64 --self-contained $selfContained -p:UseAppHost=true ("-p:Version=$Version") -o (Join-Path $resolvedOutput 'app')
        if ($LASTEXITCODE -ne 0) { throw 'Publishing the control app failed.' }
        & $dotnet publish $helperProject -c Release -r win-x64 --self-contained $selfContained -p:UseAppHost=true ("-p:Version=$Version") -o (Join-Path $resolvedOutput 'helper')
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
    $custom = Join-Path $repository 'custom-patch'
    $generated = Join-Path $repository 'src/Auralis.App/CustomHooksData.local.g.cs'
    if (!(Test-Path -LiteralPath $generated -PathType Leaf)) { $generated = Join-Path $repository 'src/Auralis.App/CustomHooksData.cs' }
    $generatedSource = Get-Content -LiteralPath $generated -Raw -Encoding UTF8
    if (!(Test-Path -LiteralPath $custom -PathType Container) -and !$generatedSource.Contains('Encoded = "";')) { throw 'Configured custom patch files are missing. Run the configuration tool again.' }
    if (Test-Path -LiteralPath $custom -PathType Container) {
        if ($NoBuild) { throw 'Custom hooks require a fresh app build; do not use -NoBuild.' }
        $configPath = Join-Path $custom 'config.json'
        $generated = Join-Path $repository 'src/Auralis.App/CustomHooksData.local.g.cs'
        if (!(Test-Path -LiteralPath $generated -PathType Leaf)) { throw 'The local custom hook data is missing. Run the local configuration tool again.' }
        if (!(Test-Path -LiteralPath $configPath -PathType Leaf)) { throw 'Custom patch config is missing.' }
        $encoded = [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))
        if (!(Get-Content -LiteralPath $generated -Raw -Encoding UTF8).Contains('"' + $encoded + '"')) { throw 'Custom hook source and configuration disagree. Run the configuration tool again.' }
        $config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $customSource = Join-Path $custom 'files'
        $files = @(Get-ChildItem -LiteralPath $customSource -File -Force)
        if ($files.Count -ne @($config.files).Count -or @(Get-ChildItem -LiteralPath $customSource -Directory -Force).Count) { throw 'Custom file list does not match configuration.' }
        foreach ($entry in @($config.files)) {
            $name = [string]$entry.name
            if (!$name -or [IO.Path]::GetFileName($name) -cne $name -or !(Test-Path -LiteralPath (Join-Path $customSource $name) -PathType Leaf)) { throw "Missing or invalid custom file: $name" }
        }
        $hookPath = Join-Path $resolvedOutput 'app/custom-hooks'
        [void][IO.Directory]::CreateDirectory($hookPath)
        Copy-Item -LiteralPath $configPath -Destination (Join-Path $hookPath 'config.json')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Custom-Hooks.ps1') -Destination (Join-Path $hookPath 'Custom-Hooks.ps1')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Recover-Driver.ps1') -Destination (Join-Path $hookPath 'Recover-Driver.ps1')
        Copy-Item -LiteralPath (Join-Path $custom 'files') -Destination (Join-Path $resolvedOutput 'custom-files') -Recurse -Force
    }
    [void](New-Item -ItemType Directory -Path (Join-Path $resolvedOutput 'scripts'))
    foreach ($script in @('Install-Auralis.ps1', 'Uninstall-Auralis.ps1', 'TestCertificate.ps1', 'Auralis.Upgrade.ps1', 'Auralis.Update.ps1', 'Auralis.Startup.ps1')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination (Join-Path $resolvedOutput ('scripts\' + $script)) }
    if ($IncludeAsio) {
        . (Join-Path $PSScriptRoot 'Package-AsioPayload.ps1')
        Copy-AuralisAsioPayload -Repository $repository -PackagePath $resolvedOutput
    }
    $launcher = '@echo off' + "`r`n" + 'powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0scripts\Install-Auralis.ps1" -Wizard' + $(if ($AppOnly) { ' -AppOnly' } elseif ($TestSigned) { ' -TestSigned' } else { '' }) + "`r`n"
    [IO.File]::WriteAllText((Join-Path $resolvedOutput 'Setup.cmd'), $launcher, [Text.Encoding]::ASCII)
    $mode = if ($AppOnly) { 'APP AND ENGINE ONLY - no virtual audio driver is included.' } elseif ($TestSigned) { 'FULL SELF-SIGNED PACKAGE - self-signed driver included. This is not a Microsoft production-signed driver.' } else { 'FULL PACKAGE - signed virtual audio driver included.' }
    Copy-Item -LiteralPath (Join-Path $repository 'LICENSE') -Destination (Join-Path $resolvedOutput 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $repository 'NOTICE.md') -Destination (Join-Path $resolvedOutput 'NOTICE.md')
    $licenseDirectory = Join-Path $resolvedOutput 'licenses'
    [void][IO.Directory]::CreateDirectory($licenseDirectory)
    Copy-Item -LiteralPath (Join-Path $repository 'licenses/MIT-upstream.txt') -Destination $licenseDirectory
    Copy-Item -LiteralPath (Join-Path $repository 'driver/LICENSE.microsoft') -Destination (Join-Path $licenseDirectory 'MIT-microsoft-driver.txt')
    $sourceDirectory = Join-Path $resolvedOutput 'source'
    [void][IO.Directory]::CreateDirectory($sourceDirectory)
    $correspondingSource = & (Join-Path $PSScriptRoot 'Export-CorrespondingSource.ps1') -OutputPath (Join-Path $sourceDirectory 'Auralis-Corresponding-Source.zip')
    $trustReadme = if ($TestSigned) { 'Setup requires explicit consent to add this package public certificate to LocalMachine Root and TrustedPublisher. Only entries added by this installation are removed on rollback/uninstall. Setup calls Windows device installation directly and reports the actual result; no boot-policy preflight blocks installation.' } else { 'Windows audio defaults and security settings are never changed by setup.' }
    $readme = @"
Auralis $Version (Windows x64)
$mode

$(if ($isSelfContained) { 'Includes the .NET 10 runtime; no separate runtime installation is required.' } else { 'Requires .NET 10 Desktop Runtime (x64).' })
Run Setup.cmd to choose 1-10 virtual inputs and 1-10 output buses (default 3 each).
An existing installation updates in place at its original path, preserving per-user scenes and settings.
Keep the existing channel counts or confirm a change, including a decrease. The installer normally exits the old Auralis app before replacing files.
Healthy devices with an unchanged driver package and counts keep their binding. In-place updates check readiness once, recover only stopped Auralis devices and reconnect the app engine; Windows channel names are preserved by role and number. Genuine Windows reboot requirements are reported.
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
    [ordered]@{ version = $Version; license = 'GPL-3.0-only'; correspondingSource = 'source/Auralis-Corresponding-Source.zip'; correspondingSourceSha256 = $correspondingSource.Sha256; appOnly = [bool]$AppOnly; driverSigningMode = $(if ($AppOnly) { 'none' } elseif ($TestSigned) { 'test-self-signed' } else { 'trusted' }); driverCertificateSha256 = $certificateHash; selfContained = $isSelfContained; includesAsio = [bool]$IncludeAsio; asioRegisteredAutomatically = $false; targetFramework = 'net10.0-windows'; architecture = 'x64'; inputCountDefault = 3; outputCountDefault = 3; inputCountMaximum = 10; outputCountMaximum = 10; builtAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $resolvedOutput 'package.json') -Encoding UTF8
    Write-Output "Package created: $resolvedOutput"
} catch {
    Write-Warning "Package generation failed. Partial files were retained for diagnosis: $resolvedOutput"
    throw
}
