using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Auralis.DeviceSetup;

internal static class Program
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private const string CommandHelp = Usage + " | rename-channels --receipt <absolute path> --names <base64> | capture-channel-names --receipt <path> | restore-channel-names --receipt <path> | channel-names-status --receipt <path> | reload-driver --receipt <path> [--only-stopped]";

    private static int Main(string[] args)
    {
        try
        {
            // The installer reads both redirected streams as UTF-8, including
            // localized native error messages emitted through Console.Error.
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true });
            if (args.Length == 0) throw new ArgumentException(CommandHelp);
            var options = ParseOptions(args.Skip(1).ToArray());
            using var operationLock = args[0] is "install" or "remove" or "update" or "recover-update" or "complete-update" or "restart-driver" or "rename-channels" or "capture-channel-names" or "restore-channel-names" or "reload-driver"
                ? AcquireOperationLock() : null;
            switch (args[0])
            {
                case "plan":
                    RequireOnly(options, "--input-count", "--output-count");
                    WriteJson(CreatePlan(Count(options, "--input-count"), Count(options, "--output-count")));
                    return 0;
                case "validate-package":
                    RequireOnly(options, "--inf", "--test-signed", "--test-manifest");
                    if (options.ContainsKey("--test-signed")) WriteTestValidation(options);
                    else
                    {
                        RejectImplicitTestMode(options);
                        var package = PackageValidator.Validate(RequiredPath(options, "--inf"));
                        WriteJson(new { valid = true, package.InfPath, package.CatalogPath, package.DriverPath, signingMode = "windows-trusted", policy = "Windows catalog signature trust and SHA256 member verification; Windows additionally enforces driver policy during binding." });
                    }
                    return 0;
                case "validate-test-package":
                    RequireOnly(options, "--inf", "--test-manifest");
                    WriteTestValidation(options);
                    return 0;
                case "check-test-environment":
                    RequireOnly(options);
                    WriteJson(TestSigningEnvironment.Read());
                    return 0;
                case "check-environment":
                    RequireOnly(options);
                    using (var manager = new DeviceManager()) manager.AssertNoExistingDevices();
                    WriteJson(new { available = true, changesMade = false, note = "No conflicting Auralis model hardware IDs or stable instance IDs exist in any device setup class." });
                    return 0;
                case "install":
                    RequireOnly(options, "--inf", "--input-count", "--output-count", "--receipt", "--test-signed", "--test-manifest");
                    RejectImplicitTestMode(options);
                    RequireAdministrator();
                    Install(options);
                    return 0;
                case "remove":
                    RequireOnly(options, "--receipt");
                    RequireAdministrator();
                    Remove(RequiredPath(options, "--receipt"));
                    return 0;
                case "update":
                    RequireOnly(options, "--inf", "--previous-inf", "--receipt", "--input-count", "--output-count", "--test-signed", "--test-manifest", "--previous-test-manifest", "--confirm-count-change");
                    RejectImplicitTestMode(options);
                    RequireAdministrator();
                    Update(options);
                    return 0;
                case "recover-update":
                    RequireOnly(options, "--receipt", "--test-signed", "--test-manifest", "--previous-test-manifest");
                    RejectImplicitTestMode(options);
                    RequireAdministrator();
                    RecoverUpdate(options);
                    return 0;
                case "complete-update":
                    RequireOnly(options, "--receipt");
                    RequireAdministrator();
                    CompleteUpdate(RequiredPath(options, "--receipt"));
                    return 0;
                case "rename-channels":
                    RequireOnly(options, "--receipt", "--names");
                    RequireAdministrator();
                    var receiptPath = RequiredPath(options, "--receipt");
                    RefusePendingUpdate(receiptPath);
                    using (var manager = new DeviceManager())
                    {
                        var renameReceipt = ReadReceipt(receiptPath);
                        var edits = Auralis.Core.ChannelEdit.Decode(options["--names"]);
                        ChannelRename.Apply(renameReceipt, edits,
                            new NativeDriverLifecycleBackend(manager), Auralis.Core.WindowsChannelLabels.Read, Auralis.Core.WindowsChannelLabels.Write);
                        new ChannelNamePreservation(receiptPath).RecordSuccessfulEdits(renameReceipt, edits, Auralis.Core.WindowsChannelLabels.Read);
                    }
                    return 0;
                case "channel-names-status":
                    RequireOnly(options, "--receipt");
                    var statusReceipt = RequiredPath(options, "--receipt");
                    _ = ReadReceipt(statusReceipt);
                    WriteJson(new { pending = new ChannelNamePreservation(statusReceipt).Pending });
                    return 0;
                case "capture-channel-names":
                case "restore-channel-names":
                    RequireOnly(options, "--receipt");
                    RequireAdministrator();
                    var namesReceiptPath = RequiredPath(options, "--receipt");
                    var namesReceipt = ReadReceipt(namesReceiptPath);
                    AssertMaintenanceAllowed(namesReceiptPath, namesReceipt);
                    using (var manager = new DeviceManager())
                    {
                        var lifecycle = new NativeDriverLifecycleBackend(manager);
                        var names = new ChannelNamePreservation(namesReceiptPath);
                        if (args[0] == "capture-channel-names")
                        {
                            var captureStatus = DriverLifecycle.Read(namesReceipt, lifecycle);
                            bool complete = captureStatus.AllStarted && !captureStatus.RebootRequired && captureStatus.Devices.All(x => x.Present && x.Started && x.ProblemCode == 0 && string.IsNullOrEmpty(x.Error));
                            WriteJson(names.Capture(namesReceipt, Auralis.Core.WindowsChannelLabels.Read, complete));
                        }
                        else WriteJson(names.Restore(namesReceipt, lifecycle, Auralis.Core.WindowsChannelLabels.Read, Auralis.Core.WindowsChannelLabels.Write));
                    }
                    return 0;
                case "reload-driver":
                    RequireOnly(options, "--receipt", "--only-stopped");
                    RequireAdministrator();
                    return ReloadDriver(RequiredPath(options, "--receipt"), options.ContainsKey("--only-stopped"));
                case "driver-status":
                    RequireOnly(options, "--receipt");
                    return DriverStatus(RequiredPath(options, "--receipt"), restart: false);
                case "restart-driver":
                    RequireOnly(options, "--receipt");
                    RequireAdministrator();
                    return DriverStatus(RequiredPath(options, "--receipt"), restart: true);
                default:
                    throw new ArgumentException(CommandHelp);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Auralis device setup: {NativeErrors.DescribeException(error)}");
            return 1;
        }
    }

    private static int DriverStatus(string receiptPath, bool restart)
    {
        if (restart) RefusePendingUpdate(receiptPath);
        var receipt = ReadReceipt(receiptPath);
        using var manager = new DeviceManager();
        var backend = new NativeDriverLifecycleBackend(manager);
        var status = restart ? DriverLifecycle.Restart(receipt, backend) : DriverLifecycle.Read(receipt, backend);
        WriteJson(status);
        return !restart || status.AllStarted ? 0 : 1;
    }

    internal static void AssertMaintenanceJournal(DeviceReceipt receipt, DeviceUpdateRecovery recovery)
    {
        DeviceUpdateTransaction.ValidateRecovery(recovery);
        if (recovery.State != "bound" || !ReceiptEquals(receipt, recovery.TargetReceipt))
            throw new InvalidOperationException("Finish or recover the driver update before channel maintenance.");
    }

    private static void AssertMaintenanceAllowed(string receiptPath, DeviceReceipt receipt)
    {
        if (receipt.TransactionState != "complete") throw new InvalidOperationException("Finish the Auralis installation before channel maintenance.");
        if (File.Exists(RecoveryPath(receiptPath))) AssertMaintenanceJournal(receipt, ReadRecovery(receiptPath));
    }

    private static int ReloadDriver(string receiptPath, bool onlyStopped)
    {
        var receipt = ReadReceipt(receiptPath);
        AssertMaintenanceAllowed(receiptPath, receipt);
        using var manager = new DeviceManager();
        var status = DriverLifecycle.Reload(receipt, new NativeDriverLifecycleBackend(manager), restartHealthy: !onlyStopped);
        if (status.RebootRequired && !receipt.RebootRequired)
        {
            receipt.RebootRequired = true;
            // Keep the update's exact target receipt and its sticky reboot state in agreement.
            if (File.Exists(RecoveryPath(receiptPath)))
            {
                var recovery = ReadRecovery(receiptPath);
                recovery.RebootRequired = true;
                recovery.TargetReceipt.RebootRequired = true;
                SaveReceipt(RecoveryPath(receiptPath), recovery, overwrite: true);
            }
            SaveReceipt(receiptPath, receipt, overwrite: true);
        }
        WriteJson(status);
        return status.RebootRequired || status.AllStarted ? 0 : 1;
    }

    private static void Install(Dictionary<string, string> options)
    {
        var inf = RequiredPath(options, "--inf");
        var receiptPath = RequiredPath(options, "--receipt");
        if (File.Exists(receiptPath)) throw new InvalidOperationException("Receipt already exists. Uninstall the previous installation first.");
        string directory = Path.GetDirectoryName(receiptPath)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        var receipt = CreatePlan(Count(options, "--input-count"), Count(options, "--output-count"));
        var package = options.ContainsKey("--test-signed")
            ? TestPackageValidator.Validate(inf, OptionalManifest(options)).Package
            : PackageValidator.Validate(inf);
        receipt.DriverInfPath = package.InfPath;
        using var manager = new DeviceManager();
        manager.AssertNoExistingDevices();
        // Persist the complete, strictly bounded removal plan BEFORE the first
        // registration. A crash or failed rollback must leave a usable recovery
        // receipt for the enclosing installer; absent devices are safe to skip.
        receipt.TransactionState = "registering";
        SaveReceipt(receiptPath, receipt, overwrite: false);
        try
        {
            foreach (var device in receipt.Devices)
            {
                manager.Register(device);
            }
            receipt.RebootRequired = manager.BindDriver(package.InfPath, receipt.Devices) || manager.RebootRequiredSinceStart;
            receipt.InstalledAtUtc = DateTimeOffset.UtcNow;
            receipt.TransactionState = "complete";
            SaveReceipt(receiptPath, receipt, overwrite: true);
            WriteJson(receipt);
        }
        catch (Exception installError)
        {
            var failures = new List<string>();
            foreach (var device in receipt.Devices.AsEnumerable().Reverse())
            {
                try { manager.Remove(device); }
                catch (Exception rollbackError) { failures.Add($"{device.InstanceId}: {rollbackError.Message}"); }
            }
            if (failures.Count > 0)
                throw new InvalidOperationException($"{installError.Message} Rollback could not remove: {string.Join("; ", failures)}. Recovery receipt retained at {receiptPath}. Keep the installed helper and driver files, then run remove --receipt with that path.", installError);
            File.Delete(receiptPath);
            throw;
        }
    }

    private static void Remove(string path)
    {
        RefusePendingUpdate(path);
        var receipt = JsonSerializer.Deserialize<DeviceReceipt>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("Receipt is empty.");
        ValidateReceipt(receipt);
        using var manager = new DeviceManager();
        // Check every extant node before removing any, so a tampered receipt cannot partially uninstall.
        foreach (var device in receipt.Devices) manager.VerifyOwnedDeviceIfPresent(device);
        var removed = new List<string>();
        foreach (var device in receipt.Devices.AsEnumerable().Reverse())
        {
            manager.Remove(device);
            removed.Add(device.InstanceId);
        }
        WriteJson(new { removed, rebootRequired = manager.RebootRequiredSinceStart, note = "Only receipt-listed Auralis root devices were removed. The signed package may remain in the Windows Driver Store for servicing." });
    }

    private static void Update(Dictionary<string, string> options)
    {
        string receiptPath = RequiredPath(options, "--receipt");
        RefusePendingUpdate(receiptPath);
        var previous = ReadReceipt(receiptPath);
        var target = DeviceUpdateTransaction.CreateTarget(previous,
            options.ContainsKey("--input-count") ? Count(options, "--input-count") : previous.InputCount,
            options.ContainsKey("--output-count") ? Count(options, "--output-count") : previous.OutputCount);
        if ((target.InputCount != previous.InputCount || target.OutputCount != previous.OutputCount) && !options.ContainsKey("--confirm-count-change"))
            throw new InvalidOperationException("Changing installed channel counts requires explicit --confirm-count-change confirmation.");
        string inf = RequiredPath(options, "--inf");
        string previousInf = RequiredPath(options, "--previous-inf");
        ValidateUpdatePackages(options, inf, previousInf);
        DriverUpdateVersion.AssertForward(File.ReadAllText(previousInf), File.ReadAllText(inf));
        using var manager = new DeviceManager();
        var backend = new NativeDeviceUpdateBackend(manager, previous, target, recovering: false);
        var journal = new FileDeviceUpdateJournal(receiptPath, createNew: true);
        WriteJson(DeviceUpdateTransaction.Execute(previous, target, inf, previousInf, backend, journal));
    }

    private static void RecoverUpdate(Dictionary<string, string> options)
    {
        string receiptPath = RequiredPath(options, "--receipt");
        var recovery = ReadRecovery(receiptPath);
        // Recovery may deliberately bind an older driver, but both old and new
        // packages must still pass the exact same signature/member checks.
        ValidateUpdatePackages(options, recovery.NewInfPath, recovery.PreviousInfPath);
        var current = ReadReceipt(receiptPath);
        if (current.TransactionState != "complete" ||
            !ReceiptMatchesScope(current, recovery.PreviousReceipt) && !ReceiptMatchesScope(current, recovery.TargetReceipt))
            throw new InvalidDataException("Current device receipt no longer matches this update journal. Refusing recovery.");
        using var manager = new DeviceManager();
        var backend = new NativeDeviceUpdateBackend(manager, recovery.PreviousReceipt, recovery.TargetReceipt, recovering: true);
        // Rebinding the previous package can reset names a second time after a failed final hook.
        new ChannelNamePreservation(receiptPath).MarkPending();
        DeviceUpdateTransaction.Recover(recovery, backend, new FileDeviceUpdateJournal(receiptPath));
        WriteJson(new { recovered = true, rebootRequired = recovery.RebootRequired, retainedPreviousInstances = true });
    }

    private static void CompleteUpdate(string receiptPath)
    {
        var recovery = ReadRecovery(receiptPath);
        if (recovery.State != "bound" || !ReceiptEquals(ReadReceipt(receiptPath), recovery.TargetReceipt))
            throw new InvalidDataException("Only a successfully bound update with its exact committed receipt can be completed.");
        File.Delete(RecoveryPath(receiptPath));
        WriteJson(new { completed = true, rebootRequired = recovery.TargetReceipt.RebootRequired });
    }

    private static void ValidateUpdatePackages(Dictionary<string, string> options, string inf, string previousInf)
    {
        if (options.ContainsKey("--test-signed"))
        {
            _ = TestPackageValidator.Validate(inf, OptionalManifest(options));
            _ = TestPackageValidator.Validate(previousInf, options.ContainsKey("--previous-test-manifest") ? RequiredPath(options, "--previous-test-manifest") : null);
        }
        else
        {
            _ = PackageValidator.Validate(inf);
            _ = PackageValidator.Validate(previousInf);
        }
    }

    private static DeviceReceipt ReadReceipt(string path)
    {
        var receipt = JsonSerializer.Deserialize<DeviceReceipt>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("Receipt is empty.");
        ValidateReceipt(receipt);
        return receipt;
    }

    private static DeviceUpdateRecovery ReadRecovery(string receiptPath)
    {
        var recovery = JsonSerializer.Deserialize<DeviceUpdateRecovery>(File.ReadAllText(RecoveryPath(receiptPath)), JsonOptions)
            ?? throw new InvalidDataException("Update recovery journal is empty.");
        DeviceUpdateTransaction.ValidateRecovery(recovery);
        return recovery;
    }

    private static bool ReceiptEquals(DeviceReceipt first, DeviceReceipt second) =>
        JsonSerializer.Serialize(first, JsonOptions) == JsonSerializer.Serialize(second, JsonOptions);
    private static bool ReceiptMatchesScope(DeviceReceipt first, DeviceReceipt second) =>
        // ValidateReceipt already fixes every node identity/role/index for these
        // quotas. Reboot flags can legitimately change during failed recovery.
        first.InputCount == second.InputCount && first.OutputCount == second.OutputCount;
    private static IDisposable AcquireOperationLock()
    {
        var mutex = new Mutex(initiallyOwned: false, "Global\\Auralis.DeviceSetup.Transaction");
        try
        {
            try
            {
                if (!mutex.WaitOne(0)) throw new InvalidOperationException("Another Auralis device setup operation is in progress.");
            }
            catch (AbandonedMutexException) { /* Durable receipts/journals govern recovery. */ }
            return new OperationLock(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }
    private sealed class OperationLock(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }
    private static string RecoveryPath(string receiptPath) => receiptPath + ".update-recovery.json";
    private static void RefusePendingUpdate(string receiptPath)
    {
        if (File.Exists(RecoveryPath(receiptPath)))
            throw new InvalidOperationException("An unfinished driver update requires recover-update or complete-update before another device operation. Keep both package directories and journal: " + RecoveryPath(receiptPath));
    }

    private static void SaveReceipt<T>(string path, T receipt, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, receipt, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void ValidateReceipt(DeviceReceipt receipt)
    {
        if (receipt.SchemaVersion != 1 || receipt.HardwareId != DeviceManager.HardwareId || receipt.TransactionState is not ("planned" or "registering" or "complete"))
            throw new InvalidDataException("Unrecognized receipt schema or hardware ID.");
        var expected = CreatePlan(receipt.InputCount, receipt.OutputCount);
        if (receipt.Devices is null || receipt.Devices.Count != expected.Devices.Count)
            throw new InvalidDataException("Receipt device count does not match its quotas.");
        var remaining = expected.Devices.ToDictionary(device => device.InstanceId, StringComparer.OrdinalIgnoreCase);
        foreach (var device in receipt.Devices)
        {
            if (device is null || !remaining.Remove(device.InstanceId, out var match) || !MatchesReceiptEntry(device, match))
                throw new InvalidDataException("Receipt contains an unexpected, duplicate or modified device entry.");
        }
    }

    private static bool MatchesReceiptEntry(DeviceEntry actual, DeviceEntry expected)
    {
        // All shipped names must still match the exact role, index and device identity.
        string previousName = expected.Role == "input" ? $"虚拟输入 {expected.Index}" : $"虚拟总线 {expected.Index}";
        string legacyName = expected.Role == "input"
            ? $"Auralis Input {expected.Index:00}"
            : $"Auralis Bus {expected.Index:00}";
        return actual == expected || actual == (expected with { FriendlyName = previousName }) ||
            actual == (expected with { FriendlyName = legacyName });
    }

    internal static DeviceReceipt CreatePlan(int inputCount, int outputCount)
    {
        if (inputCount is < 1 or > 10 || outputCount is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(inputCount), "Input and output counts must each be 1–10.");
        var result = new DeviceReceipt { InputCount = inputCount, OutputCount = outputCount };
        for (int i = 1; i <= inputCount; i++)
            result.Devices.Add(new DeviceEntry($"ROOT\\AuralisCable\\Input{i:00}", Auralis.Core.VirtualDeviceNaming.GetInputName(i), "input", i, $"ROOT\\AuralisCable_Input{i:00}"));
        for (int i = 1; i <= outputCount; i++)
            result.Devices.Add(new DeviceEntry($"ROOT\\AuralisCable\\Bus{i:00}", Auralis.Core.VirtualDeviceNaming.GetBusName(i), "bus", i, $"ROOT\\AuralisCable_Bus{i:00}"));
        return result;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            string value;
            if (key is "--test-signed" or "--confirm-count-change" or "--only-stopped") value = "true";
            else
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Each option requires a value: " + key);
                value = args[i];
            }
            if (!key.StartsWith("--", StringComparison.Ordinal) || !result.TryAdd(key, value))
                throw new ArgumentException("Invalid or duplicate option: " + key);
        }
        return result;
    }

    private static string? OptionalManifest(Dictionary<string, string> options) =>
        options.ContainsKey("--test-manifest") ? RequiredPath(options, "--test-manifest") : null;

    private static void RejectImplicitTestMode(Dictionary<string, string> options)
    {
        if (!options.ContainsKey("--test-signed") && (options.ContainsKey("--test-manifest") || options.ContainsKey("--previous-test-manifest")))
            throw new ArgumentException("Test manifests require explicit --test-signed mode.");
    }

    private static void WriteTestValidation(Dictionary<string, string> options)
    {
        var result = TestPackageValidator.Validate(RequiredPath(options, "--inf"), OptionalManifest(options));
        WriteJson(new { valid = true, result.Package.InfPath, result.Package.CatalogPath, result.Package.DriverPath,
            result.ManifestPath, result.CertificatePath, result.CertificateSha256, result.CertificateThumbprint,
            result.SigningMode, result.ProductionTrusted, result.SystemTrustChanged,
            policy = "Explicit offline self-signed development package; exact CER pin, certificate validity and Code Signing EKU, cryptographic SHA256 signatures and catalog member digests. This is not a retail-trusted driver. Windows PnP and Code Integrity enforce loading policy during installation; actual device status determines completion or a required restart." });
    }

    private static void RequireOnly(Dictionary<string, string> options, params string[] allowed)
    {
        foreach (var option in options.Keys)
            if (!allowed.Contains(option, StringComparer.Ordinal)) throw new ArgumentException("Unexpected option: " + option);
    }

    private static int Count(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out string? text)) return 3;
        if (!int.TryParse(text, out int value) || value is < 1 or > 10)
            throw new ArgumentException(key + " must be an integer from 1 to 10.");
        return value;
    }

    private static string RequiredPath(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            throw new ArgumentException(key + " requires an absolute path.");
        return Path.GetFullPath(value);
    }

    private static void RequireAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("This command requires an elevated administrator process.");
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Run the x64 helper on 64-bit Windows.");
    }

    private static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    private const string Usage = "Usage: Auralis.DeviceSetup plan [--input-count 3] [--output-count 3] | check-environment | check-test-environment | driver-status --receipt <absolute path> | restart-driver --receipt <absolute path> | validate-package --inf <absolute path> [--test-signed --test-manifest <absolute path>] | validate-test-package --inf <absolute path> | install --inf <absolute path> --receipt <absolute path> [--input-count 3] [--output-count 3] [--test-signed --test-manifest <absolute path>] | update --inf <absolute path> --previous-inf <absolute path> --receipt <absolute path> [--input-count N] [--output-count N] [--confirm-count-change] [--test-signed --test-manifest <path> --previous-test-manifest <path>] | recover-update --receipt <absolute path> [--test-signed --test-manifest <path> --previous-test-manifest <path>] | complete-update --receipt <absolute path> | remove --receipt <absolute path>";

    private sealed class FileDeviceUpdateJournal(string receiptPath, bool createNew = false) : IDeviceUpdateJournal
    {
        private bool firstWrite = createNew;
        public void SaveRecovery(DeviceUpdateRecovery recovery)
        {
            Program.SaveReceipt(RecoveryPath(receiptPath), recovery, overwrite: !firstWrite);
            firstWrite = false;
        }
        public void SaveReceipt(DeviceReceipt receipt) => Program.SaveReceipt(receiptPath, receipt, overwrite: true);
        public void DeleteRecovery() => File.Delete(RecoveryPath(receiptPath));
    }

    private sealed class NativeDeviceUpdateBackend(DeviceManager manager, DeviceReceipt previous, DeviceReceipt target, bool recovering) : IDeviceUpdateBackend
    {
        public bool RebootRequired => manager.RebootRequiredSinceStart;
        public void AssertUpdateOwnership(DeviceReceipt oldReceipt, DeviceReceipt newReceipt) =>
            manager.AssertUpdateOwnership(oldReceipt, newReceipt, allowExistingAdditions: recovering, allowMissingRemoved: recovering);
        public void Register(DeviceEntry entry) => manager.Register(entry);
        public void EnsureRegistered(DeviceEntry entry) => manager.EnsureRegistered(entry);
        public bool BindDriver(string infPath, IReadOnlyList<DeviceEntry> entries, bool force)
        {
            // Recheck the global hardware-ID scope immediately before each bind.
            // A concurrent installation must never silently enlarge this update.
            bool reboot = false;
            foreach (var entry in entries)
            {
                manager.AssertUpdateOwnership(previous, target, allowExistingAdditions: true, allowMissingRemoved: true);
                reboot |= manager.BindDriver(infPath, [entry], force);
            }
            return reboot;
        }
        public void Remove(DeviceEntry entry) => manager.Remove(entry);
    }
}

internal sealed class DeviceReceipt
{
    public int SchemaVersion { get; set; } = 1;
    public string HardwareId { get; set; } = DeviceManager.HardwareId;
    public DateTimeOffset? InstalledAtUtc { get; set; }
    public string? DriverInfPath { get; set; }
    public int InputCount { get; set; }
    public int OutputCount { get; set; }
    public bool RebootRequired { get; set; }
    public string TransactionState { get; set; } = "planned";
    public List<DeviceEntry> Devices { get; set; } = [];
}

internal sealed record DeviceEntry(string InstanceId, string FriendlyName, string Role, int Index, string HardwareId);
