# PortCls property-buffer acceptance review

This independent review modifies no production source, installs no driver, starts no audio stream, and changes no audio policy. It uses the existing read-only live probe report and executes the production helper's protected-memory test.

## Observed 0.3.3 boundary

`artifacts/private-bridge-live-probe-before.json` records six waveform interfaces. Every waveform interface has the same pattern:

| Request | Result |
| --- | --- |
| Query, zero output bytes | Error 234, required size 88 |
| Query, 4 or 40 output bytes | Error 122; failed-call returned-byte fields are not relied upon |
| Query, 88 or 128 output bytes | Error 998 |
| Basic support, 4 or 40 output bytes | Error 998 |

The size-only paths reach the custom handler, and the zero-output request reports the expected required size. Every custom operation that copies an actual response fails. This is strong evidence for the old response-copy path, rather than absent property registration or an incorrect user-mode structure size. It does not by itself prove the exact address observed inside PortCls.

## Contract and source review

The official [Audio Property Handlers](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/audio-property-handlers) page describes the framework's `PCPROPERTY_REQUEST`: `Instance` addresses data after the original property descriptor, `Value` addresses property operation data, and the supplied sizes bound those regions. A filter request has `Node == ULONG(-1)`. The [PCPROPERTY_REQUEST definition](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/portcls/ns-portcls-_pcproperty_request) distinguishes these framework fields from the underlying IRP.

Microsoft's [Sysvad sample](https://github.com/microsoft/Windows-driver-samples/blob/main/audio/sysvad/EndpointsCommon/minwavert.cpp) checks the framework lengths before accessing `Instance` and `Value`; it does not reclassify their address spaces from the original IRP requestor mode. The source and documentation do not state that every framework pointer is always a kernel address, so that broader claim should be avoided.

The [ProbeForWrite documentation](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wdm/nf-wdm-probeforwrite) limits that routine to user address ranges. Kernel addresses raise an exception. Consequently, an original user request does not justify probing a buffer supplied later by PortCls as though it must still be a raw user virtual address.

The source fix removes this inference. The new `PortClsPropertyBuffer.h` copies only the already length-checked framework region within SEH. `BridgeProperty` still runs at passive level, snapshots input before acquiring the PCM lock, allocates its own nonpaged PCM staging buffer, limits transfers, and performs no user-buffer copy under that lock. No embedded protocol pointer is accepted. No additional source blocker was found.

## Executed helper checks

Ran `driver/tests/portcls_buffer_test.exe`: **47 checks, zero failures**. This executes the actual production copy helper against real Windows read/write, read-only, and no-access pages, guarded boundary crossings, null addresses, zero lengths, and the full 65,536-byte payload. It confirms SEH handles inaccessible memory and successful copies preserve exact bounds. The JSON evidence includes executable and production-header hashes.

This is a Windows memory-protection test, not a loaded PortCls test. It cannot independently demonstrate that the replacement driver now satisfies an actual `IOCTL_KS_PROPERTY` call.

## Loaded-driver acceptance still required

After an explicitly authorized update loads the fixed binary, repeat the same query-only probe while keeping audio pins closed. The following are the acceptance conditions:

1. All six waveform interfaces accept 88-byte and 128-byte Query outputs, returning an 88-byte valid role/index/version response. Topology interfaces may continue to reject the custom set.
2. Basic support returns valid flags in four bytes and a valid description in 40 bytes, without error 998.
3. Zero-size and truncated Query responses retain their size-query behavior; no stale caller bytes are interpreted as successful metadata.
4. Production `VirtualCableNative.Open` resolves both installed roles, returns metadata, and disposes the handle. No audio stream or format lease is opened.
5. Record the installed SYS/INF version and on-disk hash, then require the actual Query results above. A service-path file hash does not independently identify the image already mapped into the kernel, and merely replacing an installation-folder file is insufficient.
6. A subsequent inactive Read should return an inactive response, and inactive Write should report not-ready. These operations should be attempted only when inactivity is positively established, to avoid any PCM mutation during playback.

The independent result is recorded in `artifacts/portcls-buffer-independent-review.json`, with `fixedKernelPropertyResultVerified: false` until a fixed loaded-driver probe is available.
