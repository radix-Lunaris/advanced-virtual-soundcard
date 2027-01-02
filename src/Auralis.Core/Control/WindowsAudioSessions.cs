using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Auralis.Core.Control;

/// <summary>A current Windows render-session instance. Volume is a scalar in [0, 1].</summary>
public sealed record WindowsAudioSessionInfo(
    string EndpointId, string EndpointName, string SessionInstanceId, uint ProcessId,
    string DisplayName, float Volume, bool IsMuted, bool IsActive, bool IsSystemSounds)
{
    /// <summary>Optional read-only session peak in [0, 1]. Null means metering was not
    /// requested or Windows did not provide it; activity alone does not imply sound.</summary>
    public float? Peak { get; init; }
}

public sealed record WindowsAudioSessionEndpoint(
    string Id, string Name, IReadOnlyList<WindowsAudioSessionInfo> Sessions, string? Error);

public sealed record WindowsAudioSessionSnapshot(
    DateTimeOffset CapturedAt, IReadOnlyList<WindowsAudioSessionEndpoint> Endpoints)
{
    public IReadOnlyList<WindowsAudioSessionInfo> Sessions => Endpoints.SelectMany(x => x.Sessions).ToArray();
}

/// <summary>Reads and controls documented Windows application-session volume interfaces.
/// Each operation acquires and releases its own COM objects on the calling thread; no RCW
/// escapes this class. It never changes endpoint volume, default devices or app routing.</summary>
public sealed class WindowsAudioSessions
{
    private static readonly Guid SessionManagerId = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid EventContext = new("67C7C244-2628-42B3-BE86-224702DA93DD");

    /// <summary>Includes active and inactive sessions; expired sessions are omitted so that
    /// a paused application can still be adjusted. Per-endpoint failures remain visible.</summary>
    public WindowsAudioSessionSnapshot ReadSnapshot() => ReadSnapshot(null);

    public WindowsAudioSessionSnapshot ReadSnapshot(IReadOnlySet<string>? endpointIds) => ReadSnapshot(endpointIds, false);

