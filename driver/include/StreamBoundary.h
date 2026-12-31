// SPDX-License-Identifier: MIT
#pragma once

// Clip one DMA advance to an end-of-stream position. The producer may express
// the end as dmaBytes, which means the end of this buffer, not an immediate end
// at offset zero. Preserve that distinction before calculating the distance.
// Valid positions use one common frame alignment; no format conversion occurs.
static inline unsigned long AuralisClipAtEndOfStream(unsigned long currentWriteOffset,
    unsigned long eosWriteOffset, unsigned long requestedBytes,
    unsigned long dmaBytes, bool* reached)
{
    if (reached != nullptr) *reached = false;
    if (dmaBytes == 0 || currentWriteOffset >= dmaBytes || eosWriteOffset > dmaBytes)
        return 0;
    const unsigned long distance = eosWriteOffset >= currentWriteOffset
        ? eosWriteOffset - currentWriteOffset
        : dmaBytes - currentWriteOffset + eosWriteOffset;
    const unsigned long clipped = requestedBytes < distance ? requestedBytes : distance;
    if (reached != nullptr) *reached = clipped == distance;
    return clipped;
}
