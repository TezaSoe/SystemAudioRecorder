namespace TezaSoe.SystemAudioRecording.Core.Models;

public enum RecordingFormat
{
    Wav,
    Mp3,
    Opus,
}

public enum OutputMode
{
    Separate,
    Mixed,
    Both,
}

public enum CaptureScope
{
    System,
    Application,
}

public enum RecordingSourceKind
{
    System,
    Application,
    Microphone,
}

public enum SpeakerCaptureMode
{
    SystemAudio,
    Microphone,
}

public enum RecordingState
{
    Idle,
    Starting,
    Recording,
    Paused,
    Stopping,
    Converting,
    Completed,
    Faulted,
}

public enum FaultKind
{
    AppExited,
    DeviceChanged,
    PermissionDenied,
    BackendUnavailable,
    DiskSpace,
    DiskSpaceStop,
    NoSignal,
    Other,
    MicrophoneTooLoud,
}
