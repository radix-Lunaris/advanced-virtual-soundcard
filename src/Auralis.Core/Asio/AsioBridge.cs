using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace Auralis.Core.Asio;

public enum AsioNativeState { Disconnected, Ready, Running, Faulted }

public sealed record AsioBridgeStatus(int SampleRate, int CaptureChannels, int RenderChannels, int BufferFrames,
    bool EngineRunning, AsioNativeState NativeState, int NativeProcessId, bool NativeProcessAlive,
    long Callbacks, long ProcessedFrames, int CaptureQueuedFrames, int RenderQueuedFrames,
    long CaptureOverruns, long CaptureUnderruns, long RenderOverruns, long RenderUnderruns,
    int ErrorCode, string ErrorMessage);

/// <summary>Single application side of a versioned, full duplex float32 ASIO transport.</summary>
/// <remarks>One thread must own capture reads and one thread must own render writes. Dispose after the audio callbacks stop.</remarks>
public sealed unsafe class AsioBridge : IDisposable
{
    public const int MaximumChannels = 80;
    public const int CapacityFrames = 16384;
    public const string VirtualMappingName = @"Local\Auralis.VirtualAsio.v1";
    private const int HeaderBytes = 512;
    private const long PayloadSamples = (long)CapacityFrames * MaximumChannels;
    private const long MappingBytes = HeaderBytes + PayloadSamples * sizeof(float) * 2;
    private const int Magic = 0x53495241;
    public static IReadOnlyList<int> SupportedSampleRates { get; } = Array.AsReadOnly(new[] { 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000, 256000, 352800, 384000 });

    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _pointer;
    private bool _claimed;
    private bool _disposed;
    private readonly int _sampleRate, _captureChannels, _renderChannels;
    public string MappingName { get; }
    public int SampleRate => Read32(16);
    public int CaptureChannels => _captureChannels;
    public int RenderChannels => _renderChannels;
    public int BufferFrames => Read32(40);
    /// <summary>Native callback frame clock. Reading this property does not allocate or query processes.</summary>
    public long NativeProcessedFrames => Read64(200);
    public long NativeCallbackCount => Read64(192);
    public bool NativeRunning => Read32(48) == 2;
    public int CaptureQueuedFrames => Queued(64);
    public int RenderQueuedFrames => Queued(128);

