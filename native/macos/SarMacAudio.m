/*
 * SarMacAudio.m — native helper for SystemAudioRecording.Audio.MacOS.
 *
 * Wraps the macOS 14.2+ Core Audio process tap API (CATapDescription,
 * AudioHardwareCreateProcessTap, a private aggregate device), a HAL input AudioUnit for the
 * microphone, and Core Audio / NSWorkspace enumeration for the managed backend.
 *
 * Every capture session writes into a lock-free single-producer / single-consumer ring buffer
 * from the real-time audio callback. The callback only copies samples and updates atomics: it
 * never allocates, locks, logs or touches the disk. Managed code polls sar_tap_read/sar_mic_read
 * from its own worker thread and feeds the core IAudioSink.
 */

#import <Foundation/Foundation.h>
#import <AppKit/AppKit.h>
#import <AVFoundation/AVFoundation.h>
#import <CoreAudio/CoreAudio.h>
#import <AudioToolbox/AudioToolbox.h>
#import <AudioToolbox/AudioUnit.h>
#import <CoreFoundation/CoreFoundation.h>

#include <dispatch/dispatch.h>
#include <dlfcn.h>
#include <libproc.h>
#include <mach/mach_time.h>
#include <math.h>
#include <objc/message.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/param.h>
#include <sys/proc_info.h>
#include <unistd.h>

#include "SarMacAudio.h"

#define SAR_CHANNELS 2
#define SAR_MAX_BLOCK_FRAMES 4096u
#define SAR_RING_FRAMES (1u << 19) /* 524288 frames ≈ 10.9 s at 48 kHz, 4 MiB stereo float */
#define SAR_FRAME_MASK (SAR_RING_FRAMES - 1u)
#define SAR_BLOCK_CAPACITY 1024u
#define SAR_BLOCK_MASK (SAR_BLOCK_CAPACITY - 1u)
#define SAR_MIC_MAX_FRAMES 16384u
#define SAR_MIC_MAX_CHANNELS 8

/* ---------------------------------------------------------------------------------------------
 * Errors and small helpers
 * ------------------------------------------------------------------------------------------- */

static void sar_set_error(char *buf, size_t size, const char *message)
{
    if (!buf || size == 0)
        return;
    snprintf(buf, size, "%s", message ? message : "");
}

/* Hidden switches for the owner's test build: environment variables only, off by default. */
static int sar_env_flag(const char *name)
{
    const char *value = getenv(name);
    return value && strcmp(value, "1") == 0;
}

static void sar_set_error_status(char *buf, size_t size, const char *what, OSStatus status)
{
    if (!buf || size == 0)
        return;
    snprintf(buf, size, "%s (Core Audio error %d)", what, (int)status);
}

static void sar_copy_cfstring(CFStringRef string, char *dst, size_t dstSize)
{
    if (!dst || dstSize == 0)
        return;
    dst[0] = '\0';
    if (!string)
        return;
    CFStringGetCString(string, dst, (CFIndex)dstSize, kCFStringEncodingUTF8);
}

static CFStringRef sar_copy_string_property(AudioObjectID object, AudioObjectPropertySelector selector,
                                            AudioObjectPropertyScope scope)
{
    AudioObjectPropertyAddress addr = { selector, scope, kAudioObjectPropertyElementMain };
    CFStringRef value = NULL;
    UInt32 size = sizeof(value);
    OSStatus status = AudioObjectGetPropertyData(object, &addr, 0, NULL, &size, &value);
    if (status != noErr || value == NULL)
        return NULL;
    return value; /* +1 retained */
}

static BOOL sar_get_u32_property(AudioObjectID object, AudioObjectPropertySelector selector,
                                 AudioObjectPropertyScope scope, UInt32 *outValue)
{
    AudioObjectPropertyAddress addr = { selector, scope, kAudioObjectPropertyElementMain };
    UInt32 value = 0;
    UInt32 size = sizeof(value);
    OSStatus status = AudioObjectGetPropertyData(object, &addr, 0, NULL, &size, &value);
    if (status != noErr)
        return NO;
    *outValue = value;
    return YES;
}

static AudioDeviceID sar_default_device(AudioObjectPropertySelector selector)
{
    AudioObjectPropertyAddress addr = { selector, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
    AudioDeviceID device = kAudioObjectUnknown;
    UInt32 size = sizeof(device);
    if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &addr, 0, NULL, &size, &device) != noErr)
        return kAudioObjectUnknown;
    return device;
}

uint64_t sar_now_host_time(void)
{
    return (uint64_t)mach_absolute_time();
}

void sar_mach_time_info(uint32_t *numer, uint32_t *denom)
{
    mach_timebase_info_data_t info = { 0, 0 };
    mach_timebase_info(&info);
    if (numer)
        *numer = info.numer ? info.numer : 1;
    if (denom)
        *denom = info.denom ? info.denom : 1;
}

/* ---------------------------------------------------------------------------------------------
 * Lock-free sample ring (producer: audio thread, consumer: managed worker thread)
 * ------------------------------------------------------------------------------------------- */

typedef struct {
    uint64_t firstFrame;
    uint64_t firstHostTime;
    uint32_t frameCount;
    uint32_t flags;
} SarBlock;

typedef struct {
    float *samples;
    SarBlock *blocks;
    _Atomic uint64_t writeFrame;
    _Atomic uint64_t readFrame;
    _Atomic uint32_t blockWrite;
    _Atomic uint32_t blockRead;
    _Atomic uint64_t droppedFrames;
} SarRing;

static int sar_ring_init(SarRing *ring)
{
    memset(ring, 0, sizeof(*ring));
    ring->samples = NULL;
    ring->blocks = NULL;
    if (posix_memalign((void **)&ring->samples, 64, sizeof(float) * SAR_RING_FRAMES * SAR_CHANNELS) != 0)
        ring->samples = NULL;
    ring->blocks = calloc(SAR_BLOCK_CAPACITY, sizeof(SarBlock));
    atomic_init(&ring->writeFrame, 0);
    atomic_init(&ring->readFrame, 0);
    atomic_init(&ring->blockWrite, 0);
    atomic_init(&ring->blockRead, 0);
    atomic_init(&ring->droppedFrames, 0);
    if (!ring->samples || !ring->blocks) {
        free(ring->samples);
        free(ring->blocks);
        ring->samples = NULL;
        ring->blocks = NULL;
        return -1;
    }
    return 0;
}

static void sar_ring_free(SarRing *ring)
{
    free(ring->samples);
    free(ring->blocks);
    ring->samples = NULL;
    ring->blocks = NULL;
}

