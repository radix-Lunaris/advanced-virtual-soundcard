#include "../include/StreamBoundary.h"
#include <cstdio>

static int failed = 0;
#define CHECK(test) do { if (!(test)) { std::printf("FAIL line %d: %s\n", __LINE__, #test); ++failed; } } while (false)

static void CheckBoundary(unsigned long current, unsigned long target,
    unsigned long request, unsigned long dma, unsigned long expectedBytes, bool expectedReached)
{
    bool reached = !expectedReached;
    CHECK(AuralisClipAtEndOfStream(current, target, request, dma, &reached) == expectedBytes);
    CHECK(reached == expectedReached);
}

int main()
{
    CheckBoundary(0, 0, 0, 1024, 0, true);
    CheckBoundary(0, 0, 5000, 1024, 0, true);
    CheckBoundary(0, 1024, 0, 1024, 0, false);
    CheckBoundary(0, 1024, 512, 1024, 512, false);
    CheckBoundary(0, 1024, 1024, 1024, 1024, true);
    CheckBoundary(0, 1024, 4096, 1024, 1024, true);
    CheckBoundary(768, 0, 128, 1024, 128, false);
    CheckBoundary(768, 0, 256, 1024, 256, true);
    CheckBoundary(768, 1024, 256, 1024, 256, true);
    CheckBoundary(768, 128, 4096, 1024, 384, true);
    CheckBoundary(768, 128, 300, 1024, 300, false);
    CheckBoundary(128, 768, 4096, 1024, 640, true);
    CheckBoundary(128, 128, 0, 1024, 0, true);
    CheckBoundary(128, 128, 4096, 1024, 0, true);
    CheckBoundary(128, 768, 0xffffffffUL, 1024, 640, true);
    CheckBoundary(0xffffff00UL, 128, 0xffffffffUL, 0xffffffffUL, 383, true);
    CheckBoundary(0, 0xffffffffUL, 0xffffffffUL, 0xffffffffUL, 0xffffffffUL, true);
    CheckBoundary(0, 0, 8, 0, 0, false);
    CheckBoundary(1024, 0, 8, 1024, 0, false);
    CheckBoundary(0, 1025, 8, 1024, 0, false);
    CHECK(AuralisClipAtEndOfStream(768, 0, 4096, 1024, nullptr) == 256);

    // Exhaust every current/target pair in a small DMA buffer at the frame
    // sizes used by packed 24-bit and eight-channel 32-bit streams.
    const unsigned long frameSizes[] = {6, 18, 24, 32};
    for (unsigned long frame : frameSizes)
    {
        const unsigned long dma = frame * 10;
        for (unsigned long currentFrame = 0; currentFrame < 10; ++currentFrame)
            for (unsigned long targetFrame = 0; targetFrame <= 10; ++targetFrame)
                for (unsigned long requestFrames = 0; requestFrames <= 30; ++requestFrames)
                {
                    const unsigned long current = currentFrame * frame;
                    const unsigned long target = targetFrame * frame;
                    const unsigned long distanceFrames = targetFrame >= currentFrame
                        ? targetFrame - currentFrame : 10 - currentFrame + targetFrame;
                    const unsigned long expectedFrames = requestFrames < distanceFrames
                        ? requestFrames : distanceFrames;
                    bool reached = false;
                    const unsigned long actual = AuralisClipAtEndOfStream(current, target,
                        requestFrames * frame, dma, &reached);
                    CHECK(actual == expectedFrames * frame);
                    CHECK(actual % frame == 0);
                    CHECK(reached == (requestFrames >= distanceFrames));
                }
    }
    if (failed == 0) std::puts("PASS: modular DMA EOS clipping, boundary aliases and multichannel frame alignment");
    return failed == 0 ? 0 : 1;
}
