namespace TezaSoe.SystemAudioRecording.Core.Models;

public readonly record struct AudioStreamFormat(int SampleRate, int Channels)
{
    public int BytesPerFrame => Channels * 2;
}

public sealed record BackendAvailability(bool IsSupported, string? Reason);

public sealed record AudioAppInfo(
    string Id,
    string Name,
    string? ProcessName,
    int? ProcessId,
    bool IsPlaying,
    string? Detail = null);

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, bool? IsBuiltIn = null);

public sealed record SourceFault(FaultKind Kind, string Message, bool IsTerminal, Exception? Exception = null, bool IsRecovery = false);

public sealed record AudioCaptureRequest(
    string SessionId,
    string RequestedByName,
    int MinimumBufferMilliseconds = 2_000);
