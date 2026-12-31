using System.Runtime.InteropServices;

namespace Auralis.Core.Media;

/// <summary>Decodes a user-selected local media file using installed Windows codecs, on a worker thread.</summary>
public static class MediaFoundationDecode
{
    /// <summary>
    /// Writes a new float32 WAVE cache file. Zero sampleRate/channels preserve the decoder's native output.
    /// Nonzero values request an exact system conversion; unsupported conversion is reported rather than relabelled.
    /// The caller owns the completed cache. A failed or cancelled conversion removes only the file created here.
    /// </summary>
    public static Task<string> DecodeToWaveAsync(string source, string destination, int sampleRate = 0, int channels = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (sampleRate != 0 && sampleRate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 0 or > 80) throw new ArgumentOutOfRangeException(nameof(channels));
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile)
            throw new ArgumentException("Only user-selected local media files can be decoded.", nameof(source));
        string input = Path.GetFullPath(uri?.IsFile == true ? uri.LocalPath : source);
        string output = Path.GetFullPath(destination);
        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The source and cache paths must differ.", nameof(destination));
        if (!File.Exists(input)) throw new FileNotFoundException("The selected audio file does not exist.", input);
        return Task.Run(() => Decode(input, output, sampleRate, channels, cancellationToken), cancellationToken);
    }

    private static unsafe string Decode(string source, string destination, int requestedRate, int requestedChannels, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Media Foundation is required.");
        token.ThrowIfCancellationRequested();
        bool com = false, mf = false, created = false;
        nint reader = 0, request = 0, current = 0;
        try
        {
            Check(CoInitializeEx(0, 0), "初始化媒体解码线程"); com = true;
            // mfapi.h: MF_VERSION = (2 << 16) | 0x70; MFSTARTUP_FULL = 0.
            Check(MFStartup(0x00020070, 0), "启动 Windows Media Foundation"); mf = true;
            Check(MFCreateSourceReaderFromURL(source, 0, out reader), "打开音频文件（需要系统支持的解码器）");
            Check(SetStreamSelection(reader, AllStreams, 0), "关闭非音频流");
            Check(SetStreamSelection(reader, FirstAudioStream, 1), "选择音频流");
            request = CreateFloatType(0, 0);
            Check(SetCurrentType(reader, request), "解码为浮点 PCM（该格式可能缺少系统解码器）");
            Check(GetCurrentType(reader, out current), "读取解码格式");
            var format = ReadFormat(current);
            int desiredRate = requestedRate == 0 ? format.Rate : requestedRate;
            int desiredChannels = requestedChannels == 0 ? format.Channels : requestedChannels;
            if (desiredRate != format.Rate || desiredChannels != format.Channels)
            {
                Release(ref request); request = CreateFloatType(desiredRate, desiredChannels);
                int result = SetCurrentType(reader, request);
                if (result < 0) throw new NotSupportedException(
                    $"系统解码器不能直接转换到 {desiredRate} Hz / {desiredChannels} 声道。请保留原始格式后由播放引擎转换。HRESULT 0x{result:X8}",
                    Marshal.GetExceptionForHR(result));
                Release(ref current); Check(GetCurrentType(reader, out current), "读取转换格式"); format = ReadFormat(current);
                if (format.Rate != desiredRate || format.Channels != desiredChannels)
                    throw new InvalidDataException("系统解码器返回的采样率或声道数与请求不同。");
            }
            token.ThrowIfCancellationRequested();
            using (var writer = new WaveAudioWriter(destination, format.Rate, format.Channels, WaveSampleEncoding.Float32))
            {
                created = true; int emptyReads = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    nint sample = 0, buffer = 0;
                    uint flags = 0, actual = 0; long timestamp = 0;
                    try
                    {
                        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)Vtable(reader, 9))
                            (reader, FirstAudioStream, 0, &actual, &flags, &timestamp, &sample), "读取解码音频");
                        if ((flags & 1) != 0) throw new InvalidDataException("系统解码器报告音频读取错误。");
                        if ((flags & 0x20) != 0)
                        {
                            Release(ref current); Check(GetCurrentType(reader, out current), "读取改变后的音频格式");
                            if (ReadFormat(current) != format) throw new NotSupportedException("不支持在同一个文件中途改变采样率或声道数。");
                        }
                        if (sample != 0)
                        {
                            emptyReads = 0;
                            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtable(sample, 41))(sample, &buffer), "合并解码音频缓冲区");
                            nint data = 0; uint maximum = 0, length = 0;
                            Check(((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)Vtable(buffer, 3))(buffer, &data, &maximum, &length), "锁定解码音频缓冲区");
                            try
                            {
                                int frameBytes = checked(format.Channels * sizeof(float));
                                if (length > maximum || length > int.MaxValue || length % frameBytes != 0 || (length > 0 && data == 0))
                                    throw new InvalidDataException("系统解码器返回了无效的 PCM 缓冲区。");
                                writer.Write(new ReadOnlySpan<float>((void*)data, (int)length / sizeof(float)), (int)length / frameBytes);
                            }
                            finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)Vtable(buffer, 4))(buffer), "释放解码音频缓冲区"); }
                        }
                        else if (++emptyReads > 10000) throw new InvalidDataException("系统解码器长时间没有产生音频。");
                    }
                    finally { Release(ref buffer); Release(ref sample); }
                    if ((flags & 2) != 0) break;
                }
                token.ThrowIfCancellationRequested();
            }
            return destination;
        }
        catch
        {
            if (created) { try { File.Delete(destination); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            throw;
        }
        finally
        {
            Release(ref current); Release(ref request); Release(ref reader);
            if (mf) MFShutdown();
            if (com) CoUninitialize();
        }
    }

    // Vtable positions verified against Windows SDK10.0.26100.0 mfobjects.h/mfreadwrite.h.
    // IMFAttributes: GetUINT32=7, GetGUID=10, SetUINT32=21, SetGUID=24.
    // IMFSourceReader: SetStreamSelection=4, GetCurrentMediaType=6, SetCurrentMediaType=7, ReadSample=9.
    // IMFSample inherits IMFAttributes: ConvertToContiguousBuffer=41; IMFMediaBuffer: Lock=3, Unlock=4.
    private static unsafe nint Vtable(nint instance, int slot) => (*(nint**)instance)[slot];
    private static unsafe int SetStreamSelection(nint reader, uint stream, int selected) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int, int>)Vtable(reader, 4))(reader, stream, selected);
    private static unsafe int SetCurrentType(nint reader, nint type) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Vtable(reader, 7))(reader, FirstAudioStream, 0, type);
    private static unsafe int GetCurrentType(nint reader, out nint type)
    {
        nint result = 0; int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(reader, 6))(reader, FirstAudioStream, &result);
        type = result; return hr;
    }
    private static unsafe nint CreateFloatType(int rate, int channels)
    {
        Check(MFCreateMediaType(out var type), "创建浮点媒体类型");
        try
        {
            SetGuid(type, MajorType, AudioType); SetGuid(type, Subtype, WaveAudioWriter.FloatSubformat);
            if (channels > 0) SetUInt(type, ChannelCount, (uint)channels);
            if (rate > 0) SetUInt(type, SampleRate, (uint)rate);
            if (rate > 0 && channels > 0)
            {
                SetUInt(type, BitsPerSample, 32); SetUInt(type, BlockAlign, (uint)channels * 4);
                SetUInt(type, ByteRate, checked((uint)(rate * channels * 4)));
            }
            return type;
        }
        catch { Release(ref type); throw; }
    }
    private static unsafe (int Rate, int Channels) ReadFormat(nint type)
    {
        if (GetGuid(type, Subtype) != WaveAudioWriter.FloatSubformat || GetUInt(type, BitsPerSample) != 32)
            throw new NotSupportedException("系统解码器没有返回 float32 PCM。");
        uint rate = GetUInt(type, SampleRate), channels = GetUInt(type, ChannelCount);
        if (rate is < 8000 or > 384000 || channels is < 1 or > 80 || GetUInt(type, BlockAlign) != channels * 4)
            throw new NotSupportedException("系统解码器返回了不支持的采样率、声道数或块对齐。");
        return ((int)rate, (int)channels);
    }
    private static unsafe void SetGuid(nint instance, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vtable(instance, 24))(instance, &key, &value), "设置媒体类型");
    private static unsafe Guid GetGuid(nint instance, Guid key)
    {
        Guid result; Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vtable(instance, 10))(instance, &key, &result), "读取媒体子类型"); return result;
    }
    private static unsafe void SetUInt(nint instance, Guid key, uint value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Vtable(instance, 21))(instance, &key, value), "设置音频格式");
    private static unsafe uint GetUInt(nint instance, Guid key)
    {
        uint result; Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Vtable(instance, 7))(instance, &key, &result), "读取音频格式"); return result;
    }
    private static unsafe void Release(ref nint instance)
    {
        nint value = instance; instance = 0;
        if (value != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vtable(value, 2))(value);
    }
    private static void Check(int result, string operation)
    {
        if (result < 0) throw new InvalidOperationException($"{operation}：HRESULT 0x{result:X8}", Marshal.GetExceptionForHR(result));
    }
    private const uint FirstAudioStream = 0xFFFFFFFD, AllStreams = 0xFFFFFFFE;
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid AudioType = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid ChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid ByteRate = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFShutdown();
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFCreateMediaType(out nint type);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromURL(string url, nint attributes, out nint reader);
}
