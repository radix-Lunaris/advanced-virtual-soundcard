[CmdletBinding()]
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts')).TrimEnd('\')
$rootPrefix = $artifactRoot + [IO.Path]::DirectorySeparatorChar
if ((Get-Item -LiteralPath $artifactRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Artifacts must be a real project directory.' }
$manifests = @(Get-ChildItem -LiteralPath $artifactRoot -File | Where-Object Name -match '^Auralis-Setup-(\d+\.\d+\.\d+)-win-x64\.exe\.build\.json$' | ForEach-Object {
    $metadata = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    [pscustomobject]@{ Version = [version]$metadata.version; Metadata = $metadata; Path = $_.FullName }
} | Sort-Object Version -Descending)
if ($manifests.Count -eq 0) { throw 'No release manifest found; no cleanup performed.' }
$latest = $manifests[0]
$latestPackage = [IO.Path]::GetFullPath($latest.Metadata.packagePath).TrimEnd('\')
$latestJob = [IO.Path]::GetDirectoryName($latestPackage)
$installer = [IO.Path]::GetFullPath($latest.Metadata.installer)
if (!(Test-Path -LiteralPath $latestPackage -PathType Container) -or !(Test-Path -LiteralPath $installer -PathType Leaf)) { throw 'Latest release source is incomplete; no cleanup performed.' }
$protected = @($latestPackage, $installer, $latest.Path) + @('signing/private', 'asio', 'app', 'ui040').ForEach({ [IO.Path]::GetFullPath((Join-Path $artifactRoot $_)).TrimEnd('\') })
$runningPaths = @(Get-Process | ForEach-Object { try { if ($_.Path) { $_.Path } } catch {} })
$targets = [Collections.Generic.List[object]]::new()
function Add-CleanupTarget([string]$Path, [string]$Reason) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if (!$full.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Cleanup target escaped artifacts: $full" }
    foreach ($keep in $protected) {
        if ($full.Equals($keep, [StringComparison]::OrdinalIgnoreCase) -or $full.StartsWith($keep + '\', [StringComparison]::OrdinalIgnoreCase) -or $keep.StartsWith($full + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Cleanup would touch protected content: $full" }
    }
    $cursor = $full
    while ($cursor -ne $artifactRoot) {
        if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked target excluded: $full" }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
    $item = Get-Item -LiteralPath $full -Force
    $contents = if ($item.PSIsContainer) { @(Get-ChildItem -LiteralPath $full -Recurse -Force) } else { @($item) }
    if (@($contents | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw "Linked contents excluded: $full" }
    $files = @($contents | Where-Object { !$_.PSIsContainer })
    $busy = @($runningPaths | Where-Object { $_.Equals($full, [StringComparison]::OrdinalIgnoreCase) -or $_.StartsWith($full + '\', [StringComparison]::OrdinalIgnoreCase) })
    $status = if ($busy.Count) { 'skipped-running-program' } else { 'planned' }
    $bytes = [long]0
    if ($files.Count) { $bytes = [long](($files | Measure-Object Length -Sum).Sum) }
    [void]$targets.Add([pscustomobject]@{ Path=$full; RelativePath=$full.Substring($rootPrefix.Length); Reason=$Reason; Bytes=$bytes; Files=$files.Count; IsDirectory=$item.PSIsContainer; Status=$status; Error=$null })
}
foreach ($job in Get-ChildItem -LiteralPath (Join-Path $artifactRoot 'setup-build') -Directory) {
    if ($job.Name -notmatch '^[a-f0-9]{32}$') { continue }
    if ($job.FullName.Equals($latestJob, [StringComparison]::OrdinalIgnoreCase)) {
        foreach ($name in @('publish', 'resources')) { Add-CleanupTarget (Join-Path $job.FullName $name) 'Regenerable latest installer build intermediates' }
    } else { Add-CleanupTarget $job.FullName 'Superseded installer build job' }
}
foreach ($item in Get-ChildItem -LiteralPath $artifactRoot -Force) {
    if ($item.Name -match '^Auralis-Setup-(\d+\.\d+\.\d+)-win-x64\.exe$' -and [version]$Matches[1] -lt $latest.Version) { Add-CleanupTarget $item.FullName 'Superseded installer EXE' }
    elseif ($item.PSIsContainer -and $item.Name -match '^Auralis-(\d+\.\d+\.\d+)-win-x64(?:-app-only)?$' -and [version]$Matches[1] -lt $latest.Version) { Add-CleanupTarget $item.FullName 'Superseded unpacked release' }
    elseif ($item.PSIsContainer -and $item.Name -like 'setup-*' -and (Test-Path -LiteralPath (Join-Path $item.FullName 'verification.json'))) {
        foreach ($name in @('extracted-payload', 'runtime-cache', 'single-file')) { Add-CleanupTarget (Join-Path $item.FullName $name) 'Duplicate verification payload; reports and snapshots retained' }
    }
}
$archive = Join-Path $artifactRoot 'release-archive'
if (Test-Path -LiteralPath $archive) {
    foreach ($file in Get-ChildItem -LiteralPath $archive -Recurse -File) {
        if ($file.Name -match '^Auralis-Setup-(\d+\.\d+\.\d+)-win-x64\.exe$' -and [version]$Matches[1] -lt $latest.Version) { Add-CleanupTarget $file.FullName 'Archived superseded installer; build metadata retained' }
    }
}
foreach ($name in @('setup-recovery-ui-obj', 'setup-recovery-ui-build', 'driver-reload-build-obj', 'driver-reload-live-helper', 'setup-recovery-final-compile', 'setup-upgrade-compile', 'format-ui-review-build', 'console-shell-review-build', 'signing/full-package-extracted-final', 'signing/full-package-runtime-cache')) {
    Add-CleanupTarget (Join-Path $artifactRoot $name) 'Regenerable build or verification cache'
}
$reportDirectory = Join-Path $artifactRoot 'cleanup'
[void][IO.Directory]::CreateDirectory($reportDirectory)
$before = [long]((Get-ChildItem -LiteralPath $artifactRoot -Recurse -File -Force | Measure-Object Length -Sum).Sum)
$planned = [long]0
$plannedTargets = @($targets | Where-Object Status -eq planned)
if ($plannedTargets.Count) { $planned = [long](($plannedTargets | Measure-Object Bytes -Sum).Sum) }
$plan = [ordered]@{ LatestVersion=$latest.Version.ToString(); ArtifactsRoot=$artifactRoot; BeforeBytes=$before; PlannedBytes=$planned; Targets=@($targets.ToArray()) }
$plan | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $reportDirectory 'latest-plan.json') -Encoding UTF8
if (!$Apply) {
    $targets | Group-Object Reason | ForEach-Object { [pscustomobject]@{ Reason=$_.Name; Targets=$_.Count; GiB=[math]::Round(($_.Group | Measure-Object Bytes -Sum).Sum/1GB,3) } } | Format-Table -AutoSize
    Write-Output ("Preview only: {0:N3} GiB reclaimable; run with -Apply to clean." -f ($planned/1GB))
    return
}
$installerHash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
foreach ($target in $targets) {
    if ($target.Status -ne 'planned') { continue }
    try {
        # Every absolute target was checked above, before any deletion begins.
        if ($target.IsDirectory) { Remove-Item -LiteralPath $target.Path -Recurse -Force -ErrorAction Stop }
        else { Remove-Item -LiteralPath $target.Path -Force -ErrorAction Stop }
        $target.Status = 'deleted'
    } catch { $target.Status = 'failed'; $target.Error = $_.Exception.Message }
}
$after = [long]((Get-ChildItem -LiteralPath $artifactRoot -Recurse -File -Force | Measure-Object Length -Sum).Sum)
$unchanged = ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -eq $installerHash)
$result = [ordered]@{ CompletedAtUtc=[DateTime]::UtcNow.ToString('o'); LatestVersion=$latest.Version.ToString(); BeforeBytes=$before; AfterBytes=$after; FreedBytes=($before-$after); InstallerUnchanged=$unchanged; RetainedPackage=$latestPackage; Failed=@($targets | Where-Object Status -eq failed).Count; Targets=@($targets.ToArray()) }
$result | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $reportDirectory 'latest-result.json') -Encoding UTF8
Write-Output ("Before: {0:N3} GiB; after: {1:N3} GiB; freed: {2:N3} GiB; failed: {3}" -f ($before/1GB), ($after/1GB), (($before-$after)/1GB), $result.Failed)
if (!$unchanged -or $result.Failed) { throw 'Review artifacts/cleanup/latest-result.json for cleanup failures.' }
