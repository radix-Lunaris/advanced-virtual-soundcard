using System.Text.Json;
using System.Text.Json.Nodes;
using Auralis.Core;

internal static class BusAddressScenarios
{
    internal static void Run(Action<string, Action> test)
    {
        test("Ten default hardware buses have explicit unique A addresses", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 10);
            config.Validate();
            for (int index = 0; index < config.Outputs.Count; index++)
            {
                Check(config.Outputs[index].BusAddress == $"A{index + 1}", "Default address was not persisted.");
                Check(OutputBusAddressing.GetAddress(config, config.Outputs[index]) == $"A{index + 1}", "Wrong default address.");
                Check(OutputBusAddressing.GetKind(config, config.Outputs[index]) == OutputBusKind.Hardware, "Wrong hardware kind.");
            }
        });
        test("Legacy profiles without bus addresses retain output IDs, devices and routes", () =>
        {
            var original = MixerConfiguration.CreateDefault(2, 10);
            original.Outputs[3].DeviceId = "legacy-device-4";
            original.Routes[7].Enabled = true; original.Routes[7].GainDb = -7;
            var json = JsonNode.Parse(JsonSerializer.Serialize(original))!.AsObject();
            foreach (var output in json["Outputs"]!.AsArray()) output!.AsObject().Remove("BusAddress");
            var restored = JsonSerializer.Deserialize<MixerConfiguration>(json.ToJsonString())!;
            restored.Validate();
            for (int index = 0; index < restored.Outputs.Count; index++)
            {
                Check(restored.Outputs[index].BusAddress is null, "Legacy profile validation mutated addresses.");
                Check(OutputBusAddressing.GetAddress(restored, restored.Outputs[index]) == $"A{index + 1}", "Legacy address changed.");
            }
            Check(restored.Outputs[3].Id == original.Outputs[3].Id && restored.Outputs[3].DeviceId == "legacy-device-4", "Legacy target binding changed.");
            Check(JsonSerializer.Serialize(restored.Routes) == JsonSerializer.Serialize(original.Routes), "Legacy routes changed.");
        });
        test("A and B numbering remains stable when peers change kind or reorder", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 10);
            var first = config.Outputs[0]; var third = config.Outputs[2]; var tenth = config.Outputs[9];
            Check(OutputBusAddressing.AssignKind(config, third, true) == "B1", "First virtual bus should be B1.");
            Check(OutputBusAddressing.AssignKind(config, tenth, true) == "B2", "Second virtual bus should be B2.");
            Check(OutputBusAddressing.AssignKind(config, third, true) == "B1", "Reassigning same kind renumbered bus.");
            Check(OutputBusAddressing.AssignKind(config, first, true) == "B3", "Existing B buses were renumbered.");
            Check(OutputBusAddressing.AssignKind(config, first, false) == "A1", "Free A1 was not reused.");
            Check(OutputBusAddressing.AssignKind(config, tenth, false) == "A3", "Lowest free hardware address was not selected.");
            Check(OutputBusAddressing.GetAddress(config, third) == "B1", "Other virtual bus changed address.");
            config.Outputs.Reverse(); config.Validate();
            Check(OutputBusAddressing.GetAddress(config, first) == "A1" && OutputBusAddressing.GetAddress(config, third) == "B1" && OutputBusAddressing.GetAddress(config, tenth) == "A3", "List reorder changed persistent addresses.");
        });
        test("Converting a legacy bus freezes peers, clears the old endpoint and preserves route targets", () =>
        {
            var config = MixerConfiguration.CreateDefault(2, 4);
            foreach (var output in config.Outputs) output.BusAddress = null;
            var target = config.Outputs[1]; target.DeviceId = "chosen-virtual-endpoint";
            var routes = JsonSerializer.Serialize(config.Routes);
            Check(OutputBusAddressing.AssignKind(config, target, true) == "B1", "Legacy conversion did not allocate B1.");
            Check(config.Outputs[0].BusAddress == "A1" && config.Outputs[2].BusAddress == "A3" && config.Outputs[3].BusAddress == "A4", "Legacy peers were renumbered.");
            Check(target.Id == "out-2" && target.DeviceId is null && !target.Exclusive, "Kind assignment kept a stale endpoint binding.");
            Check(JsonSerializer.Serialize(config.Routes) == routes, "Kind assignment changed route IDs or gains.");
            var restored = config.Clone(); restored.Validate();
            Check(restored.Outputs[1].BusAddress == "B1" && OutputBusAddressing.IsVirtual(restored, restored.Outputs[1]), "Virtual address did not survive JSON round trip.");
            Check(restored.Outputs[1].DeviceId == target.DeviceId && JsonSerializer.Serialize(restored.Routes) == routes, "Round trip changed route target binding.");
        });
        test("Invalid or duplicate resolved A/B addresses are rejected", () =>
        {
            foreach (string address in new[] { "", "A", "1", "A0", "A11", "B0", "B11", "a1", "b1", "A01", "B01", " A1", "B1 ", "C1" })
            {
                var config = MixerConfiguration.CreateDefault(); config.Outputs[0].BusAddress = address;
                Throws<InvalidDataException>(config.Validate);
            }
            var duplicate = MixerConfiguration.CreateDefault(); duplicate.Outputs[1].BusAddress = "A1";
            Throws<InvalidDataException>(duplicate.Validate);
            var mixedLegacy = MixerConfiguration.CreateDefault(); mixedLegacy.Outputs[0].BusAddress = null; mixedLegacy.Outputs[1].BusAddress = "A1";
            Throws<InvalidDataException>(mixedLegacy.Validate);
            var before = JsonSerializer.Serialize(mixedLegacy);
            Throws<InvalidDataException>(() => OutputBusAddressing.AssignKind(mixedLegacy, mixedLegacy.Outputs[0], true));
            Check(JsonSerializer.Serialize(mixedLegacy) == before, "Rejected address assignment partially mutated configuration.");
        });
        test("All ten buses can use the virtual address range and foreign buses are rejected", () =>
        {
            var config = MixerConfiguration.CreateDefault(1, 10);
            for (int index = 0; index < config.Outputs.Count; index++)
                Check(OutputBusAddressing.AssignKind(config, config.Outputs[index], true) == $"B{index + 1}", "Virtual range allocation failed.");
            config.Validate();
            Check(config.Outputs.All(bus => OutputBusAddressing.IsVirtual(config, bus)), "Virtual kind is inconsistent.");
            var foreign = new OutputBus { Id = config.Outputs[0].Id, BusAddress = "B1" };
            Throws<ArgumentException>(() => OutputBusAddressing.GetAddress(config, foreign));
            Throws<ArgumentException>(() => OutputBusAddressing.AssignKind(config, foreign, false));
        });
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action body) where T : Exception
    {
        try { body(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
}