/* Real-time safe: called only from the audio callback. Never blocks, allocates or logs. */
static void sar_ring_push(SarRing *ring, const float *interleaved, uint32_t frames,
                          uint64_t hostTime, uint32_t flags)
{
    if (frames == 0)
        return;
    uint64_t write = atomic_load_explicit(&ring->writeFrame, memory_order_relaxed);
    uint64_t read = atomic_load_explicit(&ring->readFrame, memory_order_acquire);
    uint32_t blockWrite = atomic_load_explicit(&ring->blockWrite, memory_order_relaxed);
    uint32_t blockRead = atomic_load_explicit(&ring->blockRead, memory_order_acquire);
    if ((write - read) + frames > SAR_RING_FRAMES || (uint32_t)(blockWrite - blockRead) >= SAR_BLOCK_CAPACITY) {
        atomic_fetch_add_explicit(&ring->droppedFrames, frames, memory_order_relaxed);
        atomic_store_explicit(&ring->writeFrame, write + frames, memory_order_release);
        return;
    }

    uint32_t start = (uint32_t)(write & SAR_FRAME_MASK);
    uint32_t first = SAR_RING_FRAMES - start;
    if (first > frames)
        first = frames;
    memcpy(ring->samples + (size_t)start * SAR_CHANNELS, interleaved,
           (size_t)first * SAR_CHANNELS * sizeof(float));
    if (frames > first)
        memcpy(ring->samples, interleaved + (size_t)first * SAR_CHANNELS,
               (size_t)(frames - first) * SAR_CHANNELS * sizeof(float));

    SarBlock *slot = &ring->blocks[blockWrite & SAR_BLOCK_MASK];
    slot->firstFrame = write;
    slot->firstHostTime = hostTime;
    slot->frameCount = frames;
    slot->flags = flags;
    atomic_store_explicit(&ring->blockWrite, blockWrite + 1, memory_order_release);
    atomic_store_explicit(&ring->writeFrame, write + frames, memory_order_release);
}

/* Producer chunks every block to SAR_MAX_BLOCK_FRAMES, so a reader buffer of that size is enough. */
static int sar_ring_pop(SarRing *ring, float *dst, uint32_t maxFrames, uint64_t *firstHostTime,
                        uint32_t *flags)
{
    uint32_t blockRead = atomic_load_explicit(&ring->blockRead, memory_order_acquire);
    uint32_t blockWrite = atomic_load_explicit(&ring->blockWrite, memory_order_acquire);
    if (blockRead == blockWrite)
        return 0;

    SarBlock *slot = &ring->blocks[blockRead & SAR_BLOCK_MASK];
    uint32_t frames = slot->frameCount;
    if (frames > maxFrames)
        frames = maxFrames;

    uint32_t start = (uint32_t)(slot->firstFrame & SAR_FRAME_MASK);
    uint32_t first = SAR_RING_FRAMES - start;
    if (first > frames)
        first = frames;
    memcpy(dst, ring->samples + (size_t)start * SAR_CHANNELS, (size_t)first * SAR_CHANNELS * sizeof(float));
    if (frames > first)
        memcpy(dst + (size_t)first * SAR_CHANNELS, ring->samples,
               (size_t)(frames - first) * SAR_CHANNELS * sizeof(float));
    if (firstHostTime)
        *firstHostTime = slot->firstHostTime;
    if (flags)
        *flags = slot->flags;

    atomic_store_explicit(&ring->blockRead, blockRead + 1, memory_order_release);
    atomic_store_explicit(&ring->readFrame, slot->firstFrame + slot->frameCount, memory_order_release);
    return (int)frames;
}

/* ---------------------------------------------------------------------------------------------
 * Core Audio process tap (macOS 14.2+). Symbols are resolved with dlsym and the ObjC class with
 * NSClassFromString so the dylib still loads on older macOS and reports "not supported".
 * ------------------------------------------------------------------------------------------- */

typedef OSStatus (*SarCreateTapFn)(id, AudioObjectID *);
typedef OSStatus (*SarDestroyTapFn)(AudioObjectID);

static SarCreateTapFn gCreateTap = NULL;
static SarDestroyTapFn gDestroyTap = NULL;
static dispatch_once_t gTapSymbolsOnce;

static int sar_init_tap_symbols(void)
{
    dispatch_once(&gTapSymbolsOnce, ^{
        void *coreAudio = dlopen("/System/Library/Frameworks/CoreAudio.framework/CoreAudio", RTLD_LAZY | RTLD_GLOBAL);
        void *handle = coreAudio ? coreAudio : RTLD_DEFAULT;
        gCreateTap = (SarCreateTapFn)dlsym(handle, "AudioHardwareCreateProcessTap");
        gDestroyTap = (SarDestroyTapFn)dlsym(handle, "AudioHardwareDestroyProcessTap");
    });
    return gCreateTap != NULL && gDestroyTap != NULL && NSClassFromString(@"CATapDescription") != nil;
}

int sar_tap_supported(void)
{
    return sar_init_tap_symbols() ? 1 : 0;
}

int sar_audio_capture_preflight(void)
{
    static int (*preflight)(CFStringRef) = NULL;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        void *handle = dlopen("/System/Library/PrivateFrameworks/TCC.framework/TCC", RTLD_LAZY);
        if (handle)
            preflight = (int (*)(CFStringRef))dlsym(handle, "TCCAccessPreflight");
    });
    if (!preflight)
        return -1;
    int result = preflight(CFSTR("kTCCServiceAudioCapture"));
    if (result < 0 || result > 2)
        return -1;
    return result;
}

struct SarTapSession {
    SarRing ring;
    float *scratch; /* producer-only, SAR_MAX_BLOCK_FRAMES * SAR_CHANNELS floats */
    AudioObjectID tapId;
    AudioDeviceID aggregateId;
    AudioDeviceIOProcID ioProcId;
    int tapCreated;
    int aggregateCreated;
    int ioProcCreated;
    int started;
    int sampleRate;
    int channels;
    int nonInterleaved;
    double hostTicksPerFrame;
};

