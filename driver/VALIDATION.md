# Driver validation record

Recorded on December 30, 2026. **The first real elevated 0.3.4 update failed; a later normal UAC recovery restored all six old devices to 0.3.3.0 / Code 0 and running.** The outer application update transaction still requires completion. Before the update, real private-property result copies on 0.3.3 failed with Windows 998. The rebuilt 0.3.4.0 driver passed offline compilation, seven native suites, protected-memory copy regression and test-signature checks, but has **not successfully loaded**. There is no successful fixed-kernel Query or end-to-end PCM result. Current release evidence is recorded in [STATUS.md](../docs/STATUS.md).

## Actual 0.3.4 update failure and subsequent old-driver recovery

The latest driver recovery ran from `2026-12-30T08:43:12.8069505Z` to `08:43:14.4145195Z` through the normal UAC helper `recover-update`. It succeeded without project-made policy changes or automatic application launch; all six old 0.3.3 instances are Code 0 and running, and the driver recovery journal was cleared. The outer transaction remains `files-replaced`, with the previous application backup and recovery directory retained. See [normal driver recovery result](../artifacts/normal-driver-recovery-0.3.4-result.json). A read-only observation before recovery showed CIOptions changing from 1 to 0; the project did not perform that change. This result does not establish self-signed loading under ordinary enforced signing or after a restart. It is not a successful 0.3.4 update or fixed-kernel PCM result.

The UAC-authorized update ran on December 30, 2026, from `08:33:26` to `08:33:32 UTC`. The driver helper returned exit code 1 with `Partial driver update recovery required`. Updating the existing Input01–03 and Bus01–03 devices, then attempting to restore their old drivers, failed with `Code 52 / CM_PROB_UNSIGNED_DRIVER` and devnode status `0x01802401`. Evidence: [live result](../artifacts/upgrade-0.3.4-live-result.json) and [actual log](../artifacts/upgrade-0.3.4-live.log).

The independent snapshot immediately after the 08:33 failure confirmed that the six original instance IDs remained, all bound to `oem76.inf` / `0.3.3.0`, all with Code 52; the AuralisCable service was stopped. The profile, original installation records, previous application and driver backup, new package and durable recovery journal remained. That snapshot established preserved recovery material, not a working rollback. Its device state is superseded by the 08:43 driver recovery above; the outer application transaction is not yet confirmed complete. See [post-failure preservation snapshot](../artifacts/upgrade-0.3.4-preservation-independent.json).

Both packages pass ordinary SignTool `/pa` and catalog membership validation, while `/kp` does not chain to Microsoft Root. The matching Code Integrity event 3089 records `VerificationError=7`, `Invalid root certificate`; see [Code Integrity events](../artifacts/signing/code52-0.3.4-ci-events.json). Cryptographic package integrity and a trusted local test certificate do not establish Windows production kernel acceptance. A recorded restart requirement does not prove that restarting will resolve this signature rejection. No successful new-driver load, fixed Query / Read / Write, or PCM transfer is claimed.

## 0.3.3 installed failure and the 0.3.4 buffer fix

The pre-update installed-state review confirmed six running devices at version 0.3.3.0. Real queries reached the intended PortCls handler: a zero-length Query returned Win32 234 with 88 required bytes, and 4/40-byte buffers returned Win32 122 with the same required size. Full 88/128-byte Query and BasicSupport result copies returned **Win32 998**; the output remained unchanged. No audio stream was started by this probe. Evidence: `artifacts/private-bridge-live-probe-before.json`, `artifacts/private-bridge-independent-incident.json` and `artifacts/portcls-buffer-independent-review.json`. This supersedes the earlier offline-only statement that 0.3.3 had not been installed, but is not the current post-failure running state.

PortCls has already captured/mapped its property request buffers, which can be kernel addresses even when the original IRP RequestorMode is UserMode. The old handler re-probed those framework buffers with `ProbeForRead` / `ProbeForWrite` according to that original mode. The 0.3.4 fix in `src/common.cpp` and `include/PortClsPropertyBuffer.h` copies length-checked framework buffers under SEH without that second user-address probe. It retains access checks, bounded staging, copies outside the PCM lock and format generations. Wire protocol and hardware IDs are unchanged; `DriverVer=12/30/2026,0.3.4.0`.

