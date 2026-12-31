# Windows 音频会话 COM ABI 核对

2026-12-30，只读核对。本次没有修改主机音量、静音或音频设备默认值。

## 已核对的本机 SDK

`C:/Program Files (x86)/Windows Kits/10/Include/10.0.26100.0/um/`：

| 接口 | 已核对 IID | 定义位置 |
| --- | --- | --- |
| IAudioSessionManager | BFA971F1-4D5E-40BB-935E-967039BFBEE4 | audiopolicy.h:762 |
| IAudioSessionManager2 | 77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F | audiopolicy.h:1155 |
| IAudioSessionEnumerator | E2F5BB11-0570-40CA-ACDD-3AA01277DEE8 | audiopolicy.h:1058 |
| IAudioSessionControl | F4B1A599-7266-4319-A8CA-E70ACB11E8CD | audiopolicy.h:337 |
| IAudioSessionControl2 | BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D | audiopolicy.h:545 |
| ISimpleAudioVolume | 87CE5498-68D6-44E5-9215-6DA47EF883D8 | audioclient.h:1642 |
| IAudioMeterInformation | C02216F6-8C67-4B5B-9D00-D008E73E0064 | endpointvolume.h:842 |

## vtable 顺序

以下均不包含 CLR 根据 InterfaceIsIUnknown 隐含的 QueryInterface / AddRef / Release。每个方法返回 `[PreserveSig] int`；没有返回 bool 的 HRESULT 方法。

`IAudioSessionManager2` 要先包含两个基类方法：

```csharp
[PreserveSig] int GetAudioSessionControl(nint sessionGuid, uint flags, out nint control);
[PreserveSig] int GetSimpleAudioVolume(nint sessionGuid, uint flags, out nint volume);
[PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
[PreserveSig] int RegisterSessionNotification(nint notification);
[PreserveSig] int UnregisterSessionNotification(nint notification);
[PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, nint notification);
[PreserveSig] int UnregisterDuckNotification(nint notification);
```

前两项 `LPCGUID` 可为空，使用 `nint` 可表达空指针。若调用这些方法，接收的原生接口指针需要由调用者管理；不能将未使用返回值留成占位的 `void` 方法。

`IAudioSessionEnumerator`：

```csharp
[PreserveSig] int GetCount(out int count);
[PreserveSig] int GetSession(int index, out IAudioSessionControl control);
```

`IAudioSessionControl` 的九个基类方法，及 `IAudioSessionControl2` 后续五个方法顺序如下。为避免继承式 COM 声明遗漏槽位，派生接口可以完整展开这十四项。

```csharp
[PreserveSig] int GetState(out int state);
[PreserveSig] int GetDisplayName(out nint value);
[PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, nint context);
[PreserveSig] int GetIconPath(out nint value);
[PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, nint context);
[PreserveSig] int GetGroupingParam(out Guid value);
[PreserveSig] int SetGroupingParam(ref Guid value, nint context);
[PreserveSig] int RegisterAudioSessionNotification(nint notification);
[PreserveSig] int UnregisterAudioSessionNotification(nint notification);
// IAudioSessionControl2 additions:
[PreserveSig] int GetSessionIdentifier(out nint value);
[PreserveSig] int GetSessionInstanceIdentifier(out nint value);
[PreserveSig] int GetProcessId(out uint processId);
[PreserveSig] int IsSystemSoundsSession();
[PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
```

返回的 LPWSTR 使用 `Marshal.PtrToStringUni` 读取后 `Marshal.FreeCoTaskMem`。枚举器原生返回基类控制接口，建议声明真实基类后再以 COM QueryInterface 转成 Control2 / SimpleAudioVolume，而不是把原生返回槽直接解释成派生 vtable。

`ISimpleAudioVolume`：

```csharp
[PreserveSig] int SetMasterVolume(float level, nint context);
[PreserveSig] int GetMasterVolume(out float level);
[PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, nint context);
[PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
```

`LPCGUID context` 为可选事件上下文，可传空指针。音量必须是有限值且在 0–1。

`IAudioMeterInformation` 可选接口的顺序：

```csharp
[PreserveSig] int GetPeakValue(out float peak);
[PreserveSig] int GetMeteringChannelCount(out uint channels);
[PreserveSig] int GetChannelsPeakValues(uint channels, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] peaks);
[PreserveSig] int QueryHardwareSupport(out uint flags);
```

## 生命周期及官方文档核对

- 从目标 IMMDevice 激活 Manager2，COM 必须在线程上初始化；不把持有的音频会话 COM 对象跨线程直接传递给 WPF。可在 MTA 工作线程内枚举、读取、修改和释放，只把值快照送回 UI。
- 如果以后增加会话创建通知，官方文档要求在非 UI 的 MTA 线程初始化，并自行维护完整会话列表。刷新式枚举不能声称是毫无遗漏的实时事件列表。
- GetProcessId 成功但返回 `AUDCLNT_S_NO_SINGLE_PROCESS` 时，得到的是创建该会话的初始进程，不能称为此会话唯一进程。
- IsSystemSoundsSession 的 `S_OK` 与 `S_FALSE` 表示不同业务结果，都不是失败。
- 一个 RCW 上的多个接口强制转换别名需要审慎释放；不得对同一个 RCW 使用多个 `FinalReleaseComObject`。

官方页面：

- https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nn-audiopolicy-iaudiosessionmanager2
- https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nn-audiopolicy-iaudiosessionenumerator
- https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nf-audiopolicy-iaudiosessioncontrol2-getprocessid

本审查只确认声明及使用约束，真实枚举、窗口操作、会话消失及写入错误处理仍需由实现验证。