static OSStatus sar_tap_io_proc(AudioDeviceID inDevice, const AudioTimeStamp *inNow,
                                const AudioBufferList *inInputData, const AudioTimeStamp *inInputTime,
                                AudioBufferList *outOutputData, const AudioTimeStamp *inOutputTime,
                                void *inClientData)
{
    (void)inDevice;
    (void)outOutputData;
    (void)inOutputTime;
    SarTapSession *session = (SarTapSession *)inClientData;
    if (!session || !inInputData || inInputData->mNumberBuffers == 0)
        return noErr;

    uint64_t hostTime = 0;
    uint32_t flags = 0;
    if (inInputTime && (inInputTime->mFlags & kAudioTimeStampHostTimeValid))
        hostTime = inInputTime->mHostTime;
    else if (inNow && (inNow->mFlags & kAudioTimeStampHostTimeValid))
        hostTime = inNow->mHostTime;
    else
        flags = SAR_BLOCK_FLAG_HOST_TIME_INVALID;

    /*
     * Size every buffer from the AudioBufferList actually delivered. The aggregate stream format
     * can change while running (for example when the default output device switches), so
     * session->channels / session->nonInterleaved from create time may no longer describe the
     * buffers; dividing by a stale channel count would read past the end of the buffer.
     */
    UInt32 totalFrames = 0;
    const AudioBuffer *buffer0 = &inInputData->mBuffers[0];
    UInt32 channels = 0;
    if (inInputData->mNumberBuffers == 1) {
        if (!buffer0->mData || buffer0->mDataByteSize == 0)
            return noErr;
        channels = buffer0->mNumberChannels;
        if (channels == 0)
            channels = (session->nonInterleaved || session->channels < 2) ? 1u : 2u;
        totalFrames = buffer0->mDataByteSize / (UInt32)(sizeof(float) * channels);
    } else {
        const AudioBuffer *buffer1 = &inInputData->mBuffers[1];
        if (!buffer0->mData || !buffer1->mData)
            return noErr;
        UInt32 channels0 = buffer0->mNumberChannels ? buffer0->mNumberChannels : 1u;
        UInt32 channels1 = buffer1->mNumberChannels ? buffer1->mNumberChannels : 1u;
        UInt32 frames0 = buffer0->mDataByteSize / (UInt32)(sizeof(float) * channels0);
        UInt32 frames1 = buffer1->mDataByteSize / (UInt32)(sizeof(float) * channels1);
        totalFrames = frames0 < frames1 ? frames0 : frames1;
    }
    if (totalFrames == 0)
        return noErr;

    float *out = session->scratch;
    UInt32 offset = 0;
    while (offset < totalFrames) {
        UInt32 chunk = totalFrames - offset;
        if (chunk > SAR_MAX_BLOCK_FRAMES)
            chunk = SAR_MAX_BLOCK_FRAMES;
        if (inInputData->mNumberBuffers == 1) {
            const float *source = (const float *)buffer0->mData;
            if (channels == 1) {
                for (UInt32 i = 0; i < chunk; i++) {
                    float value = source[offset + i];
                    out[2 * i] = value;
                    out[2 * i + 1] = value;
                }
            } else if (channels == 2) {
                memcpy(out, source + (size_t)offset * 2, (size_t)chunk * 2 * sizeof(float));
            } else {
                for (UInt32 i = 0; i < chunk; i++) {
                    const float *frame = source + (size_t)(offset + i) * channels;
                    out[2 * i] = frame[0];
                    out[2 * i + 1] = frame[1];
                }
            }
        } else {
            const AudioBuffer *buffer1 = &inInputData->mBuffers[1];
            const float *left = (const float *)buffer0->mData;
            const float *right = (const float *)buffer1->mData;
            UInt32 channels0 = buffer0->mNumberChannels ? buffer0->mNumberChannels : 1u;
            UInt32 channels1 = buffer1->mNumberChannels ? buffer1->mNumberChannels : 1u;
            for (UInt32 i = 0; i < chunk; i++) {
                out[2 * i] = left[(size_t)(offset + i) * channels0];
                out[2 * i + 1] = right[(size_t)(offset + i) * channels1];
            }
        }
        uint64_t chunkHostTime = hostTime;
        if (hostTime != 0 && offset > 0)
            chunkHostTime = hostTime + (uint64_t)llround((double)offset * session->hostTicksPerFrame);
        sar_ring_push(&session->ring, out, chunk, chunkHostTime, flags);
        offset += chunk;
    }
    return noErr;
}

/* Typed declaration of the CATapDescription initializers. Calling an init method through a
   casted objc_msgSend hides the init ownership rules from ARC: ARC then releases the +1 object
   from alloc after the call although init already consumed it, which over-releases the object
   (crash in objc_release inside sar_tap_create on macOS 15.8.3, Intel). A normal message send to
   a typed receiver lets ARC apply the init family rules. No implementation exists for this class:
   it is only used as a static type for the real CATapDescription instance. */
@interface SarTapDescriptionInitializers : NSObject
- (instancetype)initStereoMixdownOfProcesses:(NSArray<NSNumber *> *)processes;
- (instancetype)initStereoGlobalTapButExcludeProcesses:(NSArray<NSNumber *> *)processes;
@end

static void sar_trace(const char *step)
{
    const char *flag = getenv("SAR_TRACE");
    if (flag && flag[0] == '1') {
        fprintf(stderr, "[sar] %s\n", step);
        fflush(stderr);
    }
}

static id sar_tap_description(Class descClass, int mode, NSArray<NSNumber *> *ids)
{
    id description = nil;
    if (mode == SAR_TAP_MODE_MIXDOWN) {
        if ([descClass instancesRespondToSelector:@selector(initStereoMixdownOfProcesses:)]) {
            SarTapDescriptionInitializers *allocated = (SarTapDescriptionInitializers *)[descClass alloc];
            description = [allocated initStereoMixdownOfProcesses:ids];
        }
    } else {
        if ([descClass instancesRespondToSelector:@selector(initStereoGlobalTapButExcludeProcesses:)]) {
            SarTapDescriptionInitializers *allocated = (SarTapDescriptionInitializers *)[descClass alloc];
            description = [allocated initStereoGlobalTapButExcludeProcesses:ids];
        }
    }
    return description;
}

