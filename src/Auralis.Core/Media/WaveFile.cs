using System.Buffers.Binary;

namespace Auralis.Core.Media;

public enum WaveSampleEncoding { Pcm16, Pcm24, Float32, Pcm32 }

/// <summary>Streaming WAVE writer. Use only from the recording I/O worker, never from an audio callback.</summary>
public sealed class WaveAudioWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly WaveSampleEncoding _encoding;
    private readonly int _blockAlign, _bytesPerSample;
    private readonly byte[] _buffer;
    private readonly long _dataSizePosition, _dataPosition, _factPosition;
    private bool _disposed;
    public int SampleRate { get; }
    public int Channels { get; }
    public long FramesWritten { get; private set; }

    public WaveAudioWriter(string path, int sampleRate, int channels, WaveSampleEncoding encoding, bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateFormat(sampleRate, channels);
        if (!Enum.IsDefined(encoding)) throw new ArgumentOutOfRangeException(nameof(encoding));
        SampleRate = sampleRate; Channels = channels; _encoding = encoding;
        _bytesPerSample = encoding == WaveSampleEncoding.Pcm16 ? 2 : encoding == WaveSampleEncoding.Pcm24 ? 3 : 4;
        _blockAlign = checked(channels * _bytesPerSample);
        _buffer = new byte[4096 * _blockAlign];
        _factPosition = -1;
        _stream = new FileStream(Path.GetFullPath(path), overwrite ? FileMode.Create : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        try
        {
            FourCC(_stream, "RIFF"); U32(_stream, 0); FourCC(_stream, "WAVE");
            // Reserve the exact space required by RF64 ds64, so long recordings need no audio-data move.
            FourCC(_stream, "JUNK"); U32(_stream, 28); _stream.Write(new byte[28]);
            bool extensible = channels > 2 || encoding == WaveSampleEncoding.Pcm24;
            FourCC(_stream, "fmt "); U32(_stream, extensible ? 40u : encoding == WaveSampleEncoding.Float32 ? 18u : 16u);
            U16(_stream, extensible ? (ushort)0xFFFE : encoding == WaveSampleEncoding.Float32 ? (ushort)3 : (ushort)1);
            U16(_stream, (ushort)channels); U32(_stream, (uint)sampleRate);
            U32(_stream, checked((uint)(sampleRate * _blockAlign))); U16(_stream, (ushort)_blockAlign);
            U16(_stream, (ushort)(_bytesPerSample * 8));
            if (extensible)
            {
                U16(_stream, 22); U16(_stream, (ushort)(_bytesPerSample * 8));
                // The channels are discrete bus pairs; no speaker-position assignment is implied.
                U32(_stream, channels == 1 ? 4u : channels == 2 ? 3u : 0u);
                _stream.Write((encoding == WaveSampleEncoding.Float32 ? FloatSubformat : PcmSubformat).ToByteArray());
            }
            else if (encoding == WaveSampleEncoding.Float32) U16(_stream, 0);
            if (encoding == WaveSampleEncoding.Float32)
            {
                FourCC(_stream, "fact"); U32(_stream, 4); _factPosition = _stream.Position; U32(_stream, 0);
            }
            FourCC(_stream, "data"); _dataSizePosition = _stream.Position; U32(_stream, 0);
            _dataPosition = _stream.Position;
        }
        catch { _stream.Dispose(); throw; }
    }

    public void Write(ReadOnlySpan<float> interleaved, int frames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frames < 0 || frames > interleaved.Length / Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        _ = checked((FramesWritten + frames) * _blockAlign);
        int offset = 0;
        while (offset < frames)
        {
            int count = Math.Min(4096, frames - offset);
            var source = interleaved.Slice(offset * Channels, count * Channels);
            var target = _buffer.AsSpan(0, count * _blockAlign);
            for (int i = 0, b = 0; i < source.Length; i++, b += _bytesPerSample)
            {
                float value = float.IsFinite(source[i]) ? source[i] : 0;
                if (_encoding == WaveSampleEncoding.Float32)
                    BinaryPrimitives.WriteInt32LittleEndian(target[b..], BitConverter.SingleToInt32Bits(value));
                else if (_encoding == WaveSampleEncoding.Pcm16)
                {
                    int pcm = (int)Math.Clamp(Math.Round(Math.Clamp((double)value, -1, 1) * 32768), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(target[b..], (short)pcm);
                }
                else if (_encoding == WaveSampleEncoding.Pcm24)
                {
                    int pcm = (int)Math.Clamp(Math.Round(Math.Clamp((double)value, -1, 1) * 8388608), -8388608, 8388607);
                    target[b] = (byte)pcm; target[b + 1] = (byte)(pcm >> 8); target[b + 2] = (byte)(pcm >> 16);
                }
                else
                {
                    int pcm = (int)Math.Clamp(Math.Round(Math.Clamp((double)value, -1, 1) * 2147483648), int.MinValue, int.MaxValue);
                    BinaryPrimitives.WriteInt32LittleEndian(target[b..], pcm);
                }
            }
            _stream.Write(target); FramesWritten += count; offset += count;
        }
    }

    /// <summary>Flushes audio bytes. The final sizes and RF64 conversion are committed by Dispose.</summary>
    public void Flush(bool flushToDisk = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stream.Flush(flushToDisk);
    }

    private void Complete()
    {
        long dataBytes = checked(FramesWritten * _blockAlign);
        _stream.Position = checked(_dataPosition + dataBytes);
        if ((dataBytes & 1) != 0) _stream.WriteByte(0);
        _stream.SetLength(_stream.Position);
        long riffBytes = _stream.Position - 8;
        bool rf64 = riffBytes > uint.MaxValue || dataBytes > uint.MaxValue;
        _stream.Position = 0; FourCC(_stream, rf64 ? "RF64" : "RIFF");
        U32(_stream, rf64 ? uint.MaxValue : (uint)riffBytes);
        if (rf64)
        {
            _stream.Position = 12; FourCC(_stream, "ds64"); U32(_stream, 28);
            U64(_stream, (ulong)riffBytes); U64(_stream, (ulong)dataBytes); U64(_stream, (ulong)FramesWritten); U32(_stream, 0);
        }
        _stream.Position = _dataSizePosition; U32(_stream, rf64 ? uint.MaxValue : (uint)dataBytes);
        if (_factPosition >= 0) { _stream.Position = _factPosition; U32(_stream, FramesWritten > uint.MaxValue ? uint.MaxValue : (uint)FramesWritten); }
        _stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Complete(); } finally { _stream.Dispose(); }
    }

    internal static readonly Guid PcmSubformat = new("00000001-0000-0010-8000-00aa00389b71");
    internal static readonly Guid FloatSubformat = new("00000003-0000-0010-8000-00aa00389b71");
    internal static void ValidateFormat(int rate, int channels)
    {
        if (rate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(rate), "Sample rate must be 8000–384000 Hz.");
        if (channels is < 1 or > 80) throw new ArgumentOutOfRangeException(nameof(channels), "WAVE channels must be 1–80.");
    }
    private static void FourCC(Stream stream, string value)
    {
        Span<byte> bytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++) bytes[i] = (byte)value[i];
        stream.Write(bytes);
    }
    private static void U16(Stream stream, ushort value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, value); stream.Write(b); }
    private static void U32(Stream stream, uint value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, value); stream.Write(b); }
    private static void U64(Stream stream, ulong value) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, value); stream.Write(b); }
}

