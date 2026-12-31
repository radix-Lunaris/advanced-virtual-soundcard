# Independent driver recovery acceptance

The source-linked production client passed **31 checks, 0 failures**. Its process
backend was replaced completely: no actual process, helper, elevation prompt,
device API, application window, audio endpoint, or user profile was accessed.
The recorded result is `artifacts/driver-recovery-client-independent.json`.
The final frozen client was rerun on December 30, 2026 after the App owner's
retry-button exception fix; the source-linked run exited successfully.

```powershell
& './tools/dotnet/dotnet.exe' run --project tests/Auralis.DriverRecoveryClientReview/Auralis.DriverRecoveryClientReview.csproj -c Release -- artifacts/driver-recovery-client-independent.json
```

The client exposes only `ReadStatusAsync` and `RestartAsync`. Both use the fixed
absolute installed-helper path and the fixed machine-wide installation receipt.
Arguments are separate `ArgumentList` items. The status query does not elevate;
the restart requests standard Windows `runas` for the exact `restart-driver`
verb. There is no API for accepting a caller-selected executable, shell command,
receipt path, driver package, or security-policy option.

The executed cases verify no process for an application-only installation,
UTF-8 diagnostic capture, explicit Windows 1223 cancellation followed by a fresh
retry, Chinese Code 52 text with preserved native diagnostics, Code 14 reboot
guidance, invalid/missing status JSON, and partial/inconsistent success flags.
An empty inventory or one unsuccessful device cannot make `Ready` true.

Read-only MainWindow review found that Loaded is bounded by `_startupRequested`,
and every launch, tray restart, and retry shares the same in-flight recovery
task. The flow queries first, requests normal PnP at most once when present
devices are unhealthy, and queries the resulting device state before continuing.
Missing devices show an error rather than being created. Failed or cancelled
requests retain a visible retry action. Successful request exit alone is not
accepted as proof that every device started.

The engine transition semaphore protects pending driver operations from exit.
The flow checks `_closing` after each awaited query/restart and before engine
start. Recovery-specific busy/blocked flags also prevent delayed audio status
notifications, a previous transition's busy cleanup, and configuration edits
from prematurely enabling controls or starting an engine. Both ordinary and
software-engine smoke paths branch before any driver helper operation.

Additional integration evidence, produced by the App owner's separate review
agent: `artifacts/driver-recovery-independent.json` records 23 passing checks
covering concurrent requests, delayed-status/busy races, exit during the first
query and during an issued reload, and both smoke modes. Owner-run UI evidence
is `artifacts/driver-recovery-ui-verification/verification.json` (19/19); its
640-DIP screenshot was independently inspected and shows the full Chinese
Code 52 status and retry button within the toolbar. These are separate evidence
sets and are not counted in the 31 client checks.
The final added owner case raises the real retry Button.Click with a healthy
mock driver and an injected external-buffer engine initialization failure; the
failure is reported without an unhandled Dispatcher exception. The final click
handler calls the exception-catching `RestartEngineAsync` wrapper.

The helper's separate independent receipt/CLI/lifecycle review passed 34 checks,
including three direct production status-interpreter checks after correcting
the CM problem-flag handling. See
`tests/Auralis.DriverLifecycleIndependentVerification/REVIEW.md` and
`artifacts/driver-lifecycle-independent.json`. No remaining blocker was found
within these reviewed software boundaries.

The elevated restart uses ShellExecute/runas and cannot capture its stdout or
stderr. If the helper fails before changing a device, the App can report its
exit code and a fresh current PnP status, but does not receive the helper's exact
prevalidation or mutex error text. The current-status Code 52 message describes
the device state; it must not be interpreted as the cause of a helper
prevalidation failure. No result-file or arbitrary IPC path was introduced.

This review does not establish that an actual driver restart succeeds on the
host, that a self-signed driver is accepted by Windows, or that a physical audio
device starts. Host validation belongs to the parent task. No Windows loading
policy change is present in the reviewed recovery flow.

Reviewed on December 30, 2026. Client SHA-256:
`0EDE5B5937AFE96C88733FB751B3F1503E9C4A9FC2E169B724518226C8C3F27F`.

Final reviewed MainWindow driver recovery SHA-256:
`E3E2497AC1551657B172E4062686EA0D764EFB847B0FF61CF61468A50392CF40`.
Engine flow:
`0D8F73DD679CFAEB166A15A7111B717966785A775AEB5B0166B92DFA2EA3D5A5`.
MainWindow busy/status guards:
`33B8672498871F74EF473539D358BA1D09F55F67835C2505942A1CCBF7B6D507`.
