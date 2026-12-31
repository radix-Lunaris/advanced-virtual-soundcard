using System.Text.Json;

namespace Auralis.DeviceSetup;

// All adapters below are in-memory. These scenarios never invoke SetupAPI,
// open a device, install a package, or read/write a receipt on disk.
internal static class UpdateVerification
{
    internal static void Run(Action<bool, string> check, Action<Action, string, string?> reject)
    {
        const string previousInf = @"C:\Auralis.Backup-fixture\driver\AuralisCable.inf";
        const string newInf = @"C:\Auralis\driver\AuralisCable.inf";
        DeviceReceipt Previous()
        {
            var value = Program.CreatePlan(2, 2);
            value.TransactionState = "complete";
            value.DriverInfPath = previousInf;
            value.InstalledAtUtc = DateTimeOffset.Parse("2026-12-30T00:00:00Z");
            return value;
        }
        (DeviceReceipt Previous, DeviceReceipt Target, FakeBackend Backend, FakeJournal Journal) Fixture(int inputs = 2, int outputs = 2)
        {
            var previous = Previous();
            var events = new List<string>();
            return (previous, DeviceUpdateTransaction.CreateTarget(previous, inputs, outputs),
                new FakeBackend(previous, events), new FakeJournal(events));
        }
        DeviceReceipt Execute((DeviceReceipt Previous, DeviceReceipt Target, FakeBackend Backend, FakeJournal Journal) value) =>
            DeviceUpdateTransaction.Execute(value.Previous, value.Target, newInf, previousInf, value.Backend, value.Journal);
        string Ids(IEnumerable<DeviceEntry> devices) => string.Join("|", devices.Select(device => device.InstanceId).Order(StringComparer.OrdinalIgnoreCase));

        var original = Previous();
        string originalJson = Serialize(original);
        var grown = DeviceUpdateTransaction.CreateTarget(original, 3, 4);
        check(grown.InputCount == 3 && grown.OutputCount == 4 && grown.Devices.Count == 7 &&
            original.Devices.All(device => grown.Devices.Any(item => item.InstanceId == device.InstanceId && item.HardwareId == device.HardwareId)),
            "Update plans preserve all existing instance/hardware IDs while extending quotas");
        check(Serialize(original) == originalJson, "Creating an update plan leaves the previous receipt unchanged");
        reject(() => DeviceUpdateTransaction.CreateTarget(original, 1, 2), "An input quota reduction is rejected before mutation", null);
        reject(() => DeviceUpdateTransaction.CreateTarget(original, 2, 1), "An output quota reduction is rejected before mutation", null);
        var unfinished = Previous();
        unfinished.TransactionState = "registering";
        reject(() => DeviceUpdateTransaction.CreateTarget(unfinished, 2, 2), "An unfinished installation cannot be treated as an upgrade", null);
        var modified = Previous();
        modified.Devices[0] = modified.Devices[0] with { HardwareId = @"ROOT\ForeignFixture" };
        reject(() => DeviceUpdateTransaction.CreateTarget(modified, 2, 2), "Update planning enforces the original receipt ownership boundary", null);

        var same = Fixture();
        var sameResult = Execute(same);
        check(same.Backend.Registered.Count == 0 && same.Backend.Removed.Count == 0 && same.Backend.Bindings.Count == 1 &&
            same.Backend.Bindings[0].Inf == newInf && same.Backend.Bindings[0].Force && Ids(same.Backend.Bindings[0].Entries) == Ids(same.Previous.Devices),
            "Same-count repair binds the existing nodes with explicit force and never recreates or removes them");
        check(sameResult.TransactionState == "complete" && sameResult.DriverInfPath == newInf &&
            Ids(sameResult.Devices) == Ids(same.Previous.Devices) && same.Journal.Receipts.Count == 1 && same.Journal.Recovery?.State == "bound",
            "Successful repair commits the new receipt and retains recovery until the outer installer commits");
        check(same.Backend.Events.IndexOf("ownership") < same.Backend.Events.IndexOf("recovery") &&
            same.Backend.Events.IndexOf("recovery") < same.Backend.Events.IndexOf("bind:new") &&
            !same.Backend.Events.Contains("delete-recovery"),
            "Ownership is checked before journaling and the durable recovery plan precedes driver mutation");
        check(same.Journal.RecoveryHistory[0].NewInfPath == newInf && same.Journal.RecoveryHistory[0].PreviousInfPath == previousInf &&
            Ids(same.Journal.RecoveryHistory[0].PreviousReceipt.Devices) == Ids(same.Previous.Devices),
            "The pre-mutation journal contains both validated package paths and the previous node plan");
        check(Serialize(same.Previous) == Serialize(Previous()), "Successful repair never mutates the caller's previous receipt");

        var added = Fixture(3, 3);
        added.Backend.RebootOnBind = call => call == 1;
        var addedResult = Execute(added);
        var additions = added.Target.Devices.Where(device => !added.Previous.Devices.Any(old => old.InstanceId == device.InstanceId)).ToArray();
        check(Ids(added.Backend.Registered) == Ids(additions) && added.Backend.Removed.Count == 0 &&
            Ids(added.Backend.Bindings.Single().Entries) == Ids(added.Target.Devices),
            "Quota growth registers only the added channels and binds every preserved/added node");
        check(addedResult.RebootRequired && added.Journal.Receipts.Single().RebootRequired,
            "A successful native update's restart request reaches the persisted receipt");

        var registerRestart = Fixture(3, 3);
        registerRestart.Backend.RebootOnRegisterCall = 1;
        var registerRestartResult = Execute(registerRestart);
        check(registerRestartResult.RebootRequired && registerRestart.Journal.Receipts.Single().RebootRequired &&
            registerRestart.Journal.Recovery?.RebootRequired == true,
            "A restart requested by successful node registration reaches the target receipt and bound recovery result");

        var foreign = Fixture(3, 3);
        foreign.Backend.OwnershipError = new InvalidOperationException("Foreign hardware-ID fixture");
        reject(() => Execute(foreign), "A foreign same-hardware-ID node prevents the transaction", null);
        check(foreign.Backend.Registered.Count == 0 && foreign.Backend.Bindings.Count == 0 && foreign.Backend.Removed.Count == 0 &&
            foreign.Journal.RecoveryHistory.Count == 0 && foreign.Journal.Receipts.Count == 0,
            "Ownership rejection has no device or receipt side effects");

        var registerFailure = Fixture(3, 3);
        registerFailure.Backend.FailRegisterCall = 1;
        reject(() => Execute(registerFailure), "A partial node-registration failure is propagated", null);
        check(registerFailure.Backend.Removed.Count == 1 &&
            registerFailure.Backend.Removed[0].InstanceId == registerFailure.Backend.Registered[0].InstanceId &&
            registerFailure.Backend.Removed.All(device => !registerFailure.Previous.Devices.Any(old => old.InstanceId == device.InstanceId)),
            "Registration rollback removes the attempted new node and never removes an old node");
        check(registerFailure.Backend.Bindings.Count == registerFailure.Previous.Devices.Count &&
            registerFailure.Backend.Bindings.All(binding => binding.Inf == previousInf && binding.Force) &&
            Ids(registerFailure.Backend.Bindings.SelectMany(binding => binding.Entries)) == Ids(registerFailure.Previous.Devices) &&
            registerFailure.Journal.Recovery is null,
            "A failed registration restores the old package on its original nodes");

        var bindFailure = Fixture(3, 3);
        bindFailure.Backend.FailBindCalls.Add(1);
        bindFailure.Backend.RebootOnBind = call => call == 2;
        reject(() => Execute(bindFailure), "A native bind failure cannot be reported as a successful update", null);
        check(bindFailure.Backend.Bindings.Count == 1 + bindFailure.Previous.Devices.Count &&
            bindFailure.Backend.Bindings.Skip(1).All(binding => binding.Inf == previousInf && binding.Force) &&
            Ids(bindFailure.Backend.Bindings.Skip(1).SelectMany(binding => binding.Entries)) == Ids(bindFailure.Previous.Devices),
            "A partially failed package binding forces the old INF back onto every previous node");
        check(Ids(bindFailure.Backend.Removed) == Ids(additions) &&
            bindFailure.Backend.LiveInstances.SetEquals(bindFailure.Previous.Devices.Select(device => device.InstanceId)) &&
            bindFailure.Journal.Receipts.Last().DriverInfPath == previousInf && bindFailure.Journal.Receipts.Last().RebootRequired &&
            bindFailure.Journal.Recovery is null,
            "Complete rollback removes only additions and persists the actual rollback restart request");

        var prefixReboot = Fixture();
        prefixReboot.Backend.FailBindCalls.Add(1);
        prefixReboot.Backend.RebootOnBind = call => call == 1;
        Exception prefixError = Capture(() => Execute(prefixReboot));
        check(prefixReboot.Journal.Receipts.Last().RebootRequired &&
            prefixError.Message.Contains("restart", StringComparison.OrdinalIgnoreCase),
            "A restart requested by a successful prefix survives a later node's binding failure and rollback");

        var previousRestart = Fixture();
        previousRestart.Previous.RebootRequired = true;
        previousRestart.Backend.FailBindCalls.Add(1);
        Exception previousRestartError = Capture(() => Execute(previousRestart));
        check(!previousRestart.Backend.RebootRequired && previousRestart.Journal.Receipts.Last().RebootRequired &&
            previousRestartError.Message.Contains("restart", StringComparison.OrdinalIgnoreCase),
            "Rollback preserves a previous receipt's pending restart when this update reports no new restart");

        var commitFailure = Fixture(3, 3);
        commitFailure.Journal.FailReceiptCall = 1;
        reject(() => Execute(commitFailure), "Receipt commit failure is propagated after restoring the previous installation", null);
        check(commitFailure.Backend.Bindings.Count == 1 + commitFailure.Previous.Devices.Count && commitFailure.Backend.Bindings[1].Inf == previousInf &&
            commitFailure.Journal.Receipts.Last().DriverInfPath == previousInf && commitFailure.Journal.Recovery is null &&
            commitFailure.Backend.LiveInstances.SetEquals(commitFailure.Previous.Devices.Select(device => device.InstanceId)),
            "A failed receipt commit cannot leave the new driver silently installed with an old receipt");

        var boundJournalFailure = Fixture(3, 3);
        boundJournalFailure.Journal.FailRecoveryCall = 2;
        reject(() => Execute(boundJournalFailure), "A failed post-bind recovery checkpoint cannot commit the update", null);
        check(boundJournalFailure.Journal.Receipts.Single().DriverInfPath == previousInf &&
            boundJournalFailure.Backend.LiveInstances.SetEquals(boundJournalFailure.Previous.Devices.Select(device => device.InstanceId)) &&
            boundJournalFailure.Journal.Recovery is null,
            "If the bound checkpoint cannot be saved, the old package and receipt are restored");

        var incomplete = Fixture(3, 3);
        incomplete.Backend.FailBindCalls.UnionWith([1, 2]);
        Exception incompleteError = Capture(() => Execute(incomplete));
        string incompleteDescription = NativeErrors.DescribeException(incompleteError);
        check(incomplete.Journal.Recovery is not null && incomplete.Journal.Recovery.Errors.Count > 0 &&
            incompleteDescription.Contains("recovery", StringComparison.OrdinalIgnoreCase),
            "An old-driver restore failure retains a recovery journal and explicitly reports incomplete rollback");
        check(incomplete.Backend.Removed.All(device => !incomplete.Previous.Devices.Any(old => old.InstanceId == device.InstanceId)) &&
            Ids(incomplete.Journal.Recovery!.PreviousReceipt.Devices) == Ids(incomplete.Previous.Devices),
            "Partial rollback preserves the original nodes and their exact recovery boundary");

        var rollbackPrefixReboot = Fixture();
        rollbackPrefixReboot.Backend.FailBindCalls.UnionWith([1, 2]);
        rollbackPrefixReboot.Backend.RebootOnBind = call => call == 2;
        Capture(() => Execute(rollbackPrefixReboot));
        check(rollbackPrefixReboot.Journal.Recovery?.RebootRequired == true,
            "A restart reported before a rollback node's status failure remains in the recovery journal");

        var removalFailure = Fixture(3, 3);
        removalFailure.Backend.FailBindCalls.Add(1);
        removalFailure.Backend.FailRemoveCall = 1;
        Capture(() => Execute(removalFailure));
        check(removalFailure.Journal.Recovery is not null && removalFailure.Journal.Recovery.Errors.Count > 0 &&
            removalFailure.Backend.Removed.Count == additions.Length,
            "Rollback continues through other additions and retains recovery when one removal fails");

        var rollbackReceiptFailure = Fixture(3, 3);
        rollbackReceiptFailure.Backend.FailBindCalls.Add(1);
        rollbackReceiptFailure.Journal.FailReceiptCall = 1;
        Capture(() => Execute(rollbackReceiptFailure));
        check(rollbackReceiptFailure.Journal.Recovery is not null && rollbackReceiptFailure.Journal.Recovery.Errors.Count > 0 &&
            rollbackReceiptFailure.Backend.LiveInstances.SetEquals(rollbackReceiptFailure.Previous.Devices.Select(device => device.InstanceId)),
            "A restored driver with a failed receipt write still reports recovery required and keeps its journal");

        var journalFailure = Fixture(3, 3);
        journalFailure.Journal.FailRecoveryCall = 1;
        reject(() => Execute(journalFailure), "A recovery journal must be durable before an update may proceed", null);
        check(journalFailure.Backend.Registered.Count == 0 && journalFailure.Backend.Bindings.Count == 0 && journalFailure.Backend.Removed.Count == 0,
            "Initial journal failure never starts native device mutation");

        var outerFailure = Fixture(3, 3);
        Execute(outerFailure);
        DeviceUpdateTransaction.Recover(outerFailure.Journal.Recovery!, outerFailure.Backend, outerFailure.Journal);
        check(outerFailure.Journal.Recovery is null && outerFailure.Journal.Receipts.Last().DriverInfPath == previousInf &&
            outerFailure.Backend.LiveInstances.SetEquals(outerFailure.Previous.Devices.Select(device => device.InstanceId)) &&
            Ids(outerFailure.Backend.Removed) == Ids(additions),
            "A bound update remains recoverable if the outer installer subsequently fails");
        check(outerFailure.Backend.Bindings.Skip(1).All(binding => binding.Inf == previousInf && binding.Force) &&
            Ids(outerFailure.Backend.Bindings.Skip(1).SelectMany(binding => binding.Entries)) == Ids(outerFailure.Previous.Devices),
            "Outer transaction recovery restores every old node without re-registering or removing it");

        var removalRestart = Fixture(3, 3);
        Execute(removalRestart);
        removalRestart.Backend.RebootOnRemoveCall = 1;
        var removalRecovery = Copy(removalRestart.Journal.Recovery!);
        DeviceUpdateTransaction.Recover(removalRecovery, removalRestart.Backend, removalRestart.Journal);
        check(removalRestart.Journal.Recovery is null && removalRecovery.RebootRequired &&
            removalRestart.Journal.Receipts.Last().RebootRequired && removalRestart.Journal.Receipts.Last().DriverInfPath == previousInf,
            "Successful removal's restart request reaches restored receipt and recovery result even when all binds need no restart");

        var historicalRestart = Fixture();
        var historicalJournal = Copy(new DeviceUpdateRecovery
        {
            State = "prepared",
            PreviousReceipt = historicalRestart.Previous,
            TargetReceipt = historicalRestart.Target,
            NewInfPath = newInf,
            PreviousInfPath = previousInf,
            RebootRequired = false
        });
        historicalJournal.PreviousReceipt.RebootRequired = true;
        DeviceUpdateTransaction.Recover(historicalJournal, historicalRestart.Backend, historicalRestart.Journal);
        check(!historicalRestart.Backend.RebootRequired && historicalJournal.RebootRequired &&
            historicalRestart.Journal.Receipts.Last().RebootRequired && historicalRestart.Journal.Recovery is null,
            "Recovery preserves an old receipt's pending restart even when its historical journal omitted the flag");

        var deleteFailure = Fixture(3, 3);
        Execute(deleteFailure);
        deleteFailure.Journal.FailDeleteCall = 1;
        Capture(() => DeviceUpdateTransaction.Recover(Copy(deleteFailure.Journal.Recovery!), deleteFailure.Backend, deleteFailure.Journal));
        check(deleteFailure.Journal.Recovery is not null && deleteFailure.Journal.Recovery.State == "recovery-required" &&
            deleteFailure.Backend.LiveInstances.SetEquals(deleteFailure.Previous.Devices.Select(device => device.InstanceId)),
            "Failure to remove a restored transaction's journal retains a bounded retryable recovery state");
        DeviceUpdateTransaction.Recover(Copy(deleteFailure.Journal.Recovery!), deleteFailure.Backend, deleteFailure.Journal);
        check(deleteFailure.Journal.Recovery is null && deleteFailure.Journal.Receipts.Last().DriverInfPath == previousInf &&
            deleteFailure.Backend.Removed.All(device => !deleteFailure.Previous.Devices.Any(old => old.InstanceId == device.InstanceId)),
            "Recovery can be safely retried from serialized state after its first journal cleanup failed");

        var recoveryTamper = Copy(same.Journal.Recovery!);
        recoveryTamper.PreviousInfPath = "relative/AuralisCable.inf";
        reject(() => DeviceUpdateTransaction.ValidateRecovery(recoveryTamper), "Recovery journals cannot introduce a relative old package path", null);
        recoveryTamper = Copy(same.Journal.Recovery!);
        recoveryTamper.TargetReceipt.Devices[0] = recoveryTamper.TargetReceipt.Devices[0] with { InstanceId = @"ROOT\ForeignFixture" };
        reject(() => DeviceUpdateTransaction.ValidateRecovery(recoveryTamper), "Recovery journals retain exact receipt identity validation", null);

        VerifyInventory(check, reject, Previous());
        VerifyVersions(check, reject);
        check(!DeviceManager.RequiresRestart(0), "No device-install flags imply no restart");
        check(DeviceManager.RequiresRestart(0x80), "DI_NEEDRESTART is preserved even when native removal succeeds");
        check(DeviceManager.RequiresRestart(0x100), "DI_NEEDREBOOT is preserved even when native removal succeeds");
        check(DeviceManager.RequiresRestart(0x180), "Combined restart flags remain a required restart");
        check(!DeviceManager.RequiresRestart(0x40000004), "Unrelated device-install flags never imply a restart");
    }

