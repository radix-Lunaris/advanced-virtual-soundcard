# Shared test-certificate policy. Dot-sourcing this file performs no store I/O.
# Windows PowerShell 5.1 compatible; production writes require the caller's consent.

function ConvertTo-AuralisCertificatePin([string]$Value, [int]$Length = 64) {
    if ([string]::IsNullOrEmpty($Value) -or $Value -cnotmatch ('\A[0-9A-Fa-f]{' + $Length + '}\z')) {
        throw 'Invalid test-certificate hash.'
    }
    return $Value.ToUpperInvariant()
}

function Get-AuralisCertificateSha256([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    if ($null -eq $Certificate) { throw 'A public test certificate is required.' }
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($algorithm.ComputeHash($Certificate.RawData))).Replace('-', '') }
    finally { $algorithm.Dispose() }
}

function Assert-AuralisPublicTestCertificate([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate, [switch]$ForRemoval, [DateTime]$ValidationTime = [DateTime]::UtcNow) {
    if ($null -eq $Certificate -or $Certificate.HasPrivateKey) { throw 'Only a public test certificate is accepted.' }
    if ($Certificate.Subject -cne $Certificate.Issuer) { throw 'The development test certificate must be self-issued.' }
    if (!$ForRemoval -and ($Certificate.NotBefore.ToUniversalTime() -gt $ValidationTime.ToUniversalTime() -or $Certificate.NotAfter.ToUniversalTime() -le $ValidationTime.ToUniversalTime())) { throw 'The test certificate is not currently valid.' }
    $basic = @($Certificate.Extensions | Where-Object { $_.Oid.Value -ceq '2.5.29.19' })
    if ($basic.Count -ne 1) { throw 'The test certificate requires an explicit non-CA constraint.' }
    $constraints = New-Object Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($basic[0], $basic[0].Critical)
    if ($constraints.CertificateAuthority) { throw 'A CA certificate cannot be installed as the Auralis test signer.' }
    $usage = @($Certificate.Extensions | Where-Object { $_.Oid.Value -ceq '2.5.29.15' })
    if ($usage.Count -ne 1) { throw 'The test certificate requires a signing key usage.' }
    $keyUsage = New-Object Security.Cryptography.X509Certificates.X509KeyUsageExtension($usage[0], $usage[0].Critical)
    if (($keyUsage.KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature) -eq 0 -or ($keyUsage.KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign) -ne 0) { throw 'The test certificate must sign code, not certificates.' }
    $eku = @($Certificate.Extensions | Where-Object { $_.Oid.Value -ceq '2.5.29.37' })
    if ($eku.Count -ne 1) { throw 'The test certificate requires an explicit code-signing EKU.' }
    $enhancedUsage = New-Object Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension($eku[0], $eku[0].Critical)
    $oids = @($enhancedUsage.EnhancedKeyUsages | ForEach-Object { $_.Value })
    if ($oids.Count -ne 1 -or $oids[0] -cne '1.3.6.1.5.5.7.3.3') { throw 'Only a dedicated code-signing test certificate is accepted.' }
}

function Assert-AuralisCertificateFilePath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            if (((Get-Item -LiteralPath $current -Force -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Reparse points are not accepted for test-certificate metadata.' }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
}

function Read-AuralisTestCertificate {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0)][string]$DriverDirectory, [string]$ExpectedPin, [switch]$ForRemoval)
    $directory = [IO.Path]::GetFullPath($DriverDirectory)
    $manifestPath = Join-Path $directory 'test-signing.json'
    $certificatePath = Join-Path $directory 'Auralis-Test.cer'
    foreach ($path in @($manifestPath, $certificatePath)) {
        Assert-AuralisCertificateFilePath $path
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw 'The test-signing manifest and public certificate are required.' }
    }
    if ((Get-Item -LiteralPath $manifestPath -Force).Length -gt 65536 -or (Get-Item -LiteralPath $certificatePath -Force).Length -gt 65536) { throw 'Test-certificate metadata exceeds its size limit.' }
    $metadata = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if ($metadata.schemaVersion -ne 1 -or $metadata.scheme -cne 'self-signed-test' -or $metadata.certificateFile -cne 'Auralis-Test.cer') { throw 'Unsupported test-signing manifest.' }
    $pin = ConvertTo-AuralisCertificatePin ([string]$metadata.certificateSha256)
    $thumbprint = ConvertTo-AuralisCertificatePin ([string]$metadata.certificateThumbprint) 40
    if ($PSBoundParameters.ContainsKey('ExpectedPin') -and $pin -cne (ConvertTo-AuralisCertificatePin $ExpectedPin)) { throw 'The test certificate does not match the package certificate pin.' }
    $certificate = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList @(,([IO.File]::ReadAllBytes($certificatePath)))
    try {
        if ((Get-AuralisCertificateSha256 $certificate) -cne $pin -or $certificate.Thumbprint.ToUpperInvariant() -cne $thumbprint) { throw 'The public test certificate does not match its manifest hashes.' }
        # Expiration must never prevent removing this exact installation's trust.
        Assert-AuralisPublicTestCertificate $certificate -ForRemoval:$ForRemoval
        return [pscustomobject]@{ Certificate = $certificate; CertificateSha256 = $pin; CertificateThumbprint = $thumbprint; ManifestPath = $manifestPath }
    } catch { $certificate.Dispose(); throw }
}

