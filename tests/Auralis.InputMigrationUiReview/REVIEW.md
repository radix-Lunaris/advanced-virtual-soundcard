# Independent input migration review

Result: no remaining blocker in the reviewed Core/UI migration.

- Independent Core matrix: 469 passed, 0 failed; `artifacts/input-identity-independent-review.json`. Data only, no AudioEngine, enumeration, KS, or profile access.
- Independent real WPF control combination: 12 passed, 0 failed; `artifacts/input-migration-ui-independent.json`. The window was constructed but never shown; Loaded/startup and engine-request flags remained false, and the real profile hash was unchanged. The constructor reads the saved profile and enumerates device metadata before fixture replacement; it never initializes an audio stream.
- Owner-run UI tests, inspected but not claimed as independently run: 19 input-picker checks and 23 device-settings checks.

The combination test starts with a missing strict Windows render endpoint GUID and a saved Input 2 alias, executes the actual App normalizer and WPF rebuild, then calls the Core resolver. All three select the new Input 2 endpoint, including when Input 2 is used by strip 1. Same-ID external configuration replacement refreshes both the picker and its alias label. Present physical capture IDs retain precedence; external inputs are skipped. Missing capture IDs and invalid own Bus IDs stay visible as unavailable bindings, without exposing a virtual format editor.

The old broad DesktopVerification expectations were updated for the new requirement (own virtual endpoints no longer appear in the input dropdown, successful migrations use null+stable alias); that broad suite was deliberately not run during the instruction to avoid App lifecycle/audio work.

Reviewed SHA256 values:

| File | SHA256 |
|---|---|
| InputDeviceRouting.cs | ED23F3793B11F519016757D73E696A8EA7DE55DB3BDBF5892867376AE78D0FC0 |
| MainWindow.Strips.cs | AC76D5C0E0C95B4F104AC797E9BE3F8BB3CC7BD7D378C325BA162B0340A3003E |
| MainWindow.Console.cs | B25FCCAA21F9F4913B529B59043ED2BDB7077BB779D803AA13D134217975193D |
| MainWindow.VirtualEndpointFormats.cs | B8CF71EF3CBF8F6CD1F3A4891BC1873AC0F801D2A64A8C15981048FC6BB6F8FB |

Own-device identification remains the existing AudioDeviceInfo/name model; these tests do not claim independent hardware identity attestation. Real normal application startup is a separate final acceptance step.
