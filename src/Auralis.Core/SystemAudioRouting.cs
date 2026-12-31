using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Auralis.Core;

public enum SystemAudioRole { Console, Multimedia, Communications }

/// <summary>Default render policy only. Implementations must never change capture defaults.</summary>
public interface ISystemAudioEndpointPolicy
{
    string? GetDefaultRenderDevice(SystemAudioRole role);
    bool IsActiveRenderDevice(string id);
    void SetDefaultRenderDevice(string id, SystemAudioRole role);
}

public sealed record SystemAudioRoutingStatus(bool IsActive, string? TargetDeviceId,
    IReadOnlyList<SystemAudioRole> ActiveRoles, bool HasRecoveryReceipt);
public sealed record SystemAudioRestoreResult(IReadOnlyList<SystemAudioRole> RestoredRoles,
    IReadOnlyList<SystemAudioRole> SkippedRoles, IReadOnlyList<string> Errors);

/// <summary>Owns only default roles explicitly changed by this instance/its durable recovery receipt.</summary>
public sealed class SystemAudioRouting
{
    private readonly ISystemAudioEndpointPolicy _policy;
    private readonly string _receiptPath;
    private Receipt? _receipt;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public SystemAudioRouting(ISystemAudioEndpointPolicy policy, string receiptPath)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _receiptPath = Path.GetFullPath(receiptPath);
        _receipt = LoadReceipt();
    }

    private Receipt? LoadReceipt()
    {
        if (File.Exists(_receiptPath))
        {
            try
            {
                if (new FileInfo(_receiptPath).Length > 32768) throw new InvalidDataException("恢复记录过大。");
                using var stream = new FileStream(_receiptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var receipt = JsonSerializer.Deserialize<Receipt>(stream, JsonOptions);
                ValidateReceipt(receipt); return receipt;
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                throw new InvalidDataException("系统音频恢复记录无效；默认设备未更改。请保留记录以便诊断。", error);
            }
        }
        return null;
    }

    public SystemAudioRoutingStatus GetStatus()
    {
        lock (_gate)
        {
            _receipt = LoadReceipt();
            if (_receipt is null) return new(false, null, [], false);
            var active = _receipt.Roles.Where(role =>
                _policy.GetDefaultRenderDevice(role.Role) == _receipt.TargetDeviceId).Select(role => role.Role).ToArray();
            return new(active.Length > 0, _receipt.TargetDeviceId, active, true);
        }
    }

    public void Enable(string targetDeviceId)
    {
        ValidateId(targetDeviceId);
        lock (_gate)
        {
            using var policyLock = AcquirePolicyLock(); _receipt = LoadReceipt();
            if (!_policy.IsActiveRenderDevice(targetDeviceId)) throw new InvalidOperationException("目标虚拟输入播放设备未连接。");
            if (_receipt is not null)
            {
                if (_receipt.TargetDeviceId == targetDeviceId && _receipt.Roles.All(role =>
                    _policy.GetDefaultRenderDevice(role.Role) == targetDeviceId)) return;
                throw new InvalidOperationException("已有系统音频恢复记录。请先恢复之前的设备，再启用新的接管。");
            }
            var receipt = new Receipt { TargetDeviceId = targetDeviceId };
            foreach (var role in Enum.GetValues<SystemAudioRole>())
            {
                string? original = _policy.GetDefaultRenderDevice(role);
                if (string.IsNullOrWhiteSpace(original))
                    throw new InvalidOperationException($"{RoleName(role)}没有可恢复的默认播放设备。请先在 Windows 中选择播放设备。");
                ValidateId(original);
                receipt.Roles.Add(new RoleReceipt { Role = role, OriginalDeviceId = original, Owned = original != targetDeviceId });
            }
            // Persist the exact originals before the first system mutation, including in a crash.
            Save(receipt); _receipt = receipt;
            try
            {
                foreach (var role in receipt.Roles.Where(role => role.Owned))
                {
                    // Respect an external policy edit occurring while this transaction is applying.
                    if (_policy.GetDefaultRenderDevice(role.Role) != role.OriginalDeviceId)
                        throw new InvalidOperationException($"{RoleName(role.Role)}已被其他程序修改，请重试。");
                    _policy.SetDefaultRenderDevice(targetDeviceId, role.Role);
                    if (_policy.GetDefaultRenderDevice(role.Role) != targetDeviceId)
                        throw new InvalidOperationException($"{RoleName(role.Role)}未切换到目标设备。");
                }
            }
            catch (Exception error)
            {
                SystemAudioRestoreResult recovery;
                try { recovery = RestoreCore(); }
                catch (Exception recoveryError)
                {
                    throw new InvalidOperationException("接管系统声音失败：" + error.Message +
                        "；恢复或保存恢复结果失败，原恢复记录仍保留：" + recoveryError.Message, error);
                }
                string suffix = recovery.Errors.Count == 0 ? "已恢复原来的播放设备。" :
                    "部分设备未恢复，已保留恢复记录：" + string.Join("；", recovery.Errors);
                throw new InvalidOperationException("接管系统声音失败：" + error.Message + "；" + suffix, error);
            }
        }
    }

    public SystemAudioRestoreResult Restore()
    {
        lock (_gate)
        {
            if (_receipt is null && !File.Exists(_receiptPath)) return new([], [], []);
            using var policyLock = AcquirePolicyLock(); _receipt = LoadReceipt(); return RestoreCore();
        }
    }

    private FileStream AcquirePolicyLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_receiptPath)!);
        try { return new FileStream(_receiptPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        { throw new IOException("另一个 Auralis 实例正在修改系统播放设备，请稍后重试。", error); }
    }

    private SystemAudioRestoreResult RestoreCore()
    {
        List<SystemAudioRole> restored = [], skipped = []; List<string> errors = [];
        if (_receipt is null) return new(restored, skipped, errors);
        foreach (var role in _receipt.Roles)
        {
            if (!role.Owned) { skipped.Add(role.Role); continue; }
            try
            {
                string? current = _policy.GetDefaultRenderDevice(role.Role);
                if (current != _receipt.TargetDeviceId)
                {
                    // It already equals the original, or the user chose something else. Never overwrite either.
                    role.Owned = false; skipped.Add(role.Role); continue;
                }
                if (!_policy.IsActiveRenderDevice(role.OriginalDeviceId))
                    throw new InvalidOperationException("原播放设备未连接；恢复记录已保留。");
                _policy.SetDefaultRenderDevice(role.OriginalDeviceId, role.Role);
                if (_policy.GetDefaultRenderDevice(role.Role) != role.OriginalDeviceId)
                    throw new InvalidOperationException("Windows 未确认恢复原设备。");
                role.Owned = false; restored.Add(role.Role);
            }
            catch (Exception error) { errors.Add($"{RoleName(role.Role)}：{error.Message}"); }
        }
        if (_receipt.Roles.Any(role => role.Owned)) Save(_receipt);
        else { File.Delete(_receiptPath); _receipt = null; }
        return new(restored, skipped, errors);
    }

    private void Save(Receipt receipt)
    {
        string folder = Path.GetDirectoryName(_receiptPath)!; Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, ".system-audio-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, receipt, JsonOptions); stream.Flush(true);
            }
            File.Move(temporary, _receiptPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void ValidateReceipt(Receipt? receipt)
    {
        if (receipt is null || receipt.Version != 1 || receipt.Roles is null || receipt.Roles.Count != 3 ||
            receipt.Roles.Any(role => role is null || !Enum.IsDefined(role.Role)) ||
            receipt.Roles.Select(role => role.Role).Distinct().Count() != 3)
            throw new InvalidDataException("恢复记录的版本或设备角色无效。");
        ValidateId(receipt.TargetDeviceId);
        foreach (var role in receipt.Roles)
        {
            ValidateId(role.OriginalDeviceId);
            if (role.Owned && role.OriginalDeviceId == receipt.TargetDeviceId)
                throw new InvalidDataException("恢复记录的设备所有权无效。");
        }
    }
    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 2048 || id.Any(char.IsControl))
            throw new InvalidDataException("音频端点 ID 无效。");
    }
    public static string RoleName(SystemAudioRole role) => role switch
    {
        SystemAudioRole.Console => "系统播放", SystemAudioRole.Multimedia => "多媒体播放",
        SystemAudioRole.Communications => "通信播放", _ => throw new ArgumentOutOfRangeException(nameof(role))
    };
    private sealed class Receipt
    {
        public int Version { get; set; } = 1;
        public string TargetDeviceId { get; set; } = "";
        public List<RoleReceipt> Roles { get; set; } = [];
    }
    private sealed class RoleReceipt
    {
        public SystemAudioRole Role { get; set; }
        public string OriginalDeviceId { get; set; } = "";
        public bool Owned { get; set; }
    }
}

