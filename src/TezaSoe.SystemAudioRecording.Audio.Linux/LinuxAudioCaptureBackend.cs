using System.Diagnostics;
using System.Globalization;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>
/// Linux capture through PulseAudio or PipeWire's pipewire-pulse. Whole-system capture reads the default
/// sink's .monitor source. Single-app capture monitors the app's sink-inputs directly with
/// "parec --monitor-stream" after a short runtime probe succeeds (PulseAudio and newer pipewire-pulse both
/// support it). Only when that probe fails does it fall back to moving the app's sink-inputs to a private
/// null sink with a loopback to the original output and recording that sink's monitor; those modules are
/// recorded in a state file and cleaned up at the next launch if the app crashed before removing them.
/// </summary>
public sealed class LinuxAudioCaptureBackend : IAudioCaptureBackend, IAppChangeNotifier, IDeviceChangeNotifier
{
    private readonly PulseClient _pulse;
    private readonly string _parecPath;
    private readonly CaptureModuleState _moduleState;
    private readonly object _subscribeGate = new();
    private readonly SemaphoreSlim _deviceCheckGate = new(1, 1);
    private readonly string _pactlPath;
    private System.Diagnostics.Process? _subscriber;
    private Action? _appsChanged;
    private Action? _devicesChanged;
    private int _pending;
    private string? _deviceSignature;
    private int _deviceEventVersion;
    private long _lastDeviceEventTicks;
    private bool _deviceWorkerRunning;
    private int _subscriberGeneration;
    private int _restartAttempts;
    private readonly CancellationTokenSource _disposeCts = new();

    public event Action? AppsChanged
    {
        add
        {
            lock (_subscribeGate)
            {
                _appsChanged += value;
                EnsureSubscriberLocked();
            }
        }
        remove
        {
            lock (_subscribeGate)
            {
                _appsChanged -= value;
                StopSubscriberIfIdleLocked();
            }
        }
    }

    public event Action? DevicesChanged
    {
        add
        {
            bool needsBaseline;
            lock (_subscribeGate)
            {
                _devicesChanged += value;
                needsBaseline = _deviceSignature is null;
            }
            string? signature = needsBaseline ? CaptureDeviceSignatureAsync().GetAwaiter().GetResult() : null;
            lock (_subscribeGate)
            {
                if (signature is not null && _deviceSignature is null)
                    _deviceSignature = signature;
                EnsureSubscriberLocked();
            }
        }
        remove
        {
            lock (_subscribeGate)
            {
                _devicesChanged -= value;
                if (_devicesChanged is null)
                    _deviceSignature = null;
                StopSubscriberIfIdleLocked();
            }
        }
    }

    private void EnsureSubscriberLocked()
    {
        if (_subscriber is not null || !IsSupported || (_appsChanged is null && _devicesChanged is null))
            return;
        StartPactlSubscriberLocked();
    }

    private void StopSubscriberIfIdleLocked()
    {
        if (_appsChanged is not null || _devicesChanged is not null)
            return;
        StopSubscriberLocked();
    }

    private void StopSubscriberLocked()
    {
        System.Diagnostics.Process? process = _subscriber;
        _subscriber = null;
        _subscriberGeneration++;
        if (process is null)
            return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { process.WaitForExit(500); } catch (InvalidOperationException) { }
        process.Dispose();
    }

