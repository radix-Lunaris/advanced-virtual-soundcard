namespace Auralis.DeviceSetup;

internal sealed record DriverDeviceStatus(string InstanceId, bool Present, bool Started, uint ProblemCode, uint Status,
    string? Error = null, bool RestartAttempted = false);
internal sealed record DriverLifecycleStatus(bool AllStarted, bool RebootRequired, IReadOnlyList<DriverDeviceStatus> Devices);

internal interface IDriverLifecycleBackend
{
    void VerifyIdentity(DeviceEntry entry);
    DriverDeviceStatus ReadStatus(DeviceEntry entry);
    void Restart(DeviceEntry entry);
    bool RebootRequired { get; }
}

/// <summary>One bounded, receipt-scoped request through the normal Windows class installer.</summary>
internal static class DriverLifecycle
{
    internal static DriverLifecycleStatus Read(DeviceReceipt receipt, IDriverLifecycleBackend backend) => Run(receipt, backend, false);
    internal static DriverLifecycleStatus Restart(DeviceReceipt receipt, IDriverLifecycleBackend backend) => Run(receipt, backend, true);

    private static DriverLifecycleStatus Run(DeviceReceipt receipt, IDriverLifecycleBackend backend, bool restart)
    {
        Program.ValidateReceipt(receipt);
        if (restart && receipt.TransactionState != "complete")
            throw new InvalidOperationException("Finish the Auralis installation before restarting its driver.");
        // Never change a valid prefix before checking every owned device identity.
        foreach (var entry in receipt.Devices) backend.VerifyIdentity(entry);
        var before = receipt.Devices.Select(backend.ReadStatus).ToArray();
        var result = new List<DriverDeviceStatus>(before.Length);
        for (int index = 0; index < before.Length; index++)
        {
            var state = before[index];
            if (!restart || state.Started || !state.Present) { result.Add(state); continue; }
            string? error = null;
            try { backend.Restart(receipt.Devices[index]); }
            catch (Exception failure) { error = NativeErrors.DescribeException(failure); }
            try
            {
                state = backend.ReadStatus(receipt.Devices[index]);
                if (error is not null) state = state with { Error = error + (state.Error is null ? "" : "; " + state.Error) };
                result.Add(state with { RestartAttempted = true });
            }
            catch (Exception failure)
            {
                // Preserve the last known native status while accurately reporting the failed query.
                result.Add(state with { Started = false, Error = string.Join("; ", new[] { error, NativeErrors.DescribeException(failure) }.Where(item => item is not null)), RestartAttempted = true });
            }
        }
        return new(result.All(state => state.Present && state.Started && state.Error is null),
            backend.RebootRequired || result.Any(state => state.ProblemCode == 14), result);
    }
}

internal sealed class NativeDriverLifecycleBackend(DeviceManager manager) : IDriverLifecycleBackend
{
    public void VerifyIdentity(DeviceEntry entry) => manager.VerifyDriverLifecycleIdentity(entry);
    public DriverDeviceStatus ReadStatus(DeviceEntry entry) => manager.ReadDriverLifecycleStatus(entry);
    public void Restart(DeviceEntry entry) => manager.RestartDriverDevice(entry);
    public bool RebootRequired => manager.RebootRequiredSinceStart;
}