    public WindowsAudioSessionSnapshot ReadSnapshot(IReadOnlySet<string>? endpointIds, bool includePeaks)
    {
        EnsureWindows();
        bool ownsCom = WasapiNative.InitializeCom();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator();
            WasapiNative.Check(enumerator.EnumAudioEndpoints(0, WasapiNative.DeviceStateActive, out collection), "枚举应用播放端点");
            WasapiNative.Check(collection.GetCount(out uint count), "读取应用播放端点数量");
            var endpoints = new List<WindowsAudioSessionEndpoint>();
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                string id = "", name = $"播放端点 {i + 1}";
                try
                {
                    WasapiNative.Check(collection.Item(i, out device), "读取应用播放端点");
                    WasapiNative.Check(device.GetId(out id), "读取应用播放端点 ID");
                    if (endpointIds != null && !endpointIds.Contains(id)) continue;
                    name = WasapiNative.GetName(device);
                    endpoints.Add(ReadEndpoint(device, id, name, includePeaks));
                }
                catch (Exception error) when (error is COMException or InvalidCastException or InvalidDataException)
                {
                    endpoints.Add(new(id, name, [], error.Message));
                }
                finally { WasapiNative.Release(device); }
            }
            return new(DateTimeOffset.Now, endpoints.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
        }
        finally
        {
            WasapiNative.Release(collection);
            WasapiNative.Release(enumerator);
            if (ownsCom) WasapiNative.CoUninitialize();
        }
    }

    public IReadOnlyList<WindowsAudioSessionInfo> EnumerateSessions() => ReadSnapshot().Sessions;

    public void SetVolume(string endpointId, string sessionInstanceId, float volume)
    {
        if (!float.IsFinite(volume) || volume is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(volume), "应用会话音量必须在 0 到 1 之间。");
        ChangeSession(endpointId, sessionInstanceId, control =>
        {
            var context = EventContext;
            WasapiNative.Check(((ISessionSimpleVolume)control).SetMasterVolume(volume, ref context), "设置应用会话音量");
        });
    }

    public void SetMute(string endpointId, string sessionInstanceId, bool mute) =>
        ChangeSession(endpointId, sessionInstanceId, control =>
        {
            var context = EventContext;
            WasapiNative.Check(((ISessionSimpleVolume)control).SetMute(mute, ref context), "设置应用会话静音");
        });

    private static WindowsAudioSessionEndpoint ReadEndpoint(IMMDevice device, string id, string name, bool includePeaks)
    {
        ISessionManager2? manager = null;
        ISessionEnumerator? sessions = null;
        try
        {
            manager = ActivateManager(device);
            WasapiNative.Check(manager.GetSessionEnumerator(out sessions), "枚举应用会话");
            WasapiNative.Check(sessions.GetCount(out int count), "读取应用会话数量");
            var result = new List<WindowsAudioSessionInfo>();
            var errors = new List<string>();
            for (int i = 0; i < count; i++)
            {
                ISessionControl? session = null;
                try
                {
                    WasapiNative.Check(sessions.GetSession(i, out session), "读取应用会话");
                    var details = (ISessionControl2)session;
                    WasapiNative.Check(details.GetState(out int state), "读取应用会话状态");
                    if (state == 2) continue;
                    WasapiNative.Check(details.GetSessionInstanceIdentifier(out string instanceId), "读取应用会话实例");
                    WasapiNative.Check(details.GetProcessId(out uint processId), "读取应用进程");
                    WasapiNative.Check(details.GetDisplayName(out string displayName), "读取应用名称");
                    int systemResult = details.IsSystemSoundsSession();
                    WasapiNative.Check(systemResult, "读取系统声音会话状态");
                    bool system = systemResult == 0;
                    var volume = (ISessionSimpleVolume)session;
                    WasapiNative.Check(volume.GetMasterVolume(out float scalar), "读取应用会话音量");
                    WasapiNative.Check(volume.GetMute(out bool muted), "读取应用会话静音");
                    if (string.IsNullOrWhiteSpace(instanceId) || !float.IsFinite(scalar) || scalar is < 0 or > 1)
                        throw new InvalidDataException("Windows 返回了无效的应用会话信息。");
                    result.Add(new(id, name, instanceId, processId, ResolveName(displayName, processId, system), scalar, muted, state == 1, system)
                    {
                        Peak = includePeaks ? ReadPeak(session) : null
                    });
                }
                catch (Exception error) when (error is COMException or InvalidCastException or InvalidDataException)
                {
                    // An application may close while the endpoint is being enumerated.
                    errors.Add($"会话 {i + 1}：{error.Message}");
                }
                finally { WasapiNative.Release(session); }
            }
            return new(id, name, result.OrderByDescending(x => x.IsActive).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray(),
                errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
        }
        finally
        {
            WasapiNative.Release(sessions);
            WasapiNative.Release(manager);
        }
    }

    private static float? ReadPeak(ISessionControl session)
    {
        try
        {
            // QueryInterface uses the same RCW; the owning session is released once by
            // ReadEndpoint. A missing meter must not discard the rest of the session.
            if (((ISessionMeter)session).GetPeakValue(out float peak) >= 0 && float.IsFinite(peak) && peak is >= 0 and <= 1)
                return peak;
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { }
        return null;
    }

    private static void ChangeSession(string endpointId, string instanceId, Action<ISessionControl2> change)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        bool ownsCom = WasapiNative.InitializeCom();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        ISessionManager2? manager = null;
        ISessionEnumerator? sessions = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator();
            WasapiNative.Check(enumerator.GetDevice(endpointId, out device), "打开应用播放端点");
            manager = ActivateManager(device);
            WasapiNative.Check(manager.GetSessionEnumerator(out sessions), "查找应用会话");
            WasapiNative.Check(sessions.GetCount(out int count), "读取应用会话数量");
            for (int i = 0; i < count; i++)
            {
                ISessionControl? session = null;
                try
                {
                    // A disappearing unrelated session must not prevent finding the target.
                    if (sessions.GetSession(i, out session) < 0) continue;
                    var details = (ISessionControl2)session;
                    if (details.GetSessionInstanceIdentifier(out string currentId) < 0 || currentId != instanceId) continue;
                    WasapiNative.Check(details.GetState(out int state), "读取目标应用会话状态");
                    if (state == 2) break;
                    change(details);
                    return;
                }
                finally { WasapiNative.Release(session); }
            }
            throw new KeyNotFoundException("该应用会话已结束，请刷新应用混音器。");
        }
        finally
        {
            WasapiNative.Release(sessions);
            WasapiNative.Release(manager);
            WasapiNative.Release(device);
            WasapiNative.Release(enumerator);
            if (ownsCom) WasapiNative.CoUninitialize();
        }
    }

    private static ISessionManager2 ActivateManager(IMMDevice device)
    {
        var id = SessionManagerId;
        WasapiNative.Check(device.Activate(ref id, WasapiNative.ClsctxAll, IntPtr.Zero, out object manager), "打开应用会话管理器");
        try { return (ISessionManager2)manager; }
        catch { WasapiNative.Release(manager); throw; }
    }

    private static string ResolveName(string displayName, uint processId, bool system)
    {
        if (system) return "系统声音";
        if (!string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith('@')) return displayName;
        if (processId is > 0 and <= int.MaxValue)
        {
            try
            {
                using var process = Process.GetProcessById((int)processId);
                if (!string.IsNullOrWhiteSpace(process.ProcessName)) return process.ProcessName;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return processId == 0 ? "Windows 音频会话" : $"应用 PID {processId}";
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("应用会话混音需要 Windows。");
    }
}

// GUIDs and the flattened inherited method order were checked against Windows SDK
// 10.0.26100.0 Audiopolicy.h and Audioclient.h. PreserveSig retains S_FALSE semantics.
[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
internal interface ISessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out ISessionControl control);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out ISessionSimpleVolume volume);
    [PreserveSig] int GetSessionEnumerator(out ISessionEnumerator sessions);
    [PreserveSig] int RegisterSessionNotification(IntPtr notification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr notification);
    [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
internal interface ISessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int index, out ISessionControl session);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
internal interface ISessionControl
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr eventContext);
    [PreserveSig] int GetGroupingParam(out Guid grouping);
    [PreserveSig] int SetGroupingParam(ref Guid grouping, IntPtr eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
internal interface ISessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr eventContext);
    [PreserveSig] int GetGroupingParam(out Guid grouping);
    [PreserveSig] int SetGroupingParam(ref Guid grouping, IntPtr eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
    [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetProcessId(out uint processId);
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
internal interface ISessionSimpleVolume
{
    [PreserveSig] int SetMasterVolume(float volume, ref Guid eventContext);
    [PreserveSig] int GetMasterVolume(out float volume);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

// Windows SDK 10.0.26100.0 Endpointvolume.h, IAudioMeterInformation vtable.
[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
internal interface ISessionMeter
{
    [PreserveSig] int GetPeakValue(out float peak);
    [PreserveSig] int GetMeteringChannelCount(out uint count);
    [PreserveSig] int GetChannelsPeakValues(uint count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] peaks);
    [PreserveSig] int QueryHardwareSupport(out uint mask);
}
