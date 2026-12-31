using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Auralis.Core.Network;

public sealed class VbanConfiguration
{
    public bool Enabled { get; set; }
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 6980;
    public List<VbanReceiveStream> Receivers { get; set; } = [];
    public List<VbanSendStream> Senders { get; set; } = [];
    public VbanRemoteConfiguration Remote { get; set; } = new();
    public VbanConfiguration Clone() => JsonSerializer.Deserialize<VbanConfiguration>(JsonSerializer.Serialize(this))!;

    public void Validate(IEnumerable<string>? inputIds = null, IEnumerable<string>? outputIds = null)
    {
        var bind = CheckAddress(BindAddress, true);
        if (Port is < 1 or > 65535) throw new InvalidDataException("VBAN 监听端口必须为 1–65535。");
        if (Receivers is null || Senders is null || Receivers.Count > 8 || Senders.Count > 8)
            throw new InvalidDataException("VBAN 最多支持 8 条接收和 8 条发送流。");
        var inputs = inputIds?.ToHashSet(StringComparer.Ordinal);
        var outputs = outputIds?.ToHashSet(StringComparer.Ordinal);
        if (Remote is null) throw new InvalidDataException("VBAN 远程配置不可为空。");
        Remote.Validate();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stream in Receivers)
        {
            if (stream is null || string.IsNullOrWhiteSpace(stream.Id) || !ids.Add(stream.Id)) throw new InvalidDataException("VBAN 接收流 ID 必须唯一且非空。");
            CheckName(stream.StreamName); CheckAddress(stream.SourceAddress, false);
            if (stream.ChannelOffset is < 0 or > 7 || stream.JitterBufferMs is < 10 or > 500)
                throw new InvalidDataException("VBAN 起始声道索引必须为 0–7，抖动缓冲必须为 10–500 ms。");
            if (string.IsNullOrWhiteSpace(stream.TargetInputId) || inputs is not null && !inputs.Contains(stream.TargetInputId))
                throw new InvalidDataException("VBAN 接收流必须指向现有输入。");
        }
        ids.Clear();
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        HashSet<IPAddress>? localAddresses = null;
        foreach (var stream in Senders)
        {
            if (stream is null || string.IsNullOrWhiteSpace(stream.Id) || !ids.Add(stream.Id)) throw new InvalidDataException("VBAN 发送流 ID 必须唯一且非空。");
            CheckName(stream.StreamName); var destination = CheckAddress(stream.DestinationAddress, false);
            if (stream.DestinationPort is < 1 or > 65535 || stream.Bits is not (16 or 24 or 32) || stream.Float32 && stream.Bits != 32)
                throw new InvalidDataException("VBAN 发送端口必须为 1–65535，格式必须为 PCM16/24/32 或 Float32。");
            if (string.IsNullOrWhiteSpace(stream.SourceBusId) || outputs is not null && !outputs.Contains(stream.SourceBusId))
                throw new InvalidDataException("VBAN 发送流必须来自现有输出总线。");
            if (stream.Enabled && !destinations.Add($"{destination}:{stream.DestinationPort}/{stream.StreamName}"))
                throw new InvalidDataException("同一目标的 VBAN 流名称不可重复。");
            if (stream.Enabled && stream.DestinationPort == Port)
            {
                bool matchingSource = Receivers.Any(receiver => receiver.Enabled && receiver.StreamName == stream.StreamName &&
                    (IPAddress.Parse(receiver.SourceAddress).Equals(destination) || IPAddress.IsLoopback(destination) && IPAddress.IsLoopback(IPAddress.Parse(receiver.SourceAddress))));
                if (matchingSource)
                {
                    bool localEndpoint = bind.Equals(destination);
                    if (bind.Equals(IPAddress.Any))
                    {
                        if (IPAddress.IsLoopback(destination)) localEndpoint = true;
                        else
                        {
                            localAddresses ??= NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses).Select(address => address.Address).Where(address => address.AddressFamily == AddressFamily.InterNetwork).ToHashSet();
                            localEndpoint = localAddresses.Contains(destination);
                        }
                    }
                    if (localEndpoint) throw new InvalidDataException("发送与接收指向本机同一端口和流名称，可能形成直接反馈；请使用不同流名称或目标端口。");
                }
            }
        }
    }

    internal static IPAddress CheckAddress(string address, bool allowAny)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.Equals(IPAddress.Broadcast) || (!allowAny && ip.Equals(IPAddress.Any)) || ip.GetAddressBytes()[0] >= 224)
            throw new InvalidDataException("VBAN 需要有效的 IPv4 单播地址；接收源必须指定明确 IP。");
        return ip;
    }

    internal static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 16 || name.Any(character => character is < ' ' or > '~'))
            throw new InvalidDataException("VBAN 流名称必须为 1–16 个可打印 ASCII 字符。");
    }
}

public sealed class VbanReceiveStream
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public string StreamName { get; set; } = "Auralis";
    public string SourceAddress { get; set; } = "127.0.0.1";
    public string TargetInputId { get; set; } = "in-1";
    public int ChannelOffset { get; set; }
    public int JitterBufferMs { get; set; } = 30;
}

public sealed class VbanSendStream
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public string StreamName { get; set; } = "Auralis-Out";
    public string DestinationAddress { get; set; } = "127.0.0.1";
    public int DestinationPort { get; set; } = 6980;
    public string SourceBusId { get; set; } = "out-1";
    public int Bits { get; set; } = 16;
    public bool Float32 { get; set; }
}

/// <summary>Local-network control is opt-in and limited to one explicit source and configured macro IDs.</summary>
public sealed class VbanRemoteConfiguration
{
    public bool TextEnabled { get; set; }
    public bool MidiEnabled { get; set; }
    public string SourceAddress { get; set; } = "127.0.0.1";
    public string TextStreamName { get; set; } = "Command1";
    public string MidiStreamName { get; set; } = "MIDI1";
    public List<string> AllowedMacroIds { get; set; } = [];
    public int MaximumMessagesPerSecond { get; set; } = 100;
    public void Validate()
    {
        VbanConfiguration.CheckAddress(SourceAddress, false);
        VbanConfiguration.CheckName(TextStreamName); VbanConfiguration.CheckName(MidiStreamName);
        if (MaximumMessagesPerSecond is < 1 or > 1000) throw new InvalidDataException("远程控制速率必须为 1–1000 消息/秒。");
        if (AllowedMacroIds is null || AllowedMacroIds.Count > 128 || AllowedMacroIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128) || AllowedMacroIds.Distinct(StringComparer.Ordinal).Count() != AllowedMacroIds.Count)
            throw new InvalidDataException("远程宏白名单必须包含最多 128 个唯一、有效的宏 ID。");
    }
}

public sealed record VbanRemoteMacro(string MacroId, float? NormalizedValue);
public sealed record VbanRemoteStatus(long TextCommands, long MidiMessages, long RejectedPackets, string? Error = null);

public sealed record VbanStreamStatus(string Id, string Name, bool IsReceiver, long Packets, long Frames,
    long LostPackets, long ReorderedPackets, long RejectedPackets, long QueueOverruns, long Underruns, int BufferedFrames, double DriftCorrection, string? Error = null);
public sealed record VbanStatus(bool IsRunning, string Message, IReadOnlyList<VbanStreamStatus> Streams, long UnmatchedPackets, int SampleRate = 48000, int Channels = 2, VbanRemoteStatus? Remote = null);
