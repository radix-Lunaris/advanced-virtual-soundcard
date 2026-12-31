using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Auralis.Core;

internal sealed class WasapiFormat
{
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int Bits { get; init; }
    public int ValidBits { get; init; }
    public int BlockAlign { get; init; }
    public bool IsFloat { get; init; }

    internal static WasapiFormat Parse(IntPtr pointer)
    {
        int tag = (ushort)Marshal.ReadInt16(pointer);
        int channels = (ushort)Marshal.ReadInt16(pointer, 2);
        int rate = Marshal.ReadInt32(pointer, 4);
        int align = (ushort)Marshal.ReadInt16(pointer, 12);
        int bits = (ushort)Marshal.ReadInt16(pointer, 14);
        int validBits = bits;
        if (tag == 0xFFFE)
        {
            if ((ushort)Marshal.ReadInt16(pointer, 16) < 22) throw new NotSupportedException("无效的 WAVEFORMATEXTENSIBLE。");
            var subtype = Marshal.PtrToStructure<Guid>(IntPtr.Add(pointer, 24));
            if (subtype == new Guid("00000001-0000-0010-8000-00AA00389B71")) tag = 1;
            else if (subtype == new Guid("00000003-0000-0010-8000-00AA00389B71")) tag = 3;
            else throw new NotSupportedException($"不支持音频子格式 {subtype}。");
            validBits = (ushort)Marshal.ReadInt16(pointer, 18);
            if (validBits == 0) validBits = bits;
        }
        if (channels is < 1 or > 32 || rate is < 8000 or > 384000 || align != channels * ((bits + 7) / 8))
            throw new NotSupportedException("设备报告了无效的 PCM 帧格式。");
        if (!((tag == 1 && bits is 8 or 16 or 24 or 32) || (tag == 3 && bits == 32)))
            throw new NotSupportedException($"不支持格式 {tag} / {bits} 位。");
        if (validBits < 1 || validBits > bits || (tag == 3 && validBits != 32)) throw new NotSupportedException("设备报告了无效的有效位数。");
        return new WasapiFormat { SampleRate = rate, Channels = channels, Bits = bits, ValidBits = validBits, BlockAlign = align, IsFloat = tag == 3 };
    }

    internal static IntPtr Allocate(int sampleRate, int bits, bool isFloat, bool extensible, int channels = 2, int validBits = 0)
    {
        if (sampleRate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is not (1 or 2 or 4 or 6 or 8)) throw new ArgumentOutOfRangeException(nameof(channels));
        if (bits is not (8 or 16 or 24 or 32) || (isFloat && bits != 32)) throw new ArgumentOutOfRangeException(nameof(bits));
        if (channels > 2 && !extensible) throw new ArgumentException("多声道 PCM 必须使用 WAVEFORMATEXTENSIBLE。", nameof(extensible));
        if (validBits == 0) validBits = bits;
        if (validBits < 1 || validBits > bits || (validBits != bits && !extensible) || (isFloat && validBits != 32)) throw new ArgumentOutOfRangeException(nameof(validBits));
        int blockAlign = checked(channels * bits / 8);
        byte[] data = new byte[40];
        Span<byte> span = data;
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)(extensible ? 0xFFFE : isFloat ? 3 : 1));
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], checked(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], (ushort)bits);
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..], (ushort)(extensible ? 22 : 0));
        if (extensible)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[18..], (ushort)validBits);
            uint channelMask = channels switch { 1 => 0x4, 2 => 0x3, 4 => 0x33, 6 => 0x3F, 8 => 0x63F, _ => 0 };
            BinaryPrimitives.WriteUInt32LittleEndian(span[20..], channelMask);
            new Guid(isFloat ? "00000003-0000-0010-8000-00AA00389B71" : "00000001-0000-0010-8000-00AA00389B71").TryWriteBytes(span[24..]);
        }
        var pointer = Marshal.AllocCoTaskMem(extensible ? 40 : 18);
        Marshal.Copy(data, 0, pointer, extensible ? 40 : 18);
        return pointer;
    }

    internal unsafe void Decode(IntPtr source, Span<float> destination, int frames, int outputChannels = 2)
    {
        if (outputChannels is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(outputChannels));
        if (frames < 0 || frames > destination.Length / outputChannels) throw new ArgumentOutOfRangeException(nameof(frames));
        if (frames > 0 && source == IntPtr.Zero) throw new ArgumentNullException(nameof(source));
        var p = (byte*)source;
        int bytesPerSample = Bits / 8;
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * outputChannels;
            for (int channel = 0; channel < outputChannels; channel++)
            {
                // Keep the native speaker order. A mono source is copied only
                // to front L/R; unmapped surround channels remain silent.
                float value = channel < Channels ? DecodeSample(p + channel * bytesPerSample)
                    : Channels == 1 && channel == 1 ? DecodeSample(p) : 0;
                destination[offset + channel] = float.IsFinite(value) ? value : 0;
            }
            p += BlockAlign;
        }
    }

    private unsafe float DecodeSample(byte* p)
    {
        if (IsFloat) return *(float*)p;
        return Bits switch
        {
            8 => (*p - 128) / 128f,
            16 => *(short*)p / 32768f,
            24 => ((p[0] | p[1] << 8 | p[2] << 16) << 8 >> 8) / 8388608f,
            32 => *(int*)p / 2147483648f,
            _ => 0
        };
    }

    internal unsafe void Encode(ReadOnlySpan<float> source, IntPtr destination, int frames)
    {
        if (frames < 0 || frames > source.Length / Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        if (frames > 0 && destination == IntPtr.Zero) throw new ArgumentNullException(nameof(destination));
        var p = (byte*)destination;
        for (int sample = 0; sample < frames * Channels; sample++)
        {
            float value = float.IsFinite(source[sample]) ? Math.Clamp(source[sample], -1, 1) : 0;
            if (IsFloat) { *(float*)p = value; p += 4; }
            else if (Bits == 8) { *p = (byte)Math.Clamp((int)MathF.Round(value * 128f + 128), 0, 255); p++; }
            else if (Bits == 16) { *(short*)p = (short)Math.Clamp((int)MathF.Round(value * 32768f), short.MinValue, short.MaxValue); p += 2; }
            else if (Bits == 24)
            {
                int pcm = (int)Math.Clamp(Math.Round((double)value * 8388608), -8388608, 8388607);
                p[0] = (byte)pcm; p[1] = (byte)(pcm >> 8); p[2] = (byte)(pcm >> 16); p += 3;
            }
            else
            {
                int valid = ValidBits == 0 ? Bits : ValidBits;
                int shift = Bits - valid;
                long minimum = -(1L << (valid - 1)), maximum = (1L << (valid - 1)) - 1;
                long quantized = (long)Math.Clamp(Math.Round((double)value * (1L << (valid - 1))), minimum, maximum);
                *(int*)p = (int)(quantized << shift); p += 4;
            }
        }
    }
}