/// <summary>Bounded-buffer RIFF/RF64 PCM/IEEE-float decoder. File operations belong to the playback I/O worker.</summary>
public sealed class WaveAudioReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly byte[] _buffer;
    private readonly int _bits, _blockAlign, _bytesPerSample;
    private readonly bool _float;
    private readonly long _dataOffset;
    private bool _disposed;
    public int SampleRate { get; }
    public int Channels { get; }
    public long FrameCount { get; }
    public long PositionFrames { get; private set; }

    public WaveAudioReader(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            128 * 1024, FileOptions.SequentialScan);
        try
        {
            Span<byte> header = stackalloc byte[12]; _stream.ReadExactly(header);
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(header);
            bool rf64 = kind == Code("RF64");
            if ((!rf64 && kind != Code("RIFF")) || BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != Code("WAVE"))
                throw new InvalidDataException("The file is not a little-endian RIFF/RF64 WAVE file.");
            uint declaredRiff = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (rf64 && declaredRiff != uint.MaxValue) throw new InvalidDataException("RF64 requires the RIFF size sentinel.");
            long containerEnd = rf64 ? _stream.Length : checked((long)declaredRiff + 8);
            if (containerEnd < 12 || containerEnd > _stream.Length) throw new InvalidDataException("RIFF size exceeds the file.");
            bool haveFormat = false, haveData = false, haveDs64 = false;
            long dataSize = 0, dataOffset = 0; ulong ds64DataSize = 0;
            var sizeTable = new Dictionary<uint, Queue<ulong>>();
            int channels = 0, sampleRate = 0, blockAlign = 0, bits = 0; bool floating = false;
            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> ds = stackalloc byte[28];
            Span<byte> entry = stackalloc byte[12];
            Span<byte> fmt = stackalloc byte[40];
            while (_stream.Position <= containerEnd - 8)
            {
                _stream.ReadExactly(chunkHeader);
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader);
                uint chunkSize32 = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
                long chunkSize = chunkSize32;
                if (chunkSize32 == uint.MaxValue && rf64)
                {
                    if (!haveDs64) throw new InvalidDataException("RF64 ds64 must precede large chunks.");
                    ulong size = id == Code("data") && !haveData ? ds64DataSize
                        : sizeTable.TryGetValue(id, out var sizes) && sizes.Count > 0 ? sizes.Dequeue()
                        : throw new InvalidDataException("RF64 chunk has no ds64 size entry.");
                    if (size > long.MaxValue) throw new InvalidDataException("RF64 chunk is too large.");
                    chunkSize = (long)size;
                }
                long content = _stream.Position;
                long next = checked(content + chunkSize + (chunkSize & 1));
                if (next > containerEnd || next > _stream.Length) throw new InvalidDataException("WAVE chunk exceeds the container.");
                if (id == Code("ds64") && rf64)
                {
                    if (haveDs64 || chunkSize < 28) throw new InvalidDataException("Invalid RF64 ds64 chunk.");
                    _stream.ReadExactly(ds);
                    ulong riff = BinaryPrimitives.ReadUInt64LittleEndian(ds);
                    ds64DataSize = BinaryPrimitives.ReadUInt64LittleEndian(ds[8..]);
                    uint entries = BinaryPrimitives.ReadUInt32LittleEndian(ds[24..]);
                    if (riff > long.MaxValue - 8 || entries > 4096 || 28L + entries * 12L > chunkSize)
                        throw new InvalidDataException("Invalid RF64 sizes.");
                    containerEnd = checked((long)riff + 8);
                    if (containerEnd < next || containerEnd > _stream.Length) throw new InvalidDataException("RF64 size exceeds the file.");
                    for (int i = 0; i < entries; i++)
                    {
                        _stream.ReadExactly(entry);
                        uint entryId = BinaryPrimitives.ReadUInt32LittleEndian(entry);
                        if (!sizeTable.TryGetValue(entryId, out var sizes)) sizeTable.Add(entryId, sizes = new Queue<ulong>());
                        sizes.Enqueue(BinaryPrimitives.ReadUInt64LittleEndian(entry[4..]));
                    }
                    haveDs64 = true;
                }
                else if (id == Code("fmt ") && !haveFormat)
                {
                    if (chunkSize < 16) throw new InvalidDataException("WAVE fmt chunk is too short.");
                    fmt.Clear();
                    _stream.ReadExactly(fmt[..(int)Math.Min(40, chunkSize)]);
                    ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                    uint rate = BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
                    if (rate > int.MaxValue) throw new InvalidDataException("Invalid WAVE sample rate.");
                    sampleRate = (int)rate; bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
                    blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt[12..]);
                    if (channels is < 1 or > 80 || sampleRate is < 8000 or > 384000) throw new InvalidDataException("Unsupported WAVE sample rate or channel count.");
                    if (tag == 0xFFFE)
                    {
                        ushort extensionBytes = BinaryPrimitives.ReadUInt16LittleEndian(fmt[16..]);
                        if (chunkSize < 40 || extensionBytes < 22 || 18L + extensionBytes > chunkSize)
                            throw new InvalidDataException("Invalid WAVEFORMATEXTENSIBLE extension.");
                        var subtype = new Guid(fmt.Slice(24, 16));
                        tag = subtype == WaveAudioWriter.PcmSubformat ? (ushort)1 : subtype == WaveAudioWriter.FloatSubformat ? (ushort)3 : (ushort)0;
                        int validBits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[18..]);
                        if (validBits < 1 || validBits > bits || (tag == 3 && validBits != 32))
                            throw new InvalidDataException("Invalid WAVE valid-bit count.");
                    }
                    if (tag != 1 && tag != 3) throw new NotSupportedException("WAVE encoding must be PCM16/24/32 or IEEE float32.");
                    floating = tag == 3;
                    if ((floating && bits != 32) || (!floating && bits is not (16 or 24 or 32)))
                        throw new NotSupportedException("WAVE sample width must be PCM16/24/32 or IEEE float32.");
                    if (blockAlign != channels * (bits / 8) || BinaryPrimitives.ReadUInt32LittleEndian(fmt[8..]) != (uint)(sampleRate * blockAlign))
                        throw new InvalidDataException("Inconsistent WAVE block alignment or byte rate.");
                    haveFormat = true;
                }
                else if (id == Code("data") && !haveData)
                {
                    dataOffset = content; dataSize = chunkSize; haveData = true;
                }
                if (haveFormat && haveData && (!rf64 || haveDs64)) break;
                _stream.Position = next;
            }
            if (!haveFormat || !haveData || (rf64 && !haveDs64)) throw new InvalidDataException("WAVE requires fmt and data chunks, and RF64 requires ds64.");
            if (dataSize % blockAlign != 0) throw new InvalidDataException("WAVE audio data does not contain complete frames.");
            SampleRate = sampleRate; Channels = channels; _bits = bits; _float = floating; _blockAlign = blockAlign;
            _bytesPerSample = bits / 8; _dataOffset = dataOffset; FrameCount = dataSize / blockAlign;
            _buffer = new byte[4096 * blockAlign]; _stream.Position = dataOffset;
        }
        catch { _stream.Dispose(); throw; }
    }

    public int Read(Span<float> destination, int maxFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maxFrames < 0 || maxFrames > destination.Length / Channels) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        int requested = (int)Math.Min(maxFrames, FrameCount - PositionFrames);
        int total = 0;
        while (total < requested)
        {
            int frames = Math.Min(4096, requested - total);
            var bytes = _buffer.AsSpan(0, frames * _blockAlign); _stream.ReadExactly(bytes);
            var output = destination.Slice(total * Channels, frames * Channels);
            for (int i = 0, b = 0; i < output.Length; i++, b += _bytesPerSample)
            {
                float value;
                if (_float) value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes[b..]));
                else if (_bits == 16) value = BinaryPrimitives.ReadInt16LittleEndian(bytes[b..]) / 32768f;
                else if (_bits == 24)
                {
                    int signed = bytes[b] | (bytes[b + 1] << 8) | (bytes[b + 2] << 16);
                    if ((signed & 0x800000) != 0) signed |= unchecked((int)0xFF000000);
                    value = signed / 8388608f;
                }
                else value = BinaryPrimitives.ReadInt32LittleEndian(bytes[b..]) / 2147483648f;
                output[i] = float.IsFinite(value) ? value : 0;
            }
            total += frames; PositionFrames += frames;
        }
        return total;
    }

    public void Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame < 0 || frame > FrameCount) throw new ArgumentOutOfRangeException(nameof(frame));
        _stream.Position = checked(_dataOffset + frame * _blockAlign); PositionFrames = frame;
    }

    public void Dispose() { if (_disposed) return; _disposed = true; _stream.Dispose(); }
    private static uint Code(string value) => (uint)value[0] | ((uint)value[1] << 8) | ((uint)value[2] << 16) | ((uint)value[3] << 24);
}
