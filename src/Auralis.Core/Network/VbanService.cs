using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Auralis.Core.Control;

namespace Auralis.Core.Network;

/// <summary>Explicitly started VBAN transport. Audio hooks only touch bounded queues; socket I/O runs on workers.</summary>
public sealed class VbanService : IDisposable
{
    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _configurationChanges = new(1, 1);
    private Runtime? _runtime;
    private TaskCompletionSource? _stopCompletion;
    private string _message = "网络音频已关闭";
    private bool _disposed;
    /// <summary>Raised on the network worker. Consumers should enqueue work and return promptly.</summary>
    public event Action<VbanRemoteMacro>? RemoteMacroReceived;
    public event Action<MidiMessage>? RemoteMidiReceived;
    public event Action? RemoteControlReset;

    public bool IsConfigurationCurrent(VbanConfiguration configuration, int sampleRate, int channels)
    {
        var runtime = Volatile.Read(ref _runtime);
        if (!configuration.Enabled) return runtime is null;
        return runtime is not null && !runtime.Stop.IsCancellationRequested && runtime.SampleRate == sampleRate && runtime.Channels == channels &&
            System.Text.Json.JsonSerializer.Serialize(runtime.Configuration) == System.Text.Json.JsonSerializer.Serialize(configuration);
    }

