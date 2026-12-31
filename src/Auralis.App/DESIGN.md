# Auralis Console design system

## Product and references

A local Windows audio routing console used while streaming, recording, gaming, and monitoring microphones. The interface should behave like a professional mixer: one persistent place for channel state, an inspector for precise signal processing, and visible transport and routing. Reference products are the channel-bank hierarchy of REAPER and the compact device/control separation of Ableton Live; these are structural references, not copied artwork. The rejected first version used detached cards and default sliders; this revision uses a contiguous console with custom audio controls and a persistent selected-channel inspector.

## Visual direction

Neutral graphite instrument panel. Restrained sea-green marks input and enabled sends, warm sand marks output buses, red marks overload and destructive actions. A thin segmented LED meter is data, not an animated decoration. Empty and disconnected states remain still. No invented waveform or spectrum, translucent panels, gradient headings, marketing tagline, or oversized cards.

## Tokens

| Token | Value | Purpose |
| --- | --- | --- |
| canvas | #111318 | Application background |
| rail | #0D0F13 | Navigation and side gutters |
| panel | #1A1D23 | Main console surface |
| panel-raised | #23272E | Interactive/chrome surface |
| input-well | #12151A | Numeric displays and device selectors |
| border | #313640 | Precise one-pixel divisions |
| text | #D7DBE0 | Primary text |
| muted | #87909E | Secondary text, inactive modules |
| input | #56D5BD | Input/selected/live routing |
| bus | #DDB16A | Output and bus processing |
| danger | #EF767A | Clip, failure, record |

Typography: Segoe UI / Microsoft YaHei UI at 11–13 px for controls and 16–18 px for section identity. Consolas for dB, frequency, elapsed time and device telemetry. Explicit units accompany values. Main brand is 17 px, with no tagline.

Spacing follows 4 px increments. The engine toolbar is 43 DIP, navigation 62 DIP, inspector 300 DIP, and channel strips adapt from 144 to 210 DIP. A single strip may grow to 420 DIP to fill the smaller window. Corners are 2–4 px only on controls; console surfaces share hard boundaries. Dividers and alignment express groups.

## Layout

Top: compact brand, current scene, scene file actions, engine transport and device health. Left rail changes functional workspaces. The mixer workspace has two child tabs, 输入总线 and 输出总线; only the selected bank is displayed. Each bank remembers its selected strip and the inspector follows that selection. Strips contain source selectors, processing access, knob/fader/meter sections, local send switches, and precise state labels. Right: selected channel inspector with editable processing and device settings. Lower pane: the full input-to-output send matrix or a selected functional editor. Status bar: actual engine sample rate, estimated device buffering and xruns, with actionable device errors.

Input and output strips are never mixed in the same bank. At 10×10, the selected bank scrolls horizontally and the complete routing matrix scrolls independently in two dimensions. Critical engine transport remains visible. Changing devices, format or a bus category requires a stopped engine and this constraint is shown beside device controls.

## Interaction and states

Every displayed button must navigate to a real editor or change implemented configuration/runtime state. Modules that are unavailable are labeled and disabled with a specific reason. Audio controls support pointer drag, keyboard focus and numeric reset; faders and knobs return to their documented defaults on double-click. Meter values come exclusively from engine status. Muting and soloing show both a lit state and a text label. Selected channels use a thin accent boundary, not a large block of color.

Profiles load without starting audio. User settings save atomically. Errors are specific and remain visible until a successful action or dismissal. Exclusive output is an explicit backend choice, and a shared-mode fallback must be user-selected.

## Verification

Render the actual WPF visual tree at default and maximum channel counts. Inspect alignment, clipped text, contrast, scrolling and stopped meter state. Run UI smoke tests and configuration validation after each integration change. The final screenshot and runtime report must reflect the current build.

## Adaptive layout acceptance

The console sizes itself at startup, when the visible bank count changes, and when switching input/output tabs. Its preferred outer width is `406 + 170 × visibleBankCount` DIP, with an 820 DIP minimum, capped to `SystemParameters.WorkArea.Width`. The fixed width covers navigation, inspector, gutters and window frame. Matrix height is `clamp(inputs × 33 + 72, 130, 230)` DIP. Preferred outer height starts at `760 + matrixHeight`, adds 20 DIP for a two-row input send bank, adds 8 DIP for the taller output strip heading, and reserves the system horizontal scroll-bar height when minimum-width strips exceed the viewport. The final dimensions are capped to the work area. Small screens reduce the minimum to the available work area. Strip widths fill the remaining viewport, between 144 and 210 DIP, or up to 420 DIP for a single strip; excess strips scroll horizontally. The matrix and processor inspector have independent scrolling. The selected-channel panel shows every supplied channel peak, up to eight, and four actual DSP gain-reduction readings.

Resizing the window updates only strip widths. Device refresh, fader edits, MIDI changes, buffer changes, address changes, and loading a scene with the same counts preserve the user's window size. A scene with different counts, matrix height or send rows runs the fit calculation once. Switching bank runs the fit calculation once. The window is clamped back inside the desktop work area after fitting.