    private void StartPactlSubscriberLocked()
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(_pactlPath, "subscribe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var process = System.Diagnostics.Process.Start(info);
            if (process is null)
            {
                ScheduleSubscriberRestartLocked();
                return;
            }
            _subscriber = process;
            int generation = ++_subscriberGeneration;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            _ = Task.Run(() => ReadSubscriberAsync(process, generation));
            _ = Task.Run(() => MonitorSubscriberExitAsync(process, generation));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            ScheduleSubscriberRestartLocked();
        }
    }

    private async Task ReadSubscriberAsync(System.Diagnostics.Process process, int generation)
    {
        try
        {
            while (true)
            {
                string? line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                    return;
                lock (_subscribeGate)
                {
                    if (generation != _subscriberGeneration)
                        return;
                    _restartAttempts = 0;
                }
                if (line.Contains("sink-input", StringComparison.Ordinal) || line.Contains("'change' on client", StringComparison.Ordinal))
                    ScheduleAppsChanged();
                if (line.Contains(" on sink #", StringComparison.Ordinal)
                    || line.Contains(" on source #", StringComparison.Ordinal)
                    || line.Contains(" on server ", StringComparison.Ordinal)
                    || line.Contains(" on card ", StringComparison.Ordinal))
                    ScheduleDeviceCheck();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task MonitorSubscriberExitAsync(System.Diagnostics.Process process, int generation)
    {
        try
        {
            await process.WaitForExitAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return;
        }
        lock (_subscribeGate)
        {
            if (generation != _subscriberGeneration || !ReferenceEquals(_subscriber, process))
                return;
            _subscriber = null;
            try { process.Dispose(); } catch (InvalidOperationException) { }
            ScheduleSubscriberRestartLocked();
        }
    }

    private void ScheduleSubscriberRestartLocked()
    {
        if (_appsChanged is null && _devicesChanged is null)
            return;
        if (!IsSupported)
            return;
        int attempt = _restartAttempts++;
        int delayMs = (int)Math.Min(250 * Math.Pow(2, Math.Min(attempt, 4)), 5_000);
        CancellationToken token = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            lock (_subscribeGate)
            {
                if (token.IsCancellationRequested)
                    return;
                if (_subscriber is null && (_appsChanged is not null || _devicesChanged is not null))
                    StartPactlSubscriberLocked();
            }
        });
    }

    private void ScheduleAppsChanged()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            Interlocked.Exchange(ref _pending, 0);
            Action? handlers;
            lock (_subscribeGate)
                handlers = _appsChanged;
            handlers?.Invoke();
        });
    }

    private void ScheduleDeviceCheck()
    {
        lock (_subscribeGate)
        {
            _deviceEventVersion++;
            _lastDeviceEventTicks = Stopwatch.GetTimestamp();
            if (_deviceWorkerRunning)
                return;
            _deviceWorkerRunning = true;
        }
        _ = Task.Run(DeviceCheckLoopAsync);
    }

    private async Task DeviceCheckLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                int version;
                while (true)
                {
                    await Task.Delay(100, _disposeCts.Token).ConfigureAwait(false);
                    bool quiet;
                    lock (_subscribeGate)
                    {
                        version = _deviceEventVersion;
                        long elapsed = Stopwatch.GetTimestamp() - _lastDeviceEventTicks;
                        quiet = elapsed * 1000 >= 300L * Stopwatch.Frequency;
                    }
                    if (quiet)
                        break;
                }

                bool devicesHandlerExists;
                lock (_subscribeGate)
                    devicesHandlerExists = _devicesChanged is not null;
                if (!devicesHandlerExists)
                {
                    lock (_subscribeGate)
                        _deviceWorkerRunning = false;
                    return;
                }

                string? signature = null;
                await _deviceCheckGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                try
                {
                    signature = await CaptureDeviceSignatureAsync().ConfigureAwait(false);
                }
                finally
                {
                    _deviceCheckGate.Release();
                }

                Action? handler = null;
                bool repeat = false;
                lock (_subscribeGate)
                {
                    if (!_disposeCts.IsCancellationRequested && signature is not null && _deviceSignature is not null && signature != _deviceSignature)
                    {
                        _deviceSignature = signature;
                        handler = _devicesChanged;
                    }
                    else if (signature is not null && _deviceSignature is null)
                    {
                        _deviceSignature = signature;
                    }
                    repeat = _deviceEventVersion != version;
                    if (handler is null && !repeat)
                        _deviceWorkerRunning = false;
                }
                if (handler is not null)
                {
                    try { handler(); } catch { }
                }
                if (!repeat)
                {
                    lock (_subscribeGate)
                    {
                        if (_deviceEventVersion == version)
                            _deviceWorkerRunning = false;
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_subscribeGate)
                _deviceWorkerRunning = false;
        }
    }

    private async Task<string?> CaptureDeviceSignatureAsync()
    {
        try
        {
            var info = await _pulse.GetInfoAsync(_disposeCts.Token).ConfigureAwait(false);
            if (!info.Available)
                return null;
            IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(_disposeCts.Token).ConfigureAwait(false);
            IReadOnlyList<PulseSink> microphones = await _pulse.ListMicrophoneSourcesAsync(_disposeCts.Token).ConfigureAwait(false);
            string sinkList = string.Join(",", sinks.OrderBy(s => s.Index).Select(s => $"{s.Index}:{s.Name}"));
            string micList = string.Join(",", microphones.OrderBy(s => s.Index).Select(s => $"{s.Index}:{s.Name}"));
            string defaultPort = sinks.FirstOrDefault(s => s.Name == info.DefaultSink)?.ActivePort ?? "";
            return $"sink={info.DefaultSink}|source={info.DefaultSource}|sinks={sinkList}|mics={micList}|port={defaultPort}";
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public LinuxAudioCaptureBackend(string? pactlPath = null, string? parecPath = null, string? captureStatePath = null)
    {
        pactlPath ??= Environment.GetEnvironmentVariable("SAR_PACTL_PATH");
        parecPath ??= Environment.GetEnvironmentVariable("SAR_PAREC_PATH");
        pactlPath = string.IsNullOrWhiteSpace(pactlPath) ? "pactl" : pactlPath;
        _parecPath = string.IsNullOrWhiteSpace(parecPath) ? "parec" : parecPath;
        _pactlPath = pactlPath;
        _pulse = new PulseClient(pactlPath);
        _moduleState = new CaptureModuleState(captureStatePath);
        var probe = _pulse.RunPactlAsync(["info"], 4_000).GetAwaiter().GetResult();
        if (probe.ExitCode == 0)
        {
            Availability = new BackendAvailability(true, null);
            CleanupLeftoverCaptureModules();
        }
        else
        {
            string detail = string.IsNullOrWhiteSpace(probe.StdErr) ? "pactl is not installed or not responding." : probe.StdErr.Trim().Split('\n')[0];
            Availability = new BackendAvailability(false,
                "No supported sound server is running. PulseAudio, or PipeWire with pipewire-pulse and the pactl/parec utilities, is required. " + detail);
        }
    }

    public string Name => "PulseAudio / PipeWire (monitor sources)";
    public BackendAvailability Availability { get; }
    public bool IsSupported => Availability.IsSupported;
    public string? UnsupportedReason => Availability.Reason;

    public async Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            return [];
        IReadOnlyList<PulseSinkInput> inputs = await _pulse.ListSinkInputsAsync(cancellationToken).ConfigureAwait(false);
        return inputs
            .GroupBy(i => i.AppKey, StringComparer.Ordinal)
            .Select(g =>
            {
                PulseSinkInput first = g.First();
                return new AudioAppInfo(
                    "pulse:" + Uri.EscapeDataString(g.Key),
                    g.Key,
                    first.ProcessName,
                    first.ProcessId,
                    g.Any(i => !i.Corked),
                    g.Count() > 1 ? $"{g.Count()} streams" : null);
            })
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            return [];
        string? defaultSource = await _pulse.GetDefaultSourceAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PulseSink> sources = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
        return sources
            .Select(s => new AudioDeviceInfo(s.Name, s.Description, s.Name == defaultSource))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        (string sinkName, string description) = await ResolveDefaultSinkAsync(cancellationToken).ConfigureAwait(false);
        string monitor = sinkName + ".monitor";
        string displayName = $"System audio ({description})";
        var initial = new ParecDeviceChoice(true, monitor, description, "No audio output device is available.");
        return new ResilientParecSource(_parecPath, "system", displayName, RecordingSourceKind.System, initial, async ct =>
        {
            var info = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
            if (!info.Available)
                return new ParecDeviceChoice(false, null, null, string.Empty);
            IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(ct).ConfigureAwait(false);
            if (sinks.Count == 0)
                return new ParecDeviceChoice(true, null, null, "No audio output device is available. Recording continues with silence until one is connected.");
            PulseSink sink = sinks.FirstOrDefault(s => s.Name == info.DefaultSink) ?? sinks[0];
            string sinkDescription = string.IsNullOrWhiteSpace(sink.Description) ? sink.Name : sink.Description;
            return new ParecDeviceChoice(true, sink.Name + ".monitor", sinkDescription, "No audio output device is available.");
        });
    }

    public async Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        string appKey = DecodeAppId(appId);
        IReadOnlyList<PulseSinkInput> matches = (await _pulse.ListSinkInputsAsync(cancellationToken).ConfigureAwait(false))
            .Where(i => i.AppKey == appKey)
            .ToList();
        if (matches.Count == 0)
            throw new CaptureUnavailableException($"'{appKey}' is not playing audio right now. Start playback in the app, refresh the list, and try again.");
        IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(cancellationToken).ConfigureAwait(false);
        PulseSink? sink = sinks.FirstOrDefault(s => s.Index == matches[0].Sink);
        if (sink is not null &&
            await _pulse.ProbeMonitorStreamAsync(_parecPath, matches[0].Index, sink.Name + ".monitor", cancellationToken: cancellationToken).ConfigureAwait(false))
            return new PulseMonitorStreamSource(_pulse, _parecPath, appKey, matches[0].Name);
        return new LinuxApplicationSource(_pulse, _parecPath, appKey, matches[0].Name, _moduleState);
    }

    private void CleanupLeftoverCaptureModules()
    {
        CaptureModuleState? leftover = CaptureModuleState.TryRead(_moduleState.Path);
        if (leftover is null)
            return;
        CleanupLeftoverCaptureModulesAsync(leftover).GetAwaiter().GetResult();
    }

    private async Task CleanupLeftoverCaptureModulesAsync(CaptureModuleState leftover)
    {
        var (nullSink, _, nullModule, loopModule) = leftover.TakePending();
        try
        {
            // After a reboot the saved module ids can belong to other modules: only unload an id
            // whose arguments still reference our own sar_capture sink name.
            IReadOnlyList<(int Index, string Arguments)>? loadedModules = await _pulse.ListModulesAsync().ConfigureAwait(false);
            nullModule = VerifyOwnModule(loadedModules, nullModule, nullSink);
            loopModule = VerifyOwnModule(loadedModules, loopModule, nullSink);

            if (nullSink is not null)
            {
                string? defaultSink = _pulse.GetDefaultSinkAsync().GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(defaultSink))
                    _pulse.MoveSinkInputsToDefaultAsync(nullSink, defaultSink).GetAwaiter().GetResult();
            }

            if (loopModule >= 0)
                _pulse.UnloadModuleAsync(loopModule).GetAwaiter().GetResult();
            if (nullModule >= 0)
                _pulse.UnloadModuleAsync(nullModule).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
        }

        leftover.Clear();
    }

    /// <summary>
    /// Returns the module index only when the loaded module's arguments contain our sink name.
    /// When the server reports no modules at all (ownership cannot be checked), the previous
    /// behaviour is kept so an older server still gets its leftover modules unloaded.
    /// </summary>
    private static int VerifyOwnModule(IReadOnlyList<(int Index, string Arguments)>? loadedModules, int moduleIndex, string? nullSink)
    {
        if (moduleIndex < 0)
            return -1;
        if (string.IsNullOrWhiteSpace(nullSink))
            return -1;
        if (loadedModules is null)
            return moduleIndex;
        foreach (var (index, arguments) in loadedModules)
        {
            if (index == moduleIndex)
                return arguments.Contains(nullSink, StringComparison.Ordinal) ? moduleIndex : -1;
        }
        return -1;
    }

    public async Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        bool wasDefault = string.IsNullOrWhiteSpace(deviceId);
        string? selected = deviceId;
        if (wasDefault)
        {
            selected = await _pulse.GetDefaultSourceAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(selected) || selected.EndsWith(".monitor", StringComparison.Ordinal))
            {
                IReadOnlyList<PulseSink> available = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
                selected = available.FirstOrDefault()?.Name;
            }
        }

        if (string.IsNullOrWhiteSpace(selected))
            throw new CaptureUnavailableException("No microphone (PulseAudio source) is available.");
        string device = selected;
        IReadOnlyList<PulseSink> sources = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
        PulseSink? info = sources.FirstOrDefault(s => s.Name == device);
        if (wasDefault && info is null)
            throw new CaptureUnavailableException("The default microphone is not available.");
        string displayName = info?.Description ?? device;
        string originalDevice = device;
        var initial = new ParecDeviceChoice(true, originalDevice, displayName, "No microphone is available.");
        return new ResilientParecSource(_parecPath, device, $"Microphone ({displayName})", RecordingSourceKind.Microphone, initial, async ct =>
        {
            var serverInfo = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
            if (!serverInfo.Available)
                return new ParecDeviceChoice(false, null, null, string.Empty);
            IReadOnlyList<PulseSink> current = await _pulse.ListMicrophoneSourcesAsync(ct).ConfigureAwait(false);
            if (current.Count == 0)
                return new ParecDeviceChoice(true, null, null, "No microphone is available. Recording continues with silence until one is connected.");
            PulseSink? chosen = current.FirstOrDefault(s => s.Name == originalDevice);
            if (chosen is null)
            {
                string? defaultSource = serverInfo.DefaultSource;
                if (!string.IsNullOrWhiteSpace(defaultSource) && !defaultSource.EndsWith(".monitor", StringComparison.Ordinal))
                    chosen = current.FirstOrDefault(s => s.Name == defaultSource);
                chosen ??= current[0];
            }
            string chosenName = string.IsNullOrWhiteSpace(chosen.Description) ? chosen.Name : chosen.Description;
            return new ParecDeviceChoice(true, chosen.Name, chosenName, "No microphone is available. Recording continues with silence until one is connected.");
        });
    }

    private async Task<(string Name, string Description)> ResolveDefaultSinkAsync(CancellationToken cancellationToken)
    {
        string? defaultSink = await _pulse.GetDefaultSinkAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(cancellationToken).ConfigureAwait(false);
        if (sinks.Count == 0)
            throw new CaptureUnavailableException("No audio output device (sink) is available. Connect an output device and try again.");
        PulseSink? sink = sinks.FirstOrDefault(s => s.Name == defaultSink) ?? sinks[0];
        return (sink.Name, string.IsNullOrWhiteSpace(sink.Description) ? sink.Name : sink.Description);
    }

    private void EnsureSupported()
    {
        if (!IsSupported)
            throw new CaptureUnavailableException(Availability.Reason ?? "Audio capture is unavailable.");
    }

    private static string DecodeAppId(string appId)
    {
        const string prefix = "pulse:";
        return appId.StartsWith(prefix, StringComparison.Ordinal) ? Uri.UnescapeDataString(appId[prefix.Length..]) : appId;
    }

    public void Dispose()
    {
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        lock (_subscribeGate)
        {
            _appsChanged = null;
            _devicesChanged = null;
            _deviceSignature = null;
            _deviceWorkerRunning = false;
            StopSubscriberLocked();
        }
    }
}