    private static void VerifyVersions(Action<bool, string> check, Action<Action, string, string?> reject)
    {
        string Inf(string date, string version) => $"[Version]\r\nSignature=\"$Windows NT$\"\r\nDriverVer={date},{version}\r\n";
        string old = Inf("12/30/2026", "0.3.3.0");
        DriverUpdateVersion.AssertForward(old, old);
        check(true, "The same signed DriverVer remains eligible for explicit in-place repair");
        DriverUpdateVersion.AssertForward(old, Inf("12/30/2026", "0.3.4.0"));
        check(true, "A higher driver version on the same date is an eligible update");
        DriverUpdateVersion.AssertForward(old, Inf("12/31/2026", "0.1.0.0"));
        check(true, "Driver update ordering follows Windows date-first ranking");
        reject(() => DriverUpdateVersion.AssertForward(old, Inf("12/29/2026", "1.0.0.0")),
            "An older driver date cannot be hidden by a higher version", "older DriverVer");
        reject(() => DriverUpdateVersion.AssertForward(old, Inf("12/30/2026", "0.3.2.0")),
            "An implicit same-date driver version downgrade is rejected", "older DriverVer");
        reject(() => DriverUpdateVersion.AssertForward(old, "[Manufacturer]\nDriverVer=12/31/2026,0.3.4.0\n"),
            "DriverVer must come from the INF Version section", null);
        reject(() => DriverUpdateVersion.AssertForward(old, old + "DriverVer=12/31/2026,0.3.4.0\n"),
            "Duplicate DriverVer declarations are rejected", null);
        reject(() => DriverUpdateVersion.AssertForward(old, Inf("12/31/2026", "0.3.4")),
            "A driver version requires all four components", null);
        reject(() => DriverUpdateVersion.AssertForward(old, Inf("13/31/2026", "0.3.4.0")),
            "An invalid DriverVer date is rejected", null);
        reject(() => DriverUpdateVersion.AssertForward(old, Inf("12/31/2026", "0.3.65536.0")),
            "DriverVer components cannot exceed the INF WORD limit", null);
        DriverUpdateVersion.AssertForward(old, "[Version]\nDriverVer=12/30/2026,0.3.4.0 ; servicing release\n[Other]\nDriverVer=invalid\n");
        check(true, "DriverVer parsing handles INF comments without accepting other sections");
    }

