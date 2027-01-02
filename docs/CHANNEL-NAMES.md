# Windows channel names and update reload

Auralis 1.3.0 preserves the first line shown for its Windows audio endpoints. The driver interface name, mixer aliases, profile data and routing remain separate. The signed kernel driver remains 0.3.5.0.

## Name history

Before an existing installation's driver can change, the new helper reads the actual Windows names, including names set outside Auralis. It retains custom values by input/output role and channel number in `channel-names.json` beside the installed driver receipt. Endpoint IDs are not the persistence key. Successful application renames also update this history.

Unavailable endpoints and failed reads do not erase valid saved names. Removing channels retains their numbered records for later expansion. An explicit reset in Auralis removes that channel's saved custom value. A default observed during a complete, healthy capture before the next update also clears its record. While recovery is pending, a Windows default is treated as a possible driver reset: Windows does not expose whether the user selected the same default in the meantime, so the saved custom value is retained. A failed update or rollback keeps the name history for a later retry rather than reverting it to a stale snapshot.

Restoration waits for all receipt-scoped devices and endpoints to be ready. It replaces missing/reset names while retaining newer non-default Windows edits. It verifies the result before clearing the pending marker. Damaged history, write failures and incomplete endpoints remain visible failures with the original recovery data preserved.

## One update reload

An unchanged driver package and unchanged channel counts with healthy devices skip rebinding. Starting in 1.3.1, an in-place update performs one coordinated readiness/recovery pass (`reload-driver --only-stopped`) before opening the app. Healthy audio nodes retain their binding and are not forcibly restarted: an unnecessary PnP property-change request can itself make Windows require a reboot. Only stopped receipt-scoped Auralis instances are attempted, each at most once; other sound devices are excluded. Opening the updated app reconnects its audio engine automatically. An app-only installation without a driver creates no devices. The helper default without `--only-stopped` retains the explicit forced-reload behavior.

The existing attachment validation and `before-install` command precede device operations. Readiness and name restoration precede `after-install`. Each configured command runs at most once per update and still requires exit code 1. The helper and successful overall scripts retain exit code 0. Empty commands are supported.

A reboot already requested by Windows skips online reload and the after command. A reboot requested during reload stops further attempts. Setup asks the user to restart manually and retains pending names. Once devices are ready after restart, application startup restores pending names without another reload or custom-command cycle, verifies readiness, then starts the engine. Failure leaves the existing retry path available.

## Verification boundary

Offline helper tests, fake process/backend tests and temporary-file update/recovery fixtures cover these contracts without changing real devices or user configuration. Actual Windows upgrade, endpoint rename, shrink/expand and reboot acceptance still need a target test machine. Existing historical live results do not establish acceptance of 1.3.0.

## 1.3.0 verification

The clean-source Release solution build passed with zero warnings and zero errors. Windows PowerShell 5.1 temporary-file fixtures passed 236 in-place-update checks, 203 interrupted-recovery checks, 24 original hook scenarios, 45 startup-registration checks and 64 installer/backend checks. No personal hook configuration was present during these runs.

The helper passed 258 offline/package checks, including 205 checks in the source-only CI mode. Other passing suites covered input identity (469), output routing (60), installation counts (242), recovery client (42), recovery presentation (33), device settings (44), login audio startup (37), startup command selection (14), endpoint formats (69), system audio routing (20), desktop lifecycle (61) and legacy naming (15). The source boundary check also passed. These counts describe simulated or read-only validation, not live driver acceptance.

## 1.3.1 verification

The Release solution build has zero warnings and errors. The independent lifecycle suite passes 46 checks, including retaining healthy devices, recovering only stopped devices once, strict receipt identity and flag parsing, and stopping on native failures or real reboot requirements. The existing 22 integration/compatibility runs pass, including update preservation (236), interrupted recovery (203), hook scenarios (24), desktop lifecycle (61), helper package checks (258), directory discovery (31) and local-tool compatibility (62).

The title bar, settings page and diagnostic report now expose the running app version. These are source, simulated and read-only checks. They do not establish live installation or reboot acceptance of 1.3.1. A genuine Windows restart requirement remains visible and is not overridden by a healthy-looking audio endpoint.
