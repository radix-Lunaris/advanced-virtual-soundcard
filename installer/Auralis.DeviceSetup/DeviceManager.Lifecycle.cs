using System.Runtime.InteropServices;

namespace Auralis.DeviceSetup;

internal sealed partial class DeviceManager
{
    private const uint DifPropertyChange = 0x12;
    private const uint DicsPropertyChange = 3;
    private const uint DicsFlagConfigSpecific = 2;

    internal void VerifyDriverLifecycleIdentity(DeviceEntry entry)
    {
        if (!TryOpen(entry.InstanceId, out var device)) return;
        var hardwareIds = GetHardwareIds(devices, ref device);
        if (device.ClassGuid != MediaClass ||
            !GetInstanceId(devices, ref device).Equals(entry.InstanceId, StringComparison.OrdinalIgnoreCase) ||
            hardwareIds.Length != 1 || !hardwareIds[0].Equals(entry.HardwareId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing driver operation: device identity differs from the installation receipt: " + entry.InstanceId);
    }

    internal DriverDeviceStatus ReadDriverLifecycleStatus(DeviceEntry entry)
    {
        // NORMAL only: this is a read and must not cancel removal or create a phantom node.
        uint result = Native.CM_Locate_DevNode(out uint instance, entry.InstanceId, 0);
        if (result is 0x0D or 0x05) // CR_NO_SUCH_DEVNODE / CR_INVALID_DEVNODE
            return new(entry.InstanceId, false, false, 0, 0, "Installed Auralis device is missing; reinstall to restore this device.");
        if (result != 0) throw NativeErrors.ConfigurationManager("Locate Auralis driver device " + entry.InstanceId, result);
        uint status = 0, problem = 0;
        result = Native.CM_Get_DevNode_Status(ref status, ref problem, instance, 0);
        if (result != 0) throw NativeErrors.ConfigurationManager("Read Auralis driver device status " + entry.InstanceId, result);
        return InterpretDriverLifecycleStatus(entry.InstanceId, status, problem);
    }

    internal static DriverDeviceStatus InterpretDriverLifecycleStatus(string instanceId, uint status, uint problem)
    {
        const uint DnStarted = 0x8, DnHasProblem = 0x400;
        // CM_Get_DevNode_Status defines the problem output only when DN_HAS_PROBLEM is set.
        if ((status & DnHasProblem) == 0) problem = 0;
        bool started = (status & DnStarted) != 0 && (status & DnHasProblem) == 0 && problem == 0;
        string? error = started ? null : problem switch
        {
            52 => "Windows could not verify the driver signature (Code 52).",
            14 => "Windows requires a restart to finish loading this device (Code 14).",
            0 => $"The device is not started (status 0x{status:X8}).",
            _ => $"Windows reported device problem Code {problem} (status 0x{status:X8})."
        };
        return new(instanceId, true, started, problem, status, error);
    }

    internal void RestartDriverDevice(DeviceEntry entry)
    {
        VerifyDriverLifecycleIdentity(entry);
        if (!TryOpen(entry.InstanceId, out var device)) throw new InvalidOperationException("Auralis device is missing: " + entry.InstanceId);
        // DICS_PROPCHANGE asks Windows to stop/start this exact existing node.
        // It never disables signature enforcement, installs an INF, or removes the device.
        var parameters = new PropertyChangeParameters
        {
            Header = new ClassInstallHeader { Size = (uint)Marshal.SizeOf<ClassInstallHeader>(), InstallFunction = DifPropertyChange },
            StateChange = DicsPropertyChange, Scope = DicsFlagConfigSpecific, HardwareProfile = 0
        };
        if (!Native.SetupDiSetClassInstallParams(devices, ref device, ref parameters, (uint)Marshal.SizeOf<PropertyChangeParameters>()))
            throw Error("Set restart parameters for " + entry.InstanceId);
        try
        {
            if (!Native.SetupDiCallClassInstaller(DifPropertyChange, devices, ref device))
                throw Error("Restart Auralis driver device " + entry.InstanceId);
            CaptureRestartRequirement(ref device);
        }
        finally
        {
            // Do not leave class-install parameters attached to this information set.
            _ = Native.ClearClassInstallParams(devices, ref device, 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyChangeParameters
    {
        internal ClassInstallHeader Header;
        internal uint StateChange;
        internal uint Scope;
        internal uint HardwareProfile;
    }

    private static partial class Native
    {
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiSetClassInstallParamsW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiSetClassInstallParams(nint set, ref DeviceInfo data, ref PropertyChangeParameters parameters, uint size);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiSetClassInstallParamsW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ClearClassInstallParams(nint set, ref DeviceInfo data, nint parameters, uint size);
    }
}
