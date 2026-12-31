using System.Text.Json;
using Auralis.Core;

int passed = 0, failed = 0;
var checks = new List<object>();
var temporaryRoot = Path.Combine(Path.GetTempPath(), "Auralis-SystemAudioRouting-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporaryRoot);
var roles = Enum.GetValues<SystemAudioRole>();
int fixtureNumber = 0;
void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
void Test(string name, Action body)
{
    try { body(); passed++; checks.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; checks.Add(new { name, passed = false, error = error.ToString() }); Console.WriteLine("FAIL " + name + ": " + error.Message); }
}
void Reject(Action body, string message) { try { body(); } catch { return; } throw new InvalidOperationException(message); }
(FakePolicy Policy, SystemAudioRouting Routing, string Receipt) Fixture()
{
    var policy = new FakePolicy(); var receipt = Path.Combine(temporaryRoot, "receipt-" + ++fixtureNumber + ".json");
    policy.ReceiptPath = receipt;
    return (policy, new SystemAudioRouting(policy, receipt), receipt);
}
void CheckOriginal(FakePolicy policy)
{
    foreach (var role in roles) Check(policy.Defaults[role] == FakePolicy.Original(role), "Did not restore " + role);
}

try
{
    Test("Construction and status never alter system defaults", () =>
    {
        var f = Fixture(); var state = f.Routing.GetStatus();
        Check(!state.IsActive && !state.HasRecoveryReceipt && f.Policy.Calls.Count == 0, "Read path changed defaults");
        Check(!File.Exists(f.Receipt), "Read path created recovery receipt");
    });
    Test("Enable takes all three render roles with a durable receipt", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1");
        Check(roles.All(role => f.Policy.Defaults[role] == "virtual-input-1"), "Not every render role was routed");
        var state = f.Routing.GetStatus();
        Check(state.IsActive && state.TargetDeviceId == "virtual-input-1" && state.ActiveRoles.Count == 3 && state.HasRecoveryReceipt, "Status does not describe actual defaults");
        Check(File.Exists(f.Receipt), "No recovery receipt was persisted");
        Check(f.Policy.ReceiptExistedBeforeEverySet, "Default changed before recovery receipt was durable");
    });
    Test("Disable restores each distinct original role", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); var result = f.Routing.Restore(); CheckOriginal(f.Policy);
        Check(result.Errors.Count == 0 && result.RestoredRoles.Count == 3, "Successful restore reported errors");
        Check(!f.Routing.GetStatus().IsActive && !f.Routing.GetStatus().HasRecoveryReceipt && !File.Exists(f.Receipt), "Restored receipt was left active");
    });
    Test("Repeated enable of same target preserves originals", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); var calls = f.Policy.Calls.Count;
        f.Routing.Enable("virtual-input-1");
        Check(f.Policy.Calls.Count == calls, "Idempotent enable repeated OS writes");
        f.Routing.Restore(); CheckOriginal(f.Policy);
    });
    Test("Existing target defaults are not replaced on restore", () =>
    {
        var f = Fixture(); f.Policy.Defaults[SystemAudioRole.Communications] = "virtual-input-1";
        f.Routing.Enable("virtual-input-1"); f.Routing.Restore();
        Check(f.Policy.Defaults[SystemAudioRole.Console] == FakePolicy.Original(SystemAudioRole.Console), "Console was not restored");
        Check(f.Policy.Defaults[SystemAudioRole.Communications] == "virtual-input-1", "Preexisting user default was overwritten");
        Check(!f.Policy.Calls.Any(call => call.Role == SystemAudioRole.Communications), "Already-default role was needlessly rewritten");
    });
    Test("Target must be an active render device", () =>
    {
        var f = Fixture(); Reject(() => f.Routing.Enable("offline"), "Offline target accepted");
        Check(f.Policy.Calls.Count == 0 && !File.Exists(f.Receipt), "Invalid target altered defaults");
    });
    Test("Invalid target identifiers fail without writes", () =>
    {
        foreach (string target in new[] { "", " ", "\0", "bad\0device" })
        { var f = Fixture(); Reject(() => f.Routing.Enable(target), "Invalid target accepted"); Check(f.Policy.Calls.Count == 0, "Invalid target made writes"); }
    });
    Test("Mid-enable failure restores earlier changed roles", () =>
    {
        var f = Fixture(); f.Policy.FailSet = (id, role) => id == "virtual-input-1" && role == SystemAudioRole.Multimedia;
        Reject(() => f.Routing.Enable("virtual-input-1"), "Setter failure hidden");
        CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Fully rolled back receipt remained");
    });
    Test("Default-query failures occur before takeover writes", () =>
    {
        var f = Fixture(); f.Policy.FailGet = role => role == SystemAudioRole.Multimedia;
        Reject(() => f.Routing.Enable("virtual-input-1"), "Default-query failure hidden");
        Check(f.Policy.Calls.Count == 0 && !File.Exists(f.Receipt), "Partial original-default snapshot caused writes");
    });
    Test("Setter success is checked against actual default state", () =>
    {
        var f = Fixture(); f.Policy.IgnoreSet = (id, role) => id == "virtual-input-1" && role == SystemAudioRole.Multimedia;
        Reject(() => f.Routing.Enable("virtual-input-1"), "Setter success with unchanged default was falsely accepted");
        CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Unapplied takeover left recovery ownership");
    });
    Test("Setter failure after changing a role still rolls that role back", () =>
    {
        var f = Fixture(); f.Policy.FailAfterSet = (id, role) => id == "virtual-input-1" && role == SystemAudioRole.Multimedia;
        Reject(() => f.Routing.Enable("virtual-input-1"), "Post-change setter failure hidden");
        CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Post-change failure lost rollback cleanup");
    });
    Test("Failed rollback retains receipt for later recovery", () =>
    {
        var f = Fixture(); f.Policy.FailSet = (id, role) => role == SystemAudioRole.Multimedia && id == "virtual-input-1" || role == SystemAudioRole.Console && id == FakePolicy.Original(role);
        Reject(() => f.Routing.Enable("virtual-input-1"), "Setter failure hidden");
        Check(File.Exists(f.Receipt) && f.Policy.Defaults[SystemAudioRole.Console] == "virtual-input-1", "Unrestored role lost its recovery receipt");
        f.Policy.FailSet = null; f.Routing.Restore(); CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Recovery did not clear receipt");
    });
    Test("User changes outside Auralis survive disable", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); f.Policy.Defaults[SystemAudioRole.Multimedia] = "user-other-speaker";
        var result = f.Routing.Restore();
        Check(f.Policy.Defaults[SystemAudioRole.Multimedia] == "user-other-speaker", "A user override was overwritten");
        Check(f.Policy.Defaults[SystemAudioRole.Console] == FakePolicy.Original(SystemAudioRole.Console), "Unchanged role was not restored");
        Check(result.SkippedRoles.Contains(SystemAudioRole.Multimedia), "Skipped override was not reported");
        Check(!File.Exists(f.Receipt), "Completed/skipped roles left a stale receipt");
    });
    Test("Status reflects outside user overrides", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); f.Policy.Defaults[SystemAudioRole.Console] = "user-other-speaker";
        var state = f.Routing.GetStatus(); Check(state.ActiveRoles.Count == 2 && !state.ActiveRoles.Contains(SystemAudioRole.Console), "Status reports requested defaults as actual");
    });
    Test("Unavailable original device is never set and remains recoverable", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); var original = FakePolicy.Original(SystemAudioRole.Console); f.Policy.Active.Remove(original);
        var calls = f.Policy.Calls.Count; var result = f.Routing.Restore();
        Check(f.Policy.Defaults[SystemAudioRole.Console] == "virtual-input-1", "Restore selected an unavailable endpoint");
        Check(!f.Policy.Calls.Skip(calls).Any(call => call.DeviceId == original), "Unavailable endpoint was passed to native setter");
        Check(result.Errors.Count > 0 && File.Exists(f.Receipt), "Offline original lost recovery data");
        f.Policy.Active.Add(original); f.Routing.Restore(); CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Reconnect did not complete recovery");
    });
    Test("Fresh instance recovers defaults after a crash", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1");
        var recovered = new SystemAudioRouting(f.Policy, f.Receipt);
        Check(recovered.GetStatus().HasRecoveryReceipt && recovered.GetStatus().ActiveRoles.Count == 3, "Crash receipt was not loaded");
        recovered.Restore(); CheckOriginal(f.Policy); Check(!File.Exists(f.Receipt), "Recovered receipt remained");
    });
    Test("Preconstructed second instance cannot overwrite original receipt ownership", () =>
    {
        var f = Fixture(); var second = new SystemAudioRouting(f.Policy, f.Receipt);
        f.Routing.Enable("virtual-input-1"); var originalReceipt = File.ReadAllText(f.Receipt); var calls = f.Policy.Calls.Count;
        second.Enable("virtual-input-1");
        Check(File.ReadAllText(f.Receipt) == originalReceipt && f.Policy.Calls.Count == calls, "Second instance replaced captured originals");
        second.Restore(); CheckOriginal(f.Policy);
        Check(!f.Routing.GetStatus().HasRecoveryReceipt && !f.Routing.GetStatus().IsActive, "First instance kept stale receipt ownership after cross-instance restore");
    });
    Test("Malformed receipt cannot change any system default", () =>
    {
        foreach (var json in new[] { "not json", "{}", "null", "[]", "{\"version\":999,\"targetDeviceId\":\"virtual-input-1\",\"roles\":[]}", new string('x', 32769) })
        {
            var f = Fixture(); File.WriteAllText(f.Receipt, json);
            try { var recovery = new SystemAudioRouting(f.Policy, f.Receipt); recovery.Restore(); } catch { }
            Check(f.Policy.Calls.Count == 0, "Malformed receipt caused writes");
            Check(File.ReadAllText(f.Receipt) == json, "Malformed receipt was modified or deleted");
        }
    });
    Test("Receipt write failure happens before the first default change", () =>
    {
        var f = Fixture(); var impossible = Path.Combine(temporaryRoot, "directory-is-a-file-" + ++fixtureNumber); File.WriteAllText(impossible, "sentinel");
        var routing = new SystemAudioRouting(f.Policy, Path.Combine(impossible, "receipt.json"));
        Reject(() => routing.Enable("virtual-input-1"), "Receipt failure was ignored"); Check(f.Policy.Calls.Count == 0, "Defaults changed without a durable receipt");
    });
    Test("Restore is idempotent after successful cleanup", () =>
    {
        var f = Fixture(); f.Routing.Enable("virtual-input-1"); f.Routing.Restore(); var calls = f.Policy.Calls.Count; f.Routing.Restore();
        Check(f.Policy.Calls.Count == calls, "Second restore rewrote defaults"); CheckOriginal(f.Policy);
    });
}
finally
{
    var destination = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/system-audio-routing-verification.json");
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    File.WriteAllText(destination, JsonSerializer.Serialize(new { passed, failed, realSystemDefaultsChanged = false, realAudioEndpointsOpened = 0, backend = "deterministic fake", checks }, new JsonSerializerOptions { WriteIndented = true }));
    Directory.Delete(temporaryRoot, true);
}
Console.WriteLine($"System audio routing: {passed} passed, {failed} failed. No real defaults changed.");
return failed == 0 ? 0 : 1;

