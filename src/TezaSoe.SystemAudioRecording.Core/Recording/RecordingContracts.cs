using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Recording;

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
    bool ZeroSignal = false,
    bool? IsBuiltInMicrophone = null,
    string? CurrentDeviceName = null,
    bool IsMicrophoneTooLoud = false);

public sealed record RecordingStatus(
    TimeSpan Elapsed,
    IReadOnlyList<TrackStatus> Tracks,
    long DroppedFrames,
    RecordingState State);

public sealed record RecordingMessage(
    string Text,
    bool IsWarning = true,
    RecordingSourceKind? SourceKind = null,
    FaultKind? Kind = null,
    bool IsRecovery = false);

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

public interface IDiskSpaceProvider
{
    long GetAvailableBytes(string folder);
}

public sealed class DriveInfoDiskSpaceProvider : IDiskSpaceProvider
{
    public long GetAvailableBytes(string folder)
    {
        try
        {
            string fullPath = Path.GetFullPath(folder);
            if (!Directory.Exists(fullPath))
                return long.MaxValue;
            if (OperatingSystem.IsWindows())
            {
                string root = Path.GetPathRoot(fullPath) ?? folder;
                return new DriveInfo(root).AvailableFreeSpace;
            }
            return new DriveInfo(fullPath).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }
}
