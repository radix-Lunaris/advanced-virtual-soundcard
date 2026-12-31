# Continuous DSP verification

Run from the repository root:

```powershell
& ./tools/dotnet/dotnet.exe run --project tests/Auralis.LiveDspVerification/Auralis.LiveDspVerification.csproj -c Release -- artifacts/live-dsp-verification.json
```

The suite keeps each `MixerSession` alive while replacing its configuration, then checks the resulting interleaved output samples. Every helper-mediated update asserts `AudioEngine.HasSameDeviceTopology` remains true. It tests input, output and route gain across every advertised sample rate and 2/4/6/8-channel format, plus mute, solo, pan, bus isolation, channel mapping/matrices, EQ frequency response, compression, gating, noise expansion, channel trims, delay history, auxiliary sends/returns and limiter signal order. It also checks configuration snapshot isolation and zero allocation processing after live processor activation.

Fixtures are only in-memory constants, impulses and mathematical test sinusoids. No audio device, driver, media file, network socket or external audio is opened. This validates DSP behavior and whether changes require a different device topology; it does not replace the application control event, actual `AudioEngine` worker or physical-device tests.
