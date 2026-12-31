using System.Buffers.Binary;
using System.Text;
namespace Auralis.Core.Network;
public readonly record struct VbanPacketHeader(string StreamName, int SampleRate, int Frames, int Channels, int Bits, bool IsFloat, uint Sequence);
/// <summary>VBAN raw PCM/Float audio. Packed little-endian header; datagrams never exceed 1464 bytes.</summary>
public static class VbanPacket
{
    public const int HeaderSize = 28, MaximumPacketSize = 1464;
    private static readonly int[] Rates = [6000,12000,24000,48000,96000,192000,384000,8000,16000,32000,64000,128000,256000,512000,11025,22050,44100,88200,176400,352800,705600];
    public static bool IsSupportedSampleRate(int rate) => Array.IndexOf(Rates, rate) >= 0;
    public static bool TryReadHeader(ReadOnlySpan<byte> packet, out VbanPacketHeader header)
    {
        header = default;
        if (packet.Length < HeaderSize || packet.Length > MaximumPacketSize || !packet[..4].SequenceEqual("VBAN"u8)) return false;
        int rateIndex = packet[4] & 31;
        if ((packet[4] & 0xE0) != 0 || rateIndex >= Rates.Length || packet[7] is not (1 or 2 or 3 or 4)) return false;
        int frames = packet[5] + 1, channels = packet[6] + 1, bits = packet[7] switch { 1 => 16, 2 => 24, _ => 32 };
        if (channels is < 1 or > 8 || packet.Length != HeaderSize + frames * channels * (bits / 8)) return false;
        var nameBytes = packet.Slice(8, 16); int length = nameBytes.IndexOf((byte)0); if (length < 0) length = 16;
        if (length == 0) return false;
        foreach (byte character in nameBytes[..length]) if (character is < 32 or > 126) return false;
        header = new(Encoding.ASCII.GetString(nameBytes[..length]), Rates[rateIndex], frames, channels, bits, packet[7] == 4, BinaryPrimitives.ReadUInt32LittleEndian(packet[24..28])); return true;
    }
    public static int MaximumFrames(int channels, int bits)
    {
        if (channels is < 1 or > 8 || bits is not (16 or 24 or 32)) throw new ArgumentOutOfRangeException(nameof(channels));
        return Math.Min(256, (MaximumPacketSize - HeaderSize) / (channels * (bits / 8)));
    }
    public static int EncodeStereo(Span<byte> packet, string name, ReadOnlySpan<float> samples, int frames, int bits, uint sequence) => Encode(packet, name, samples, frames, 2, 48000, bits, false, sequence);
    public static int Encode(Span<byte> packet, string name, ReadOnlySpan<float> samples, int frames, int channels, int sampleRate, int bits, bool isFloat, uint sequence)
    {
        VbanConfiguration.CheckName(name); int rateIndex = Array.IndexOf(Rates, sampleRate);
        if (rateIndex < 0 || frames < 1 || frames > MaximumFrames(channels, bits) || samples.Length < frames * channels || isFloat && bits != 32) throw new ArgumentOutOfRangeException(nameof(frames));
        int bytes = HeaderSize + frames * channels * (bits / 8); if (packet.Length < bytes) throw new ArgumentException("VBAN packet buffer is too short.");
        packet[..HeaderSize].Clear(); "VBAN"u8.CopyTo(packet); packet[4] = (byte)rateIndex; packet[5] = (byte)(frames - 1); packet[6] = (byte)(channels - 1);
        packet[7] = isFloat ? (byte)4 : bits switch { 16 => (byte)1, 24 => (byte)2, _ => (byte)3 }; Encoding.ASCII.GetBytes(name, packet[8..24]); BinaryPrimitives.WriteUInt32LittleEndian(packet[24..28], sequence);
        int offset = HeaderSize;
        for (int sample = 0; sample < frames * channels; sample++)
        {
            float finite = float.IsFinite(samples[sample]) ? samples[sample] : 0; float value = Math.Clamp(finite, -1, 1);
            if (isFloat) { BinaryPrimitives.WriteSingleLittleEndian(packet.Slice(offset, 4), finite); offset += 4; }
            else if (bits == 16) { BinaryPrimitives.WriteInt16LittleEndian(packet.Slice(offset, 2), (short)Math.Clamp((int)MathF.Round(value * 32768), short.MinValue, short.MaxValue)); offset += 2; }
            else if (bits == 24) { int pcm = Math.Clamp((int)MathF.Round(value * 8388608), -8388608, 8388607); packet[offset++] = (byte)pcm; packet[offset++] = (byte)(pcm >> 8); packet[offset++] = (byte)(pcm >> 16); }
            else { BinaryPrimitives.WriteInt32LittleEndian(packet.Slice(offset, 4), (int)Math.Clamp(Math.Round(value * 2147483648.0), int.MinValue, int.MaxValue)); offset += 4; }
        }
        return bytes;
    }
    public static bool DecodeStereoPair(ReadOnlySpan<byte> packet, VbanPacketHeader header, int pair, Span<float> samples) => Decode(packet, header, pair * 2, 2, samples);
    public static bool Decode(ReadOnlySpan<byte> packet, VbanPacketHeader header, int channelOffset, int outputChannels, Span<float> samples)
    {
        if (header.Frames is < 1 or > 256 || header.Channels is < 1 or > 8 || header.Bits is not (16 or 24 or 32) || header.IsFloat && header.Bits != 32 ||
            channelOffset < 0 || channelOffset >= header.Channels || outputChannels is < 1 or > 8 || samples.Length < header.Frames * outputChannels ||
            packet.Length > MaximumPacketSize || packet.Length != HeaderSize + header.Frames * header.Channels * header.Bits / 8) return false;
        int bytes = header.Bits / 8; if (bytes is not (2 or 3 or 4)) return false;
        for (int frame = 0; frame < header.Frames; frame++)
            for (int channel = 0; channel < outputChannels; channel++)
            {
                int sourceChannel = header.Channels == 1 && outputChannels == 2 ? 0 : channelOffset + channel;
                float value = sourceChannel >= header.Channels ? 0 : ReadPcm(packet, HeaderSize + (frame * header.Channels + sourceChannel) * bytes, bytes, header.IsFloat);
                samples[frame * outputChannels + channel] = float.IsFinite(value) ? value : 0;
            }
        return true;
    }
    private static float ReadPcm(ReadOnlySpan<byte> data, int at, int bytes, bool isFloat) => bytes switch
    {
        2 => BinaryPrimitives.ReadInt16LittleEndian(data.Slice(at, 2)) / 32768f,
        3 => ((data[at] | data[at + 1] << 8 | data[at + 2] << 16) << 8 >> 8) / 8388608f,
        _ => isFloat ? BinaryPrimitives.ReadSingleLittleEndian(data.Slice(at, 4)) : (float)(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(at, 4)) / 2147483648.0)
    };
}
