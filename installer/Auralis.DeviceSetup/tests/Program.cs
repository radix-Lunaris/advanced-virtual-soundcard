using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Auralis.DeviceSetup;

int passed = 0;
void Check(bool value, string name)
{
    if (!value) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
    passed++;
}
void Reject(Action action, string name, string? expected = null)
{
    try { action(); }
    catch (Exception error)
    {
        Check(expected is null || error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase), name + " (" + error.Message + ")");
        return;
    }
    throw new Exception("FAIL: accepted " + name);
}
UpdateVerification.Run(Check, Reject);
DriverLifecycleVerification.Run(Check, Reject);
if (args.Length == 1 && args[0] == "--update-only")
{
    Console.WriteLine(JsonSerializer.Serialize(new { success = true, checks = passed, installed = false, devicesChanged = false, systemTrustChanged = false }));
    return;
}

var now = DateTimeOffset.UtcNow;
var namedPlan = Auralis.DeviceSetup.Program.CreatePlan(10, 10);
Check(namedPlan.Devices.Count == 20 && namedPlan.Devices.Select(device => device.FriendlyName).Distinct().Count() == 20,
    "Twenty Chinese adapter names remain distinct across both roles");
Check(namedPlan.Devices[0].FriendlyName == "虚拟输入 1" && namedPlan.Devices[9].FriendlyName == "虚拟输入 10" &&
    namedPlan.Devices[10].FriendlyName == "虚拟总线 1" && namedPlan.Devices[19].FriendlyName == "虚拟总线 10",
    "Chinese adapter display names use unpadded indices at both boundaries");
Check(namedPlan.Devices.All(device => device.InstanceId == $"ROOT\\AuralisCable\\{(device.Role == "input" ? "Input" : "Bus")}{device.Index:00}" &&
    device.HardwareId == $"ROOT\\AuralisCable_{(device.Role == "input" ? "Input" : "Bus")}{device.Index:00}"),
    "Chinese display names preserve every original padded hardware and instance ID");
DeviceReceipt CopyReceipt(DeviceReceipt receipt) => JsonSerializer.Deserialize<DeviceReceipt>(
    JsonSerializer.Serialize(receipt, Auralis.DeviceSetup.Program.JsonOptions), Auralis.DeviceSetup.Program.JsonOptions)!;
