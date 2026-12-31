# Driver recovery integration independent review

Reviewed the installed helper client, MainWindow driver recovery flow, startup/restart integration, engine configuration queue and shutdown boundary. No production files were modified by this review.

The review identified a busy-state race: an older audio transition could clear `_busy` while recovery was pending, enabling controls and allowing a delayed stopped-engine notification to replace recovery progress. The implementation now accounts for `_driverRecoveryInProgress` independently in action enablement, status updates and device refresh. The independent tests reproduce the old busy clearing condition and verify the corrected behavior.

`dotnet run --project tests/Auralis.DriverRecoveryIndependent/Auralis.DriverRecoveryIndependent.csproj -c Release -- artifacts/driver-recovery-independent.json` passes **23/23**.

Coverage includes shared in-flight launch/restart tasks, no elevation before an abnormal status, one bounded restart per request, explicit retries starting a new bounded request, Code 52 preservation, configuration queue suppression during recovery, and shutdown during both status and restart requests. Shutdown remains serialized with the existing engine transition semaphore and cannot start an engine or make later recovery calls after closing begins. Ordinary smoke windows and software EngineSmoke make no receipt or helper calls; EngineSmoke uses only an external-buffer worker guarded against real endpoint access.

The WPF MainWindow instances remain unshown. All helper process work is replaced by the injected mock backend. No real driver reload, installed receipt mutation, network or audio endpoint opening occurs. The real user profile SHA256 is unchanged. The generated report records these constraints.

No blocking findings remain in the reviewed flow. The separate helper and Client/UI test owners cover native command validation, status parsing, process arguments, UAC cancellation, and 640/900-pixel button bounds.
