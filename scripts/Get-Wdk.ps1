[CmdletBinding()]
param([switch]$PassThru)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$version = '10.0.26100.6584'
$sha256 = 'C393D03DFB640B5C92F546B32F6770EF68CD3AAF691956E7D66D8E2C28A1B55E'
$url = "https://api.nuget.org/v3-flatcontainer/microsoft.windows.wdk.x64/$version/microsoft.windows.wdk.x64.$version.nupkg"
$cache = Join-Path $repository 'tools\wdk'
$archive = Join-Path $cache "microsoft.windows.wdk.x64.$version.nupkg"
$extracted = Join-Path $cache $version
[void][IO.Directory]::CreateDirectory($cache)
if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
    Write-Host "Downloading official Microsoft WDK $version..."
    Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing
}
$actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
if ($actualHash -ne $sha256) { throw "WDK archive SHA256 mismatch. Expected $sha256; actual $actualHash. File retained: $archive" }
$header = Join-Path $extracted 'c\Include\10.0.26100.0\km\ntddk.h'
$verifier = Join-Path $extracted 'c\tools\10.0.26100.0\x64\infverif.exe'
if (!(Test-Path -LiteralPath $header -PathType Leaf) -or !(Test-Path -LiteralPath $verifier -PathType Leaf)) {
    if (Test-Path -LiteralPath $extracted) { throw "Incomplete WDK extraction; inspect this directory before retrying: $extracted" }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)
}
if (!(Test-Path -LiteralPath $header -PathType Leaf) -or !(Test-Path -LiteralPath $verifier -PathType Leaf)) { throw 'The WDK package is missing required files.' }
$lock = [ordered]@{ package = 'Microsoft.Windows.WDK.x64'; version = $version; url = $url; sha256 = $sha256; sdkVersion = '10.0.26100.0' }
[IO.File]::WriteAllText((Join-Path $cache 'toolchain.lock.json'), ($lock | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
Write-Host "Verified project-local WDK $version. No system installation or environment changes made."
if ($PassThru) { Write-Output (Join-Path $extracted 'c') }