SarTapSession *sar_tap_create(int mode, const uint32_t *objectIds, int objectIdCount,
                              char *errBuf, size_t errBufSize)
{
    sar_set_error(errBuf, errBufSize, "");
    if (!sar_init_tap_symbols()) {
        sar_set_error(errBuf, errBufSize, "System audio capture needs macOS 14.2 or later.");
        return NULL;
    }

    @autoreleasepool {
        Class descClass = NSClassFromString(@"CATapDescription");
        NSMutableArray<NSNumber *> *ids = [NSMutableArray array];
        if (objectIds && objectIdCount > 0) {
            for (int i = 0; i < objectIdCount; i++)
                [ids addObject:@(objectIds[i])];
        }
        if (mode == SAR_TAP_MODE_MIXDOWN && ids.count == 0) {
            sar_set_error(errBuf, errBufSize, "This app is not playing audio right now.");
            return NULL;
        }

        sar_trace("tap: creating description");
        id description = sar_tap_description(descClass, mode, ids);
        sar_trace("tap: description created");
        if (description == nil) {
            sar_set_error(errBuf, errBufSize, "Could not configure a system audio tap. System audio capture needs macOS 14.2 or later.");
            return NULL;
        }

        SEL setName = NSSelectorFromString(@"setName:");
        if ([description respondsToSelector:setName])
            ((void (*)(id, SEL, id))objc_msgSend)(description, setName, @"System Audio Recording");

        SEL setPrivate = NSSelectorFromString(@"setPrivateTap:");
        if (![description respondsToSelector:setPrivate])
            setPrivate = NSSelectorFromString(@"setPrivate:");
        if ([description respondsToSelector:setPrivate])
            ((void (*)(id, SEL, BOOL))objc_msgSend)(description, setPrivate, YES);

        SEL setMute = NSSelectorFromString(@"setMuteBehavior:");
        if ([description respondsToSelector:setMute])
            ((void (*)(id, SEL, long))objc_msgSend)(description, setMute, 0L); /* unmuted: speakers keep playing */

        NSUUID *uuid = [NSUUID UUID];
        SEL setUuid = NSSelectorFromString(@"setUUID:");
        if ([description respondsToSelector:setUuid])
            ((void (*)(id, SEL, id))objc_msgSend)(description, setUuid, uuid);
        /* Use the UUID the description really carries, so the aggregate device's tap list
           always names this tap, even if setUUID: is not available on this macOS version. */
        NSString *tapUid = [uuid UUIDString];
        SEL getUuid = NSSelectorFromString(@"UUID");
        if ([description respondsToSelector:getUuid]) {
            NSUUID *actual = ((id (*)(id, SEL))objc_msgSend)(description, getUuid);
            if (actual != nil)
                tapUid = [actual UUIDString];
        }

        AudioObjectID tapId = kAudioObjectUnknown;
        sar_trace("tap: AudioHardwareCreateProcessTap");
        OSStatus status = gCreateTap(description, &tapId);
        sar_trace("tap: process tap created");
        if (status != noErr || tapId == kAudioObjectUnknown) {
            sar_set_error_status(errBuf, errBufSize,
                                 "macOS refused to start system audio capture. Check System Settings > Privacy & Security > Screen & System Audio Recording, or update to macOS 14.2 or later.", status);
            return NULL;
        }

        AudioStreamBasicDescription tapFormat;
        memset(&tapFormat, 0, sizeof(tapFormat));
        AudioObjectPropertyAddress formatAddress = { kAudioTapPropertyFormat, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
        UInt32 formatSize = sizeof(tapFormat);
        status = AudioObjectGetPropertyData(tapId, &formatAddress, 0, NULL, &formatSize, &tapFormat);
        if (status != noErr || tapFormat.mFormatID != kAudioFormatLinearPCM ||
            (tapFormat.mFormatFlags & kAudioFormatFlagIsFloat) == 0 || tapFormat.mBitsPerChannel != 32 ||
            tapFormat.mSampleRate <= 0.0 || tapFormat.mChannelsPerFrame == 0) {
            gDestroyTap(tapId);
            sar_set_error(errBuf, errBufSize, "The system audio tap produced an unsupported audio format.");
            return NULL;
        }

        int sampleRate = (int)llround(tapFormat.mSampleRate);
        int channels = tapFormat.mChannelsPerFrame >= 2 ? 2 : 1;
        int nonInterleaved = (tapFormat.mFormatFlags & kAudioFormatFlagIsNonInterleaved) != 0 ? 1 : 0;

        NSString *aggregateUid = [NSString stringWithFormat:@"sar.tap.%@", [NSUUID UUID].UUIDString];
        NSDictionary *tapEntry = @{
            @kAudioSubTapUIDKey : tapUid,
            @kAudioSubTapDriftCompensationKey : @YES,
        };
        /*
         * Documented by Apple (AudioHardware.h): with kAudioAggregateDeviceTapAutoStartKey set to
         * YES, AudioDeviceStart waits until a tapped process begins playing audio. We want the tap
         * to start immediately and deliver zero buffers (or no buffers) while nothing plays; the
         * managed engine already pads a track with silence. Assumption, not proved on hardware:
         * the pending start also holds up the AirPods, which are both input and output, so the
         * microphone stayed silent until playback began.
         *
         * SAR_TAP_AUTOSTART=1 restores the old YES behaviour for a one-build comparison.
         */
        BOOL tapAutoStart = sar_env_flag("SAR_TAP_AUTOSTART") ? YES : NO;
        NSDictionary *aggregate = @{
            @kAudioAggregateDeviceUIDKey : aggregateUid,
            @kAudioAggregateDeviceNameKey : @"System Audio Recording Tap",
            @kAudioAggregateDeviceIsPrivateKey : @YES,
            @kAudioAggregateDeviceIsStackedKey : @NO,
            @kAudioAggregateDeviceTapAutoStartKey : @(tapAutoStart),
            @kAudioAggregateDeviceTapListKey : @[ tapEntry ],
        };
        AudioDeviceID aggregateId = kAudioObjectUnknown;
        sar_trace("tap: creating aggregate device");
        status = AudioHardwareCreateAggregateDevice((__bridge CFDictionaryRef)aggregate, &aggregateId);
        if (status != noErr || aggregateId == kAudioObjectUnknown) {
            gDestroyTap(tapId);
            sar_set_error_status(errBuf, errBufSize, "Could not create an aggregate audio device for the tap", status);
            return NULL;
        }

        SarTapSession *session = calloc(1, sizeof(SarTapSession));
        if (!session) {
            AudioHardwareDestroyAggregateDevice(aggregateId);
            gDestroyTap(tapId);
            sar_set_error(errBuf, errBufSize, "Out of memory.");
            return NULL;
        }
        session->tapId = tapId;
        session->aggregateId = aggregateId;
        session->tapCreated = 1;
        session->aggregateCreated = 1;
        session->sampleRate = sampleRate;
        session->channels = channels;
        session->nonInterleaved = nonInterleaved;
        session->scratch = malloc(sizeof(float) * SAR_MAX_BLOCK_FRAMES * SAR_CHANNELS);
        if (!session->scratch || sar_ring_init(&session->ring) != 0) {
            sar_tap_destroy(session);
            sar_set_error(errBuf, errBufSize, "Out of memory.");
            return NULL;
        }

        uint32_t numer = 1, denom = 1;
        sar_mach_time_info(&numer, &denom);
        double hostTicksPerSecond = 1e9 * (double)denom / (double)numer;
        session->hostTicksPerFrame = hostTicksPerSecond / (double)sampleRate;

        status = AudioDeviceCreateIOProcID(aggregateId, sar_tap_io_proc, session, &session->ioProcId);
        if (status != noErr) {
            sar_tap_destroy(session);
            sar_set_error_status(errBuf, errBufSize, "Could not attach the audio tap callback", status);
            return NULL;
        }
        session->ioProcCreated = 1;
        sar_trace("tap: session ready");
        return session;
    }
}

int sar_tap_start(SarTapSession *session, char *errBuf, size_t errBufSize)
{
    if (!session)
        return -1;
    if (session->started)
        return 0;
    OSStatus status = AudioDeviceStart(session->aggregateId, session->ioProcId);
    if (status != noErr) {
        sar_set_error_status(errBuf, errBufSize, "Could not start system audio capture", status);
        return -1;
    }
    session->started = 1;
    return 0;
}

void sar_tap_stop(SarTapSession *session)
{
    if (!session || !session->started)
        return;
    AudioDeviceStop(session->aggregateId, session->ioProcId);
    session->started = 0;
}

void sar_tap_destroy(SarTapSession *session)
{
    if (!session)
        return;
    sar_tap_stop(session);
    if (session->ioProcCreated)
        AudioDeviceDestroyIOProcID(session->aggregateId, session->ioProcId);
    if (session->aggregateCreated)
        AudioHardwareDestroyAggregateDevice(session->aggregateId);
    if (session->tapCreated && gDestroyTap)
        gDestroyTap(session->tapId);
    sar_ring_free(&session->ring);
    free(session->scratch);
    free(session);
}

int sar_tap_format(const SarTapSession *session, int *sampleRate, int *channels)
{
    if (!session)
        return -1;
    if (sampleRate)
        *sampleRate = session->sampleRate;
    if (channels)
        *channels = session->channels;
    return 0;
}

int sar_tap_read(SarTapSession *session, float *dst, int maxFrames, uint64_t *firstHostTime,
                 uint32_t *flags)
{
    if (!session)
        return -1;
    if (!dst || maxFrames <= 0)
        return 0;
    uint32_t limit = (uint32_t)maxFrames;
    if (limit > SAR_MAX_BLOCK_FRAMES)
        limit = SAR_MAX_BLOCK_FRAMES;
    return sar_ring_pop(&session->ring, dst, limit, firstHostTime, flags);
}

uint64_t sar_tap_dropped_frames(const SarTapSession *session)
{
    if (!session)
        return 0;
    return atomic_load_explicit(&session->ring.droppedFrames, memory_order_relaxed);
}

/* ---------------------------------------------------------------------------------------------
 * Microphone capture: HAL output AudioUnit with input enabled (input callback + AudioUnitRender).
 * ------------------------------------------------------------------------------------------- */

struct SarMicSession {
    SarRing ring;
    AudioUnit unit;
    int created;
    int initialized;
    int started;
    int channels;
    int sampleRate;
    float *inputScratch; /* AudioUnitRender destination, SAR_MIC_MAX_FRAMES * channels floats */
    AudioBufferList *inputBufferList; /* one AudioBuffer */
    float *outputScratch; /* stereo interleaved, SAR_MAX_BLOCK_FRAMES * 2 floats */
    double hostTicksPerFrame;
};

static OSStatus sar_mic_input_proc(void *inRefCon, AudioUnitRenderActionFlags *ioActionFlags,
                                   const AudioTimeStamp *inTimeStamp, UInt32 inBusNumber,
                                   UInt32 inNumberFrames, AudioBufferList *ioData)
{
    (void)ioData;
    SarMicSession *session = (SarMicSession *)inRefCon;
    if (!session || inNumberFrames == 0)
        return noErr;
    if (inNumberFrames > SAR_MIC_MAX_FRAMES)
        return noErr;

    AudioBufferList *bufferList = session->inputBufferList;
    bufferList->mNumberBuffers = 1;
    bufferList->mBuffers[0].mNumberChannels = (UInt32)session->channels;
    bufferList->mBuffers[0].mDataByteSize = inNumberFrames * (UInt32)session->channels * (UInt32)sizeof(float);
    bufferList->mBuffers[0].mData = session->inputScratch;
    OSStatus status = AudioUnitRender(session->unit, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, bufferList);
    if (status != noErr)
        return status;

    uint64_t hostTime = 0;
    uint32_t flags = 0;
    if (inTimeStamp && (inTimeStamp->mFlags & kAudioTimeStampHostTimeValid))
        hostTime = inTimeStamp->mHostTime;
    else
        flags = SAR_BLOCK_FLAG_HOST_TIME_INVALID;

    const float *source = session->inputScratch;
    float *out = session->outputScratch;
    UInt32 offset = 0;
    while (offset < inNumberFrames) {
        UInt32 chunk = inNumberFrames - offset;
        if (chunk > SAR_MAX_BLOCK_FRAMES)
            chunk = SAR_MAX_BLOCK_FRAMES;
        if (session->channels == 2) {
            memcpy(out, source + (size_t)offset * 2, (size_t)chunk * 2 * sizeof(float));
        } else if (session->channels == 1) {
            for (UInt32 i = 0; i < chunk; i++) {
                float value = source[offset + i];
                out[2 * i] = value;
                out[2 * i + 1] = value;
            }
        } else {
            for (UInt32 i = 0; i < chunk; i++) {
                const float *frame = source + (size_t)(offset + i) * (size_t)session->channels;
                out[2 * i] = frame[0];
                out[2 * i + 1] = frame[1];
            }
        }
        uint64_t chunkHostTime = hostTime;
        if (hostTime != 0 && offset > 0)
            chunkHostTime = hostTime + (uint64_t)llround((double)offset * session->hostTicksPerFrame);
        sar_ring_push(&session->ring, out, chunk, chunkHostTime, flags);
        offset += chunk;
    }
    return noErr;
}

/* Ask macOS for microphone access when it has not been decided yet, and wait for the answer.
   Without this request a HAL input unit opens without error but delivers no samples, so the
   recording is silent and no permission prompt appears (seen on macOS 15.8.3, Intel).
   Returns 0 when access is granted, -1 when it is denied or the user did not answer in time. */
static int sar_ensure_microphone_access(char *errBuf, size_t errBufSize)
{
    AVAuthorizationStatus status = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeAudio];
    if (status == AVAuthorizationStatusNotDetermined) {
        sar_trace("mic: requesting microphone access");
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block BOOL granted = NO;
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeAudio completionHandler:^(BOOL ok) {
            granted = ok;
            dispatch_semaphore_signal(done);
        }];
        /* Wait up to 2 minutes for the user to answer the prompt. */
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 120LL * NSEC_PER_SEC)) != 0) {
            sar_set_error(errBuf, errBufSize, "Microphone access was not answered. Allow it in System Settings > Privacy & Security > Microphone and try again.");
            return -1;
        }
        sar_trace(granted ? "mic: access granted" : "mic: access denied");
        status = granted ? AVAuthorizationStatusAuthorized : AVAuthorizationStatusDenied;
    }
    if (status != AVAuthorizationStatusAuthorized) {
        sar_set_error(errBuf, errBufSize, "Microphone access is denied. Allow it in System Settings > Privacy & Security > Microphone and try again.");
        return -1;
    }
    return 0;
}

