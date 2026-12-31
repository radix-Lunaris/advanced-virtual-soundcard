using System.Runtime.InteropServices;

namespace Auralis.Core;

// Wire layout is shared with driver/include/AuralisBridge.h. Never pass managed pointers to the driver.
internal static class VirtualCableProtocol
{
    internal static readonly Guid PropertySet = new("3A9D40AD-6969-4EEF-B331-5239D2AC000D");
    internal const uint Version = 1, MaximumPcmBytes = 65536, IoctlKsProperty = 0x2F0003;
    internal const uint Query = 1, Read = 2, Write = 3;

    internal static void ValidateInfo(in BridgeInfo info, VirtualDeviceRole role, int index)
    {
        if (info.Size != 88 || info.Version != Version || info.Role != (role == VirtualDeviceRole.Input ? 1u : 2u) || info.Index != index ||
            info.Generation == 0 || info.MaxTransferBytes == 0 || info.MaxTransferBytes > MaximumPcmBytes || (info.Flags & ~1u) != 0 || info.OldestPosition > info.EndPosition)
            throw new InvalidDataException("虚拟音频桥返回了不匹配的版本、设备身份或边界。");
        if ((info.Flags & 1) != 0)
        {
            ValidateFormat(info.Format);
            if (info.MaxTransferBytes < info.Format.FrameBytes || info.EndPosition % info.Format.FrameBytes != 0 || info.OldestPosition % info.Format.FrameBytes != 0)
                throw new InvalidDataException("虚拟音频桥返回了未对齐的 PCM 边界。");
        }
    }

    internal static void ValidateFormat(in BridgeFormat format)
    {
        bool pcm = format.Subformat == new Guid("00000001-0000-0010-8000-00AA00389B71");
        bool floating = format.Subformat == new Guid("00000003-0000-0010-8000-00AA00389B71");
        if (!MixerConfiguration.SupportedSampleRates.Contains((int)format.SampleRate) || format.Channels is not (2 or 4 or 6 or 8) ||
            format.ContainerBits is not (16 or 24 or 32) ||
            !(format.ValidBits == format.ContainerBits || (format.ContainerBits == 32 && format.ValidBits == 24)) ||
            !(pcm || floating) || (floating && (format.ContainerBits != 32 || format.ValidBits != 32)) ||
            format.FrameBytes != format.Channels * (format.ContainerBits / 8) || format.FrameBytes > 32)
            throw new InvalidDataException("虚拟音频桥返回了无效的 PCM 格式。");
    }

    internal static void ValidateTransition(in BridgeInfo previous, in BridgeInfo next)
    {
        if (previous.Generation != next.Generation) return;
        // A native format may only change together with its generation. Mixing
        // a new frame size with the previous decoder would corrupt PCM boundaries.
        var a = previous.Format; var b = next.Format;
        if (previous.Flags != next.Flags || a.SampleRate != b.SampleRate || a.Channels != b.Channels ||
            a.ContainerBits != b.ContainerBits || a.ValidBits != b.ValidBits || a.ChannelMask != b.ChannelMask ||
            a.FrameBytes != b.FrameBytes || a.Subformat != b.Subformat ||
            next.EndPosition < previous.EndPosition || next.OldestPosition < previous.OldestPosition)
            throw new InvalidDataException("虚拟音频桥在相同世代内更改了格式、状态或回退了 PCM 位置。");
    }

    internal static void ValidateReadCursor(ulong previous, in BridgeReadResult result, int frameBytes)
    {
        if (result.Cursor < previous || result.Cursor > result.Info.EndPosition || result.Cursor < result.Info.OldestPosition ||
            result.Cursor - previous < result.DataBytes || result.Cursor % (uint)frameBytes != 0)
            throw new InvalidDataException("虚拟输入读取位置无效。");
    }

    internal static int TransferFrameLimit(int requestedFrames, int engineBlockFrames, uint maximumPcmBytes, int frameBytes) =>
        Math.Min(requestedFrames == 0 ? Math.Max(64, engineBlockFrames) : requestedFrames, checked((int)(maximumPcmBytes / (uint)frameBytes)));

    internal static WasapiFormat ToFormat(in BridgeFormat format)
    {
        ValidateFormat(format);
        return new WasapiFormat { SampleRate = (int)format.SampleRate, Channels = (int)format.Channels, Bits = (int)format.ContainerBits,
            ValidBits = (int)format.ValidBits, BlockAlign = (int)format.FrameBytes, IsFloat = format.Subformat.Data1() == 3 };
    }

    private static uint Data1(this Guid value)
    {
        Span<byte> bytes = stackalloc byte[16]; value.TryWriteBytes(bytes);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeProperty { public Guid Set; public uint Id, Flags; }
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeFormat
{
    public uint SampleRate, Channels, ContainerBits, ValidBits, ChannelMask, FrameBytes;
    public Guid Subformat;
}
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeInfo
{
    public uint Size, Version, Role, Index, Flags, MaxTransferBytes;
    public ulong Generation, EndPosition, OldestPosition;
    public BridgeFormat Format;
}
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeReadRequest
{
    public uint Size, Version; public ulong Generation, Cursor; public uint FrameLimit, Reserved;
}
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeReadResult
{
    public uint Size, Version, Status, DataBytes; public ulong Cursor; public BridgeInfo Info;
}
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct BridgeWriteRequest
{
    public uint Size, Version; public ulong Generation; public uint DataBytes, Reserved;
}
