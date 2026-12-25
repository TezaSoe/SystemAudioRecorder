namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>One Core Audio process object as reported by the native helper.</summary>
public readonly record struct RawAudioProcess(
    int Pid,
    int ParentPid,
    uint AudioObjectId,
    string BundleId,
    string Name,
    string ExecutablePath,
    bool IsRunningOutput,
    bool IsRunningInput,
    bool IsRunning);

/// <summary>One regular application from NSWorkspace, used to attribute helper processes to their app.</summary>
public readonly record struct RunningAppInfo(int Pid, string BundleId, string Name, string BundlePath);

public readonly record struct InputDeviceInfo(
    uint DeviceId,
    string Uid,
    string Name,
    bool IsDefault,
    int InputChannels,
    double SampleRate,
    bool? IsBuiltIn = null);

/// <summary>A user-visible application with its audio processes (main process plus helpers) grouped together.</summary>
public sealed record GroupedAudioApp(
    string Id,
    string Name,
    string? ProcessName,
    int? ProcessId,
    bool IsPlaying,
    string? Detail,
    IReadOnlyList<uint> AudioObjectIds,
    IReadOnlyList<int> Pids);

public enum MacCapturePermission
{
    Unknown = -1,
    Authorized = 0,
    Denied = 1,
    Undetermined = 2,
}