The earlier pure-memory core and managed pre-transport tests did not traverse this PortCls buffer boundary. Their pass counts remain valid only for their stated scope and did not establish that the installed bridge could transfer PCM.

## Frozen 0.3.4 offline validation

- Release x64, 14 C++ source files, Microsoft C++ `14.51.36231`, WDK `10.0.26100.6584`, `/kernel /W4 /WX`; link and `InfVerif /v /w` passed. Unsigned build time: `2026-12-30T08:05:02.6201622Z`.
- `driver/tests/run-tests.cmd` passed **seven native executables**: the six core suites listed in the historical 0.3.3 section plus `portcls_buffer_test.exe`. The rerun includes bridge 189 checks, all 192 compiled formats, counter paths at 152 each and EOS 13640 cases.
- The new **47-check protected-memory regression** executes the production copy helper with page protection and boundary/error cases. Independent review reproduced **47 passed, 0 failed**. This validates the helper in a host process, not a loaded PortCls callback.
- Source / compiled-binary endpoint and direction checks passed **366**; the public Input Render / Bus Capture contract remains unchanged.
- Build/fix evidence: `artifacts/driver-0.3.4-bridge-fix-verification.json`; independent copy evidence: `artifacts/portcls-buffer-independent-review.json`. These pre-update reports explicitly record that the fixed driver was not installed at the time and a fixed-kernel Query was not verified. The later failed update is recorded separately above.
- The signed SYS is **140704 bytes**, signed at `2026-12-30T08:10:32.5624334Z` using the original public certificate identity. `artifacts/signing/release-0.3.4-bridge-fix-signing.json` records **25 passed checks**, with no private key in the payload or machine trust changes. Current member identities are in `package/test-signing.json`; prior-release hashes below cannot identify 0.3.4.

Still required for 0.3.4: successful kernel acceptance/load and loaded version confirmation; successful full Query / BasicSupport and bounded Read / Write; application → Input Render → private bridge → engine and engine → private bridge → Bus Capture → application PCM paths; format/generation transitions; all twenty simultaneous devices; real shared/exclusive behavior, drift, latency, removal, sleep/resume, long-duration pressure, Driver Verifier and HLK. Actual 384 kHz / 32-bit / 8-channel DAC operation is unverified. The pre-update running state of the six old devices does not establish these results for either version.

The updater targets the same install path and installationId, preserving original device instance IDs, user profiles/scenes and certificate ownership; quotas may stay equal or increase, but cannot shrink. It uses normal Restart Manager shutdown, staged application replacement with backup and a driver journal. The intended recovery restores old application/registration state and attempts the old driver. The first automatic recovery was incomplete; a subsequent normal helper retry restored the old drivers and cleared their journal. Keep both application directories, the recovery snapshots and any remaining outer transaction records until the application transaction is completed. These events do not validate reliable automatic rollback in every case.

## Historical 0.3.3 endpoint and bridge contract

- Input adapters expose only public Render (playback entry); Bus adapters expose only public Capture (recording exit). A default installation plans three of each, with 1–10 of each role. Each instance no longer exposes both public directions.
- The engine reads Input PCM and writes Bus PCM through the versioned private KS property protocol in `include/AuralisBridge.h`. It does not open a paired public Input Capture or Bus Render endpoint. Bn resolves only the same-number Bus Capture identity.
- Protocol version 1 uses bounded, pointer-free requests, exact role/index identity, PCM format, stream generation and monotonic byte positions. Transfers are frame-aligned and limited to 65536 bytes. Stale generations and malformed format/cursor/length combinations are rejected; format changes reset managed conversion state.
- Windows endpoint default format, active client format, private bridge format and internal float32 mix format are distinct. Format/rate conversion happens in the user-mode engine; no kernel resampler or floating-point DSP is present. Compatible stream-format leases are still validated within an adapter.
- INF names are `虚拟输入 1`–`虚拟输入 10`, `虚拟总线 1`–`虚拟总线 10`, with `播放` / `录音` pin labels and `DriverVer=12/30/2026,0.3.3.0`. Source and built SYS no longer contain the old Sample sink description. Windows name caches require reinstall/enumeration before installed names can be confirmed.