    private static void VerifyInventory(Action<bool, string> check, Action<Action, string, string?> reject, DeviceReceipt previous)
    {
        var mediaClass = new Guid("4d36e96c-e325-11ce-bfc1-08002be10318");
        var target = DeviceUpdateTransaction.CreateTarget(previous, 3, 3);
        List<DeviceInventoryEntry> Inventory() => previous.Devices.Select(device =>
            new DeviceInventoryEntry(device.InstanceId, mediaClass, [device.HardwareId])).ToList();
        void Validate(List<DeviceInventoryEntry> inventory, bool recovery = false) =>
            DeviceManager.AssertUpdateInventory(previous, target, inventory, recovery);
        var exact = Inventory();
        Validate(exact);
        check(true, "Exact existing nodes in the Media class pass the upgrade inventory policy");
        exact.Add(new DeviceInventoryEntry(@"ROOT\UnrelatedFixture\0000", Guid.Empty, [@"ROOT\UnrelatedFixture"]));
        Validate(exact);
        check(true, "Unrelated devices do not expand or obstruct the update ownership boundary");
        var missing = Inventory();
        missing.RemoveAt(0);
        reject(() => Validate(missing), "A missing receipt-owned node prevents an implicit recreate during update", null);
        var foreign = Inventory();
        foreign.Add(new DeviceInventoryEntry(@"ROOT\ForeignFixture\0000", mediaClass, [previous.Devices[0].HardwareId]));
        reject(() => Validate(foreign), "A foreign instance sharing an updated hardware ID prevents global binding", null);
        var phantom = Inventory();
        phantom.Add(new DeviceInventoryEntry(@"ROOT\ForeignPhantomFixture\0000", mediaClass, [@"ROOT\AuralisCable_Bus10"]));
        reject(() => Validate(phantom), "A same-vendor hardware ID outside current quotas is also rejected", null);
        var wrongClass = Inventory();
        wrongClass[0] = wrongClass[0] with { ClassGuid = Guid.Empty };
        reject(() => Validate(wrongClass), "An old node moved outside the Media class cannot be rebound", null);
        var extraHardwareId = Inventory();
        extraHardwareId[0] = extraHardwareId[0] with { HardwareIds = [previous.Devices[0].HardwareId, @"ROOT\ForeignFixture"] };
        reject(() => Validate(extraHardwareId), "Owned nodes must have exactly their expected single hardware ID", null);
        var occupied = Inventory();
        occupied.Add(new DeviceInventoryEntry(@"ROOT\AuralisCable\Bus10", mediaClass, [@"ROOT\ForeignFixture"]));
        reject(() => Validate(occupied), "A foreign device occupying any reserved stable instance ID is rejected", null);
        var addition = target.Devices.Single(device => device.Role == "bus" && device.Index == 3);
        var existingAddition = Inventory();
        existingAddition.Add(new DeviceInventoryEntry(addition.InstanceId, mediaClass, [addition.HardwareId]));
        reject(() => Validate(existingAddition), "An initial upgrade cannot claim an already existing added channel", null);
        Validate(existingAddition, recovery: true);
        check(true, "Recovery may own an exact journal-listed channel added by this transaction");
        existingAddition[^1] = existingAddition[^1] with { HardwareIds = [@"ROOT\ForeignFixture"] };
        reject(() => Validate(existingAddition, recovery: true), "Recovery cannot remove an added instance whose hardware ID changed", null);
    }

