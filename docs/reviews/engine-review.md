# Audio engine review

Review scope: `src/Auralis.Core`, with SDK ABI comparison against installed Windows SDK 10.0.26100.0. This is a source review, not a claim of successful audio playback or kernel-driver transport.

## Initial findings

1. **Blocking — incorrect IMMDeviceCollection IID.** `WasapiNative.cs` declares `0BD7A1BE-7A1A-44DB-8397-C0A1D51C6AA3`; `um/mmdeviceapi.h:567` specifies `0BD7A1BE-7A1A-44DB-8397-CC5392387B5E`. Enumeration fails at the collection COM conversion before any engine start. Parent independently reproduced enumeration failure. Sent to implementer.
2. **Important — polling supplies at most one block per scheduler wake.** Initial `AudioEngine.cs:134–159` renders at most `BlockSize` master frames, pumps at most one block to each secondary sink, and calls `Thread.Sleep(1)`. On this host, 30 direct `Thread.Sleep(1)` measurements averaged 15.014 ms (minimum 4.731 ms, maximum 16.208 ms). The default 256-frame block contains only 5.333 ms at 48 kHz, so the loop cannot sustain output once prefill drains. The same issue applies to secondary sinks. The fix must refill all currently writable frames with bounded fairness and use event or suitably precise wake scheduling; changing only the sleep interval does not handle delayed wakes. Sent to implementer.
3. **Known fidelity limitation — unfiltered downsampling.** `CaptureResampler` in `StereoRing.cs` linearly interpolates and skips source samples without an anti-alias low-pass filter. At 96 → 48 kHz it selects source frames 0, 2, 4, and so on, allowing ultrasonic source content to alias into the audible band. Use filtered resampling or explicitly restrict/document higher-rate capture. The implementer had already disclosed linear interpolation as a limitation.

## Checks without additional findings

- All other declared device/audio COM GUIDs and their method order match local `mmdeviceapi.h`, `audioclient.h`, and `propsys.h`.
- `WAVEFORMATEX` and extensible offsets, channel-frame stepping, signed 16/24/32-bit decoding, unsigned 8-bit decoding, float finite handling, and negotiated render encoding are internally consistent for the advertised stereo engine.
- Streams create, access, and release their clients on the same worker thread; COM initialization counts are paired.
- Failed multi-device startup disposes already-opened streams; exclusive failures are surfaced without silently retrying shared output.
- Source ring bounds and normal single-owner indexing, stereo route isolation, gain/mute/solo and output ceiling semantics showed no blocking defect in the focused review.

## Initial verdict

Spec compliance: pending fixes to findings 1 and 2 and runtime device enumeration.

Task quality: not approved while scheduler finding 2 remains. High-rate capture fidelity remains a documented limitation unless corrected.

## Scoped re-review after fixes

- Finding 1 **addressed**: the collection IID now matches the SDK, and parent reports successful real endpoint enumeration.
- Finding 2 **addressed** in code: master and secondary outputs refill all current vacancies through bounded passes. `WasapiTiming` uses a one-shot 1 ms high-resolution waitable timer with matching Win32 signatures and handle access flags; the coarse `Thread.Sleep(1)` loop was removed. Parent reports shared Realtek processing at approximately 48 kframes/s.
- Finding 3 **addressed**: capture conversion now uses a cached 64-tap, 1024-phase Blackman-windowed sinc FIR and exact pass-through for equal rates. The causal index `tap + fraction - 31.5` correctly implements a fixed filter delay, and the 128-frame history safely contains the 64 taps.

Additional numerical verification linked the actual `StereoRing.cs` into a temporary .NET 10 console project and passed: 96 → 48 kHz constant gain error 0; a repeating `[1, -0.5, -0.5]` source at 96 kHz (32 kHz source content) yielded output RMS `2.817E-5` after warm-up; 43-frame packets and whole-buffer processing were bit-identical; 48 kHz pass-through was bit-exact. No project source was changed for this check.

### Remaining observed runtime defect

Parent reports Realtek exclusive initialization and `Start` succeed but `ProcessedFrames` stays unchanged for 1.606 seconds, while status remains running. The implementer is investigating this hardware-specific stall. Each output needs a progress watchdog (successful submissions and preferably `IAudioClock` advancement) so a stalled sink reports an explicit device error and releases resources, rather than showing indefinite running status. Monitor secondary sinks as well as the master; choose a timeout long enough for the negotiated hardware buffer. No automatic shared-mode fallback should be introduced.