function New-AuralisTestTrustReceipt([string]$Pin, [string]$Thumbprint, [string[]]$StoresAdded) {
    return [pscustomobject][ordered]@{ certificateSha256 = $Pin; certificateThumbprint = $Thumbprint; storesAdded = @($StoresAdded) }
}

function New-AuralisMachineCertificateStoreAdapter {
    return @{
        GetCertificates = {
            param([string]$StoreName, [string]$Thumbprint)
            $store = New-Object Security.Cryptography.X509Certificates.X509Store($StoreName, [Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine)
            try {
                $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly -bor [Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly)
                foreach ($item in $store.Certificates.Find([Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint, $Thumbprint, $false)) { $item }
            } finally { $store.Close() }
        }
        Add = {
            param([string]$StoreName, [Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)
            $store = New-Object Security.Cryptography.X509Certificates.X509Store($StoreName, [Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine)
            try { $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite -bor [Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly); $store.Add($Certificate) }
            finally { $store.Close() }
        }
        Remove = {
            param([string]$StoreName, [Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)
            $store = New-Object Security.Cryptography.X509Certificates.X509Store($StoreName, [Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine)
            try { $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite -bor [Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly); $store.Remove($Certificate) }
            finally { $store.Close() }
        }
    }
}

function Assert-AuralisStoreAdapter($Adapter) {
    if ($Adapter -isnot [Collections.IDictionary]) { throw 'Invalid certificate-store adapter.' }
    foreach ($operation in @('GetCertificates', 'Add', 'Remove')) {
        if (!$Adapter.Contains($operation) -or $Adapter[$operation] -isnot [scriptblock]) { throw 'Invalid certificate-store adapter operation.' }
    }
}

function Get-AuralisExactStoreCertificates($Adapter, [string]$StoreName, [string]$Thumbprint, [string]$Pin) {
    if ($StoreName -cnotin @('Root', 'TrustedPublisher')) { throw 'Certificate store is outside the installation allowlist.' }
    $operation = $Adapter['GetCertificates']
    foreach ($certificate in @(& $operation $StoreName $Thumbprint)) {
        if ($null -eq $certificate) { continue }
        if ($certificate -isnot [Security.Cryptography.X509Certificates.X509Certificate2] -or $certificate.Thumbprint.ToUpperInvariant() -cne $Thumbprint -or (Get-AuralisCertificateSha256 $certificate) -cne $Pin) { throw 'A certificate-store entry does not match the exact certificate identity. It was preserved.' }
        $certificate
    }
}

function Assert-AuralisTestTrustReceipt {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0)]$Receipt, [string]$ExpectedPin)
    $pin = ConvertTo-AuralisCertificatePin ([string]$Receipt.certificateSha256)
    $thumbprint = ConvertTo-AuralisCertificatePin ([string]$Receipt.certificateThumbprint) 40
    if ($PSBoundParameters.ContainsKey('ExpectedPin') -and $pin -cne (ConvertTo-AuralisCertificatePin $ExpectedPin)) { throw 'The trust receipt does not match the package certificate pin.' }
    $stores = @($Receipt.storesAdded)
    if ($stores.Count -gt 2 -or @($stores | Select-Object -Unique).Count -ne $stores.Count) { throw 'Invalid certificate-store receipt.' }
    foreach ($storeName in $stores) { if ($storeName -isnot [string] -or $storeName -cnotin @('Root', 'TrustedPublisher')) { throw 'Certificate-store receipt contains an unapproved store.' } }
    return (New-AuralisTestTrustReceipt $pin $thumbprint $stores)
}

function Remove-AuralisTestTrust {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0)]$Receipt, [string]$ExpectedPin, $StoreAdapter)
    $validationArguments = @{}
    if ($PSBoundParameters.ContainsKey('ExpectedPin')) { $validationArguments.ExpectedPin = $ExpectedPin }
    $validated = Assert-AuralisTestTrustReceipt $Receipt @validationArguments
    $pin = $validated.certificateSha256
    $thumbprint = $validated.certificateThumbprint
    $stores = @($validated.storesAdded)
    if ($null -eq $StoreAdapter) { $StoreAdapter = New-AuralisMachineCertificateStoreAdapter }
    Assert-AuralisStoreAdapter $StoreAdapter
    $pending = New-Object 'Collections.Generic.List[string]'
    $errors = New-Object 'Collections.Generic.List[string]'
    for ($index = $stores.Count - 1; $index -ge 0; $index--) {
        $storeName = $stores[$index]
        try {
            $matches = @(Get-AuralisExactStoreCertificates $StoreAdapter $storeName $thumbprint $pin)
            foreach ($certificate in $matches) { $operation = $StoreAdapter['Remove']; $null = & $operation $storeName $certificate }
            if (@(Get-AuralisExactStoreCertificates $StoreAdapter $storeName $thumbprint $pin).Count -ne 0) { throw 'Certificate-store removal did not complete.' }
        } catch { $pending.Add($storeName); $errors.Add(($storeName + ': ' + $_.Exception.Message)) }
    }
    $remaining = New-AuralisTestTrustReceipt $pin $thumbprint ($pending.ToArray())
    if ($errors.Count -gt 0) {
        $failure = New-Object InvalidOperationException('Could not remove all installation-owned test trust: ' + ($errors -join '; '))
        $failure.Data['TestTrustReceipt'] = $remaining
        throw $failure
    }
    return $remaining
}