    public static AsioBridge OpenVirtual(int sampleRate = 48000, int captureChannels = 6, int renderChannels = 6, int bufferFrames = 256)
    {
        if (bufferFrames is < 128 or > 4096 || (bufferFrames & (bufferFrames - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bufferFrames), "The virtual ASIO driver requires a power-of-two buffer between 128 and 4096 frames.");
        return Open(VirtualMappingName, sampleRate, captureChannels, renderChannels, bufferFrames);
    }

    public static AsioBridge Open(string mappingName, int sampleRate, int captureChannels, int renderChannels, int bufferFrames = 256)
        => new(mappingName, sampleRate, captureChannels, renderChannels, bufferFrames);

    private AsioBridge(string mappingName, int sampleRate, int captureChannels, int renderChannels, int bufferFrames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mappingName);
        if (!mappingName.StartsWith(@"Local\Auralis.", StringComparison.Ordinal) || mappingName.Length > 200)
            throw new ArgumentException("ASIO bridge names must start with Local\\Auralis. and have at most 200 characters.", nameof(mappingName));
        if (!SupportedSampleRates.Contains(sampleRate) || captureChannels is < 0 or > MaximumChannels || renderChannels is < 0 or > MaximumChannels || captureChannels + renderChannels == 0 || bufferFrames is < 32 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "ASIO supports the listed 32–384 kHz rates, 0–80 channels in each direction, and 32–8192 frames.");
        MappingName = mappingName;
        _sampleRate = sampleRate; _captureChannels = captureChannels; _renderChannels = renderChannels;
        _mapping = MemoryMappedFile.CreateOrOpen(mappingName, MappingBytes, MemoryMappedFileAccess.ReadWrite);
        try
        {
            _view = _mapping.CreateViewAccessor(0, MappingBytes, MemoryMappedFileAccess.ReadWrite);
            byte* pointer = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            _pointer = pointer + _view.PointerOffset;
            if (Compare32(0, 1, 0) == 0)
            {
                Write32(4, Magic); Write32(8, 1); Write32(12, HeaderBytes);
                Write32(16, sampleRate); Write32(20, captureChannels); Write32(24, renderChannels); Write32(28, CapacityFrames); Write32(40, bufferFrames);
                Write32(0, 2);
            }
            EnterGate();
            try
            {
                if (Read32(4) != Magic || Read32(8) != 1 || Read32(12) != HeaderBytes || Read32(28) != CapacityFrames)
                    throw new InvalidOperationException("The ASIO shared memory protocol is incompatible.");
                if (Read32(16) != sampleRate || Read32(20) != captureChannels || Read32(24) != renderChannels || Read32(40) != bufferFrames)
                {
                    if (IsProcessAlive(Read32(32)) || IsProcessAlive(Read32(36)))
                        throw new InvalidOperationException("DAW 正在使用另一种 ASIO 格式或 Buffer Size；请先在 DAW 释放该接口，再应用新设置。");
                    new Span<byte>(_pointer + 64, 128).Clear();
                    Write32(16, sampleRate); Write32(20, captureChannels); Write32(24, renderChannels); Write32(40, bufferFrames);
                    Write32(32, 0); Write32(36, 0); Write32(44, 0); Write32(48, 0); Write32(52, 0); Write32(56, 0);
                    new Span<byte>(_pointer + 256, 256).Clear();
                }
                if (IsProcessAlive(Read32(32))) throw new InvalidOperationException("Another application already owns this ASIO bridge.");
                Write32(32, Environment.ProcessId);
                _claimed = true;
                if (!IsProcessAlive(Read32(36))) { Write32(36, 0); Write32(48, 0); Write32(52, 0); Write32(56, 0); }
            }
            finally { Write32(0, 2); }
        }
        catch { Dispose(); throw; }
    }

    public void SetEngineRunning(bool running)
    {
        ThrowIfDisposed(); EnterGate();
        try
        {
            if (running && (Read32(16) != _sampleRate || Read32(20) != _captureChannels || Read32(24) != _renderChannels))
                throw new InvalidOperationException("The ASIO format changed. Disconnect both clients before reconnecting.");
            Write32(44, running ? 1 : 0); if (running) { Write32(56, 0); Write32(52, 0); new Span<byte>(_pointer + 256, 256).Clear(); }
        }
        finally { Write32(0, 2); }
    }

    public void RequestStop() { ThrowIfDisposed(); Write32(56, 1); Write32(44, 0); }

    /// <summary>Consumer-side discard before a new mixer run. Never call concurrently with capture reads.</summary>
    public void DiscardCaptureBacklog()
    {
        ThrowIfDisposed(); long write = Read64(64), read = Read64(72);
        ValidateCounters(write, read); Write64(72, write);
    }

    /// <summary>Requests the native render consumer to discard its own backlog on its next callback.</summary>
    public void RequestRenderBacklogDiscard() { ThrowIfDisposed(); Interlocked.Increment(ref *(int*)(_pointer + 60)); }

    public int ReadCapture(Span<float> interleaved, int frames)
    {
        ThrowIfDisposed(); ValidateBlock(interleaved.Length, frames, CaptureChannels);
        return ReadRing(64, (float*)(_pointer + HeaderBytes), CaptureChannels, interleaved, frames);
    }

    public int WriteRender(ReadOnlySpan<float> interleaved, int frames)
    {
        ThrowIfDisposed(); ValidateBlock(interleaved.Length, frames, RenderChannels);
        return WriteRing(128, (float*)(_pointer + HeaderBytes) + PayloadSamples, RenderChannels, interleaved, frames);
    }

