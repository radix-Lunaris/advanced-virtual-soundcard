# Driver review — 2026-12-29

This independent source review covers the final Auralis render-to-capture transport, WaveRT integration, format negotiation, and package models. It supersedes the initial fixed 48 kHz/stereo review. It includes the final producer-gap change and build recorded at 2026-12-29T17:59:39.3629186Z. No driver was installed or loaded during review.

## Verdicts

**Code quality: passes this scoped static review.** The concrete defects identified during review have been corrected and rechecked in the current source. No identified blocker remains in the inspected custom data path. This does not establish verified kernel execution, complete race freedom, audio interoperability, or production readiness.

**Specification: driver functionality is implemented; the full product requirement is only partly demonstrated.** Each adapter exposes paired render/capture endpoints with instance-owned storage. The INF provides ten Input and ten Bus hardware IDs. The driver supports multichannel native PCM/float formats. Instance-count selection, routing, faders, mixing, and physical output belong to the installer and user-mode engine, outside this driver review. This driver does not replace Windows Audio Service or globally remove the Windows shared audio engine. The product must use its documented exclusive output path where bypassing shared-mode processing is required.

## Current source reviewed

- driver/include/AuralisFormats.h:4 defines 192 exact formats: twelve sample rates from 32 kHz through 384 kHz; 2/4/6/8 channels; PCM16, packed PCM24, PCM32, and float32. The default is 48 kHz stereo PCM16. Format and KS range tables agree on subtype, rate, channels, block alignment, byte rate, valid bits, and speaker mask.
- driver/include/FormatGate.h:35 and driver/src/common.cpp:5133 reserve an exact format while any stream object remains open. Conflicting opens return STATUS_DEVICE_BUSY. The last close resets the ring. Stream initialization acquires one lease, including correct cleanup if later initialization fails. Different adapters can use different formats.
- driver/include/PcmRingCore.h:9 contains a 131072-byte ring with capacity rounded to whole frames. Capture and loopback streams have independent cursors. Reads clear the destination and expose only valid retained samples. Underrun does not consume future data. Dropped producer intervals advance the timeline and invalidate old ring contents without copying a large silence buffer.
- driver/src/common.cpp:80 owns the lock, ring, and gate per adapter. Adapter/stream state, format copies, and notification entries used during streaming are nonpaged. Observed lock ordering is position lock then cable lock; no reverse acquisition was found. Each cable lock covers at most a 4096-byte whole-frame copy.
- driver/src/EndpointsCommon/minwavert.cpp:209, :1448, :1597, and :2116 handle exact-table intersection and format/proposed-format validation. Length checks precede extensible-format access, property SET validates its payload size, legacy WAVEFORMATEX SET remains supported, and invalid pins are rejected before table indexing. Discovery remains available while the format lease is held.
- driver/src/EndpointsCommon/minwavertstream.cpp:443 limits event buffers to 1 MiB total and 128 KiB per packet; legacy buffers are limited to 128 KiB. Packets and positions remain whole-frame aligned. Mapping failure frees the allocation and returns failure. QPC conversion uses integer wide arithmetic, and fractional-frame carry avoids periodic 44.1 kHz rounding loss.
- driver/src/EndpointsCommon/minwavertstream.cpp:41 quiesces the notification timer before releasing callback dependencies. Event list mutation/traversal shares the position lock. Methods that execute with a spinlock held are resident. STOP resets position, packet, EOS, and frame-clock state; PAUSE cancels the timer before its final position update.
- driver/package/AuralisCable.inf:14 declares twenty explicit root models with distinct friendly names and render/capture registrations, targeting x64 Windows build 19041 or later. The INF declares available models; the installer chooses the instances.

## Findings corrected during review

All rows describe earlier revisions; none is an outstanding finding in the final reviewed source.