function Add-AuralisTestTrust {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0)]$TestCertificate, [string]$ExpectedPin, $StoreAdapter)
    $certificate = $TestCertificate.Certificate
    Assert-AuralisPublicTestCertificate $certificate
    $pin = ConvertTo-AuralisCertificatePin ([string]$TestCertificate.CertificateSha256)
    $thumbprint = ConvertTo-AuralisCertificatePin ([string]$TestCertificate.CertificateThumbprint) 40
    if ((Get-AuralisCertificateSha256 $certificate) -cne $pin -or $certificate.Thumbprint.ToUpperInvariant() -cne $thumbprint) { throw 'The test-certificate object does not match its hashes.' }
    if ($PSBoundParameters.ContainsKey('ExpectedPin') -and $pin -cne (ConvertTo-AuralisCertificatePin $ExpectedPin)) { throw 'The test certificate does not match the package certificate pin.' }
    if ($null -eq $StoreAdapter) { $StoreAdapter = New-AuralisMachineCertificateStoreAdapter }
    Assert-AuralisStoreAdapter $StoreAdapter
    $added = New-Object 'Collections.Generic.List[string]'
    try {
        foreach ($storeName in @('Root', 'TrustedPublisher')) {
            if (@(Get-AuralisExactStoreCertificates $StoreAdapter $storeName $thumbprint $pin).Count -gt 0) { continue }
            # Journal before Add: a provider can throw after its write completed.
            $added.Add($storeName)
            $operation = $StoreAdapter['Add']; $null = & $operation $storeName $certificate
            if (@(Get-AuralisExactStoreCertificates $StoreAdapter $storeName $thumbprint $pin).Count -eq 0) { throw 'Certificate-store import did not complete.' }
        }
        return (New-AuralisTestTrustReceipt $pin $thumbprint ($added.ToArray()))
    } catch {
        $original = $_.Exception
        $pending = New-AuralisTestTrustReceipt $pin $thumbprint ($added.ToArray())
        $rollbackError = $null
        try { $pending = Remove-AuralisTestTrust $pending -ExpectedPin $pin -StoreAdapter $StoreAdapter }
        catch { $rollbackError = $_.Exception; if ($rollbackError.Data.Contains('TestTrustReceipt')) { $pending = $rollbackError.Data['TestTrustReceipt'] } }
        $message = 'Could not import the Auralis test certificate: ' + $original.Message
        if ($null -ne $rollbackError) { $message += ' Rollback requires recovery: ' + $rollbackError.Message }
        $failure = New-Object InvalidOperationException($message, $original)
        $failure.Data['TestTrustRollbackComplete'] = (@($pending.storesAdded).Count -eq 0)
        if (@($pending.storesAdded).Count -gt 0) { $failure.Data['TestTrustReceipt'] = $pending }
        throw $failure
    }
}