/// <summary>
/// Isolates one application by moving its streams to a private null sink and recording that sink's monitor.
/// A loopback module keeps playing the app's audio through the original output so the user still hears it.
/// </summary>
public sealed class LinuxApplicationSource : IAudioSource
{
    private readonly PulseClient _pulse;
    private readonly string _parecPath;
    private readonly string _appKey;
    private readonly string _displayName;
    private readonly CaptureModuleState _moduleState;
    private readonly HashSet<int> _knownPids = [];
    private readonly object _gate = new();
    private ParecAudioSource? _parec;
    private string? _nullSinkName;
    private string? _originalSinkName;
    private int _nullSinkModule = -1;
    private int _loopbackModule = -1;
    private bool _running;

    public LinuxApplicationSource(PulseClient pulse, string parecPath, string appKey, string displayName, CaptureModuleState? moduleState = null)
    {
        _pulse = pulse;
        _parecPath = parecPath;
        _appKey = appKey;
        _displayName = displayName;
        _moduleState = moduleState ?? new CaptureModuleState();
    }

    public string Id => "pulse:" + Uri.EscapeDataString(_appKey);
    public string DisplayName => $"Application: {_displayName}";
    public RecordingSourceKind Kind => RecordingSourceKind.Application;
    public AudioStreamFormat Format => new(48_000, 2);
    public bool IsRunning => _running;
    public event Action<SourceFault>? Faulted;

