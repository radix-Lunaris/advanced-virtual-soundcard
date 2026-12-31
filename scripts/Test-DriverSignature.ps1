#requires -Version 7.2
[CmdletBinding()]
param([string]$PackagePath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'driver/package'), [string]$ReportPath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Security.Cryptography.Pkcs
if ($null -eq ('AuralisOfflineCatalog' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class AuralisOfflineCatalog
{
    [DllImport("wintrust.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CryptCATAdminAcquireContext2(out IntPtr context, IntPtr subsystem, string algorithm, IntPtr policy, uint flags);
    [DllImport("wintrust.dll", SetLastError=true)] static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr context, SafeFileHandle file, ref uint length, byte[] hash, uint flags);
    [DllImport("wintrust.dll")] static extern bool CryptCATAdminReleaseContext(IntPtr context, uint flags);
    [DllImport("wintrust.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CryptCATOpen(string path, uint flags, IntPtr provider, uint version, uint encoding);
    [DllImport("wintrust.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CryptCATGetMemberInfo(IntPtr catalog, string referenceTag);
    [DllImport("wintrust.dll")] static extern bool CryptCATClose(IntPtr catalog);
    public static string AssertMember(string catalogPath, string memberPath)
    {
        IntPtr context=IntPtr.Zero, catalog=IntPtr.Zero;
        try {
            if(!CryptCATAdminAcquireContext2(out context, IntPtr.Zero, "SHA256", IntPtr.Zero, 0)) throw new Win32Exception();
            using(var file=File.OpenRead(memberPath)) {
                uint size=0;
                if(!CryptCATAdminCalcHashFromFileHandle2(context,file.SafeFileHandle,ref size,null,0)||size!=32) throw new Win32Exception();
                byte[] hash=new byte[size];
                if(!CryptCATAdminCalcHashFromFileHandle2(context,file.SafeFileHandle,ref size,hash,0)) throw new Win32Exception();
                string tag=BitConverter.ToString(hash).Replace("-","");
                catalog=CryptCATOpen(catalogPath,0,IntPtr.Zero,0x200,0);
                if(catalog==IntPtr.Zero||catalog==new IntPtr(-1)) throw new Win32Exception();
                if(CryptCATGetMemberInfo(catalog,tag)==IntPtr.Zero) throw new InvalidDataException("File digest is absent from the signed catalog: "+Path.GetFileName(memberPath));
                return tag;
            }
        } finally { if(catalog!=IntPtr.Zero&&catalog!=new IntPtr(-1)) CryptCATClose(catalog); if(context!=IntPtr.Zero) CryptCATAdminReleaseContext(context,0); }
    }
}
'@
}
$root = [IO.Path]::GetFullPath($PackagePath)
$checks = [Collections.Generic.List[object]]::new()
function Assert-DriverCheck([bool]$Condition, [string]$Name) {
    if (!$Condition) { throw "Driver verification failed: $Name" }
    $checks.Add([ordered]@{ name=$Name; passed=$true })
}
$metadata = Get-Content -LiteralPath (Join-Path $root 'test-signing.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Assert-DriverCheck ($metadata.scheme -ceq 'self-signed-test') 'Explicit development self-signing scheme'
Assert-DriverCheck ($metadata.certificateFile -ceq 'Auralis-Test.cer') 'Certificate path is fixed and local'
$certificatePath = Join-Path $root 'Auralis-Test.cer'
$certificateBytes = [IO.File]::ReadAllBytes($certificatePath)
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificateBytes)
Assert-DriverCheck (!$certificate.HasPrivateKey) 'Package certificate contains no private key'
Assert-DriverCheck (([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($certificateBytes))) -ceq $metadata.certificateSha256) 'Certificate DER SHA256 matches metadata'
Assert-DriverCheck ($certificate.Thumbprint -ceq $metadata.certificateThumbprint) 'Certificate SHA1 identifier matches metadata'
Assert-DriverCheck ($certificate.Subject -ceq $certificate.Issuer) 'Certificate is explicitly self-signed'
Assert-DriverCheck ($certificate.NotBefore.ToUniversalTime() -le [DateTime]::UtcNow -and $certificate.NotAfter.ToUniversalTime() -gt [DateTime]::UtcNow) 'Certificate is within its validity interval'
$chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
try {
    $chain.ChainPolicy.TrustMode = [Security.Cryptography.X509Certificates.X509ChainTrustMode]::CustomRootTrust
    [void]$chain.ChainPolicy.CustomTrustStore.Add($certificate)
    $chain.ChainPolicy.RevocationMode = [Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
    $chain.ChainPolicy.DisableCertificateDownloads = $true
    [void]$chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    Assert-DriverCheck ($chain.Build($certificate)) 'Code signing chain verifies against only the supplied development root'
} finally { $chain.Dispose() }
$catalogPath = Join-Path $root 'AuralisCable.cat'
$cms = [Security.Cryptography.Pkcs.SignedCms]::new()
$cms.Decode([IO.File]::ReadAllBytes($catalogPath))
Assert-DriverCheck ($cms.SignerInfos.Count -eq 1) 'Catalog has exactly one signer'
Assert-DriverCheck ($cms.SignerInfos[0].DigestAlgorithm.Value -ceq '2.16.840.1.101.3.4.2.1') 'Catalog uses SHA256 signing digest'
$cms.CheckSignature($true)
Assert-DriverCheck $true 'Catalog CMS cryptographic signature verifies without machine trust changes'
Assert-DriverCheck (([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($cms.SignerInfos[0].Certificate.RawData))) -ceq $metadata.certificateSha256) 'Catalog signer matches exact development certificate'
foreach ($name in @('AuralisCable.inf','AuralisCable.sys','AuralisCable.cat')) {
    Assert-DriverCheck ((Get-FileHash -LiteralPath (Join-Path $root $name) -Algorithm SHA256).Hash -ceq $metadata.files.$name) "File SHA256: $name"
}
foreach ($name in @('AuralisCable.inf','AuralisCable.sys')) {
    $null = [AuralisOfflineCatalog]::AssertMember($catalogPath, (Join-Path $root $name))
    Assert-DriverCheck $true "Native SHA256 catalog member: $name"
}
$image = [IO.File]::ReadAllBytes((Join-Path $root 'AuralisCable.sys'))
Assert-DriverCheck ($image.Length -gt 64 -and [BitConverter]::ToUInt16($image,0) -eq 0x5A4D) 'SYS has a bounded DOS header'
$pe = [BitConverter]::ToInt32($image,0x3C)
Assert-DriverCheck ($pe -gt 0 -and $pe -le $image.Length - 24 - 152 -and [BitConverter]::ToUInt32($image,$pe) -eq 0x00004550 -and [BitConverter]::ToUInt16($image,$pe+24) -eq 0x20B) 'SYS has valid x64 PE headers'
$certificateTable = [BitConverter]::ToUInt32($image,$pe+24+112+32)
$certificateTableSize = [BitConverter]::ToUInt32($image,$pe+24+112+36)
Assert-DriverCheck ($certificateTable -gt 0 -and $certificateTable % 8 -eq 0 -and $certificateTableSize -ge 8 -and $certificateTable -le $image.Length - $certificateTableSize) 'SYS certificate table is inside the image'
$winCertificateSize = [BitConverter]::ToUInt32($image,$certificateTable)
Assert-DriverCheck ($winCertificateSize -gt 8 -and $winCertificateSize -le $certificateTableSize -and (($winCertificateSize+7) -band (-bnot 7)) -eq $certificateTableSize -and [BitConverter]::ToUInt16($image,$certificateTable+4) -eq 0x200 -and [BitConverter]::ToUInt16($image,$certificateTable+6) -eq 2) 'SYS has one complete PKCS7 WIN_CERTIFICATE'
$embeddedBytes = [byte[]]::new($winCertificateSize-8)
[Array]::Copy($image,$certificateTable+8,$embeddedBytes,0,$embeddedBytes.Length)
$embedded = [Security.Cryptography.Pkcs.SignedCms]::new()
$embedded.Decode($embeddedBytes)
Assert-DriverCheck ($embedded.SignerInfos.Count -eq 1 -and $embedded.ContentInfo.ContentType.Value -ceq '1.3.6.1.4.1.311.2.1.4' -and $embedded.SignerInfos[0].DigestAlgorithm.Value -ceq '2.16.840.1.101.3.4.2.1') 'SYS has one SHA256 Authenticode signer'
$embedded.CheckSignature($true)
Assert-DriverCheck $true 'SYS embedded CMS cryptographic signature verifies'
Assert-DriverCheck (([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($embedded.SignerInfos[0].Certificate.RawData))) -ceq $metadata.certificateSha256) 'SYS embedded signer matches exact development certificate'
Assert-DriverCheck (@(Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object { $_.Extension -in @('.pfx','.p12','.key','.pvk') }).Count -eq 0) 'Driver package contains no private key files'
$result = [ordered]@{ success=$true; mode='offline-self-signed-driver-validation'; packagePath=$root; checksPassed=$checks.Count; checks=$checks.ToArray(); certificateSha256=$metadata.certificateSha256; certificateThumbprint=$certificate.Thumbprint; installed=$false; systemTrustChanged=$false; securitySettingsChanged=$false; kernelLoaded=$false; verifiedAtUtc=[DateTime]::UtcNow.ToString('o') }
$json = $result | ConvertTo-Json -Depth 6
if ($ReportPath) { [IO.File]::WriteAllText([IO.Path]::GetFullPath($ReportPath),$json,[Text.UTF8Encoding]::new($false)) }
Write-Output $json
