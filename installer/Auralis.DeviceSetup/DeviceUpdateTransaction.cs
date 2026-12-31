namespace Auralis.DeviceSetup;

// This transaction never deletes a device from the previous receipt. The native
// updater operates by hardware ID, so ownership is checked across all classes
// (including non-present nodes) before the first journal or device mutation.
internal interface IDeviceUpdateBackend
{
    bool RebootRequired => false;
    void AssertUpdateOwnership(DeviceReceipt previous, DeviceReceipt target);
    void Register(DeviceEntry entry);
    bool BindDriver(string infPath, IReadOnlyList<DeviceEntry> entries, bool force);
    void Remove(DeviceEntry entry);
}

internal interface IDeviceUpdateJournal
{
    void SaveRecovery(DeviceUpdateRecovery recovery);
    void SaveReceipt(DeviceReceipt receipt);
    void DeleteRecovery();
}

internal sealed class DeviceUpdateRecovery
{
    public int SchemaVersion { get; set; } = 1;
    public string State { get; set; } = "prepared";
    public DeviceReceipt PreviousReceipt { get; set; } = new();
    public DeviceReceipt TargetReceipt { get; set; } = new();
    public string NewInfPath { get; set; } = "";
    public string PreviousInfPath { get; set; } = "";
    public bool RebootRequired { get; set; }
    public List<string> Errors { get; set; } = [];
}

internal static class DeviceUpdateTransaction
{
    internal static DeviceReceipt CreateTarget(DeviceReceipt previous, int inputs, int outputs)
    {
        Program.ValidateReceipt(previous);
        if (previous.TransactionState != "complete")
            throw new InvalidDataException("Only a complete installation can be updated. Recover the previous installation first.");
        if (inputs < previous.InputCount || outputs < previous.OutputCount)
            throw new InvalidOperationException("An in-place update cannot reduce installed channel counts. Preserve or increase both input and output quotas.");
        return Program.CreatePlan(inputs, outputs);
    }

    internal static DeviceReceipt Execute(DeviceReceipt previous, DeviceReceipt target, string newInf, string previousInf,
        IDeviceUpdateBackend backend, IDeviceUpdateJournal journal)
    {
        ValidatePlan(previous, target);
        backend.AssertUpdateOwnership(previous, target);
        var recovery = new DeviceUpdateRecovery
        {
            PreviousReceipt = Clone(previous), TargetReceipt = Clone(target),
            NewInfPath = newInf, PreviousInfPath = previousInf
        };
        // A failure here is deliberately outside the mutation/rollback block.
        journal.SaveRecovery(recovery);
        var additions = target.Devices.Where(entry => !previous.Devices.Any(old =>
            old.InstanceId.Equals(entry.InstanceId, StringComparison.OrdinalIgnoreCase))).ToArray();
        var attemptedAdditions = new List<DeviceEntry>();
        try
        {
            foreach (var entry in additions)
            {
                // Register may create a node before reporting an error.
                attemptedAdditions.Add(entry);
                backend.Register(entry);
            }
            // FORCE is confined to a verified, receipt-scoped update or rollback.
            // It also permits repairing the currently installed driver version.
            target.RebootRequired = backend.BindDriver(newInf, target.Devices, force: true) || backend.RebootRequired;
            target.DriverInfPath = newInf;
            target.InstalledAtUtc = DateTimeOffset.UtcNow;
            target.TransactionState = "complete";
            recovery.TargetReceipt = Clone(target);
            recovery.RebootRequired = target.RebootRequired;
            recovery.State = "bound";
            journal.SaveRecovery(recovery);
            journal.SaveReceipt(target);
            // The enclosing installer commits its files/manifest/registration
            // before complete-update removes this journal. Until then it can
            // recover even when driver binding itself succeeded.
            return target;
        }
        catch (Exception updateError)
        {
            recovery.RebootRequired |= backend.RebootRequired;
            recovery.Errors.Add(NativeErrors.DescribeException(updateError));
            try
            {
                RollBack(recovery, attemptedAdditions, backend, journal);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException("Partial driver update recovery required. Keep both the previous and new installation directories and the .update-recovery.json journal. Do not uninstall or delete the previous device receipt.", updateError, rollbackError);
            }
            throw new InvalidOperationException("Driver update failed. Previous device instances and driver package were restored." +
                (recovery.RebootRequired ? " Windows requires a restart to finish restoring the previous driver." : ""), updateError);
        }
    }