Current scoped verdict: original three findings addressed; overall runtime approval remains pending the exclusive-device stall diagnosis or explicit, verified fail-fast behavior for that device.

## Exclusive-device diagnosis and implementation verification

The following records the implementer's subsequent diagnosis and runtime evidence; it does not broaden the original source review into certification of every audio device.

The Realtek exclusive client successfully initialized and its `IAudioClock` advanced, but `GetCurrentPadding` continued reporting the entire buffer as occupied. The initial timer-driven renderer therefore never discovered writable frames. Exclusive rendering now uses `AUDCLNT_STREAMFLAGS_EVENTCALLBACK`, requests equal buffer duration and device period, and stages complete negotiated hardware packets before `GetBuffer`/`ReleaseBuffer`. Engine DSP blocks may be smaller than a device packet: a 256-frame block followed by its 224-frame tail correctly fills a 480-frame hardware packet. Temporary `AUDCLNT_E_BUFFER_ERROR` leaves the staged packet intact for the next event. Shared output remains an explicit user choice; failed exclusive initialization does not fall back to it.

An additional Realtek-specific throughput problem remained with the device's accepted minimum period. Isolated output-only and direct event-wait probes still delivered only approximately 34 kframes/s at a 256-frame / 5.33 ms period, independently of capture, DSP and engine polling. Using this device's reported default 10 ms period restored the expected rate with the same 48 kHz / 24-bit PCM format. Exclusive initialization now selects a period at least as long as the reported default period, while retaining the configured DSP block size. The actual negotiated period and buffer are exposed through diagnostics rather than presented as the requested DSP latency.

Every output now checks both submission activity and `IAudioClock` advancement, with a timeout of at least one second or four hardware buffer durations, whichever is longer. An output that stops progressing faults the engine explicitly and releases the streams. Secondary outputs are checked as well as the master.

Fresh explicit Realtek tests used a real capture endpoint and a muted render bus; captured audio was neither recorded nor saved. `tests/Auralis.Verification` with `--hardware-smoke --exclusive-smoke --capture-name Realtek --render-name Realtek` passed **32 tests, zero failures**. Shared output processed 78,240 frames in 1.613 s (48,519 frames/s); exclusive output processed 76,800 frames in 1.602 s (47,950 frames/s). Both reported zero xruns and stopped cleanly. Exclusive diagnostics reported 48 kHz, two native channels, 24-bit PCM, a 480-frame buffer, 10 ms default period and 3 ms minimum period. Multiple exclusive reopen attempts also succeeded.

These measurements establish the corrected behavior on this particular Realtek endpoint at 48 kHz / two channels / 24-bit PCM. They do **not** establish physical-device support for 384 kHz, 32-bit output, eight-channel hardware, other vendor drivers, or long-duration stability. Such formats are negotiated strictly and unsupported combinations fail explicitly.

## Generalized engine verification

The engine now processes configurable 32–384 kHz rates and 2/4/6/8 interleaved channels per strip. Format tests cover PCM16/24/32 and float32 header construction and channel-preserving conversion; actual physical support remains device-dependent. The software-only 384 kHz / eight-channel internal-clock scenario sustained 383,116 frames/s and verified every channel's routed sample value. Eight-channel 96 → 48 kHz FIR conversion remains packet-boundary independent, with the 32 kHz test tone reduced to RMS `2.817E-5` after warm-up.

All configured buses are computed without requiring a WASAPI output. External inputs are cleared before the synchronous source-provider hook. Hook order is `InputsPreparing`, then `InputsPreparedBeforeDsp` for insert send/return, then strip/bus DSP, then `OutputsProcessed`. An optional cumulative native frame clock takes priority over WASAPI output clocks; a deterministic test verified exact processing of non-block-aligned native-frame advances and insert-hook ordering. A stalled or reset external master reports an explicit error. ASIO host transport and UI integration are separate components; these engine tests verify the clock and hook contract, not an unperformed ASIO hardware session.

The latest base verification run passed **30 tests, zero failures** before the three additional permanent format-test groups were connected to the main entry point. These counts are intentionally separate from later project-wide test runs.

