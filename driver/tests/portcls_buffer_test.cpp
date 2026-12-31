// SPDX-License-Identifier: MIT
// Exercise the production PortCls buffer-copy helper against real Windows
// virtual-memory protections. This does not execute a driver or emulate KS.
#define WIN32_LEAN_AND_MEAN
#include <Windows.h>
#include <winternl.h>
#include <cstdio>
#include <cstring>
#include "../include/PortClsPropertyBuffer.h"

static unsigned checks = 0;
static unsigned failures = 0;

static void Check(bool condition, const char* expression, unsigned line)
{
    ++checks;
    if (!condition)
    {
        ++failures;
        std::printf("FAIL line %u: %s\n", line, expression);
    }
}
#define CHECK(expression) Check((expression), #expression, __LINE__)

static bool Succeeded(NTSTATUS status) { return status >= 0; }
static bool AccessViolation(NTSTATUS status)
{
    return static_cast<ULONG>(status) == 0xc0000005UL;
}

class GuardedBuffer
{
public:
    explicit GuardedBuffer(SIZE_T size) : allocation(nullptr), bytes(nullptr), capacity(size), page(0)
    {
        SYSTEM_INFO info = {};
        GetSystemInfo(&info);
        page = info.dwPageSize;
        if (size == 0 || size % page != 0) return;
        allocation = static_cast<BYTE*>(VirtualAlloc(nullptr, size + 2 * page,
            MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        if (!allocation) return;
        bytes = allocation + page;
        DWORD previous = 0;
        if (!VirtualProtect(allocation, page, PAGE_NOACCESS, &previous) ||
            !VirtualProtect(bytes + size, page, PAGE_NOACCESS, &previous))
        {
            VirtualFree(allocation, 0, MEM_RELEASE);
            allocation = nullptr; bytes = nullptr;
        }
    }
    ~GuardedBuffer() { if (allocation) VirtualFree(allocation, 0, MEM_RELEASE); }
    GuardedBuffer(const GuardedBuffer&) = delete;
    GuardedBuffer& operator=(const GuardedBuffer&) = delete;

    bool Protect(DWORD protection) const
    {
        DWORD previous = 0;
        return bytes && VirtualProtect(bytes, capacity, protection, &previous) != FALSE;
    }
    BYTE* allocation;
    BYTE* bytes;
    SIZE_T capacity;
    SIZE_T page;
};

int main()
{
    constexpr SIZE_T MaximumBridgeBytes = 65536;
    GuardedBuffer source(MaximumBridgeBytes);
    GuardedBuffer destination(MaximumBridgeBytes);
    CHECK(source.bytes != nullptr && destination.bytes != nullptr);
    if (!source.bytes || !destination.bytes) return 1;
    for (SIZE_T i = 0; i < MaximumBridgeBytes; ++i)
        source.bytes[i] = static_cast<BYTE>((i * 37 + 19) & 0xff);

    // Both source and destination are real process memory, as provided by the
    // framework; the original IRP requestor mode is deliberately not an input.
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.bytes, MaximumBridgeBytes)));
    CHECK(std::memcmp(source.bytes, destination.bytes, MaximumBridgeBytes) == 0);
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(source.bytes, destination.bytes, MaximumBridgeBytes)));
    CHECK(std::memcmp(source.bytes, destination.bytes, MaximumBridgeBytes) == 0);

    const SIZE_T sizes[] = { 1, 24, 32, 40, 88, 112, 4096, MaximumBridgeBytes - 1 };
    for (SIZE_T size : sizes)
    {
        std::memset(destination.bytes, 0xa5, MaximumBridgeBytes);
        CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.bytes, size)));
        CHECK(std::memcmp(source.bytes, destination.bytes, size) == 0);
        CHECK(destination.bytes[size] == 0xa5);
    }

    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(nullptr, nullptr, 0)));
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(destination.bytes, nullptr, 0)));
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(nullptr, source.bytes, 0)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes, nullptr, 1)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(nullptr, source.bytes, 1)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.allocation, 1)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.allocation, source.bytes, 1)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.bytes + MaximumBridgeBytes - 16, 17)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes + MaximumBridgeBytes - 16, source.bytes, 17)));
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(source.allocation, destination.allocation, 0)));

    // Windows must reject a write to a read-only destination, while reads from
    // the same memory remain valid. Never assume a failing copy is atomic.
    CHECK(destination.Protect(PAGE_READONLY));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.bytes, 1)));
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(source.bytes, destination.bytes, 88)));
    CHECK(destination.Protect(PAGE_NOACCESS));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(source.bytes, destination.bytes, 88)));
    CHECK(AccessViolation(AuralisCopyPortClsPropertyBuffer(destination.bytes, source.bytes, 88)));
    CHECK(Succeeded(AuralisCopyPortClsPropertyBuffer(destination.bytes, destination.bytes, 0)));
    CHECK(destination.Protect(PAGE_READWRITE));

    std::printf("%s: actual Windows protected-memory copies through production PortCls helper (%u checks, %u failed); no driver installation\n",
        failures == 0 ? "PASS" : "FAIL", checks, failures);
    return failures == 0 ? 0 : 1;
}
