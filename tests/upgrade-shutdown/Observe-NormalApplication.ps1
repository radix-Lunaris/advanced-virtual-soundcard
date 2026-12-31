[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [int]$ObserveSeconds = 12,
    [string]$OutputPath = 'artifacts/normal-application-observation.json'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($ObserveSeconds -lt 1 -or $ObserveSeconds -gt 45) { throw 'ObserveSeconds must be between 1 and 45.' }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$profilePath = Join-Path $env:LOCALAPPDATA 'Auralis/profile.json'
$beforeHash = if (Test-Path -LiteralPath $profilePath) { (Get-FileHash -LiteralPath $profilePath -Algorithm SHA256).Hash } else { $null }
$process = [Diagnostics.Process]::GetProcessById($ProcessId)
$path = $process.MainModule.FileName
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).ProductVersion
$snapshots = New-Object 'System.Collections.Generic.List[object]'
$watch = [Diagnostics.Stopwatch]::StartNew()
do {
    $process.Refresh()
    if ($process.HasExited) { $snapshots.Add([pscustomobject]@{ seconds = $watch.Elapsed.TotalSeconds; processAlive = $false; engineRunningVisible = $false; errorsVisible = @('Process exited'); names = @() }); break }
    $names = New-Object 'System.Collections.Generic.List[string]'
    $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)))
    foreach ($window in $windows) {
        if ($window.Current.Name) { $names.Add($window.Current.Name) }
        $elements = $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
        foreach ($element in $elements) { try { if ($element.Current.Name) { $names.Add($element.Current.Name) } } catch [Windows.Automation.ElementNotAvailableException] {} }
    }
    $text = @($names | Select-Object -Unique)
    $snapshots.Add([pscustomobject]@{ seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 2); processAlive = $true; windowCount = $windows.Count; engineRunningVisible = @($text | Where-Object { $_ -match '引擎运行中' }).Count -gt 0; dspFormatLabels = @($text | Where-Object { $_ -match '^DSP ' }); errorsVisible = @($text | Where-Object { $_ -match '引擎启动失败|恢复原设置失败|引擎已停止|引擎未运行' }); names = $text })
    if ($watch.Elapsed.TotalSeconds -lt $ObserveSeconds) { Start-Sleep -Milliseconds 1500 }
} while ($watch.Elapsed.TotalSeconds -lt $ObserveSeconds)
$afterHash = if (Test-Path -LiteralPath $profilePath) { (Get-FileHash -LiteralPath $profilePath -Algorithm SHA256).Hash } else { $null }
$last = $snapshots[$snapshots.Count - 1]
$report = [ordered]@{ mode = 'read-only-ui-automation-of-normal-installed-application'; observedAtUtc = [DateTime]::UtcNow.ToString('o'); processId = $ProcessId; executablePath = $path; productVersion = $version; observedSeconds = $watch.Elapsed.TotalSeconds; profileSha256Before = $beforeHash; profileSha256After = $afterHash; profileBytesUnchanged = $beforeHash -ceq $afterHash; applicationLaunchedByThisObserver = $false; endpointsOpenedByThisObserver = 0; audioPolicyWrites = 0; passed = $last.processAlive -and $last.engineRunningVisible -and $last.errorsVisible.Count -eq 0; snapshots = $snapshots; limitation = 'Reads the normal application UI, not its internal engine. Live PCM integration is verified separately.' }
$destination = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
[IO.File]::WriteAllText($destination, ($report | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
[pscustomobject]$report | Select-Object mode, processId, productVersion, observedSeconds, profileBytesUnchanged, passed | ConvertTo-Json
if (!$report.passed) { exit 1 }
