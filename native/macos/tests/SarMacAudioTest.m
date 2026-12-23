/*
 * Native test for SarMacAudio.m, built and run with AddressSanitizer by
 * run-native-asan-test.sh on macOS CI.
 *
 * It includes the implementation directly so it can exercise the static ring buffer. Ring tests
 * always run. Core Audio tap/microphone cycles only run when the runner has a usable device and
 * permission; otherwise they print SKIP and are not counted as a pass.
 */
#include "../SarMacAudio.m"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_failures = 0;

static void check(int condition, const char *what)
{
    if (!condition) {
        fprintf(stderr, "FAIL: %s\n", what);
        g_failures++;
    }
}

static void fill_pattern(float *dst, uint32_t frames, uint64_t firstFrame)
{
    for (uint32_t i = 0; i < frames; i++) {
        float value = (float)((firstFrame + i) % 100003u);
        dst[2 * i] = value;
        dst[2 * i + 1] = -value;
    }
}

static void verify_pattern(const float *src, uint32_t frames, uint64_t *cursor, const char *what)
{
    for (uint32_t i = 0; i < frames; i++) {
        float expected = (float)((*cursor + i) % 100003u);
        if (src[2 * i] != expected || src[2 * i + 1] != -expected) {
            check(0, what);
            return;
        }
    }
    *cursor += frames;
}

static void test_ring_wraparound(void)
{
    SarRing ring;
    check(sar_ring_init(&ring) == 0, "ring init");

    float in[SAR_CHANNELS * SAR_MAX_BLOCK_FRAMES];
    float out[SAR_CHANNELS * SAR_MAX_BLOCK_FRAMES];
    const uint32_t sizes[] = { 1, 7, 480, 4095, 4096, 13, 2048, 999 };
    const int sizeCount = (int)(sizeof(sizes) / sizeof(sizes[0]));

    uint64_t pushedFrames = 0;
    uint64_t poppedFrames = 0;
    uint32_t expectedHostTime = 1;

    for (int iter = 0; iter < 400 && g_failures == 0; iter++) {
        uint32_t frames = sizes[iter % sizeCount];
        fill_pattern(in, frames, pushedFrames);
        sar_ring_push(&ring, in, frames, expectedHostTime, 0);
        pushedFrames += frames;
        expectedHostTime++;

        uint64_t hostTime = 0;
        uint32_t flags = 1;
        int read = sar_ring_pop(&ring, out, SAR_MAX_BLOCK_FRAMES, &hostTime, &flags);
        check(read == (int)frames, "ring pop frame count matches push");
        if (read > 0) {
            verify_pattern(out, (uint32_t)read, &poppedFrames, "ring samples survive wrap-around");
            check(flags == 0, "ring flags preserved");
            check(hostTime == expectedHostTime - 1, "ring host time preserved");
        }
        check(atomic_load(&ring.droppedFrames) == 0, "no frames dropped while draining each block");
    }
    check(pushedFrames > SAR_RING_FRAMES, "ring test crossed the frame ring boundary");
    check(pushedFrames > (uint64_t)SAR_BLOCK_CAPACITY, "ring test crossed the block ring boundary");
    check(poppedFrames == pushedFrames, "ring popped every pushed frame");
    sar_ring_free(&ring);
}

static void test_ring_overflow_and_recovery(void)
{
    SarRing ring;
    check(sar_ring_init(&ring) == 0, "ring init (overflow)");

    uint32_t half = SAR_RING_FRAMES / 2;
    float *in = (float *)calloc((size_t)half * SAR_CHANNELS, sizeof(float));
    float *out = (float *)calloc(1024 * SAR_CHANNELS, sizeof(float));
    check(in != NULL && out != NULL, "ring overflow test buffers allocated");
    if (!in || !out) {
        free(in);
        free(out);
        sar_ring_free(&ring);
        return;
    }

    for (uint32_t i = 0; i < half; i++) {
        in[2 * i] = 1.0f;
        in[2 * i + 1] = -1.0f;
    }
    sar_ring_push(&ring, in, half, 10, 0);
    sar_ring_push(&ring, in, half, 20, 0);
    check(atomic_load(&ring.droppedFrames) == 0, "ring accepts exactly its capacity");

    // One more frame must be dropped, not overwrite unread audio.
    sar_ring_push(&ring, in, 1, 30, 0);
    check(atomic_load(&ring.droppedFrames) == 1, "ring counts dropped frames");
    check(sar_ring_pop(&ring, out, 1024, NULL, NULL) > 0, "ring still yields queued audio after drop");

    while (sar_ring_pop(&ring, out, 1024, NULL, NULL) > 0) {
    }

    // After draining, pushing and popping works again.
    for (uint32_t i = 0; i < 100; i++) {
        in[2 * i] = (float)i;
        in[2 * i + 1] = -(float)i;
    }
    sar_ring_push(&ring, in, 100, 40, 0);
    int read = sar_ring_pop(&ring, out, 1024, NULL, NULL);
    check(read == 100, "ring recovers after overflow");
    if (read == 100) {
        for (uint32_t i = 0; i < 100; i++) {
            check(out[2 * i] == (float)i && out[2 * i + 1] == -(float)i, "ring recovery samples intact");
        }
    }
    free(in);
    free(out);
    sar_ring_free(&ring);
}

