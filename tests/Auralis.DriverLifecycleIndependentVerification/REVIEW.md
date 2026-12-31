# Independent driver lifecycle review

Reviewed on 2026-12-30. Final independent run: 2026-12-30T10:12:32Z; 34 passed, 0 failed. Machine-readable results: [driver-lifecycle-independent.json](../../artifacts/driver-lifecycle-independent.json).

This executable references the production helper assembly, calls the production receipt validators, argument validators, lifecycle coordinator and pure status interpreter, and supplies a fake IDriverLifecycleBackend. It never calls helper Main, native SetupAPI/Configuration Manager functions, elevation, App windows, audio endpoints, private driver Query/PCM, or the real user profile. Zero device changes were made. These tests establish software decisions and error preservation; they do not establish that a real driver loads or restarts successfully under Windows policy.

## Result

No remaining blocker was identified within the reviewed receipt-scoped lifecycle and CLI/elevation boundary. The CM_Get_DevNode_Status contract issue described below was fixed by the production owner and independently rechecked. This conclusion applies to the hashes below; it is not a statement of successful real-device restart.

The coordinator validates the full receipt and every existing node identity before any restart. It obtains the complete initial status snapshot before changing an unhealthy node. Missing nodes stay missing; no registration, INF rebinding or removal path is called. A present unhealthy node receives at most one restart attempt, and failure of one node does not prevent obtaining the other node's result. Operation errors remain attached even if the subsequent status reports Started. Post-query failure retains the previous native problem and both error messages. AllStarted remains false for partial success or any operation error.

The native boundary checks the MEDIA class, the exact receipt instance ID and one exact expected hardware ID. It uses CM_LOCATE_DEVNODE_NORMAL for status and DIF_PROPERTYCHANGE with DICS_PROPCHANGE for the existing exact node. It has no signature-enforcement or other security-policy mutation. A real device may still require a machine restart, which is reported independently from the current Started state.

The new CLI accepts only --receipt. Duplicate, absent, relative or expanded arguments are rejected. Restart requires administrator privileges, the common operation mutex, a complete validated receipt and no pending update. The ordinary App remains asInvoker. Its broker uses a fixed helper executable and fixed common-data receipt, two hardcoded verbs, ArgumentList and runas only for restart-driver; callers cannot supply a helper path, command, INF or device ID. Broker execution and UAC UI were reviewed from source, not invoked.

## Independent assertions

- Undefined CM problem values are ignored without DN_HAS_PROBLEM; valid Code 52 remains a failure even if DN_STARTED is also set.
- Initial status failure prevents every restart, including an already-discovered unhealthy first node.
- Post-restart query failure, native restart failure, both failures together, disappearance after restart and a missing initial node retain accurate per-node results.
- Code 14 and native numeric error text remain observable; native reboot-required state remains separate from AllStarted.
- Planned/registering receipts, modified instance ID/hardware ID/role/index and duplicate identities are rejected before backend actions.
- Receipt bytes stay unchanged across the exercised success and failure cases.
- Production CLI parser/path validators reject seven malformed or expanded command forms and accept the absolute receipt-only form.

Run from the workspace root:

```powershell
& './tools/dotnet/dotnet.exe' run --project 'tests/Auralis.DriverLifecycleIndependentVerification/Auralis.DriverLifecycleIndependentVerification.csproj' -c Release -- 'artifacts/driver-lifecycle-independent.json'
```

## API contract finding and resolution

The original native status interpretation consumed pulProblemNumber even when DN_HAS_PROBLEM was absent. Microsoft's parameter contract states: "Used only if DN_HAS_PROBLEM is set in pulStatus." An undefined nonzero value could therefore turn a healthy Started node into a false failure, or report an unsupported Code 14 meaning. This was a documented API-use finding, not a live device reproduction.

The owner added pure InterpretDriverLifecycleStatus and normalizes the problem value to zero when DN_HAS_PROBLEM is absent. The final independent run directly checks absent-flag Code 52, absent-flag Code 14 and present-flag Code 52. All pass. The coordinator's existing failure preservation and restart boundary tests also pass after that change.

Primary documentation was read on 2026-12-30:

- [Microsoft: CM_Get_DevNode_Status](https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_get_devnode_status) — problem-output validity and return contract.
- [Microsoft: DIF_PROPERTYCHANGE](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/dif-propertychange) — normal device property-change handling.
- [Microsoft: SP_PROPCHANGE_PARAMS](https://learn.microsoft.com/en-us/windows/win32/api/setupapi/ns-setupapi-sp_propchange_params) — DICS_PROPCHANGE and scope semantics.

## Reviewed source hashes (SHA-256)

| Source | Hash |
| --- | --- |
| installer/Auralis.DeviceSetup/DriverLifecycle.cs | 2717842647B31B07B22922E4E9D8DE590EC7EA72275F1E25D25B1DF360F505D5 |
| installer/Auralis.DeviceSetup/DeviceManager.Lifecycle.cs | 5AE653F43C993C57BBED97A48D8DCD058A8C4DAA3FE265DC71B645BBE9D059E1 |
| installer/Auralis.DeviceSetup/Program.cs | 38132B0F92468315844F5B40C06BB6B31D7BAB8B63F467BD979C2956174D9947 |
| installer/Auralis.DeviceSetup/NativeErrors.cs | C4E30E598BB562168D1277510ADB2243C71B5644C8A9CF0EF0C97741C8118771 |
| installer/Auralis.DeviceSetup/DeviceManager.cs | 217E2D04798B2FC7140EF5AB0F3D953AC4177699615AF933F2815A02AFEBBD04 |
| src/Auralis.App/DriverRecovery.cs | 0EDE5B5937AFE96C88733FB751B3F1503E9C4A9FC2E169B724518226C8C3F27F |
| src/Auralis.App/app.manifest | A27B43B2E6DE68210353C717B595A656E3332B506723F5AC07BE2DA4B66EFDB1 |
