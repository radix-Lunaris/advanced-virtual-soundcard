[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [switch]$IncludeDriver,
    [switch]$IncludeAsio
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$dotNet = Resolve-AuralisDotNet
& $dotNet build (Join-Path $projectRoot 'Auralis.sln') --configuration $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
if ($IncludeDriver) {
    & (Join-Path $PSScriptRoot 'Build-Driver.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'Driver build failed.' }
}
if ($IncludeAsio) {
    & (Join-Path $PSScriptRoot 'Build-Asio.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'ASIO native build failed.' }
}
