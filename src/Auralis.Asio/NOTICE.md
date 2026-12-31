# Auralis native ASIO component

The Auralis native ASIO host, virtual ASIO driver, shared transport and native tests in this directory are licensed under GPL-3.0-only. See licenses/GPL-3.0.txt. They are provided without warranty.

The Steinberg ASIO SDK interface headers used to build this component retain their Steinberg copyright and dual-license notices. This build selects the SDK's GPL version 3 option. The reviewed SDK is ASIO 2.3.5; its license is reproduced in licenses/Steinberg-ASIO-SDK-LICENSE.txt. SDK code with a distinct embedded license retains that license. No Steinberg logo or endorsement is claimed.

Distribute the complete corresponding source and build inputs with the native binaries. scripts/Build-Asio.ps1 builds the components using Visual Studio C++ and the Windows SDK; scripts/Get-AsioSdk.ps1 verifies the reviewed SDK archive by SHA-256. The package source archive includes the pinned SDK input for an offline rebuild. See docs/asio.md for the exact layout and build commands.

This notice does not make a licensing determination about every possible combined application or third-party ASIO driver. Review the final distribution and all included components before public release.
