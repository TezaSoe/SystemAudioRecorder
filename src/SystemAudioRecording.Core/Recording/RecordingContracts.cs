using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Core.Recording;

public sealed record RecordingSourceRequest(
    RecordingSourceKind Kind,
    string? ApplicationId = null,
    string? ApplicationName = null,
    string? MicrophoneDeviceId = null,
    string? MicrophoneName = null);

public sealed record RecordingRequest(
    string SaveFolder,
    OutputMode OutputMode,
    RecordingFormat Format,
    int Mp3BitrateKbps,
    int OpusBitrateKbps,
    IReadOnlyList<RecordingSourceRequest> Sources,
    string? RequestedByName = null);

public sealed record TrackStatus(
    string SourceKey,
    string DisplayName,
    LevelReading Level,
    bool IsSilent,
    long DroppedFrames,
    string? Fault = null,
    bool ZeroSignal = false);

public sealed record RecordingStatus(
    TimeSpan Elapsed,
    IReadOnlyList<TrackStatus> Tracks,
    long DroppedFrames,
    RecordingState State);

public sealed record RecordingMessage(string Text, bool IsWarning = true);

public sealed record ConversionProgressInfo(string FileName, double Fraction);

public sealed record RecordingResult(
    bool Succeeded,
    string Id,
    string BaseName,
    IReadOnlyList<string> OutputPaths,
    IReadOnlyList<string> KeptWavPaths,
    IReadOnlyList<string> ConversionErrors,
    string? Message,
    Exception? Error = null);

public sealed class RecordingFolderUnavailableException : Exception
{
    public RecordingFolderUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}
