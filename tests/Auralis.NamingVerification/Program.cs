using System.Text.Json;
using Auralis.Core;
using Auralis.App;

int passed = 0, failed = 0;
void Test(string name, Action action)
{
    try { action(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
void Check(bool value, string message) { if (!value) throw new Exception(message); }
void Equal<T>(T expected, T actual) => Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}; actual {actual}");
void Rejects(Action action)
{
    try { action(); } catch (ArgumentOutOfRangeException) { return; }
    throw new Exception("An out-of-range name was accepted.");
}

foreach (int index in Enumerable.Range(1, 10))
{
    int number = index;
    Test($"Chinese and legacy endpoint aliases retain complete role/index {number}", () =>
    {
        foreach (var role in Enum.GetValues<VirtualDeviceRole>())
        {
            string canonical = VirtualDeviceNaming.GetName(role, number);
            string legacy = $"Auralis {(role == VirtualDeviceRole.Input ? "Input" : "Bus")} {number:00}";
            string[] aliases = [canonical, legacy, legacy.ToUpperInvariant(), $"播放 ({canonical})", $"录音 ({canonical})", $"Speakers ({legacy})", $"SinkDescription Sample ({legacy})", $"播放（{canonical}）"];
            foreach (string alias in aliases)
            {
                Check(VirtualDeviceNaming.TryParse(alias, out var actualRole, out int actualIndex), alias);
                Equal(role, actualRole); Equal(number, actualIndex);
                Equal(canonical, VirtualDeviceNaming.GetDisplayName(alias));
                Check(VirtualDeviceNaming.MatchesExpectedName(alias, canonical), $"New profile could not find {alias}");
                Check(VirtualDeviceNaming.MatchesExpectedName(alias, legacy), $"Old profile could not find {alias}");
                foreach (int other in Enumerable.Range(1, 10).Where(other => other != number))
                    Check(!VirtualDeviceNaming.MatchesExpectedName(alias, VirtualDeviceNaming.GetName(role, other)), $"Index {number} matched {other}");
                var otherRole = role == VirtualDeviceRole.Input ? VirtualDeviceRole.Bus : VirtualDeviceRole.Input;
                Check(!VirtualDeviceNaming.MatchesExpectedName(alias, VirtualDeviceNaming.GetName(otherRole, number)), "Input and bus were conflated");
            }
        }
    });
}

Test("Unrelated hardware and malformed partial names stay unclassified", () =>
{
    string?[] names = [null, "", " ", "Auralis", "Auralis USB Headset", "Microphone (Auralis Hardware)", "My Auralis Input 01", "Auralis Input 01 copy", "Auralis Input 100", "Auralis Input 001", "Auralis Input 00", "Auralis Bus 11", "虚拟输入 0", "虚拟输入 11", "虚拟总线 -1", "虚拟输入 1.0", "虚拟输入 +1", "虚拟输入 １", "播放 (虚拟输入 1) copy", "播放 (虚拟输入 1）", "播放 (虚拟输入 1 garbage)"];
    foreach (string? name in names)
    {
        Check(!VirtualDeviceNaming.TryParse(name, out _, out _), name ?? "null");
        if (name is not null) Equal(name, VirtualDeviceNaming.GetDisplayName(name));
    }
});

Test("Physical-device profile substring matching remains available", () =>
{
    Check(VirtualDeviceNaming.MatchesExpectedName("Microphone (USB Audio Device)", "usb audio"), "Physical alias changed");
    Check(!VirtualDeviceNaming.MatchesExpectedName("Microphone (USB Audio Device)", "Realtek"), "Unrelated physical name matched");
    Check(!VirtualDeviceNaming.MatchesExpectedName("Microphone (USB Audio Device)", null), "Null matched");
    Check(!VirtualDeviceNaming.MatchesExpectedName("Microphone (USB Audio Device)", " "), "Blank matched");
});

Test("Generated names are bounded and new defaults use concise Chinese", () =>
{
    foreach (var role in Enum.GetValues<VirtualDeviceRole>())
    {
        Rejects(() => VirtualDeviceNaming.GetName(role, 0));
        Rejects(() => VirtualDeviceNaming.GetName(role, 11));
    }
    Rejects(() => VirtualDeviceNaming.GetName((VirtualDeviceRole)999, 1));
    var configuration = MixerConfiguration.CreateDefault(10, 10); configuration.Validate();
    for (int index = 0; index < 10; index++)
    {
        Equal($"虚拟输入 {index + 1}", configuration.Inputs[index].Name);
        Equal(configuration.Inputs[index].Name, configuration.Inputs[index].ExpectedDeviceName);
        Equal($"输出总线 {index + 1}", configuration.Outputs[index].Name);
        Equal($"in-{index + 1}", configuration.Inputs[index].Id);
        Equal($"out-{index + 1}", configuration.Outputs[index].Id);
        Equal($"A{index + 1}", configuration.Outputs[index].BusAddress);
    }
});

Test("Legacy generated labels migrate without touching custom labels or routing identities", () =>
{
    var configuration = MixerConfiguration.CreateDefault(10, 10);
    for (int index = 0; index < 10; index++)
    {
        configuration.Inputs[index].Name = $"虚拟输入 {index + 1:00}";
        configuration.Inputs[index].ExpectedDeviceName = $"Auralis Input {index + 1:00}";
        configuration.Outputs[index].Name = $"输出总线 {index + 1:00}";
        configuration.Inputs[index].DeviceId = $"capture-{index}";
        configuration.Outputs[index].DeviceId = $"render-{index}";
    }
    configuration.Inputs[2].Name = "工作话筒";
    configuration.Inputs[2].ExpectedDeviceName = "USB microphone";
    configuration.Outputs[2].Name = "耳机监听";
    string routes = JsonSerializer.Serialize(configuration.Routes);
    VirtualDeviceNaming.NormalizeLegacyConfigurationNames(configuration);
    for (int index = 0; index < 10; index++)
    {
        Equal(index == 2 ? "工作话筒" : $"虚拟输入 {index + 1}", configuration.Inputs[index].Name);
        Equal(index == 2 ? "USB microphone" : $"虚拟输入 {index + 1}", configuration.Inputs[index].ExpectedDeviceName);
        Equal(index == 2 ? "耳机监听" : $"输出总线 {index + 1}", configuration.Outputs[index].Name);
        Equal($"capture-{index}", configuration.Inputs[index].DeviceId);
        Equal($"render-{index}", configuration.Outputs[index].DeviceId);
        Equal($"in-{index + 1}", configuration.Inputs[index].Id);
        Equal($"out-{index + 1}", configuration.Outputs[index].Id);
        Equal($"A{index + 1}", configuration.Outputs[index].BusAddress);
    }
    Equal(routes, JsonSerializer.Serialize(configuration.Routes));
    string once = JsonSerializer.Serialize(configuration);
    VirtualDeviceNaming.NormalizeLegacyConfigurationNames(configuration);
    Equal(once, JsonSerializer.Serialize(configuration));
    configuration.Validate();
});

Test("Importing an old scene converts generated labels while preserving its saved endpoint", () =>
{
    string folder = Path.Combine(Path.GetTempPath(), $"Auralis-Naming-{Guid.NewGuid():N}");
    string path = Path.Combine(folder, "legacy-scene.json");
    Directory.CreateDirectory(folder);
    try
    {
        var legacy = MixerConfiguration.CreateDefault(1, 1);
        legacy.Inputs[0].Name = "虚拟输入 01";
        legacy.Inputs[0].ExpectedDeviceName = "Auralis Input 01";
        legacy.Outputs[0].Name = "输出总线 01";
        legacy.Inputs[0].DeviceId = "saved-capture-endpoint";
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));
        var imported = ProfileStore.Import(path);
        Equal("虚拟输入 1", imported.Inputs[0].Name);
        Equal("虚拟输入 1", imported.Inputs[0].ExpectedDeviceName);
        Equal("输出总线 1", imported.Outputs[0].Name);
        Equal("saved-capture-endpoint", imported.Inputs[0].DeviceId);
        Equal(File.ReadAllText(path), JsonSerializer.Serialize(legacy));
    }
    finally
    {
        if (File.Exists(path)) File.Delete(path);
        Directory.Delete(folder);
    }
});

Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