SarMicSession *sar_mic_create(uint32_t deviceId, char *errBuf, size_t errBufSize)
{
    sar_set_error(errBuf, errBufSize, "");
    @autoreleasepool {
        if (sar_ensure_microphone_access(errBuf, errBufSize) != 0)
            return NULL;
        AudioDeviceID device = deviceId != 0 ? (AudioDeviceID)deviceId : sar_default_device(kAudioHardwarePropertyDefaultInputDevice);
        if (device == kAudioObjectUnknown) {
            sar_set_error(errBuf, errBufSize, "No microphone input device is available.");
            return NULL;
        }

        AudioComponentDescription componentDescription = {
            kAudioUnitType_Output, kAudioUnitSubType_HALOutput, kAudioUnitManufacturer_Apple, 0, 0
        };
        AudioComponent component = AudioComponentFindNext(NULL, &componentDescription);
        if (!component) {
            sar_set_error(errBuf, errBufSize, "No microphone input device is available.");
            return NULL;
        }

        SarMicSession *session = calloc(1, sizeof(SarMicSession));
        if (!session) {
            sar_set_error(errBuf, errBufSize, "Out of memory.");
            return NULL;
        }

        OSStatus status = AudioComponentInstanceNew(component, &session->unit);
        if (status != noErr) {
            free(session);
            sar_set_error_status(errBuf, errBufSize, "Could not open the microphone", status);
            return NULL;
        }
        session->created = 1;

        UInt32 enable = 1;
        status = AudioUnitSetProperty(session->unit, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Input, 1, &enable, sizeof(enable));
        if (status == noErr) {
            UInt32 disable = 0;
            status = AudioUnitSetProperty(session->unit, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Output, 0, &disable, sizeof(disable));
        }
        if (status == noErr)
            status = AudioUnitSetProperty(session->unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &device, sizeof(device));
        if (status != noErr) {
            sar_mic_destroy(session);
            sar_set_error_status(errBuf, errBufSize, "Could not configure the microphone", status);
            return NULL;
        }

        AudioStreamBasicDescription deviceFormat;
        memset(&deviceFormat, 0, sizeof(deviceFormat));
        UInt32 formatSize = sizeof(deviceFormat);
        status = AudioUnitGetProperty(session->unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 1, &deviceFormat, &formatSize);
        if (status != noErr || deviceFormat.mSampleRate <= 0.0 || deviceFormat.mChannelsPerFrame == 0) {
            sar_mic_destroy(session);
            sar_set_error(errBuf, errBufSize, "The selected microphone reported an unsupported format.");
            return NULL;
        }
        int deviceChannels = (int)deviceFormat.mChannelsPerFrame;
        if (deviceChannels > SAR_MIC_MAX_CHANNELS) {
            sar_mic_destroy(session);
            sar_set_error(errBuf, errBufSize, "The selected microphone has more than 8 channels, which is not supported.");
            return NULL;
        }

        AudioStreamBasicDescription clientFormat;
        memset(&clientFormat, 0, sizeof(clientFormat));
        clientFormat.mSampleRate = deviceFormat.mSampleRate;
        clientFormat.mFormatID = kAudioFormatLinearPCM;
        clientFormat.mFormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked;
        clientFormat.mChannelsPerFrame = (UInt32)deviceChannels;
        clientFormat.mBitsPerChannel = 32;
        clientFormat.mFramesPerPacket = 1;
        clientFormat.mBytesPerFrame = (UInt32)deviceChannels * (UInt32)sizeof(float);
        clientFormat.mBytesPerPacket = clientFormat.mBytesPerFrame;
        status = AudioUnitSetProperty(session->unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Output, 1, &clientFormat, sizeof(clientFormat));
        if (status != noErr) {
            sar_mic_destroy(session);
            sar_set_error_status(errBuf, errBufSize, "The selected microphone format is not supported", status);
            return NULL;
        }

        UInt32 maxSlice = 4096;
        AudioUnitSetProperty(session->unit, kAudioUnitProperty_MaximumFramesPerSlice, kAudioUnitScope_Global, 0, &maxSlice, sizeof(maxSlice));

        session->channels = deviceChannels;
        session->sampleRate = (int)llround(deviceFormat.mSampleRate);
        session->inputScratch = calloc((size_t)SAR_MIC_MAX_FRAMES * (size_t)deviceChannels, sizeof(float));
        session->outputScratch = malloc(sizeof(float) * SAR_MAX_BLOCK_FRAMES * SAR_CHANNELS);
        session->inputBufferList = calloc(1, sizeof(AudioBufferList));
        if (!session->inputScratch || !session->outputScratch || !session->inputBufferList || sar_ring_init(&session->ring) != 0) {
            sar_mic_destroy(session);
            sar_set_error(errBuf, errBufSize, "Out of memory.");
            return NULL;
        }

        AURenderCallbackStruct callback = { sar_mic_input_proc, session };
        status = AudioUnitSetProperty(session->unit, kAudioOutputUnitProperty_SetInputCallback, kAudioUnitScope_Global, 0, &callback, sizeof(callback));
        if (status != noErr) {
            sar_mic_destroy(session);
            sar_set_error_status(errBuf, errBufSize, "Could not attach the microphone callback", status);
            return NULL;
        }

        uint32_t numer = 1, denom = 1;
        sar_mach_time_info(&numer, &denom);
        session->hostTicksPerFrame = (1e9 * (double)denom / (double)numer) / deviceFormat.mSampleRate;

        status = AudioUnitInitialize(session->unit);
        if (status != noErr) {
            sar_mic_destroy(session);
            sar_set_error_status(errBuf, errBufSize, "Could not initialize the microphone. Check microphone permission in System Settings > Privacy & Security > Microphone.", status);
            return NULL;
        }
        session->initialized = 1;
        return session;
    }
}