The final actual WPF renders are `artifacts/auralis-{1x1,3x3,10x10,3x10}-{inputs,outputs}.png` plus `artifacts/auralis-mixed-ab-{inputs,outputs}.png`, each with a corresponding `-diagnostics.json`. These supersede the earlier combined-bank screenshots. Measurements on a 1706.67 × 1018.67 DIP work area at 150% Windows scaling:

| Inputs × buses | Visible bank | Outer window DIP | Strip width DIP | Bank scroll X / Y DIP | Matrix scroll X / Y DIP |
| --- | --- | --- | --- | --- | --- |
| 1 × 1 | Inputs | 820 × 890 | 414 | 0 / 0 | 0 / 0 |
| 1 × 1 | Outputs | 820 × 898 | 414 | 0 / 0 | 0 / 0 |
| 3 × 3 | Inputs | 916 × 931.33 | 170 | 0 / 0 | 0 / 0 |
| 3 × 3 | Outputs | 916 × 939.33 | 170 | 0 / 0 | 0 / 0 |
| 10 × 10 | Inputs | 1706.67 × 1018.67 | 144 | 139.33 / 0 | 0 / 168.24 |
| 10 × 10 | Outputs | 1706.67 × 1015.33 | 144 | 139.33 / 0 | 0 / 168.24 |
| 3 × 10 | Inputs | 916 × 951.33 | 170 | 0 / 0 | 729.33 / 13.57 |
| 3 × 10 | Outputs | 1706.67 × 956.67 | 144 | 139.33 / 0 | 0 / 0 |

All ten renders passed `--smoke-test --smoke-layout --smoke-workspaces`, covering all 11 workspaces. Use `--snapshot-bank inputs|outputs` to choose the bank and `--smoke-mixed-buses` to create the isolated A1/B1/A3 example. The layout checks resize the window manually and rebuild the same topology, replace a scene without changing counts, change counts and check the new fit, switch asymmetric 3-input/10-output banks while checking selection memory, restore the original topology, and verify work-area bounds. Additional checks trigger real send toggles and verify matching original out-ID routes/matrix switches, export/import an isolated temporary JSON scene to verify address persistence, rebuild after address-only changes, and invoke a stale matrix gain focus handler after removing its destination. Migration checks use a temporary test catalog, cover multiple legacy virtual buses, and restore the actual enumerated catalog before rendering. A network page interaction check preserves unsaved stream/port drafts and target object identities during address-label refresh. No test starts audio, network or MIDI hardware, changes installed quotas, or writes the user's profile. The temporary exported scene is deleted.

At effective work areas below roughly 1000 × 900 DIP, bank scrolling becomes necessary sooner; the toolbar, navigation and inspector remain fixed. Below 820 DIP wide, the desktop's work-area cap takes priority and the long toolbar can clip; this is a concrete current minimum-width limitation. High DPI uses WPF DIP and all controls render as vectors; pixel screenshots are real 96-DPI render targets of the actual control tree, with the measured desktop scaling recorded separately from their pixel dimensions. Latency telemetry is labeled as the device-buffer estimate because user-configured DSP delays are additional.

## Bus identity and terminology

Output addresses are persistent metadata, separate from output IDs and user names. The default is A1–A3. A identifies a hardware output; B identifies a virtual endpoint or external software output. A send follows `input → out-ID bus → bus.DeviceId`; the letter is not an endpoint-list position and does not create an extra route. The same helper supplies send buttons, strip headings, inspector, matrix, channel routing, auxiliary returns, recording sources, network sources, ASIO maps and macro/feedback targets. Tooltips expose the full bus name and actual device target, including disconnected IDs and internal-only states.

Each output strip has a compact A 硬件 / B 虚拟 selector. Auralis virtual playback devices and external outputs classify as B when selected; other playback devices and the default classify as A. Third-party virtual devices can be set to B manually. Changing kind allocates the smallest unused number of that kind and preserves every peer address and all route IDs. B selection clears and disables WASAPI exclusive. Device and kind controls are disabled while the engine runs. Removing a local device keeps the bus address and leaves the internal bus available for recording, VBAN and ASIO. Unknown/disconnected device IDs and user names are preserved.

For legacy profiles, only originally null-address outputs bound to a known Auralis virtual render device or `external` are normalized to B and shared mode. All candidates are collected before assigning kinds so freezing the first legacy address does not skip the next candidate. Other legacy addresses resolve to their original A position. Explicit addresses and unknown/disconnected devices are preserved; normalization is written on the next ordinary scene/profile save. A pure address-only external update rebuilds labels without treating it as an audio topology change. Network label-only refresh preserves unsaved stream drafts; scene replacement explicitly reloads the full page configuration.

The main toolbar uses Buffer Size with `samples` per channel and the corresponding single engine-buffer duration, e.g. 256 samples · 5.33 ms at 48 kHz. Its tooltip distinguishes the engine buffer from the hardware/ASIO buffer and measured round-trip latency. Sample rates use kHz; internal processing is Float32; ASIO, media and network pages distinguish reported PCM/Float encoding from the internal representation. Delay controls say 延时 and retain ms. Device buffering and network queue durations are labeled estimates, not measured end-to-end latency.