| Earlier defect and effect | Current correction/evidence |
| --- | --- |
| Inherited singleton rejected the second adapter. | Per-instance allocation/counting; common.cpp:561, :609, :653. |
| Destruction released timer dependencies before callback completion, permitting use after free. | Timer deletion/wait precedes cleanup; minwavertstream.cpp:41. |
| Render transfer depended on sample recording settings; reachable SaveData cleanup referenced uninitialized state. | Transfer is unconditional; active SaveData/tone calls are removed. Loopback protection zeroes capture bytes under the stream lock. |
| Byte rate was not checked before arithmetic; proposed-format indexed untrusted pins. | Exact sample/block/byte-rate checks, WFX/EXT length checks, property payload bounds, and dual pin bounds; minwavert.cpp:1448, :1597. |
| PCM24 write/EOS offsets could split a frame. | Offsets and EOS lengths must be multiples of nBlockAlign; minwavertstream.cpp:929; MiniportStreamAudioEngineNode.cpp:806. |
| Counter multiplication overflowed at long uptime; capture timestamp described the packet end. | CounterMath.h uses wide integer scaling; packet timestamp now identifies its first sample, minwavertstream.cpp:904. Presentation blocks use frame division. |
| Packet query returned stale progress or could consume pending timer notifications. | Packet count derives from linear progress, with a separate last-notified counter; minwavertstream.cpp:1051, :1392, :1682. |
| DMA-size EOS and updates crossing multiple wraps could miss the end and replay data. | Distance-based clipping plus completed flag; StreamBoundary.h; minwavertstream.cpp:1354. |
| Notification unregister could free an entry during timer traversal; newly locked methods were initially pageable. | Shared position lock, free after removal/unlock, resident code; minwavertstream.cpp:552, :598, :1673. |
| Failed DMA mapping could report allocation success. | Both mapping paths free the MDL pages and fail; minwavertstream.cpp:502, :748. |
| Capture stalls retained old backlog; the intermediate skip fix then counted overwritten frames twice. | Advance the original cursor with saturation before clamping; PcmRingCore.h:84; minwavertstream.cpp:1424. |
| Shared render/capture stall compressed producer time and skipped the newly recovered tail. | AdvanceGap records missing time and invalidates history in O(1) before publishing the tail; PcmRingCore.h:43; minwavertstream.cpp:1463. The 190080-byte gap + 1920-byte tail regression now returns actual tail audio. |

## Verification

The owner completed a fresh x64 Release build with /kernel /W4 /WX. Build metadata records MSVC 14.51.36231 and WDK 10.0.26100.6584. driver/bin/x64/Release/infverif.log reports INF is VALID under Windows Driver requirements. The reviewer independently checked that build and package SYS hashes match:

    556F1CC0AAD651E50B6E3FFDB8349581D2902833A882D0FDC528838C3AB102DD

After the final producer-gap change, the reviewer independently ran driver/tests/run-tests.cmd, exit code zero. All five suites passed:

1. Ring, independent readers, overwrite/underrun, format gate, frame clock, original-cursor skip, and producer-gap regressions. Gap tests include packed-frame alignment, old history invalidation, no tail yet, and reset.
2. All 192 compiled generated formats, exact KS ranges/pointers, and gate agreement.
3. Counter math against 152 exact boundary/reference vectors using native x64 intrinsics.
4. The same vectors using the portable integer implementation.
5. EOS aliases and clipping, including 13,640 packed/multichannel position/request combinations.

These are native user-mode tests of shared transport/math code. They do not exercise PortCls, DPC scheduling, PnP, memory pressure, device defaults, or audio clients. Format rejection handlers were inspected statically; malformed requests were not sent to a loaded kernel driver.

## Remaining validation boundary

The package was unsigned and uninstalled at the time of this review. The later 0.3.0 delivery includes a self-signed test driver; its current signatures, hashes and offline verification are recorded in [STATUS](../STATUS.md). Audible transfer, actual latency, Driver Verifier, HLK, production signing, device removal, and suspend/resume remain unverified. An isolated Windows validation should cover twenty-instance enumeration/isolation, matching and conflicting formats, shared/exclusive clients, startup underrun, sustained PCM24/eight-channel float transfer, packet/EOS behavior, callback/list pressure, repeated open/close, removal, and sleep/wake.

The ring retains about 10.67 ms at the maximum format. Scheduling stalls intentionally discard unrecoverable old audio; elapsed-time advancement is bounded for pathological pauses. These recovery limits do not establish glitch-free operation on untested hardware.
