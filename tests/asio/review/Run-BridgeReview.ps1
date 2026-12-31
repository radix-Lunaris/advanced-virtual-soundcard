$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$asioHeaders = Join-Path $repository 'tools/asio/sdk/ASIOSDK/common'
if (!(Test-Path -LiteralPath (Join-Path $asioHeaders 'asio.h'))) { throw 'Run scripts/Build-Asio.ps1 first to prepare the reviewed ASIO SDK.' }
$programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
$vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio C++ Build Tools are required.' }
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$installation) { throw 'Visual Studio x64 C++ tools were not found.' }
$vcVersion = (Get-Content -LiteralPath (Join-Path $installation 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$vc = Join-Path $installation ('VC/Tools/MSVC/' + $vcVersion)
$kits = Join-Path $programFilesX86 'Windows Kits/10'
$sdkVersion = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um/Windows.h') } | Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$sdkVersion) { throw 'Windows SDK headers were not found.' }
$includes = @((Join-Path $vc 'include'),(Join-Path $kits ('Include/' + $sdkVersion + '/ucrt')),(Join-Path $kits ('Include/' + $sdkVersion + '/shared')),(Join-Path $kits ('Include/' + $sdkVersion + '/um')),$asioHeaders)
$libraries = @((Join-Path $vc 'lib/x64'),(Join-Path $kits ('Lib/' + $sdkVersion + '/ucrt/x64')),(Join-Path $kits ('Lib/' + $sdkVersion + '/um/x64')))
$output = Join-Path $repository 'artifacts/asio-review'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$object = Join-Path $output 'BridgeReviewTest.obj'
$binary = Join-Path $output 'BridgeReviewTest.exe'
$compilerArgs = @('/nologo','/std:c++20','/EHsc','/W4','/WX','/utf-8','/MT','/O2','/DNDEBUG','/DUNICODE','/D_UNICODE') + @($includes | ForEach-Object { '/I' + $_ }) + @('/c',(Join-Path $PSScriptRoot 'BridgeReviewTest.cpp'),('/Fo' + $object))
& (Join-Path $vc 'bin/Hostx64/x64/cl.exe') @compilerArgs
if ($LASTEXITCODE) { throw 'Independent bridge review fixture compilation failed.' }
$linkerArgs = @('/NOLOGO','/MACHINE:X64','/DYNAMICBASE','/NXCOMPAT') + @($libraries | ForEach-Object { '/LIBPATH:' + $_ }) + @($object,('/OUT:' + $binary),'kernel32.lib')
& (Join-Path $vc 'bin/Hostx64/x64/link.exe') @linkerArgs
if ($LASTEXITCODE) { throw 'Independent bridge review fixture link failed.' }
& $binary
if ($LASTEXITCODE) { throw 'Independent bridge review fixtures failed.' }