static int g_observerCalls = 0;

static void observer_test_callback(void *context)
{
    (void)context;
    __atomic_fetch_add(&g_observerCalls, 1, __ATOMIC_RELAXED);
}

static void test_device_observer_cycles(void)
{
    for (int i = 0; i < 3; i++) {
        check(sar_device_observer_start(NULL, NULL) != 0, "device observer rejects a null callback");
        check(sar_device_observer_start(observer_test_callback, NULL) == 0, "device observer starts");
        check(sar_device_observer_start(observer_test_callback, NULL) == 0, "device observer start replaces the previous observer");
        sar_device_observer_stop();
    }
    printf("device observer start/stop cycles: 3\n");
}

static void test_tap_cycles(void)
{
    if (!sar_tap_supported()) {
        printf("SKIP tap cycles: process tap API is not available on this macOS\n");
        return;
    }
    char error[512];
    float buffer[SAR_MAX_BLOCK_FRAMES * SAR_CHANNELS];
    int cycles = 0;
    for (int i = 0; i < 3; i++) {
        SarTapSession *tap = sar_tap_create(SAR_TAP_MODE_GLOBAL, NULL, 0, error, sizeof(error));
        if (!tap) {
            printf("SKIP tap cycle %d: create failed on this runner (%s)\n", i, error);
            return;
        }
        if (sar_tap_start(tap, error, sizeof(error)) != 0) {
            printf("SKIP tap cycle %d: start failed on this runner (%s)\n", i, error);
            sar_tap_destroy(tap);
            return;
        }
        usleep(100 * 1000);
        int frames = sar_tap_read(tap, buffer, SAR_MAX_BLOCK_FRAMES, NULL, NULL);
        check(frames >= 0, "tap read after start returns non-negative");
        sar_tap_stop(tap);
        check(sar_tap_read(tap, buffer, SAR_MAX_BLOCK_FRAMES, NULL, NULL) >= 0, "tap read after stop returns non-negative");
        sar_tap_destroy(tap);
        cycles++;
    }
    printf("tap start/stop/destroy/recreate cycles: %d\n", cycles);
}

static void test_microphone_cycles(void)
{
    const char *enable = getenv("SAR_ASAN_TEST_MIC");
    if (!enable || strcmp(enable, "1") != 0) {
        printf("SKIP microphone cycles: needs a microphone and permission (set SAR_ASAN_TEST_MIC=1 on a real Mac)\n");
        return;
    }
    char error[512];
    float buffer[SAR_MAX_BLOCK_FRAMES * SAR_CHANNELS];
    int cycles = 0;
    for (int i = 0; i < 3; i++) {
        SarMicSession *mic = sar_mic_create(0, error, sizeof(error));
        if (!mic) {
            printf("SKIP microphone cycle %d: create failed on this runner (%s)\n", i, error);
            return;
        }
        if (sar_mic_start(mic, error, sizeof(error)) != 0) {
            printf("SKIP microphone cycle %d: start failed on this runner (%s)\n", i, error);
            sar_mic_destroy(mic);
            return;
        }
        usleep(100 * 1000);
        int frames = sar_mic_read(mic, buffer, SAR_MAX_BLOCK_FRAMES, NULL, NULL);
        check(frames >= 0, "microphone read after start returns non-negative");
        sar_mic_stop(mic);
        check(sar_mic_read(mic, buffer, SAR_MAX_BLOCK_FRAMES, NULL, NULL) >= 0, "microphone read after stop returns non-negative");
        sar_mic_destroy(mic);
        cycles++;
    }
    printf("microphone start/stop/destroy/recreate cycles: %d\n", cycles);
}

int main(void)
{
    test_ring_wraparound();
    test_ring_overflow_and_recovery();
    test_device_observer_cycles();
    test_tap_cycles();
    test_microphone_cycles();

    if (g_failures != 0) {
        fprintf(stderr, "%d native check(s) failed\n", g_failures);
        return 1;
    }
    printf("native ASan test passed\n");
    return 0;
}