/// <summary>Windows default-render policy adapter. PolicyConfig is an OS compatibility interface, not a public SDK setter.</summary>
public sealed class WindowsSystemAudioEndpointPolicy : ISystemAudioEndpointPolicy
{
    public string? GetDefaultRenderDevice(SystemAudioRole role)
    {
        ValidateRole(role); bool ownsCom = WasapiNative.InitializeCom(); IMMDeviceEnumerator? enumerator = null; IMMDevice? device = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator(); int hr = enumerator.GetDefaultAudioEndpoint(0, (int)role, out device!);
            if (hr == unchecked((int)0x80070490)) return null;
            WasapiNative.Check(hr, "读取" + SystemAudioRouting.RoleName(role));
            WasapiNative.Check(device.GetId(out string id), "读取默认播放设备 ID"); return id;
        }
        finally { WasapiNative.Release(device); WasapiNative.Release(enumerator); if (ownsCom) WasapiNative.CoUninitialize(); }
    }
    public bool IsActiveRenderDevice(string id)
    {
        bool ownsCom = WasapiNative.InitializeCom(); IMMDeviceEnumerator? enumerator = null; IMMDevice? device = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator(); int hr = enumerator.GetDevice(id, out device!);
            if (hr == unchecked((int)0x80070490)) return false;
            WasapiNative.Check(hr, "读取播放设备");
            WasapiNative.Check(device.GetState(out uint state), "读取播放设备状态");
            if ((state & WasapiNative.DeviceStateActive) == 0) return false;
            WasapiNative.Check(((IMMEndpointPolicy)device).GetDataFlow(out int flow), "读取端点方向"); return flow == 0;
        }
        finally { WasapiNative.Release(device); WasapiNative.Release(enumerator); if (ownsCom) WasapiNative.CoUninitialize(); }
    }
    public void SetDefaultRenderDevice(string id, SystemAudioRole role)
    {
        ValidateRole(role); if (!IsActiveRenderDevice(id)) throw new InvalidOperationException("播放设备未连接或不是播放端点。");
        bool ownsCom = WasapiNative.InitializeCom(); object? policy = null;
        try
        {
            var policyType = Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"), throwOnError: true)!;
            policy = Activator.CreateInstance(policyType) ?? throw new COMException("Windows 播放策略接口不可用。");
            int hr = ((IPolicyConfigRender)policy).SetDefaultEndpoint(id, (int)role);
            if (hr < 0) throw new COMException($"切换{SystemAudioRouting.RoleName(role)}失败 (0x{unchecked((uint)hr):X8})：{Marshal.GetExceptionForHR(hr)?.Message}", hr);
        }
        finally { WasapiNative.Release(policy); if (ownsCom) WasapiNative.CoUninitialize(); }
    }
    private static void ValidateRole(SystemAudioRole role)
    { if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role)); }

    [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMEndpointPolicy { [PreserveSig] int GetDataFlow(out int flow); }
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigRender
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultPeriod, out long period, out long minimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
