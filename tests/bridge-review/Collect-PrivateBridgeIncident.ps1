[CmdletBinding()]
param(
    [string]$ProbeReport = (Join-Path $PSScriptRoot '../../artifacts/private-bridge-live-probe-before.json'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '../../artifacts/private-bridge-independent-incident.json')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Get-FileEvidence([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return [ordered]@{ path=$Path; exists=$false } }
    $item = Get-Item -LiteralPath $Path
    return [ordered]@{ path=$item.FullName; exists=$true; bytes=$item.Length; sha256=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash; fileVersion=$item.VersionInfo.FileVersion; productVersion=$item.VersionInfo.ProductVersion }
}
$signedDrivers = @(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceID -like 'ROOT?AURALISCABLE?INPUT??' -or $_.DeviceID -like 'ROOT?AURALISCABLE?BUS??' } | Sort-Object DeviceID | Select-Object DeviceName,DeviceID,DriverVersion,DriverDate,InfName,IsSigned,Manufacturer)
$services = @(Get-CimInstance Win32_SystemDriver | Where-Object { $_.Name -ceq 'AuralisCable' } | Select-Object Name,State,Started,StartMode,PathName)
$registration = Get-ItemProperty HKLM:/SOFTWARE/Microsoft/Windows/CurrentVersion/Uninstall/Auralis -ErrorAction SilentlyContinue
$installPath = if ($null -ne $registration) { [string]$registration.InstallLocation } else { $null }
$files = @()
foreach ($service in $services) { $files += Get-FileEvidence $service.PathName }
foreach ($inf in @($signedDrivers.InfName | Select-Object -Unique)) { $files += Get-FileEvidence (Join-Path $env:windir ('INF/' + $inf)) }
if ($installPath) {
    foreach ($relative in @('.auralis-installation.json','app/Auralis.exe','app/Auralis.Core.dll','driver/AuralisCable.sys','driver/AuralisCable.inf')) { $files += Get-FileEvidence (Join-Path $installPath $relative) }
}
foreach ($path in @((Join-Path $env:ProgramData 'Auralis/installation.json'),(Join-Path $env:ProgramData 'Auralis/driver-receipt.json'),(Join-Path $env:LocalAppData 'Auralis/profile.json'))) { $files += Get-FileEvidence $path }
$probe = Get-Content -LiteralPath $ProbeReport -Raw -Encoding UTF8 | ConvertFrom-Json
$waveRows = @($probe.results | Where-Object { $_.path.EndsWith('wavehdmi') -or $_.path.EndsWith('wavemicin') })
$summary = @($waveRows | Group-Object request | ForEach-Object { [ordered]@{ request=$_.Name; count=$_.Count; successes=@($_.Group | Where-Object success).Count; errors=@($_.Group.error | Select-Object -Unique); returned=@($_.Group.returned | Select-Object -Unique) } })
$evidence = [ordered]@{
    observedAt=[DateTimeOffset]::Now.ToString('o'); mode='independent-readonly-installed-state-and-live-probe-evidence';
    driverInstalledByThisTest=$false; audioPinsCreated=0; audioStreamsStarted=0; systemDefaultsChanged=$false; nativeProbeRerun=$false;
    installedDriverCount=$signedDrivers.Count; signedDrivers=$signedDrivers; services=$services;
    registration=$(if ($registration) { [ordered]@{ displayName=$registration.DisplayName; displayVersion=$registration.DisplayVersion; installLocation=$installPath } } else { $null });
    fileEvidence=$files; probeReport=[IO.Path]::GetFullPath($ProbeReport); probeReportSha256=(Get-FileHash -LiteralPath $ProbeReport -Algorithm SHA256).Hash;
    probeTimestamp=$probe.timestamp; probeInterfaces=$probe.interfaces; bridgeQueriesSucceeded=$probe.bridgeQueriesSucceeded; waveResultSummary=$summary;
    conclusion='Installed 0.3.3 is running. The live query reaches the correct property handler and returns its required size, but operations requiring buffer copy fail with 998. Fixed-driver live acceptance has not been performed.'
}
$destination = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
[IO.File]::WriteAllText($destination, ($evidence | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
[ordered]@{ output=$destination; installedDriverCount=$signedDrivers.Count; versions=@($signedDrivers.DriverVersion | Select-Object -Unique); services=$services; waveResults=$summary } | ConvertTo-Json -Depth 5
