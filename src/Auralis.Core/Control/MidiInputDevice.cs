using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Auralis.Core.Control;

public sealed record MidiInputInfo(uint Id, string Name, ushort ManufacturerId, ushort ProductId);

/// <summary>WinMM short-message input. No device is opened until Open is explicitly called.</summary>
public sealed class MidiInputDevice : IDisposable
{
    private static readonly ConcurrentDictionary<nint, MidiInputDevice> ActiveHandles = new();
    private readonly BlockingCollection<MidiMessage> _messages = new(1024);
    private readonly MidiCallback _callback;
    private readonly Thread _dispatch;
    private nint _handle;
    private int _disposed;
    private long _droppedMessages;
    public event Action<MidiMessage>? MessageReceived;
    public uint DeviceId { get; }
    public long DroppedMessages => Interlocked.Read(ref _droppedMessages);
    public string? CloseError { get; private set; }

    private MidiInputDevice(uint id)
    {
        DeviceId = id;
        _callback = OnNativeMessage;
        _dispatch = new Thread(Dispatch) { IsBackground = true, Name = "Auralis MIDI input" };
        uint error = midiInOpen(out _handle, id, _callback, 0, 0x00030000);
        if (error != 0) { _messages.Dispose(); throw Error(error, "打开 MIDI 输入失败"); }
        ActiveHandles[_handle] = this; // Keeps the native delegate alive until Close succeeds.
        try
        {
            error = midiInStart(_handle);
            if (error != 0) throw Error(error, "启动 MIDI 输入失败");
            _dispatch.Start();
        }
        catch
        {
            midiInReset(_handle);
            uint closed = midiInClose(_handle);
            if (closed == 0) { ActiveHandles.TryRemove(_handle, out _); _handle = 0; }
            _messages.Dispose();
            throw;
        }
    }

    public static IReadOnlyList<MidiInputInfo> Enumerate()
    {
        var result = new List<MidiInputInfo>();
        uint count = midiInGetNumDevs();
        for (uint id = 0; id < count; id++)
        {
            uint error = midiInGetDevCaps(id, out var capabilities, (uint)Marshal.SizeOf<MidiCapabilities>());
            if (error != 0) throw Error(error, "读取 MIDI 输入设备失败");
            result.Add(new(id, capabilities.Name, capabilities.Manufacturer, capabilities.Product));
        }
        return result;
    }

    public static MidiInputDevice Open(uint id)
    {
        if (id >= midiInGetNumDevs()) throw new ArgumentOutOfRangeException(nameof(id), "MIDI 输入设备不存在。");
        return new(id);
    }

    private void OnNativeMessage(nint input, uint message, nuint instance, nuint packed, nuint timestamp)
    {
        // MIM_DATA only. SysEx is not prepared/accepted and no managed handler runs in this callback.
        if (message != 0x03C3 || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (MidiMessage.TryDecode((uint)packed, (uint)timestamp, out var value) && !_messages.TryAdd(value)) Interlocked.Increment(ref _droppedMessages);
        }
        catch (Exception) { Interlocked.Increment(ref _droppedMessages); }
    }

    private void Dispatch()
    {
        foreach (var message in _messages.GetConsumingEnumerable())
        {
            if (Volatile.Read(ref _disposed) != 0) break;
            var handlers = MessageReceived;
            if (handlers is null) continue;
            foreach (Action<MidiMessage> handler in handlers.GetInvocationList())
            {
                try { handler(message); } catch { /* A controller listener cannot terminate native input delivery. */ }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_handle != 0)
        {
            midiInStop(_handle);
            midiInReset(_handle);
            uint error = midiInClose(_handle);
            if (error == 0) { ActiveHandles.TryRemove(_handle, out _); _handle = 0; }
            else CloseError = Error(error, "关闭 MIDI 输入失败，设备句柄已保留以避免悬空回调").Message;
        }
        _messages.CompleteAdding();
        if (_dispatch.IsAlive && Thread.CurrentThread != _dispatch) _dispatch.Join();
        if (!_dispatch.IsAlive) _messages.Dispose();
        GC.KeepAlive(_callback);
    }

    private static Exception Error(uint code, string context)
    {
        var text = new StringBuilder(256);
        return midiInGetErrorText(code, text, (uint)text.Capacity) == 0
            ? new InvalidOperationException($"{context}：{text}（{code}）。")
            : new Win32Exception((int)code, context);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiCapabilities
    {
        public ushort Manufacturer, Product;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Support;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void MidiCallback(nint input, uint message, nuint instance, nuint parameter1, nuint parameter2);
    [DllImport("winmm.dll")] private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "midiInGetDevCapsW", CharSet = CharSet.Unicode)] private static extern uint midiInGetDevCaps(nuint device, out MidiCapabilities capabilities, uint size);
    [DllImport("winmm.dll")] private static extern uint midiInOpen(out nint input, uint device, MidiCallback callback, nuint instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint midiInStart(nint input);
    [DllImport("winmm.dll")] private static extern uint midiInStop(nint input);
    [DllImport("winmm.dll")] private static extern uint midiInReset(nint input);
    [DllImport("winmm.dll")] private static extern uint midiInClose(nint input);
    [DllImport("winmm.dll", EntryPoint = "midiInGetErrorTextW", CharSet = CharSet.Unicode)] private static extern uint midiInGetErrorText(uint error, StringBuilder message, uint characters);
}