int sar_mic_start(SarMicSession *session, char *errBuf, size_t errBufSize)
{
    if (!session)
        return -1;
    if (session->started)
        return 0;
    OSStatus status = AudioOutputUnitStart(session->unit);
    if (status != noErr) {
        sar_set_error_status(errBuf, errBufSize, "Could not start microphone capture. Check microphone permission in System Settings > Privacy & Security > Microphone.", status);
        return -1;
    }
    session->started = 1;
    return 0;
}

void sar_mic_stop(SarMicSession *session)
{
    if (!session || !session->started)
        return;
    AudioOutputUnitStop(session->unit);
    session->started = 0;
}

void sar_mic_destroy(SarMicSession *session)
{
    if (!session)
        return;
    sar_mic_stop(session);
    if (session->initialized)
        AudioUnitUninitialize(session->unit);
    if (session->created)
        AudioComponentInstanceDispose(session->unit);
    sar_ring_free(&session->ring);
    free(session->inputScratch);
    free(session->outputScratch);
    free(session->inputBufferList);
    free(session);
}

int sar_mic_format(const SarMicSession *session, int *sampleRate, int *channels)
{
    if (!session)
        return -1;
    if (sampleRate)
        *sampleRate = session->sampleRate;
    if (channels)
        *channels = 2;
    return 0;
}

