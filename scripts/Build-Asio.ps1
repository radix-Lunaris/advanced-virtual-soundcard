param([switch]$Test)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sdkDirectory = & (Join-Path $PSScriptRoot 'Get-AsioSdk.ps1')
$programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
$vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio C++ Build Tools are required.' }
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$installation) { throw 'Install the Visual Studio Desktop development with C++ workload.' }
$vcVersion = (Get-Content -LiteralPath (Join-Path $installation 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$vc = Join-Path $installation "VC/Tools/MSVC/$vcVersion"
$kits = Join-Path $programFilesX86 'Windows Kits/10'
$sdkVersion = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um/Windows.h') } | Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$sdkVersion) { throw 'Windows SDK headers were not found.' }
$compiler = Join-Path $vc 'bin/Hostx64/x64/cl.exe'
$linker = Join-Path $vc 'bin/Hostx64/x64/link.exe'
$output = Join-Path $repository 'artifacts/asio'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$includes = @((Join-Path $vc 'include'),(Join-Path $kits "Include/$sdkVersion/ucrt"),(Join-Path $kits "Include/$sdkVersion/shared"),(Join-Path $kits "Include/$sdkVersion/um"),(Join-Path $sdkDirectory 'common'))
$libraries = @((Join-Path $vc 'lib/x64'),(Join-Path $kits "Lib/$sdkVersion/ucrt/x64"),(Join-Path $kits "Lib/$sdkVersion/um/x64"))
$common = @('/nologo','/std:c++20','/EHsc','/W4','/WX','/utf-8','/MT','/O2','/DNDEBUG','/DUNICODE','/D_UNICODE') + @($includes | ForEach-Object { "/I$_" })
$linkCommon = @('/NOLOGO','/MACHINE:X64','/DYNAMICBASE','/NXCOMPAT') + @($libraries | ForEach-Object { "/LIBPATH:$_" }) + @('kernel32.lib','user32.lib','ole32.lib','uuid.lib','advapi32.lib','avrt.lib')
function Build-Native([string]$Source, [string]$Name, [switch]$Dll, [string]$Definition) {
    $object = Join-Path $output "$Name.obj"
    & $compiler @common '/c' (Join-Path $repository $Source) "/Fo$object" | Out-Host
    if ($LASTEXITCODE) { throw "Compilation failed: $Source" }
    $extension = if ($Dll) { 'dll' } else { 'exe' }
    $binary = Join-Path $output "$Name.$extension"
    $linkArgs = $linkCommon + @($object,"/OUT:$binary")
    if ($Dll) { $linkArgs += @('/DLL',"/DEF:$(Join-Path $repository $Definition)") }
    & $linker @linkArgs | Out-Host
    if ($LASTEXITCODE) { throw "Link failed: $Name" }
    return $binary
}
$hostBinary = Build-Native 'src/Auralis.Asio/host/Main.cpp' 'Auralis.AsioHost'
$virtualBinary = Build-Native 'src/Auralis.Asio/virtual/VirtualDriver.cpp' 'Auralis.VirtualAsio' -Dll -Definition 'src/Auralis.Asio/virtual/VirtualDriver.def'
$testBinary = Build-Native 'src/Auralis.Asio/virtual/VirtualDriverTest.cpp' 'VirtualDriverTest'
if ($Test) {
    & $hostBinary '--self-test' '--virtual' $virtualBinary
    if ($LASTEXITCODE) { throw 'ASIO host conversion/transport tests failed.' }
    & $testBinary $virtualBinary
    if ($LASTEXITCODE) { throw 'Virtual ASIO COM/transport tests failed.' }
}
Write-Output "ASIO x64 components: $output"
