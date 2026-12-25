using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace SystemAudioRecorder.App.Services;

public sealed class UnsupportedCaptureBackend : IAudioCaptureBackend
{
    public const string ReasonText = "Audio capture is not supported yet on this platform.";

    public string Name => "Unsupported";

    public BackendAvailability Availability => new(false, ReasonText);

    public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AudioAppInfo>>([]);

    public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([]);

    public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
        throw Unavailable();

    public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
        throw Unavailable();

    public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
        throw Unavailable();

    private static CaptureUnavailableException Unavailable() => new(ReasonText);
}