int sar_mic_read(SarMicSession *session, float *dst, int maxFrames, uint64_t *firstHostTime,
                 uint32_t *flags)
{
    if (!session)
        return -1;
    if (!dst || maxFrames <= 0)
        return 0;
    uint32_t limit = (uint32_t)maxFrames;
    if (limit > SAR_MAX_BLOCK_FRAMES)
        limit = SAR_MAX_BLOCK_FRAMES;
    return sar_ring_pop(&session->ring, dst, limit, firstHostTime, flags);
}

uint64_t sar_mic_dropped_frames(const SarMicSession *session)
{
    if (!session)
        return 0;
    return atomic_load_explicit(&session->ring.droppedFrames, memory_order_relaxed);
}

/* ---------------------------------------------------------------------------------------------
 * Enumeration: audio process objects, running apps, input devices
 * ------------------------------------------------------------------------------------------- */

int sar_audio_process_count(void)
{
    return sar_list_audio_processes(NULL, 0);
}

int sar_list_audio_processes(SarAudioProcessInfo *out, int maxCount)
{
    @autoreleasepool {
        AudioObjectPropertyAddress address = { kAudioHardwarePropertyProcessObjectList, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
        UInt32 size = 0;
        if (AudioObjectGetPropertyDataSize(kAudioObjectSystemObject, &address, 0, NULL, &size) != noErr)
            return -1;
        int total = (int)(size / sizeof(AudioObjectID));
        if (!out || maxCount <= 0 || total == 0)
            return total;
        if (maxCount < total)
            total = maxCount;
        AudioObjectID *objects = malloc(size);
        if (!objects)
            return -1;
        if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &address, 0, NULL, &size, objects) != noErr) {
            free(objects);
            return -1;
        }

        for (int i = 0; i < total; i++) {
            SarAudioProcessInfo *info = &out[i];
            memset(info, 0, sizeof(*info));
            AudioObjectID object = objects[i];
            info->audioObjectId = object;

            UInt32 pid = 0;
            if (sar_get_u32_property(object, kAudioProcessPropertyPID, kAudioObjectPropertyScopeGlobal, &pid))
                info->pid = (int32_t)pid;

            UInt32 running = 0, runningOutput = 0, runningInput = 0;
            if (sar_get_u32_property(object, kAudioProcessPropertyIsRunning, kAudioObjectPropertyScopeGlobal, &running))
                info->isRunning = running ? 1 : 0;
            if (sar_get_u32_property(object, kAudioProcessPropertyIsRunningOutput, kAudioObjectPropertyScopeGlobal, &runningOutput))
                info->isRunningOutput = runningOutput ? 1 : 0;
            if (sar_get_u32_property(object, kAudioProcessPropertyIsRunningInput, kAudioObjectPropertyScopeGlobal, &runningInput))
                info->isRunningInput = runningInput ? 1 : 0;

            CFStringRef bundleId = sar_copy_string_property(object, kAudioProcessPropertyBundleID, kAudioObjectPropertyScopeGlobal);
            if (bundleId) {
                sar_copy_cfstring(bundleId, info->bundleId, sizeof(info->bundleId));
                CFRelease(bundleId);
            }

            if (info->pid > 0) {
                struct proc_bsdinfo bsd;
                memset(&bsd, 0, sizeof(bsd));
                if (proc_pidinfo(info->pid, PROC_PIDTBSDINFO, 0, &bsd, (int)sizeof(bsd)) == (int)sizeof(bsd))
                    info->parentPid = (int32_t)bsd.pbi_ppid;

                char path[PROC_PIDPATHINFO_MAXSIZE];
                memset(path, 0, sizeof(path));
                if (proc_pidpath(info->pid, path, sizeof(path)) > 0) {
                    snprintf(info->executablePath, sizeof(info->executablePath), "%s", path);
                    const char *base = strrchr(path, '/');
                    snprintf(info->name, sizeof(info->name), "%s", base ? base + 1 : path);
                } else {
                    char name[2 * MAXCOMLEN + 1];
                    memset(name, 0, sizeof(name));
                    proc_name(info->pid, name, sizeof(name));
                    snprintf(info->name, sizeof(info->name), "%s", name);
                }
            }
        }
        free(objects);
        return total;
    }
}

int sar_running_app_count(void)
{
    return sar_list_running_apps(NULL, 0);
}

int sar_list_running_apps(SarRunningAppInfo *out, int maxCount)
{
    @autoreleasepool {
        NSArray<NSRunningApplication *> *apps = [[NSWorkspace sharedWorkspace] runningApplications];
        int total = (int)apps.count;
        if (!out || maxCount <= 0 || total == 0)
            return total;
        if (maxCount < total)
            total = maxCount;
        for (int i = 0; i < total; i++) {
            NSRunningApplication *app = apps[(NSUInteger)i];
            SarRunningAppInfo *info = &out[i];
            memset(info, 0, sizeof(*info));
            info->pid = app.processIdentifier;
            NSString *bundleId = app.bundleIdentifier;
            if (bundleId)
                snprintf(info->bundleId, sizeof(info->bundleId), "%s", bundleId.UTF8String ?: "");
            NSString *name = app.localizedName;
            if (name)
                snprintf(info->name, sizeof(info->name), "%s", name.UTF8String ?: "");
            NSString *bundlePath = app.bundleURL.path;
            if (bundlePath)
                snprintf(info->bundlePath, sizeof(info->bundlePath), "%s", bundlePath.UTF8String ?: "");
        }
        return total;
    }
}

int sar_default_output_uid(char *out, size_t outSize)
{
    @autoreleasepool {
        AudioDeviceID device = sar_default_device(kAudioHardwarePropertyDefaultOutputDevice);
        if (device == kAudioObjectUnknown)
            return -1;
        CFStringRef uid = sar_copy_string_property(device, kAudioDevicePropertyDeviceUID, kAudioObjectPropertyScopeGlobal);
        if (!uid)
            return -1;
        sar_copy_cfstring(uid, out, outSize);
        CFRelease(uid);
        return 0;
    }
}