Auralis.DeviceSetup.Program.ValidateReceipt(CopyReceipt(namedPlan));
Check(true, "New Chinese removal receipts survive their actual JSON representation");
var legacyReceipt = CopyReceipt(namedPlan);
legacyReceipt.Devices = legacyReceipt.Devices.Select(device => device with {
    FriendlyName = device.Role == "input" ? $"Auralis Input {device.Index:00}" : $"Auralis Bus {device.Index:00}"
}).ToList();
foreach (string state in new[] { "planned", "registering", "complete" })
{
    legacyReceipt.TransactionState = state;
    Auralis.DeviceSetup.Program.ValidateReceipt(CopyReceipt(legacyReceipt));
    Check(true, "Exact released English receipts remain removable in state " + state);
}
void RejectReceiptEdit(Action<DeviceReceipt> edit, string name)
{
    var receipt = CopyReceipt(legacyReceipt);
    edit(receipt);
    Reject(() => Auralis.DeviceSetup.Program.ValidateReceipt(receipt), name);
}
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { FriendlyName = "Auralis Input 1" }, "Approximate legacy names are rejected");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { FriendlyName = "虚拟输入 01" }, "Padded Chinese aliases are rejected");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { FriendlyName = "录音 (虚拟输入 1)" }, "Endpoint names cannot replace the receipt adapter name");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { HardwareId = "ROOT\\ForeignDevice" }, "Legacy-name compatibility cannot broaden the hardware boundary");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { InstanceId = "ROOT\\AuralisCable\\Input11" }, "Legacy-name compatibility cannot introduce another instance");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { Role = "bus" }, "Legacy-name compatibility cannot change the role");
RejectReceiptEdit(receipt => receipt.Devices[0] = receipt.Devices[0] with { Index = 2 }, "Legacy-name compatibility cannot change the index");
RejectReceiptEdit(receipt => receipt.Devices[1] = receipt.Devices[0], "Legacy-name compatibility still rejects duplicate devices");
RejectReceiptEdit(receipt => receipt.Devices.RemoveAt(0), "Legacy-name compatibility still enforces all quota entries");
Check(TestSigningEnvironment.Evaluate("uefi", false, 3).TestSigningEnabled == true, "Diagnostic reads the active TESTSIGN bit on UEFI");
Check(TestSigningEnvironment.Evaluate("bios", false, 3).FirmwareType == "bios", "Diagnostic preserves verified legacy BIOS information");
Check(TestSigningEnvironment.Evaluate("uefi", true, 3).SecureBootEnabled == true, "Diagnostic reports Secure Boot on without throwing");
Check(TestSigningEnvironment.Evaluate("uefi", null, 3).SecureBootEnabled is null, "Unknown Secure Boot remains unknown in diagnostics");
Check(TestSigningEnvironment.Evaluate("uefi", false, 1).TestSigningEnabled == false, "Normal Code Integrity does not imply test mode");
Check(TestSigningEnvironment.Evaluate("uefi", false, null).TestSigningEnabled is null, "Unknown Code Integrity remains unknown in diagnostics");
Check(TestSigningEnvironment.Evaluate("unknown", false, 3).FirmwareType == "unknown", "Diagnostic preserves unknown firmware without throwing");
Check(TestSigningEnvironment.Evaluate("uefi", false, 3, ["query failed"]).Errors.Contains("query failed"), "Diagnostic retains query errors for inspection");
Check(TestSigningEnvironment.Evaluate("uefi", false, 0x401).TestSigningEnabled == false, "Memory Integrity is independent of TESTSIGNING");
Check(TestSigningEnvironment.Evaluate("uefi", false, 0x403).MemoryIntegrityEnabled == true, "Memory Integrity is reported independently");
var diagnostic = TestSigningEnvironment.Evaluate("unknown", null, null, ["fixture query failed"]);
Check(diagnostic.DiagnosticOnly && !diagnostic.UsedByInstallation && !diagnostic.ChangesMade, "Even failed diagnostics declare no installation role or host changes");
var denied = NativeErrors.Win32("PnP bind fixture", 5);
Check(denied.NativeErrorCode == 5 && denied.Message.Contains("PnP bind fixture") && denied.Message.Contains("Windows error 5 (0x00000005)") && denied.Message.Contains(new Win32Exception(5).Message),
    "Win32 failures preserve operation, decimal and hex code, and localized system text");
Marshal.SetLastPInvokeError(5);
Check(NativeErrors.LastWin32("Capture failure fixture").NativeErrorCode == 5, "Last-error capture preserves the actual failing native call's code");
uint setupCode = 0xE000020B;
var setupError = NativeErrors.Win32("SetupAPI fixture", unchecked((int)setupCode));
Check(setupError.NativeErrorCode == unchecked((int)setupCode) && setupError.Message.Contains($"{setupCode} (0xE000020B)") && NativeErrors.MessageCode(setupCode) == 0x800F020B && setupError.Message.Contains(new Win32Exception(unchecked((int)0x800F020B)).Message),
    "SetupAPI application errors retain the original DWORD while using the Windows message mapping");
Check(NativeErrors.MessageCode(5) == 5 && NativeErrors.MessageCode(0x800B0109) == 0x800B0109, "Normal Win32 and trust HRESULT codes are never relabeled as SetupAPI errors");
var configError = NativeErrors.ConfigurationManager("CM_Locate_DevNodeW fixture", 0xD);
Check(configError.Message.Contains("CM_Locate_DevNodeW fixture") && configError.Message.Contains("Configuration Manager result 13 (0x0000000D)") && configError.Message.Contains("Windows error 1168 (0x00000490)") && configError.Message.Contains(new Win32Exception(1168).Message),
    "Configuration Manager failures retain CONFIGRET and include the mapped system error");
