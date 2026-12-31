[CmdletBinding()]
param([string]$Version = '0.4.0')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$build = Get-Content -LiteralPath (Join-Path $repository "artifacts/Auralis-Setup-$Version-win-x64.exe.build.json") -Encoding UTF8 -Raw | ConvertFrom-Json
$releaseRoot = Join-Path $repository "交付/Auralis-$Version"
$directRoot = Join-Path $releaseRoot '直接运行'
$installerRoot = Join-Path $releaseRoot '安装程序'
$previewRoot = Join-Path $releaseRoot '预览'
$reportRoot = Join-Path $releaseRoot '验证记录'
foreach ($directory in @($directRoot, $installerRoot, $previewRoot, $reportRoot)) {
    [void][IO.Directory]::CreateDirectory($directory)
}
$copied = @()
foreach ($name in @('app', 'helper', 'asio', 'licenses')) {
    $source = Join-Path $build.packagePath $name
    $destination = Join-Path $directRoot $name
    Copy-Item -LiteralPath $source -Destination $directRoot -Recurse -Force
    foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
        $relative = $file.FullName.Substring($source.Length).TrimStart('\', '/')
        $target = Join-Path $destination $relative
        $originalHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        $copyHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        if ($originalHash -ne $copyHash) { throw "Delivery copy mismatch: $target" }
        $copied += [ordered]@{ path = "直接运行/$name/" + $relative.Replace('\', '/'); sha256 = $copyHash }
    }
}
$installerTarget = Join-Path $installerRoot "Auralis-Setup-$Version-win-x64.exe"
Copy-Item -LiteralPath $build.installer -Destination $installerTarget -Force
$installerHash = (Get-FileHash -LiteralPath $installerTarget -Algorithm SHA256).Hash
if ($installerHash -ne $build.sha256) { throw 'Installer delivery hash mismatch.' }
$copied += [ordered]@{ path = "安装程序/Auralis-Setup-$Version-win-x64.exe"; sha256 = $installerHash }
$reports = @{
    'device-settings.json' = 'artifacts/ui040/DeviceSettingsUiVerification.json'
    'effects-layout.json' = 'artifacts/ui040/EffectsWorkspaceUiVerification/verification.json'
    'buffer-dsp.json' = 'artifacts/ui040/buffer-dsp-verification.json'
    'installer.json' = "artifacts/setup-$Version-final-verification/verification.json"
}
foreach ($entry in $reports.GetEnumerator()) {
    Copy-Item -LiteralPath (Join-Path $repository $entry.Value) -Destination (Join-Path $reportRoot $entry.Key) -Force
}
$releaseNotes = Get-Content -LiteralPath (Join-Path $repository "docs/RELEASE-$Version.md") -Encoding UTF8 -Raw
$releaseNotes.Replace("../交付/Auralis-$Version/", './').Replace('[STATUS](STATUS.md) 和 artifacts/ui040 下的报告', '“验证记录”文件夹中的报告') | Set-Content -LiteralPath (Join-Path $releaseRoot '版本说明.md') -Encoding UTF8
@"
Auralis $Version

当前机器已有正常运行的驱动，请使用“直接运行/app/Auralis.exe”。
先在旧版托盘菜单中选择“退出 Auralis”，再启动新版。
“直接运行”文件夹内 app、helper、asio、licenses 请一起保留。
无需重装驱动，不需要另装 .NET 运行时，继续读取原有场景和安装通道数量。

完整 EXE 安装器单独位于“安装程序”文件夹。
完整安装器包含驱动安装步骤，本次未在当前机器上运行。

引擎缓冲增加 2048 和 4096 samples；在混音台顶部或设备页设置。
384 kHz 下 4096 samples 对应 10.67 ms 单块时长，硬件缓冲仍可独立设置。
“预览”内为离线界面截图，“验证记录”内为本轮离线报告。
"@ | Set-Content -LiteralPath (Join-Path $releaseRoot '先看这里.txt') -Encoding UTF8
[ordered]@{
    version = $Version
    createdAtUtc = [DateTime]::UtcNow.ToString('o')
    sourcePackage = $build.packagePath
    driverVersion = '0.3.4.0'
    systemChangesMade = $false
    filesVerified = $copied.Count
    files = $copied
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $releaseRoot '文件校验.json') -Encoding UTF8
Write-Output "Delivery prepared: $releaseRoot ($($copied.Count) hashes verified)"
