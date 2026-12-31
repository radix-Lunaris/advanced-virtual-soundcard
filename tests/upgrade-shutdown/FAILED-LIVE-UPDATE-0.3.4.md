# Independent preservation audit after the failed 0.3.4 update

The production update on December 30, 2026 failed because Windows reported Code 52. Its first driver recovery also returned Code 52. The independent audit below records that historical failed state; it is not a successful installation or a working audio result.

The independent read-only audit passed 24 checks. Its evidence is in [upgrade-0.3.4-preservation-independent.json](../../artifacts/upgrade-0.3.4-preservation-independent.json). The collector is [Collect-FailedUpdatePreservation.ps1](Collect-FailedUpdatePreservation.ps1).

- The user's profile SHA256 is unchanged from the independent pre-update snapshot: 42BB114CAABD5C7419BCAE14BB2FDEF38436ED0CE0DE8DAF0BA7B51A9946AE8E.
- All six original PnP instance IDs remain. Each binds to 0.3.3.0 / oem76.inf and reports Code 52. The AuralisCable service is stopped.
- The original ProgramData manifest and driver receipt, plus their recovery copies, match the pre-update files byte for byte.
- The previous installation's backup retains the exact original application executable, Core DLL, driver SYS/INF, and installation marker.
- The replacement target retains the 0.3.4 application and new driver package. It has no success installation marker yet. The old uninstall registration remains 0.3.3.
- The application transaction is retained as files-replaced. The driver journal is retained as recovery-required with rebootRequired=true and errors. Both absolute INF paths named in the journal exist, together with the backup, recovery metadata, registry snapshot, and certificate ownership records.
- No Auralis application is running. The audit did not launch an application, issue a KS Query, open an audio endpoint, modify a device, or change security policy.

At 08:43:14 UTC on December 30, 2026, a later normal driver recovery completed successfully, according to [normal-driver-recovery-0.3.4-result.json](../../artifacts/normal-driver-recovery-0.3.4-result.json). That separate result records recovered=true, rebootRequired=true, retainedPreviousInstances=true, and no policy changes or automatic app launch. The parent reported the six previous 0.3.3 devices running again. The original failed-state audit remains frozen with its observation timestamp; its Code 52 observations must not be presented as the later current state.

The application, driver Query, virtual PCM, and normal startup acceptance checks remain paused pending explicit confirmation of the new 0.3.4 driver. The independent audit proves that the observed failure preserved the recovery material and user configuration; it does not prove that the new private bridge works on the installed kernel driver.