string nestedError = NativeErrors.DescribeException(new SecurityException("Signature validation fixture", denied));
Check(nestedError.Contains("Signature validation fixture") && nestedError.Contains(denied.Message), "Top-level error text retains nested native failure details");
string rollbackError = NativeErrors.DescribeException(new AggregateException("Rollback fixture", denied, new InvalidOperationException("Receipt fixture", setupError)));
Check(rollbackError.Contains(denied.Message) && rollbackError.Contains(setupError.Message) && rollbackError.Contains("Receipt fixture"), "Aggregate rollback errors retain all native and recovery details");
DeviceManager.AssertBoundDeviceStatus("fixture-started", 0x8, 0, false);
Check(true, "A started problem-free device may complete without reboot");
DeviceManager.AssertBoundDeviceStatus("fixture-reboot", 0, 0, true);
Check(true, "Only an explicit per-device reboot request allows deferred start");
DeviceManager.AssertBoundDeviceStatus("fixture-started-reboot", 0x8, 0, true);
Check(true, "A started problem-free device preserves a requested reboot");
DeviceManager.AssertBoundDeviceStatus("fixture-code14-reboot", 0x400, 14, true);
Check(true, "Code 14 with this device's explicit reboot request is installed pending restart");
Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-code14-no-reboot", 0x400, 14, false), "Code 14 without this device's explicit reboot request cannot report completion", "Code 14");
Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-unstarted", 0, 0, false), "An unstarted device without reboot cannot report success", "DN_STARTED");
Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-problem-flag", 0x408, 0, true), "DN_HAS_PROBLEM cannot be ignored when problem code is zero", "did not start");
foreach (uint problem in new uint[] { 10, 31, 52 })
{
    Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-error", 0x408, problem, true), "Device error remains a failure even with a reboot request: " + problem, "Code " + problem);
    Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-error-no-flag", 0x8, problem, false), "Actual device problem fails even without DN_HAS_PROBLEM: " + problem, "Code " + problem);
}
Reject(() => DeviceManager.AssertBoundDeviceStatus("fixture-unknown-error", 0, 99, true), "Unknown device problem codes are reported and cannot be hidden by reboot", "Code 99");

X509Certificate2 Certificate(DateTimeOffset start, DateTimeOffset end, bool ca = false, string eku = "1.3.6.1.5.5.7.3.3", int bits = 2048, bool digitalSignature = true)
{
    using var rsa = RSA.Create(bits);
    var request = new CertificateRequest("CN=Auralis Verification Only", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(digitalSignature ? X509KeyUsageFlags.DigitalSignature : X509KeyUsageFlags.KeyEncipherment, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, true));
    using var withKey = request.CreateSelfSigned(start, end);
    return X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));
}
using (var good = Certificate(now.AddDays(-1), now.AddDays(1)))
{
    TestPackageValidator.ValidateCertificate(good, now);
    Check(true, "Dedicated public certificate verifies without adding a trusted root");
    Reject(() => TestPackageValidator.ValidateCertificate(good, now.AddDays(2)), "Expired development certificate is rejected", "validity");
    Reject(() => TestPackageValidator.ValidateCertificate(good, now.AddDays(-2)), "Future development certificate is rejected", "validity");
    byte[] broken = good.RawData.ToArray();
    broken[^1] ^= 1;
    using var brokenCertificate = X509CertificateLoader.LoadCertificate(broken);
    Reject(() => TestPackageValidator.ValidateCertificate(brokenCertificate, now), "Invalid root self-signature is rejected", "self-signature");
}
using (var ca = Certificate(now.AddDays(-1), now.AddDays(1), ca: true))
    Reject(() => TestPackageValidator.ValidateCertificate(ca, now), "CA certificate is rejected", "non-CA");
using (var server = Certificate(now.AddDays(-1), now.AddDays(1), eku: "1.3.6.1.5.5.7.3.1"))
    Reject(() => TestPackageValidator.ValidateCertificate(server, now), "Non-code-signing EKU is rejected", "Code Signing");
using (var weak = Certificate(now.AddDays(-1), now.AddDays(1), bits: 1024))
    Reject(() => TestPackageValidator.ValidateCertificate(weak, now), "Weak RSA certificate is rejected", "RSA 2048");
using (var noSignature = Certificate(now.AddDays(-1), now.AddDays(1), digitalSignature: false))
    Reject(() => TestPackageValidator.ValidateCertificate(noSignature, now), "Certificate without DigitalSignature is rejected", "DigitalSignature");

if (args.Length != 2 || args[0] != "--package") throw new ArgumentException("Pass --package <signed driver directory> for the positive and tamper fixtures.");
string package = Path.GetFullPath(args[1]);
var goodPackage = TestPackageValidator.Validate(Path.Combine(package, "AuralisCable.inf"));
Check(goodPackage.SigningMode == "test-self-signed" && !goodPackage.ProductionTrusted && !goodPackage.SystemTrustChanged,
    "Real SHA256 self-signed driver verifies with isolated certificate trust");