The old driver was observed with Input03 Render at 384 kHz / PCM32 and its public Capture at 44.1 kHz / PCM32; the shared FormatGate caused shared-capture initialization to fail with `0x8889000F`. That is the motivating old-driver diagnostic, not successful runtime evidence for the new one-way endpoints or private bridge.

## Historical 0.3.3 native build and host checks

Release x64 compiled **14 C++ source files** using Microsoft C++ `14.51.36231`, project-local WDK `10.0.26100.6584`, and `/kernel /W4 /WX`, then linked successfully. `InfVerif /v /w` reported `INF is VALID` and Windows Driver requirements passed. Unsigned build time: `2026-12-30T07:17:59.0429778Z`. The reproducible entry point is `scripts/Build-Driver.ps1`; `bin/x64/Release/build.json`, `compile.log`, `link.log` and `infverif.log` retain metadata and tool output. Signing changes the unsigned SYS digest.

`driver/tests/run-tests.cmd` compiled and passed all **six** executables with `/W4 /WX` after the bridge changes:

| Executable | Coverage | Result |
| --- | --- | --- |
| `pcm_ring_test.exe` | Frame alignment, wrap/overrun/underrun, independent readers, format leases, fractional timing and stalled producer/consumer recovery | PASS |
| `format_table_test.exe` | Actual compiled KS formats, masks, arithmetic, ranges/pointers and format leases | 192 checks passed |
| `counter_math_test.exe` | Exact reference/boundary vectors through x64 intrinsics | 152 checks passed |
| `counter_math_portable_test.exe` | The same vectors through portable integer arithmetic | 152 checks passed |
| `stream_boundary_test.exe` | Aligned EOS boundaries, full-buffer aliases, delayed callbacks and multichannel alignment | 13640 cases passed |
| `bridge_core_test.exe` | ABI, role boundaries, actual PCM bytes, cursors and format generations | 189 checks passed |

`node driver/tests/endpoint_names_test.cjs --binary driver/bin/x64/Release/AuralisCable.sys` passed **366** read-only checks: UTF-16LE INF, all twenty stable hardware IDs, per-role/index registry identity, exact one-way interfaces, pin-name GUID agreement, and absence of Sample sink text in source/binary. No installed registry or device was changed.

| Independent report | Result and scope |
| --- | --- |
| `artifacts/bridge-protocol-review.json` | 49804 checks, 0 failed; pure-memory protocol, malformed inputs, PCM boundaries and generation behavior. No driver installed or audio endpoint opened. |
| `artifacts/managed-bridge-review.json` | 21 passed, 0 failed; ABI, metadata adoption, generation resets, cursor replay/overflow guards, lifetime and pre-transport branches. Uses an invalid non-owning SafeFileHandle; never calls Open or native transport. |
| `artifacts/device-formats-verification.json` | 15 passed, 0 failed; independent settings, format candidates/headers, buffers, valid bits, ABI and generation/cursor rules. No audio device opened. |
| `artifacts/device-render-rates-verification.json` | 16 passed, 0 failed; rate/conversion-generation behavior without opening audio endpoints. |

These suites exercise shared native core and managed boundary logic. They do not traverse an installed PortCls filter, perform a real `IKsControl::KsProperty` transfer or prove new kernel data-path reachability. Suite counts are separate, not cumulative.

## Historical 0.3.3 self-signed package

The 0.3.3 driver was signed at `2026-12-30T07:22:00.8551001Z`, reusing the original certificate identity. Its signed SYS was 141216 bytes. `artifacts/signing/release-0.3.3-directional-signing.json` records **25 passed checks**, exact member identities and no private key in the payload. The offline EXE verification (`artifacts/setup-0.3.3-final-verification/verification.json`) also reported a valid driver signature. That signing/verification run did not import certificates or install/load the driver; the user subsequently installed 0.3.3, with the failed live Query result recorded above. Historical package hashes are retained in [STATUS.md](../docs/STATUS.md).

