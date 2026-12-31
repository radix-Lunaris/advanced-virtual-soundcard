[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Official .NET 10 LTS Windows x64 SDK, pinned from Microsoft's release metadata.
# This script extracts into the repository. It never changes PATH, registry or
# the machine's installed runtimes and does not require administrator rights.
$repository = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$destination = Join-Path $repository 'tools\dotnet'
$sdkVersion = '10.0.405'
$runtimeVersion = '10.0.16'
$sdkUrl = 'https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip'
$sdkSha512 = '0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282'
$desktopUrl = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.zip'
$desktopSha512 = '081637c3a6da892d79d44b7590bbfb5d773788999b91b56dc3a944bc292f5c52a158861b3d71f685037702604aec89e48b2d938407d44b582eb80513de361a76'

function Get-VerifiedArchive([string]$Uri, [string]$Sha512) {
    $archive = Join-Path $destination ([IO.Path]::GetFileName(([Uri]$Uri).AbsolutePath))
    if (Test-Path -LiteralPath $archive) {
        $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash
        if ($actual -ieq $Sha512) { return $archive }
        throw "Cached archive failed SHA512 validation: $archive. Remove that archive and retry."
    }
    $partial = $archive + '.partial'
    Write-Host "Downloading $Uri"
    Invoke-WebRequest -Uri $Uri -OutFile $partial
    $actual = (Get-FileHash -LiteralPath $partial -Algorithm SHA512).Hash
    if ($actual -ine $Sha512) { throw "Downloaded archive failed SHA512 validation: $partial" }
    Move-Item -LiteralPath $partial -Destination $archive
    return $archive
}

if (![Environment]::Is64BitOperatingSystem) { throw '.NET x64 SDK requires 64-bit Windows.' }
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$dotnet = Join-Path $destination 'dotnet.exe'
$sdkPath = Join-Path $destination "sdk\$sdkVersion"
$desktopPath = Join-Path $destination "shared\Microsoft.WindowsDesktop.App\$runtimeVersion"

if (!(Test-Path -LiteralPath (Join-Path $sdkPath 'dotnet.dll'))) {
    $sdkArchive = Get-VerifiedArchive $sdkUrl $sdkSha512
    Write-Host "Extracting .NET SDK $sdkVersion into $destination"
    Expand-Archive -LiteralPath $sdkArchive -DestinationPath $destination -Force
}
if (!(Test-Path -LiteralPath (Join-Path $desktopPath 'PresentationFramework.dll'))) {
    $desktopArchive = Get-VerifiedArchive $desktopUrl $desktopSha512
    Expand-Archive -LiteralPath $desktopArchive -DestinationPath $destination -Force
}
if (!(Test-Path -LiteralPath $dotnet)) { throw 'SDK extraction did not produce dotnet.exe.' }

$actualVersion = & $dotnet --version
if ($LASTEXITCODE -ne 0 -or $actualVersion.Trim() -ne $sdkVersion) {
    throw "Local SDK version verification failed. Expected $sdkVersion, got $actualVersion"
}
$runtimes = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0 -or !($runtimes -match "^Microsoft.WindowsDesktop.App $([Regex]::Escape($runtimeVersion)) ")) {
    throw 'The expected local Windows Desktop runtime is missing.'
}

$lock = [ordered]@{
    source = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
    observedDate = '2026-12-30'
    channel = '10.0'
    support = 'LTS'
    endOfSupport = '2028-11-14'
    sdkVersion = $sdkVersion
    runtimeVersion = $runtimeVersion
    sdkUrl = $sdkUrl
    sdkSha512 = $sdkSha512
    windowsDesktopUrl = $desktopUrl
    windowsDesktopSha512 = $desktopSha512
}
$lock | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $destination 'toolchain.lock.json') -Encoding utf8
Write-Host "Ready: $dotnet (SDK $sdkVersion, Windows Desktop $runtimeVersion)"
Write-Output $dotnet
