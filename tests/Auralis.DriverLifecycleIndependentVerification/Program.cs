using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Auralis.DeviceSetup;
using Helper = Auralis.DeviceSetup.Program;

internal static class Program
{
    private static readonly List<string> Checks = [];
    private static readonly List<string> SourceFiles =
    [
        "installer/Auralis.DeviceSetup/DriverLifecycle.cs",
        "installer/Auralis.DeviceSetup/DeviceManager.Lifecycle.cs",
        "installer/Auralis.DeviceSetup/Program.cs",
        "installer/Auralis.DeviceSetup/NativeErrors.cs"
    ];

    private static int Main(string[] args)
    {
        string report = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/driver-lifecycle-independent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        Exception? error = null;
        try { Run(); }
        catch (Exception failure) { error = failure; Console.Error.WriteLine(failure); }
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            timestampUtc = DateTimeOffset.UtcNow,
            passed = Checks.Count, failed = error is null ? 0 : 1, checks = Checks, error = error?.ToString(),
            sourceHashes = SourceFiles.ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))),
            productionCoordinator = true, simulatedBackend = true,
            nativeCallsMade = 0, driverRestartsRequested = 0, deviceChangesMade = 0,
            helperMainInvocations = 0, applicationWindowsOpened = 0, userProfileReadsOrWrites = 0,
            limitation = "Pure receipt/argument/coordinator tests; no native driver lifecycle or elevated broker execution."
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Independent lifecycle: {Checks.Count} passed, {(error is null ? 0 : 1)} failed.");
        return error is null ? 0 : 1;
    }

    private static void Run()
    {
        var irrelevantProblem = DeviceManager.InterpretDriverLifecycleStatus("fixture", 0x8, 52);
        Check(irrelevantProblem.Started && irrelevantProblem.ProblemCode == 0 && irrelevantProblem.Error is null,
            "A healthy DN_STARTED ignores an undefined problem value without DN_HAS_PROBLEM");
        var irrelevantReboot = DeviceManager.InterpretDriverLifecycleStatus("fixture", 0, 14);
        Check(!irrelevantReboot.Started && irrelevantReboot.ProblemCode == 0 && !irrelevantReboot.Error!.Contains("Code 14", StringComparison.Ordinal),
            "A stopped node without DN_HAS_PROBLEM does not invent Code 14 or its reboot meaning");
        var meaningfulProblem = DeviceManager.InterpretDriverLifecycleStatus("fixture", 0x408, 52);
        Check(!meaningfulProblem.Started && meaningfulProblem.ProblemCode == 52 && meaningfulProblem.Error!.Contains("Code 52", StringComparison.Ordinal),
            "A valid problem flag preserves Code 52 even when DN_STARTED is also present");
        var receipt = Receipt(); string original = Json(receipt);
        var read = new Fake(receipt);
        var readResult = DriverLifecycle.Read(receipt, read);
        Check(readResult.AllStarted && read.Events.All(item => !item.StartsWith("restart:")), "Status uses only identity and read backend methods");

        var initialQueryFailure = new Fake(receipt) { FailRead = (id, call) => id == receipt.Devices[1].InstanceId };
        initialQueryFailure.Stopped(receipt.Devices[0], 31);
        Reject(() => DriverLifecycle.Restart(receipt, initialQueryFailure), "An initial status failure rejects the operation");
        Check(initialQueryFailure.Restarts.Count == 0, "An unhealthy first node is not changed before the second initial query succeeds");

        var postQueryFailure = new Fake(receipt) { FailRead = (id, call) => call == 2 };
        postQueryFailure.Stopped(receipt.Devices[0], 52);
        var postFailure = DriverLifecycle.Restart(receipt, postQueryFailure);
        var failedNode = postFailure.Devices[0];
        Check(!postFailure.AllStarted && !failedNode.Started && failedNode.ProblemCode == 52 && failedNode.RestartAttempted,
            "A failed post-restart query keeps the previous native Code 52 and cannot report completion");
        Check(failedNode.Error?.Contains("query fixture", StringComparison.Ordinal) == true, "A failed post-query retains its actual error text");

        var rejectedButStarted = new Fake(receipt);
        rejectedButStarted.Stopped(receipt.Devices[0], 31);
        rejectedButStarted.RestartAction = entry => { rejectedButStarted.Healthy(entry); throw new Win32Exception(5, "restart fixture Windows error 5 (0x00000005)"); };
        var rejectedResult = DriverLifecycle.Restart(receipt, rejectedButStarted);
        Check(rejectedResult.Devices[0].Started && !rejectedResult.AllStarted, "An operation error is not erased even when the final native snapshot is started");
        Check(rejectedResult.Devices[0].Error?.Contains("0x00000005", StringComparison.Ordinal) == true, "The failed native restart's numeric error remains in the result");

        var doubleFailure = new Fake(receipt) { FailRead = (id, call) => call == 2 };
        doubleFailure.Stopped(receipt.Devices[0], 14);
        doubleFailure.RestartAction = _ => throw new Win32Exception(5, "restart fixture error 5");
        var doubleResult = DriverLifecycle.Restart(receipt, doubleFailure);
        Check(!doubleResult.AllStarted && doubleResult.RebootRequired && doubleResult.Devices[0].ProblemCode == 14,
            "Operation plus query failure preserves Code 14 and its required machine restart");
        Check(doubleResult.Devices[0].Error is { } details && details.Contains("restart fixture", StringComparison.Ordinal) && details.Contains("query fixture", StringComparison.Ordinal),
            "Both failures remain observable instead of one replacing the other");

        var disappearance = new Fake(receipt);
        foreach (var entry in receipt.Devices) disappearance.Stopped(entry, 10);
        disappearance.RestartAction = entry =>
        {
            if (entry == receipt.Devices[0]) disappearance.States[entry.InstanceId] = new(entry.InstanceId, false, false, 0, 0, "missing fixture");
            else disappearance.Healthy(entry);
        };
        var disappearanceResult = DriverLifecycle.Restart(receipt, disappearance);
        Check(!disappearanceResult.AllStarted && !disappearanceResult.Devices[0].Present && disappearanceResult.Devices[1].Started,
            "A node disappearing after restart does not hide another node's successful restart");
        Check(disappearance.Restarts.Distinct().Count() == 2 && disappearance.Restarts.Count == 2,
            "Partial failure never triggers a repeated restart of either node");

        var missing = new Fake(receipt);
        missing.States[receipt.Devices[0].InstanceId] = new(receipt.Devices[0].InstanceId, false, false, 0, 0, "missing fixture");
        var missingResult = DriverLifecycle.Restart(receipt, missing);
        Check(!missingResult.AllStarted && missing.Restarts.Count == 0 && !missingResult.Devices[0].RestartAttempted,
            "A missing node stays missing and receives no restart attempt");

        var rebootFlag = new Fake(receipt) { RebootRequired = true };
        var flagResult = DriverLifecycle.Read(receipt, rebootFlag);
        Check(flagResult.AllStarted && flagResult.RebootRequired, "Actual node-running state and native restart-required flag remain distinct");

        foreach (string state in new[] { "planned", "registering" })
        {
            var unfinished = Receipt(); unfinished.TransactionState = state; var backend = new Fake(unfinished);
            Reject(() => DriverLifecycle.Restart(unfinished, backend), $"Restart refuses a {state} installation");
            Check(backend.Events.Count == 0, $"A {state} receipt is rejected before any native boundary");
        }

        foreach (var edit in new Action<DeviceReceipt>[]
        {
            item => item.Devices[0] = item.Devices[0] with { InstanceId = @"ROOT\Foreign\Input01" },
            item => item.Devices[0] = item.Devices[0] with { HardwareId = @"ROOT\ForeignDevice" },
            item => item.Devices[0] = item.Devices[0] with { Role = "bus" },
            item => item.Devices[0] = item.Devices[0] with { Index = 10 },
            item => item.Devices[1] = item.Devices[0],
        })
        {
            var malformed = Receipt(); edit(malformed); var backend = new Fake(malformed);
            bool rejected = false; try { DriverLifecycle.Restart(malformed, backend); } catch (InvalidDataException) { rejected = true; }
            Check(rejected && backend.Events.Count == 0, "Modified receipt identity is rejected before every backend action: " + Checks.Count);
        }
        Check(Json(receipt) == original, "All exercised success and failure cases preserve the caller's receipt");

        foreach (string[] invalid in new[]
        {
            new[] { "--receipt" }, new[] { "--receipt", "--inf" },
            new[] { "--receipt", @"C:\fixture.json", "--receipt", @"C:\other.json" },
            new[] { "receipt", @"C:\fixture.json" }, new[] { "--receipt", @"C:\fixture.json", "--inf", @"C:\foreign.inf" },
            new[] { "--receipt", @"C:\fixture.json", "--test-signed" }, new[] { "--receipt", "relative.json" }
        })
        {
            Reject(() => ValidateArguments(invalid), "The production CLI parser rejects a malformed or expanded lifecycle command: " + Checks.Count);
        }
        Check(ValidateArguments(["--receipt", @"C:\fixture.json"]) == @"C:\fixture.json", "The production argument validators accept only the explicit absolute receipt path");
    }

    private static string ValidateArguments(string[] args)
    {
        var options = (Dictionary<string, string>)Invoke("ParseOptions", (object)args)!;
        Invoke("RequireOnly", options, new[] { "--receipt" });
        return (string)Invoke("RequiredPath", options, "--receipt")!;
    }
    private static object? Invoke(string name, params object?[] args)
    {
        try { return typeof(Helper).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
    private static DeviceReceipt Receipt() { var receipt = Helper.CreatePlan(1, 1); receipt.TransactionState = "complete"; return receipt; }
    private static string Json(DeviceReceipt receipt) => JsonSerializer.Serialize(receipt, Helper.JsonOptions);
    private static void Check(bool valid, string name) { if (!valid) throw new InvalidOperationException(name); Checks.Add(name); }
    private static void Reject(Action action, string name) { try { action(); } catch { Check(true, name); return; } throw new InvalidOperationException(name); }

    private sealed class Fake : IDriverLifecycleBackend
    {
        internal readonly Dictionary<string, DriverDeviceStatus> States = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Events = [], Restarts = [];
        private readonly Dictionary<string, int> reads = new(StringComparer.OrdinalIgnoreCase);
        internal Func<string, int, bool>? FailRead;
        internal Action<DeviceEntry>? RestartAction;
        public bool RebootRequired { get; set; }
        internal Fake(DeviceReceipt receipt) { foreach (var entry in receipt.Devices) Healthy(entry); }
        internal void Healthy(DeviceEntry entry) => States[entry.InstanceId] = new(entry.InstanceId, true, true, 0, 8);
        internal void Stopped(DeviceEntry entry, uint code) => States[entry.InstanceId] = new(entry.InstanceId, true, false, code, 0x400, "Code " + code);
        public void VerifyIdentity(DeviceEntry entry) => Events.Add("verify:" + entry.InstanceId);
        public DriverDeviceStatus ReadStatus(DeviceEntry entry)
        {
            Events.Add("read:" + entry.InstanceId); int call = reads.GetValueOrDefault(entry.InstanceId) + 1; reads[entry.InstanceId] = call;
            if (FailRead?.Invoke(entry.InstanceId, call) == true) throw new InvalidOperationException("query fixture native error 31");
            return States[entry.InstanceId];
        }
        public void Restart(DeviceEntry entry) { Events.Add("restart:" + entry.InstanceId); Restarts.Add(entry.InstanceId); RestartAction?.Invoke(entry); }
    }
}
