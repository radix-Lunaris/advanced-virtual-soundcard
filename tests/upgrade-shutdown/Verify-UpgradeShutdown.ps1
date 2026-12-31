[CmdletBinding()]
param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$taskRepository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $taskRepository 'scripts/Resolve-DotNet.ps1')
. (Join-Path $taskRepository 'scripts/Auralis.Upgrade.ps1')
$taskDotnet = Resolve-AuralisDotNet
if (!$OutputPath) { $OutputPath = Join-Path $taskRepository ('artifacts/upgrade-shutdown-' + [Guid]::NewGuid().ToString('N')) }
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $OutputPath) { throw 'Choose a new verification output folder.' }
[void](New-Item -ItemType Directory -Path $OutputPath)
$taskFixturePublish = Join-Path $OutputPath 'fixture'
& $taskDotnet publish (Join-Path $PSScriptRoot 'fixture/Auralis.UpgradeShutdownFixture.csproj') -c Release -r win-x64 --self-contained false -o $taskFixturePublish --nologo
if ($LASTEXITCODE -ne 0) { throw 'Building the isolated no-audio WPF fixture failed.' }
$script:taskChecks = New-Object Collections.Generic.List[object]
$script:taskProcesses = New-Object Collections.Generic.List[object]
function Assert-UpgradeCheck([bool]$Condition, [string]$Name) {
    $script:taskChecks.Add([pscustomobject]@{ name = $Name; passed = $Condition })
    if (!$Condition) { throw ('Failed: ' + $Name) }
}
function Start-UpgradeFixture([string]$Name, [string]$Mode) {
    $taskRoot = Join-Path $OutputPath ($Name + '/Auralis')
    $taskApp = Join-Path $taskRoot 'app'
    [void](New-Item -ItemType Directory -Path $taskApp -Force)
    foreach ($taskFile in Get-ChildItem -LiteralPath $taskFixturePublish -File) { Copy-Item -LiteralPath $taskFile.FullName -Destination $taskApp }
    $taskState = Join-Path $taskRoot 'state.txt'
    $taskSentinel = Join-Path $taskRoot 'preserved.txt'
    [IO.File]::WriteAllText($taskSentinel, 'untouched-existing-installation')
    $taskStart = New-Object Diagnostics.ProcessStartInfo
    $taskStart.FileName = Join-Path $taskApp 'Auralis.exe'
    $taskStart.Arguments = '"' + $taskState + '" ' + $Mode
    $taskStart.UseShellExecute = $false
    $taskStart.CreateNoWindow = $true
    $taskStart.EnvironmentVariables['DOTNET_ROOT'] = Split-Path $taskDotnet -Parent
    $taskProcess = [Diagnostics.Process]::Start($taskStart)
    $taskFixture = [pscustomobject]@{ Root = $taskRoot; Process = $taskProcess; State = $taskState; Sentinel = $taskSentinel }
    $script:taskProcesses.Add($taskFixture)
    $taskWait = [Diagnostics.Stopwatch]::StartNew()
    while ($taskWait.Elapsed.TotalSeconds -lt 10) {
        if ($taskProcess.HasExited) { throw ('Fixture exited early: ' + $Name) }
        if ((Test-Path -LiteralPath $taskState) -and ([IO.File]::ReadAllText($taskState).Contains('ready'))) { return $taskFixture }
        Start-Sleep -Milliseconds 80
    }
    throw ('Fixture did not become ready: ' + $Name)
}
try {
    $taskTarget = Start-UpgradeFixture 'target' 'allow'
    $taskForeign = Start-UpgradeFixture 'foreign' 'allow'
    Assert-UpgradeCheck ([IO.File]::ReadAllText($taskTarget.State).Contains('close-hidden-to-tray')) 'Old WPF close behavior hides to tray and remains alive'
    $taskResult = Stop-AuralisForUpgrade -InstallPath $taskTarget.Root -TimeoutSeconds 10
    Assert-UpgradeCheck ($taskResult.StoppedCount -eq 1) 'Normal request stopped exactly one matching executable'
    Assert-UpgradeCheck ($taskTarget.Process.HasExited) 'Restart Manager ended the tray-hidden target normally'
    $taskEvents = [IO.File]::ReadAllText($taskTarget.State)
    Assert-UpgradeCheck ($taskEvents.Contains('session-ending')) 'WPF SessionEnding was delivered'
    Assert-UpgradeCheck ($taskEvents.Contains('profile-saved')) 'SessionEnding saved settings before exit'
    Assert-UpgradeCheck ($taskEvents.Contains('exited')) 'WPF normal Exit ran'
    Assert-UpgradeCheck (!$taskForeign.Process.HasExited) 'Same-name Auralis at another path remains running'
    Assert-UpgradeCheck ([IO.File]::ReadAllText($taskTarget.Sentinel) -ceq 'untouched-existing-installation') 'Existing installation files unchanged by shutdown helper'
    $taskAgain = Stop-AuralisForUpgrade -InstallPath $taskTarget.Root -TimeoutSeconds 2
    Assert-UpgradeCheck ($taskAgain.StoppedCount -eq 0) 'Already stopped target is idempotent'
    $taskRefusal = Start-UpgradeFixture 'refusal' 'refuse'
    $taskRefused = $false
    try { [void](Stop-AuralisForUpgrade -InstallPath $taskRefusal.Root -TimeoutSeconds 2) } catch { $taskRefused = $true; [IO.File]::WriteAllText((Join-Path $OutputPath 'refusal-error.txt'), $_.ToString()) }
    Assert-UpgradeCheck $taskRefused 'Application refusing normal shutdown returns a real failure'
    Assert-UpgradeCheck (!$taskRefusal.Process.HasExited) 'Refusing application was not forcibly terminated'
    Assert-UpgradeCheck ([IO.File]::ReadAllText($taskRefusal.Sentinel) -ceq 'untouched-existing-installation') 'Refusal leaves existing installation available'
    Assert-UpgradeCheck (!$taskForeign.Process.HasExited) 'Refusal does not affect a different installation'
} finally {
    foreach ($taskFixture in $script:taskProcesses) {
        try {
            # Fixture-owned file asks its timer to exit normally; never force-kill.
            [IO.File]::WriteAllText($taskFixture.State + '.exit', 'cleanup')
            [void]$taskFixture.Process.WaitForExit(5000)
        } finally { $taskFixture.Process.Dispose() }
    }
    $taskFailed = @($script:taskChecks | Where-Object { !$_.passed }).Count
    [ordered]@{ success = ($taskFailed -eq 0 -and $script:taskChecks.Count -eq 13); passed = @($script:taskChecks | Where-Object { $_.passed }).Count; failed = $taskFailed; checks = @($script:taskChecks.ToArray()); modifiesHostInstallation = $false; opensAudioEndpoint = $false; actualRestartManager = $true; completedAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputPath 'verification.json') -Encoding UTF8
}
Write-Output ('Upgrade shutdown verification: {0} passed, report {1}' -f $script:taskChecks.Count, (Join-Path $OutputPath 'verification.json'))
