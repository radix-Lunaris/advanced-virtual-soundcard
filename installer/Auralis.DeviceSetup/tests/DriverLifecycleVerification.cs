using System.Text.Json;

namespace Auralis.DeviceSetup;

// In-memory service boundaries only: this suite never opens devices or changes the host.
internal static class DriverLifecycleVerification
{
    internal static void Run(Action<bool, string> check, Action<Action, string, string?> reject)
    {
        var undefinedProblem = DeviceManager.InterpretDriverLifecycleStatus("fixture", 8, 52);
        check(undefinedProblem.Started && undefinedProblem.ProblemCode == 0 && undefinedProblem.Error is null,
            "A healthy CM status ignores the undefined problem output without DN_HAS_PROBLEM");
        var undefinedReboot = DeviceManager.InterpretDriverLifecycleStatus("fixture", 0, 14);
        check(!undefinedReboot.Started && undefinedReboot.ProblemCode == 0 && !undefinedReboot.Error!.Contains("Code 14"),
            "An unstarted CM status without DN_HAS_PROBLEM cannot invent a reboot requirement");
        var definedProblem = DeviceManager.InterpretDriverLifecycleStatus("fixture", 0x408, 52);
        check(!definedProblem.Started && definedProblem.ProblemCode == 52 && definedProblem.Error!.Contains("Code 52"),
            "A valid CM problem remains authoritative even with DN_STARTED set");
        static DeviceReceipt Receipt(int inputs = 1, int outputs = 1)
        {
            var receipt = Program.CreatePlan(inputs, outputs);
            receipt.TransactionState = "complete";
            return receipt;
        }
        static string Serialize(DeviceReceipt receipt) => JsonSerializer.Serialize(receipt, Program.JsonOptions);
        var receipt = Receipt();
        var read = new FakeBackend(receipt);
        var readResult = DriverLifecycle.Read(receipt, read);
        check(readResult.AllStarted && !readResult.RebootRequired && readResult.Devices.Count == 2,
            "Driver status reports all healthy exact receipt nodes");
        check(read.Restarted.Count == 0 && read.Events.All(item => !item.StartsWith("restart:")),
            "Read-only driver status never requests a device restart");
        check(receipt.Devices.All(entry => read.Verified.Contains(entry.InstanceId)),
            "Read-only status verifies ownership of every requested node");

        var healthy = new FakeBackend(receipt);
        string before = Serialize(receipt);
        var healthyResult = DriverLifecycle.Restart(receipt, healthy);
        check(healthyResult.AllStarted && healthy.Restarted.Count == 0 && healthyResult.Devices.All(item => !item.RestartAttempted),
            "Restart leaves healthy devices running and marks no attempted change");
        check(Serialize(receipt) == before, "Read and restart leave the installation receipt unchanged");

        var stopped = new FakeBackend(receipt);
        foreach (var entry in receipt.Devices) stopped.Set(entry, present: true, started: false, problem: 52, status: 0x400);
        stopped.OnRestart = entry => stopped.Set(entry, present: true, started: true, problem: 0, status: 8);
        var stoppedResult = DriverLifecycle.Restart(receipt, stopped);
        check(stoppedResult.AllStarted && stoppedResult.Devices.All(item => item.Started && item.ProblemCode == 0),
            "Successful ordinary device restarts report the post-operation running state");
        check(stopped.Restarted.Count == 2 && stopped.Restarted.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
            "Each unhealthy installed node receives at most one restart request");
        check(stoppedResult.Devices.All(item => item.RestartAttempted),
            "Successful retries retain the per-device attempted marker");
        int firstRestart = stopped.Events.FindIndex(item => item.StartsWith("restart:"));
        check(firstRestart >= receipt.Devices.Count && receipt.Devices.All(entry => stopped.Events.IndexOf("verify:" + entry.InstanceId) < firstRestart),
            "All receipt identities are checked before the first device change");

        var mixed = new FakeBackend(receipt);
        mixed.Set(receipt.Devices[0], present: true, started: false, problem: 31, status: 0x400);
        mixed.OnRestart = entry => mixed.Set(entry, present: true, started: true, problem: 0, status: 8);
        var mixedResult = DriverLifecycle.Restart(receipt, mixed);
        check(mixedResult.AllStarted && mixed.Restarted.SequenceEqual(new[] { receipt.Devices[0].InstanceId }),
            "A mixed inventory restarts only its unhealthy node");
        check(mixedResult.Devices.Single(item => item.InstanceId == receipt.Devices[0].InstanceId).RestartAttempted &&
            !mixedResult.Devices.Single(item => item.InstanceId == receipt.Devices[1].InstanceId).RestartAttempted,
            "Attempt markers distinguish changed and untouched devices");

        var absent = new FakeBackend(receipt);
        absent.Set(receipt.Devices[0], present: false, started: false, problem: 0, status: 0);
        var absentResult = DriverLifecycle.Restart(receipt, absent);
        check(!absentResult.AllStarted && absent.Restarted.Count == 0,
            "A missing device is reported unavailable without recreating or restarting it");
        check(!absentResult.Devices[0].Present && !absentResult.Devices[0].RestartAttempted,
            "A missing receipt node retains its explicit absent state");

        var rejected = new FakeBackend(receipt) { RejectIdentity = receipt.Devices[1].InstanceId };
        rejected.Set(receipt.Devices[0], present: true, started: false, problem: 52, status: 0x400);
        reject(() => DriverLifecycle.Restart(receipt, rejected),
            "A foreign second identity rejects the entire restart before any device is changed", "identity fixture");
        check(rejected.Restarted.Count == 0, "Ownership failure cannot leave a partially restarted first node");

        var invalidReceipt = Receipt();
        invalidReceipt.Devices[0] = invalidReceipt.Devices[0] with { HardwareId = @"ROOT\ForeignFixture" };
        var invalid = new FakeBackend(invalidReceipt);
        reject(() => DriverLifecycle.Read(invalidReceipt, invalid), "Read status rejects a modified receipt", null);
        reject(() => DriverLifecycle.Restart(invalidReceipt, invalid), "Restart rejects a modified receipt", null);
        check(invalid.Events.Count == 0, "Receipt validation precedes every backend call");
        var unfinishedReceipt = Receipt();
        unfinishedReceipt.TransactionState = "registering";
        var unfinished = new FakeBackend(unfinishedReceipt);
        reject(() => DriverLifecycle.Restart(unfinishedReceipt, unfinished),
            "An interrupted installation is not treated as an ordinary driver retry", "Finish");
        check(unfinished.Events.Count == 0, "An unfinished receipt cannot trigger a native device operation");

        var blocked = new FakeBackend(receipt);
        foreach (var entry in receipt.Devices) blocked.Set(entry, present: true, started: false, problem: 52, status: 0x400);
        blocked.OnRestart = entry =>
        {
            if (entry == receipt.Devices[0]) throw new InvalidOperationException("native restart fixture Windows error 5");
            blocked.Set(entry, present: true, started: true, problem: 0, status: 8);
        };
        var blockedResult = DriverLifecycle.Restart(receipt, blocked);
        var blockedNode = blockedResult.Devices.Single(item => item.InstanceId == receipt.Devices[0].InstanceId);
        check(!blockedResult.AllStarted && blockedNode.ProblemCode == 52 && !blockedNode.Started,
            "A failed restart retains the actual Code 52 rather than claiming the driver loaded");
        check(blockedNode.RestartAttempted && blockedNode.Error?.Contains("native restart fixture", StringComparison.Ordinal) == true,
            "A failed native operation retains its detailed error and attempted marker");
        check(blocked.Restarted.Count == 2 && blockedResult.Devices.Single(item => item.InstanceId == receipt.Devices[1].InstanceId).Started,
            "One rejected node does not prevent the other unhealthy node's single normal retry");
        var lostQuery = new FakeBackend(receipt);
        lostQuery.Set(receipt.Devices[0], present: true, started: false, problem: 52, status: 0x400);
        lostQuery.OnRestart = entry => lostQuery.FailReadsFor = entry.InstanceId;
        var lostQueryResult = DriverLifecycle.Restart(receipt, lostQuery);
        check(!lostQueryResult.AllStarted && !lostQueryResult.Devices[0].Started && lostQueryResult.Devices[0].ProblemCode == 52 &&
            lostQueryResult.Devices[0].RestartAttempted && lostQueryResult.Devices[0].Error?.Contains("query fixture", StringComparison.Ordinal) == true,
            "A failed post-retry query preserves the last known problem and reports uncertain load state");

        var stillStopped = new FakeBackend(receipt);
        stillStopped.Set(receipt.Devices[0], present: true, started: false, problem: 0, status: 0);
        var stillStoppedResult = DriverLifecycle.Restart(receipt, stillStopped);
        check(!stillStoppedResult.AllStarted && stillStopped.Restarted.Count == 1 && !stillStoppedResult.Devices[0].Started,
            "A successful request alone does not prove the device started");

        var needsRestart = new FakeBackend(receipt);
        needsRestart.Set(receipt.Devices[0], present: true, started: false, problem: 14, status: 0x400);
        var needsRestartResult = DriverLifecycle.Restart(receipt, needsRestart);
        check(!needsRestartResult.AllStarted && needsRestartResult.RebootRequired && needsRestartResult.Devices[0].ProblemCode == 14,
            "Current Code 14 remains unavailable and explicitly requires a Windows restart");
        var flagRestart = new FakeBackend(receipt) { RebootRequired = true };
        var flagRestartResult = DriverLifecycle.Restart(receipt, flagRestart);
        check(flagRestartResult.RebootRequired, "Native restart-required flags reach the result");

        var twentyReceipt = Receipt(10, 10);
        var twenty = new FakeBackend(twentyReceipt);
        foreach (var entry in twentyReceipt.Devices) twenty.Set(entry, present: true, started: false, problem: 10, status: 0x400);
        twenty.OnRestart = entry => twenty.Set(entry, present: true, started: true, problem: 0, status: 8);
        var twentyResult = DriverLifecycle.Restart(twentyReceipt, twenty);
        check(twentyResult.AllStarted && twentyResult.Devices.Count == 20 && twenty.Restarted.Count == 20 && twenty.Restarted.Distinct().Count() == 20,
            "The maximum ten-by-ten installation retains bounded one-shot retries");
        check(Serialize(receipt) == before, "All driver lifecycle outcomes preserve caller receipt bytes semantically");
    }

