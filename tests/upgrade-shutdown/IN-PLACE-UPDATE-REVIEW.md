# Independent in-place update acceptance

Verify-InPlaceUpdate.ps1 executes the production scripts/Auralis.Update.ps1 against real NTFS fixture directories. It imports only four function definitions from the installer, never its installation entry point. It does not change the host installation, drivers, default audio devices, certificate stores, shortcuts, or user profile.

Both Windows PowerShell 5.1 and PowerShell 7 passed **137 checks** against the same frozen production script. The reports record its SHA-256:

- artifacts/in-place-update-independent-ps51.json
- artifacts/in-place-update-independent.json

Coverage includes full and app-only success, preserved installation identity and original timestamp, larger channel limits, obsolete file removal, 0.3.3 records without a version, and a same-version/same-quota reinstall. Real file copy, directory backup/swap, JSON writes and byte-for-byte rollback are exercised.

Injected exceptions cover partial payload copy, application shutdown, the second directory move, the driver helper before and after it writes its receipt/journal, marker and manifest writes, a partially changed uninstall registration, and driver completion. The tests also verify retained recovery records when driver or directory rollback itself fails, and a successful committed update when only transaction cleanup fails.

The driver-recovery reboot regression is included: a successful recovery that now requires a restart must retain rebootRequired=true in the driver receipt, restored manifest and restored directory marker, and clearly mention restarting in its failure message. User profile bytes remain unchanged throughout.

Registry, driver-helper/Driver Store, process shutdown, ACL and desktop-shortcut boundaries are substituted. These checks do not establish successful native driver installation or audio routing. Actual Restart Manager behavior has its separate Verify-UpgradeShutdown.ps1 fixture. The loaded-driver Query and PCM tests remain separate live acceptance steps. Abrupt power loss, live certificate-store failure and machine shutdown are not simulated by throwing ordinary exceptions.

Run from the repository root:

~~~powershell
./tests/upgrade-shutdown/Verify-InPlaceUpdate.ps1
& (Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe') -NoProfile -ExecutionPolicy Bypass -File ./tests/upgrade-shutdown/Verify-InPlaceUpdate.ps1 -OutputPath artifacts/in-place-update-independent-ps51.json
~~~
