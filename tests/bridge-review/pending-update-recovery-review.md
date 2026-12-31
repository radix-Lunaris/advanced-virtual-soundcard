# Pending update recovery: independent source review

This is a read-only review of `scripts/Auralis.Update.ps1`, initially SHA-256
`5136F0AE7EFBBF76B655C8A40C8450058205B87DBF0A72181BDD1CFC5B354BA1`.
The owner subsequently corrected path separator trimming and the sticky restart
receipt guard; that read-only-reviewed revision has SHA-256
`EBF3A8865397B3FB97FA40224068C56017D4340DF073E60A6477EB45B5DDB0D6`.
It is not a live recovery or a driver-loading result. No installed application,
audio endpoint, KS query, driver operation, certificate operation, or boot/security
setting was invoked by this review.

## Current preserved recovery case

For an outer `files-replaced` transaction after a successful standalone driver
recovery, `recover-driver` does not infer success merely from the absence of the
driver journal. It requires the actual receipt to match the saved previous
receipt, including its original installation timestamp, INF path, complete
device identities, channel limits, and transaction state. A new successful
update with the same channel counts has a new timestamp and is rejected.

`restore-application` moves only `app` and, when previously installed, `asio`.
It keeps the complete backup tree, both driver directories, helper, and the
driver journal at their original paths. Its saved-new-component and verified
prepared-old-component layout makes a failure between the two component moves
resumable without swapping the new application back into service.

`recover-driver` performs the whole-directory replacement only after the driver
journal is absent and the exact old receipt has been verified. A failure between
the two root moves leaves the old backup and current staging trees available. A
failure after moving the backup back into place can resume using the restored
old marker. Metadata or registry write failures retain the outer transaction
and recovery snapshots. `cleanup-committed` refuses any remaining driver journal.

## Reported recovery gap

The normal update deletes the driver journal in `complete-update`, then persists
the outer `committed` state. Process termination between these operations leaves
`files-replaced` with the new receipt and no driver journal. The current pending
actions safely preserve files but cannot finish this state: old-receipt recovery
and committed-only cleanup both reject it. This does not block the preserved
old-receipt case above. The owner was notified to consider a durable commit-ready
state, with exact target receipt/metadata evidence, before finalizing the driver
journal. Absence of a journal alone must never imply a committed update.

### Subsequent commit-ready and fallback-trust review

Revision SHA-256
`AD1E985A33B3511241928A3CAB4842DB4B6F4D9BD6968B8A6F7CAC45980CFBCC`
adds that durable `commit-ready` state after writing the target manifest, marker,
registry, and target-receipt snapshot. Pending commit cleanup validates the new
receipt against the target snapshot and only invokes `complete-update`, which
checks its bound journal and exact receipt before deleting the driver journal.
It does not register or bind devices. Backups are not deleted while that journal
remains. This addresses the normal process-termination boundary reported above.

The fallback trust record and primary delta must have the same certificate pin
and thumbprint. Recovery unions their store sets, refuses to remove a store owned
by the previous installation, and removes the records only after the certificate
removal completes. A removal exception preserves the transaction, both delta
records, and package paths for retry. Partial prior store removal is idempotent
when the same full records are retried. This review did not access certificate
stores or execute any trust operation.

Two additional boundaries were sent to the implementation owner and parent:

- The commit-ready branch checks manifest/registry target version, while the
  shared installation validator does not compare marker version or restart
  status. A same-identity, same-quota stale marker can pass cleanup. Compare the
  target marker with the complete target metadata before deleting recovery files.
- If the `complete-update` helper deletes its journal but then fails while
  producing its result, the update catch currently changes `commit-ready` back
  to `files-replaced` before discovering that rollback has no driver journal.
  Preserve commit direction and its target proof in that post-finalization
  failure, rather than recreating the original unresumable state. A sandbox
  helper that deletes the journal and then throws can exercise this boundary.

Both boundaries are fixed in read-only-reviewed SHA-256
`67DC7D3E5370B8EF2DAFE7BF19E9D77E3CE4B9196CF66FC00F6EA75B8746FCE8`:
commit-ready cleanup now requires the entire target marker to equal the committed
manifest, and a failed helper result after driver-journal deletion retains the
commit-ready direction and tells the user to choose completed-update cleanup.
No driver rollback or filesystem cleanup occurs in that catch branch. Within the
pending-recovery, commit-ready, and fallback-trust scope, no further concrete
blocking defect was found in this source revision. Final NTFS fixture results
are recorded separately by the parent; the earlier 79/79 reports below must not
be attributed to this later hash.

## Independent filesystem test assertions requested

- App-only restoration preserves both absolute INF paths and all package bytes.
- Repeating app-only restoration keeps the old application active.
- An interrupted second component move resumes without losing either version.
- A failed driver helper retains both journals, packages, and old snapshots.
- A standalone successful driver recovery does not call the driver helper again.
- The new receipt with the same counts and a new timestamp is rejected.
- An interrupted second root move resumes without repeating driver recovery.
- Marker or registry failures retain the transaction and snapshots for retry.
- Committed cleanup refuses a remaining driver journal.
- Cleanup errors are reported, and profile data remains untouched throughout.

Actual NTFS transaction tests are owned by the parent verification agent; native
device operations are replaced in that sandbox. Those tests must not be described
as proof that a particular kernel driver is loaded or that audio works.

The parent's reports for the initial `5136F0AE...` revision each contain 79 passing
checks and zero failures:

- PowerShell 7: `artifacts/pending-update-recovery-independent.json`
- Windows PowerShell 5.1: `artifacts/pending-update-recovery-independent-ps51.json`

These include the exact old-receipt standalone recovery, new-timestamp refusal,
component/root move interruptions, helper failure, and committed cleanup refusal
while a driver journal remains.

Both shells were subsequently rerun against SHA-256
57AD2E39821393FB04405B4E44482F6A976E6D64E0FDF8AB8E937B8D34B12B0A:
93 passing checks, zero failures in each report. This revision compares receipt
timestamps as UTC instants while retaining all other receipt identity checks and
the sticky restart flag. Two added real-filesystem cases verify that equivalent
+08:00 / +00:00 timestamps permit recovery without another helper call, and that
a one-second difference rejects recovery while preserving all application and
recovery records. The former retains the actual recovered receipt bytes.
