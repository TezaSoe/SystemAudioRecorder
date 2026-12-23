#ifndef SAR_MAC_AUDIO_H
#define SAR_MAC_AUDIO_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define SAR_BUNDLE_ID_MAX 256
#define SAR_NAME_MAX 256
#define SAR_PATH_MAX 1024
#define SAR_UID_MAX 256

/* Bit flags returned by sar_tap_read / sar_mic_read. */
#define SAR_BLOCK_FLAG_HOST_TIME_INVALID 0x1u
#define SAR_BLOCK_FLAG_RING_OVERFLOW 0x2u

typedef struct {
    int32_t pid;
    int32_t parentPid;
    uint32_t audioObjectId;
    int32_t isRunningOutput;
    int32_t isRunningInput;
    int32_t isRunning;
    char bundleId[SAR_BUNDLE_ID_MAX];
    char name[SAR_NAME_MAX];
    char executablePath[SAR_PATH_MAX];
} SarAudioProcessInfo;

typedef struct {
    int32_t pid;
    char bundleId[SAR_BUNDLE_ID_MAX];
    char name[SAR_NAME_MAX];
    char bundlePath[SAR_PATH_MAX];
} SarRunningAppInfo;

typedef struct {
    uint32_t deviceId;
    int32_t isDefault;
    int32_t inputChannels;
    double sampleRate;
    char uid[SAR_UID_MAX];
    char name[SAR_NAME_MAX];
} SarAudioDeviceInfo;

/*
 * Listing functions use a two-call pattern: call with out == NULL (or maxCount == 0) to get the
 * total count, then call again with a buffer of that size. The return value is the total count,
 * or a negative value on failure.
 */
int sar_audio_process_count(void);
int sar_list_audio_processes(SarAudioProcessInfo *out, int maxCount);
int sar_running_app_count(void);
int sar_list_running_apps(SarRunningAppInfo *out, int maxCount);
int sar_list_input_devices(SarAudioDeviceInfo *out, int maxCount);
/* Returns the kAudioDevicePropertyTransportType fourcc for a device ID, or 0 when unknown. */
int32_t sar_device_transport_type(uint32_t deviceId);
int sar_default_output_uid(char *out, size_t outSize);

/* 1 when the Core Audio process tap API is available on this Mac, 0 otherwise. */
int sar_tap_supported(void);

/* Best-effort TCC preflight for system audio capture: 0 authorized, 1 denied, 2 undetermined, -1 unknown. */
int sar_audio_capture_preflight(void);

/* AVFoundation microphone authorization: 0 authorized, 1 denied/restricted, 2 undetermined, -1 unknown. */
int sar_microphone_authorization_status(void);

typedef struct SarTapSession SarTapSession;

#define SAR_TAP_MODE_GLOBAL 0  /* everything except objectIds (an empty list captures the whole system) */
#define SAR_TAP_MODE_MIXDOWN 1 /* only the listed audio process objects, mixed down to stereo */

/*
 * Creates a private stereo process tap and a private aggregate device around it. Audio starts flowing
 * only after sar_tap_start. Returns NULL on failure and writes a user-facing message into errBuf.
 */
SarTapSession *sar_tap_create(int mode, const uint32_t *objectIds, int objectIdCount,
                              char *errBuf, size_t errBufSize);
int sar_tap_start(SarTapSession *session, char *errBuf, size_t errBufSize);
void sar_tap_stop(SarTapSession *session);
void sar_tap_destroy(SarTapSession *session);
int sar_tap_format(const SarTapSession *session, int *sampleRate, int *channels);

/*
 * Copies up to maxFrames interleaved stereo float frames (48 kHz or the tap's own rate, see
 * sar_tap_format) into dst. Returns the frame count (0 when nothing is ready yet) or a negative
 * value when the session has been stopped. *firstHostTime receives the mach_absolute_time of the
 * first frame of the returned audio and *flags receives SAR_BLOCK_FLAG_* bits.
 */
int sar_tap_read(SarTapSession *session, float *dst, int maxFrames, uint64_t *firstHostTime,
                 uint32_t *flags);
uint64_t sar_tap_dropped_frames(const SarTapSession *session);

uint64_t sar_now_host_time(void);
void sar_mach_time_info(uint32_t *numer, uint32_t *denom);

/*
 * Device property listener (kAudioHardwarePropertyDevices, default input, default output).
 * One observer is active per process; starting replaces any previous one. The callback runs on a
 * private dispatch queue and must only signal: no Core Audio calls, locking or heavy work.
 * Returns 0 on success, -1 on failure.
 */
int sar_device_observer_start(void (*callback)(void *context), void *context);
void sar_device_observer_stop(void);

/* Microphone capture (HAL output AudioUnit, 48 kHz interleaved stereo float32). */
typedef struct SarMicSession SarMicSession;

SarMicSession *sar_mic_create(uint32_t deviceId, char *errBuf, size_t errBufSize);
int sar_mic_start(SarMicSession *session, char *errBuf, size_t errBufSize);
void sar_mic_stop(SarMicSession *session);
int sar_mic_format(const SarMicSession *session, int *sampleRate, int *channels);
void sar_mic_destroy(SarMicSession *session);
int sar_mic_read(SarMicSession *session, float *dst, int maxFrames, uint64_t *firstHostTime,
                 uint32_t *flags);
uint64_t sar_mic_dropped_frames(const SarMicSession *session);

#ifdef __cplusplus
}
#endif

#endif /* SAR_MAC_AUDIO_H */
