[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ProbeReport,
    [Parameter(Mandatory=$true)][string]$ExpectedDriverVersion,
    [Parameter(Mandatory=$true)][string]$ExpectedSysSha256,
    [int]$InputCount=3, [int]$OutputCount=3,
    [int]$MaximumReportAgeMinutes=10,
    [string]$OutputPath=(Join-Path $PSScriptRoot '../../artifacts/private-bridge-live-acceptance.json')
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$checks=New-Object 'System.Collections.Generic.List[object]'
function Check([string]$Name,[bool]$Passed,[string]$Detail='') {
    $checks.Add([ordered]@{ name=$Name; passed=$Passed; detail=$Detail })
    Write-Output ((@('FAIL','PASS')[[int]$Passed]) + ' ' + $Name + $(if ($Detail) { ': ' + $Detail } else { '' }))
}
$report=Get-Content -LiteralPath $ProbeReport -Raw -Encoding UTF8 | ConvertFrom-Json
$age=([DateTimeOffset]::Now-[DateTimeOffset]::Parse([string]$report.timestamp)).TotalMinutes
Check 'evidence-is-a-recent-live-OS-probe' ($report.mode -ceq 'read-only-private-KS-cross-boundary-query' -and $age -ge -1 -and $age -le $MaximumReportAgeMinutes) ('ageMinutes=' + [Math]::Round($age,2))
Check 'probe-did-not-open-pins-or-start-audio-or-write-policy' ($report.audioPinsCreated -eq 0 -and $report.audioStreamsStarted -eq 0 -and $report.policyWrites -eq 0 -and !$report.systemDefaultsChanged)
$installed=@(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceID -like 'ROOT?AURALISCABLE?INPUT??' -or $_.DeviceID -like 'ROOT?AURALISCABLE?BUS??' })
Check 'installed-driver-version-matches-release-under-test' ($installed.Count -eq $InputCount+$OutputCount -and @($installed | Where-Object { $_.DriverVersion -cne $ExpectedDriverVersion }).Count -eq 0) (($installed.DriverVersion | Select-Object -Unique) -join ',')
$service=@(Get-CimInstance Win32_SystemDriver | Where-Object { $_.Name -ceq 'AuralisCable' })
$driverPath=if ($service.Count -eq 1) { [string]$service[0].PathName } else { '' }
$sysHash=if ($driverPath -and (Test-Path -LiteralPath $driverPath -PathType Leaf)) { (Get-FileHash -LiteralPath $driverPath -Algorithm SHA256).Hash } else { '' }
Check 'running-service-configured-SYS-matches-reviewed-artifact' ($service.Count -eq 1 -and $service[0].State -ceq 'Running' -and $sysHash -ieq $ExpectedSysSha256) $driverPath
$expectedHardware=@()
foreach ($number in 1..$InputCount) { $expectedHardware+=('ROOT' + [char]92 + ('AuralisCable_Input{0:00}' -f $number)) }
foreach ($number in 1..$OutputCount) { $expectedHardware+=('ROOT' + [char]92 + ('AuralisCable_Bus{0:00}' -f $number)) }
foreach ($hardware in $expectedHardware) {
    $rows=@($report.results | Where-Object { @($_.hardware) -contains $hardware -and ($_.path.EndsWith('wavehdmi') -or $_.path.EndsWith('wavemicin')) })
    $name=$hardware.Split([char]92)[1]
    $isInput=$name.StartsWith('AuralisCable_Input'); $expectedRole=if($isInput){1}else{2}; $number=[int]$name.Substring($name.Length-2)
    foreach ($request in @('bridge-query88','bridge-query128')) {
        $entry=@($rows | Where-Object { $_.request -ceq $request })
        $success=$entry.Count -eq 1 -and $entry[0].success -and $entry[0].error -eq 0 -and $entry[0].returned -eq 88 -and $null -ne $entry[0].info
        if ($success) { $info=$entry[0].info; $success=$info.Size -eq 88 -and $info.Version -eq 1 -and $info.Role -eq $expectedRole -and $info.Index -eq $number -and $info.Generation -gt 0 -and $info.MaxTransferBytes -gt 0 -and $info.MaxTransferBytes -le 65536 }
        Check ($name+'-'+$request+'-crosses-PortCls-and-returns-matching-identity') $success
    }
    foreach ($request in @('bridge-support4','bridge-support40')) {
        $entry=@($rows | Where-Object { $_.request -ceq $request }); $size=if($request -ceq 'bridge-support4'){4}else{40}
        Check ($name+'-'+$request+'-copies-framework-response') ($entry.Count -eq 1 -and $entry[0].success -and $entry[0].returned -eq $size -and $entry[0].firstBytes.StartsWith('01020000'))
    }
    foreach ($request in @('bridge-query0','bridge-query4','bridge-query40')) {
        $entry=@($rows | Where-Object { $_.request -ceq $request }); $expectedError=if($request -ceq 'bridge-query0'){234}else{122}
        Check ($name+'-'+$request+'-retains-short-buffer-contract') ($entry.Count -eq 1 -and !$entry[0].success -and $entry[0].error -eq $expectedError)
    }
}
foreach ($role in @('Input','Bus')) {
    $entry=@($report.productionResults | Where-Object { $_.role -ceq $role })
    Check ('production-client-Open-'+$role+'1-succeeds-without-starting-streams') ($entry.Count -eq 1 -and $entry[0].success)
}
$failed=@($checks | Where-Object { !$_.passed }).Count
$output=[ordered]@{ mode='independent-live-bridge-acceptance'; observedAt=[DateTimeOffset]::Now.ToString('o'); passed=$checks.Count-$failed; failed=$failed; probeReport=[IO.Path]::GetFullPath($ProbeReport); probeReportSha256=(Get-FileHash -LiteralPath $ProbeReport -Algorithm SHA256).Hash; expectedDriverVersion=$ExpectedDriverVersion; configuredServiceSys=$driverPath; configuredServiceSysSha256=$sysHash; actualKernelModuleImageHashVerified=$false; driverInstalledByThisTest=$false; nativeQueriesPerformedByThisValidator=0; audioStreamsStarted=0; checks=@($checks.ToArray()); conclusion=$(if($failed -eq 0){'Live private Query is accepted. Audio routing and endurance remain separately untested.'}else{'Live acceptance is not satisfied; do not describe the driver fix as verified on this host.'}) }
$destination=[IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
[IO.File]::WriteAllText($destination,($output | ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
Write-Output ('Live evidence: '+($checks.Count-$failed)+' passed, '+$failed+' failed. Report: '+$destination)
if($failed -ne 0){exit 1}
