using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

/// <summary>Non-blocking, allocation-free destination for audio callbacks.</summary>
public interface IAudioSink
{
    long DroppedFrames { get; }

    bool Write(ReadOnlySpan<float> interleavedSamples, long firstFrame, long startTimestampTicks, int sampleRate, int channels);
}

/// <summary>Optional drop reporting from inside a capture source, added to the recording's dropped-frame total.</summary>
public interface IDroppedFrameSource
{
    long DroppedFrames { get; }
}

/// <summary>One capture stream. Start and Stop are called from the recording worker, never from the audio callback.</summary>
public interface IAudioSource : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    RecordingSourceKind Kind { get; }
    AudioStreamFormat Format { get; }
    bool IsRunning { get; }

    /// <summary>Whether the input device currently in use is built in; null when unknown or not a microphone.</summary>
    bool? IsBuiltInDevice => null;

    /// <summary>Name of the input device currently in use, when it can change during a recording.</summary>
    string? CurrentDeviceName => null;

    /// <summary>Raised from a backend thread when capture stops unexpectedly or a device changes.</summary>
    event Action<SourceFault>? Faulted;

    void Start(IAudioSink sink);
    void Stop();
}

/// <summary>OS capture implementation. Create methods throw CaptureUnavailableException with a user-facing reason.</summary>
public interface IAudioCaptureBackend
{
    string Name { get; }
    BackendAvailability Availability { get; }
    Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default);
    Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default);
    Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default);
    Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Backends that can tell when the set of apps playing audio changes.</summary>
public interface IAppChangeNotifier
{
    event Action? AppsChanged;
}

/// <summary>
/// Backends that can tell when audio devices change (devices added or removed, default input or
/// output switched). Raised from a background thread; handlers must do no work beyond signalling.
/// </summary>
public interface IDeviceChangeNotifier
{
    event Action? DevicesChanged;
}

public sealed class CaptureUnavailableException : Exception
{
    public RecordingSourceKind? SourceKind { get; }

    public CaptureUnavailableException(string message, RecordingSourceKind? sourceKind = null) : base(message)
    {
        SourceKind = sourceKind;
    }

    public CaptureUnavailableException(string message, Exception inner, RecordingSourceKind? sourceKind = null) : base(message, inner)
    {
        SourceKind = sourceKind;
    }
}
