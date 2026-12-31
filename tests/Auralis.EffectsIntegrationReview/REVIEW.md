# Independent effects acceptance

Result: 2,003 independent checks passed, 0 failed. No remaining blocker was found in the reviewed defaults, editor persistence, or MainWindow integration. This supersedes the obsolete earlier installer-candidate UI result.

| Independent suite | Passed | Evidence |
|---|---:|---|
| Core defaults, explicit saved-state preservation, DisableAll scope/idempotence | 1,905 | artifacts/effect-defaults-independent-review.json |
| Source-linked WPF auxiliary/preset/current-model persistence across 12 rates | 60 | artifacts/effects-persistence-independent.json |
| MainWindow effects navigation, real software-worker hot updates, clone binding, narrow layout | 38 | artifacts/effects-integration-independent.json |

The MainWindow test constructs but never shows the window. Its constructor reads the saved profile and enumerates metadata before fixture injection. The audio test uses only `external` input/output buffers; a ConfigurationValidating guard rejects every non-external endpoint and enabled network configuration before any worker can open an endpoint. It neither installs nor probes drivers, changes defaults, or writes the real profile; the profile hash is identical after disposal.

The running software worker received 152 blocks in the recorded run. Enabling the simple compressor reduced the actual output RMS from 0.2 to below 0.07; bypass restored 0.2. The worker started once, and subsequent effect power/strength and imported-configuration edits updated the same worker. A slider edit after replacing the processing model changed only the current model; the running engine and last-applied snapshot both recorded ratio 2.25.

Opening all three effect subtabs retained explicitly saved enabled states and precise parameters. The professional processing sections remain reachable under Advanced. The mixing console contains no processing editor or side inspector. Flag-only changes to output peak protection refresh its toggle despite reused processing objects.

Actual 640/900 DIP WPF renders were inspected. Restart, refresh, engine-buffer selector, engine status, mix format, target selectors, and disable-all button stayed within the client area; effect cards required no horizontal scrolling. Screenshots: artifacts/effects-integration-640.png and artifacts/effects-integration-900.png.

The independent Core suite verified that new settings and omitted JSON fields default off, explicit saved true states survive deserialize/validate/name normalization/clone, and DisableAll does not change master faders, pan, mute, solo, route, device, network/control, or effect send/return settings. The helper neutralizes the no-power-switch processing settings as well as all parent/child effect enable flags. It is not called during profile load.

Owner-run suites are additional evidence, not included in the independent total: EasyProcessing 92/92 and parent effects workspace 25/25. No claim is made that this offline acceptance replaces normal installed-application startup or physical-device listening.

The final auxiliary slider-template revision was independently rerun on December 30, 2026 at 17:57 +08:00: the source-linked persistence suite again passed all 60 checks against EffectsWorkspace.cs hash `097E665DEC03C4E6E46B7A1F68C3BA9057DF8F42D99616769B1A59FEB64A0339`. The other 1,943 checks were recorded before this local style-only change; their production sources are unchanged. The final-template owner suite additionally passed 48/48 checks, including real thumb dragging and keyboard adjustment.

Reviewed SHA256 values:

| File | SHA256 |
|---|---|
| Models.cs | BBB94B142085CD0C19939795F4210A9E4D89E890896BD502C564140A7892CB4C |
| ProcessingModels.cs | B48FE44D5FADEEC8ADC99E4E5DB4DEF9F194B5ECED859B78F565FFCDEE95EA84 |
| AudioEffectDefaults.cs | A9B0AB855FAC71655922FC924AC73C0D9F8461614731CCEB3A4D37A738B59401 |
| MainWindow.Effects.cs | 9EEF2CE4993470542ACEA0038D63021EFBBB7B5B490AF876237E17BF50088B3A |
| MainWindow.Console.cs | 5C30FA019AEA803B50B0CCE4AF6E65EC27F60DF796EC73888F69F89F304D35B8 |
| MainWindow.Workspaces.cs | 4515777B4BB023B5CDC9EBC8B661423CD613D1003A555B8CCBBB85DEDA941D99 |
| MainWindow.Layout.cs | 2357FDBFF9F4E423198C2734D044A675BF52AC5D5BE2983CA5CCD95E85FA6443 |
| EasyProcessingWorkspace.cs | CA4C3E5F6D2B75BD709E69874BC59A9A837D56DD1FAA7CA98A907F4EF2808BF8 |
| EffectsWorkspace.cs | 097E665DEC03C4E6E46B7A1F68C3BA9057DF8F42D99616769B1A59FEB64A0339 |
