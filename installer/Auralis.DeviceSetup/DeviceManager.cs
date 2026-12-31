using System.Runtime.InteropServices;
using System.Text;

namespace Auralis.DeviceSetup;

internal sealed partial class DeviceManager : IDisposable
{
    internal const string HardwareId = @"ROOT\AuralisCable";
    internal static readonly string[] HardwareIds = Enumerable.Range(1, 10).SelectMany(index => new[]
    {
        $"ROOT\\AuralisCable_Input{index:00}", $"ROOT\\AuralisCable_Bus{index:00}"
    }).ToArray();
    private static readonly Guid MediaClass = new("4d36e96c-e325-11ce-bfc1-08002be10318");
    private readonly nint devices;
    private const int ErrorNoSuchDevInst = 433;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorInvalidData = 13;
    private const int ErrorNotFound = 1168;
    private const uint HardwareIdProperty = 1;
    private const uint FriendlyNameProperty = 12;
    private const uint DifRegisterDevice = 0x19;
    private const uint DifRemove = 0x05;
    internal bool RebootRequiredSinceStart { get; private set; }

    internal DeviceManager()
    {
        var classGuid = MediaClass;
        devices = Native.SetupDiCreateDeviceInfoList(ref classGuid, 0);
        if (devices == new nint(-1)) throw Error("Create device information set");
    }

