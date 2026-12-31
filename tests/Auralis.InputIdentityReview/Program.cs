using System.Security.Cryptography;
using System.Text.Json;
using Auralis.Core;

// Pure data-only routing review. Do not instantiate AudioEngine, enumerate devices,
// create COM/KS clients, or read/write a user's profile from this harness.
internal static class Program
{
    private const string RenderId = "{0.0.0.00000000}.{aabbccdd-1234-5678-9abc-def012345678}";
    private const string CaptureId = "{0.0.1.00000000}.{aabbccdd-1234-5678-9abc-def012345678}";
    private static readonly List<object> Results = [];
    private static int passed, failed;

    private static int Main(string[] args)
    {
        var root = FindWorkspace();
        var implementation = Path.Combine(root, "src", "Auralis.Core", "InputDeviceRouting.cs");
        string hashBefore = Hash(implementation);
        AllInputIndicesAndNamingGenerations();
        MissingExplicitIdentityNegatives();
        ExistingIdentityPrecedenceAndReverseEndpointMigration();
        AliasAmbiguityAndSentinels();
        string hashAfter = Hash(implementation);
        Check("production-source-unchanged-during-review", hashBefore == hashAfter);
        var destination = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine(root, "artifacts", "input-identity-independent-review.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, JsonSerializer.Serialize(new
        {
            mode = "pure-data-input-identity-review", passed, failed,
            source = implementation, sourceSha256 = hashAfter,
            instantiatedAudioEngine = false, enumeratedDevices = false, openedAudioEndpoints = false,
            usedKsQueries = false, accessedUserProfile = false, checks = Results
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Input identity review: {passed} passed, {failed} failed. SHA256 {hashAfter}. Report: {destination}");
        return failed == 0 ? 0 : 1;
    }

    private static void AllInputIndicesAndNamingGenerations()
    {
        var devices = Enumerable.Range(1, 10).SelectMany(index => new[]
        {
            Endpoint($"render-{index}", index % 2 == 0 ? $"播放 (Auralis Input {index:00})" : $"虚拟输入 {index}", false),
            Endpoint($"capture-{index}", $"录音 (Auralis Input {index:00})", true),
            Endpoint($"bus-{index}", $"虚拟总线 {index}", true)
        }).ToArray();
        foreach (int index in Enumerable.Range(1, 10))
        foreach (string alias in new[] { $"虚拟输入 {index}", $"虚拟输入 {index:00}", $"Auralis Input {index:00}", $"播放 （Auralis Input {index:00}）" })
        {
            var input = NewInput(RenderId, alias); input.Name = $"Unrelated microphone label {11 - index}";
            Resolve($"removed-render-{index}-{alias}", input, devices, $"render-{index}");
            input.DeviceId = RenderId.ToUpperInvariant();
            Resolve($"uppercase-guid-{index}-{alias}", input, devices, $"render-{index}");
            input.DeviceId = null;
            Resolve($"automatic-alias-{index}-{alias}", input, devices, $"render-{index}");
            input.DeviceId = CaptureId;
            Reject($"removed-capture-must-not-inherit-{index}-{alias}", input, devices);
        }
    }

    private static void MissingExplicitIdentityNegatives()
    {
        var devices = new[] { Endpoint("render-1", "虚拟输入 1", false) };
        foreach (var invalid in new[]
        {
            "missing-mic", CaptureId, "EXTERNAL", "external ", "default ", "DEFAULT",
            " " + RenderId, RenderId + " ", RenderId + "trailing", RenderId + "\0",
            RenderId.Replace("{aabbccdd", "aabbccdd"), RenderId.Replace("5678", "567g"),
            RenderId.Replace("0.0.0.00000000", "0.0.2.00000000"),
            RenderId.Replace("0.0.0.00000000", "0.0.0.00000001"),
            "{0.0.0.00000000}.{not-a-guid}", "{0.0.0.00000000}.aabbccdd-1234-5678-9abc-def012345678"
        })
            Reject("missing-explicit-invalid-id-" + invalid, NewInput(invalid, "虚拟输入 1"), devices);
        foreach (string? alias in new string?[] { null, "", "USB microphone", "虚拟总线 1", "Auralis Bus 01", "虚拟输入 10", "虚拟输入 11", "虚拟输入 1 extra", "prefix 虚拟输入 1", "虚拟输入 1)" })
            Reject("removed-render-invalid-alias-" + alias, NewInput(RenderId, alias), devices);
        foreach (var invalidTarget in new[]
        {
            devices[0] with { IsVirtual = false }, devices[0] with { IsCapture = true },
            devices[0] with { Name = "虚拟总线 1" }, devices[0] with { Name = "虚拟输入 10" },
            devices[0] with { Name = "USB Microphone", IsVirtual = false, IsCapture = true }
        }) Reject("migration-invalid-target-" + JsonSerializer.Serialize(invalidTarget), NewInput(RenderId, "虚拟输入 1"), [invalidTarget]);
    }

    private static void ExistingIdentityPrecedenceAndReverseEndpointMigration()
    {
        var sameAlias = Endpoint("automatic-target", "虚拟输入 1", false);
        var input = NewInput(RenderId, "虚拟输入 1");
        var explicitCapture = Endpoint(RenderId, "USB Microphone", true) with { IsVirtual = false };
        Resolve("present-explicit-capture-outranks-stale-alias", input, [sameAlias, explicitCapture], RenderId);
        Reject("present-explicit-playback-never-falls-back", input, [sameAlias, explicitCapture with { IsCapture = false }]);
        Reject("present-explicit-bus-never-falls-back", input, [sameAlias, Endpoint(RenderId, "虚拟总线 1", true)]);
        Resolve("present-explicit-other-input-index-outranks-stale-alias", input, [sameAlias, Endpoint(RenderId, "虚拟输入 10", false)], RenderId);
        foreach (int index in Enumerable.Range(1, 10))
        {
            var reverse = Endpoint("legacy-reverse", $"录音 (Auralis Input {index:00})", true);
            var target = Endpoint($"render-{index}", $"虚拟输入 {index}", false);
            input = NewInput("legacy-reverse", $"虚拟输入 {11 - index}");
            var wrongIndex = Endpoint("other-index", $"虚拟输入 {index % 10 + 1}", false);
            Resolve($"known-reverse-migrates-its-actual-index-{index}", input, [wrongIndex, reverse, target], target.Id);
            Reject($"known-reverse-cannot-migrate-to-non-product-{index}", input, [reverse, target with { IsVirtual = false }]);
            Reject($"known-reverse-rejects-ambiguous-peers-{index}", input, [reverse, target, target with { Id = "duplicate" }]);
        }
    }

    private static void AliasAmbiguityAndSentinels()
    {
        var render = Endpoint("render-1", "虚拟输入 1", false);
        var duplicate = Endpoint("duplicate", "播放 (Auralis Input 01)", false);
        Reject("removed-render-rejects-cross-naming-generation-ambiguity", NewInput(RenderId, "虚拟输入 1"), [render, duplicate]);
        Reject("automatic-alias-rejects-cross-naming-generation-ambiguity", NewInput(null, "虚拟输入 1"), [render, duplicate]);
        var microphone = Endpoint("mic", "USB Microphone", true) with { IsVirtual = false };
        Resolve("automatic-physical-alias-preserves-case-insensitive-substring", NewInput(null, "usb micro"), [render, microphone], "mic");
        Reject("automatic-physical-alias-rejects-ambiguity", NewInput(null, "usb micro"), [microphone, microphone with { Id = "mic-2", Name = "USB Microphone Second" }]);
        Reject("automatic-missing-alias-does-not-adopt-default", NewInput(null, null), [microphone with { IsDefault = true }]);
        var devices = new[] { Endpoint("bus-default", "虚拟总线 1", true) with { IsDefault = true }, render with { IsDefault = true }, microphone with { IsDefault = true } };
        Resolve("default-only-physical-capture-not-render-or-product-bus", NewInput("default", "虚拟输入 1"), devices, "mic");
        Reject("default-no-physical-capture-does-not-adopt-product", NewInput("default", "虚拟输入 1"), devices[..2]);
        var external = NewInput("external", "虚拟输入 1");
        var configuration = MixerConfiguration.CreateDefault(1, 1); configuration.Inputs[0] = external;
        Check("external-creates-no-windows-input-binding", InputDeviceRouting.ResolveInputs(configuration, devices).Count == 0);
        Check("external-works-with-an-empty-device-snapshot", InputDeviceRouting.ResolveInputs(configuration, []).Count == 0);
        Reject("external-device-picker-resolution-gives-no-windows-endpoint", external, devices);
    }

    private static InputChannel NewInput(string? id, string? expected) => new() { Id = "in-review", Name = "Independent test input", DeviceId = id, ExpectedDeviceName = expected };
    private static AudioDeviceInfo Endpoint(string id, string name, bool capture) => new(id, name, capture, true, 48000, 2, false);
    private static void Resolve(string name, InputChannel input, IReadOnlyList<AudioDeviceInfo> devices, string expected)
    {
        string before = JsonSerializer.Serialize(input);
        bool success = InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out var reason);
        Check(name, success && device?.Id == expected && reason is null);
        Check(name + "-profile-object-remains-unchanged", JsonSerializer.Serialize(input) == before);
    }
    private static void Reject(string name, InputChannel input, IReadOnlyList<AudioDeviceInfo> devices)
    {
        string before = JsonSerializer.Serialize(input);
        bool success = InputDeviceRouting.TryResolveInputEndpoint(input, devices, out var device, out var reason);
        Check(name, !success && device is null && !string.IsNullOrWhiteSpace(reason));
        Check(name + "-profile-object-remains-unchanged", JsonSerializer.Serialize(input) == before);
    }
    private static void Check(string name, bool condition)
    {
        if (condition) passed++; else { failed++; Console.WriteLine("FAIL " + name); }
        Results.Add(new { name, passed = condition });
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static string FindWorkspace()
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "src", "Auralis.Core", "InputDeviceRouting.cs"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Run this review inside the Auralis workspace.");
    }
}
