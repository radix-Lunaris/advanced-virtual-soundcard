using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Auralis.DeviceSetup;

internal sealed record ValidatedTestPackage(ValidatedPackage Package, string ManifestPath, string CertificatePath,
    string CertificateSha256, string CertificateThumbprint)
{
    public string SigningMode => "test-self-signed";
    public bool ProductionTrusted => false;
    public bool SystemTrustChanged => false;
}

/// <summary>An explicit offline policy. It never substitutes for normal Windows catalog trust.</summary>
internal static class TestPackageValidator
{
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";
    private const string Sha256RsaOid = "1.2.840.113549.1.1.11";
    private const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";

    internal static ValidatedTestPackage Validate(string infPath, string? manifestPath = null)
    {
        var package = PackageValidator.ValidateLayout(infPath);
        string folder = Path.GetFullPath(Path.GetDirectoryName(package.InfPath)!);
        manifestPath = Path.GetFullPath(manifestPath ?? Path.Combine(folder, "test-signing.json"));
        if (!manifestPath.Equals(Path.Combine(folder, "test-signing.json"), StringComparison.OrdinalIgnoreCase))
            throw new SecurityException("The test-signing manifest must be test-signing.json beside AuralisCable.inf.");
        string certificatePath = Path.Combine(folder, "Auralis-Test.cer");
        foreach (string path in new[] { package.InfPath, package.DriverPath, package.CatalogPath, manifestPath, certificatePath })
            AssertRegularFile(path);
        // Prevent replacement while the manifest, native catalog and signatures
        // are being checked. No verification step opens a certificate store.
        using var infLock = File.Open(package.InfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sysLock = File.Open(package.DriverPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var catLock = File.Open(package.CatalogPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var manifestLock = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var certificateLock = File.Open(certificatePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var document = JsonDocument.Parse(manifestLock, new JsonDocumentOptions { MaxDepth = 16 });
        var metadata = document.RootElement;
        AssertNoDuplicateProperties(metadata);
        if (metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("schemaVersion", out var schema) ||
            !schema.TryGetInt32(out int schemaVersion) || schemaVersion != 1 ||
            RequiredString(metadata, "scheme") != "self-signed-test" ||
            RequiredString(metadata, "certificateFile") != "Auralis-Test.cer")
            throw new SecurityException("Unrecognized explicit self-signed test driver manifest.");
        string pin = RequiredHex(metadata, "certificateSha256", 64);
        string thumbprint = RequiredHex(metadata, "certificateThumbprint", 40);
        byte[] certificateBytes = ReadBytes(certificateLock, 65536);
        if (Convert.ToHexString(SHA256.HashData(certificateBytes)) != pin)
            throw new SecurityException("The development certificate does not match its pinned DER SHA256.");
        using var certificate = X509CertificateLoader.LoadCertificate(certificateBytes);
        if (!certificate.RawData.AsSpan().SequenceEqual(certificateBytes) || certificate.Thumbprint != thumbprint)
            throw new SecurityException("The pinned certificate must be one exact DER certificate with the declared thumbprint.");
        ValidateCertificate(certificate, DateTimeOffset.UtcNow);
        if (!metadata.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object || files.EnumerateObject().Count() != 3)
            throw new SecurityException("The test manifest must hash exactly the INF, SYS and CAT files.");
        foreach (var entry in new[] { ("AuralisCable.inf", infLock), ("AuralisCable.sys", sysLock), ("AuralisCable.cat", catLock) })
        {
            string expected = RequiredHex(files, entry.Item1, 64);
            entry.Item2.Position = 0;
            if (Convert.ToHexString(SHA256.HashData(entry.Item2)) != expected)
                throw new SecurityException("Test package file SHA256 mismatch: " + entry.Item1);
        }
        VerifySignedMessage(package.CatalogPath, certificate);
        // Windows test signing with Memory Integrity also requires signed images.
        // The catalog check below binds the entire SYS to this same signer.
        VerifySignedMessage(package.DriverPath, certificate, verifyImageDigest: true);
        VerifyCatalogMember(package.CatalogPath, package.InfPath);
        VerifyCatalogMember(package.CatalogPath, package.DriverPath);
        return new(package, manifestPath, certificatePath, pin, thumbprint);
    }

    internal static void ValidateCertificate(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (certificate.HasPrivateKey || !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
            throw new SecurityException("A public, dedicated self-signed development certificate is required.");
        if (now.UtcDateTime < certificate.NotBefore.ToUniversalTime() || now.UtcDateTime >= certificate.NotAfter.ToUniversalTime())
            throw new SecurityException("The development certificate is outside its validity interval. Rebuild and re-sign the test package.");
        var extensions = certificate.Extensions.Cast<X509Extension>().ToArray();
        if (extensions.GroupBy(extension => extension.Oid?.Value).Any(group => group.Count() != 1))
            throw new SecurityException("Duplicate certificate extensions are not accepted.");
        var constraints = extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
        var usage = extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
        var eku = extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (constraints is null || constraints.CertificateAuthority || usage is null ||
            (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0 ||
            (usage.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0 || eku is null ||
            eku.EnhancedKeyUsages.Count != 1 || eku.EnhancedKeyUsages[0].Value != CodeSigningOid)
            throw new SecurityException("The dedicated development certificate requires non-CA, DigitalSignature and only Code Signing EKU.");
        using RSA? rsa = certificate.GetRSAPublicKey();
        if (rsa is null || rsa.KeySize < 2048 || certificate.SignatureAlgorithm.Value != Sha256RsaOid)
            throw new SecurityException("The development certificate requires RSA 2048 or stronger and a SHA256 RSA self-signature.");
        // Check the root's own signature explicitly: trust anchors are not
        // necessarily self-signature checked by a chain engine.
        var reader = new AsnReader(certificate.RawData, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        ReadOnlyMemory<byte> toBeSigned = sequence.ReadEncodedValue();
        var algorithm = sequence.ReadSequence();
        if (algorithm.ReadObjectIdentifier() != Sha256RsaOid) throw new SecurityException("Unexpected certificate signature algorithm.");
        if (algorithm.HasData) algorithm.ReadNull();
        algorithm.ThrowIfNotEmpty();
        byte[] signature = sequence.ReadBitString(out int unusedBits);
        sequence.ThrowIfNotEmpty();
        reader.ThrowIfNotEmpty();
        if (unusedBits != 0 || !rsa.VerifyData(toBeSigned.Span, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new SecurityException("The development certificate self-signature is invalid.");
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningOid));
        if (!chain.Build(certificate) || chain.ChainElements.Count != 1 ||
            !chain.ChainElements[0].Certificate.RawData.AsSpan().SequenceEqual(certificate.RawData))
            throw new SecurityException("The development certificate failed isolated code-signing chain validation.");
    }

    private static void AssertNoDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new SecurityException("Duplicate test manifest property: " + property.Name);
                AssertNoDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) AssertNoDuplicateProperties(item);
    }

    private static string RequiredString(JsonElement metadata, string name) =>
        metadata.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new SecurityException("Missing test manifest string: " + name);

    private static string RequiredHex(JsonElement metadata, string name, int size)
    {
        string value = RequiredString(metadata, name);
        if (value.Length != size || value.Any(character => character is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new SecurityException("Expected an uppercase hexadecimal test manifest value: " + name);
        return value;
    }

    private static void AssertRegularFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0) throw new FileNotFoundException("A required test package file is missing or empty.", path);
        for (FileSystemInfo? entry = file; entry is not null; entry = entry is FileInfo child ? child.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new SecurityException("Test package reparse paths are not accepted.");
    }

    private static byte[] ReadBytes(FileStream stream, int maximum)
    {
        if (stream.Length > maximum) throw new SecurityException("The development certificate is too large.");
        byte[] result = new byte[checked((int)stream.Length)];
        stream.ReadExactly(result);
        return result;
    }

    private static void VerifySignedMessage(string path, X509Certificate2 pinnedCertificate, bool verifyImageDigest = false)
    {
        nint store = 0, message = 0, signer = 0;
        try
        {
            // CryptMsgGetAndVerifySigner verifies the PKCS#7 cryptographic
            // signature only. Trust is supplied above by the exact pinned CER.
            if (!Native.CryptQueryObject(1, path, (1u << 8) | (1u << 10), 1u << 1, 0,
                    out _, out _, out _, out store, out message, 0))
                throw new SecurityException("Cannot decode the signed test package message: " + Path.GetFileName(path), NativeErrors.LastWin32("CryptQueryObject: decode signed message"));
            uint size = 4;
            var count = new byte[4];
            if (!Native.CryptMsgGetParam(message, 5, 0, count, ref size))
                throw NativeErrors.LastWin32("CryptMsgGetParam: read signed message signer count");
            if (size != 4 || BitConverter.ToInt32(count) != 1)
                throw new SecurityException("The test package must contain exactly one signer: " + Path.GetFileName(path));
            if (!Native.CryptMsgGetAndVerifySigner(message, 0, 0, 0, out signer, out uint signerIndex))
                throw new SecurityException("The test package cryptographic signature is invalid: " + Path.GetFileName(path), NativeErrors.LastWin32("CryptMsgGetAndVerifySigner: verify package signature"));
            if (signer == 0 || signerIndex != 0) throw new SecurityException("The test package must have one verifiable signer.");
            var context = Marshal.PtrToStructure<CertContext>(signer);
            if (context.Size != pinnedCertificate.RawData.Length) throw new SecurityException("The test package signer does not match the pinned certificate.");
            var encoded = new byte[context.Size];
            Marshal.Copy(context.Encoded, encoded, 0, encoded.Length);
            if (!encoded.AsSpan().SequenceEqual(pinnedCertificate.RawData)) throw new SecurityException("The test package signer does not match the pinned certificate.");
            size = 0;
            if (!Native.CryptMsgGetParam(message, 8, 0, null, ref size))
                throw NativeErrors.LastWin32("CryptMsgGetParam: read signer algorithm size");
            if (size < IntPtr.Size || size > 65536)
                throw new SecurityException("The test package signer digest algorithm cannot be read.");
            nint algorithm = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                if (!Native.CryptMsgGetParamPointer(message, 8, 0, algorithm, ref size))
                    throw NativeErrors.LastWin32("CryptMsgGetParam: read signer digest algorithm");
                if (Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(algorithm)) != Sha256Oid)
                    throw new SecurityException("The test package signature must use SHA256.");
            }
            finally { Marshal.FreeHGlobal(algorithm); }
            if (verifyImageDigest)
            {
                // A valid CMS from another image must not count as an embedded
                // signature of this SYS. PE catalog hashing excludes the
                // certificate table, so verify the inner Authenticode digest too.
                byte[] content = ReadMessageParameter(message, 2);
                var contentReader = new AsnReader(content, AsnEncodingRules.BER);
                var indirect = contentReader.ReadSequence();
                var data = indirect.ReadSequence();
                if (data.ReadObjectIdentifier() != "1.3.6.1.4.1.311.2.1.15")
                    throw new SecurityException("The embedded signature does not describe a PE image.");
                if (data.HasData) data.ReadEncodedValue();
                data.ThrowIfNotEmpty();
                var digestInfo = indirect.ReadSequence();
                var digestAlgorithm = digestInfo.ReadSequence();
                if (digestAlgorithm.ReadObjectIdentifier() != Sha256Oid)
                    throw new SecurityException("The embedded PE image digest must use SHA256.");
                if (digestAlgorithm.HasData) digestAlgorithm.ReadNull();
                digestAlgorithm.ThrowIfNotEmpty();
                byte[] signedImageDigest = digestInfo.ReadOctetString();
                digestInfo.ThrowIfNotEmpty();
                indirect.ThrowIfNotEmpty();
                contentReader.ThrowIfNotEmpty();
                if (!CryptographicOperations.FixedTimeEquals(signedImageDigest, CalculateFileDigest(path)))
                    throw new SecurityException("The embedded signature image digest does not match the current SYS.");
            }
        }
        finally
        {
            if (signer != 0) Native.CertFreeCertificateContext(signer);
            if (message != 0) Native.CryptMsgClose(message);
            if (store != 0) Native.CertCloseStore(store, 0);
        }
    }

    private static byte[] ReadMessageParameter(nint message, uint parameter)
    {
        uint size = 0;
        if (!Native.CryptMsgGetParam(message, parameter, 0, null, ref size))
            throw NativeErrors.LastWin32("CryptMsgGetParam: read signed content size");
        if (size == 0 || size > 16 * 1024 * 1024)
            throw new SecurityException("Cannot read the bounded signed message content.");
        byte[] bytes = new byte[size];
        if (!Native.CryptMsgGetParam(message, parameter, 0, bytes, ref size))
            throw NativeErrors.LastWin32("CryptMsgGetParam: read signed content");
        if (size != bytes.Length)
            throw new SecurityException("Cannot read the signed message content.");
        return bytes;
    }

    private static byte[] CalculateFileDigest(string path)
    {
        nint admin = 0;
        try
        {
            if (!Native.CryptCATAdminAcquireContext2(out admin, 0, "SHA256", 0, 0)) throw NativeErrors.LastWin32("Acquire SHA256 image hashing context");
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            uint size = 0;
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle, ref size, null, 0))
                throw NativeErrors.LastWin32("Read SHA256 SIP image hash size");
            if (size != 32)
                throw new SecurityException("Unable to calculate the SHA256 SIP image hash.");
            var hash = new byte[size];
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle, ref size, hash, 0))
                throw NativeErrors.LastWin32("Calculate SHA256 SIP image hash");
            return hash;
        }
        finally { if (admin != 0) Native.CryptCATAdminReleaseContext(admin, 0); }
    }

    private static void VerifyCatalogMember(string catalogPath, string memberPath)
    {
        nint admin = 0, catalog = 0;
        try
        {
            if (!Native.CryptCATAdminAcquireContext2(out admin, 0, "SHA256", 0, 0)) throw NativeErrors.LastWin32("Acquire SHA256 catalog verification context");
            using var file = File.Open(memberPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            uint size = 0;
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle, ref size, null, 0))
                throw NativeErrors.LastWin32("Read SHA256 catalog member hash size");
            if (size != 32)
                throw new SecurityException("Unable to calculate the SHA256 catalog member hash.");
            var hash = new byte[size];
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle, ref size, hash, 0)) throw NativeErrors.LastWin32("Calculate SHA256 catalog member hash");
            catalog = Native.CryptCATOpen(catalogPath, 0, 0, 0x200, 0);
            if (catalog == 0 || catalog == -1) throw new SecurityException("Cannot open the signed SHA256 test catalog.", NativeErrors.LastWin32("CryptCATOpen: open test catalog"));
            nint memberPointer = Native.CryptCATGetMemberInfo(catalog, Convert.ToHexString(hash));
            if (memberPointer == 0) throw new SecurityException("The file is not a member of the signed test catalog: " + Path.GetFileName(memberPath));
            var member = Marshal.PtrToStructure<CatalogMember>(memberPointer);
            if (member.IndirectData == 0) throw new SecurityException("The signed catalog member has no digest.");
            var indirect = Marshal.PtrToStructure<SipIndirectData>(member.IndirectData);
            if (Marshal.PtrToStringAnsi(indirect.DigestAlgorithm.Oid) != Sha256Oid || indirect.Digest.Size != hash.Length || indirect.Digest.Data == 0)
                throw new SecurityException("The signed catalog member does not use a SHA256 digest.");
            var digest = new byte[hash.Length];
            Marshal.Copy(indirect.Digest.Data, digest, 0, digest.Length);
            if (!CryptographicOperations.FixedTimeEquals(digest, hash))
                throw new SecurityException("The signed catalog member content differs from the file: " + Path.GetFileName(memberPath));
        }
        finally
        {
            if (catalog != 0 && catalog != -1) Native.CryptCATClose(catalog);
            if (admin != 0) Native.CryptCATAdminReleaseContext(admin, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct CertContext { internal uint Encoding; internal nint Encoded; internal int Size; internal nint Info; internal nint Store; }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { internal uint Size; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct AlgorithmIdentifier { internal nint Oid; internal Blob Parameters; }
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTypeValue { internal nint Oid; internal Blob Value; }
    [StructLayout(LayoutKind.Sequential)] private struct SipIndirectData { internal AttributeTypeValue Data; internal AlgorithmIdentifier DigestAlgorithm; internal Blob Digest; }
    [StructLayout(LayoutKind.Sequential)] private struct CatalogMember { internal uint Size; internal nint ReferenceTag; internal nint FileName; internal Guid SubjectType; internal uint Flags; internal nint IndirectData; }

    private static class Native
    {
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptQueryObject(uint type, string path, uint contentFlags, uint formatFlags, uint flags, out uint encoding, out uint content, out uint format, out nint store, out nint message, nint context);
        [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptMsgGetAndVerifySigner(nint message, uint storeCount, nint stores, uint flags, out nint signer, out uint signerIndex);
        [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptMsgGetParam(nint message, uint type, uint index, byte[]? data, ref uint size);
        [DllImport("crypt32.dll", EntryPoint = "CryptMsgGetParam", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptMsgGetParamPointer(nint message, uint type, uint index, nint data, ref uint size);
        [DllImport("crypt32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CryptMsgClose(nint message);
        [DllImport("crypt32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CertCloseStore(nint store, uint flags);
        [DllImport("crypt32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CertFreeCertificateContext(nint context);
        [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptCATAdminAcquireContext2(out nint admin, nint subsystem, string algorithm, nint policy, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptCATAdminCalcHashFromFileHandle2(nint admin, SafeFileHandle file, ref uint size, byte[]? hash, uint flags);
        [DllImport("wintrust.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CryptCATAdminReleaseContext(nint admin, uint flags);
        [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern nint CryptCATOpen(string path, uint flags, nint provider, uint version, uint encoding);
        [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern nint CryptCATGetMemberInfo(nint catalog, string tag);
        [DllImport("wintrust.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CryptCATClose(nint catalog);
    }
}