## Historical offline boundary and subsequent 0.3.3 runtime result

At the original offline build stage, installation, loading and real PortCls dispatch were not exercised. Subsequent pre-update user-machine evidence confirmed six running 0.3.3 devices and the intended property-handler dispatch, but full result copies failed with Windows 998. The later 0.3.4 update initially left all six old instances at Code 52, before the normal helper retry restored them to Code 0, as recorded above. Neither end-to-end PCM path has passed; the remaining runtime scope is listed for 0.3.4 above.

Default-format writes and system-default takeover have separate software tests using fake policy adapters. They do not prove that Windows accepts real compatibility-policy writes. Installation uses normal Windows PnP and actual errors, without a TESTSIGNING / Secure Boot / HVCI preflight gate or policy changes. Windows still decides whether a self-signed driver may install or load.

The original offline suites did not perform installation, trust-store or system-policy changes. This is a statement about those suites, not the user's later installed state. The earlier pre-0.3.3 format-conflict diagnostic, subsequent 0.3.3 Windows 998 property probe and failed 0.3.4 kernel loading are distinct runtime evidence. Successful 0.3.4 loading remains unverified after the actual update attempt.

## Historical 0.3.0–0.3.2 self-signed package

The following identities and signature results belong to the previous driver reused by 0.3.0, 0.3.1 and 0.3.2. **They do not identify the rebuilt 0.3.3 driver.**

`scripts/Sign-Driver.ps1` (PowerShell 7.2 or later) signs the SYS with SHA256, runs the project-local Inf2Cat, then signs the resulting CAT with SHA256. Inf2Cat checked all twenty model sections for `10_VB_X64`, `10_CO_X64`, `10_NI_X64`, and `10_GE_X64` with no errors or warnings. These tool targets do not establish successful runtime compatibility on all Windows versions.

The dedicated self-signed certificate uses RSA 3072, SHA256, DigitalSignature key usage, Code Signing EKU, and a critical end-entity (not CA) basic constraint. It is valid from `2026-12-29T04:38:53Z` through `2028-12-30T04:38:53Z`. No public timestamp or production Microsoft driver signature is claimed.

| Historical package member | SHA-256 |
| --- | --- |
| `AuralisCable.inf` | `7797132BB2F6EFBE5F89CE384C3DA47A592818F2539DFBFA20C3E3DC8505F719` |
| `AuralisCable.sys` (136096 bytes, embedded signature) | `473D9D760933E4F036A57395F48EC5BAEB5CE121673D7C19951FBCC7DD0533C8` |
| `AuralisCable.cat` (4762 bytes) | `5E66D0F9D8889D7EDADE1DB0D1958F86C63EAFA7C32B321EFBCEA097FA97CAB1` |
| `Auralis-Test.cer` (public DER certificate) | `2C57DE02D63E588ACEE743E40B8F04DBD4F445501B676A2B2C5C1EFB9671ADCF` |

The certificate's SHA1 identifier is `5CED3E7BBDC79ECBE6418F91B9BDBF20A4F972C8`; SHA256 is the certificate pin. Metadata is in `package/test-signing.json` (`schemaVersion: 1`, `scheme: self-signed-test`). The build key remains outside the package under `artifacts/signing/private`, with write/read access limited to the current account, SYSTEM and administrators. The random PFX password is stored separately using CurrentUser DPAPI. Neither private file belongs in source control or a distributable.

`scripts/Test-DriverSignature.ps1` independently passed 25 checks: custom-root Code Signing chain without machine trust changes; CAT CMS cryptographic signature, exact signer and SHA256 digest; whole-file hashes; native Windows SHA256 CAT membership for INF and SYS; and the SYS embedded WIN_CERTIFICATE bounds, CMS cryptographic signature, digest and exact signer. Its report is `artifacts/signing/final-verification.json`.

