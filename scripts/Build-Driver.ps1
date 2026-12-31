[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$wdk = & (Join-Path $PSScriptRoot 'Get-Wdk.ps1') -PassThru
$kitVersion = '10.0.26100.0'
$sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
$sdkInclude = Join-Path $sdkRoot ("Include\$kitVersion")
if (!(Test-Path -LiteralPath (Join-Path $sdkInclude 'shared\specstrings.h'))) { throw "Windows SDK $kitVersion headers are required: $sdkInclude" }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio C++ build tools and vswhere.exe are required.' }
$vs = (& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1)
if (!$vs) { throw 'No Visual Studio installation with the x64 C++ compiler was found.' }
$compilerVersion = (Get-Content -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$compilerRoot = Join-Path $vs ("VC\Tools\MSVC\$compilerVersion")
$cl = Join-Path $compilerRoot 'bin\Hostx64\x64\cl.exe'
$link = Join-Path $compilerRoot 'bin\Hostx64\x64\link.exe'
foreach ($required in @($cl,$link)) { if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw "Missing build tool: $required" } }
$driver = Join-Path $repository 'driver'
$output = Join-Path $driver ("bin\x64\$Configuration")
$intermediate = Join-Path $driver ("obj\x64\$Configuration")
[void][IO.Directory]::CreateDirectory($output)
[void][IO.Directory]::CreateDirectory($intermediate)
$includePaths = @(
    (Join-Path $wdk "Include\$kitVersion\km"),
    (Join-Path $wdk "Include\$kitVersion\km\crt"),
    (Join-Path $wdk "Include\$kitVersion\shared"),
    (Join-Path $sdkInclude 'shared'),
    (Join-Path $wdk "Include\$kitVersion\um"),
    (Join-Path $sdkInclude 'um'),
    (Join-Path $sdkInclude 'ucrt'),
    (Join-Path $wdk 'Include\wdf\kmdf\1.15'),
    (Join-Path $driver 'include'), (Join-Path $driver 'src'),
    (Join-Path $driver 'src\EndpointsCommon'), (Join-Path $driver 'src\TabletAudioSample')
)
# Explicit native compilation keeps the WDK project-local. No VS extensions,
# registry registration, global environment variables, signing or deployment.
[xml]$project = Get-Content -LiteralPath (Join-Path $driver 'AuralisCable.vcxproj') -Raw
$sources = @($project.SelectNodes("//*[local-name()='ItemGroup']/*[local-name()='ClCompile' and @Include]") | ForEach-Object { Join-Path $driver $_.GetAttribute('Include') })
if ($sources.Count -lt 1) { throw 'No driver source files were found in the project.' }
$definitions = @('_AMD64_','AMD64','_WIN64','_WIN32','_WINNT','WINNT','UNICODE','_UNICODE','NTDDI_VERSION=0x0A00000C','_WIN32_WINNT=0x0A00','WINVER=0x0A00','PC_IMPLEMENTATION','_USE_WAVERT_','_USE_IPortClsRuntimePower','_NEW_DELETE_OPERATORS_','DEBUG_LEVEL=DEBUGLVL_TERSE','DEPRECATE_DDK_FUNCTIONS=1')
if ($Configuration -eq 'Debug') { $definitions += 'DBG=1'; $optimization = '/Od' } else { $definitions += @('DBG=0','NDEBUG'); $optimization = '/O2' }
$objects = @()
$failedSources = @()
$compileLog = Join-Path $output 'compile.log'
[IO.File]::WriteAllText($compileLog, '', (New-Object Text.UTF8Encoding($false)))
foreach ($source in $sources) {
    $stem = [IO.Path]::GetFileNameWithoutExtension($source)
    $object = Join-Path $intermediate ($stem + '.obj')
    $objects += $object
    $response = Join-Path $intermediate ($stem + '.rsp')
    $arguments = @('/nologo','/c','/std:c++17','/kernel','/W4','/WX','/wd4324','/wd4595','/wd4603','/wd4627','/wd4986','/wd4987','/Zc:wchar_t-','/GR-','/GS','/Gz','/Zl','/Oi','/Gy','/Zi','/FC',$optimization)
    $arguments += @($definitions | ForEach-Object { '/D' + $_ })
    $arguments += @($includePaths | ForEach-Object { '/I"' + $_ + '"' })
    $arguments += @('/Fo"' + $object + '"', '/Fd"' + (Join-Path $intermediate 'AuralisCable.pdb') + '"', '"' + $source + '"')
    [IO.File]::WriteAllLines($response, $arguments, [Text.Encoding]::Unicode)
    & $cl ("@$response") 2>&1 | Tee-Object -FilePath $compileLog -Append
    if ($LASTEXITCODE -ne 0) { $failedSources += $source }
}
if ($failedSources.Count -gt 0) { throw "Driver compilation failed for $($failedSources.Count) source file(s). See $compileLog" }
$binary = Join-Path $output 'AuralisCable.sys'
$linkArguments = @('/nologo','/driver','/subsystem:native,10.00','/machine:x64','/entry:FxDriverEntry','/nodefaultlib','/incremental:no','/opt:ref','/opt:icf','/merge:_TEXT=.text','/merge:_PAGE=PAGE','/section:INIT,d','/dynamicbase','/nxcompat','/integritycheck','/kernel','/debug','/osversion:10.0','/version:0.1',('/out:"' + $binary + '"'),('/pdb:"' + (Join-Path $output 'AuralisCable.pdb') + '"'))
$linkArguments += @($objects | ForEach-Object { '"' + $_ + '"' })
$linkArguments += @('/libpath:"' + (Join-Path $wdk "Lib\$kitVersion\km\x64") + '"', '/libpath:"' + (Join-Path $wdk 'Lib\wdf\kmdf\x64\1.15') + '"')
$linkArguments += @('portcls.lib','stdunk.lib','libcntpr.lib','BufferOverflowFastFailK.lib','ntoskrnl.lib','hal.lib','wmilib.lib','wdmsec.lib','WdfLdr.lib','WdfDriverEntry.lib')
$linkResponse = Join-Path $intermediate 'link.rsp'
[IO.File]::WriteAllLines($linkResponse, $linkArguments, [Text.Encoding]::Unicode)
& $link ("@$linkResponse") 2>&1 | Tee-Object -FilePath (Join-Path $output 'link.log')
if ($LASTEXITCODE -ne 0) { throw "Driver link failed (exit $LASTEXITCODE)." }
$inf = Join-Path $driver 'package\AuralisCable.inf'
if (!(Test-Path -LiteralPath $inf -PathType Leaf)) { throw "Driver built, but package INF is missing: $inf" }
& (Join-Path $wdk "tools\$kitVersion\x64\infverif.exe") /v /w $inf 2>&1 | Tee-Object -FilePath (Join-Path $output 'infverif.log')
if ($LASTEXITCODE -ne 0) { throw "INF validation failed (exit $LASTEXITCODE)." }
Copy-Item -LiteralPath $binary -Destination (Join-Path $driver 'package\AuralisCable.sys') -Force
$record = [ordered]@{ configuration=$Configuration; architecture='x64'; compiler=$compilerVersion; wdk='10.0.26100.6584'; sysSha256=(Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash; infSha256=(Get-FileHash -LiteralPath $inf -Algorithm SHA256).Hash; signed=$false; installed=$false; infVerif='Windows Driver requirements passed'; builtAtUtc=[DateTime]::UtcNow.ToString('o') }
[IO.File]::WriteAllText((Join-Path $output 'build.json'), ($record | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
Write-Host "Built and INF-validated UNSIGNED driver: $binary"
Write-Host 'No catalog signature was created. No driver was installed or loaded.'
