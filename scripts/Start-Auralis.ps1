$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$published = Join-Path $projectRoot 'artifacts\app\Auralis.exe'
if (Test-Path -LiteralPath $published) {
    Start-Process -FilePath $published -WorkingDirectory (Split-Path $published)
    return
}
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$dotNet = Resolve-AuralisDotNet
& $dotNet run --project (Join-Path $projectRoot 'src\Auralis.App\Auralis.App.csproj') --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'Auralis could not start.' }
