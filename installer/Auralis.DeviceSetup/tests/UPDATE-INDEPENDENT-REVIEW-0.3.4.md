# Independent driver-update review: 0.3.4

## Scope and independence

Reviewer: the independent `update_helper_review` agent, separate from the agent implementing the update helper and running its verification suite. The review was read-only; this report is the reviewer's only file change.

Reviewed source: `Program.cs`, `DeviceUpdateTransaction.cs`, `DriverUpdateVersion.cs`, the update/registration/removal portions of `DeviceManager.cs`, and relevant cases in `tests/UpdateVerification.cs`. Line references below describe the frozen source inspected for this report; implementation paths are relative to `installer/Auralis.DeviceSetup/`.

## Result

Both findings raised during this independent review are fixed in the inspected source. No other open high- or medium-severity issue was identified in the reviewed helper update transaction. This conclusion is a source-review result, not evidence of a successful installation on Windows hardware.

## Fixed findings

### Recovery could reject a legitimate retry after restoring the old receipt

A rollback may update the old receipt's `RebootRequired` value before recovery-journal deletion fails. Requiring whole-receipt equality on the next recovery attempt incorrectly rejected this legitimate state.

The inspected fix reads and strictly validates the current receipt before accepting only a complete receipt within the previous or target fixed quota scope (`Program.cs:179-193`, `219-240`). `ValidateReceipt` fixes the full device count, instance IDs, role, index, hardware ID, and permitted exact display names (`Program.cs:285-310`); scope matching therefore does not widen the removal boundary. The reboot value may legitimately differ.

Final commit remains stricter: `complete-update` requires a `bound` journal and exact equality with its target receipt (`Program.cs:196-202`). Rollback writes the restored receipt before deleting the journal and retains recovery details when either operation fails (`DeviceUpdateTransaction.cs:134-151`). The serialized-state retry after an initial journal-deletion failure is covered in `tests/UpdateVerification.cs:200-210`.

### Registration/removal restart requirements were not captured

Previously, successful `DIF_REMOVE` operations could leave a pending restart unrecorded; the update rollback could then report immediate restoration. Registration could lose the same class-installer restart flags.

The inspected fix calls `CaptureRestartRequirement` after successful registration and removal (`DeviceManager.cs:71-75`, `217-229`). The helper reads `SP_DEVINSTALL_PARAMS_W`, preserves both restart flags in the sticky `RebootRequiredSinceStart`, and treats a failed post-operation status read as an error while conservatively retaining a restart requirement (`DeviceManager.cs:232-246`, `309-321`, `366-368`).

Successful update now combines the bind result with the backend's sticky restart state (`DeviceUpdateTransaction.cs:71`); rollback also combines that state before persisting the restored receipt (`DeviceUpdateTransaction.cs:128-141`). The native backend exposes the manager's sticky state (`Program.cs:406-411`). Registration/removal restart propagation and flag-policy cases appear in `tests/UpdateVerification.cs:75-80`, `191-197`, and `221-225`.

## Other inspected safeguards

- Existing device identities are preserved. The target may maintain or increase quotas; rollback removes only additions and attempts to restore every previous model separately (`DeviceUpdateTransaction.cs:36-43`, `58-67`, `121-133`).
- The first recovery journal is persisted before native mutations. Failure to persist it prevents registration/binding; rollback failures retain recovery information (`DeviceUpdateTransaction.cs:49-57`, `85-98`, `147-151`).
- Ownership checks include non-present devices and reject additional or modified instances matching reserved IDs or hardware models (`DeviceManager.cs:109-155`). The native backend repeats the check before each hardware-ID-wide bind (`Program.cs:412-422`).
- Update and rollback use explicit force binding within the validated scope. Normal forward update also compares the verified previous and next INF `DriverVer`; same-version repair is permitted and implicit downgrade is rejected (`Program.cs:161-176`, `DriverUpdateVersion.cs:7-38`).
- Mutating helper commands share a cross-process operation lock, and the first journal write uses no-overwrite creation (`Program.cs:27-28`, `241-262`, `394-403`).

## Verification and limits

The implementing parent agent reported that the full driver/package verification suite passed **137 checks** after these fixes. That execution result is parent-provided; this reviewer inspected the relevant test source but did not independently run the suite.

This reviewer did not invoke SetupAPI, Configuration Manager, device installation/removal, certificate-store modification, or audio streaming. No host settings or devices were changed. Real driver loading, native restart behavior, file-use conflicts, and end-to-end recovery across an actual Windows restart remain unverified by this review. The report does not certify the enclosing installer file/registry transaction or claim complete replacement of Windows audio processing.
