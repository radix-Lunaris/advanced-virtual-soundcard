using System.Security.Cryptography;
using System.Text.Json;
using Auralis.App;
using Auralis.Core;
using Auralis.Core.Control;
using Auralis.Core.Network;

internal static class Program
{
    private static readonly List<string> Checks = [];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string _directory = "";
    private static int Main(string[] args)
    {
        _directory = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/installation-count-verification"); Directory.CreateDirectory(_directory);
        try { CorePreservation(); CustomIdentities(); CountMatrix(); ProfileLifecycle(); Validation(); Report(null); Console.WriteLine($"Installation counts: {Checks.Count} passed, 0 failed."); return 0; }
        catch (Exception error) { Report(error); Console.Error.WriteLine(error); return 1; }
    }
    private static void CorePreservation()
    {
        var old = Rich(); string before = Json(old); var grown = InstalledChannelTopology.Expand(old, 6, 8);
        Check(grown.Inputs.Count == 6 && grown.Outputs.Count == 8, "A three-channel profile expands independently to six inputs and eight outputs");
        Check(Json(old) == before && !ReferenceEquals(old, grown), "Expansion returns an independent configuration without changing the source scene");
        Check(Json(grown.Inputs.Take(3)) == Json(old.Inputs) && Json(grown.Outputs.Take(3)) == Json(old.Outputs), "Existing strips retain identity, names, device selection, formats, gain, mute, solo and all DSP/send/return settings");
        Check(Json(grown.Routes.Take(old.Routes.Count)) == Json(old.Routes), "Existing sparse routes retain order, gain, enabled state and channel matrix");
        Check(grown.Routes.Count == old.Routes.Count + 48 - 9 && grown.Routes.Skip(old.Routes.Count).All(route => !route.Enabled), "Only pairs with new endpoints receive disabled routes; missing old-to-old pairs stay absent");
        Check(Json(grown.Effects) == Json(old.Effects) && Json(grown.Control) == Json(old.Control) && Json(grown.Network) == Json(old.Network), "Enabled custom effect parameters, macro references and network bindings remain unchanged");
        Check(grown.SampleRate == 192000 && grown.BlockSize == 512 && grown.ChannelsPerStrip == 4, "Engine sample rate, buffer size and multichannel width are preserved");
        Check(grown.Inputs.Skip(3).All(input => input.DeviceId is null && input.ExpectedDeviceName == VirtualDeviceNaming.GetInputName(grown.Inputs.IndexOf(input) + 1)), "New virtual inputs refer to their installed endpoint numbers without binding physical devices");
        Check(grown.Outputs.Skip(3).All(output => output.DeviceId is null && output.EffectReturns.Count == 0 && !output.Limiter && !output.PeakLimiter.Enabled), "New outputs have no device binding, implicit effects return or enabled output protection");
        Check(NewProcessingOff(grown, 3, 3), "New strips keep every processor and leaf-band switch off despite enabled effects on old strips");
        Check(Json(InstalledChannelTopology.Expand(grown, 6, 8)) == Json(grown), "Repeated reconciliation is idempotent");
        grown.Inputs[0].GainDb = -17; grown.Routes[0].GainDb = -12;
        Check(Json(old) == before, "Editing the expanded configuration cannot mutate the original channel or route objects");
    }
    private static void CustomIdentities()
    {
        var old = MixerConfiguration.CreateDefault(3, 3); old.Inputs[0].Id = "in-4"; old.Inputs[1].Id = "in-4-2"; old.Outputs[0].Id = "out-4"; old.Outputs[1].Id = "out-4-2";
        old.Outputs[0].BusAddress = "A4"; old.Outputs[1].BusAddress = null; old.Outputs[2].BusAddress = "B9";
        old.Routes.Clear(); old.Routes.Add(new() { InputId = "in-4", OutputId = "out-4", Enabled = true, GainDb = -4 });
        string before = Json(old); var grown = InstalledChannelTopology.Expand(old, 10, 10); grown.Validate();
        Check(grown.Inputs.Select(input => input.Id).Distinct(StringComparer.Ordinal).Count() == 10 && grown.Outputs.Select(output => output.Id).Distinct(StringComparer.Ordinal).Count() == 10, "Existing arbitrary IDs cannot collide with generated in-n/out-n identifiers");
        Check(grown.Inputs[3].Id == "in-4-3" && grown.Outputs[3].Id == "out-4-3", "Generated identity collisions use stable numeric suffixes");
        Check(grown.Outputs.Select(output => OutputBusAddressing.GetAddress(grown, output)).Distinct(StringComparer.Ordinal).Count() == 10, "Mixed sparse A/B and legacy null addresses stay unique");
        Check(OutputBusAddressing.GetAddress(grown, grown.Outputs[0]) == "A4" && OutputBusAddressing.GetAddress(grown, grown.Outputs[1]) == "A2" && OutputBusAddressing.GetAddress(grown, grown.Outputs[2]) == "B9", "Existing A4, legacy A2 and B9 remain tied to their original buses");
        Check(Json(grown.Outputs.Take(3)) == Json(old.Outputs) && Json(old) == before, "Address allocation does not rewrite old peers or the caller's configuration");
        Check(grown.Outputs.Skip(3).All(output => OutputBusAddressing.GetKind(grown, output) == OutputBusKind.Hardware), "Additional buses use available A addresses without reassigning B buses");
        Check(Json(grown) == Json(InstalledChannelTopology.Expand(old, 10, 10)), "Fresh reconciliations allocate the same deterministic IDs and addresses");
    }
    private static void CountMatrix()
    {
        for (int inputs = 1; inputs <= 10; inputs++) for (int outputs = 1; outputs <= 10; outputs++)
        {
            var grown = InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(inputs, outputs), 10, 10); grown.Validate();
            Check(grown.Inputs.Count == 10 && grown.Outputs.Count == 10 && grown.Routes.Count == 100 && grown.Routes.Skip(inputs * outputs).All(route => !route.Enabled), $"{inputs}x{outputs} -> 10x10 keeps one strip per installed channel and no newly enabled route");
            var selected = InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(1, 1), inputs, outputs); selected.Validate();
            Check(selected.Inputs.Count == inputs && selected.Outputs.Count == outputs && selected.Routes.Count == inputs * outputs, $"1x1 -> {inputs}x{outputs} honors every selectable asymmetric installation quota");
        }
    }
    private static void ProfileLifecycle()
    {
        string fixture = Path.Combine(_directory, "isolated-profile-lifecycle"); Directory.CreateDirectory(fixture);
        string profile = Path.Combine(fixture, "profile.json"), installation = Path.Combine(fixture, "installation.json");
        var old = Rich(); Write(profile, old); Install(installation, 3, 3); string bytes = File.ReadAllText(profile);
        var same = ProfileStore.LoadOrDefault(profile, installation, out string? warning);
        Check(same.Inputs.Count == 3 && same.Outputs.Count == 3 && warning is null, "Unchanged installation loads its current profile without a migration notice");
        Install(installation, 6, 8); var upgraded = ProfileStore.LoadOrDefault(profile, installation, out warning);
        Check(upgraded.Inputs.Count == 6 && upgraded.Outputs.Count == 8 && !string.IsNullOrWhiteSpace(warning), "Updating only installation.json expands a retained profile on the next startup and reports the adjustment");
        Check(Json(upgraded.Inputs.Take(3)) == Json(old.Inputs) && Json(upgraded.Outputs.Take(3)) == Json(old.Outputs), "The real ProfileStore load path retains customized old strips while honoring new counts");
        Check(File.ReadAllText(profile) == bytes, "Startup reconciliation never rewrites the saved scene");
        Check(Json(ProfileStore.LoadOrDefault(profile, installation, out _)) == Json(upgraded), "Repeated startup from the old on-disk scene creates no accumulated channels or routes");
        Check(Json(ProfileStore.Import(profile, 6, 8)) == Json(upgraded), "Importing an older scene cannot shrink the console below installed counts");
        Write(profile, upgraded); string persisted = File.ReadAllText(profile); var saved = ProfileStore.LoadOrDefault(profile, installation, out warning);
        Check(Json(saved) == Json(upgraded) && warning is null && File.ReadAllText(profile) == persisted, "An expanded saved profile round trips without another migration or write");
        Write(profile, old); Install(installation, 9, 10); var reinstalled = ProfileStore.LoadOrDefault(profile, installation, out _);
        Check(reinstalled.Inputs.Count == 9 && reinstalled.Outputs.Count == 10 && Json(reinstalled.Inputs.Take(3)) == Json(old.Inputs), "Reinstalling with retained LocalAppData uses the new counts and preserves old controls");
        string missing = Path.Combine(fixture, "missing-profile.json"); Install(installation, 2, 9); var fresh = ProfileStore.LoadOrDefault(missing, installation, out warning);
        Check(fresh.Inputs.Count == 2 && fresh.Outputs.Count == 9 && warning is null && !File.Exists(missing), "Fresh installs use selected asymmetric counts without creating a profile during load");
        Write(profile, MixerConfiguration.CreateDefault(1, 1)); var noInstall = ProfileStore.LoadOrDefault(profile, Path.Combine(fixture, "missing-installation.json"), out _);
        Check(noInstall.Inputs.Count == 3 && noInstall.Outputs.Count == 3, "Missing installation metadata consistently falls back to three inputs and three outputs");
        Install(installation, 2, 2); Write(profile, old); bytes = File.ReadAllText(profile); var over = ProfileStore.LoadOrDefault(profile, installation, out warning);
        Check(over.Inputs.Count == 2 && over.Outputs.Count == 2 && !string.IsNullOrWhiteSpace(warning) && File.ReadAllText(profile) == bytes, "Over-quota scenes are retained on disk and reported instead of silently clipped");
        File.WriteAllText(profile, "{bad JSON"); var corrupt = ProfileStore.LoadOrDefault(profile, installation, out warning);
        Check(corrupt.Inputs.Count == 2 && corrupt.Outputs.Count == 2 && !string.IsNullOrWhiteSpace(warning) && File.ReadAllText(profile) == "{bad JSON", "Corrupt scenes produce installed defaults while preserving the broken original file");
        File.WriteAllText(installation, "{\"InputCount\":4,\"OutputCount\":7}");
        Check(ProfileStore.ReadInstalledCounts(installation) == (4, 7), "Installation file parsing stays case-insensitive");
    }
    private static void Validation()
    {
        foreach (int invalid in new[] { 0, 11, -1 })
        {
            Throws<ArgumentOutOfRangeException>(() => InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(), invalid, 3), $"Input quota {invalid} is rejected");
            Throws<ArgumentOutOfRangeException>(() => InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(), 3, invalid), $"Output quota {invalid} is rejected");
        }
        Throws<InvalidDataException>(() => InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(), 2, 3), "Input shrink cannot silently discard old channels or references");
        Throws<InvalidDataException>(() => InstalledChannelTopology.Expand(MixerConfiguration.CreateDefault(), 3, 2), "Output shrink cannot silently discard old buses or routes");
        var bad = MixerConfiguration.CreateDefault(); bad.Routes[0].OutputId = "missing-output";
        Throws<InvalidDataException>(() => InstalledChannelTopology.Expand(bad, 6, 6), "A broken original route is not hidden by installation expansion");
        string install = Path.Combine(_directory, "invalid-installation.json"); Install(install, 0, 3);
        Throws<InvalidDataException>(() => ProfileStore.ReadInstalledCounts(install), "Invalid file metadata is tested without reading real ProgramData");
    }
    private static MixerConfiguration Rich()
    {
        var c = MixerConfiguration.CreateDefault(3, 3); c.SampleRate = 192000; c.BlockSize = 512; c.ChannelsPerStrip = 4;
        c.Inputs[0].Name = "话筒"; c.Inputs[0].DeviceId = "physical-capture-fixture"; c.Inputs[0].ExpectedDeviceName = "实体话筒"; c.Inputs[0].GainDb = -8.5f; c.Inputs[0].Pan = -.4f; c.Inputs[0].Processing.Compressor.Enabled = true; c.Inputs[1].DeviceFormat.SampleRate = 96000; c.Inputs[1].Muted = true; c.Inputs[2].Solo = true;
        c.Outputs[0].DeviceId = "physical-render-fixture"; c.Outputs[0].DeviceFormat.SampleRate = 192000; c.Outputs[0].GainDb = -5.5f; c.Outputs[0].Limiter = true; c.Outputs[1].BusAddress = "B2"; c.Outputs[1].Exclusive = false;
        c.Effects[0].Enabled = true; foreach (var output in c.Outputs) { output.EffectReturns.Clear(); output.EffectReturns["fx-1"] = -6; }
        c.Inputs[0].EffectSends["fx-1"] = -9; c.Inputs[0].PreFaderEffectSends.Add("fx-1");
        c.Routes = [new() { InputId = "in-1", OutputId = "out-1", Enabled = true, GainDb = -2.5f, ChannelMatrix = [1, 0, 0, 0, 0, .5f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1] }];
        c.Control.Macros.Add(new() { Id = "custom-route-macro", Name = "送往音箱", Actions = [new() { Kind = ControlActionKind.RouteGain, TargetId = "in-1", OutputId = "out-1", Value = -3 }] });
        c.Network.Receivers.Add(new() { Id = "custom-network-input", Enabled = false, TargetInputId = "in-3" }); c.Network.Senders.Add(new() { Id = "custom-network-output", Enabled = false, SourceBusId = "out-3" }); c.Validate(); return c;
    }
    private static bool NewProcessingOff(MixerConfiguration c, int inputs, int outputs) => c.Inputs.Skip(inputs).Select(x => x.Processing).Concat(c.Outputs.Skip(outputs).Select(x => x.Processing)).All(p => !p.Equalizer.Enabled && p.Equalizer.Bands.All(x => !x.Enabled) && !p.Compressor.Enabled && !p.Gate.Enabled && !p.DeEsser.Enabled && !p.NoiseReduction.Enabled && !p.Chorus.Enabled && !p.Pitch.Enabled && !p.Multiband.Enabled && p.Multiband.Bands.All(x => !x.Enabled) && !p.Spatial.Enabled && !p.Mono && !p.InvertLeft && !p.InvertRight && p.StereoWidth == 1 && p.DelayMs == 0);
    private static void Install(string path, int inputs, int outputs) => Write(path, new { schemaVersion = 1, inputCount = inputs, outputCount = outputs });
    private static void Write<T>(string path, T value) => File.WriteAllText(path, Json(value));
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
    private static void Check(bool value, string text) { if (!value) throw new InvalidOperationException(text); Checks.Add(text); }
    private static void Throws<T>(Action action, string text) where T : Exception { try { action(); } catch (T) { Check(true, text); return; } throw new InvalidOperationException(text); }
    private static void Report(Exception? error)
    {
        string? Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
        Write(Path.Combine(_directory, "verification.json"), new { observedAtUtc = DateTime.UtcNow, passed = Checks.Count, failed = error is null ? 0 : 1, error = error?.ToString(), checks = Checks, realUserProfileReadOrWritten = false, realInstallationManifestRead = false, audioDevicesOpened = 0, driverOperations = 0, sources = new[] { "src/Auralis.App/ProfileStore.cs", "src/Auralis.Core/InstalledChannelTopology.cs" }.Select(path => new { path, sha256 = Hash(path) }) });
    }
}
