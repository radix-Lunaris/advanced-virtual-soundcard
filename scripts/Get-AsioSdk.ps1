param([string]$Destination = (Join-Path $PSScriptRoot '../tools/asio'))
$ErrorActionPreference = 'Stop'
$sdkRoot = [IO.Path]::GetFullPath($Destination)
$archive = Join-Path $sdkRoot 'asiosdk.zip'
$expectedHash = 'EF5C3D2D6CE0EE83ADFD90DAD9FC1C77A7E0E82E46218312FF610919503D8DA6'
New-Item -ItemType Directory -Path $sdkRoot -Force | Out-Null
if (!(Test-Path -LiteralPath $archive)) { Invoke-WebRequest -Uri 'https://www.steinberg.net/asiosdk' -OutFile $archive }
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) { throw 'The Steinberg SDK download differs from the reviewed ASIO 2.3.5 archive. Review the current official SDK and its license before changing this hash.' }
$sdkDirectory = Join-Path $sdkRoot 'sdk/ASIOSDK'
if (!(Test-Path -LiteralPath (Join-Path $sdkDirectory 'common/iasiodrv.h'))) { Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $sdkRoot 'sdk') -Force }
Write-Output $sdkDirectory
