using System.Runtime.InteropServices;

namespace Auralis.DeviceSetup;

/// <summary>Optional diagnostics only; never controls installation or changes boot or firmware settings.</summary>
internal static class TestSigningEnvironment
{
    private const int SystemCodeIntegrityInformation = 103;
    private const int SystemSecureBootInformation = 145;
    private const uint CodeIntegrityOptionTestSign = 0x02;
    private const uint CodeIntegrityOptionHvciKmciEnabled = 0x400;

    internal static TestSigningEnvironmentReport Read()
    {
        var errors = new List<string>();
        string firmware = "unknown";
        bool? secureBoot = null;
        uint? integrityOptions = null;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            return Evaluate(firmware, null, null, ["Test-signed Auralis drivers require the x64 helper on 64-bit Windows."]);

        try
        {
            if (!GetFirmwareType(out var firmwareType))
                errors.Add(NativeErrors.LastWin32("Read boot firmware type").Message);
            else
                firmware = firmwareType switch { 1 => "bios", 2 => "uefi", _ => "unknown" };
            if (firmware == "unknown" && errors.Count == 0) errors.Add("Windows returned an unknown boot firmware type.");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            errors.Add("The Windows firmware query is unavailable: " + error.Message);
        }

        // Microsoft documents SystemCodeIntegrityInformation, including TESTSIGN,
        // but warns that NtQuerySystemInformation can change. Resolve it dynamically
        // and treat every unexpected response as unknown, never as permission.
        nint library = 0;
        nint buffer = 0;
        try
        {
            library = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "ntdll.dll"));
            var query = Marshal.GetDelegateForFunctionPointer<NtQuerySystemInformationDelegate>(NativeLibrary.GetExport(library, "NtQuerySystemInformation"));
            buffer = Marshal.AllocHGlobal(8);
            Marshal.WriteInt32(buffer, 8);
            Marshal.WriteInt32(buffer, 4, 0);
            int status = query(SystemCodeIntegrityInformation, buffer, 8, out uint length);
            if (status != 0 || length != 8 || Marshal.ReadInt32(buffer) != 8)
                errors.Add($"Could not read the active Code Integrity policy (NTSTATUS 0x{status:X8}, length {length}).");
            else
                integrityOptions = unchecked((uint)Marshal.ReadInt32(buffer, 4));

            if (firmware == "bios")
            {
                // GetFirmwareType confirms this boot uses legacy BIOS, where
                // UEFI Secure Boot is not applicable. Do not infer this on error.
                secureBoot = false;
            }
            else if (firmware == "uefi")
            {
                // This current-kernel information class is not a public Win32
                // contract. Keep the two-byte ABI isolated and fail closed if it
                // is unsupported or changes. Do not substitute mutable registry
                // state, BCD text, or a pending-reboot configuration.
                Marshal.WriteInt16(buffer, 0);
                status = query(SystemSecureBootInformation, buffer, 2, out length);
                byte enabled = Marshal.ReadByte(buffer);
                byte capable = Marshal.ReadByte(buffer, 1);
                if (status != 0 || length != 2 || enabled > 1 || capable > 1 || (enabled == 1 && capable == 0))
                    errors.Add($"Could not determine active Secure Boot status (NTSTATUS 0x{status:X8}, length {length}).");
                else
                    secureBoot = enabled == 1;
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ArgumentException)
        {
            errors.Add("The Windows kernel policy query is unavailable: " + error.Message);
        }
        finally
        {
            if (buffer != 0) Marshal.FreeHGlobal(buffer);
            if (library != 0) NativeLibrary.Free(library);
        }
        return Evaluate(firmware, secureBoot, integrityOptions, errors);
    }

    /// <summary>Pure diagnostic evaluation; Windows makes the actual installation decision.</summary>
    internal static TestSigningEnvironmentReport Evaluate(string firmwareType, bool? secureBootEnabled, uint? codeIntegrityOptions, IReadOnlyList<string>? queryErrors = null)
    {
        var errors = queryErrors?.ToList() ?? [];
        bool? testSigning = codeIntegrityOptions.HasValue ? (codeIntegrityOptions.Value & CodeIntegrityOptionTestSign) != 0 : null;
        if (firmwareType is not ("bios" or "uefi")) errors.Add("The current firmware mode could not be verified.");
        if (secureBootEnabled is null)
            errors.Add("Secure Boot status is unknown. Windows PnP will determine whether this driver can be installed.");
        else if (secureBootEnabled.Value)
            errors.Add("Secure Boot is enabled. Windows may reject a self-signed development driver; this diagnostic does not block installation or change firmware settings.");
        if (testSigning is null)
            errors.Add("The running Windows test-signing policy could not be verified. Windows PnP will enforce the actual policy.");
        else if (!testSigning.Value)
            errors.Add("Windows is not currently running in TESTSIGNING mode. Windows may reject a self-signed development driver; this diagnostic does not block installation or change BCD.");
        return new TestSigningEnvironmentReport(firmwareType, secureBootEnabled, testSigning, codeIntegrityOptions,
            codeIntegrityOptions.HasValue ? (codeIntegrityOptions.Value & CodeIntegrityOptionHvciKmciEnabled) != 0 : null, errors.ToArray());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int NtQuerySystemInformationDelegate(int informationClass, nint information, uint informationLength, out uint returnLength);
}

internal sealed record TestSigningEnvironmentReport(
    string FirmwareType,
    bool? SecureBootEnabled,
    bool? TestSigningEnabled,
    uint? CodeIntegrityOptions,
    bool? MemoryIntegrityEnabled,
    IReadOnlyList<string> Errors)
{
    public bool Eligible => Errors.Count == 0 && SecureBootEnabled == false && TestSigningEnabled == true;
    public bool ChangesMade => false;
    public bool DiagnosticOnly => true;
    public bool UsedByInstallation => false;
    public string PolicySource => "Optional current-kernel diagnostics only. Eligible is an advisory observation, not an installation gate. Windows PnP and Code Integrity decide whether the driver loads; device status and reboot requests determine completion.";
}
