#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$PackagePath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'driver/package'),
    [string]$KeyDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/signing/private'),
    [switch]$Plan
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$package = [IO.Path]::GetFullPath($PackagePath).TrimEnd('\')
$private = [IO.Path]::GetFullPath($KeyDirectory).TrimEnd('\')
if ($private.Equals($package,[StringComparison]::OrdinalIgnoreCase) -or $private.StartsWith($package + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or $package.StartsWith($private + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Private keys must be in a dedicated directory outside the driver package.' }
if ($private.Equals([IO.Path]::GetPathRoot($private).TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase)) { throw 'A volume root cannot be used as the private key directory.' }
foreach ($path in @($package,$private)) {
    $current = $path
    while ($current) {
        if (Test-Path -LiteralPath $current) { if (((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse paths are not allowed: $current" } }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }; $current=$parent
    }
}
if ($Plan) {
    [ordered]@{ action='self-sign-development-driver'; packagePath=$package; certificateFile='Auralis-Test.cer'; scheme='self-signed-test'; privateKeyPublished=$false; installsDriver=$false; changesSystemTrust=$false; changesTestSigning=$false; changesSecureBoot=$false; requiresPowerShell='7.2+' } | ConvertTo-Json
    return
}
foreach ($name in @('AuralisCable.inf','AuralisCable.sys')) { if (!(Test-Path -LiteralPath (Join-Path $package $name) -PathType Leaf)) { throw "Build the driver first. Missing: $name" } }
$signTool = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin/10.0.26100.0/x64/signtool.exe'
if (!(Test-Path -LiteralPath $signTool -PathType Leaf)) { throw 'Windows SDK 10.0.26100.0 SignTool x64 is required.' }
$wdk = & (Join-Path $PSScriptRoot 'Get-Wdk.ps1') -PassThru
$inf2Cat = Join-Path $wdk 'bin/10.0.26100.0/x86/Inf2Cat.exe'
if (!(Test-Path -LiteralPath $inf2Cat -PathType Leaf)) { throw 'The project WDK has no Inf2Cat tool.' }
[void][IO.Directory]::CreateDirectory($private)
$security = [Security.AccessControl.DirectorySecurity]::new()
$security.SetAccessRuleProtection($true,$false)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
function Test-PrivateSigningAcl([string]$Path, [switch]$Directory) {
    # An already restricted identity must remain usable from a normal user
    # token. Reapplying a newly created descriptor with Set-Acl can request
    # SeSecurityPrivilege even though no audit-rule change is intended.
    $currentAcl = Get-Acl -LiteralPath $Path
    if ($currentAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $identity.Value) { return $false }
    $allowedSids = @($identity.Value, 'S-1-5-18', 'S-1-5-32-544')
    $rules = @($currentAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    if ($rules.Count -ne 3 -or @($rules | ForEach-Object { $_.IdentityReference.Value } | Select-Object -Unique).Count -ne 3) { return $false }
    $inheritance = [Security.AccessControl.InheritanceFlags]::None
    if ($Directory) { $inheritance = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit' }
    foreach ($rule in $rules) {
        if ($allowedSids -cnotcontains $rule.IdentityReference.Value -or $rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl -or $rule.InheritanceFlags -ne $inheritance -or $rule.PropagationFlags -ne [Security.AccessControl.PropagationFlags]::None) { return $false }
    }
    if ($Directory) { return $currentAcl.AreAccessRulesProtected -and @($rules | Where-Object IsInherited).Count -eq 0 }
    if ($currentAcl.AreAccessRulesProtected) { return @($rules | Where-Object IsInherited).Count -eq 0 }
    # Existing key files may inherit the same three exclusive grants from the
    # dedicated protected directory. Accept only that exact parent and ACL.
    return [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path)).Equals($private, [StringComparison]::OrdinalIgnoreCase) -and @($rules | Where-Object { !$_.IsInherited }).Count -eq 0 -and (Test-PrivateSigningAcl $private -Directory)
}
$security.SetOwner($identity)
foreach ($sid in @($identity,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::FullControl,[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit',[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow))
}
if (!(Test-PrivateSigningAcl $private -Directory)) { Set-Acl -LiteralPath $private -AclObject $security }
if (!(Test-PrivateSigningAcl $private -Directory)) { throw 'The private signing directory ACL is not restricted to its owner, SYSTEM and Administrators.' }
$pfxPath = Join-Path $private 'Auralis-Development.pfx'
$passwordPath = Join-Path $private 'Auralis-Development.password.dpapi'
foreach ($privateFile in @($pfxPath,$passwordPath)) {
    if (Test-Path -LiteralPath $privateFile) {
        $item = Get-Item -LiteralPath $privateFile -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Private signing identity files must be ordinary files.' }
        $fileSecurity = [Security.AccessControl.FileSecurity]::new()
        $fileSecurity.SetAccessRuleProtection($true,$false); $fileSecurity.SetOwner($identity)
        foreach ($sid in @($identity,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
            $fileSecurity.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::FullControl,[Security.AccessControl.AccessControlType]::Allow))
        }
        if (!(Test-PrivateSigningAcl $privateFile)) { Set-Acl -LiteralPath $privateFile -AclObject $fileSecurity }
        if (!(Test-PrivateSigningAcl $privateFile)) { throw 'A private signing identity ACL is not restricted to its owner, SYSTEM and Administrators.' }
    }
}
if ((Test-Path -LiteralPath $pfxPath) -xor (Test-Path -LiteralPath $passwordPath)) { throw 'Incomplete private signing identity; inspect the private key directory without publishing it.' }
if (!(Test-Path -LiteralPath $pfxPath)) {
    $password = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
    $rsa = [Security.Cryptography.RSA]::Create(3072)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Auralis Development Test Signing, O=Auralis Local Development',$rsa,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false,$false,0,$true))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature,$true))
        $oids = [Security.Cryptography.OidCollection]::new(); [void]$oids.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids,$true))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension]::new($request.PublicKey,$false))
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddDays(-1),[DateTimeOffset]::UtcNow.AddYears(2))
        try { [IO.File]::WriteAllBytes($pfxPath,$certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx,$password)) } finally { $certificate.Dispose() }
        $protected = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($password),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
        [IO.File]::WriteAllBytes($passwordPath,$protected)
    } finally { $rsa.Dispose() }
} else {
    $password = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($passwordPath),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser))
}
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfxPath,$password,[Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
try {
    if ($certificate.NotAfter.ToUniversalTime() -lt [DateTime]::UtcNow.AddDays(1)) { throw 'The development signing certificate is expired or near expiry.' }
    $publicBytes = $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert)
    [IO.File]::WriteAllBytes((Join-Path $package 'Auralis-Test.cer'),$publicBytes)
    $logs = Join-Path $repository ('artifacts/signing/run-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($logs)
    # Never echo the command: /p contains the transient decrypted DPAPI password.
    & $signTool sign /fd SHA256 /f $pfxPath /p $password (Join-Path $package 'AuralisCable.sys') 2>&1 | Tee-Object -FilePath (Join-Path $logs 'sign-sys.log')
    if ($LASTEXITCODE -ne 0) { throw 'SignTool failed to sign the SYS.' }
    $operatingSystems = '10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64'
    & $inf2Cat ("/driver:$package") ("/os:$operatingSystems") /verbose 2>&1 | Tee-Object -FilePath (Join-Path $logs 'inf2cat.log')
    if ($LASTEXITCODE -ne 0) { throw 'Inf2Cat driver package validation or catalog generation failed.' }
    & $signTool sign /fd SHA256 /f $pfxPath /p $password (Join-Path $package 'AuralisCable.cat') 2>&1 | Tee-Object -FilePath (Join-Path $logs 'sign-cat.log')
    if ($LASTEXITCODE -ne 0) { throw 'SignTool failed to sign the catalog.' }
    $files = [ordered]@{}
    foreach ($name in @('AuralisCable.inf','AuralisCable.sys','AuralisCable.cat')) { $files[$name]=(Get-FileHash -LiteralPath (Join-Path $package $name) -Algorithm SHA256).Hash }
    $record = [ordered]@{ schemaVersion=1; scheme='self-signed-test'; certificateFile='Auralis-Test.cer'; certificateSha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($publicBytes)); certificateThumbprint=$certificate.Thumbprint; subject=$certificate.Subject; notBeforeUtc=$certificate.NotBefore.ToUniversalTime().ToString('o'); notAfterUtc=$certificate.NotAfter.ToUniversalTime().ToString('o'); digestAlgorithm='SHA256'; operatingSystems=$operatingSystems.Split(','); files=$files; trustedOnBuildMachine=$false; systemTrustModified=$false; testSigningModified=$false; secureBootModified=$false; driverInstalled=$false; kernelLoaded=$false; signedAtUtc=[DateTime]::UtcNow.ToString('o') }
    [IO.File]::WriteAllText((Join-Path $package 'test-signing.json'),($record | ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
    & (Join-Path $PSScriptRoot 'Test-DriverSignature.ps1') -PackagePath $package -ReportPath (Join-Path $logs 'verification.json')
    Write-Host "Self-signed development package created: $package"
    Write-Host 'No certificate trust, boot policy, device installation or kernel load was changed.'
} finally { $password=$null; $certificate.Dispose() }
