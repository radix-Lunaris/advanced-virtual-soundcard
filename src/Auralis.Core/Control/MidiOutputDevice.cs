using System.Runtime.InteropServices;
using System.Text;

namespace Auralis.Core.Control;

public sealed record MidiOutputInfo(uint Id, string Name, bool IsSoftwareSynthesizer);
public readonly record struct MidiOutputMessage(MidiMessageKind Kind, int Channel, int Number, int Value)
{
    public uint Pack()
    {
        if (!Enum.IsDefined(Kind) || Channel is < 1 or > 16 || Number is < 0 or > 127 || Value is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(MidiOutputMessage));
        return (uint)(((int)Kind << 4) | (Channel - 1) | Number << 8 | Value << 16);
    }
}

/// <summary>Explicitly opened WinMM short-message output; no synthesizer is selected automatically.</summary>
public sealed class MidiOutputDevice : IDisposable
{
    private readonly object _sync = new();
    private nint _handle;
    private bool _disposed;
    public uint DeviceId { get; }
    public string? CloseError { get; private set; }
    private MidiOutputDevice(uint id) { DeviceId = id; Check(midiOutOpen(out _handle, id, 0, 0, 0), "打开 MIDI 输出失败"); }
    public static IReadOnlyList<MidiOutputInfo> Enumerate()
    {
        var devices = new List<MidiOutputInfo>();
        for (uint id = 0, count = midiOutGetNumDevs(); id < count; id++) { Check(midiOutGetDevCaps(id, out var c, (uint)Marshal.SizeOf<Capabilities>()), "读取 MIDI 输出失败"); devices.Add(new(id, c.Name, c.Technology is 2 or 7)); }
        return devices;
    }
    public static MidiOutputDevice Open(uint id) { if (id >= midiOutGetNumDevs()) throw new ArgumentOutOfRangeException(nameof(id), "MIDI 输出设备不存在。"); return new(id); }
    public void Send(MidiOutputMessage message) { uint packed = message.Pack(); lock (_sync) { ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this); Check(midiOutShortMsg(_handle, packed), "发送 MIDI 消息失败"); } }
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            if (_handle == 0) return;
            uint result = midiOutClose(_handle);
            if (result == 0) _handle = 0; else CloseError = Error(result, "关闭 MIDI 输出失败").Message;
        }
    }
    private static void Check(uint result, string context) { if (result != 0) throw Error(result, context); }
    private static Exception Error(uint result, string context) { var buffer = new StringBuilder(256); return new InvalidOperationException(midiOutGetErrorText(result, buffer, (uint)buffer.Capacity) == 0 ? $"{context}：{buffer}（{result}）。" : $"{context}（{result}）。"); }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Capabilities { public ushort Manufacturer, Product; public uint Version; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public ushort Technology, Voices, Notes, ChannelMask; public uint Support; }
    [DllImport("winmm.dll")] private static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "midiOutGetDevCapsW", CharSet = CharSet.Unicode)] private static extern uint midiOutGetDevCaps(nuint id, out Capabilities capabilities, uint size);
    [DllImport("winmm.dll")] private static extern uint midiOutOpen(out nint output, uint id, nuint callback, nuint instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint midiOutShortMsg(nint output, uint message);
    [DllImport("winmm.dll")] private static extern uint midiOutClose(nint output);
    [DllImport("winmm.dll", EntryPoint = "midiOutGetErrorTextW", CharSet = CharSet.Unicode)] private static extern uint midiOutGetErrorText(uint error, StringBuilder text, uint count);
}