The connected-provider lifecycle guard subsequently added `ConfigurationValidating`, a synchronous control-thread event before any new worker or device is started. ASIO routers can reject a changed rate, strip width, buffer size or channel identity while their old connection remains open. A test verifies rejection before audio callbacks, successful retry, and isolation of the validator's mutable configuration copy. With this fifth engine scenario and all three format groups connected, the fresh main verification run passed **34 tests, zero failures**. The software-only 384 kHz / eight-channel scenario in that run sustained 382,692 frames/s.

## Prepared hot-update plans

A later DSP review identified large first-enable allocations in the audio-thread construction of updated plans. Initial input/output buffers and initial `MixerPlan` construction now occur in `StartAsync` on the control caller. Live updates call `PrepareUpdate` on the control thread and atomically publish a prepared configuration/plan pair. The audio owner adopts the newest pair with `ApplyConfiguration` at a block boundary. Control-side preparation does not reconfigure running processors. Scratch storage and histories remain reusable; same-kind effect parameter updates keep their tails, while an explicit effect bypass/kind change prepares a fresh chain off the audio thread. Intermediate prepared plans may be superseded before adoption.

A permanent engine scenario exercises six superseded updates at 384 kHz / eight channels, first enabling a two-second strip delay, chorus, auxiliary effect and lookahead limiter, and then restoring bypass plus a known gain. Final output samples match the newest configuration. The largest observed allocation segment on the audio thread was 16,416 bytes, including periodic status/diagnostic publication; the previous tens-of-megabytes delay/effect allocation is no longer performed there. This test deliberately does not claim that all status publication is allocation-free or that arbitrary DSP workloads satisfy every sub-millisecond deadline.

After this change, the full explicit Realtek hardware command above passed **37 tests, zero failures**. Shared rendering processed 77,760 frames / 1.602 s = 48,542 frames/s and exclusive rendering processed 77,280 frames / 1.612 s = 47,936 frames/s, both with zero reported xruns and clean stop. Exclusive remained 48 kHz / two channels / 24-bit PCM with a 480-frame, 10 ms device period. The same run's software-only 384 kHz / eight-channel clock sustained 382,726 frames/s.

`EngineStatus.LatencyMs` estimates device buffering plus the capture queue. It does not include user-selected strip/channel delay, pitch processing latency, or lookahead-limiter delay and must not be presented as total end-to-end latency.

## Final independent source re-review (2026-12-30)

A separate reviewer inspected the final `AudioEngine`, `WasapiStream`, `WasapiTiming`, `MixerPlan`, prepared channel/modulation resources, and capture ring/resampler implementation. No new confirmed high- or medium-severity defect was found within this scope. No source changes were required.

- `StartAsync` prepares the initial DSP/buffer plan before creating the audio worker. Live updates serialize control-side preparation and publish a complete plan with a volatile reference; the worker adopts it only between processing blocks. Shared processor preparation reserves resources without altering live coefficients or histories. Superseded plans retain reservations through the shared processor, so the newest update does not depend on an intermediate plan being applied.
- Internal scheduling uses elapsed monotonic time, while a selected external cumulative sample clock takes precedence over physical sinks. Partial DSP blocks preserve the exact external-clock advance. Bounded catch-up limits stale-audio bursts; reset/stall checks remain explicit. This behavior does not establish hard real-time scheduling.
- Exclusive output stages a full negotiated hardware packet, including tails smaller than the DSP block. A temporary `AUDCLNT_E_BUFFER_ERROR` preserves the full staged packet until a later event rather than discarding its data. Master and secondary paths both flush pending data before accepting replacement data.
- Every open output is checked for successful submissions and, when available, `IAudioClock` progress. Both checks allow at least one second or four hardware-buffer durations before faulting. Failures pass through worker cleanup; shared-mode fallback is never implicit.
- Control/diagnostic status publication still allocates periodically, and rapid coefficient or routing changes are not universally ramped. The bounded secondary-clock correction uses interpolation. These remain fidelity/performance limitations rather than claims of a zero-allocation, hard-real-time or universally click-free engine.

This final pass was a source review of the current implementation and its existing software fixtures. The reviewer did not reopen audio endpoints, rerun the physical Realtek measurements, or independently certify other hardware. The 37-test hardware result above remains the implementer's recorded execution evidence; current consolidated regression results belong in `docs/STATUS.md`.
