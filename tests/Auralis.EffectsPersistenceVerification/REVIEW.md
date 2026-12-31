# Independent effect editing review

The linked production WPF controls passed **60 checks, 0 failures** with the local
.NET 10 SDK. The machine-readable result is
`artifacts/effects-persistence-independent.json`. Run:

```powershell
& './tools/dotnet/dotnet.exe' run --project tests/Auralis.EffectsPersistenceVerification/Auralis.EffectsPersistenceVerification.csproj -c Release -- artifacts/effects-persistence-independent.json
```

Review and final rerun date: **December 30, 2026**. The final rerun completed at
**17:57 +08:00** against the frozen auxiliary source hash
`097E665DEC03C4E6E46B7A1F68C3BA9057DF8F42D99616769B1A59FEB64A0339`,
after the local slider template was unified with the simple channel editor.
All 60 checks passed again. The earlier functional review used auxiliary hash
`ECAE75240985A54881EA3EA7F57A592A7A19FE7251403524779D04A2CA2478F8`;
the final template changes preserve the standard track, repeat-button commands,
and arrow cursor. This final rerun supersedes the earlier test result.

This executable links the two production controls and their drawing helpers. It
does not reference the desktop application project, construct `MainWindow` or
`Application`, show windows, enumerate devices, open audio endpoints, start an
engine, or read or write the user's profile. These checks exercise real WPF
controls and the production configuration model in memory. They are not evidence
of live DSP behavior or on-disk profile persistence.

## Executed checks

- Opening and refreshing ten-channel auxiliary controls preserve all model
  values, enabled flags, routes, and an advanced +12 dB wet return.
- After replacing the configuration with a clone, previously attached simple
  sliders, precise knobs, presets, and route checkboxes resolve the latest model
  by ID. The old model remains byte-for-byte unchanged.
- Auxiliary presets keep power, routes, and wet return unchanged. Input
  connections preserve existing gain or add -12 dB; an absent output connection
  is added at 0 dB. These actions do not enable either processor.
- Explicit power changes persist with edited parameters and routes through the
  production JSON clone and configuration validation.
- At every one of the 12 supported sample rates, opening the simple channel
  editor preserves custom advanced settings exactly. Real sliders modify the
  intended processing model without enabling it. A tone preset preserves
  unrelated advanced settings. Explicit processor power and simple edits survive
  clone and validation.

## Read-only integration findings

No blocking defect was found in the reviewed paths. `MainWindow.Effects.cs`
provides an independent effects workspace and simple / advanced / reverb-delay
child tabs. `ProcessingInspector` remains reachable through the advanced tab,
including precise EQ, per-channel trims, stereo/polarity/delay, multiband, pitch,
spatial, and peak-limiter controls. Auxiliary advanced parameters and full
send/return routing remain reachable through each rack's expander.

Initialization assigns control values before attaching mutating handlers. The
auxiliary refresh guard prevents programmatic synchronization from writing back.
Presets do not change parent processor enabled flags. The simple channel editor
captures its selected processing object; its lifetime boundary is the host,
which rebuilds the current editor when processing, limiter, protection, channel,
tab, or sample rate changes. Equivalent processing objects are deliberately
reused by `ApplyExternalConfiguration`.

Local edits follow `OnWorkspaceConfigurationChanged` to `ConfigurationChanged`,
which schedules the existing profile save and calls `QueueConfigurationApply`.
The engine applies processing-only changes through its update path without
reopening devices. This wiring was reviewed in source; this executable does not
exercise the engine or disk persistence. The auxiliary callback refreshes its
cached snapshot before calling the shared mutation path, avoiding an editor
rebuild during a slider drag.

## Reviewed SHA-256 revisions

| Source | SHA-256 |
| --- | --- |
| `Workspaces/EffectsWorkspace.cs` | `097E665DEC03C4E6E46B7A1F68C3BA9057DF8F42D99616769B1A59FEB64A0339` |
| `Workspaces/EasyProcessingWorkspace.cs` | `CA4C3E5F6D2B75BD709E69874BC59A9A837D56DD1FAA7CA98A907F4EF2808BF8` |
| `MainWindow.Effects.cs` | `9EEF2CE4993470542ACEA0038D63021EFBBB7B5B490AF876237E17BF50088B3A` |
| `MainWindow.Console.cs` | `5C30FA019AEA803B50B0CCE4AF6E65EC27F60DF796EC73888F69F89F304D35B8` |
| `MainWindow.Workspaces.cs` | `4515777B4BB023B5CDC9EBC8B661423CD613D1003A555B8CCBBB85DEDA941D99` |
| `MainWindow.cs` | `F2B23FF4076B4B97C3B24B8767DE78D2857880EE91E8B24916578C59056AE30C` |
| `MainWindow.Engine.cs` | `E1037C1E95A430CD245A55B45BE52D4B96936D755D5AFAD37FCDFED7741B7903` |
| `ProcessingInspector.cs` | `1FCF8B7DF1B7929DDAA24DAAE9299CA5CE236D258698F80CC99A7F2FFCC3819E` |
