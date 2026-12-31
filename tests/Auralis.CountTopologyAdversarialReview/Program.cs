using System.Security.Cryptography;
using System.Text.Json;
using Auralis.App;
using Auralis.Core;
using Auralis.Core.Control;
using Auralis.Core.Network;

int assertions = 0, cases = 0;
string directory = Path.GetFullPath("artifacts/count-topology-adversarial-review");
Directory.CreateDirectory(directory);
string Json(object value) => JsonSerializer.Serialize(value);
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    assertions++;
}
void Throws(Action action, string description)
{
    bool rejected = false;
    try { action(); } catch (Exception error) when (error is InvalidDataException or ArgumentException) { rejected = true; }
    Check(rejected, description);
}
try
{
    for (int inputs = 1; inputs <= 10; inputs++)
    for (int outputs = 1; outputs <= 10; outputs++)
    {
        var scene = MixerConfiguration.CreateDefault(inputs, outputs);
        // Reserve the exact next generated ID, followed by its first numeric suffix.
        for (int index = 0; index < inputs; index++) scene.Inputs[index].Id = index == 0 ? $"in-{inputs + 1}" : index == 1 ? $"in-{inputs + 1}-2" : $"custom-input-{index}";
        for (int index = 0; index < outputs; index++)
        {
            scene.Outputs[index].Id = index == 0 ? $"out-{outputs + 1}" : index == 1 ? $"out-{outputs + 1}-2" : $"custom-output-{index}";
            scene.Outputs[index].BusAddress = index % 2 == 0 ? $"A{10 - index / 2}" : $"B{10 - index / 2}";
        }
        scene.Routes = [new() { InputId = scene.Inputs[0].Id, OutputId = scene.Outputs[0].Id, Enabled = true, GainDb = -3.25f, ChannelMap = [1, 0] }];
        scene.Effects = [new() { Id = "fx-1", Enabled = true }, new() { Id = "fx-2", Enabled = false, Kind = AuxiliaryEffectKind.Delay }];
        foreach (var input in scene.Inputs)
        {
            input.Name = "自定义来源"; input.GainDb = -7.25f; input.Pan = .37f;
            input.Processing.Compressor.Enabled = true;
            input.EffectSends = new() { ["fx-1"] = -8 }; input.PreFaderEffectSends = ["fx-1"];
        }
        foreach (var output in scene.Outputs)
        {
            output.DeviceId = "saved-device"; output.Exclusive = true; output.Limiter = true;
            output.PeakLimiter.Enabled = true; output.Processing.Pitch.Enabled = true;
            output.EffectReturns = new() { ["fx-1"] = -2 };
        }
        scene.Network.Receivers.Add(new() { TargetInputId = scene.Inputs[0].Id, StreamName = "preserved-rx" });
        scene.Network.Senders.Add(new() { SourceBusId = scene.Outputs[0].Id, StreamName = "preserved-tx" });
        scene.Control.Macros.Add(new() { Id = "saved-macro", Name = "保留宏", Actions = [new() { Kind = ControlActionKind.RouteGain, TargetId = scene.Inputs[0].Id, OutputId = scene.Outputs[0].Id, Value = -2 }] });
        scene.Validate();
        string before = Json(scene);
        var expanded = InstalledChannelTopology.Expand(scene, 10, 10);
        Check(Json(scene) == before, "Expansion must not mutate the source scene");
        Check(expanded.Inputs.Count == 10 && expanded.Outputs.Count == 10, "Both inventories reach the exact installed size");
        Check(expanded.Inputs.Select(input => input.Id).Distinct(StringComparer.Ordinal).Count() == 10, "Adversarial input IDs remain unique");
        Check(expanded.Outputs.Select(output => output.Id).Distinct(StringComparer.Ordinal).Count() == 10, "Adversarial output IDs remain unique");
        Check(expanded.Outputs.Select(output => OutputBusAddressing.GetAddress(expanded, output)).Distinct(StringComparer.Ordinal).Count() == 10, "Mixed high A/B addresses cannot collide with appended buses");
        Check(Json(expanded.Inputs.Take(inputs)) == Json(scene.Inputs), "All existing input properties survive");
        Check(Json(expanded.Outputs.Take(outputs)) == Json(scene.Outputs), "All existing output properties and enabled protections survive");
        Check(Json(expanded.Routes.Take(scene.Routes.Count)) == Json(scene.Routes), "Sparse existing routes and explicit channel mapping survive");
        Check(Json(expanded.Effects) == Json(scene.Effects) && Json(expanded.Network) == Json(scene.Network) && Json(expanded.Control) == Json(scene.Control), "Customized auxiliary effects, network identities, and macros survive");
        Check(expanded.Routes.Count == 1 + 100 - inputs * outputs, "Only the new input-output cross product is added");
        Check(expanded.Routes.Skip(1).All(route => !route.Enabled && route.GainDb == 0 && route.ChannelMap is null && route.ChannelMatrix is null), "Every new route is disabled and neutral");
        foreach (var input in expanded.Inputs.Skip(inputs))
        {
            Check(input.DeviceId is null && input.EffectSends.Count == 0 && input.PreFaderEffectSends.Count == 0, "New input is unbound except its own automatic alias and has no auxiliary sends");
            Check(!input.Processing.Compressor.Enabled && !input.Processing.Equalizer.Enabled && input.Processing.Equalizer.Bands.All(band => !band.Enabled), "New input effects stay off");
        }
        foreach (var output in expanded.Outputs.Skip(outputs))
        {
            Check(output.DeviceId is null && output.EffectReturns.Count == 0, "New output cannot bind a physical device or reference absent default effects");
            Check(!output.Limiter && !output.PeakLimiter.Enabled && !output.Processing.Pitch.Enabled && output.Processing.Multiband.Bands.All(band => !band.Enabled), "New output processing and protection stay off");
        }
        Check(Json(InstalledChannelTopology.Expand(expanded, 10, 10)) == Json(expanded), "Completing the same inventory twice is idempotent");
        expanded.Inputs[0].Processing.Compressor.ThresholdDb = -27;
        expanded.Outputs[0].Processing.Pitch.Semitones = 7;
        Check(Json(scene) == before, "Deep cloned DSP objects do not alias the source");
        cases++;
    }
    var legacy = MixerConfiguration.CreateDefault(3, 3); foreach (var output in legacy.Outputs) output.BusAddress = null;
    var legacyExpanded = InstalledChannelTopology.Expand(legacy, 6, 6);
    Check(legacyExpanded.Outputs.Select(output => OutputBusAddressing.GetAddress(legacyExpanded, output)).SequenceEqual(new[] { "A1", "A2", "A3", "A4", "A5", "A6" }), "Legacy implicit addresses remain position-stable");
    foreach (int invalid in new[] { 0, -1, 11, int.MaxValue })
    {
        Throws(() => InstalledChannelTopology.Expand(legacy, invalid, 3), "Invalid installed input limits reject");
        Throws(() => InstalledChannelTopology.Expand(legacy, 3, invalid), "Invalid installed output limits reject");
    }
    Throws(() => InstalledChannelTopology.Expand(legacy, 2, 3), "A smaller inventory never silently truncates saved inputs");
    Throws(() => InstalledChannelTopology.Expand(legacy, 3, 2), "A smaller inventory never silently truncates saved outputs");
    var malformed = legacy.Clone(); malformed.Outputs[1].BusAddress = "A1";
    Throws(() => InstalledChannelTopology.Expand(malformed, 6, 6), "Expansion cannot hide an existing duplicate address");
    string scenePath = Path.Combine(directory, "legacy-scene.json"), installationPath = Path.Combine(directory, "installation.json");
    File.WriteAllText(scenePath, Json(legacy)); File.WriteAllText(installationPath, Json(new { inputCount = 6, outputCount = 7 }));
    string originalBytes = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(scenePath)));
    var imported = ProfileStore.Import(scenePath, 6, 7);
    var startup = ProfileStore.LoadOrDefault(scenePath, installationPath, out string? warning);
    Check(imported.Inputs.Count == 6 && imported.Outputs.Count == 7 && startup.Inputs.Count == 6 && startup.Outputs.Count == 7, "Startup and scene import both use the production topology completion path");
    Check(warning?.Contains("原有通道设置已保留") == true, "Startup explains completed saved scene inventory");
    Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(scenePath))) == originalBytes, "Loading and importing never write the saved scene");
    var report = new { passed = assertions, failed = 0, adversarialCases = cases, realDevicesOpened = false, realProfileReadOrWritten = false, sharedProjectReferences = false, sourceFiles = new[] { "src/Auralis.Core/InstalledChannelTopology.cs", "src/Auralis.App/ProfileStore.cs", "src/Auralis.App/MainWindow.Smoke.cs" }.Select(path => new { path, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }) };
    File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Adversarial count review: {assertions} assertions, {cases} cases, 0 failed."); return 0;
}
catch (Exception error)
{
    File.WriteAllText(Path.Combine(directory, "verification.json"), Json(new { passed = assertions, failed = 1, error = error.ToString() })); Console.Error.WriteLine(error); return 1;
}
