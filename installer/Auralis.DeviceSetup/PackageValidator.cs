using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Auralis.DeviceSetup;

internal sealed record ValidatedPackage(string InfPath, string CatalogPath, string DriverPath);

internal static class PackageValidator
{
    private static readonly Guid GenericVerifyV2 = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

    internal static ValidatedPackage Validate(string infPath)
    {
        var package = ValidateLayout(infPath);
        VerifyCatalogMember(package.CatalogPath, package.InfPath);
        VerifyCatalogMember(package.CatalogPath, package.DriverPath);
        return package;
    }

    internal static ValidatedPackage ValidateLayout(string infPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows catalog validation requires Windows.");
        if (!string.Equals(Path.GetFileName(infPath), "AuralisCable.inf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected package entry point AuralisCable.inf.");
        if (!File.Exists(infPath)) throw new FileNotFoundException("Driver INF is missing.", infPath);
        var folder = Path.GetDirectoryName(infPath)!;
        string driver = Path.Combine(folder, "AuralisCable.sys");
        string catalog = Path.Combine(folder, "AuralisCable.cat");
        if (!File.Exists(driver)) throw new FileNotFoundException("AuralisCable.sys is missing. Build the driver before installing.", driver);
        if (!File.Exists(catalog)) throw new FileNotFoundException("AuralisCable.cat is missing. A production-signed driver package is required.", catalog);
        if (new FileInfo(driver).Length == 0 || new FileInfo(catalog).Length == 0)
            throw new InvalidDataException("The driver and catalog must be nonempty files.");

        // Restrict the entry point to this package and reject catalog traversal or
        // ambiguous architecture-specific catalogs before calling native trust APIs.
        string text = File.ReadAllText(infPath);
        string? section = null;
        var catalogs = new List<string>();
        bool mediaClass = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Split(';', 2)[0].Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            if (!string.Equals(section, "Version", StringComparison.OrdinalIgnoreCase)) continue;
            int equals = line.IndexOf('=');
            if (equals <= 0) continue;
            string key = line[..equals].Trim();
            string value = line[(equals + 1)..].Trim().Trim('"');
            if (key.Equals("ClassGuid", StringComparison.OrdinalIgnoreCase))
                mediaClass = value.Equals("{4d36e96c-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase);
            if (key.Equals("CatalogFile", StringComparison.OrdinalIgnoreCase) || key.StartsWith("CatalogFile.", StringComparison.OrdinalIgnoreCase))
                catalogs.Add(value);
        }
        if (!mediaClass || catalogs.Count == 0 || catalogs.Any(name => !name.Equals("AuralisCable.cat", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The INF must declare the Media class and AuralisCable.cat as its only catalog.");
        foreach (string hardwareId in DeviceManager.HardwareIds)
            if (!Regex.IsMatch(text, @"(?im)^\s*[^;\r\n]*=\s*[^;\r\n]*,\s*" + Regex.Escape(hardwareId) + @"\s*(?:;[^\r\n]*)?$"))
                throw new InvalidDataException("The INF does not declare required hardware ID " + hardwareId + ".");

        return new ValidatedPackage(infPath, catalog, driver);
    }

    private static void VerifyCatalogMember(string catalogPath, string memberPath)
    {
        // SHA256 is required for this modern driver package. The member tag is the
        // hash calculated by the Windows catalog subsystem, not an assumed raw hash.
        nint catalogAdmin = 0;
        nint hashMemory = 0;
        nint catalogInfoMemory = 0;
        var trust = new WinTrustData();
        bool trustInitialized = false;
        using var file = new FileStream(memberPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Native.CryptCATAdminAcquireContext2(out catalogAdmin, 0, "SHA256", 0, 0))
                throw NativeErrors.LastWin32("Acquire Windows catalog verification context");
            uint size = 0;
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(catalogAdmin, file.SafeFileHandle, ref size, null, 0))
                throw NativeErrors.LastWin32("Read catalog member hash size");
            if (size == 0 || size > 4096) throw new InvalidDataException("Windows returned an invalid catalog member hash size.");
            byte[] hash = new byte[size];
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(catalogAdmin, file.SafeFileHandle, ref size, hash, 0))
                throw NativeErrors.LastWin32("Calculate catalog member hash");
            hashMemory = Marshal.AllocHGlobal(hash.Length);
            Marshal.Copy(hash, 0, hashMemory, hash.Length);
            var info = new WinTrustCatalogInfo
            {
                Size = (uint)Marshal.SizeOf<WinTrustCatalogInfo>(),
                CatalogFilePath = catalogPath,
                MemberTag = Convert.ToHexString(hash),
                MemberFilePath = memberPath,
                MemberFile = file.SafeFileHandle.DangerousGetHandle(),
                CalculatedFileHash = hashMemory,
                CalculatedFileHashSize = size,
                CatalogAdmin = catalogAdmin
            };
            catalogInfoMemory = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustCatalogInfo>());
            Marshal.StructureToPtr(info, catalogInfoMemory, false);
            trust = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                UnionChoice = 2, // WTD_CHOICE_CATALOG
                CatalogInfo = catalogInfoMemory,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x80 | 0x2000 // chain revocation excluding root; disable MD2/MD4
            };
            var action = GenericVerifyV2;
            trustInitialized = true;
            int result = Native.WinVerifyTrust(new nint(-1), ref action, ref trust);
            if (result != 0)
                throw new SecurityException($"Catalog trust or membership verification failed for {Path.GetFileName(memberPath)} (Windows trust status 0x{unchecked((uint)result):X8} / {unchecked((uint)result)}): {NativeErrors.SystemMessage(unchecked((uint)result))} A trusted, unmodified, production-signed package is required.");
        }
        finally
        {
            if (trustInitialized)
            {
                trust.StateAction = 2; // WTD_STATEACTION_CLOSE
                var action = GenericVerifyV2;
                Native.WinVerifyTrust(new nint(-1), ref action, ref trust);
            }
            if (catalogInfoMemory != 0)
            {
                Marshal.DestroyStructure<WinTrustCatalogInfo>(catalogInfoMemory);
                Marshal.FreeHGlobal(catalogInfoMemory);
            }
            if (hashMemory != 0) Marshal.FreeHGlobal(hashMemory);
            if (catalogAdmin != 0) Native.CryptCATAdminReleaseContext(catalogAdmin, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustCatalogInfo
    {
        internal uint Size;
        internal uint CatalogVersion;
        [MarshalAs(UnmanagedType.LPWStr)] internal string CatalogFilePath;
        [MarshalAs(UnmanagedType.LPWStr)] internal string MemberTag;
        [MarshalAs(UnmanagedType.LPWStr)] internal string MemberFilePath;
        internal nint MemberFile;
        internal nint CalculatedFileHash;
        internal uint CalculatedFileHashSize;
        internal nint CatalogContext;
        internal nint CatalogAdmin;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        internal uint Size;
        internal nint PolicyCallbackData;
        internal nint SipClientData;
        internal uint UiChoice;
        internal uint RevocationChecks;
        internal uint UnionChoice;
        internal nint CatalogInfo;
        internal uint StateAction;
        internal nint StateData;
        internal nint UrlReference;
        internal uint ProviderFlags;
        internal uint UiContext;
        internal nint SignatureSettings;
    }

    private static class Native
    {
        [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptCATAdminAcquireContext2(out nint context, nint subsystem, string hashAlgorithm, nint policy, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptCATAdminCalcHashFromFileHandle2(nint context, SafeFileHandle file, ref uint hashLength, byte[]? hash, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptCATAdminReleaseContext(nint context, uint flags);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        internal static extern int WinVerifyTrust(nint window, ref Guid action, ref WinTrustData data);
    }
}