    public AsioBridgeStatus GetStatus()
    {
        ThrowIfDisposed(); int pid = Read32(36); bool alive = IsProcessAlive(pid);
        int nativeState = Read32(48); int error = Read32(52);
        string message = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(_pointer + 256, 256)).Split('\0')[0];
        return new(SampleRate, CaptureChannels, RenderChannels, BufferFrames, Read32(44) != 0,
            error != 0 ? AsioNativeState.Faulted : alive ? (AsioNativeState)Math.Clamp(nativeState, 0, 3) : AsioNativeState.Disconnected,
            pid, alive, Read64(192), Read64(200), Queued(64), Queued(128), Read64(80), Read64(88), Read64(144), Read64(152), error, message);
    }

    private int Queued(int offset) => (int)Math.Clamp(Read64(offset) - Read64(offset + 8), 0, CapacityFrames);
    private static int ValidateCounters(long write, long read)
    {
        if (read < 0 || write < read || write > long.MaxValue - CapacityFrames || write - read > CapacityFrames)
            throw new InvalidOperationException("The ASIO shared memory ring counters are invalid. Disconnect both clients before reconnecting.");
        return (int)(write - read);
    }
    private int WriteRing(int counter, float* data, int channels, ReadOnlySpan<float> source, int frames)
    {
        if (channels == 0) return 0;
        long write = Read64(counter), read = Read64(counter + 8);
        int count = Math.Min(frames, CapacityFrames - ValidateCounters(write, read));
        for (int f = 0; f < count; f++)
        {
            var target = new Span<float>(data + ((write + f) % CapacityFrames) * channels, channels);
            var input = source.Slice(f * channels, channels);
            for (int c = 0; c < channels; c++) target[c] = float.IsFinite(input[c]) ? input[c] : 0;
        }
        Write64(counter, write + count);
        if (count < frames) Interlocked.Add(ref *(long*)(_pointer + counter + 16), frames - count);
        return count;
    }
    private int ReadRing(int counter, float* data, int channels, Span<float> target, int frames)
    {
        if (channels == 0) return 0;
        long write = Read64(counter), read = Read64(counter + 8);
        int count = Math.Min(frames, ValidateCounters(write, read));
        for (int f = 0; f < count; f++)
        {
            var source = new ReadOnlySpan<float>(data + ((read + f) % CapacityFrames) * channels, channels);
            var destination = target.Slice(f * channels, channels);
            for (int c = 0; c < channels; c++) destination[c] = float.IsFinite(source[c]) ? source[c] : 0;
        }
        target.Slice(count * channels, (frames - count) * channels).Clear();
        Write64(counter + 8, read + count);
        if (count < frames) Interlocked.Add(ref *(long*)(_pointer + counter + 24), frames - count);
        return count;
    }
    private static void ValidateBlock(int samples, int frames, int channels)
    {
        if (frames is < 0 or > CapacityFrames || (long)frames * channels > samples) throw new ArgumentOutOfRangeException(nameof(frames));
    }
    private void EnterGate()
    {
        long deadline = Environment.TickCount64 + 2000;
        while (Compare32(0, 1, 2) != 2)
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("The ASIO bridge initialization gate timed out.");
            Thread.Sleep(1);
        }
    }
    private int Read32(int offset) => Volatile.Read(ref *(int*)(_pointer + offset));
    private long Read64(int offset) => Interlocked.Read(ref *(long*)(_pointer + offset));
    private void Write32(int offset, int value) => Volatile.Write(ref *(int*)(_pointer + offset), value);
    private void Write64(int offset, long value) => Interlocked.Exchange(ref *(long*)(_pointer + offset), value);
    private int Compare32(int offset, int value, int compare) => Interlocked.CompareExchange(ref *(int*)(_pointer + offset), value, compare);
    private static bool IsProcessAlive(int id)
    {
        if (id <= 0) return false;
        try { using var process = Process.GetProcessById(id); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    public void Dispose()
    {
        if (_disposed) return;
        if (_pointer != null)
        {
            if (_claimed) { Compare32(32, 0, Environment.ProcessId); Write32(44, 0); }
            _view.SafeMemoryMappedViewHandle.ReleasePointer(); _pointer = null;
        }
        _view?.Dispose(); _mapping.Dispose(); _disposed = true;
    }
}
