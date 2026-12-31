# Auxiliary effect controls regression

This executable compiles the production WPF auxiliary effects workspace and its two drawing controls by source link, then instantiates that code with an in-memory configuration. The test references Auralis.Core without referencing or launching the desktop application. It never constructs MainWindow, shows an application window, starts an audio engine, enumerates audio devices, or modifies the real user profile. It loads only the application's visual resources. Full application integration is verified separately.

The checks cover initialization and refresh without parameter writes, preset and slider edits against the real effect models, the custom slider template and arrow pointer, routed keyboard steps and thumb drag handling, explicit independent power switches, retained precise controls, independent pre/post-fader sends and output returns, and the 600-pixel layout. The drag check uses the real thumb's measured hit area and routed DragDelta event without synthesizing mouse input or showing a window. A rendered image and JSON evidence are saved in artifacts.

Run from the repository root:

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.EasyAuxUiVerification/Auralis.EasyAuxUiVerification.csproj -c Release -- artifacts/easy-aux-ui-verification.json
```
