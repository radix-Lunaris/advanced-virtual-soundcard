# Independent update exception and interruption review

Scope: read-only inspection of `scripts/Auralis.Update.ps1` and the related `DeviceUpdateTransaction` receipt semantics. No production source was edited. No installed application was stopped, no driver was installed, and no host registry value was changed. The parent verification agent owns the real sandbox fault-injection tests.

## Confirmed defect sent to the implementation owner

After a successful `recover-update`, `DeviceUpdateTransaction.RollBack` writes the previous receipt with `RebootRequired` updated from the actual recovery work. The PowerShell update catch block then restores every raw snapshot, including the old `driver-receipt.json`. If the original receipt did not require a restart and restoring the previous binding now does, this overwrites the fresh `true` with the old `false`. Restored manifest and installation-marker snapshots also retain the old restart flag. The final message claims restoration without conveying the current restart requirement.

Reproduction boundary for the sandbox harness:

1. Start with an owned full installation and an old driver receipt whose `rebootRequired` is false.
2. Let the mocked driver update succeed and create its recovery journal.
3. Fail a subsequent installation-marker, manifest, or uninstall-registration write.
4. Let mocked `recover-update` restore the old device scope, write `rebootRequired: true` in its receipt, and remove the journal.
5. Check that file and registration restoration preserves the new restart requirement in all effective records and the returned diagnostic. Exact byte equality with the old receipt is incorrect for this case.

The implementation owner and parent verifier were notified. This note records the pre-fix finding; it does not claim that a later owner patch is still affected.

## Exception-boundary assertions

| Injected failure | Required result |
| --- | --- |
| Staging payload copy | Existing target, metadata, and profile remain intact; partial staging is cleaned or retained with a usable path. |
| Normal process shutdown | Existing target and metadata remain intact; no file swap and no driver invocation occurs. |
| New staging move after old target was moved | Old backup moves back to the original target; no driver invocation occurs. |
| Marker, manifest, or registry after successful driver update | Driver recovery precedes restoring old files; old device scope and actual recovery restart status survive. |
| `complete-update` fails while journal remains | Use `recover-update`, then restore files and records. |
| Transaction-file deletion fails after `complete-update` succeeded | Keep the committed new version and its metadata. Report cleanup failure and preserve recovery paths; do not roll files back against the already completed driver update. |
| Rollback moves new target aside but restoring old backup fails | Preserve both backup and staging packages, recovery records, and transaction journal. Report every usable recovery location. |
| Driver recovery fails | Keep the new/old packages, driver journal, transaction file, and recovery snapshots. Do not clean them as though restoration succeeded. |

## Crash limitation

The current script records a prepared transaction before the two directory moves. A process termination between those moves can leave the original target absent and the old application preserved under the backup path. On retry, the function originally called `Get-AuralisOwnedInstallation` before inspecting the pending transaction. It therefore stopped at a missing installation marker, without reaching the specific pending-recovery diagnostic. The owner was notified to check the transaction before ownership-record loading and expose its recovery paths.

The script has no general automatic replay mechanism for interrupted transactions. An exception test that exercises its catch block cannot establish crash recovery. A real interruption test must terminate only a sandbox updater process at the chosen boundary and then invoke the next-run path.