    /// <summary>Control-thread live replacement. Network callbacks keep bounded, immutable session references while sockets reconnect.</summary>
    public async Task ApplyConfigurationAsync(VbanConfiguration configuration, int sampleRate, int channels)
    {
        ArgumentNullException.ThrowIfNull(configuration); configuration.Validate();
        var next = configuration.Clone();
        if (next.Enabled && (!VbanPacket.IsSupportedSampleRate(sampleRate) || channels is not (2 or 4 or 6 or 8)))
            throw new ArgumentException("VBAN 不支持所选采样率或声道数。");
        await _configurationChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsConfigurationCurrent(next, sampleRate, channels)) return;
            var old = Volatile.Read(ref _runtime);
            await StopAsync().ConfigureAwait(false);
            try { if (next.Enabled) Start(next, sampleRate, channels); }
            catch (Exception error)
            {
                if (old is not null)
                {
                    try { Start(old.Configuration, old.SampleRate, old.Channels); }
                    catch (Exception restoreError) { throw new AggregateException("网络配置应用失败，恢复原网络连接也失败。", error, restoreError); }
                }
                throw;
            }
        }
        finally { _configurationChanges.Release(); }
    }

    public async Task SendRemoteMacroAsync(string destinationAddress, int port, string streamName, string macroId, float? normalizedValue, uint sequence, CancellationToken cancellationToken = default)
        => await SendControlAsync(destinationAddress, port, VbanRemotePacket.EncodeMacro(streamName, macroId, normalizedValue, sequence), cancellationToken).ConfigureAwait(false);
    public async Task SendMidiAsync(string destinationAddress, int port, string streamName, IReadOnlyList<MidiMessage> messages, uint sequence, CancellationToken cancellationToken = default)
        => await SendControlAsync(destinationAddress, port, VbanRemotePacket.EncodeMidi(streamName, messages, sequence), cancellationToken).ConfigureAwait(false);
    private async Task SendControlAsync(string address, int port, byte[] packet, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); var ip = VbanConfiguration.CheckAddress(address, false);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.SendToAsync(packet, SocketFlags.None, new IPEndPoint(ip, port), cancellationToken).ConfigureAwait(false);
    }

    public void Start(VbanConfiguration configuration, int sampleRate = 48000, int channels = 2)
    {
        ArgumentNullException.ThrowIfNull(configuration); configuration.Validate();
        if (!VbanPacket.IsSupportedSampleRate(sampleRate) || channels is not (2 or 4 or 6 or 8)) throw new ArgumentException("VBAN 不支持所选采样率或声道数。");
        var config = configuration.Clone();
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopCompletion is not null) throw new InvalidOperationException("VBAN 正在停止，请等待当前会话结束后再启动。");
            if (_runtime is not null) throw new InvalidOperationException("VBAN 已运行，请先停止再修改网络设置。");
            if (!config.Enabled) { _message = "网络音频已关闭"; return; }
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.ReceiveBufferSize = 1024 * 1024; socket.SendBufferSize = 1024 * 1024;
                socket.Bind(new IPEndPoint(VbanConfiguration.CheckAddress(config.BindAddress, true), config.Port));
                var runtime = new Runtime(socket, config, sampleRate, channels);
                Volatile.Write(ref _runtime, runtime); _message = $"监听 {config.BindAddress}:{config.Port} · {sampleRate} Hz / {channels} ch";
                runtime.ReceiveTask = Task.Factory.StartNew(() => ReceiveLoop(runtime), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                runtime.SendTask = Task.Run(() => SendLoop(runtime));
            }
            catch { socket.Dispose(); throw; }
        }
    }

    public async Task StopAsync()
    {
        Runtime? runtime;
        Task? previousStop;
        lock (_lifecycle)
        {
            previousStop = _stopCompletion?.Task;
            runtime = _runtime; Volatile.Write(ref _runtime, null);
            if (runtime is not null)
            {
                _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                runtime.Stop.Cancel(); runtime.Socket.Dispose(); _message = "网络音频已停止";
            }
        }
        if (runtime is null) { if (previousStop is not null) await previousStop.ConfigureAwait(false); return; }
        try { await Task.WhenAll(runtime.ReceiveTask, runtime.SendTask).ConfigureAwait(false); }
        finally
        {
            NotifyRemoteReset(runtime); runtime.Stop.Dispose(); TaskCompletionSource? completion;
            lock (_lifecycle) { completion = _stopCompletion; _stopCompletion = null; }
            completion?.TrySetResult();
        }
    }

    /// <summary>Adds matching network streams to an interleaved input block. Called by one audio thread.</summary>
    public void MixInput(string inputId, Span<float> stereo, int frames)
    {
        var runtime = Volatile.Read(ref _runtime); if (runtime is null || runtime.Stop.IsCancellationRequested) return;
        if (frames < 0 || frames > stereo.Length / runtime.Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        foreach (var receiver in runtime.Receivers)
        {
            if (receiver.Config.TargetInputId != inputId) continue;
            if (!receiver.Primed)
            {
                if (receiver.Queue.Count < Math.Max(receiver.TargetFrames, frames + 2)) continue;
                receiver.Primed = true;
            }
            if (!receiver.Queue.ReadClockedAdd(stereo, frames, receiver.TargetFrames)) receiver.Primed = false;
        }
    }

    /// <summary>Queues a post-DSP bus for matching send streams. Called by one audio thread.</summary>
    public void SubmitBus(string busId, ReadOnlySpan<float> stereo, int frames)
    {
        var runtime = Volatile.Read(ref _runtime); if (runtime is null || runtime.Stop.IsCancellationRequested) return;
        if (frames < 0 || frames > stereo.Length / runtime.Channels) throw new ArgumentOutOfRangeException(nameof(frames));
        foreach (var sender in runtime.Senders) if (sender.Config.SourceBusId == busId) sender.Queue.Write(stereo, frames);
    }

    public VbanStatus GetStatus()
    {
        var runtime = Volatile.Read(ref _runtime);
        if (runtime is null) return new(false, _message, [], 0);
        var statuses = new List<VbanStreamStatus>();
        foreach (var receiver in runtime.Receivers)
            statuses.Add(new(receiver.Config.Id, receiver.Config.StreamName, true, Interlocked.Read(ref receiver.Packets), Interlocked.Read(ref receiver.Frames),
                Interlocked.Read(ref receiver.Lost), Interlocked.Read(ref receiver.Reordered), Interlocked.Read(ref receiver.Rejected),
                Interlocked.Read(ref receiver.Queue.Overruns), Interlocked.Read(ref receiver.Queue.Underruns), receiver.Queue.Count, receiver.Queue.Correction, receiver.Error));
        foreach (var sender in runtime.Senders)
            statuses.Add(new(sender.Config.Id, sender.Config.StreamName, false, Interlocked.Read(ref sender.Packets), Interlocked.Read(ref sender.Frames),
                0, 0, Interlocked.Read(ref sender.Errors), Interlocked.Read(ref sender.Queue.Overruns), 0, sender.Queue.Count, 0));
        return new(!runtime.Stop.IsCancellationRequested, runtime.Error ?? _message, statuses, Interlocked.Read(ref runtime.Unmatched), runtime.SampleRate, runtime.Channels, runtime.Remote.Status());
    }

    private void ReceiveLoop(Runtime runtime)
    {
        byte[] packet = new byte[65535];
        try
        {
            while (!runtime.Stop.IsCancellationRequested)
            {
                foreach (var receiver in runtime.Receivers) receiver.FlushExpired();
                if (!runtime.Socket.Poll(10000, SelectMode.SelectRead)) continue;
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int bytes = runtime.Socket.ReceiveFrom(packet, ref remote);
                if (remote is not IPEndPoint source) { Interlocked.Increment(ref runtime.Unmatched); continue; }
                if (!VbanPacket.TryReadHeader(packet.AsSpan(0, bytes), out var header))
                {
                    if (runtime.Remote.Process(packet.AsSpan(0, bytes), source.Address, out var command, out var messages))
                    {
                        try
                        {
                            if (command is not null) RemoteMacroReceived?.Invoke(command);
                            foreach (var message in messages) RemoteMidiReceived?.Invoke(message);
                        }
                        catch (Exception error) { runtime.Remote.Error = $"远程控制失败：{error.Message}"; }
                    }
                    else Interlocked.Increment(ref runtime.Unmatched);
                    continue;
                }
                bool matched = false;
                foreach (var receiver in runtime.Receivers)
                {
                    if (!receiver.Source.Equals(source.Address) || receiver.Config.StreamName != header.StreamName) continue;
                    matched = true; receiver.Accept(packet.AsSpan(0, bytes), header);
                }
                if (!matched) Interlocked.Increment(ref runtime.Unmatched);
            }
        }
        catch (Exception error) when (runtime.Stop.IsCancellationRequested && error is SocketException or ObjectDisposedException) { }
        catch (Exception error) { runtime.Error = $"VBAN 接收失败：{error.Message}"; runtime.Stop.Cancel(); }
        finally { NotifyRemoteReset(runtime); }
    }

    private void NotifyRemoteReset(Runtime runtime)
    {
        if (Interlocked.Exchange(ref runtime.RemoteReset, 1) != 0) return;
        try { RemoteControlReset?.Invoke(); } catch (Exception error) { runtime.Remote.Error = $"远程控制复位失败：{error.Message}"; }
    }

    private static async Task SendLoop(Runtime runtime)
    {
        byte[] packet = new byte[VbanPacket.MaximumPacketSize]; float[] stereo = new float[256 * runtime.Channels];
        try
        {
            while (!runtime.Stop.IsCancellationRequested)
            {
                foreach (var sender in runtime.Senders)
                {
                    for (int pass = 0; pass < 128 && sender.Queue.Count >= sender.PacketFrames; pass++)
                    {
                        sender.Queue.Read(stereo, sender.PacketFrames);
                        int bytes = VbanPacket.Encode(packet, sender.Config.StreamName, stereo, sender.PacketFrames, runtime.Channels, runtime.SampleRate, sender.Config.Bits, sender.Config.Float32, sender.Sequence++);
                        try
                        {
                            await runtime.Socket.SendToAsync(packet.AsMemory(0, bytes), SocketFlags.None, sender.Destination, runtime.Stop.Token).ConfigureAwait(false);
                            Interlocked.Increment(ref sender.Packets); Interlocked.Add(ref sender.Frames, sender.PacketFrames);
                        }
                        catch (SocketException error)
                        {
                            Interlocked.Increment(ref sender.Errors); runtime.Error = $"VBAN 发送失败：{error.Message}";
                        }
                    }
                }
                await Task.Delay(1, runtime.Stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (runtime.Stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (runtime.Stop.IsCancellationRequested) { }
        catch (Exception error) { runtime.Error = $"VBAN 发送失败：{error.Message}"; runtime.Stop.Cancel(); }
    }

    public void Dispose()
    {
        lock (_lifecycle) { if (_disposed) return; _disposed = true; }
        StopAsync().GetAwaiter().GetResult();
    }

    private sealed class Runtime(Socket socket, VbanConfiguration config, int sampleRate, int channels)
    {
        public VbanConfiguration Configuration { get; } = config;
        public Socket Socket { get; } = socket;
        public CancellationTokenSource Stop { get; } = new();
        public int SampleRate { get; } = sampleRate;
        public int Channels { get; } = channels;
        public Receiver[] Receivers { get; } = config.Receivers.Where(stream => stream.Enabled).Select(stream => new Receiver(stream, sampleRate, channels)).ToArray();
        public Sender[] Senders { get; } = config.Senders.Where(stream => stream.Enabled).Select(stream => new Sender(stream, sampleRate, channels)).ToArray();
        public VbanRemoteReceiver Remote { get; } = new(config.Remote);
        public Task ReceiveTask { get; set; } = Task.CompletedTask;
        public Task SendTask { get; set; } = Task.CompletedTask;
        public string? Error;
        public long Unmatched;
        public int RemoteReset;
    }
    private sealed class Sender(VbanSendStream config, int sampleRate, int channels)
    {
        public VbanSendStream Config { get; } = config;
        public IPEndPoint Destination { get; } = new(IPAddress.Parse(config.DestinationAddress), config.DestinationPort);
        public VbanAudioQueue Queue { get; } = new(channels, sampleRate / 2);
        public int PacketFrames { get; } = Math.Min(128, VbanPacket.MaximumFrames(channels, config.Bits));
        public uint Sequence;
        public long Packets, Frames, Errors;
    }
    private sealed class Receiver(VbanReceiveStream config, int sampleRate, int channels)
    {
        private sealed class Slot { public uint Sequence; public int Frames; public readonly float[] Samples = new float[2048]; public bool Present; }
        private readonly Slot[] _slots = Enumerable.Range(0, 32).Select(_ => new Slot()).ToArray();
        private readonly float[] _decode = new float[256 * channels];
        private readonly float[] _silence = new float[256 * channels];
        private uint _expected;
        private bool _received;
        private long _lastProgress = Stopwatch.GetTimestamp();
        private int _lastPacketFrames = 128;
        public VbanReceiveStream Config { get; } = config;
        public IPAddress Source { get; } = IPAddress.Parse(config.SourceAddress);
        public VbanAudioQueue Queue { get; } = new(channels, sampleRate * (config.JitterBufferMs + 250) / 1000);
        public int TargetFrames { get; } = config.JitterBufferMs * sampleRate / 1000;
        public bool Primed; // audio-consumer owned
        public long Packets, Frames, Lost, Reordered, Rejected;
        public string? Error;

        public void Accept(ReadOnlySpan<byte> packet, VbanPacketHeader header)
        {
            if (header.SampleRate != sampleRate) { Error = $"收到 {header.SampleRate} Hz，当前引擎为 {sampleRate} Hz；请统一两端采样率。"; Interlocked.Increment(ref Rejected); return; }
            if (!VbanPacket.Decode(packet, header, Config.ChannelOffset, channels, _decode)) { Interlocked.Increment(ref Rejected); return; }
            Error = null;
            if (!_received) { _expected = header.Sequence; _received = true; }
            int distance = unchecked((int)(header.Sequence - _expected));
            if (distance < 0)
            {
                if (Stopwatch.GetElapsedTime(_lastProgress).TotalMilliseconds < Math.Max(1000, Config.JitterBufferMs * 4)) { Interlocked.Increment(ref Rejected); return; }
                // A restarted sender begins its packet counter again. Resync only after sustained lack of accepted audio.
                foreach (var pendingSlot in _slots) pendingSlot.Present = false;
                _expected = header.Sequence; distance = 0;
            }
            if (distance >= _slots.Length)
            {
                int pending = _slots.Count(slot => slot.Present);
                Interlocked.Add(ref Lost, Math.Max(0, distance - pending));
                foreach (var pendingSlot in _slots) pendingSlot.Present = false;
                _expected = header.Sequence;
            }
            else if (distance > 0) Interlocked.Increment(ref Reordered);
            var slot = _slots[header.Sequence & 31];
            if (slot.Present) { Interlocked.Increment(ref Rejected); return; }
            slot.Sequence = header.Sequence; slot.Frames = header.Frames; _decode.AsSpan(0, header.Frames * channels).CopyTo(slot.Samples); slot.Present = true;
            Interlocked.Increment(ref Packets); FlushContiguous();
        }
        private void FlushContiguous()
        {
            while (_slots[_expected & 31] is { Present: true } slot && slot.Sequence == _expected)
            {
                Queue.Write(slot.Samples, slot.Frames); Interlocked.Add(ref Frames, slot.Frames); _lastPacketFrames = slot.Frames;
                slot.Present = false; _expected++; _lastProgress = Stopwatch.GetTimestamp();
            }
        }
        public void FlushExpired()
        {
            if (!_received || Stopwatch.GetElapsedTime(_lastProgress).TotalMilliseconds < Math.Clamp(Config.JitterBufferMs / 2, 10, 50)) return;
            uint nearest = 0; int distance = int.MaxValue;
            foreach (var slot in _slots)
            {
                int candidate = unchecked((int)(slot.Sequence - _expected));
                if (slot.Present && candidate >= 0 && candidate < distance) { distance = candidate; nearest = slot.Sequence; }
            }
            if (distance == int.MaxValue) return;
            // Preserve the missing packet's time with silence rather than stretching following audio.
            for (int missing = 0; missing < distance; missing++) Queue.Write(_silence, _lastPacketFrames);
            Interlocked.Add(ref Lost, distance); _expected = nearest; FlushContiguous();
        }
    }
}
