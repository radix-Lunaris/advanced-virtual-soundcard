using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Auralis.Core;

// Data-only regression for off-by-default effects and an explicit off-all action.
// No engine, App instance, profile path, COM, KS or hardware enumeration is used.
internal static class Program
{
    private static readonly List<object> Results = [];
    private static readonly JsonSerializerOptions ProfileJson = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static int passed, failed;

    private static int Main(string[] args)
    {
        string root = FindWorkspace();
        var sources = new[] { "src/Auralis.Core/Models.cs", "src/Auralis.Core/ProcessingModels.cs", "src/Auralis.Core/AudioEffectDefaults.cs" };
        var before = sources.ToDictionary(source => source, source => Hash(Path.Combine(root, source)));
        VerifyFreshDefaults();
        VerifySavedEnabledStatesSurviveDeserialization();
        VerifyExplicitDisablePreservesMixerAndRouting();
        var after = sources.ToDictionary(source => source, source => Hash(Path.Combine(root, source)));
        Check("reviewed-production-sources-remained-frozen", before.All(pair => after[pair.Key] == pair.Value));
        string report = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine(root, "artifacts", "effect-defaults-independent-review.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            mode = "pure-data-effect-defaults-review", passed, failed, sources = after,
            instantiatedEngineOrApplication = false, enumeratedOrOpenedDevices = false, accessedProfile = false, checks = Results
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Effects defaults review: {passed} passed, {failed} failed. Report: {report}");
        foreach (var source in after) Console.WriteLine($"SHA256 {source.Key}: {source.Value}");
        return failed == 0 ? 0 : 1;
    }

    private static void VerifyFreshDefaults()
    {
        foreach (var counts in new[] { (1, 1), (3, 3), (10, 10) })
        {
            var configuration = MixerConfiguration.CreateDefault(counts.Item1, counts.Item2);
            configuration.Validate();
            VerifyAllOff(configuration, $"fresh-{counts.Item1}-{counts.Item2}");
            var restored = JsonSerializer.Deserialize<MixerConfiguration>(JsonSerializer.Serialize(configuration, ProfileJson), ProfileJson)!;
            VerifyAllOff(restored, $"default-json-roundtrip-{counts.Item1}-{counts.Item2}");
        }
        foreach (var instance in new object[]
        {
            new ChannelProcessing(), new EqualizerSettings(), new EqBand(), new GateSettings(), new CompressorSettings(),
            new DeEsserSettings(), new NoiseReductionSettings(), new ChorusSettings(), new PitchSettings(),
            new MultibandSettings(), new SpatialSettings(), new PeakLimiterSettings(), new AuxiliaryEffect()
        })
            foreach (var toggle in Toggles(instance, instance.GetType().Name)) Check("standalone-default-off-" + toggle.Path, !(bool)toggle.Property.GetValue(toggle.Owner)!);
        Check("standalone-output-legacy-limiter-default-off", !new OutputBus().Limiter);
        var omitted = JsonSerializer.Deserialize<ChannelProcessing>("{}", ProfileJson)!;
        foreach (var toggle in Toggles(omitted, "omitted-processing")) Check("omitted-enable-default-off-" + toggle.Path, !(bool)toggle.Property.GetValue(toggle.Owner)!);
        Check("omitted-legacy-output-limiter-default-off", !JsonSerializer.Deserialize<OutputBus>("{}", ProfileJson)!.Limiter);
    }

    private static void VerifySavedEnabledStatesSurviveDeserialization()
    {
        var configuration = DirtyConfiguration();
        string json = JsonSerializer.Serialize(configuration, ProfileJson);
        var restored = JsonSerializer.Deserialize<MixerConfiguration>(json, ProfileJson)!;
        restored.Validate(); VirtualDeviceNaming.NormalizeLegacyConfigurationNames(restored);
        Check("explicit-enabled-saved-profile-roundtrip-preserves-every-field", JsonSerializer.Serialize(restored, ProfileJson) == json);
        foreach (var toggle in EffectToggles(restored)) Check("saved-explicit-true-preserved-" + toggle.Path, (bool)toggle.Property.GetValue(toggle.Owner)!);
        var cloned = configuration.Clone();
        foreach (var toggle in EffectToggles(cloned)) Check("clone-keeps-explicit-enabled-" + toggle.Path, (bool)toggle.Property.GetValue(toggle.Owner)!);
        var oldPayload = JsonNode.Parse(json)!.AsObject();
        foreach (var channel in oldPayload["inputs"]!.AsArray().Concat(oldPayload["outputs"]!.AsArray()))
        {
            var processing = channel!["processing"]!.AsObject();
            processing.Remove("multiband"); processing.Remove("spatial"); processing.Remove("channelTrims");
        }
        var migrated = JsonSerializer.Deserialize<MixerConfiguration>(oldPayload.ToJsonString(), ProfileJson)!; migrated.Validate();
        foreach (var processing in migrated.Inputs.Select(input => input.Processing).Concat(migrated.Outputs.Select(output => output.Processing)))
        {
            Check("older-payload-explicit-eq-still-enabled", processing.Equalizer.Enabled && processing.Equalizer.Bands.All(band => band.Enabled));
            Check("older-payload-omitted-new-effects-remain-off", !processing.Multiband.Enabled && processing.Multiband.Bands.All(band => !band.Enabled) && !processing.Spatial.Enabled);
        }
    }

    private static void VerifyExplicitDisablePreservesMixerAndRouting()
    {
        var configuration = DirtyConfiguration();
        string mixingBefore = MixerSnapshot(configuration);
        AudioEffectDefaults.DisableAll(configuration); configuration.Validate();
        VerifyAllOff(configuration, "explicit-disable-all");
        Check("disable-all-preserves-main-gains-pan-mute-solo-routing-devices-and-effect-connections", MixerSnapshot(configuration) == mixingBefore);
        string disabled = JsonSerializer.Serialize(configuration);
        AudioEffectDefaults.DisableAll(configuration);
        Check("disable-all-is-idempotent", JsonSerializer.Serialize(configuration) == disabled);
        var untouchedSaved = DirtyConfiguration();
        foreach (var toggle in EffectToggles(untouchedSaved)) Check("new-construction-after-disable-does-not-rewrite-explicit-state-" + toggle.Path, (bool)toggle.Property.GetValue(toggle.Owner)!);
    }

    private static MixerConfiguration DirtyConfiguration()
    {
        var configuration = MixerConfiguration.CreateDefault(3, 3); configuration.SampleRate = 96000; configuration.BlockSize = 512; configuration.ChannelsPerStrip = 8;
        foreach (var input in configuration.Inputs)
        {
            input.DeviceId = "external"; input.ExpectedDeviceName = null; input.Exclusive = true; input.GainDb = -7; input.Pan = .35f; input.Muted = true; input.Solo = true;
            input.EffectSends["fx-1"] = -9; input.EffectSends["fx-2"] = -12; input.PreFaderEffectSends.Add("fx-2");
        }
        foreach (var output in configuration.Outputs)
        {
            output.DeviceId = "explicit-dummy-output-" + output.Id; output.GainDb = -13; output.Muted = true;
            output.EffectReturns["fx-1"] = -5; output.EffectReturns["fx-2"] = -10;
        }
        foreach (var route in configuration.Routes) { route.Enabled = route.InputId != "in-2"; route.GainDb = -3; route.ChannelMap = [1, 0, 2, 3, 4, 5, 6, 7]; }
        foreach (var processing in configuration.Inputs.Select(input => input.Processing).Concat(configuration.Outputs.Select(output => output.Processing)))
        {
            processing.Mono = processing.InvertLeft = processing.InvertRight = true; processing.StereoWidth = .25f; processing.DelayMs = 37;
            foreach (var trim in processing.ChannelTrims) { trim.GainDb = -17; trim.DelayMs = 11; trim.Invert = true; }
        }
        foreach (var toggle in EffectToggles(configuration)) toggle.Property.SetValue(toggle.Owner, true);
        configuration.Validate(); return configuration;
    }

    private static void VerifyAllOff(MixerConfiguration configuration, string label)
    {
        foreach (var toggle in EffectToggles(configuration)) Check(label + "-" + toggle.Path, !(bool)toggle.Property.GetValue(toggle.Owner)!);
        foreach (var pair in configuration.Inputs.Select(input => (input.Id, input.Processing)).Concat(configuration.Outputs.Select(output => (output.Id, output.Processing))))
        {
            var processing = pair.Processing;
            Check(label + "-neutral-mode-" + pair.Id, !processing.Mono && !processing.InvertLeft && !processing.InvertRight && processing.StereoWidth == 1 && processing.DelayMs == 0);
            Check(label + "-neutral-per-channel-calibration-" + pair.Id, processing.ChannelTrims.All(trim => trim.GainDb == 0 && trim.DelayMs == 0 && !trim.Invert));
        }
    }

    private static IEnumerable<Toggle> EffectToggles(MixerConfiguration configuration)
    {
        foreach (var input in configuration.Inputs) foreach (var toggle in Toggles(input.Processing, input.Id + ".Processing")) yield return toggle;
        foreach (var output in configuration.Outputs)
        {
            foreach (var toggle in Toggles(output.Processing, output.Id + ".Processing")) yield return toggle;
            foreach (var toggle in Toggles(output.PeakLimiter, output.Id + ".PeakLimiter")) yield return toggle;
            yield return new(output, typeof(OutputBus).GetProperty(nameof(OutputBus.Limiter))!, output.Id + ".Limiter");
        }
        foreach (var effect in configuration.Effects) foreach (var toggle in Toggles(effect, effect.Id)) yield return toggle;
    }
    private static IEnumerable<Toggle> Toggles(object owner, string path)
    {
        foreach (var property in owner.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            if (property.Name == "Enabled" && property.PropertyType == typeof(bool)) yield return new(owner, property, path + ".Enabled");
            else if (property.GetValue(owner) is IEnumerable elements and not string)
            {
                int index = 0;
                foreach (var child in elements)
                {
                    if (child is not null && child.GetType().Namespace == "Auralis.Core") foreach (var toggle in Toggles(child, path + "." + property.Name + "[" + index + "]")) yield return toggle;
                    index++;
                }
            }
            else if (property.PropertyType.Namespace == "Auralis.Core" && !property.PropertyType.IsEnum && property.GetValue(owner) is { } child)
                foreach (var toggle in Toggles(child, path + "." + property.Name)) yield return toggle;
        }
    }
    private static string MixerSnapshot(MixerConfiguration configuration) => JsonSerializer.Serialize(new
    {
        configuration.SchemaVersion, configuration.SampleRate, configuration.BlockSize, configuration.ChannelsPerStrip, configuration.Network, configuration.Control, configuration.Routes,
        inputs = configuration.Inputs.Select(input => new { input.Id, input.Name, input.DeviceId, input.ExpectedDeviceName, input.Exclusive, input.DeviceFormat, input.GainDb, input.Pan, input.Muted, input.Solo, input.EffectSends, input.PreFaderEffectSends }),
        outputs = configuration.Outputs.Select(output => new { output.Id, output.Name, output.BusAddress, output.DeviceId, output.Exclusive, output.DeviceFormat, output.GainDb, output.Muted, output.EffectReturns }),
        effects = configuration.Effects.Select(effect => new { effect.Id, effect.Name, effect.Kind, effect.ReturnGainDb })
    });
    private static void Check(string name, bool condition) { if (condition) passed++; else { failed++; Console.WriteLine("FAIL " + name); } Results.Add(new { name, passed = condition }); }
    private static string Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent";
    private static string FindWorkspace()
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "src", "Auralis.Core", "Models.cs"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Run from the Auralis workspace.");
    }
    private sealed record Toggle(object Owner, PropertyInfo Property, string Path);
}
