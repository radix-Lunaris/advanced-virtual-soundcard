# Simple processing panel verification

Run from the repository root:

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.EasyProcessingUiVerification/Auralis.EasyProcessingUiVerification.csproj -c Release -- artifacts/easy-processing-ui-verification-0.3.4.json
```

The project links the production `EasyProcessingWorkspace.cs` directly and references only Core. It creates a real WPF control with the application theme; it never creates `MainWindow`, reads a user profile, enumerates audio devices, or opens an audio stream. Application navigation and engine integration require their separate verification.

Checks cover initialization without configuration writes, default power states, all explicit effect switches, actual DSP parameter changes through simple sliders, preparing presets without enabling an effect, preservation of existing precise parameters and enabled states, Core configuration validation, and layouts at 600 and 1000 DIP. The report records the checks and the two rendered PNG paths.
