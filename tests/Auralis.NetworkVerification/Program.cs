using System.Net;
using System.Net.Sockets;
using Auralis.Core.Network;
using Auralis.Core.Control;

int passed = 0, failed = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); }
void Near(float a, float b, float tolerance = .00004f) => Check(Math.Abs(a - b) < tolerance, $"Expected {a}, got {b}");
void Test(string name, Action body) { try { body(); Console.WriteLine("PASS " + name); passed++; } catch (Exception e) { Console.Error.WriteLine($"FAIL {name}: {e}"); failed++; } }
void Throws<T>(Action body) where T : Exception { try { body(); } catch (T) { return; } throw new Exception(typeof(T).Name + " expected"); }
int Port() { using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)socket.LocalEndPoint!).Port; }
void Wait(Func<bool> condition) { var end = DateTime.UtcNow.AddSeconds(3); while (!condition()) { if (DateTime.UtcNow > end) throw new TimeoutException(); Thread.Sleep(5); } }
VbanConfiguration ReceiveConfig(int port) => new() { Enabled = true, BindAddress = "127.0.0.1", Port = port, Receivers = [new() { Id = "rx", StreamName = "Test", SourceAddress = "127.0.0.1", TargetInputId = "in-1", JitterBufferMs = 10 }] };
byte[] Packet(uint sequence, int rate = 48000, int channels = 2, int bits = 16, bool floating = false)
{
    int frames = Math.Min(128, VbanPacket.MaximumFrames(channels, bits)); var data = new byte[1464]; var samples = Enumerable.Repeat(.25f, frames * channels).ToArray();
    int length = VbanPacket.Encode(data, "Test", samples, frames, channels, rate, bits, floating, sequence); return data[..length];
}
Test("Network transport is disabled by default", () => { var c = new VbanConfiguration(); c.Validate(); using var service = new VbanService(); service.Start(c); Check(!service.GetStatus().IsRunning, "Started implicitly"); });
Test("Address/name/count/mapping validation", () =>
{
    var c = ReceiveConfig(6980); c.Validate(["in-1"], ["out-1"]); c.Receivers[0].SourceAddress = "0.0.0.0"; Throws<InvalidDataException>(() => c.Validate());
    c = ReceiveConfig(6980); c.Receivers[0].StreamName = "中文"; Throws<InvalidDataException>(() => c.Validate());
    c = ReceiveConfig(6980); Throws<InvalidDataException>(() => c.Validate(["other"], []));
    c = ReceiveConfig(6980); c.Receivers = Enumerable.Range(0, 9).Select(i => new VbanReceiveStream { Id = i.ToString() }).ToList(); Throws<InvalidDataException>(() => c.Validate());
});
Test("Direct local audio feedback is rejected while distinct stream names remain valid", () =>
{
    var c = ReceiveConfig(6980); c.Senders = [new() { Id = "tx", StreamName = "Test", DestinationAddress = "127.0.0.1", DestinationPort = 6980, SourceBusId = "out-1" }];
    Throws<InvalidDataException>(() => c.Validate()); c.BindAddress = "0.0.0.0"; Throws<InvalidDataException>(() => c.Validate());
    c.Senders[0].StreamName = "Different"; c.Validate(["in-1"], ["out-1"]);
    c.Senders[0].StreamName = "Test"; c.Senders[0].DestinationPort = 6981; c.Validate();
    c.Senders[0].DestinationPort = 6980; c.BindAddress = c.Senders[0].DestinationAddress = c.Receivers[0].SourceAddress = "192.0.2.15"; Throws<InvalidDataException>(() => c.Validate());
    var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses).Select(address => address.Address).FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
    if (local is not null) { c.BindAddress = "0.0.0.0"; c.Senders[0].DestinationAddress = c.Receivers[0].SourceAddress = local.ToString(); Throws<InvalidDataException>(() => c.Validate()); }
});
Test("All professional formats roundtrip independently across eight channels", () =>
{
    foreach (int rate in new[] { 32000,44100,48000,64000,88200,96000,128000,176400,192000,256000,352800,384000 })
        foreach (int channels in new[] { 2,4,6,8 }) foreach (var format in new[] { (16,false),(24,false),(32,false),(32,true) })
        {
            int frames = Math.Min(83, VbanPacket.MaximumFrames(channels, format.Item1)); var samples = new float[frames * channels];
            for (int i = 0; i < samples.Length; i++) samples[i] = -.75f + (i % channels) * .125f;
            var packet = new byte[1464]; int bytes = VbanPacket.Encode(packet, "Test", samples, frames, channels, rate, format.Item1, format.Item2, uint.MaxValue);
            Check(bytes <= 1464 && VbanPacket.TryReadHeader(packet.AsSpan(0, bytes), out _), "Header invalid"); VbanPacket.TryReadHeader(packet.AsSpan(0, bytes), out var h);
            Check(h.SampleRate == rate && h.Channels == channels && h.Sequence == uint.MaxValue, "Metadata changed");
            var output = new float[samples.Length]; Check(VbanPacket.Decode(packet.AsSpan(0, bytes), h, 0, channels, output), "Decode failed");
            for (int i = 0; i < samples.Length; i++) Near(samples[i], output[i]);
        }
});
Test("Header fields and counter are packed little endian", () => { var p = Packet(0x12345678); Check(p[4] == 3 && p[5] == 127 && p[6] == 1 && p[7] == 1 && p[24] == 0x78 && p[27] == 0x12, "Unexpected protocol bytes"); });
Test("Packet limit splits high-rate eight-channel Float32 safely", () => { int frames = VbanPacket.MaximumFrames(8, 32); Check(frames == 44, "Wrong packet budget"); var p = Packet(0, 384000, 8, 32, true); Check(p.Length == 1436, "Unexpected datagram size"); Throws<ArgumentOutOfRangeException>(() => VbanPacket.Encode(new byte[1464], "Test", new float[45*8],45,8,384000,32,true,0)); });
Test("Malformed/compressed/non-audio packets are rejected", () => { var p = Packet(0); p[4] |= 0x20; Check(!VbanPacket.TryReadHeader(p, out _), "Non-audio accepted"); p = Packet(0); p[7] = 0x11; Check(!VbanPacket.TryReadHeader(p,out _), "Codec accepted"); Check(!VbanPacket.TryReadHeader(p[..20],out _), "Truncation accepted"); });
Test("Float headroom survives while NaN is sanitized", () => { var p = new byte[1464]; int bytes = VbanPacket.Encode(p,"Test",[3.25f,float.NaN],1,2,384000,32,true,1); VbanPacket.TryReadHeader(p.AsSpan(0,bytes),out var h); float[] s = new float[2]; VbanPacket.Decode(p.AsSpan(0,bytes),h,0,2,s); Near(3.25f,s[0]); Near(0,s[1]); });
Test("Source channel offset maps pairs and zero pads remaining channels", () => { var p = new byte[1464]; int bytes = VbanPacket.Encode(p,"Test",[.1f,.2f,.3f,.4f],1,4,48000,24,false,1); VbanPacket.TryReadHeader(p.AsSpan(0,bytes),out var h); float[] s = new float[8]; Check(VbanPacket.Decode(p.AsSpan(0,bytes),h,2,8,s),"Mapping failed"); Near(.3f,s[0]); Near(.4f,s[1]); for(int i=2;i<8;i++) Near(0,s[i]); });
Test("UDP receiver reorders packets and audio hook adds real samples", () =>
{
    int port=Port(); using var service=new VbanService(); service.Start(ReceiveConfig(port)); using var udp=new UdpClient();
    foreach(uint sequence in new uint[]{1,3,2,5,4,6,7,8}) udp.Send(Packet(sequence),new IPEndPoint(IPAddress.Loopback,port));
    Wait(()=>service.GetStatus().Streams[0].Packets==8); var before=service.GetStatus().Streams[0]; Check(before.ReorderedPackets>=2 && before.LostPackets==0,"Reorder statistics invalid");
    var output=Enumerable.Repeat(.125f,128).ToArray(); service.MixInput("in-1",output,64); foreach(float value in output) Near(.375f,value);
    service.StopAsync().GetAwaiter().GetResult(); Check(!service.GetStatus().IsRunning,"Stop failed");
});
Test("UDP source IP allowlist rejects another source", () =>
{
    int port=Port();var c=ReceiveConfig(port);c.Receivers[0].SourceAddress="127.0.0.2";using var service=new VbanService();service.Start(c);using var udp=new UdpClient();udp.Send(Packet(1),new IPEndPoint(IPAddress.Loopback,port));Wait(()=>service.GetStatus().UnmatchedPackets>0);Check(service.GetStatus().Streams[0].Packets==0,"Unlisted source accepted");
});
Test("UDP missing packets expire into silence and report loss", () =>
{
    int port=Port();using var service=new VbanService();service.Start(ReceiveConfig(port));using var udp=new UdpClient(); foreach(uint sequence in new uint[]{1,3,4,5})udp.Send(Packet(sequence),new IPEndPoint(IPAddress.Loopback,port));
    Wait(()=> { var status = service.GetStatus().Streams[0]; return status.LostPackets == 1 && status.BufferedFrames == 640; });
    Check(service.GetStatus().Streams[0].Frames == 512,"Missing packet time not preserved alongside received audio");
});
Test("A restarted audio sender can resynchronize its counter after bounded idle", () =>
{
    int port = Port(); using var service = new VbanService(); service.Start(ReceiveConfig(port)); using var udp = new UdpClient(); var target = new IPEndPoint(IPAddress.Loopback, port);
    udp.Send(Packet(40000), target); Wait(() => service.GetStatus().Streams[0].Packets == 1);
    udp.Send(Packet(0), target); Wait(() => service.GetStatus().Streams[0].RejectedPackets == 1);
    Thread.Sleep(1100); udp.Send(Packet(0), target); Wait(() => service.GetStatus().Streams[0].Packets == 2 && service.GetStatus().Streams[0].Frames == 256);
    Check(service.GetStatus().Streams[0].Frames == 256, "Restarted audio did not enter the receiver");
});
Test("UDP receive rejects a mismatched sample rate explicitly", () =>
{
    int port=Port();using var service=new VbanService();service.Start(ReceiveConfig(port));using var udp=new UdpClient();udp.Send(Packet(1,96000),new IPEndPoint(IPAddress.Loopback,port));Wait(()=>service.GetStatus().Streams[0].RejectedPackets>0);Check(service.GetStatus().Streams[0].Error?.Contains("96000")==true,"No format error");
});
Test("UDP sender emits actual 384 kHz eight-channel Float32 packets", () =>
{
    using var udp=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));udp.Client.ReceiveTimeout=3000;int target=((IPEndPoint)udp.Client.LocalEndPoint!).Port;int port=Port();
    var c=new VbanConfiguration{Enabled=true,BindAddress="127.0.0.1",Port=port,Senders=[new(){Id="tx",StreamName="Eight",SourceBusId="out-1",DestinationAddress="127.0.0.1",DestinationPort=target,Bits=32,Float32=true}]};
    using var service=new VbanService();service.Start(c,384000,8);service.SubmitBus("out-1",Enumerable.Repeat(.375f,88*8).ToArray(),88);IPEndPoint remote=new(IPAddress.Any,0);byte[] p=udp.Receive(ref remote);Check(VbanPacket.TryReadHeader(p,out var h),"Not VBAN");Check(h.SampleRate==384000&&h.Channels==8&&h.IsFloat&&h.Frames==44,"Wrong format");var output=new float[44*8];VbanPacket.Decode(p,h,0,8,output);foreach(float value in output)Near(.375f,value);
});
Test("UDP receiver preserves all eight independent Float32 channels at 384 kHz", () =>
{
    int port = Port(); using var service = new VbanService(); service.Start(ReceiveConfig(port), 384000, 8); using var udp = new UdpClient();
    int frames = VbanPacket.MaximumFrames(8, 32); var samples = new float[frames * 8];
    for (int frame = 0; frame < frames; frame++) for (int channel = 0; channel < 8; channel++) samples[frame * 8 + channel] = .05f * (channel + 1);
    var packet = new byte[1464];
    for (uint sequence = 0; sequence < 100; sequence++)
    {
        int length = VbanPacket.Encode(packet, "Test", samples, frames, 8, 384000, 32, true, sequence);
        udp.Send(packet.AsSpan(0, length), new IPEndPoint(IPAddress.Loopback, port));
    }
    Wait(() => { var received = service.GetStatus().Streams[0]; return received.Packets == 100 && received.Frames == 4400; }); var status = service.GetStatus().Streams[0];
    Check(status.LostPackets == 0 && status.BufferedFrames == 4400, "High-rate stream lost channel frames");
    var output = Enumerable.Repeat(.125f, 64 * 8).ToArray(); service.MixInput("in-1", output, 64);
    for (int frame = 0; frame < 64; frame++) for (int channel = 0; channel < 8; channel++) Near(.125f + .05f * (channel + 1), output[frame * 8 + channel]);
});
Test("Remote control is off by default and invalid allowlists are rejected", () =>
{
    var c = new VbanConfiguration(); Check(!c.Remote.TextEnabled && !c.Remote.MidiEnabled, "Remote enabled implicitly"); c.Remote.AllowedMacroIds = ["same", "same"]; Throws<InvalidDataException>(() => c.Validate());
    c.Remote.AllowedMacroIds = []; c.Remote.SourceAddress = "0.0.0.0"; Throws<InvalidDataException>(() => c.Validate());
});
Test("Actual UDP TEXT invokes only allowlisted macros and rejects duplicates", () =>
{
    int port = Port(); var c = new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port, Remote = new() { TextEnabled = true, AllowedMacroIds = ["scene-a"] } };
    using var service = new VbanService(); var calls = new System.Collections.Concurrent.ConcurrentQueue<VbanRemoteMacro>(); service.RemoteMacroReceived += calls.Enqueue; service.Start(c);
    service.SendRemoteMacroAsync("127.0.0.1", port, "Command1", "scene-a", .75f, 1).GetAwaiter().GetResult(); Wait(() => calls.Count == 1); Check(calls.TryPeek(out var first) && first.NormalizedValue == .75f, "Wrong control value");
    service.SendRemoteMacroAsync("127.0.0.1", port, "Command1", "scene-a", .1f, 1).GetAwaiter().GetResult();
    service.SendRemoteMacroAsync("127.0.0.1", port, "Command1", "unlisted", null, 2).GetAwaiter().GetResult();
    Wait(() => service.GetStatus().Remote!.RejectedPackets == 2); Check(calls.Count == 1, "Unauthorized or duplicate macro executed");
});
Test("Remote IP and message rate limits are enforced before dispatch", () =>
{
    int port = Port(); var c = new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port, Remote = new() { TextEnabled = true, AllowedMacroIds = ["scene"], MaximumMessagesPerSecond = 2, SourceAddress = "127.0.0.2" } };
    using (var service = new VbanService()) { service.Start(c); service.SendRemoteMacroAsync("127.0.0.1", port, "Command1", "scene", null, 1).GetAwaiter().GetResult(); Wait(() => service.GetStatus().Remote!.RejectedPackets == 1); Check(service.GetStatus().Remote!.TextCommands == 0, "Unlisted IP accepted"); }
    c.Remote.SourceAddress = "127.0.0.1"; using var receiver = new VbanService(); receiver.Start(c);
    for (uint sequence = 0; sequence < 3; sequence++) receiver.SendRemoteMacroAsync("127.0.0.1", port, "Command1", "scene", null, sequence).GetAwaiter().GetResult();
    Wait(() => receiver.GetStatus().Remote!.RejectedPackets == 1); Check(receiver.GetStatus().Remote!.TextCommands == 2, "Rate limit failed");
});
Test("Actual UDP SERIAL MIDI dispatches complete CC and note messages", () =>
{
    int port = Port(); var c = new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port, Remote = new() { MidiEnabled = true } };
    using var service = new VbanService(); var calls = new System.Collections.Concurrent.ConcurrentQueue<MidiMessage>(); service.RemoteMidiReceived += calls.Enqueue; service.Start(c);
    service.SendMidiAsync("127.0.0.1", port, "MIDI1", [new(MidiMessageKind.ControlChange, 3, 7, 100, 0), new(MidiMessageKind.NoteOn, 2, 42, 0, 0)], 0).GetAwaiter().GetResult();
    Wait(() => calls.Count == 2); Check(calls.TryDequeue(out var cc) && cc.Kind == MidiMessageKind.ControlChange && cc.Channel == 3 && cc.Number == 7 && cc.Value == 100, "CC changed");
    Check(calls.TryDequeue(out var note) && note.Kind == MidiMessageKind.NoteOff && note.Channel == 2 && note.Number == 42, "Velocity-zero NoteOff failed");
    using var udp = new UdpClient(); var malformed = VbanRemotePacket.EncodeMidi("MIDI1", [new(MidiMessageKind.NoteOn, 1, 0, 127, 0)], 1); malformed[28] = 0xF0; udp.Send(malformed, new IPEndPoint(IPAddress.Loopback, port)); Wait(() => service.GetStatus().Remote!.RejectedPackets == 1); Check(calls.IsEmpty, "SysEx accepted");
});
Test("Malformed remote JSON cannot execute commands", () =>
{
    int port = Port(); var c = new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port, Remote = new() { TextEnabled = true, AllowedMacroIds = ["ok"] } };
    using var service = new VbanService(); service.Start(c); using var udp = new UdpClient();
    var template = VbanRemotePacket.EncodeMacro("Command1", "ok", null, 0);
    foreach (string json in new[] { "{\"macroId\":\"ok\",\"shell\":\"launch\"}", "{\"macroId\":\"ok\",\"value\":2}", "{\"macroId\":\"ok\",\"macroId\":\"ok\"}", "[]" })
    { byte[] payload = System.Text.Encoding.UTF8.GetBytes(json); var packet = new byte[28 + payload.Length]; template.AsSpan(0,28).CopyTo(packet); payload.CopyTo(packet.AsSpan(28)); udp.Send(packet,new IPEndPoint(IPAddress.Loopback,port)); }
    Wait(() => service.GetStatus().Remote!.RejectedPackets == 4); Check(service.GetStatus().Remote!.TextCommands == 0, "Malformed command accepted");
});
Test("Stopping a session sends exactly one remote MIDI reset", () =>
{
    using var service = new VbanService(); int resets = 0; service.RemoteControlReset += () => Interlocked.Increment(ref resets);
    service.Start(new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = Port() });
    service.StopAsync().GetAwaiter().GetResult(); service.StopAsync().GetAwaiter().GetResult(); Check(resets == 1, "Remote reset missing or duplicated");
});
Test("Remote reset follows the final in-flight MIDI dispatch when stopping", () =>
{
    int port = Port(); using var service = new VbanService(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); int resets = 0;
    service.RemoteMidiReceived += _ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(3)); }; service.RemoteControlReset += () => Interlocked.Increment(ref resets);
    service.Start(new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port, Remote = new() { MidiEnabled = true } });
    service.SendMidiAsync("127.0.0.1", port, "MIDI1", [new(MidiMessageKind.NoteOn, 1, 42, 127, 0)], 0).GetAwaiter().GetResult();
    Check(entered.Wait(TimeSpan.FromSeconds(3)), "Dispatch did not begin");
    try
    {
        var stopping = service.StopAsync(); Check(resets == 0, "Reset overtook the in-flight MIDI dispatch");
        Throws<InvalidOperationException>(() => service.Start(new VbanConfiguration { Enabled = true, BindAddress = "127.0.0.1", Port = port }));
        var secondStop = service.StopAsync(); Check(!secondStop.IsCompleted, "Concurrent stop returned before the in-flight dispatch finished");
        release.Set(); Task.WhenAll(stopping, secondStop).GetAwaiter().GetResult();
    }
    finally { release.Set(); }
    Check(resets == 1, "Final reset missing or duplicated");
});
Test("Identical live network configuration retains queued audio and packet counters", () =>
{
    int port = Port(); var config = ReceiveConfig(port); using var service = new VbanService(); using var udp = new UdpClient();
    service.ApplyConfigurationAsync(config, 48000, 2).GetAwaiter().GetResult();
    udp.Send(Packet(1), new IPEndPoint(IPAddress.Loopback, port)); Wait(() => service.GetStatus().Streams[0].Packets == 1);
    service.ApplyConfigurationAsync(config.Clone(), 48000, 2).GetAwaiter().GetResult();
    Check(service.IsConfigurationCurrent(config, 48000, 2), "Current configuration was not recognized");
    Check(service.GetStatus().Streams[0].Packets == 1, "Unchanged settings unnecessarily reopened the transport");
});
Test("Running network settings reconnect on a new port and accept the new format", () =>
{
    int oldPort = Port(), nextPort = Port(); while (nextPort == oldPort) nextPort = Port();
    using var service = new VbanService(); using var udp = new UdpClient(); var original = ReceiveConfig(oldPort);
    service.ApplyConfigurationAsync(original, 48000, 2).GetAwaiter().GetResult();
    var next = ReceiveConfig(nextPort); service.ApplyConfigurationAsync(next, 384000, 8).GetAwaiter().GetResult();
    Check(!service.IsConfigurationCurrent(original, 48000, 2) && service.IsConfigurationCurrent(next, 384000, 8), "Live format was not changed");
    udp.Send(Packet(1, 384000, 8, 32, true), new IPEndPoint(IPAddress.Loopback, nextPort));
    Wait(() => service.GetStatus().Streams[0].Packets == 1);
    using var releasedOldPort = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    releasedOldPort.ExclusiveAddressUse = true; releasedOldPort.Bind(new IPEndPoint(IPAddress.Loopback, oldPort));
});
Test("A failed network port change restores the previous running receiver", () =>
{
    using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    occupied.ExclusiveAddressUse = true; occupied.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    int occupiedPort = ((IPEndPoint)occupied.LocalEndPoint!).Port; int workingPort = Port();
    var original = ReceiveConfig(workingPort); using var service = new VbanService(); using var udp = new UdpClient();
    service.ApplyConfigurationAsync(original, 48000, 2).GetAwaiter().GetResult();
    Throws<SocketException>(() => service.ApplyConfigurationAsync(ReceiveConfig(occupiedPort), 48000, 2).GetAwaiter().GetResult());
    Check(service.IsConfigurationCurrent(original, 48000, 2) && service.GetStatus().IsRunning, "Working network settings were not restored");
    udp.Send(Packet(1), new IPEndPoint(IPAddress.Loopback, workingPort));
    Wait(() => service.GetStatus().Streams[0].Packets == 1);
});
Test("Disabling the running transport releases its socket at any engine format", () =>
{
    int port = Port(); using var service = new VbanService();
    service.ApplyConfigurationAsync(ReceiveConfig(port), 48000, 2).GetAwaiter().GetResult();
    var disabled = new VbanConfiguration(); service.ApplyConfigurationAsync(disabled, 44100, 8).GetAwaiter().GetResult();
    Check(!service.GetStatus().IsRunning && service.IsConfigurationCurrent(disabled, 384000, 8), "Disabled transport remained active");
    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    socket.ExclusiveAddressUse = true; socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
});
Console.WriteLine($"Network verification: {passed} passed, {failed} failed");return failed==0?0:1;