    internal static void Recover(DeviceUpdateRecovery recovery, IDeviceUpdateBackend backend, IDeviceUpdateJournal journal)
    {
        ValidateRecovery(recovery);
        // The recovery caller supplies an ownership checker that permits only
        // the exact old nodes plus the bounded additions already in this journal.
        backend.AssertUpdateOwnership(recovery.PreviousReceipt, recovery.TargetReceipt);
        var additions = recovery.TargetReceipt.Devices.Where(entry => !recovery.PreviousReceipt.Devices.Any(old =>
            old.InstanceId.Equals(entry.InstanceId, StringComparison.OrdinalIgnoreCase))).ToArray();
        RollBack(recovery, additions, backend, journal);
    }

    private static void RollBack(DeviceUpdateRecovery recovery, IReadOnlyList<DeviceEntry> additions,
        IDeviceUpdateBackend backend, IDeviceUpdateJournal journal)
    {
        // Older persisted journals may not have inherited this requirement.
        // Restoring the previous receipt must never clear its pending restart.
        recovery.RebootRequired |= recovery.PreviousReceipt.RebootRequired;
        recovery.State = "rolling-back";
        // Failure to update a journal must not prevent restoring the devices.
        try { journal.SaveRecovery(recovery); }
        catch (Exception error) { recovery.Errors.Add("Write recovery journal: " + NativeErrors.DescribeException(error)); }
        var failures = new List<Exception>();
        foreach (var entry in additions.Reverse())
        {
            try { backend.Remove(entry); }
            catch (Exception error) { failures.Add(new InvalidOperationException("Remove newly added device " + entry.InstanceId, error)); }
        }
        // A failed bind may have already changed an arbitrary prefix. Restore
        // every previous model separately so one failing node cannot skip others.
        foreach (var entry in recovery.PreviousReceipt.Devices)
        {
            try { recovery.RebootRequired |= backend.BindDriver(recovery.PreviousInfPath, [entry], force: true); }
            catch (Exception error) { failures.Add(new InvalidOperationException("Restore previous driver for " + entry.InstanceId, error)); }
        }
        recovery.RebootRequired |= backend.RebootRequired;
        if (failures.Count == 0)
        {
            var previous = Clone(recovery.PreviousReceipt);
            previous.RebootRequired = recovery.RebootRequired;
            try
            {
                journal.SaveReceipt(previous);
                journal.DeleteRecovery();
                recovery.State = "rolled-back";
                return;
            }
            catch (Exception error) { failures.Add(new InvalidOperationException("Commit restored device receipt or remove recovery journal", error)); }
        }
        recovery.State = "recovery-required";
        recovery.Errors.AddRange(failures.Select(NativeErrors.DescribeException));
        try { journal.SaveRecovery(recovery); }
        catch (Exception error) { failures.Add(new InvalidOperationException("Persist recovery details; retain the original pre-update journal", error)); }
        throw new AggregateException("Some driver recovery operations failed. The durable update journal remains necessary.", failures);
    }

    internal static void ValidateRecovery(DeviceUpdateRecovery recovery)
    {
        if (recovery.SchemaVersion != 1 || recovery.State is not ("prepared" or "bound" or "rolling-back" or "recovery-required"))
            throw new InvalidDataException("Unrecognized driver update recovery journal.");
        ValidatePlan(recovery.PreviousReceipt, recovery.TargetReceipt);
        if (!Path.IsPathFullyQualified(recovery.NewInfPath) || !Path.IsPathFullyQualified(recovery.PreviousInfPath))
            throw new InvalidDataException("Recovery INF paths must be absolute.");
    }

    private static void ValidatePlan(DeviceReceipt previous, DeviceReceipt target)
    {
        _ = CreateTarget(previous, target.InputCount, target.OutputCount);
        Program.ValidateReceipt(target);
    }

    private static DeviceReceipt Clone(DeviceReceipt receipt) => System.Text.Json.JsonSerializer.Deserialize<DeviceReceipt>(
        System.Text.Json.JsonSerializer.Serialize(receipt, Program.JsonOptions), Program.JsonOptions)!;
}
