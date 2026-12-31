using System.Runtime.InteropServices;

namespace Auralis.Core;

internal static class WasapiDevices
{
    internal static IReadOnlyList<AudioDeviceInfo> Enumerate()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("音频设备枚举需要 Windows。");
        bool ownsCom = WasapiNative.InitializeCom();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = WasapiNative.CreateEnumerator();
            List<AudioDeviceInfo> result = [];
            for (int flow = 0; flow <= 1; flow++)
            {
                string? defaultId = null;
                if (enumerator.GetDefaultAudioEndpoint(flow, 0, out var defaultDevice) >= 0)
                {
                    try { WasapiNative.Check(defaultDevice.GetId(out defaultId), "读取默认设备 ID"); }
                    finally { WasapiNative.Release(defaultDevice); }
                }
                WasapiNative.Check(enumerator.EnumAudioEndpoints(flow, WasapiNative.DeviceStateActive, out var collection), "枚举音频设备");
                try
                {
                    WasapiNative.Check(collection.GetCount(out var count), "读取设备数量");
                    for (uint i = 0; i < count; i++)
                    {
                        WasapiNative.Check(collection.Item(i, out var device), "读取音频设备");
                        try
                        {
                            WasapiNative.Check(device.GetId(out var id), "读取设备 ID");
                            string name = WasapiNative.GetName(device);
                            int rate = 0, channels = 0;
                            IAudioClient? client = null;
                            IntPtr formatPointer = IntPtr.Zero;
                            try
                            {
                                client = WasapiNative.Activate(device);
                                WasapiNative.Check(client.GetMixFormat(out formatPointer), "读取设备格式");
                                var format = WasapiFormat.Parse(formatPointer);
                                rate = format.SampleRate; channels = format.Channels;
                            }
                            catch (Exception ex) when (ex is COMException or NotSupportedException)
                            {
                                // Keep an active endpoint visible even when it cannot currently
                                // be opened; Start reports the actual error to the user.
                            }
                            finally
                            {
                                if (formatPointer != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPointer);
                                WasapiNative.Release(client);
                            }
                            result.Add(new AudioDeviceInfo(id, name, flow == 1, VirtualDeviceNaming.TryParse(name, out _, out _), rate, channels, id == defaultId));
                        }
                        finally { WasapiNative.Release(device); }
                    }
                }
                finally { WasapiNative.Release(collection); }
            }
            return result;
        }
        finally
        {
            WasapiNative.Release(enumerator);
            if (ownsCom) WasapiNative.CoUninitialize();
        }
    }
}
