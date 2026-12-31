[CmdletBinding()]
param([string]$DriverDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$policyPath = Join-Path $repository 'scripts/TestCertificate.ps1'
if (!$DriverDirectory) { $DriverDirectory = Join-Path $repository 'driver/package' }
$passed = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw ('FAIL: ' + $Message) }
    $script:passed++
    Write-Output ('PASS: ' + $Message)
}
function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    $rejected = $false
    try { $null = & $Action } catch { $rejected = $true }
    Assert-True $rejected $Message
}
$tokens = $null; $parseErrors = $null
[void][Management.Automation.Language.Parser]::ParseFile($policyPath, [ref]$tokens, [ref]$parseErrors)
Assert-True (@($parseErrors).Count -eq 0) 'Shared policy parses without errors'
Assert-True (@([IO.File]::ReadAllBytes($policyPath) | Where-Object { $_ -gt 127 }).Count -eq 0) 'Shared policy is ASCII for Windows PowerShell 5.1'
# Dot-sourcing only declares functions. Every mutating call below requires the
# injected in-memory adapter; no LocalMachine store is opened by this test.
. $policyPath
$manifest = Get-Content -LiteralPath (Join-Path $DriverDirectory 'test-signing.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$identity = Read-AuralisTestCertificate $DriverDirectory -ExpectedPin $manifest.certificateSha256
try {
    Assert-True ($identity.CertificateSha256 -ceq $manifest.certificateSha256 -and $identity.CertificateThumbprint -ceq $manifest.certificateThumbprint) 'Public DER matches both manifest identities and outer pin'
    Assert-True (!$identity.Certificate.HasPrivateKey) 'Loaded certificate contains no private key'
    $future = $identity.Certificate.NotAfter.ToUniversalTime().AddDays(1)
    Assert-Rejected { Assert-AuralisPublicTestCertificate $identity.Certificate -ValidationTime $future } 'Expired certificate cannot be trusted for a new installation'
    Assert-AuralisPublicTestCertificate $identity.Certificate -ForRemoval -ValidationTime $future
    Assert-True $true 'Certificate expiration cannot block removal of installation-owned trust'
    $removalIdentity = Read-AuralisTestCertificate $DriverDirectory -ExpectedPin $manifest.certificateSha256 -ForRemoval
    try { Assert-True ($removalIdentity.CertificateSha256 -ceq $identity.CertificateSha256) 'Removal-mode read still binds the exact public DER pin' } finally { $removalIdentity.Certificate.Dispose() }
    Assert-Rejected { Read-AuralisTestCertificate $DriverDirectory -ExpectedPin ('0' * 64) } 'Reject a package certificate pin mismatch before any store access'
    Assert-Rejected { Read-AuralisTestCertificate $DriverDirectory -ExpectedPin '1234' } 'Reject a malformed outer certificate pin'

    function New-MemoryStore {
        $state = @{ Root = (New-Object 'Collections.Generic.List[object]'); TrustedPublisher = (New-Object 'Collections.Generic.List[object]'); Calls = (New-Object 'Collections.Generic.List[string]'); FailAdd = ''; FailAddAfterWrite = $false; FailRemove = ''; SuppressAdd = '' }
        $get = {
            param($StoreName, $Thumbprint)
            $state.Calls.Add(('get:' + $StoreName))
            foreach ($item in $state[$StoreName]) { if ($item.Thumbprint -ieq $Thumbprint) { $item } }
        }.GetNewClosure()
        $add = {
            param($StoreName, $Certificate)
            $state.Calls.Add(('add:' + $StoreName))
            if ($state.FailAdd -ceq $StoreName -and !$state.FailAddAfterWrite) { throw 'Injected failure before store write.' }
            if ($state.SuppressAdd -cne $StoreName) { $state[$StoreName].Add($Certificate) }
            if ($state.FailAdd -ceq $StoreName -and $state.FailAddAfterWrite) { throw 'Injected failure after store write.' }
        }.GetNewClosure()
        $remove = {
            param($StoreName, $Certificate)
            $state.Calls.Add(('remove:' + $StoreName))
            if ($state.FailRemove -ceq $StoreName) { throw 'Injected rollback failure.' }
            [void]$state[$StoreName].Remove($Certificate)
        }.GetNewClosure()
        return @{ State = $state; Adapter = @{ GetCertificates = $get; Add = $add; Remove = $remove } }
    }
    function Invoke-MemoryAdd($Memory, $Certificate = $identity) { Add-AuralisTestTrust $Certificate -ExpectedPin $identity.CertificateSha256 -StoreAdapter $Memory.Adapter }
    function Invoke-MemoryRemove($Memory, $Receipt) { Remove-AuralisTestTrust $Receipt -ExpectedPin $identity.CertificateSha256 -StoreAdapter $Memory.Adapter }

    $memory = New-MemoryStore
    $receipt = Invoke-MemoryAdd $memory
    $validatedReceipt = Assert-AuralisTestTrustReceipt $receipt -ExpectedPin $identity.CertificateSha256
    Assert-True ($validatedReceipt.certificateSha256 -ceq $identity.CertificateSha256 -and @($validatedReceipt.storesAdded).Count -eq 2) 'Pure receipt validation preserves the exact bounded ownership plan'
    Assert-True (@($receipt.storesAdded).Count -eq 2 -and $receipt.storesAdded[0] -ceq 'Root' -and $receipt.storesAdded[1] -ceq 'TrustedPublisher') 'Fresh import journals exactly both allowed stores'
    Assert-True ($memory.State.Root.Count -eq 1 -and $memory.State.TrustedPublisher.Count -eq 1) 'Fresh import writes both in-memory stores'
    $second = Invoke-MemoryAdd $memory
    Assert-True (@($second.storesAdded).Count -eq 0) 'Repeated import never claims preexisting certificate entries'
    $empty = Invoke-MemoryRemove $memory $second
    Assert-True ($memory.State.Root.Count -eq 1 -and $memory.State.TrustedPublisher.Count -eq 1 -and @($empty.storesAdded).Count -eq 0) 'Empty ownership receipt preserves both existing entries'
    $empty = Invoke-MemoryRemove $memory $receipt
    Assert-True ($memory.State.Root.Count -eq 0 -and $memory.State.TrustedPublisher.Count -eq 0 -and @($empty.storesAdded).Count -eq 0) 'Removal deletes only the importing transaction entries'
    $empty = Invoke-MemoryRemove $memory $receipt
    Assert-True (@($empty.storesAdded).Count -eq 0) 'Repeated removal tolerates already absent entries'

    foreach ($preexisting in @('Root', 'TrustedPublisher', 'Both')) {
        $memory = New-MemoryStore
        if ($preexisting -cin @('Root', 'Both')) { $memory.State.Root.Add($identity.Certificate) }
        if ($preexisting -cin @('TrustedPublisher', 'Both')) { $memory.State.TrustedPublisher.Add($identity.Certificate) }
        $receipt = Invoke-MemoryAdd $memory
        $expectedAdded = 1; if ($preexisting -ceq 'Both') { $expectedAdded = 0 }
        Assert-True (@($receipt.storesAdded).Count -eq $expectedAdded -and $receipt.storesAdded -cnotcontains $preexisting) ('Import does not claim preexisting store: ' + $preexisting)
        $null = Invoke-MemoryRemove $memory $receipt
        $expectedRoot = 0; if ($preexisting -cin @('Root', 'Both')) { $expectedRoot = 1 }
        $expectedPublisher = 0; if ($preexisting -cin @('TrustedPublisher', 'Both')) { $expectedPublisher = 1 }
        Assert-True ($memory.State.Root.Count -eq $expectedRoot -and $memory.State.TrustedPublisher.Count -eq $expectedPublisher) ('Uninstall preserves preexisting trust: ' + $preexisting)
    }

    foreach ($afterWrite in @($false, $true)) {
        $memory = New-MemoryStore; $memory.State.FailAdd = 'TrustedPublisher'; $memory.State.FailAddAfterWrite = $afterWrite
        $failure = $null
        try { $null = Invoke-MemoryAdd $memory } catch { $failure = $_.Exception }
        Assert-True ($null -ne $failure -and $failure.Data['TestTrustRollbackComplete'] -eq $true -and !$failure.Data.Contains('TestTrustReceipt')) ('Second-store failure rolls back, including provider failure after write: ' + $afterWrite)
        Assert-True ($memory.State.Root.Count -eq 0 -and $memory.State.TrustedPublisher.Count -eq 0) ('Failed import leaves no new trust: ' + $afterWrite)
    }
    $memory = New-MemoryStore; $memory.State.SuppressAdd = 'TrustedPublisher'
    Assert-Rejected { Invoke-MemoryAdd $memory } 'Import verifies that each provider write actually completed'
    Assert-True ($memory.State.Root.Count -eq 0 -and $memory.State.TrustedPublisher.Count -eq 0) 'A silent import failure also rolls back the first store'

    $memory = New-MemoryStore; $memory.State.Root.Add($identity.Certificate); $memory.State.FailAdd = 'TrustedPublisher'; $memory.State.FailAddAfterWrite = $true
    Assert-Rejected { Invoke-MemoryAdd $memory } 'Import failure is reported with a preexisting Root entry'
    Assert-True ($memory.State.Root.Count -eq 1 -and $memory.State.TrustedPublisher.Count -eq 0 -and $memory.State.Calls -cnotcontains 'remove:Root') 'Failure rollback preserves the preexisting Root entry'

    $memory = New-MemoryStore; $memory.State.FailAdd = 'TrustedPublisher'; $memory.State.FailRemove = 'Root'
    $failure = $null
    try { $null = Invoke-MemoryAdd $memory } catch { $failure = $_.Exception }
    Assert-True ($null -ne $failure -and $failure.Data['TestTrustRollbackComplete'] -eq $false -and $failure.Data.Contains('TestTrustReceipt')) 'Rollback failure exposes a recoverable pending receipt'
    $pending = $failure.Data['TestTrustReceipt']
    Assert-True (@($pending.storesAdded).Count -eq 1 -and $pending.storesAdded[0] -ceq 'Root' -and $memory.State.Root.Count -eq 1 -and $memory.State.TrustedPublisher.Count -eq 0) 'Pending receipt describes only actual unresolved trust'
    $memory.State.FailRemove = ''
    $null = Invoke-MemoryRemove $memory $pending
    Assert-True ($memory.State.Root.Count -eq 0) 'Pending import rollback can be recovered later'

    $memory = New-MemoryStore; $receipt = Invoke-MemoryAdd $memory; $memory.State.FailRemove = 'TrustedPublisher'
    $failure = $null
    try { $null = Invoke-MemoryRemove $memory $receipt } catch { $failure = $_.Exception }
    $pending = $failure.Data['TestTrustReceipt']
    Assert-True ($memory.State.Root.Count -eq 0 -and $memory.State.TrustedPublisher.Count -eq 1 -and @($pending.storesAdded).Count -eq 1 -and $pending.storesAdded[0] -ceq 'TrustedPublisher') 'Removal continues other stores and reports only unresolved ownership'
    $memory.State.FailRemove = ''; $null = Invoke-MemoryRemove $memory $pending
    Assert-True ($memory.State.TrustedPublisher.Count -eq 0) 'Pending uninstall cleanup can be retried'

    foreach ($stores in @(@('My'), @('root'), @('Root', 'Root'), @('Root', 'TrustedPublisher', 'My'), @($null))) {
        $memory = New-MemoryStore
        $bad = New-AuralisTestTrustReceipt $identity.CertificateSha256 $identity.CertificateThumbprint @()
        $bad.storesAdded = @($stores)
        Assert-Rejected { Assert-AuralisTestTrustReceipt $bad -ExpectedPin $identity.CertificateSha256 } 'Pure validation rejects an unsafe receipt without a store adapter'
        Assert-Rejected { Invoke-MemoryRemove $memory $bad } ('Reject unapproved or duplicate receipt store list: ' + ($stores -join ','))
        Assert-True ($memory.State.Calls.Count -eq 0) 'Invalid store list is rejected before opening any store'
    }
    $memory = New-MemoryStore
    $bad = New-AuralisTestTrustReceipt ('0' * 64) $identity.CertificateThumbprint @('Root')
    Assert-Rejected { Invoke-MemoryRemove $memory $bad } 'Removal rejects an outer pin mismatch before store access'
    Assert-True ($memory.State.Calls.Count -eq 0) 'Outer pin mismatch opens no certificate stores'
    $memory.State.Root.Add($identity.Certificate)
    Assert-Rejected { Remove-AuralisTestTrust $bad -StoreAdapter $memory.Adapter } 'Same SHA1 identifier with a different DER SHA256 cannot remove an entry'
    Assert-True ($memory.State.Root.Count -eq 1 -and $memory.State.Calls -cnotcontains 'remove:Root') 'Exact DER mismatch preserves the certificate entry'
    $forged = [pscustomobject]@{ Certificate = $identity.Certificate; CertificateSha256 = ('0' * 64); CertificateThumbprint = $identity.CertificateThumbprint }
    $memory = New-MemoryStore
    Assert-Rejected { Add-AuralisTestTrust $forged -StoreAdapter $memory.Adapter } 'Import independently verifies a supplied certificate object against its DER hash'
    Assert-True ($memory.State.Calls.Count -eq 0) 'Forged certificate identity opens no stores'

    # Scratch fixtures change files only, never the Windows certificate stores.
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('Auralis-Certificate-Policy-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($scratch)
    try {
        Copy-Item -LiteralPath (Join-Path $DriverDirectory 'Auralis-Test.cer') -Destination (Join-Path $scratch 'Auralis-Test.cer')
        foreach ($case in @('schema', 'scheme', 'path', 'pin', 'thumbprint', 'tampered-der')) {
            $copy = $manifest | ConvertTo-Json -Depth 8 | ConvertFrom-Json
            switch ($case) {
                'schema' { $copy.schemaVersion = 2 }
                'scheme' { $copy.scheme = 'production' }
                'path' { $copy.certificateFile = '../Auralis-Test.cer' }
                'pin' { $copy.certificateSha256 = '0' * 64 }
                'thumbprint' { $copy.certificateThumbprint = '0' * 40 }
                'tampered-der' {
                    $bytes = [IO.File]::ReadAllBytes((Join-Path $DriverDirectory 'Auralis-Test.cer')); $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1
                    [IO.File]::WriteAllBytes((Join-Path $scratch 'Auralis-Test.cer'), $bytes)
                }
            }
            [IO.File]::WriteAllText((Join-Path $scratch 'test-signing.json'), ($copy | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
            Assert-Rejected { Read-AuralisTestCertificate $scratch } ('Reject changed certificate metadata or DER: ' + $case)
        }
    } finally {
        $scratchFull = [IO.Path]::GetFullPath($scratch)
        $tempFull = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        if (!$scratchFull.StartsWith($tempFull, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($scratchFull) -cnotmatch '^Auralis-Certificate-Policy-[0-9a-f]{32}$') { throw 'Unsafe scratch cleanup path.' }
        Remove-Item -LiteralPath $scratchFull -Recurse -Force
    }
} finally { $identity.Certificate.Dispose() }
Write-Output ('PASS: ' + $passed + ' test-certificate checks; no certificate store, driver, boot policy or Windows security setting was changed.')
