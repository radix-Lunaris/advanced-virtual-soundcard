# Independent update recovery acceptance, 0.3.4

Completed on December 30, 2026, at 09:09:34 UTC. Production source reviewed and executed:

- scripts/Auralis.Update.ps1
- SHA256: 67DC7D3E5370B8EF2DAFE7BF19E9D77E3CE4B9196CF66FC00F6EA75B8746FCE8

| Production-code sandbox suite | PowerShell 7 | Windows PowerShell 5.1 |
| --- | ---: | ---: |
| Verify-PendingUpdateRecovery.ps1 | 179 passed, 0 failed | 179 passed, 0 failed |
| Verify-InPlaceUpdate.ps1 | 146 passed, 0 failed | 146 passed, 0 failed |
| Total | 325 passed, 0 failed | 325 passed, 0 failed |

Both suites use real isolated NTFS files, hashes, directory copies and moves, atomic JSON writes, production ownership validation, production transaction recovery, and production cleanup. They substitute the external Windows registry, native device helper/DriverStore, process shutdown, certificate stores, machine ACL, and shortcut boundaries. No installed driver, security policy, default audio device, application process or audio endpoint was changed or opened by these tests. These are not live driver-installation or PCM results.

The pending suite verifies commit-ready recovery both before and after removal of the driver's inner journal. Cleanup invokes complete-update only when that journal exists, never recover-update or a guessed device rebind. Target receipt timestamp/device identity mismatches, marker version disagreement, and uninstall registration version disagreement preserve all application and recovery bytes. Helper failure and helper success without journal removal leave recovery data intact and permit a subsequent successful retry. Rollback actions are refused after commit-ready.

Certificate recovery covers an orphan fallback receipt, the union of two matching delta receipts, conflicting thumbprints, protection of stores owned by the old installation, removal failure followed by retry, and refusal to clean committed updates while fallback trust recovery is pending. Failure keeps the outer transaction, packages and exact certificate ownership records.

The complete update suite now also executes the precise after-complete interruption: the helper deletes its inner journal and then throws. Production update handling preserves commit-ready, the new application, target receipt snapshot and old backup. Calling the production cleanup action on those same files succeeds without further helper operations, while retaining exact target application, receipt and user profile bytes.

JSON evidence:

- artifacts/pending-update-recovery-independent.json
- artifacts/pending-update-recovery-independent-ps51.json
- artifacts/in-place-update-independent.json
- artifacts/in-place-update-independent-ps51.json

Independent read-only source review is recorded in tests/bridge-review/pending-update-recovery-review.md. No unresolved blocker remained in the tested update/recovery scope. Actual 0.3.4 driver loading, private Query, virtual PCM and normal application startup require separate live acceptance after the parent authorizes those actions.