    public void Start(IAudioSink sink)
    {
        lock (_gate)
        {
            if (_running)
                return;
        }

        try
        {
            StartCoreAsync(sink).GetAwaiter().GetResult();
        }
        catch (CaptureUnavailableException)
        {
            CleanupAsync().GetAwaiter().GetResult();
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            CleanupAsync().GetAwaiter().GetResult();
            throw new CaptureUnavailableException("Single-app capture could not be prepared: " + ex.Message, ex);
        }
    }

    private async Task StartCoreAsync(IAudioSink sink)
    {
        IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync().ConfigureAwait(false);
        if (sinks.Count == 0)
            throw new CaptureUnavailableException("No audio output device (sink) is available.");
        string? defaultSink = await _pulse.GetDefaultSinkAsync().ConfigureAwait(false);
        string fallbackSink = sinks.FirstOrDefault(s => s.Name == defaultSink)?.Name ?? sinks[0].Name;
        IReadOnlyList<PulseSinkInput> matches = (await _pulse.ListSinkInputsAsync().ConfigureAwait(false)).Where(i => i.AppKey == _appKey).ToList();
        if (matches.Count == 0)
            throw new CaptureUnavailableException($"'{_appKey}' is not playing audio right now.");
        string originalSink = sinks.FirstOrDefault(s => s.Index == matches[0].Sink)?.Name ?? fallbackSink;
        lock (_gate)
        {
            foreach (PulseSinkInput match in matches)
            {
                if (match.ProcessId is int pid)
                    _knownPids.Add(pid);
            }
        }

        string nullSink = "sar_capture_" + Guid.NewGuid().ToString("N")[..12];
        int nullModule = await _pulse.LoadModuleAsync("module-null-sink",
            $"sink_name={nullSink} rate=48000 channels=2 sink_properties=device.description=SAR-Capture").ConfigureAwait(false);
        _moduleState.Update(nullSink, originalSink, nullModule, -1);
        int loopbackModule = -1;
        try
        {
            loopbackModule = await _pulse.LoadModuleAsync("module-loopback",
                $"source={nullSink}.monitor sink={originalSink} latency_msec=20 source_name={nullSink}_loop").ConfigureAwait(false);
            _moduleState.Update(nullSink, originalSink, nullModule, loopbackModule);

            int moved = 0;
            foreach (PulseSinkInput input in matches)
            {
                if (await _pulse.MoveSinkInputAsync(input.Index, nullSink).ConfigureAwait(false))
                    moved++;
            }

            if (moved == 0)
                throw new CaptureUnavailableException($"The streams of '{_appKey}' could not be moved for single-app capture. The app may have exited.");

            lock (_gate)
            {
                _nullSinkName = nullSink;
                _originalSinkName = originalSink;
                _nullSinkModule = nullModule;
                _loopbackModule = loopbackModule;
                _running = true;
            }

            var parec = new ParecAudioSource(_parecPath, nullSink + ".monitor", RecordingSourceKind.Application, Id, DisplayName, async ct =>
            {
                IReadOnlyList<PulseSinkInput> current = await _pulse.ListSinkInputsAsync(ct).ConfigureAwait(false);
                List<PulseSinkInput> matches = current.Where(i => i.AppKey == _appKey).ToList();
                bool pidAlive;
                string? nullSink;
                lock (_gate)
                {
                    foreach (PulseSinkInput match in matches)
                    {
                        if (match.ProcessId is int pid)
                            _knownPids.Add(pid);
                    }

                    pidAlive = ProcessLiveness.AnyAlive(_knownPids);
                    nullSink = _nullSinkName;
                }

                if (matches.Count > 0 || pidAlive)
                {
                    if (matches.Count > 0 && nullSink is not null)
                    {
                        IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(ct).ConfigureAwait(false);
                        PulseSink? privateSink = sinks.FirstOrDefault(s => s.Name == nullSink);
                        if (privateSink is not null)
                        {
                            foreach (PulseSinkInput match in matches)
                            {
                                if (match.Sink != privateSink.Index)
                                    await _pulse.MoveSinkInputAsync(match.Index, nullSink, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    return null;
                }
                return $"'{_appKey}' exited. The recording was stopped cleanly and the file was kept.";
            });
            parec.Faulted += fault => Faulted?.Invoke(fault);
            lock (_gate)
                _parec = parec;
            parec.Start(sink);
        }
        catch
        {
            if (loopbackModule >= 0)
            {
                await _pulse.MoveSinkInputsToDefaultAsync(nullSink, originalSink).ConfigureAwait(false);
                await _pulse.UnloadModuleAsync(loopbackModule).ConfigureAwait(false);
            }

            await _pulse.UnloadModuleAsync(nullModule).ConfigureAwait(false);
            _moduleState.Clear();
            lock (_gate)
            {
                _nullSinkName = null;
                _originalSinkName = null;
                _nullSinkModule = -1;
                _loopbackModule = -1;
                _running = false;
            }

            throw;
        }
    }

    public void Stop()
    {
        ParecAudioSource? parec;
        lock (_gate)
        {
            if (!_running && _parec is null)
                return;
            _running = false;
            parec = _parec;
            _parec = null;
        }

        try { parec?.Stop(); } catch { }
        CleanupAsync().GetAwaiter().GetResult();
    }

    private async Task CleanupAsync()
    {
        string? nullSink, originalSink;
        int nullModule, loopModule;
        lock (_gate)
        {
            nullSink = _nullSinkName;
            originalSink = _originalSinkName;
            nullModule = _nullSinkModule;
            loopModule = _loopbackModule;
            _nullSinkName = null;
            _originalSinkName = null;
            _nullSinkModule = -1;
            _loopbackModule = -1;
            _running = false;
        }

        if (nullSink is not null)
        {
            try
            {
                if (originalSink is not null)
                    await _pulse.MoveSinkInputsToDefaultAsync(nullSink, originalSink, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
            {
            }
        }

        if (loopModule >= 0)
            await _pulse.UnloadModuleAsync(loopModule, CancellationToken.None).ConfigureAwait(false);
        if (nullModule >= 0)
            await _pulse.UnloadModuleAsync(nullModule, CancellationToken.None).ConfigureAwait(false);
        if (nullModule >= 0 || loopModule >= 0 || nullSink is not null)
            _moduleState.Clear();
    }

    public void Dispose()
    {
        Stop();
    }
}
