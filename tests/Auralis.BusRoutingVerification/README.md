# Bus routing verification

Run from the repository root:

```powershell
.\tools\dotnet\dotnet.exe run --project tests/Auralis.BusRoutingVerification -c Release
```

The executable verifies A/B address-to-stable-ID selection, three independent destination buffers, concurrent sends, summed inputs, disabled sends, bus and input mute, 2/4/6/8-channel isolation, and saved-profile stability. It invokes the production resolver against synthetic endpoint metadata. A buses resolve hardware playback endpoints; B buses resolve same-number public recording endpoints whose audio is supplied through the private KS bridge. The checks include capture-only Bus devices, old render-ID aliases, stale saved IDs, exact 1/10 numbering, ambiguous aliases, hardware default selection, and A1 versus software/external clock selection. B bridges never supply the engine master clock.

Pass `--policy-only` after the application arguments separator to run only the pure resolver/address checks. This mode returns before constructing or starting an engine and never enumerates or opens audio devices:

```powershell
.\tools\dotnet\dotnet.exe run --project tests/Auralis.BusRoutingVerification -c Release -- --policy-only
```

The complete executable also includes an external-clock engine scenario that verifies the real post-DSP provider/tap path with software-only inputs and outputs. No physical capture or render endpoint is opened. These checks do not load the driver or exercise the native KS bridge.

Disabling a direct send does not disable independently configured auxiliary-effect returns or erase a bus processor's existing effect tails. Output-bus mute zeros the final bus, including lookahead history, before WASAPI, VBAN, ordinary ASIO output, and recording consume it. ASIO Insert is a separate input tap/return before input DSP and is not an output-bus send.
