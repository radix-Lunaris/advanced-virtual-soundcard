# Auralis Virtual ASIO

This component is a real Windows x64, in-process COM ASIO driver. A DAW can
instantiate the driver through its registered CLSID and exchange float32 audio
through standard ASIO double buffers. The driver connects to Auralis through the
versioned shared-memory interface in ../common/Bridge.h.

The component sources are licensed under GPL-3.0-only. The separately obtained
Steinberg ASIO SDK interface headers have their own GPLv3/proprietary dual-license
terms. A distributor must make an explicit compatible licensing choice for the
complete distributed component and provide the corresponding notices and source.
The source tree does not include a proprietary Steinberg license grant.

## Audio contract

- CLSID and ASIO interface IID: {718FA5D8-2F81-4CC4-968C-F5B4C180D77D}.
- Registry display name: Auralis Virtual Audio.
- Mapping: Local\Auralis.VirtualAsio.v1, current Windows logon session only.
- Default: 48 kHz, six ASIO inputs, six ASIO outputs, 256-frame buffers.
- Maximum: 80 ASIO inputs and 80 ASIO outputs. Auralis chooses the active
  per-direction channel counts before the DAW opens the interface. Counts may
  differ between directions. Re-open the interface after a channel-count change.
- ASIO input channels receive Auralis bus output from bridge.render.
- ASIO output channels send DAW audio to Auralis input through bridge.capture.
- Samples: non-interleaved native IEEE float32 little-endian ASIO buffers,
  interleaved float32 shared-memory rings. NaN and infinity are converted to zero.
- Rates: 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000,
  256000, 352800, and 384000 Hz. Rate changes require both Auralis and ASIO to stop.
- Buffer sizes: powers of two from 128 through 4096 frames. The suggested size is
  adopted from the existing Auralis bridge when it is in this range.
- One ASIO client may own the virtual bridge at a time. Conflicting clients fail
  initialization explicitly.

The driver uses a high-resolution Windows waitable timer and the Pro Audio MMCSS
task for its software clock. It supports classic bufferSwitch and negotiated
bufferSwitchTimeInfo callbacks with valid sample position, monotonic system
time, and sample-rate flags. No allocation occurs in the normal callback loop.
Each callback consumes the previous output buffer half and fills the current
input half. Reported nominal latency is two blocks per direction. Mixer queues,
resampling, routing effects, and physical device latency are additional; this is
not a measured end-to-end latency claim.

An absent or stalled Auralis producer yields silence and increments underrun
counters. A full consumer ring drops newly arriving frames and increments
overrun counters. The ASIO clock continues. The bridge exposes processed-frame,
callback, and heartbeat counters, plus fatal runtime errors. These states must
be shown as connection/transport status by the application, not represented as a
physical audio-device connection.

This is a virtual interface, not a kernel sound endpoint or a hardware ASIO
driver. It does not independently bypass the Windows mixer for a physical sound
card. Auralis must route the bridge through its separate exclusive WASAPI or
hardware ASIO backend when that behavior is wanted. Its software clock is not
locked to a hardware sample clock; the application must handle clock drift at
the boundary to another clock domain.

## Build and verification

Compile VirtualDriver.cpp with MSVC C++20, x64, the ASIO SDK common include
directory, and the Windows SDK. Link VirtualDriver.def, ole32.lib,
uuid.lib, advapi32.lib, and avrt.lib. The resulting file is
Auralis.VirtualAsio.dll. No ASIO SDK sample driver source is copied into this
implementation.

VirtualDriverTest.cpp loads that actual DLL using LoadLibrary, requests its
class factory, creates the IASIO interface, and exchanges numeric test buffers
through the actual shared transport. It verifies all 80 channels in each
direction, asymmetric direction mapping, both callback forms, the 32/384 kHz
boundaries, invalid channel selection, stopped-only rate changes, nonfinite
sample handling, shared health counters, and synchronous stop/unload behavior.
It opens no Windows audio endpoints and changes no registry keys. Run:

    VirtualDriverTest.exe <absolute-path-to-Auralis.VirtualAsio.dll>

The test requires no other Auralis virtual ASIO client to be connected to the
fixed virtual bridge name. Numeric transport tests establish the native ASIO
interface and data path; DAW compatibility, hardware clock integration, and
long-running real-time performance still require dedicated system testing.

## Explicit registration

The exports DllRegisterServer and DllUnregisterServer support an elevated
64-bit installer using standard COM registration. Registration creates only the
component's own HKLM\SOFTWARE\ASIO\Auralis Virtual Audio and
HKLM\SOFTWARE\Classes\CLSID\{718FA5D8-2F81-4CC4-968C-F5B4C180D77D} keys.
It checks existing driver ownership before writing or deleting. No registration
occurs on DLL load, application launch, build, or verification. No boot settings
or Windows driver security options are modified by this component.

controlPanel() and unsupported optional ASIO extensions return
ASE_NotPresent; configuration belongs to the Auralis application. The driver
does not advertise unsupported direct monitoring, DSD, external synchronization,
or hardware-control capabilities.