`installer/tests/Verify-DriverSigning.ps1` passed eight scenarios, including seven intentional invalid packages: modified INF, SYS body, CAT CMS and SYS embedded CMS even after rewriting the claimed file hashes; wrong certificate pin; certificate path traversal; and a forbidden private-key file. Reports and retained fixtures are in `artifacts/signing/final-regression-v2`. An independent review reproduced the embedded CMS tamper case: CAT membership still passed because Authenticode excludes the certificate table, while the new explicit embedded-signature check correctly rejected it.

No trust store import, test-signing or Secure Boot change, device installation, kernel load or registry write was performed to create or verify this package. Self-signing does not make this a retail production driver. Host boot policy, explicit certificate trust, actual installation, Code Integrity/HVCI behavior, endpoint transport and all runtime tests below remain separate gates.

## Original unsigned build artifact

- Build time: `2026-12-29T17:59:39.3629186Z`.
- Target: Release x64, Windows 10 or later.
- Compiler: Microsoft C++ `14.51.36231`, `/kernel /W4 /WX`.
- Project-local WDK: `10.0.26100.6584`.
- Result: 14 source files compiled, native driver linked, and `InfVerif /v /w` reported `INF is VALID`.
- Binary: `package/AuralisCable.sys`, 134144 bytes.
- SYS SHA-256: `556F1CC0AAD651E50B6E3FFDB8349581D2902833A882D0FDC528838C3AB102DD`.
- INF SHA-256: `7797132BB2F6EFBE5F89CE384C3DA47A592818F2539DFBFA20C3E3DC8505F719`.
- Signing state at this original build stage: unsigned; no catalog had yet been generated. The earlier signed package identities are recorded above; current `bin/x64/Release` files belong to a later rebuild.

These original identities are retained only for history. Current `bin/x64/Release/build.json` describes the 0.3.4 unsigned build input; signing changes its SYS digest.

## Historical pre-0.3.3 native test result

The earlier driver passed all five then-existing executables with `/W4 /WX`. Later six- and seven-suite results are recorded above:

| Executable | Coverage | Result |
| --- | --- | --- |
| `pcm_ring_test.exe` | Configurable frame size, wrap/overrun/underrun, independent readers, format leases, fractional frame timing, and stalled producer/consumer recovery | PASS |
| `format_table_test.exe` | All 192 actual compiled format entries, exact KS data ranges and pointers, masks, arithmetic, default/max formats, and agreement with format leases | PASS |
| `counter_math_test.exe` | 152 exact reference/boundary vectors using x64 compiler intrinsics | PASS |
| `counter_math_portable_test.exe` | The same 152 vectors through the portable integer implementation | PASS |
| `stream_boundary_test.exe` | 13640 aligned EOS boundary cases, full-buffer end aliases, delayed callbacks, and packed multichannel frame alignment | PASS |

The simultaneous-stall regression uses 1920-byte DMA buffers and a 192000-byte elapsed timeline. The producer advances a 190080-byte gap and publishes the recovered 1920-byte tail; a consumer skips the same missing interval and reads that exact tail. Separate cases verify that reading after the gap but before publishing the tail returns silence without consuming future samples, and that pre-gap history cannot reappear.

An independent read-only review rechecked the generalized formats, transport bounds, frame timing, EOS clipping, proposed-format validation, notification-list locking, timer teardown, and final gap recovery. The reviewer independently reran the five native test executables successfully and reported no remaining concrete defect within that review scope. This is not a runtime or certification result.

## Historical runtime boundary

The previous record did not establish signed installation, kernel loading, full endpoint transport, scheduling stability or certification. It cannot replace the new-driver runtime checks above.

The old architecture exposed both public directions per adapter and required one shared device format. Its conflicting opens returned `STATUS_DEVICE_BUSY`; this historical limitation is not the new public endpoint contract. The previous 131072-byte ring retained approximately 10.67 ms at maximum format; missed deadlines could cause silence or dropped old frames.

Those historical offline checks did not perform driver installation, kernel loading, test-signing changes, Secure Boot changes, global timer changes or Windows audio-service changes.
