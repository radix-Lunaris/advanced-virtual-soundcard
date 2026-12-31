using System.Diagnostics;
using System.Net;
using Auralis.Core.Control;

namespace Auralis.Core.Network;

internal sealed class VbanRemoteReceiver(VbanRemoteConfiguration configuration)
{
    private readonly IPAddress _source = IPAddress.Parse(configuration.SourceAddress);
    private readonly HashSet<string> _macros = configuration.AllowedMacroIds.ToHashSet(StringComparer.Ordinal);
    private bool _hasText, _hasMidi;
    private uint _textSequence, _midiSequence;
    private int _windowMessages;
    private long _windowStart = Stopwatch.GetTimestamp();
    public long TextCommands, MidiMessages, Rejected;
    public string? Error;

    public bool Process(ReadOnlySpan<byte> packet, IPAddress source, out VbanRemoteMacro? command, out MidiMessage[] messages)
    {
        command = null; messages = [];
        if (!VbanRemotePacket.TryRead(packet, out bool midi, out string name, out uint sequence)) return false;
        if (!_source.Equals(source) || midi && (!configuration.MidiEnabled || name != configuration.MidiStreamName) || !midi && (!configuration.TextEnabled || name != configuration.TextStreamName))
        { Interlocked.Increment(ref Rejected); return true; }
        bool valid = midi ? VbanRemotePacket.TryDecodeMidi(packet[28..], out messages) : VbanRemotePacket.TryDecodeMacro(packet[28..], out command) && _macros.Contains(command!.MacroId);
        int count = midi ? messages.Length : 1;
        bool duplicate = midi ? _hasMidi && unchecked((int)(sequence - _midiSequence)) <= 0 : _hasText && unchecked((int)(sequence - _textSequence)) <= 0;
        if (Stopwatch.GetElapsedTime(_windowStart).TotalSeconds >= 1) { _windowStart = Stopwatch.GetTimestamp(); _windowMessages = 0; }
        if (!valid || duplicate || _windowMessages + count > configuration.MaximumMessagesPerSecond)
        { command = null; messages = []; Interlocked.Increment(ref Rejected); return true; }
        _windowMessages += count; Error = null;
        if (midi) { _hasMidi = true; _midiSequence = sequence; Interlocked.Add(ref MidiMessages, count); }
        else { _hasText = true; _textSequence = sequence; Interlocked.Increment(ref TextCommands); }
        return true;
    }
    public VbanRemoteStatus Status() => new(Interlocked.Read(ref TextCommands), Interlocked.Read(ref MidiMessages), Interlocked.Read(ref Rejected), Error);
}
