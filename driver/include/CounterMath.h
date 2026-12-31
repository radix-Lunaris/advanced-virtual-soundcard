// SPDX-License-Identifier: MIT
#pragma once

#if defined(_MSC_VER) && defined(_M_X64) && !defined(AURALIS_COUNTER_FORCE_PORTABLE)
#include <intrin.h>
// WDK km/crt/intrin.h omits this declaration even though the x64 compiler
// supports the intrinsic. This emits a CPU divide without a user-mode import.
extern "C" unsigned __int64 __cdecl _udiv128(unsigned __int64, unsigned __int64,
    unsigned __int64, unsigned __int64*);
#pragma intrinsic(_udiv128)
#endif

// Exact floor(value * numerator / denominator) without overflowing the product
// or using floating point. Saturates to the largest 64-bit value on division by
// zero or a quotient that cannot be represented. Suitable for kernel QPC and
// 100 ns timestamp conversions, including long-running stream timelines.
static inline unsigned long long AuralisScaleCounter(unsigned long long value,
    unsigned long long numerator, unsigned long long denominator)
{
    const unsigned long long maximum = ~0ULL;
    if (denominator == 0) return maximum;
#if defined(_MSC_VER) && defined(_M_X64) && !defined(AURALIS_COUNTER_FORCE_PORTABLE)
    unsigned long long high;
    const unsigned long long low = _umul128(value, numerator, &high);
    // _udiv128 raises a processor exception when its quotient exceeds 64 bits.
    if (high >= denominator) return maximum;
    unsigned long long remainder;
    return _udiv128(high, low, denominator, &remainder);
#elif defined(__SIZEOF_INT128__) && !defined(AURALIS_COUNTER_FORCE_PORTABLE)
    const unsigned __int128 quotient = static_cast<unsigned __int128>(value) * numerator / denominator;
    return quotient > maximum ? maximum : static_cast<unsigned long long>(quotient);
#else
    // Other compilers use four 32-bit partial products and binary long division.
    const unsigned long long mask = 0xffffffffULL;
    const unsigned long long firstLow = value & mask;
    const unsigned long long firstHigh = value >> 32;
    const unsigned long long secondLow = numerator & mask;
    const unsigned long long secondHigh = numerator >> 32;
    const unsigned long long lowProduct = firstLow * secondLow;
    const unsigned long long crossFirst = firstLow * secondHigh;
    const unsigned long long crossSecond = firstHigh * secondLow;
    const unsigned long long middle = (lowProduct >> 32) + (crossFirst & mask) + (crossSecond & mask);
    unsigned long long remainder = firstHigh * secondHigh + (crossFirst >> 32) +
        (crossSecond >> 32) + (middle >> 32);
    const unsigned long long low = (middle << 32) | (lowProduct & mask);
    if (remainder >= denominator) return maximum;
    unsigned long long quotient = 0;
    for (unsigned long bit = 64; bit != 0;)
    {
        --bit;
        const bool carry = (remainder >> 63) != 0;
        remainder = (remainder << 1) | ((low >> bit) & 1ULL);
        if (carry || remainder >= denominator)
        {
            remainder -= denominator;
            quotient |= 1ULL << bit;
        }
    }
    return quotient;
#endif
}
