# Installer review

Scope: `scripts/Install-Auralis.ps1`, `Uninstall-Auralis.ps1`, `Package-Auralis.ps1`, and `installer/Auralis.DeviceSetup`. Read-only review of implementation; no system install, driver registration, certificate changes or file removal was performed.

## Initial findings (2026-12-30)

1. **Important — published app name differs from installation contract.** `Install-Auralis.ps1:108,114,155` and `Uninstall-Auralis.ps1:41,54` expect `Auralis.App.exe` and its runtime configuration. The WPF project sets `AssemblyName` to `Auralis`, so normal publishing produces `Auralis.exe`. Full and app-only setup reject a complete package as incomplete; shortcuts and process detection also use the wrong name. Sent to installer implementer.

2. **Important — failed device rollback loses recovery ownership.** `Program.cs:79–89` reports rollback removal errors but writes no receipt. The outer install script sets `$driverInstalled` only after helper exit 0 (`Install-Auralis.ps1:146–148`); on helper exit 1, the catch path skips device recovery and deletes app/helper files as though rollback succeeded (`:173–184`). If Windows refuses removal of a partially bound node, it leaves an orphan and removes the helper and receipt needed for cleanup. Save a durable transaction receipt before registration or persist a recovery receipt on failed rollback, and have the outer script retain recovery assets whenever such a receipt remains. Sent to implementer.

3. **Important — PowerShell 7 elevation path does not exist.** `Install-Auralis.ps1:124` and `Uninstall-Auralis.ps1:37` use `$PSHOME\powershell.exe`. Under the actual PowerShell 7.7 host, `$PSHOME` is the bundled runtime directory and this file is absent. Nonadministrator invocation from `pwsh` cannot launch elevation. Use the actual current host executable or the absolute Windows PowerShell path. Sent to implementer.

4. **Minor — plan hardware ID differs from actual helper.** `Install-Auralis.ps1:110` emits `ROOTAuralisCable`, while actual helper uses `ROOT\AuralisCable`. Read-only default and 10/1 plans confirm count semantics but also reproduce this metadata error. Sent to implementer.

5. **Minor — installation/data directory overlap is accepted.** An explicit install path `%ProgramData%\Auralis` satisfies current path validation. Uninstall recursively removes this shared tree and then unconditionally tries to remove its already-deleted manifest, reporting failure after removal. Reject overlap between app directory and persistent installation-data directory. Sent to implementer.

6. **Important — post-registration failure is omitted from rollback set.** `DeviceManager.Register` registers the PnP node and then calls `GetInstanceId`; the caller adds it to the rollback list only after the method returns. If identity verification or cleanup throws, the now-registered node is not covered by the outer registered-device list. Include the device in the persisted transaction before registration and make registration cleanup/failure reporting durable. Sent with finding 2.

## Checks performed

- Read-only installer `-Plan`: default 3/3 creates planned count 6; 10/1 creates planned count 11.
- Verified helper bounds/defaults and exact receipt entry validation for expected roles and IDs.
- Reviewed SetupAPI native struct sizes, hardware ID multi-string, explicit instance naming, media-class enumeration and removal ownership checks. No additional ABI defect found in those declarations.
- Signature validation implementation was not present at initial review; final catalog/member trust review is pending.

## Initial verdict

Spec compliance: changes required. Task quality: changes required. Actual driver installation and rollback behavior remain untested on a disposable Windows host. Final verdict will be updated after implementation fixes and signature code review.