string fixture = Path.Combine(Path.GetTempPath(), "auralis-test-package-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
string[] names = ["AuralisCable.inf", "AuralisCable.sys", "AuralisCable.cat", "Auralis-Test.cer", "test-signing.json"];
void Reset()
{
    foreach (string name in names) File.Copy(Path.Combine(package, name), Path.Combine(fixture, name), true);
}
void EditManifest(Action<JsonObject> action)
{
    var metadata = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture, "test-signing.json")))!.AsObject();
    action(metadata);
    File.WriteAllText(Path.Combine(fixture, "test-signing.json"), metadata.ToJsonString());
}
void Rehash(string name)
{
    EditManifest(metadata => metadata["files"]![name] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(fixture, name)))));
}
void ValidateFixture() => TestPackageValidator.Validate(Path.Combine(fixture, "AuralisCable.inf"));
try
{
    Reset();
    EditManifest(metadata => metadata["scheme"] = "retail");
    Reject(ValidateFixture, "Manifest cannot claim a retail signing scheme", "manifest");
    Reset();
    EditManifest(metadata => metadata["certificateFile"] = "../outside.cer");
    Reject(ValidateFixture, "Certificate path traversal is rejected", "manifest");
    Reset();
    EditManifest(metadata => metadata["certificateSha256"] = new string('0', 64));
    Reject(ValidateFixture, "Mismatched certificate pin is rejected", "pinned DER");
    Reset();
    EditManifest(metadata => metadata["certificateThumbprint"] = new string('0', 40));
    Reject(ValidateFixture, "Mismatched certificate thumbprint is rejected", "thumbprint");
    Reset();
    EditManifest(metadata => metadata["files"]!["outside.sys"] = new string('0', 64));
    Reject(ValidateFixture, "Manifest cannot add an unbounded package file", "exactly");
    Reset();
    string duplicateJson = File.ReadAllText(Path.Combine(fixture, "test-signing.json"));
    File.WriteAllText(Path.Combine(fixture, "test-signing.json"), "{\"scheme\":\"self-signed-test\"," + duplicateJson.TrimStart()[1..]);
    Reject(ValidateFixture, "Duplicate manifest properties are rejected", "Duplicate");
    Reset();
    File.AppendAllText(Path.Combine(fixture, "AuralisCable.inf"), "\r\n; tampered file\r\n");
    Reject(ValidateFixture, "File changes fail the manifest SHA256 pin", "SHA256 mismatch");
    Rehash("AuralisCable.inf");
    Reject(ValidateFixture, "Changing INF and rehashing manifest still fails signed catalog membership", "not a member");
    Reset();
    byte[] cat = File.ReadAllBytes(Path.Combine(fixture, "AuralisCable.cat"));
    cat[^16] ^= 0x40;
    File.WriteAllBytes(Path.Combine(fixture, "AuralisCable.cat"), cat);
    Rehash("AuralisCable.cat");
    Reject(ValidateFixture, "Changing catalog and rehashing manifest still fails cryptographic verification");
    Reset();
    byte[] sys = File.ReadAllBytes(Path.Combine(fixture, "AuralisCable.sys"));
    sys[1024] ^= 0x40;
    File.WriteAllBytes(Path.Combine(fixture, "AuralisCable.sys"), sys);
    Rehash("AuralisCable.sys");
    Reject(ValidateFixture, "Changing SYS and rehashing manifest fails the embedded Authenticode image digest", "embedded signature image digest");
    Reset();
    using var foreign = Certificate(now.AddDays(-1), now.AddDays(1));
    File.WriteAllBytes(Path.Combine(fixture, "Auralis-Test.cer"), foreign.RawData);
    EditManifest(metadata => { metadata["certificateSha256"] = Convert.ToHexString(SHA256.HashData(foreign.RawData)); metadata["certificateThumbprint"] = foreign.Thumbprint; });
    Reject(ValidateFixture, "Replacing CER and its manifest pin cannot replace the actual CAT signer", "signer does not match");
    Reset();
    EditManifest(metadata => metadata["auditNotes"] = "additional audit metadata is supported");
    ValidateFixture();
    Check(true, "Additional audit metadata does not change the mandatory signing policy");
}
finally
{
    // The fixture name was generated here; remove only these five fixed files.
    foreach (string name in names) File.Delete(Path.Combine(fixture, name));
    Directory.Delete(fixture, false);
}
Console.WriteLine(JsonSerializer.Serialize(new { success = true, checks = passed, installed = false, systemTrustChanged = false, devicesChanged = false, bootSettingsChanged = false }));
