[CmdletBinding()]
param(
    [string]$Version = '0.4.0',
    [string]$OutputPath,
    [string]$PackagePath,
    [switch]$AppOnly,
    [switch]$TestSigned,
    [switch]$IncludeAsio,
    [switch]$NoBuild,
    [switch]$Plan
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
if ($AppOnly -and $TestSigned) { throw 'AppOnly and TestSigned cannot be combined.' }
if ($Version -notmatch '^[0-9]+[.][0-9]+[.][0-9]+([-.][A-Za-z0-9.]+)?$') { throw 'Invalid version.' }
if (!$OutputPath) { $OutputPath = Join-Path $repository ("artifacts\Auralis-Setup-$Version-win-x64.exe") }
$output = [IO.Path]::GetFullPath($OutputPath)
if ([IO.Path]::GetExtension($output) -ine '.exe') { throw 'Installer output must be an .exe file.' }
if ($Plan) {
    [ordered]@{ action = 'build-single-exe-installer'; outputPath = $output; version = $Version; appOnly = [bool]$AppOnly; testSigned = [bool]$TestSigned; includesAsio = [bool]$IncludeAsio; offline = $true; selfContained = $true; installsAnything = $false; registersAsioAutomatically = $false } | ConvertTo-Json
    return
}
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$dotnet = Resolve-AuralisDotNet
$job = Join-Path $repository ('artifacts\setup-build\' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($job)
if (!$PackagePath) {
    $PackagePath = Join-Path $job 'package'
    & (Join-Path $PSScriptRoot 'Package-Auralis.ps1') -Version $Version -OutputPath $PackagePath -AppOnly:$AppOnly -TestSigned:$TestSigned -IncludeAsio:$IncludeAsio -NoBuild:$NoBuild
}
$package = [IO.Path]::GetFullPath($PackagePath).TrimEnd('\')
if (!(Test-Path -LiteralPath $package -PathType Container)) { throw 'Package folder was not found.' }
$metadata = Get-Content -LiteralPath (Join-Path $package 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($metadata.version -ne $Version -or !$metadata.selfContained -or $metadata.architecture -ne 'x64') { throw 'A matching self-contained Windows x64 folder package is required.' }
foreach ($required in @('app/Auralis.exe','app/coreclr.dll','helper/Auralis.DeviceSetup.exe','helper/coreclr.dll','scripts/Install-Auralis.ps1','scripts/Uninstall-Auralis.ps1')) {
    if (!(Test-Path -LiteralPath (Join-Path $package $required) -PathType Leaf)) { throw "Missing payload file: $required" }
}
if ($metadata.appOnly -and (Test-Path -LiteralPath (Join-Path $package 'driver'))) { throw 'App-only package unexpectedly contains a driver folder.' }
$driverSigningMode = if ($metadata.PSObject.Properties.Name -contains 'driverSigningMode') { [string]$metadata.driverSigningMode } elseif ($metadata.appOnly) { 'none' } else { 'trusted' }
$driverCertificateSha256 = if ($metadata.PSObject.Properties.Name -contains 'driverCertificateSha256') { $metadata.driverCertificateSha256 } else { $null }
if (!$metadata.appOnly) {
    $validationArguments = @('validate-package', '--inf', (Join-Path $package 'driver/AuralisCable.inf'))
    if ($driverSigningMode -eq 'test-self-signed') { $validationArguments += @('--test-signed', '--test-manifest', (Join-Path $package 'driver/test-signing.json')) }
    & (Join-Path $package 'helper/Auralis.DeviceSetup.exe') @validationArguments
    if ($LASTEXITCODE -ne 0) { throw 'Driver verification failed before embedding the payload.' }
}
$resource = Join-Path $job 'resources'
[void][IO.Directory]::CreateDirectory($resource)
$zipPath = Join-Path $resource 'payload.zip'
$fileList = New-Object 'System.Collections.Generic.List[object]'
$files = @(Get-ChildItem -LiteralPath $package -File -Recurse | Sort-Object FullName)
if (@(Get-ChildItem -LiteralPath $package -Force -Recurse | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Payload contains a reparse point.' }
if (@($files | Where-Object { $_.Extension -in @('.pfx','.p12','.key','.pvk','.dpapi') -or $_.Name -match 'password' }).Count -gt 0) { throw 'Signing private keys and passwords must never enter an installer payload.' }
Add-Type -AssemblyName System.IO.Compression
$zipFile = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew)
$archive = New-Object IO.Compression.ZipArchive($zipFile, [IO.Compression.ZipArchiveMode]::Create, $false)
try {
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($package.Length + 1).Replace('\','/')
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        $fileList.Add([ordered]@{ path = $relative; length = $file.Length; sha256 = $hash })
        $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
        $inputStream = [IO.File]::OpenRead($file.FullName)
        $entryStream = $entry.Open()
        try { $inputStream.CopyTo($entryStream) } finally { $entryStream.Dispose(); $inputStream.Dispose() }
    }
} finally { $archive.Dispose(); $zipFile.Dispose() }
$manifest = [ordered]@{ version = $Version; appOnly = [bool]$metadata.appOnly; driverSigningMode = $driverSigningMode; driverCertificateSha256 = $driverCertificateSha256; includesAsio = [bool]$metadata.includesAsio; uncompressedBytes = [long](($files | Measure-Object Length -Sum).Sum); zipSha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash; files = @($fileList.ToArray()) }
[IO.File]::WriteAllText((Join-Path $resource 'payload-manifest.json'), ($manifest | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
$publish = Join-Path $job 'publish'
& $dotnet publish (Join-Path $repository 'installer\Auralis.Setup\Auralis.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None ("-p:Version=$Version") ("-p:SetupPayloadDirectory=$resource") -o $publish
if ($LASTEXITCODE -ne 0) { throw "Installer compilation failed. Build files retained: $job" }
$built = Join-Path $publish 'Auralis.Setup.exe'
if (!(Test-Path -LiteralPath $built)) { throw 'Single-file publish did not produce the setup EXE.' }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
Copy-Item -LiteralPath $built -Destination $output -Force
$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash
[IO.File]::WriteAllText(($output + '.sha256'), ($hash + '  ' + [IO.Path]::GetFileName($output) + [Environment]::NewLine), [Text.Encoding]::ASCII)
[ordered]@{ installer = $output; sha256 = $hash; bytes = (Get-Item -LiteralPath $output).Length; packagePath = $package; buildPath = $job; fileCount = $files.Count; version = $Version; appOnly = [bool]$metadata.appOnly; driverSigningMode = $driverSigningMode; driverCertificateSha256 = $driverCertificateSha256; includesAsio = [bool]$metadata.includesAsio; builtAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath ($output + '.build.json') -Encoding UTF8
Write-Output "Single EXE installer created: $output"
