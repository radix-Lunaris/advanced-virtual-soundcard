// Auralis endpoint selection. Derived from Microsoft SysVAD (MIT).
#ifndef _SYSVAD_MINIPAIRS_H_
#define _SYSVAD_MINIPAIRS_H_

#include "AuralisBridge.h"
#include "hdmitopo.h"
#include "hdmitoptable.h"
#include "hdmiwavtable.h"
#include "micintopo.h"
#include "micintoptable.h"
#include "micinwavtable.h"
NTSTATUS CreateMiniportWaveRTSYSVAD(PUNKNOWN*, REFCLSID, PUNKNOWN, POOL_FLAGS, PUNKNOWN, PVOID, PENDPOINT_MINIPAIR);
NTSTATUS CreateMiniportTopologySYSVAD(PUNKNOWN*, REFCLSID, PUNKNOWN, POOL_FLAGS, PUNKNOWN, PVOID, PENDPOINT_MINIPAIR);
static PHYSICALCONNECTIONTABLE AuralisRenderConnections[] = {
    {KSPIN_TOPO_WAVEOUT_SOURCE, KSPIN_WAVE_RENDER2_SOURCE, CONNECTIONTYPE_WAVE_OUTPUT}
};
static ENDPOINT_MINIPAIR AuralisRenderMiniports = {
    eHdmiRenderDevice, L"TopologyHdmi", NULL, CreateHdmiMiniportTopology,
    &HdmiTopoMiniportFilterDescriptor, 0, NULL,
    L"WaveHdmi", NULL, CreateMiniportWaveRTSYSVAD,
    &HdmiWaveMiniportFilterDescriptor, 0, NULL,
    HDMI_DEVICE_MAX_CHANNELS, HdmiPinDeviceFormatsAndModes,
    SIZEOF_ARRAY(HdmiPinDeviceFormatsAndModes), AuralisRenderConnections,
    SIZEOF_ARRAY(AuralisRenderConnections), ENDPOINT_LOOPBACK_SUPPORTED,
    NULL, 0, NULL
};
static PHYSICALCONNECTIONTABLE AuralisCaptureConnections[] = {
    {KSPIN_TOPO_BRIDGE, KSPIN_WAVE_BRIDGE, CONNECTIONTYPE_TOPOLOGY_OUTPUT}
};
static ENDPOINT_MINIPAIR AuralisCaptureMiniports = {
    eMicInDevice, L"TopologyMicIn", NULL, CreateMiniportTopologySYSVAD,
    &MicInTopoMiniportFilterDescriptor, 0, NULL,
    L"WaveMicIn", NULL, CreateMiniportWaveRTSYSVAD,
    &MicInWaveMiniportFilterDescriptor, 0, NULL,
    MICIN_DEVICE_MAX_CHANNELS, MicInPinDeviceFormatsAndModes,
    SIZEOF_ARRAY(MicInPinDeviceFormatsAndModes), AuralisCaptureConnections,
    SIZEOF_ARRAY(AuralisCaptureConnections), ENDPOINT_NO_FLAGS,
    NULL, 0, NULL
};
static PENDPOINT_MINIPAIR g_RenderEndpoints[] = { &AuralisRenderMiniports };
static PENDPOINT_MINIPAIR g_CaptureEndpoints[] = { &AuralisCaptureMiniports };
#define g_cRenderEndpoints SIZEOF_ARRAY(g_RenderEndpoints)
#define g_cCaptureEndpoints SIZEOF_ARRAY(g_CaptureEndpoints)
#define g_MaxMiniports ((g_cRenderEndpoints + g_cCaptureEndpoints) * 2)
#endif
