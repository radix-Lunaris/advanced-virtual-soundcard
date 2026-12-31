#requires -Version 7.2
[CmdletBinding()]
param([string]$PackagePath = (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'driver/package'), [string]$OutputPath)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$verifier=Join-Path $repository 'scripts/Test-DriverSignature.ps1'
if (!$OutputPath) { $OutputPath=Join-Path $repository ('artifacts/signing/regression-'+[Guid]::NewGuid().ToString('N')) }
$output=[IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh signing regression output directory.' }
[void][IO.Directory]::CreateDirectory($output)
$checks=[Collections.Generic.List[object]]::new()
$baseline=(& $verifier -PackagePath $PackagePath -ReportPath (Join-Path $output 'baseline.json') | Out-String | ConvertFrom-Json)
if (!$baseline.success) { throw 'Baseline validation failed.' }
$checks.Add([ordered]@{name='Valid package passes independent offline checks';passed=$true;detail=$baseline.checksPassed})
function Test-Tamper([string]$Name, [scriptblock]$Mutation) {
    $fixture=Join-Path $output $Name
    [void][IO.Directory]::CreateDirectory($fixture)
    foreach ($fileName in @('AuralisCable.inf','AuralisCable.sys','AuralisCable.cat','Auralis-Test.cer','test-signing.json')) { Copy-Item -LiteralPath (Join-Path $PackagePath $fileName) -Destination (Join-Path $fixture $fileName) }
    & $Mutation $fixture
    $rejected=$false; $detail=''
    try { $null=& $verifier -PackagePath $fixture } catch { $rejected=$true; $detail=$_.Exception.Message }
    if (!$rejected) { throw "Tampered package was accepted: $Name" }
    $checks.Add([ordered]@{name=$Name;passed=$true;detail=$detail})
}
function Update-ClaimedHash([string]$Fixture,[string]$Name) {
    $meta=Get-Content -LiteralPath (Join-Path $Fixture 'test-signing.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $meta.files.$Name=(Get-FileHash -LiteralPath (Join-Path $Fixture $Name) -Algorithm SHA256).Hash
    [IO.File]::WriteAllText((Join-Path $Fixture 'test-signing.json'),($meta|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
}
Test-Tamper 'inf-digest-despite-rewritten-metadata' { param($fixture)
    [IO.File]::AppendAllText((Join-Path $fixture 'AuralisCable.inf'),"`r`n; modified fixture",[Text.Encoding]::ASCII)
    Update-ClaimedHash $fixture 'AuralisCable.inf'
}
Test-Tamper 'sys-body-despite-rewritten-metadata' { param($fixture)
    $path=Join-Path $fixture 'AuralisCable.sys'; $bytes=[IO.File]::ReadAllBytes($path)
    $bytes[4096]=$bytes[4096] -bxor 1
    [IO.File]::WriteAllBytes($path,$bytes); Update-ClaimedHash $fixture 'AuralisCable.sys'
}
Test-Tamper 'catalog-cms-despite-rewritten-metadata' { param($fixture)
    $path=Join-Path $fixture 'AuralisCable.cat'; $bytes=[IO.File]::ReadAllBytes($path)
    $bytes[$bytes.Length-1]=$bytes[$bytes.Length-1] -bxor 1
    [IO.File]::WriteAllBytes($path,$bytes); Update-ClaimedHash $fixture 'AuralisCable.cat'
}
Test-Tamper 'sys-embedded-cms-despite-rewritten-metadata' { param($fixture)
    $path=Join-Path $fixture 'AuralisCable.sys'; $bytes=[IO.File]::ReadAllBytes($path)
    $pe=[BitConverter]::ToInt32($bytes,0x3C); $table=[BitConverter]::ToUInt32($bytes,$pe+24+112+32)
    $length=[BitConverter]::ToUInt32($bytes,$table)
    $encoded=[byte[]]::new($length-8); [Array]::Copy($bytes,$table+8,$encoded,0,$encoded.Length)
    $cms=[Security.Cryptography.Pkcs.SignedCms]::new(); $cms.Decode($encoded)
    $signature=$cms.SignerInfos[0].GetSignature(); $position=-1
    for ($start=0;$start -le $encoded.Length-$signature.Length;$start++) {
        $matches=$true
        for($index=0;$index -lt $signature.Length;$index++) { if($encoded[$start+$index] -ne $signature[$index]) { $matches=$false; break } }
        if($matches) { $position=$table+8+$start; break }
    }
    if($position -lt 0) { throw 'Cannot locate embedded signature bytes for fixture.' }
    $bytes[$position]=$bytes[$position] -bxor 1
    [IO.File]::WriteAllBytes($path,$bytes); Update-ClaimedHash $fixture 'AuralisCable.sys'
}
Test-Tamper 'certificate-pin' { param($fixture)
    $path=Join-Path $fixture 'test-signing.json'; $meta=Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $meta.certificateSha256='0'*64
    [IO.File]::WriteAllText($path,($meta|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
}
Test-Tamper 'certificate-path-traversal' { param($fixture)
    $path=Join-Path $fixture 'test-signing.json'; $meta=Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $meta.certificateFile='../Auralis-Test.cer'
    [IO.File]::WriteAllText($path,($meta|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
}
Test-Tamper 'private-key-file' { param($fixture) [IO.File]::WriteAllText((Join-Path $fixture 'forbidden.pfx'),'not a key') }
$report=[ordered]@{success=$true;checksPassed=$checks.Count;checks=$checks.ToArray();baselineChecks=$baseline.checksPassed;outputPath=$output;installed=$false;systemTrustChanged=$false;securitySettingsChanged=$false;verifiedAtUtc=[DateTime]::UtcNow.ToString('o')}
[IO.File]::WriteAllText((Join-Path $output 'verification.json'),($report|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
$report|ConvertTo-Json -Depth 6
