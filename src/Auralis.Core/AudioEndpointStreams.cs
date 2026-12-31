namespace Auralis.Core;

/// <summary>Engine-owned audio endpoint. Metadata refresh is performed by the owning control/worker thread.</summary>
internal interface IAudioEndpointStream : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    int BufferFrames { get; }
    double LatencyMs { get; }
    long Discontinuities { get; }
    /// <summary>True when a native format generation changed; queued samples and rate converters must be replaced.</summary>
    bool RefreshFormat();
    void Start();
    string GetDiagnostics();
    DeviceStreamStatus GetStatus(string stripId);
}

internal interface ICaptureEndpointStream : IAudioEndpointStream
{
    int Read(Span<float> samples, int maxFrames);
}

internal interface IRenderEndpointStream : IAudioEndpointStream
{
    int WritableFrames { get; }
    int Write(ReadOnlySpan<float> samples, int frames);
    void CheckProgress();
}

/// <summary>Adapts fixed-format WASAPI clients without modifying their COM ownership rules.</summary>
internal sealed class WasapiEndpointStream(WasapiStream stream) : ICaptureEndpointStream, IRenderEndpointStream
{
    public int SampleRate => stream.SampleRate;
    public int Channels => stream.Channels;
    public int BufferFrames => stream.BufferFrames;
    public double LatencyMs => stream.LatencyMs;
    public long Discontinuities => stream.Discontinuities;
    public int WritableFrames => stream.WritableFrames;
    public bool RefreshFormat() => false;
    public void Start() => stream.Start();
    public int Read(Span<float> samples, int maxFrames) => stream.Read(samples, maxFrames);
    public int Write(ReadOnlySpan<float> samples, int frames) => stream.Write(samples, frames);
    public void CheckProgress() => stream.CheckProgress();
    public string GetDiagnostics() => stream.GetDiagnostics();
    public DeviceStreamStatus GetStatus(string stripId) => stream.GetStatus(stripId);
    public void Dispose() => stream.Dispose();
}
