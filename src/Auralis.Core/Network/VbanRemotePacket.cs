using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Auralis.Core.Control;

namespace Auralis.Core.Network;

/// <summary>VBAN TEXT UTF-8 macro calls and unfragmented SERIAL MIDI short messages.</summary>
public static class VbanRemotePacket
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static byte[] EncodeMacro(string streamName, string macroId, float? normalizedValue, uint sequence)
    {
        if (string.IsNullOrWhiteSpace(macroId) || macroId.Length > 128 || normalizedValue is { } value && (!float.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentException("宏 ID 或归一化控制值无效。");
        byte[] payload = normalizedValue is { } level ? JsonSerializer.SerializeToUtf8Bytes(new { macroId, value = level }) : JsonSerializer.SerializeToUtf8Bytes(new { macroId });
        return Create(streamName, 0x52, 0x10, payload, sequence);
    }
    public static byte[] EncodeMidi(string streamName, IReadOnlyList<MidiMessage> messages, uint sequence)
    {
        if (messages.Count is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(messages));
        byte[] payload = new byte[messages.Count * 3]; int offset = 0;
        foreach (var message in messages)
        {
            if (message.Kind is not (MidiMessageKind.NoteOff or MidiMessageKind.NoteOn or MidiMessageKind.ControlChange) || message.Channel is < 1 or > 16 || message.Number is < 0 or > 127 || message.Value is < 0 or > 127)
                throw new ArgumentException("仅支持完整 MIDI Note / CC 短消息。");
            payload[offset++] = (byte)(((int)message.Kind << 4) | (message.Channel - 1)); payload[offset++] = (byte)message.Number; payload[offset++] = (byte)message.Value;
        }
        return Create(streamName, 0x2E, 0x10, payload, sequence);
    }
    private static byte[] Create(string name, byte protocolRate, byte format, ReadOnlySpan<byte> payload, uint sequence)
    {
        VbanConfiguration.CheckName(name); if (payload.Length is < 1 or > 1436) throw new ArgumentOutOfRangeException(nameof(payload));
        byte[] packet = new byte[28 + payload.Length]; "VBAN"u8.CopyTo(packet); packet[4] = protocolRate; packet[7] = format;
        Encoding.ASCII.GetBytes(name, packet.AsSpan(8, 16)); BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24), sequence); payload.CopyTo(packet.AsSpan(28)); return packet;
    }
    internal static bool TryRead(ReadOnlySpan<byte> packet, out bool midi, out string name, out uint sequence)
    {
        midi = false; name = ""; sequence = 0;
        if (packet.Length is < 29 or > 1464 || !packet[..4].SequenceEqual("VBAN"u8) || (packet[4] & 31) > 24 || packet[6] != 0 || packet[5] != 0) return false;
        int protocol = packet[4] & 0xE0;
        if (protocol == 0x20) { if (packet[7] is not (0x00 or 0x10)) return false; midi = true; } // Generic is used by the official Voicemeeter MIDI example.
        else if (protocol != 0x40 || packet[7] is not (0x00 or 0x10)) return false;
        var raw = packet.Slice(8, 16); int zero = raw.IndexOf((byte)0); if (zero >= 0) raw = raw[..zero];
        if (raw.Length == 0) return false; foreach (byte character in raw) if (character is < 32 or > 126) return false;
        name = Encoding.ASCII.GetString(raw); sequence = BinaryPrimitives.ReadUInt32LittleEndian(packet[24..]); return true;
    }
    internal static bool TryDecodeMacro(ReadOnlySpan<byte> payload, out VbanRemoteMacro? command)
    {
        command = null;
        try
        {
            string json = StrictUtf8.GetString(payload); using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false; string? macro = null; float? value = null; bool seenValue = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == "macroId" && macro is null && property.Value.ValueKind == JsonValueKind.String) macro = property.Value.GetString();
                else if (property.Name == "value" && !seenValue && property.Value.TryGetSingle(out float parsed) && float.IsFinite(parsed) && parsed is >= 0 and <= 1) { value = parsed; seenValue = true; }
                else return false;
            }
            if (string.IsNullOrWhiteSpace(macro) || macro.Length > 128) return false; command = new(macro, value); return true;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException or FormatException) { return false; }
    }
    internal static bool TryDecodeMidi(ReadOnlySpan<byte> payload, out MidiMessage[] messages)
    {
        messages = []; if (payload.Length == 0 || payload.Length % 3 != 0 || payload.Length > 64 * 3) return false;
        var result = new MidiMessage[payload.Length / 3];
        for (int index = 0; index < result.Length; index++)
        {
            int offset = index * 3; if (payload[offset + 1] > 127 || payload[offset + 2] > 127) return false;
            uint packed = (uint)(payload[offset] | payload[offset + 1] << 8 | payload[offset + 2] << 16);
            if (!MidiMessage.TryDecode(packed, 0, out result[index])) return false;
        }
        messages = result; return true;
    }
}
