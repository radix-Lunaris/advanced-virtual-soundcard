// SPDX-License-Identifier: MIT
#pragma once

// This is called with the captured/mapped buffers in PCPROPERTY_REQUEST, after
// validating the framework's InstanceSize/ValueSize at PASSIVE_LEVEL. These are
// not raw addresses taken from the bridge protocol. PortCls owns their capture
// and lifetime; the original IRP's RequestorMode does not describe their address
// space. Re-probing them as user addresses can reject a valid kernel mapping.
//
// Snapshot request data and copy responses only outside the PCM spinlock. SEH
// still fails the request if an unexpected inaccessible framework buffer is
// encountered. No caller-controlled embedded pointers are ever dereferenced.
inline NTSTATUS AuralisCopyPortClsPropertyBuffer(PVOID Destination, const VOID* Source, SIZE_T Bytes)
{
    if (Bytes == 0) return static_cast<NTSTATUS>(0);
    __try
    {
        RtlCopyMemory(Destination, Source, Bytes);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return static_cast<NTSTATUS>(GetExceptionCode());
    }
    return static_cast<NTSTATUS>(0);
}