    private sealed class FakeBackend : IDriverLifecycleBackend
    {
        private readonly Dictionary<string, DriverDeviceStatus> states = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Events = [];
        internal readonly List<string> Verified = [];
        internal readonly List<string> Restarted = [];
        internal string? RejectIdentity { get; set; }
        internal string? FailReadsFor { get; set; }
        internal Action<DeviceEntry>? OnRestart { get; set; }
        public bool RebootRequired { get; set; }

        internal FakeBackend(DeviceReceipt receipt)
        {
            foreach (var entry in receipt.Devices) Set(entry, present: true, started: true, problem: 0, status: 8);
        }

        internal void Set(DeviceEntry entry, bool present, bool started, uint problem, uint status) =>
            states[entry.InstanceId] = new(entry.InstanceId, present, started, problem, status);

        public void VerifyIdentity(DeviceEntry entry)
        {
            Events.Add("verify:" + entry.InstanceId);
            if (entry.InstanceId == RejectIdentity) throw new InvalidOperationException("identity fixture does not match");
            Verified.Add(entry.InstanceId);
        }
        public DriverDeviceStatus ReadStatus(DeviceEntry entry)
        {
            Events.Add("read:" + entry.InstanceId);
            if (entry.InstanceId == FailReadsFor) throw new InvalidOperationException("query fixture cannot read state");
            return states[entry.InstanceId];
        }
        public void Restart(DeviceEntry entry)
        {
            Events.Add("restart:" + entry.InstanceId);
            Restarted.Add(entry.InstanceId);
            OnRestart?.Invoke(entry);
        }
    }
}