    private static Exception Capture(Action action)
    {
        try { action(); }
        catch (Exception error) { return error; }
        throw new Exception("Expected the update fixture to fail.");
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Program.JsonOptions);
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(Serialize(value), Program.JsonOptions)!;

    private sealed class FakeBackend : IDeviceUpdateBackend
    {
        internal readonly List<string> Events;
        internal readonly List<DeviceEntry> Registered = [];
        internal readonly List<DeviceEntry> Removed = [];
        internal readonly List<(string Inf, DeviceEntry[] Entries, bool Force)> Bindings = [];
        internal readonly HashSet<string> LiveInstances;
        internal readonly HashSet<int> FailBindCalls = [];
        internal Exception? OwnershipError;
        internal int FailRegisterCall;
        internal int FailRemoveCall;
        internal int RebootOnRegisterCall;
        internal int RebootOnRemoveCall;
        internal Func<int, bool> RebootOnBind = _ => false;
        public bool RebootRequired { get; private set; }

        internal FakeBackend(DeviceReceipt previous, List<string> events)
        {
            Events = events;
            LiveInstances = previous.Devices.Select(device => device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        public void AssertUpdateOwnership(DeviceReceipt previous, DeviceReceipt target)
        {
            Events.Add("ownership");
            if (OwnershipError is not null) throw OwnershipError;
        }
        public void Register(DeviceEntry entry)
        {
            Events.Add("register");
            Registered.Add(entry);
            LiveInstances.Add(entry.InstanceId); // Register may throw after Windows created the node.
            RebootRequired |= Registered.Count == RebootOnRegisterCall;
            if (Registered.Count == FailRegisterCall) throw new InvalidOperationException("Registration fixture failed after creating a node.");
        }
        public bool BindDriver(string infPath, IReadOnlyList<DeviceEntry> entries, bool force)
        {
            Bindings.Add((infPath, entries.ToArray(), force));
            Events.Add(infPath.Contains("Backup", StringComparison.Ordinal) ? "bind:old" : "bind:new");
            bool reboot = RebootOnBind(Bindings.Count);
            RebootRequired |= reboot;
            if (FailBindCalls.Contains(Bindings.Count)) throw new InvalidOperationException("Binding fixture failure " + Bindings.Count);
            return reboot;
        }
        public void Remove(DeviceEntry entry)
        {
            Events.Add("remove");
            Removed.Add(entry);
            if (Removed.Count == FailRemoveCall) throw new InvalidOperationException("Removal fixture failure.");
            LiveInstances.Remove(entry.InstanceId);
            RebootRequired |= Removed.Count == RebootOnRemoveCall;
        }
    }

    private sealed class FakeJournal(List<string> events) : IDeviceUpdateJournal
    {
        internal readonly List<DeviceReceipt> Receipts = [];
        internal readonly List<DeviceUpdateRecovery> RecoveryHistory = [];
        internal DeviceUpdateRecovery? Recovery;
        internal int FailReceiptCall;
        internal int FailRecoveryCall;
        internal int FailDeleteCall;
        private int receiptCalls;
        private int recoveryCalls;
        private int deleteCalls;

        public void SaveRecovery(DeviceUpdateRecovery recovery)
        {
            events.Add("recovery");
            if (++recoveryCalls == FailRecoveryCall) throw new IOException("Recovery journal fixture failure.");
            Recovery = Copy(recovery);
            RecoveryHistory.Add(Copy(recovery));
        }
        public void SaveReceipt(DeviceReceipt receipt)
        {
            events.Add("receipt");
            if (++receiptCalls == FailReceiptCall) throw new IOException("Receipt commit fixture failure.");
            Receipts.Add(Copy(receipt));
        }
        public void DeleteRecovery()
        {
            events.Add("delete-recovery");
            if (++deleteCalls == FailDeleteCall) throw new IOException("Recovery journal cleanup fixture failure.");
            Recovery = null;
        }
    }
}
