# Independent bridge integration review

The review changed no production files, installed no driver, changed no Windows trust or boot settings, and opened no audio endpoint.

Executed results:

- `artifacts/bridge-protocol-review.json`: 49,804 native pure-memory assertions, zero failures, rebuilt against the final native header with MSVC `/W4 /WX`.
- `artifacts/managed-bridge-review.json`: 21 independent managed scenarios, zero failures. This test constructs the real client with an invalid, non-owning `SafeFileHandle` and uses only metadata adoption and branches that return before any native transport.
- `artifacts/desktop-lifetime-verification.json`: 54 actual WPF/tray and synthetic DSP scenarios, zero failures. Eight new checks exercise the actual device-picker `ComboBox` choices and legacy direction migration.

The native review covered `driver/include/AuralisBridge.h`, `PcmRingCore.h`, `driver/src/common.cpp`, role registration in `adapter.cpp`, property dispatch and per-role wave tables, and generated INF identities. The managed review covered `VirtualCableNative.cs`, `VirtualCableProtocol.cs`, `VirtualCableClient.cs`, and the capture/render format-reset integration in `AudioEngine.cs`.

Native handler conclusions:

- Request lengths are checked before copying. Frame multiplication follows a division bound and remains within 65,536 PCM bytes. Write headers are snapshotted before payload allocation, and the payload is copied to nonpaged storage before acquiring the adapter spinlock.
- User buffers are accessed at `PASSIVE_LEVEL`, within exception handling and with user-mode probing. The PCM spinlock never encloses a user-buffer copy.
- Every frame-aligned lock chunk is at most 4,096 bytes and rechecks the original format generation. A read that encounters a generation change discards its accumulated PCM bytes.
- First-open format acquisition, ring configuration, and generation publication share the adapter lock. Last-close resets the ring and ends the generation. Format matching includes valid bits, speaker mask, and subtype.
- Rings, format gates, bridge metadata, and locks belong to each adapter instance. The bridge properties retain no kernel session and take no opposite-direction stream lease.

Managed findings resolved by the owner during review:

- Discovery formerly selected the first matching role/index. It now rejects distinct matching `DevInst` values and releases the previously selected handle, while allowing the wave/topology interfaces of the same adapter.
- Metadata adoption formerly accepted a changed format or active state within the same generation. It now rejects those responses and backward position updates.
- Read cursor validation now rejects replay, impossible byte deltas, partial-frame positions, and positions outside the retained window.
- Protocol format validation now matches the implemented decoders, including 24 valid bits in a 32-bit PCM container.

The independent managed tests verify real client generation adoption, native rate/channel/valid-bit reporting, dirty-generation read/write suppression, inactive discard, span bounds, direction guards, throttled query early return, software-pacer catch-up bounds, instance state isolation, owner-thread lifetime rules, and unmanaged buffer/handle cleanup. They do not intercept or simulate successful `DeviceIoControl` calls.

Limits of this review:

- PortCls dispatch, faulting user-buffer probes, actual driver unload, unplug, and external application format changes have not been exercised in a loaded kernel driver. Those require an installed-driver test on a suitable host.
- Bus pacing currently uses the software clock at the external stream's reported native rate. There is no capture-consumer position feedback in the protocol, so long-term behavior between independent physical clocks still needs a live endurance test.
- Duplicate adapter rejection is inspected in the actual native discovery loop; it is not tested by installing duplicate devices.

## Later installed-driver incident: version 0.3.3 / Windows 998

The first loaded-driver Query investigation exposed a defect outside the pure-memory tests above. The original `common.cpp` used the originating IRP's `RequestorMode` to probe the framework's `PCPROPERTY_REQUEST.Value` and `Instance` buffers as user addresses. PortCls supplies framework-owned buffers; that requestor mode does not identify their current address space. The repeated probe can reject a valid framework mapping.

Installed 0.3.3 evidence shows all six wave interfaces return the expected short-buffer contract but fail with Windows 998 on Query88, Query128, and BasicSupport4/40, exactly where the helper first copies into the framework buffer. The earlier pure-memory results did not exercise this boundary and did not establish driver usability.

The 0.3.4 source removes the duplicate probe and keeps length checks, structured exception handling, staging, access checks, and generation protection. Independent Windows protected-memory execution of the production helper passes 47 checks. A real loaded 0.3.4 Query is still required before claiming this incident fixed on the user's host.

- Installed incident snapshot: `artifacts/private-bridge-independent-incident.json`.
- Independent protected-memory review: `artifacts/portcls-buffer-independent-review.json`.
- Live evidence validator: `tests/bridge-review/Verify-LiveBridgeEvidence.ps1`; the known-broken 0.3.3 report deliberately fails with 22 passes / 26 failures in `artifacts/private-bridge-live-acceptance-before.json`.
- Detailed buffer-model review: `tests/bridge-review/portcls-buffer-acceptance.md`.