sealed class FakePolicy : ISystemAudioEndpointPolicy
{
    public static string Original(SystemAudioRole role) => "original-" + role;
    public Dictionary<SystemAudioRole, string?> Defaults { get; } = Enum.GetValues<SystemAudioRole>().ToDictionary(role => role, role => (string?)Original(role));
    public HashSet<string> Active { get; } = new(Enum.GetValues<SystemAudioRole>().Select(Original).Concat(["virtual-input-1", "virtual-input-2", "user-other-speaker"]), StringComparer.Ordinal);
    public List<(string DeviceId, SystemAudioRole Role)> Calls { get; } = [];
    public Func<string, SystemAudioRole, bool>? FailSet { get; set; }
    public Func<string, SystemAudioRole, bool>? IgnoreSet { get; set; }
    public Func<string, SystemAudioRole, bool>? FailAfterSet { get; set; }
    public Func<SystemAudioRole, bool>? FailGet { get; set; }
    public string? ReceiptPath { get; set; }
    public bool ReceiptExistedBeforeEverySet { get; private set; } = true;
    public string? GetDefaultRenderDevice(SystemAudioRole role)
    {
        if (FailGet?.Invoke(role) == true) throw new InvalidOperationException("Controlled default-query failure");
        return Defaults[role];
    }
    public bool IsActiveRenderDevice(string id) => Active.Contains(id);
    public void SetDefaultRenderDevice(string id, SystemAudioRole role)
    {
        ReceiptExistedBeforeEverySet &= ReceiptPath is not null && File.Exists(ReceiptPath);
        Calls.Add((id, role));
        if (FailSet?.Invoke(id, role) == true) throw new InvalidOperationException($"Controlled default setter failure: {id}/{role}");
        if (!Active.Contains(id)) throw new InvalidOperationException("Attempt to set an inactive endpoint");
        if (IgnoreSet?.Invoke(id, role) != true) Defaults[role] = id;
        if (FailAfterSet?.Invoke(id, role) == true) throw new InvalidOperationException("Controlled setter failure after an actual change");
    }
}