    internal void AssertNoExistingDevices()
    {
        // UpdateDriverForPlugAndPlayDevices binds all matching hardware IDs. Refuse
        // even unrelated instance names with this ID before performing that call.
        const uint DigcfAllClasses = 0x4;
        nint all = Native.SetupDiGetClassDevs(0, null, 0, DigcfAllClasses);
        if (all == new nint(-1)) throw Error("Enumerate existing devices");
        try
        {
            for (uint index = 0; ; index++)
            {
                var device = DeviceInfo.New();
                if (!Native.SetupDiEnumDeviceInfo(all, index, ref device))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreItems) break;
                    throw NativeErrors.Win32("Enumerate existing devices", error);
                }
                if (GetHardwareIds(all, ref device).Any(id => HardwareIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("An Auralis cable device already exists. Uninstall the previous installation before reinstalling.");
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(all); }
        foreach (string role in new[] { "Input", "Bus" })
            for (int index = 1; index <= 10; index++)
                if (TryOpen($"ROOT\\AuralisCable\\{role}{index:00}", out _))
                    throw new InvalidOperationException("An installation-owned root instance ID is already occupied.");
    }

    internal void Register(DeviceEntry entry)
    {
        if (TryOpen(entry.InstanceId, out _)) throw new InvalidOperationException("Device already exists: " + entry.InstanceId);
        var device = DeviceInfo.New();
        var mediaClass = MediaClass;
        if (!Native.SetupDiCreateDeviceInfo(devices, entry.InstanceId, ref mediaClass, entry.FriendlyName, 0, 0, ref device))
            throw Error("Create " + entry.InstanceId);
        SetProperty(ref device, HardwareIdProperty, entry.HardwareId + "\0\0");
        SetProperty(ref device, FriendlyNameProperty, entry.FriendlyName + "\0");
        if (!Native.SetupDiCallClassInstaller(DifRegisterDevice, devices, ref device))
            throw Error("Register " + entry.InstanceId);
        try
        {
            CaptureRestartRequirement(ref device);
            // Windows must preserve this explicit root ID; a generated or substituted
            // ID would defeat receipt-scoped removal. Clean it on query/match failure.
            string actual = GetInstanceId(devices, ref device);
            if (!string.Equals(actual, entry.InstanceId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows assigned an unexpected root instance ID: " + actual);
        }
        catch (Exception registrationError)
        {
            try { RemoveNative(ref device); }
            catch (Exception removalError)
            {
                throw new AggregateException("Device registration verification and immediate cleanup failed. The recovery receipt remains available.", registrationError, removalError);
            }
            throw;
        }
    }

    internal bool BindDriver(string infPath, IReadOnlyList<DeviceEntry> entries, bool force = false)
    {
        const uint InstallFlagNonInteractive = 0x4;
        const uint InstallFlagForce = 0x1;
        bool rebootRequired = false;
        foreach (var entry in entries)
        {
            if (!Native.UpdateDriverForPlugAndPlayDevices(0, entry.HardwareId, infPath, InstallFlagNonInteractive | (force ? InstallFlagForce : 0), out bool reboot))
                throw Error("UpdateDriverForPlugAndPlayDevicesW: bind signed Auralis driver package for " + entry.HardwareId);
            RebootRequiredSinceStart |= reboot;
            VerifyBoundDeviceStarted(entry.InstanceId, reboot);
            rebootRequired |= reboot;
        }
        return rebootRequired;
    }

    internal void AssertUpdateOwnership(DeviceReceipt previous, DeviceReceipt target, bool allowExistingAdditions = false)
    {
        const uint DigcfAllClasses = 0x4; // Deliberately include non-present devices.
        nint all = Native.SetupDiGetClassDevs(0, null, 0, DigcfAllClasses);
        if (all == new nint(-1)) throw Error("Enumerate devices before in-place update");
        var inventory = new List<DeviceInventoryEntry>();
        try
        {
            for (uint index = 0; ; index++)
            {
                var device = DeviceInfo.New();
                if (!Native.SetupDiEnumDeviceInfo(all, index, ref device))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreItems) break;
                    throw NativeErrors.Win32("Enumerate devices before in-place update", error);
                }
                inventory.Add(new DeviceInventoryEntry(GetInstanceId(all, ref device), device.ClassGuid, GetHardwareIds(all, ref device)));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(all); }
        AssertUpdateInventory(previous, target, inventory, allowExistingAdditions);
    }

    internal static void AssertUpdateInventory(DeviceReceipt previous, DeviceReceipt target,
        IReadOnlyList<DeviceInventoryEntry> inventory, bool allowExistingAdditions = false)
    {
        _ = DeviceUpdateTransaction.CreateTarget(previous, target.InputCount, target.OutputCount);
        Program.ValidateReceipt(target);
        var oldById = previous.Devices.ToDictionary(entry => entry.InstanceId, StringComparer.OrdinalIgnoreCase);
        var targetById = target.Devices.ToDictionary(entry => entry.InstanceId, StringComparer.OrdinalIgnoreCase);
        var reservedIds = Program.CreatePlan(10, 10).Devices.Select(entry => entry.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in inventory)
        {
            bool matchesModel = node.HardwareIds.Any(id => HardwareIds.Contains(id, StringComparer.OrdinalIgnoreCase));
            if (!matchesModel && !reservedIds.Contains(node.InstanceId)) continue;
            if (!targetById.TryGetValue(node.InstanceId, out var expected) || !seen.Add(node.InstanceId) ||
                node.ClassGuid != MediaClass || node.HardwareIds.Count != 1 ||
                !node.HardwareIds[0].Equals(expected.HardwareId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing update: a device outside the exact installation receipt occupies an Auralis hardware or instance ID: " + node.InstanceId);
            if (!allowExistingAdditions && !oldById.ContainsKey(node.InstanceId))
                throw new InvalidOperationException("Refusing update: a newly requested channel already exists outside the previous receipt: " + node.InstanceId);
        }
        foreach (var entry in previous.Devices)
            if (!seen.Contains(entry.InstanceId))
                throw new InvalidOperationException("Refusing update: an installation-owned device is missing: " + entry.InstanceId);
    }

    private static void VerifyBoundDeviceStarted(string instanceId, bool rebootRequired)
    {
        // A successful UpdateDriverForPlugAndPlayDevices call alone does not
        // establish that the driver loaded. Query the exact just-created node,
        // using NORMAL (not PHANTOM or CANCELREMOVE) to avoid changing its state.
        uint result = Native.CM_Locate_DevNode(out uint deviceInstance, instanceId, 0);
        if (result != 0)
            throw NativeErrors.ConfigurationManager("CM_Locate_DevNodeW: locate just-bound device " + instanceId, result);
        uint status = 0;
        uint problem = 0;
        result = Native.CM_Get_DevNode_Status(ref status, ref problem, deviceInstance, 0);
        if (result != 0)
            throw NativeErrors.ConfigurationManager("CM_Get_DevNode_Status: read bound device status for " + instanceId, result);
        AssertBoundDeviceStatus(instanceId, status, problem, rebootRequired);
    }

    // Pure policy evaluation: callers can verify failure and reboot handling
    // without creating devices, loading a driver, or invoking Configuration Manager.
    internal static void AssertBoundDeviceStatus(string instanceId, uint status, uint problem, bool rebootRequired)
    {
        const uint DnStarted = 0x00000008;
        const uint DnHasProblem = 0x00000400;
        // Code 14 is Windows' explicit installed-but-needs-restart state. It
        // may complete only when this node's successful update also requested
        // a reboot; the caller retains that request in the installation receipt.
        // This state does not claim the device is available for immediate use.
        if (problem == 14 && rebootRequired) return;
        if (problem != 0 || (status & DnHasProblem) != 0)
        {
            string detail = problem switch
            {
                10 => "The device driver failed to start (Code 10 / CM_PROB_FAILED_START).",
                14 => "Windows reports a required restart (Code 14 / CM_PROB_NEED_RESTART), but this device's update did not request one.",
                31 => "Windows could not add or load the device driver (Code 31 / CM_PROB_FAILED_ADD).",
                52 => "Windows could not verify the driver signature (Code 52 / CM_PROB_UNSIGNED_DRIVER).",
                _ => $"Windows reported device problem Code {problem}."
            };
            throw new InvalidOperationException($"Auralis driver did not start correctly for {instanceId}: {detail} Devnode status 0x{status:X8}. Inspect Device Manager and Windows Code Integrity logs for details.");
        }
        // Only the update result for this individual node may justify deferring
        // its start. A reboot reported for another endpoint is insufficient.
        if ((status & DnStarted) == 0 && !rebootRequired)
            throw new InvalidOperationException($"Auralis device {instanceId} is not started (DN_STARTED is absent, status 0x{status:X8}), and Windows did not request a reboot. Driver binding cannot be reported as successful.");
    }

    internal void VerifyOwnedDeviceIfPresent(DeviceEntry entry)
    {
        if (!TryOpen(entry.InstanceId, out var device)) return;
        if (!string.Equals(GetInstanceId(devices, ref device), entry.InstanceId, StringComparison.OrdinalIgnoreCase) ||
            !GetHardwareIds(devices, ref device).Contains(entry.HardwareId, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to remove a device whose identity no longer matches the installation receipt: " + entry.InstanceId);
    }

    internal void Remove(DeviceEntry entry)
    {
        VerifyOwnedDeviceIfPresent(entry);
        if (TryOpen(entry.InstanceId, out var device)) RemoveNative(ref device);
    }

    private void RemoveNative(ref DeviceInfo device)
    {
        var parameters = new RemoveParameters
        {
            Header = new ClassInstallHeader { Size = (uint)Marshal.SizeOf<ClassInstallHeader>(), InstallFunction = DifRemove },
            Scope = 1, // DI_REMOVEDEVICE_GLOBAL
            HardwareProfile = 0
        };
        if (!Native.SetupDiSetClassInstallParams(devices, ref device, ref parameters, (uint)Marshal.SizeOf<RemoveParameters>()))
            throw Error("Set device removal parameters");
        if (!Native.SetupDiCallClassInstaller(DifRemove, devices, ref device))
            throw Error("Remove Auralis device");
        CaptureRestartRequirement(ref device);
    }

    private void CaptureRestartRequirement(ref DeviceInfo device)
    {
        var parameters = new DeviceInstallParameters { Size = (uint)Marshal.SizeOf<DeviceInstallParameters>(), DriverPath = "" };
        if (!Native.SetupDiGetDeviceInstallParams(devices, ref device, ref parameters))
        {
            int error = Marshal.GetLastWin32Error();
            // The class installer already succeeded; an unknown post-operation
            // restart state must never be reported as immediately complete.
            RebootRequiredSinceStart = true;
            throw NativeErrors.Win32("Read device installation restart requirements after the class installer completed", error);
        }
        RebootRequiredSinceStart |= RequiresRestart(parameters.Flags);
    }

    internal static bool RequiresRestart(uint installFlags) => (installFlags & (0x80u | 0x100u)) != 0; // DI_NEEDRESTART | DI_NEEDREBOOT

    private bool TryOpen(string id, out DeviceInfo device)
    {
        device = DeviceInfo.New();
        if (Native.SetupDiOpenDeviceInfo(devices, id, 0, 0, ref device)) return true;
        int error = Marshal.GetLastWin32Error();
        if (error is ErrorNoSuchDevInst or ErrorInvalidData or ErrorNotFound || error == unchecked((int)0xe000020b)) return false;
        throw NativeErrors.Win32("Open device " + id, error);
    }

    private void SetProperty(ref DeviceInfo device, uint property, string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value);
        if (!Native.SetupDiSetDeviceRegistryProperty(devices, ref device, property, bytes, (uint)bytes.Length))
            throw Error("Set Auralis root device property");
    }

    private static string GetInstanceId(nint set, ref DeviceInfo device)
    {
        var value = new StringBuilder(512);
        if (!Native.SetupDiGetDeviceInstanceId(set, ref device, value, (uint)value.Capacity, out _))
            throw Error("Read root device instance ID");
        return value.ToString();
    }

    private static string[] GetHardwareIds(nint set, ref DeviceInfo device)
    {
        if (!Native.SetupDiGetDeviceRegistryProperty(set, ref device, HardwareIdProperty, out uint type, null, 0, out uint needed))
        {
            int error = Marshal.GetLastWin32Error();
            if (error is ErrorInvalidData or ErrorNotFound) return [];
            if (error != ErrorInsufficientBuffer) throw NativeErrors.Win32("Read device hardware ID size", error);
        }
        if (needed == 0) return [];
        if (needed > 65536 || (needed & 1) != 0) throw new InvalidDataException("Invalid hardware ID property length.");
        byte[] buffer = new byte[needed];
        if (!Native.SetupDiGetDeviceRegistryProperty(set, ref device, HardwareIdProperty, out type, buffer, (uint)buffer.Length, out needed))
            throw Error("Read device hardware IDs");
        if (type != 7) return []; // REG_MULTI_SZ
        return Encoding.Unicode.GetString(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static System.ComponentModel.Win32Exception Error(string action) => NativeErrors.LastWin32(action);
    public void Dispose() => Native.SetupDiDestroyDeviceInfoList(devices);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        internal uint Size;
        internal Guid ClassGuid;
        internal uint DeviceInstance;
        internal nuint Reserved;
        internal static DeviceInfo New() => new() { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClassInstallHeader
    {
        internal uint Size;
        internal uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DeviceInstallParameters
    {
        internal uint Size;
        internal uint Flags;
        internal uint FlagsEx;
        internal nint Parent;
        internal nint InstallMessageHandler;
        internal nint InstallMessageHandlerContext;
        internal nint FileQueue;
        internal nuint ClassInstallReserved;
        internal uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string DriverPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemoveParameters
    {
        internal ClassInstallHeader Header;
        internal uint Scope;
        internal uint HardwareProfile;
    }

    private static partial class Native
    {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
        internal static extern uint CM_Locate_DevNode(out uint deviceInstance, string instanceId, uint flags);
        [DllImport("cfgmgr32.dll")]
        internal static extern uint CM_Get_DevNode_Status(ref uint status, ref uint problem, uint deviceInstance, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        internal static extern nint SetupDiCreateDeviceInfoList(ref Guid classGuid, nint parent);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
        internal static extern nint SetupDiGetClassDevs(nint classGuid, string? enumerator, nint parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInfo(nint set, uint index, ref DeviceInfo data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiCreateDeviceInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiCreateDeviceInfo(nint set, string name, ref Guid classGuid, string description, nint parent, uint flags, ref DeviceInfo data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiOpenDeviceInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiOpenDeviceInfo(nint set, string instanceId, nint parent, uint flags, ref DeviceInfo data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiSetDeviceRegistryPropertyW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiSetDeviceRegistryProperty(nint set, ref DeviceInfo data, uint property, byte[] buffer, uint length);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceRegistryProperty(nint set, ref DeviceInfo data, uint property, out uint propertyType, byte[]? buffer, uint length, out uint required);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInstanceId(nint set, ref DeviceInfo data, StringBuilder id, uint size, out uint required);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiCallClassInstaller(uint installFunction, nint set, ref DeviceInfo data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiSetClassInstallParamsW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiSetClassInstallParams(nint set, ref DeviceInfo data, ref RemoveParameters parameters, uint length);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstallParamsW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInstallParams(nint set, ref DeviceInfo data, ref DeviceInstallParameters parameters);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(nint set);
        [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "UpdateDriverForPlugAndPlayDevicesW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UpdateDriverForPlugAndPlayDevices(nint parent, string hardwareId, string infPath, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);
    }
}

internal sealed record DeviceInventoryEntry(string InstanceId, Guid ClassGuid, IReadOnlyList<string> HardwareIds);
