function Resolve-AuralisDotNet {
    $projectRoot = Split-Path $PSScriptRoot -Parent
    $localDotNet = Join-Path $projectRoot 'tools\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $localDotNet) { return $localDotNet }
    $systemCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -ne $systemCommand) {
        $sdkList = & $systemCommand.Source --list-sdks
        if ($LASTEXITCODE -eq 0 -and ($sdkList -match '^10\.')) { return $systemCommand.Source }
    }
    throw '.NET 10 SDK is required. Run scripts/Get-DotNet.ps1 to download the local toolchain, or install the Microsoft .NET 10 SDK.'
}
