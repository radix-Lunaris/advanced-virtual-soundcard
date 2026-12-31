# Device helper in-place update verification, 0.3.4

Recorded: 2026-12-30 08:24 UTC. Workspace: `E:/CODEX/虚拟声卡`.

## Recovery compatibility addendum

The later pending-recovery review found that an older journal could have `rebootRequired=false` while its `previousReceipt.rebootRequired=true`. Rollback now carries the previous receipt's restart requirement into the recovery result before any receipt is restored. This preserves the pending-recovery verifier's strict rule that recovery cannot clear a previous restart requirement. It does not add a device operation or security-policy preflight.

After this change, the production helper Release build completed with zero warnings and errors. The update-only executable passed **70/70** checks with exit code 0, including two new in-memory regressions: failure during an update, and recovery of an already persisted historical journal. Neither path invokes native APIs or writes a real receipt. The original full-suite 137-check result below predates these two added checks.

Final production source SHA256 (`DeviceUpdateTransaction.cs`): `EA9F1200931AB0DAAD49A8A3E6C4E1EF147C7089D924BF9FEB7F3D0F803DEE1F`. Framework-dependent Release helper DLL SHA256: `AF3158183A351E776AB6F77FABDF5881A88B93E58FF2284FF46970733F9209DF`. A separately published self-contained EXE has its own package hash.

## Result

Release build and the complete helper verification executable passed with exit code 0 against the final `driver/package` signed driver package. The executable reported:

```json
{
  "success": true,
  "checks": 137,
  "installed": false,
  "systemTrustChanged": false,
  "devicesChanged": false,
  "bootSettingsChanged": false
}
```

Command, run from the workspace root:

```powershell
./tools/dotnet/dotnet.exe run --project installer/Auralis.DeviceSetup/tests/Auralis.DeviceSetup.Verification.csproj --configuration Release -- --package driver/package
```

The new update-only verification also passed independently: 68 checks, exit code 0. It uses in-memory device and receipt adapters and pure inventory/version policies. Its command is:

```powershell
./tools/dotnet/dotnet.exe run --project installer/Auralis.DeviceSetup/tests/Auralis.DeviceSetup.Verification.csproj --configuration Release -- --update-only
```

The complete 137 checks comprise those 68 update checks and the 69 existing receipt, native-status/error, certificate, real signed-package, and tampered-package checks. Package tamper fixtures write only isolated temporary files, remove those files afterward, and never import a certificate or install a device.

Verified package SHA256:

| File | SHA256 |
| --- | --- |
| AuralisCable.inf | `071C630939B13646B6F25619198A326F2FA084171400163B4CBF42F6547E1966` |
| AuralisCable.sys | `8106BAAA969138B0E82080FE7D8D6AD8B632FEA14027423C6AAEED34F5185F66` |
| AuralisCable.cat | `041085BE9A80FEE2E0B08EC29E5D64718664508803183750767313A82EBBA461` |
| Auralis-Test.cer | `2C57DE02D63E588ACEE743E40B8F04DBD4F445501B676A2B2C5C1EFB9671ADCF` |
| test-signing.json | `404167EB971732FFA00080FB8C409AE1303A917A20FE1604C055B886EDA5401F` |

## Implemented contract

* `update --inf NEW --previous-inf OLD --receipt PATH` retains every old instance ID and hardware ID. Omitted quotas inherit the previous receipt; explicit quotas may preserve or increase the installed limits. A reduction is rejected before any device mutation.
* In explicit test-signed mode, pass `--test-signed --test-manifest NEWJSON --previous-test-manifest OLDJSON`. Both packages pass the existing signature, pinned certificate, catalog membership and image-digest validation before mutation.
* The device inventory checks all setup classes, including non-present devices. It rejects unknown instances sharing any Auralis hardware ID, any foreign occupant of the 20 reserved instance IDs, missing old nodes, wrong device class and additional hardware-ID aliases.
* Binding uses existing nodes. FORCE is confined to the verified update/recovery path to support same-version repair and restoring the older validated package. An implicit forward-update DriverVer downgrade is rejected.
* Before the first registration or binding, the helper durably creates `PATH.update-recovery.json`. Successful binding writes the new complete receipt and retains the bound journal.
* `recover-update --receipt PATH` validates both journal packages, restores every previous node, removes only the bounded additions and restores the prior receipt. Incomplete recovery retains the journal and reports the native/receipt recovery failures.
* `complete-update --receipt PATH` removes only a bound journal whose target receipt exactly matches the current receipt. The outer installer invokes it only after committing its files and installation records.
* Native per-node binding status still requires DN_STARTED or an actual local reboot request; Code 10/31/52 remain failures. Code 14 requires that node's explicit reboot request. Class-installer registration/removal restart flags and successful prefixes are aggregated through update and rollback results.

## Failure coverage

The in-memory suite exercises same-count repair without registering or removing old nodes; quota growth; ownership refusal before side effects; journal creation failure; partial registration; failed/new binding; bound-journal and receipt-commit failures; deletion failure; failed old-driver restore; continued rollback after one removal fails; serialized recovery retry; outer installer failure after successful binding; sticky restart requests during registration, removal, partial new binding and partial rollback; and INF date/version ordering.

## Scope and limits

This report verifies the helper and its offline/pure adapters. It does not claim that Windows PnP installation, physical audio, device loading, file-lock behavior or a real upgrade has run. No driver installation, certificate-store write, BCD change or security-policy change was made for these checks. The parent agent separately verifies the complete installer transaction and any explicitly authorized live upgrade.

Source: `Program.cs`, `DeviceManager.cs`, `DeviceUpdateTransaction.cs`, `DriverUpdateVersion.cs`, `tests/Program.cs`, `tests/UpdateVerification.cs`.
