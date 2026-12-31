using Auralis.Core;
using System.Text.Json;

internal static class OutputBusPolicyScenarios
{
    internal static void Run(Action<string, Action> test)
    {
        test("Policy: A1 resolves its explicit hardware endpoint", () =>
        {
            var config = Configuration();
            Equal("hardware-1", Resolve(config, Devices())["out-1"]);
        });
        test("Policy: A default alias resolves only the actual default hardware endpoint", () =>
        {
            var config = Configuration(); config.Outputs[0].DeviceId = "default";
            Equal("hardware-1", Resolve(config, Devices().Reverse().ToArray())["out-1"]);
        });
        test("Policy: A cannot target an Auralis virtual render endpoint", () =>
        {
            var config = Configuration(); config.Outputs[0].DeviceId = "bus-render-1";
            Reject(() => Resolve(config, Devices()));
        });
        test("Policy: an A default alias cannot silently select a virtual endpoint", () =>
        {
            var config = Configuration(); config.Outputs[0].DeviceId = "default";
            var devices = Devices().Select(device => device with { IsDefault = device.Id == "bus-render-1" }).ToArray();
            Reject(() => Resolve(config, devices));
        });
        test("Policy: missing and capture-only A endpoint IDs do not fall back", () =>
        {
            var config = Configuration();
            foreach (string id in new[] { "missing", "bus-capture-1" }) { config.Outputs[0].DeviceId = id; Reject(() => Resolve(config, Devices())); }
        });
        test("Policy: A internal and external buses open no WASAPI endpoint", () =>
        {
            var config = Configuration(2); config.Outputs[0].DeviceId = null; config.Outputs[1].DeviceId = "external";
            if (Resolve(config, []).Count != 0) throw new Exception("Software buses opened a render endpoint.");
        });
        test("Policy: two A aliases cannot open the same physical endpoint", () =>
        {
            var config = Configuration(2); config.Outputs[0].DeviceId = "default"; config.Outputs[1].DeviceId = "hardware-1";
            Reject(() => Resolve(config, Devices()));
        });
        test("Policy: unbound B1 resolves its public capture endpoint without any public render", () =>
        {
            var config = WithB(1); Equal("bus-capture-1", Resolve(config, CurrentDevices())["out-2"]);
        });
        test("Policy: B2 automatically resolves Bus02 independently of bus position and device order", () =>
        {
            var config = WithB(2); config.Outputs.Reverse();
            Equal("bus-capture-2", Resolve(config, CurrentDevices().Reverse().ToArray())["out-2"]);
        });
        test("Policy: an explicit B capture endpoint must match its exact number", () =>
        {
            var config = WithB(2); config.Outputs[1].DeviceId = "bus-capture-2";
            Equal("bus-capture-2", Resolve(config, CurrentDevices())["out-2"]);
            config.Outputs[1].DeviceId = "bus-capture-1"; Reject(() => Resolve(config, CurrentDevices()));
        });
        test("Policy: B rejects default and visible physical targets", () =>
        {
            var config = WithB(1);
            foreach (string id in new[] { "default", "hardware-1" })
            { config.Outputs[1].DeviceId = id; Reject(() => Resolve(config, Devices())); }
        });
        test("Policy: a visible legacy render ID aliases only to its matching Bus capture", () =>
        {
            var config = WithB(2); config.Outputs[1].DeviceId = "bus-render-2";
            Equal("bus-capture-2", Resolve(config, Devices())["out-2"]);
            config.Outputs[1].DeviceId = "bus-render-1"; Reject(() => Resolve(config, Devices()));
        });
        test("Policy: an invisible saved render ID aliases by its exact persisted B address", () =>
        {
            var config = WithB(2); config.Outputs[1].DeviceId = "obsolete-render-endpoint";
            Equal("bus-capture-2", Resolve(config, CurrentDevices())["out-2"]);
        });
        test("Policy: stale ID recovery never matches B1 to Bus10 or B10 to Bus1", () =>
        {
            var config = WithB(1); config.Outputs[1].DeviceId = "obsolete-render-endpoint";
            var onlyTen = CurrentDevices().Where(device => !TryBus(device, 1)).Append(BusCapture(10)).ToArray();
            Reject(() => Resolve(config, onlyTen));
            OutputBusAddressing.AssignAddress(config, config.Outputs[1], "B10"); config.Outputs[1].DeviceId = "obsolete-ten";
            Reject(() => Resolve(config, CurrentDevices()));
            Equal("bus-capture-10", Resolve(config, onlyTen)["out-2"]);
        });
        test("Policy: legacy English and concise Chinese Bus aliases retain exact role and number", () =>
        {
            var config = WithB(10);
            foreach (string name in new[] { "Auralis Bus 10", "虚拟总线 10", "录音 (虚拟总线 10)", "SinkDescription Sample (Auralis Bus 10)" })
                Equal("bus-capture-10", Resolve(config, CurrentDevices().Append(BusCapture(10) with { Name = name }).ToArray())["out-2"]);
        });
        test("Policy: duplicate automatic capture aliases are rejected instead of choosing enumeration order", () =>
        {
            var config = WithB(1);
            var duplicate = CurrentDevices().Append(BusCapture(1) with { Id = "duplicate-capture-1" }).ToArray();
            Reject(() => Resolve(config, duplicate));
            config.Outputs[1].DeviceId = "obsolete-render-endpoint"; Reject(() => Resolve(config, duplicate));
        });
        test("Policy: a pinned capture ID disambiguates duplicate numbered aliases", () =>
        {
            var config = WithB(1); config.Outputs[1].DeviceId = "duplicate-capture-1";
            var duplicate = CurrentDevices().Append(BusCapture(1) with { Id = "duplicate-capture-1" }).ToArray();
            Equal("duplicate-capture-1", Resolve(config, duplicate)["out-2"]);
        });
        test("Policy: UI alias resolution returns the current capture without mutating the saved profile", () =>
        {
            var config = WithB(2); var bus = config.Outputs[1]; bus.DeviceId = "obsolete-render-endpoint";
            string before = JsonSerializer.Serialize(config);
            if (!OutputBusRouting.TryResolveVirtualBusEndpoint(config, bus, CurrentDevices(), out var device, out var reason)) throw new Exception(reason);
            Equal("bus-capture-2", device?.Id); Null(reason);
            Equal(before, JsonSerializer.Serialize(config));
        });
        test("Policy: UI alias failure returns a readable reason without selecting another numbered bus", () =>
        {
            var config = WithB(10); var bus = config.Outputs[1];
            if (OutputBusRouting.TryResolveVirtualBusEndpoint(config, bus, CurrentDevices(), out var device, out var reason)) throw new Exception("An unavailable B10 silently resolved to another destination.");
            Null(device);
            if (string.IsNullOrWhiteSpace(reason) || !reason.Contains("B10", StringComparison.Ordinal)) throw new Exception("Missing capture status omitted the exact B address.");
        });
        test("Policy: UI automatic capture selection leaves a null saved binding unchanged", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1];
            string before = JsonSerializer.Serialize(config);
            if (!OutputBusRouting.TryResolveVirtualBusEndpoint(config, bus, CurrentDevices(), out var device, out var reason)) throw new Exception(reason);
            Equal("bus-capture-1", device?.Id); Null(reason); Null(bus.DeviceId);
            Equal(before, JsonSerializer.Serialize(config));
        });
        test("Policy: UI foreign or external targets return a reason and cannot mutate a profile", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1];
            foreach (string target in new[] { "hardware-1", "bus-capture-2", "input-render-1", "external" })
            {
                bus.DeviceId = target; string before = JsonSerializer.Serialize(config);
                if (OutputBusRouting.TryResolveVirtualBusEndpoint(config, bus, CurrentDevices(), out var device, out var reason)) throw new Exception($"UI accepted the incompatible target {target}.");
                Null(device); if (string.IsNullOrWhiteSpace(reason)) throw new Exception("UI alias rejection omitted the reason.");
                Equal(before, JsonSerializer.Serialize(config));
            }
        });
        test("Policy: UI ambiguous automatic capture selection reports the conflict without mutation", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1];
            var duplicate = CurrentDevices().Append(BusCapture(1) with { Id = "duplicate-capture-1" }).ToArray();
            string before = JsonSerializer.Serialize(config);
            if (OutputBusRouting.TryResolveVirtualBusEndpoint(config, bus, duplicate, out var device, out var reason)) throw new Exception("UI picked an arbitrary duplicate capture.");
            Null(device); if (string.IsNullOrWhiteSpace(reason)) throw new Exception("Ambiguous alias omitted its reason.");
            Equal(before, JsonSerializer.Serialize(config));
        });
        test("Policy: an external B software link opens no Windows endpoint and may use software or external clock", () =>
        {
            var config = WithB(1); config.Outputs[0].DeviceId = null; config.Outputs[1].DeviceId = "external";
            var resolved = Resolve(config, []);
            if (resolved.Count != 0) throw new Exception("An external B software link resolved a Windows endpoint.");
            var software = OutputBusRouting.SelectMasterClock(config, resolved);
            Null(software.BusId); if (!software.IsFallback || !software.Description.Contains("A1", StringComparison.Ordinal)) throw new Exception("Software clock fallback was not described.");
            var external = OutputBusRouting.SelectMasterClock(config, resolved, externalClockActive: true);
            Null(external.BusId); if (external.IsFallback || string.IsNullOrWhiteSpace(external.Description)) throw new Exception("Active external clock was not selected explicitly.");
        });
        test("Policy: B rejects the Input role even when its number and virtual classification match", () =>
        {
            var config = WithB(1); config.Outputs[1].DeviceId = "input-render-1";
            Reject(() => Resolve(config, Devices()));
        });
        test("Policy: a legacy B exclusive flag cannot block the private bridge transport", () =>
        {
            var config = WithB(1); config.Outputs[1].Exclusive = true;
            Equal("bus-capture-1", Resolve(config, CurrentDevices())["out-2"]);
        });
        test("Policy: B requires its exact numbered public recording endpoint", () =>
        {
            var config = WithB(1); Reject(() => Resolve(config, Devices().Where(device => device.Id != "bus-capture-1").ToArray()));
        });
        test("Policy: a legacy public Bus render alone cannot satisfy a B output", () =>
        {
            var config = WithB(1); config.Outputs[1].DeviceId = "bus-render-1";
            Reject(() => Resolve(config, Devices().Where(device => device.Id != "bus-capture-1").ToArray()));
        });
        test("Policy: B does not accept an Input capture instead of its Bus capture", () =>
        {
            var config = WithB(1);
            var devices = Devices().Where(device => device.Id != "bus-capture-1").ToArray();
            Reject(() => Resolve(config, devices));
        });
        test("Policy: A1 is master by stable ID even after outputs are reordered", () =>
        {
            var config = Configuration(2); config.Outputs.Reverse(); var resolved = Resolve(config, Devices());
            Equal("out-1", OutputBusRouting.GetMasterOutputId(config, resolved));
            var selection = OutputBusRouting.SelectMasterClock(config, resolved);
            if (selection.IsFallback || string.IsNullOrWhiteSpace(selection.Description)) throw new Exception("A1 selection was not identified as the normal clock.");
        });
        test("Policy: a preceding B sink cannot replace A1 as the WASAPI master", () =>
        {
            var config = WithB(1); config.Outputs.Reverse(); var resolved = Resolve(config, Devices());
            Equal("out-1", OutputBusRouting.GetMasterOutputId(config, resolved));
        });
        test("Policy: an absent A1 falls back to the next hardware bus with an explicit status", () =>
        {
            var config = Configuration(2); config.Outputs[0].DeviceId = null;
            var resolved = Resolve(config, Devices());
            Equal("out-2", OutputBusRouting.GetMasterOutputId(config, resolved));
            Fallback(OutputBusRouting.SelectMasterClock(config, resolved), "out-2");
        });
        test("Policy: B-only bridge output uses the software clock rather than capture demand", () =>
        {
            var config = WithB(1); config.Outputs[0].DeviceId = null;
            var resolved = Resolve(config, Devices());
            Null(OutputBusRouting.GetMasterOutputId(config, resolved));
            SoftwareFallback(OutputBusRouting.SelectMasterClock(config, resolved));
        });
        test("Policy: external A1 without an active external clock falls back to a resolved sink", () =>
        {
            var config = Configuration(2); config.Outputs[0].DeviceId = "external";
            var resolved = Resolve(config, Devices());
            Fallback(OutputBusRouting.SelectMasterClock(config, resolved), "out-2");
        });
        test("Policy: hardware fallback precedes a virtual bus regardless of list position", () =>
        {
            var config = Configuration(3); config.Outputs[0].DeviceId = null;
            OutputBusAddressing.AssignAddress(config, config.Outputs[1], "B1");
            OutputBusAddressing.AssignAddress(config, config.Outputs[2], "A2"); config.Outputs[2].DeviceId = "hardware-2";
            Fallback(OutputBusRouting.SelectMasterClock(config, Resolve(config, Devices())), "out-3");
        });
        test("Policy: clock fallback orders hardware numerically and excludes every virtual bus", () =>
        {
            var config = Configuration(3); config.Outputs[0].DeviceId = null;
            OutputBusAddressing.AssignAddress(config, config.Outputs[1], "A10");
            OutputBusAddressing.AssignAddress(config, config.Outputs[2], "A2");
            var resolved = new Dictionary<string, string> { ["out-2"] = "synthetic-ten", ["out-3"] = "synthetic-two" };
            Fallback(OutputBusRouting.SelectMasterClock(config, resolved), "out-3");
            OutputBusAddressing.AssignAddress(config, config.Outputs[1], "B10");
            OutputBusAddressing.AssignAddress(config, config.Outputs[2], "B2");
            SoftwareFallback(OutputBusRouting.SelectMasterClock(config, resolved));
        });
        test("Policy: software-only internal and external buses may use no WASAPI master", () =>
        {
            var config = Configuration(2); config.Outputs[0].DeviceId = null; config.Outputs[1].DeviceId = "external";
            Null(OutputBusRouting.GetMasterOutputId(config, Resolve(config, [])));
        });
        test("Policy: an active external clock takes precedence over A1 and permits B-only sinks", () =>
        {
            var config = WithB(1); var resolved = Resolve(config, Devices());
            Null(OutputBusRouting.GetMasterOutputId(config, resolved, externalClockActive: true));
            config.Outputs[0].DeviceId = null;
            Null(OutputBusRouting.GetMasterOutputId(config, Resolve(config, Devices()), externalClockActive: true));
        });
        test("Policy: switching A to B clears the old device and exclusive mode while preserving route identity", () =>
        {
            var config = Configuration(2); var bus = config.Outputs[1]; bus.Exclusive = true;
            var route = config.Routes.Single(item => item.OutputId == bus.Id); route.Enabled = true; route.GainDb = -6;
            string[] peerAddresses = config.Outputs.Where(item => item.Id != bus.Id).Select(item => OutputBusAddressing.GetAddress(config, item)).ToArray();
            Equal("B1", OutputBusAddressing.AssignKind(config, bus, true)); Null(bus.DeviceId);
            if (bus.Exclusive || bus.Id != "out-2" || !route.Enabled || route.OutputId != bus.Id || route.GainDb != -6) throw new Exception("Kind change damaged the route or retained exclusive mode.");
            if (!peerAddresses.SequenceEqual(config.Outputs.Where(item => item.Id != bus.Id).Select(item => OutputBusAddressing.GetAddress(config, item)))) throw new Exception("A peer was renumbered.");
        });
        test("Policy: switching B to A clears its virtual endpoint binding", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1]; bus.DeviceId = "bus-render-1";
            Equal("A2", OutputBusAddressing.AssignKind(config, bus, false)); Null(bus.DeviceId);
        });
        test("Policy: assigning the same kind preserves a selected endpoint", () =>
        {
            var config = Configuration(); var bus = config.Outputs[0];
            Equal("A1", OutputBusAddressing.AssignKind(config, bus, false)); Equal("hardware-1", bus.DeviceId);
            var virtualConfig = WithB(1); var virtualBus = virtualConfig.Outputs[1]; virtualBus.DeviceId = "bus-render-1";
            Equal("B1", OutputBusAddressing.AssignKind(virtualConfig, virtualBus, true)); Equal("bus-render-1", virtualBus.DeviceId);
        });
        test("Policy: changing a numbered address clears the old endpoint and preserves route ID", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1]; bus.DeviceId = "bus-render-1";
            OutputBusAddressing.AssignAddress(config, bus, "B2"); Equal("B2", OutputBusAddressing.GetAddress(config, bus));
            Equal("out-2", bus.Id); Null(bus.DeviceId);
            if (config.Routes.Single(item => item.OutputId == bus.Id).OutputId != "out-2") throw new Exception("Address change redirected a route.");
        });
        test("Policy: assigning the same address keeps its endpoint binding", () =>
        {
            var config = WithB(1); var bus = config.Outputs[1]; bus.DeviceId = "bus-render-1";
            OutputBusAddressing.AssignAddress(config, bus, "B1"); Equal("bus-render-1", bus.DeviceId);
        });
        test("Policy: address reassignment accepts only unique canonical A1-A10 and B1-B10 values", () =>
        {
            var config = Configuration(2); var bus = config.Outputs[1];
            foreach (string address in new[] { "A1", "A0", "B0", "B11", "a2", "B01", " B2", "B2 ", "C2", "" })
            { Reject(() => OutputBusAddressing.AssignAddress(config, bus, address)); Equal("A2", OutputBusAddressing.GetAddress(config, bus)); Equal("hardware-2", bus.DeviceId); }
            OutputBusAddressing.AssignAddress(config, bus, "B10"); Equal("B10", OutputBusAddressing.GetAddress(config, bus));
            if (OutputBusAddressing.GetNumber(config, bus) != 10 || bus.Exclusive) throw new Exception("B10 did not preserve its number or shared mode.");
        });
    }

    private static MixerConfiguration Configuration(int outputs = 1)
    {
        var config = MixerConfiguration.CreateDefault(1, outputs);
        for (int index = 0; index < outputs; index++) { config.Outputs[index].DeviceId = $"hardware-{index + 1}"; config.Outputs[index].Exclusive = false; }
        return config;
    }
    private static MixerConfiguration WithB(int number)
    {
        var config = Configuration(2); OutputBusAddressing.AssignAddress(config, config.Outputs[1], $"B{number}"); return config;
    }
    private static AudioDeviceInfo[] Devices() =>
    [
        new("hardware-1", "Speakers", false, false, 48000, 2, true),
        new("hardware-2", "Headphones", false, false, 48000, 2, false),
        new("bus-render-1", "Auralis Bus 01", false, true, 48000, 2, false),
        new("bus-capture-1", "Auralis Bus 01", true, true, 48000, 2, false),
        new("bus-render-2", "Auralis Bus 02", false, true, 48000, 2, false),
        new("bus-capture-2", "Auralis Bus 02", true, true, 48000, 2, false),
        new("input-render-1", "Auralis Input 01", false, true, 48000, 2, false),
        new("input-capture-1", "Auralis Input 01", true, true, 48000, 2, false)
    ];
    private static AudioDeviceInfo[] CurrentDevices() =>
        Devices().Where(device => !VirtualDeviceNaming.TryParse(device.Name, out var role, out _) ||
            (role == VirtualDeviceRole.Bus ? device.IsCapture : !device.IsCapture)).ToArray();
    private static AudioDeviceInfo BusCapture(int number) =>
        new($"bus-capture-{number}", VirtualDeviceNaming.GetBusName(number), true, true, 48000, 2, false);
    private static bool TryBus(AudioDeviceInfo device, int number) =>
        VirtualDeviceNaming.TryParse(device.Name, out var role, out int index) && role == VirtualDeviceRole.Bus && index == number;
    private static Dictionary<string, string> Resolve(MixerConfiguration config, IReadOnlyList<AudioDeviceInfo> devices) => OutputBusRouting.ResolveOutputs(config, devices);
    private static void SoftwareFallback(OutputClockSelection selection)
    {
        Null(selection.BusId);
        if (!selection.IsFallback || string.IsNullOrWhiteSpace(selection.Description) || !selection.Description.Contains("A1", StringComparison.Ordinal)) throw new Exception("Software clock fallback must identify the missing A1 in its status.");
    }
    private static void Fallback(OutputClockSelection selection, string expectedId)
    {
        Equal(expectedId, selection.BusId);
        if (!selection.IsFallback || string.IsNullOrWhiteSpace(selection.Description) || !selection.Description.Contains("A1", StringComparison.Ordinal)) throw new Exception("Clock fallback must identify the missing A1 in its status.");
    }
    private static void Equal(string expected, string? actual) { if (actual != expected) throw new Exception($"Expected '{expected}', got '{actual ?? "<null>"}'."); }
    private static void Null(object? value) { if (value is not null) throw new Exception($"Expected null, got '{value}'."); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException) { return; }
        throw new Exception("Invalid bus/endpoint policy was accepted.");
    }
}
