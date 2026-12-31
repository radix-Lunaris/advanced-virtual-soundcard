function Copy-AuralisAsioPayload {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Repository,
        [Parameter(Mandatory = $true)][string]$PackagePath
    )
    $ErrorActionPreference = 'Stop'
    $repositoryPath = [IO.Path]::GetFullPath($Repository)
    $destination = [IO.Path]::GetFullPath($PackagePath)
    $sdkArchive = Join-Path $repositoryPath 'tools/asio/asiosdk.zip'
    $expectedSdkHash = 'EF5C3D2D6CE0EE83ADFD90DAD9FC1C77A7E0E82E46218312FF610919503D8DA6'
    $requiredFiles = @(
        'artifacts/asio/Auralis.AsioHost.exe',
        'artifacts/asio/Auralis.VirtualAsio.dll',
        'src/Auralis.Asio/licenses/GPL-3.0.txt',
        'src/Auralis.Asio/licenses/Steinberg-ASIO-SDK-LICENSE.txt',
        'scripts/Build-Asio.ps1',
        'scripts/Get-AsioSdk.ps1',
        'scripts/Register-Asio.ps1',
        'docs/asio.md',
        'tools/asio/asiosdk.zip'
    )
    foreach ($relative in $requiredFiles) {
        $inputPath = Join-Path $repositoryPath $relative
        if (!(Test-Path -LiteralPath $inputPath -PathType Leaf)) { throw "ASIO packaging requires its binary, license and complete corresponding source inputs. Missing: $relative" }
        $inputFile = Get-Item -LiteralPath $inputPath -Force
        if ($inputFile.Length -eq 0 -or ($inputFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "ASIO packaging requires nonempty regular input files: $relative" }
    }
    if ((Get-FileHash -LiteralPath $sdkArchive -Algorithm SHA256).Hash -cne $expectedSdkHash) { throw 'ASIO SDK archive differs from the reviewed 2.3.5 corresponding source input.' }
    $nativeSource = Join-Path $repositoryPath 'src/Auralis.Asio'
    if (((Get-Item -LiteralPath $nativeSource -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'ASIO corresponding source root must not be a reparse point.' }
    $sourceItems = @(Get-ChildItem -LiteralPath $nativeSource -Recurse -Force)
    if (@($sourceItems | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'ASIO corresponding source must not contain reparse points.' }
    $asioDestination = Join-Path $destination 'asio'
    $licenseDestination = Join-Path $destination 'licenses/asio'
    $sourceDestination = Join-Path $destination 'source'
    $scriptDestination = Join-Path $destination 'scripts'
    foreach ($folder in @($asioDestination, $licenseDestination, $sourceDestination, $scriptDestination)) { [void](New-Item -ItemType Directory -Path $folder -Force) }
    foreach ($name in @('Auralis.AsioHost.exe', 'Auralis.VirtualAsio.dll')) { Copy-Item -LiteralPath (Join-Path $repositoryPath ('artifacts/asio/' + $name)) -Destination (Join-Path $asioDestination $name) }
    foreach ($name in @('GPL-3.0.txt', 'Steinberg-ASIO-SDK-LICENSE.txt')) { Copy-Item -LiteralPath (Join-Path $nativeSource ('licenses/' + $name)) -Destination (Join-Path $licenseDestination $name) }
    Copy-Item -LiteralPath (Join-Path $repositoryPath 'scripts/Register-Asio.ps1') -Destination (Join-Path $scriptDestination 'Register-Asio.ps1')
    Copy-Item -LiteralPath (Join-Path $repositoryPath 'docs/asio.md') -Destination (Join-Path $asioDestination 'README.md')
    $notice = @'
The optional Auralis native ASIO components are distributed under GPL-3.0-only.
This distribution selects the GPLv3 option for the separately obtained Steinberg
ASIO 2.3.5 SDK interface headers used to build these components. The complete
corresponding source, pinned original SDK archive, and offline build instructions
are provided alongside the binaries in source/Auralis.Asio-Corresponding-Source.zip.
The archive contains the Source/ folder. Extract it, install the Windows SDK and
Visual Studio C++ Build Tools, and run Source/scripts/Build-Asio.ps1.
The Steinberg SDK notices and full GPL text are retained in this directory and in
the source archive. ASIO is a trademark of Steinberg Media Technologies GmbH.

Installing or launching the Auralis app does not register the virtual ASIO DLL.
To make it selectable in a 64-bit DAW, explicitly run the package's
scripts/Register-Asio.ps1 as documented in asio/README.md. Close clients and use
the same script with -Unregister before uninstalling the registered installation.
'@
    [IO.File]::WriteAllText((Join-Path $licenseDestination 'NOTICE.txt'), $notice, (New-Object Text.UTF8Encoding($false)))
    $staging = Join-Path $sourceDestination ('.asio-source-' + [Guid]::NewGuid().ToString('N'))
    $sourceRoot = Join-Path $staging 'Source'
    [void](New-Item -ItemType Directory -Path (Join-Path $sourceRoot 'src') -Force)
    [void](New-Item -ItemType Directory -Path (Join-Path $sourceRoot 'scripts'))
    [void](New-Item -ItemType Directory -Path (Join-Path $sourceRoot 'tools/asio') -Force)
    [void](New-Item -ItemType Directory -Path (Join-Path $sourceRoot 'docs'))
    Copy-Item -LiteralPath $nativeSource -Destination (Join-Path $sourceRoot 'src/Auralis.Asio') -Recurse
    foreach ($name in @('Build-Asio.ps1', 'Get-AsioSdk.ps1', 'Register-Asio.ps1')) { Copy-Item -LiteralPath (Join-Path $repositoryPath ('scripts/' + $name)) -Destination (Join-Path $sourceRoot ('scripts/' + $name)) }
    Copy-Item -LiteralPath $sdkArchive -Destination (Join-Path $sourceRoot 'tools/asio/asiosdk.zip')
    Copy-Item -LiteralPath (Join-Path $repositoryPath 'docs/asio.md') -Destination (Join-Path $sourceRoot 'docs/asio.md')
    Copy-Item -LiteralPath (Join-Path $licenseDestination 'NOTICE.txt') -Destination (Join-Path $sourceRoot 'NOTICE.txt')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $sourceArchive = Join-Path $sourceDestination 'Auralis.Asio-Corresponding-Source.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($sourceRoot, $sourceArchive, [IO.Compression.CompressionLevel]::Optimal, $true)
    # Only remove this task-created staging tree after checking its absolute scope
    # and all descendants. On an error the source tree is retained for diagnosis.
    $resolvedStaging = [IO.Path]::GetFullPath($staging)
    if (![IO.Directory]::GetParent($resolvedStaging).FullName.Equals($sourceDestination, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe ASIO source staging path.' }
    if (@(Get-ChildItem -LiteralPath $resolvedStaging -Recurse -Force | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Refusing to remove a source staging tree containing a reparse point.' }
    Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    $hashes = [ordered]@{}
    foreach ($name in @('Auralis.AsioHost.exe', 'Auralis.VirtualAsio.dll')) { $hashes[$name] = (Get-FileHash -LiteralPath (Join-Path $asioDestination $name) -Algorithm SHA256).Hash }
    [ordered]@{ license = 'GPL-3.0-only'; sdkVersion = '2.3.5'; sdkSha256 = $expectedSdkHash; registeredAutomatically = $false; sourceArchive = 'source/Auralis.Asio-Corresponding-Source.zip'; sourceSha256 = (Get-FileHash -LiteralPath $sourceArchive -Algorithm SHA256).Hash; binaries = $hashes } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $asioDestination 'payload.json') -Encoding UTF8
}
