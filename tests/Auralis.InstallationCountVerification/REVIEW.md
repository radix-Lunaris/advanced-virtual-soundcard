# Installed channel counts regression

The original defect was reproduced before the production change by importing a repository-only 1×1 scene through the original `ProfileStore.Import`: the read-only installed quota was 6×6, but the returned scene remained 1×1. The fixture did not open or modify the real user profile, audio endpoints, or devices. Evidence: `artifacts/installation-count-red.log` and `artifacts/installation-count-verification/red-old-profile.result.json`.

The corrected source-linked `ProfileStore` and production `InstalledChannelTopology` passed **242 checks**. The final suite uses only repository-local installation/profile fixtures; it does not read the real installation manifest or user profile, and makes no helper, audio, or driver calls.

Coverage includes all 100 selectable input/output combinations, asymmetric expansion, repeated startup, old scene import, retained-profile reinstall, serialization round trips, corrupt and over-quota scenes, stable custom strip IDs, mixed A/B addresses, sparse legacy addresses and routing matrices. Existing enabled DSP, device formats, gains, macros and network bindings remain unchanged. Newly added sends are disabled, output buses unbound, effect returns empty and processing switches off.

This change expands scenes to installed quotas. It does not implement reducing installed quotas, remove physical device nodes, or clip older scenes with more channels than an installation supports. The latter keeps the original on-disk scene and reports the existing fallback behavior.

Production identities at verification:

- `src/Auralis.App/ProfileStore.cs`: `8CF96F9F595C82A2C35A8753517F6BDC7E8316CF4503A002E1DFDF92F4EE937A`
- `src/Auralis.Core/InstalledChannelTopology.cs`: `0048423F59C51F38C836BF0C373EC5E00557EF83B41B2B46E976FDAFDBB20707`

Result: `artifacts/installation-count-verification/verification.json`. No remaining blocker was found in this scope.