int sar_list_input_devices(SarAudioDeviceInfo *out, int maxCount)
{
    @autoreleasepool {
        AudioObjectPropertyAddress address = { kAudioHardwarePropertyDevices, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
        UInt32 size = 0;
        if (AudioObjectGetPropertyDataSize(kAudioObjectSystemObject, &address, 0, NULL, &size) != noErr)
            return -1;
        int deviceCount = (int)(size / sizeof(AudioDeviceID));
        AudioDeviceID *devices = NULL;
        if (deviceCount > 0) {
            devices = malloc(size);
            if (!devices)
                return -1;
            if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &address, 0, NULL, &size, devices) != noErr) {
                free(devices);
                return -1;
            }
        }
        AudioDeviceID defaultInput = sar_default_device(kAudioHardwarePropertyDefaultInputDevice);

        int written = 0;
        for (int i = 0; i < deviceCount; i++) {
            AudioDeviceID device = devices[i];
            AudioObjectPropertyAddress streamAddress = { kAudioDevicePropertyStreamConfiguration, kAudioObjectPropertyScopeInput, kAudioObjectPropertyElementMain };
            UInt32 streamSize = 0;
            if (AudioObjectGetPropertyDataSize(device, &streamAddress, 0, NULL, &streamSize) != noErr || streamSize == 0)
                continue;
            AudioBufferList *buffers = malloc(streamSize);
            if (!buffers)
                continue;
            int inputChannels = 0;
            if (AudioObjectGetPropertyData(device, &streamAddress, 0, NULL, &streamSize, buffers) == noErr) {
                for (UInt32 b = 0; b < buffers->mNumberBuffers; b++)
                    inputChannels += (int)buffers->mBuffers[b].mNumberChannels;
            }
            free(buffers);
            if (inputChannels <= 0)
                continue;
            if (!out || maxCount <= 0)
                continue;
            if (written >= maxCount)
                break;

            SarAudioDeviceInfo *info = &out[written];
            memset(info, 0, sizeof(*info));
            info->deviceId = (uint32_t)device;
            info->isDefault = device == defaultInput ? 1 : 0;
            info->inputChannels = inputChannels;

            CFStringRef uid = sar_copy_string_property(device, kAudioDevicePropertyDeviceUID, kAudioObjectPropertyScopeGlobal);
            if (uid) {
                sar_copy_cfstring(uid, info->uid, sizeof(info->uid));
                CFRelease(uid);
            }
            CFStringRef name = sar_copy_string_property(device, kAudioObjectPropertyName, kAudioObjectPropertyScopeGlobal);
            if (name) {
                sar_copy_cfstring(name, info->name, sizeof(info->name));
                CFRelease(name);
            }
            Float64 rate = 0;
            AudioObjectPropertyAddress rateAddress = { kAudioDevicePropertyNominalSampleRate, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
            UInt32 rateSize = sizeof(rate);
            if (AudioObjectGetPropertyData(device, &rateAddress, 0, NULL, &rateSize, &rate) == noErr)
                info->sampleRate = rate;
            written++;
        }
        free(devices);
        return written;
    }
}

int32_t sar_device_transport_type(uint32_t deviceId)
{
    if (deviceId == 0)
        return 0;
    UInt32 transport = 0;
    UInt32 size = sizeof(transport);
    AudioObjectPropertyAddress address = { kAudioDevicePropertyTransportType, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
    if (AudioObjectGetPropertyData((AudioObjectID)deviceId, &address, 0, NULL, &size, &transport) != noErr)
        return 0;
    return (int32_t)transport;
}

int sar_microphone_authorization_status(void)
{
    @autoreleasepool {
        AVAuthorizationStatus status = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeAudio];
        switch (status) {
            case AVAuthorizationStatusAuthorized:
                return 0;
            case AVAuthorizationStatusDenied:
            case AVAuthorizationStatusRestricted:
                return 1;
            case AVAuthorizationStatusNotDetermined:
                return 2;
            default:
                return -1;
        }
    }
}

/*
 * Device property observer.
 *
 * Listens for device list and default-device changes so the mic source can switch to another
 * input while recording and the UI can refresh its device lists. The listener blocks run on a
 * private serial dispatch queue and only call the registered C callback, which signals a managed
 * event and does nothing else. Protected by a mutex because start/stop are called from managed
 * threads, never from the audio callback.
 */
static pthread_mutex_t g_device_observer_lock = PTHREAD_MUTEX_INITIALIZER;
static dispatch_queue_t g_device_observer_queue = NULL;
static AudioObjectPropertyListenerBlock g_device_observer_blocks[3] = { NULL, NULL, NULL };
static int g_device_observer_running = 0;
static void (*g_device_observer_callback)(void *) = NULL;
static void *g_device_observer_context = NULL;

static void sar_device_observer_remove_locked(void)
{
    if (g_device_observer_running) {
        AudioObjectPropertyAddress addresses[3] = {
            { kAudioHardwarePropertyDevices, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
            { kAudioHardwarePropertyDefaultInputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
            { kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
        };
        for (int i = 0; i < 3; i++) {
            if (g_device_observer_blocks[i]) {
                AudioObjectRemovePropertyListenerBlock(kAudioObjectSystemObject, &addresses[i],
                                                      g_device_observer_queue,
                                                      g_device_observer_blocks[i]);
                g_device_observer_blocks[i] = NULL;
            }
        }
        g_device_observer_running = 0;
    }
    g_device_observer_callback = NULL;
    g_device_observer_context = NULL;
}

int sar_device_observer_start(void (*callback)(void *context), void *context)
{
    if (!callback)
        return -1;
    pthread_mutex_lock(&g_device_observer_lock);
    sar_device_observer_remove_locked();
    if (!g_device_observer_queue) {
        g_device_observer_queue = dispatch_queue_create("com.systemaudiorecording.deviceobserver",
                                                        DISPATCH_QUEUE_SERIAL);
    }
    if (!g_device_observer_queue) {
        pthread_mutex_unlock(&g_device_observer_lock);
        return -1;
    }

    AudioObjectPropertyAddress addresses[3] = {
        { kAudioHardwarePropertyDevices, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
        { kAudioHardwarePropertyDefaultInputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
        { kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain },
    };
    void (*cb)(void *) = callback;
    void *ctx = context;
    for (int i = 0; i < 3; i++) {
        g_device_observer_blocks[i] = ^(UInt32 inNumberAddresses, const AudioObjectPropertyAddress *inAddresses) {
            (void)inNumberAddresses;
            (void)inAddresses;
            cb(ctx);
        };
        OSStatus status = AudioObjectAddPropertyListenerBlock(kAudioObjectSystemObject, &addresses[i],
                                                             g_device_observer_queue,
                                                             g_device_observer_blocks[i]);
        if (status != noErr) {
            for (int j = 0; j <= i; j++) {
                AudioObjectRemovePropertyListenerBlock(kAudioObjectSystemObject, &addresses[j],
                                                       g_device_observer_queue,
                                                       g_device_observer_blocks[j]);
                if (g_device_observer_blocks[j])
                    g_device_observer_blocks[j] = NULL;
            }
            pthread_mutex_unlock(&g_device_observer_lock);
            return -1;
        }
    }
    g_device_observer_callback = callback;
    g_device_observer_context = context;
    g_device_observer_running = 1;
    pthread_mutex_unlock(&g_device_observer_lock);
    return 0;
}

void sar_device_observer_stop(void)
{
    pthread_mutex_lock(&g_device_observer_lock);
    sar_device_observer_remove_locked();
    pthread_mutex_unlock(&g_device_observer_lock);
}
