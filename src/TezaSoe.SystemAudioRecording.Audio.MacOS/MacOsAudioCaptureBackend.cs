using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// macOS capture backend: Core Audio process taps for whole-system and single-app audio
/// (macOS 14.2+), and a HAL input AudioUnit for microphones. On older macOS versions the backend
/// reports itself unsupported with a clear reason instead of crashing.
/// </summary>
public sealed class MacOsAudioCaptureBackend : IAudioCaptureBackend, IAppChangeNotifier, IDeviceChangeNotifier
{
    private readonly object _watchGate = new();
    private Timer? _processWatcher;
    private string? _lastSignature;
    private MacDeviceChangeNotifier? _deviceNotifier;

    public event Action? DevicesChanged
    {
        add => EnsureDeviceNotifier().DevicesChanged += value;
        remove => _deviceNotifier?.DevicesChanged -= value;
    }

    private MacDeviceChangeNotifier EnsureDeviceNotifier()
    {
        lock (_watchGate)
            return _deviceNotifier ??= new MacDeviceChangeNotifier();
    }

    public event Action? AppsChanged
    {
        add
        {
            lock (_watchGate)
            {
                _handlers += value;
                StartWatcherIfNeeded();
            }
        }
        remove
        {
            lock (_watchGate)
            {
                _handlers -= value;
                if (_handlers is null)
                {
                    _processWatcher?.Dispose();
                    _processWatcher = null;
                }
            }
        }
    }

    private Action? _handlers;

    private void StartWatcherIfNeeded()
    {
        if (_processWatcher is not null || !CheckAvailability().IsSupported)
            return;
        _lastSignature = ReadProcessSignature();
        _processWatcher = new Timer(_ =>
        {
            string signature = ReadProcessSignature();
            Action? handlers;
            lock (_watchGate)
            {
                if (signature == _lastSignature)
                    return;
                _lastSignature = signature;
                handlers = _handlers;
            }
            handlers?.Invoke();
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private static string ReadProcessSignature()
    {
        try
        {
            var groups = AudioProcessGrouper.Group(MacAudioNative.ListAudioProcesses(), MacAudioNative.ListRunningApps());
            return string.Join("|", groups.Where(g => g.IsPlaying).Select(g => $"{g.Id}:{g.Name}:{g.IsPlaying}").OrderBy(s => s, StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    public const string BackendName = "Core Audio";
    public const string SystemSourceId = "macos-system-audio";

    public string Name => BackendName;

    public BackendAvailability Availability => CheckAvailability();

    public static BackendAvailability CheckAvailability()
    {
        if (!OperatingSystem.IsMacOS())
            return new BackendAvailability(false, "Core Audio capture is only available on macOS.");
        if (!OperatingSystem.IsMacOSVersionAtLeast(14, 2))
            return new BackendAvailability(false, "System audio capture needs macOS 14.2 or later. Update macOS to record system audio and single apps.");
        if (!MacAudioNative.TryLoad(out string? error))
            return new BackendAvailability(false, $"macOS audio support is not available: {error}");
        try
        {
            if (!MacAudioNative.TapSupported())
                return new BackendAvailability(false, "System audio capture needs macOS 14.2 or later.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new BackendAvailability(false, $"macOS audio support is not available: {ex.Message}");
        }
        return new BackendAvailability(true, null);
    }

    private static void EnsureAvailable()
    {
        BackendAvailability availability = CheckAvailability();
        if (!availability.IsSupported)
            throw new CaptureUnavailableException(availability.Reason ?? "Core Audio capture is not available.");
    }

    public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();
        return Task.Run<IReadOnlyList<AudioAppInfo>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var groups = AudioProcessGrouper.Group(MacAudioNative.ListAudioProcesses(), MacAudioNative.ListRunningApps());
            return groups
                .Where(group => group.IsPlaying)
                .Select(group => new AudioAppInfo(group.Id, group.Name, group.ProcessName, group.ProcessId, group.IsPlaying, group.Detail))
                .ToList();
        }, cancellationToken);
    }

    public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();
        return Task.Run<IReadOnlyList<AudioDeviceInfo>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return MacAudioNative.ListInputDevices()
                .Select(device => new AudioDeviceInfo(
                    string.IsNullOrEmpty(device.Uid) ? device.DeviceId.ToString() : device.Uid,
                    string.IsNullOrEmpty(device.Name) ? "Microphone" : device.Name,
                    device.IsDefault,
                    device.IsBuiltIn))
                .ToList();
        }, cancellationToken);
    }

    public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();
        IAudioSource source = CoreAudioTapSource.Create(
            SystemSourceId,
            "System audio",
            RecordingSourceKind.System,
            CoreAudioTapSource.GlobalMode,
            []);
        return Task.FromResult(source);
    }

    public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(appId))
            throw new ArgumentException("An application id is required.", nameof(appId));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();

        var groups = AudioProcessGrouper.Group(MacAudioNative.ListAudioProcesses(), MacAudioNative.ListRunningApps());
        GroupedAudioApp? group = groups.FirstOrDefault(g => string.Equals(g.Id, appId, StringComparison.Ordinal));
        if (group is null || group.AudioObjectIds.Count == 0)
            throw new CaptureUnavailableException($"'{appId}' is not playing audio right now. Start playback in the app, refresh the list, and try again.");
        if (!group.IsPlaying)
            throw new CaptureUnavailableException($"'{group.Name}' is not playing audio right now. Start playback in the app, refresh the list, and try again.");

        IAudioSource source = CoreAudioTapSource.Create(
            group.Id,
            group.Name,
            RecordingSourceKind.Application,
            CoreAudioTapSource.MixdownMode,
            group.AudioObjectIds);
        return Task.FromResult(source);
    }

    public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAvailable();

        IReadOnlyList<InputDeviceInfo> devices = MacAudioNative.ListInputDevices();
        uint nativeDeviceId = 0;
        string displayName = "Microphone";
        string? preferredUid = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            InputDeviceInfo? match = null;
            foreach (InputDeviceInfo candidate in devices)
            {
                if (string.Equals(candidate.Uid, deviceId, StringComparison.Ordinal)
                    || string.Equals(candidate.DeviceId.ToString(), deviceId, StringComparison.Ordinal))
                {
                    match = candidate;
                    break;
                }
            }
            if (match is null)
                throw new CaptureUnavailableException("The selected microphone is no longer available. Refresh the list and try again.");
            nativeDeviceId = match.Value.DeviceId;
            if (!string.IsNullOrEmpty(match.Value.Name))
                displayName = match.Value.Name;
            if (!string.IsNullOrEmpty(match.Value.Uid))
                preferredUid = match.Value.Uid;
        }
        else
        {
            foreach (InputDeviceInfo candidate in devices)
            {
                if (!candidate.IsDefault)
                    continue;
                nativeDeviceId = candidate.DeviceId;
                if (!string.IsNullOrEmpty(candidate.Name))
                    displayName = candidate.Name;
                break;
            }
        }

        IAudioSource source = CoreAudioMicrophoneSource.Create(
            "macos-microphone",
            displayName,
            nativeDeviceId,
            preferredUid,
            EnsureDeviceNotifier());
        return Task.FromResult(source);
    }
}
