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
    private readonly DeviceChangeSignal _deviceSignal = new();
    private readonly string _pactlPath;
    private System.Diagnostics.Process? _subscriber;
    private Action? _appsChanged;
    private Action? _devicesChanged;
    private int _pending;
    private string? _deviceSignature;
    private int _deviceEventVersion;
    private long _lastDeviceEventTicks;
    private long _deviceEventWindowStartTicks;
    private int _deviceWorkerRunning;
    private int _deviceWorkerSeq;
    private bool _baselinePending;
    private int _baselineStartVersion;
    private int _subscriberLeases;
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
            bool startBaseline = false;
            lock (_subscribeGate)
            {
                _devicesChanged += value;
                // The first snapshot is taken in the background: adding the handler must not wait for
                // pactl (the app does this on the UI thread and a hanging sound server would freeze it).
                if (_deviceSignature is null && !_baselinePending)
                {
                    _baselinePending = true;
                    _baselineStartVersion = _deviceEventVersion;
                    startBaseline = true;
                }
                EnsureSubscriberLocked();
            }
            if (startBaseline)
                ScheduleDeviceCheck(countAsDeviceEvent: false);
        }
        remove
        {
            lock (_subscribeGate)
            {
                _devicesChanged -= value;
                if (_devicesChanged is null)
                {
                    _deviceSignature = null;
                    _baselinePending = false;
                }
                StopSubscriberIfIdleLocked();
            }
        }
    }

    private void EnsureSubscriberLocked()
    {
        if (_subscriber is not null || !IsSupported || (_appsChanged is null && _devicesChanged is null && _subscriberLeases == 0))
            return;
        StartPactlSubscriberLocked();
    }

    private void StopSubscriberIfIdleLocked()
    {
        if (_appsChanged is not null || _devicesChanged is not null || _subscriberLeases > 0)
            return;
        StopSubscriberLocked();
    }

    /// <summary>Keeps the shared pactl subscribe process alive while a capture needs device notifications.</summary>
    internal IDisposable AcquireSubscriberLease()
    {
        lock (_subscribeGate)
        {
            _subscriberLeases++;
            EnsureSubscriberLocked();
        }
        return new SubscriberLease(this);
    }

    private void ReleaseSubscriberLease()
    {
        lock (_subscribeGate)
        {
            if (_subscriberLeases > 0)
                _subscriberLeases--;
            StopSubscriberIfIdleLocked();
        }
    }

    private sealed class SubscriberLease(LinuxAudioCaptureBackend backend) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                backend.ReleaseSubscriberLease();
        }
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
            // A change that happened while the subscriber was down produces no event: look once now.
            if (_devicesChanged is not null)
                ScheduleDeviceCheck(countAsDeviceEvent: false);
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
                {
                    // A 'change' on an existing sink or source is a volume, mute, state or port change.
                    // It cannot change which device has to be captured, so only a server event, a
                    // sink/source appearing or disappearing, or a card event wakes the capture
                    // supervisors. ScheduleDeviceCheck still sees every event because a port change is
                    // reported as a sink 'change' and DevicesChanged reports the active port.
                    if (line.Contains(" on server ", StringComparison.Ordinal)
                        || line.Contains(" on card ", StringComparison.Ordinal)
                        || ((line.Contains("'new'", StringComparison.Ordinal) || line.Contains("'remove'", StringComparison.Ordinal))
                            && (line.Contains(" on sink #", StringComparison.Ordinal) || line.Contains(" on source #", StringComparison.Ordinal))))
                    {
                        _deviceSignal.Pulse();
                    }
                    ScheduleDeviceCheck();
                }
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
        if (_appsChanged is null && _devicesChanged is null && _subscriberLeases == 0)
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
                if (_subscriber is null && (_appsChanged is not null || _devicesChanged is not null || _subscriberLeases > 0))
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

    private void ScheduleDeviceCheck(bool countAsDeviceEvent = true)
    {
        int workerId = 0;
        lock (_subscribeGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (countAsDeviceEvent)
            {
                _deviceEventVersion++;
                if (_deviceEventWindowStartTicks == 0)
                    _deviceEventWindowStartTicks = now;
                _lastDeviceEventTicks = now;
            }
            else
            {
                // A re-check that is not a device event: run as soon as the worker can.
                _deviceEventWindowStartTicks = 0;
                _lastDeviceEventTicks = now - (long)(0.3 * Stopwatch.Frequency);
            }
            if (_deviceWorkerRunning == 0)
                workerId = _deviceWorkerRunning = ++_deviceWorkerSeq;
        }
        if (workerId != 0)
            _ = Task.Run(() => DeviceCheckLoopAsync(workerId));
    }

    private async Task DeviceCheckLoopAsync(int workerId)
    {
        int lastVersion = 0;
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                int version;
                while (true)
                {
                    await Task.Delay(100, _disposeCts.Token).ConfigureAwait(false);
                    bool runCheck;
                    lock (_subscribeGate)
                    {
                        version = _deviceEventVersion;
                        long now = Stopwatch.GetTimestamp();
                        long quiet = now - _lastDeviceEventTicks;
                        long window = _deviceEventWindowStartTicks == 0 ? 0 : now - _deviceEventWindowStartTicks;
                        // A quiet 300 ms debounces bursts; a stream of events that never goes quiet is
                        // still checked after about 2 seconds instead of being delayed forever.
                        runCheck = quiet * 1000 >= 300L * Stopwatch.Frequency
                            || (window > 0 && window >= 2L * Stopwatch.Frequency);
                        if (runCheck)
                            _deviceEventWindowStartTicks = 0;
                    }
                    if (runCheck)
                        break;
                }
                lastVersion = version;

                bool devicesHandlerExists;
                lock (_subscribeGate)
                    devicesHandlerExists = _devicesChanged is not null;
                if (!devicesHandlerExists)
                    return;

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
                bool repeat;
                lock (_subscribeGate)
                {
                    if (!_disposeCts.IsCancellationRequested && signature is not null)
                    {
                        if (_deviceSignature is null)
                        {
                            _baselinePending = false;
                            if (_deviceEventVersion != _baselineStartVersion)
                            {
                                // A device event arrived while the first snapshot was being taken: the
                                // snapshot may already contain the new state, so report the change once.
                                _baselineStartVersion = _deviceEventVersion;
                                _deviceSignature = signature;
                                handler = _devicesChanged;
                            }
                            else
                            {
                                _deviceSignature = signature;
                            }
                        }
                        else if (signature != _deviceSignature)
                        {
                            _deviceSignature = signature;
                            handler = _devicesChanged;
                        }
                    }
                    repeat = _deviceEventVersion != version;
                    if (repeat && _deviceEventWindowStartTicks == 0)
                        _deviceEventWindowStartTicks = Stopwatch.GetTimestamp();
                    if (handler is null && !repeat)
                    {
                        _deviceWorkerRunning = 0;
                        return;
                    }
                }
                if (handler is not null)
                {
                    try { handler(); } catch { }
                }
                if (repeat)
                    continue;
                lock (_subscribeGate)
                {
                    // An event that arrived while the handler ran must not be lost: keep looping.
                    if (_deviceEventVersion != version && !_disposeCts.IsCancellationRequested)
                        continue;
                    _deviceWorkerRunning = 0;
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Never leave the worker marked as running: the next event starts a fresh one.
        }
        finally
        {
            int nextWorkerId = 0;
            lock (_subscribeGate)
            {
                if (_deviceWorkerRunning == workerId)
                {
                    _deviceWorkerRunning = 0;
                    if (!_disposeCts.IsCancellationRequested && _devicesChanged is not null && _deviceEventVersion != lastVersion)
                        nextWorkerId = _deviceWorkerRunning = ++_deviceWorkerSeq;
                }
            }
            if (nextWorkerId != 0)
                _ = Task.Run(() => DeviceCheckLoopAsync(nextWorkerId));
        }
    }

    private async Task<string?> CaptureDeviceSignatureAsync()
    {
        try
        {
            var info = await _pulse.GetInfoAsync(_disposeCts.Token).ConfigureAwait(false);
            if (!info.Available)
                return null;
            IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(_disposeCts.Token).ConfigureAwait(false);
            IReadOnlyList<PulseSink>? microphones = await _pulse.ListMicrophoneSourcesAsync(_disposeCts.Token).ConfigureAwait(false);
            if (sinks is null || microphones is null)
                return null;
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
        IReadOnlyList<PulseSinkInput>? inputs = await _pulse.ListSinkInputsAsync(cancellationToken).ConfigureAwait(false);
        if (inputs is null)
            return [];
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
        IReadOnlyList<PulseSink>? sources = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
        if (sources is null)
            return [];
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
        // Steady state costs one pactl call per check (info); the sink list is only needed when the
        // default sink name changed or the description is still unknown.
        string? cachedSinkName = sinkName;
        string? cachedSinkDescription = description;
        return new ResilientParecSource(_parecPath, "system", displayName, RecordingSourceKind.System, initial, async ct =>
        {
            var info = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
            if (!info.Available)
                return new ParecDeviceChoice(false, null, null, string.Empty);
            string? selected = string.IsNullOrWhiteSpace(info.DefaultSink) ? null : info.DefaultSink;
            if (selected is null || selected != cachedSinkName || cachedSinkDescription is null)
            {
                IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(ct).ConfigureAwait(false);
                if (sinks is null)
                    return new ParecDeviceChoice(false, null, null, string.Empty, QueryFailed: true);
                if (sinks.Count == 0)
                    return new ParecDeviceChoice(true, null, null, "No audio output device is available. Recording continues with silence until one is connected.");
                PulseSink sink = (selected is null ? null : sinks.FirstOrDefault(s => s.Name == selected)) ?? sinks[0];
                cachedSinkName = sink.Name;
                cachedSinkDescription = string.IsNullOrWhiteSpace(sink.Description) ? sink.Name : sink.Description;
            }
            return new ParecDeviceChoice(true, cachedSinkName + ".monitor", cachedSinkDescription, "No audio output device is available.");
        }, _deviceSignal, AcquireSubscriberLease);
    }

    public async Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        string appKey = DecodeAppId(appId);
        IReadOnlyList<PulseSinkInput>? inputs = await _pulse.ListSinkInputsAsync(cancellationToken).ConfigureAwait(false);
        if (inputs is null)
            throw new CaptureUnavailableException("Could not read the audio streams from the sound server.");
        List<PulseSinkInput> matches = inputs.Where(i => i.AppKey == appKey).ToList();
        if (matches.Count == 0)
            throw new CaptureUnavailableException($"'{appKey}' is not playing audio right now. Start playback in the app, refresh the list, and try again.");
        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(cancellationToken).ConfigureAwait(false);
        if (sinks is null)
            throw new CaptureUnavailableException("Could not read the audio output devices from the sound server.");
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
                IReadOnlyList<PulseSink>? available = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
                if (available is null)
                    throw new CaptureUnavailableException("Could not read the microphone list from the sound server.");
                selected = available.FirstOrDefault()?.Name;
            }
        }

        if (string.IsNullOrWhiteSpace(selected))
            throw new CaptureUnavailableException("No microphone (PulseAudio source) is available.");
        string device = selected;
        IReadOnlyList<PulseSink>? sources = await _pulse.ListMicrophoneSourcesAsync(cancellationToken).ConfigureAwait(false);
        if (sources is null)
            throw new CaptureUnavailableException("Could not read the microphone list from the sound server.");
        PulseSink? info = sources.FirstOrDefault(s => s.Name == device);
        if (wasDefault && info is null)
            throw new CaptureUnavailableException("The default microphone is not available.");
        string displayName = info?.Description ?? device;
        string originalDevice = device;
        var initial = new ParecDeviceChoice(true, originalDevice, displayName, "No microphone is available.");
        return new ResilientParecSource(_parecPath, device, $"Microphone ({displayName})", RecordingSourceKind.Microphone, initial, async ct =>
        {
            // Steady state costs one pactl call per check: the source list. The default source is only
            // needed when the original device is gone.
            IReadOnlyList<PulseSink>? current = await _pulse.ListMicrophoneSourcesAsync(ct).ConfigureAwait(false);
            if (current is null)
            {
                var probe = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
                if (!probe.Available)
                    return new ParecDeviceChoice(false, null, null, string.Empty);
                return new ParecDeviceChoice(false, null, null, string.Empty, QueryFailed: true);
            }
            if (current.Count == 0)
            {
                var probe = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
                if (!probe.Available)
                    return new ParecDeviceChoice(false, null, null, string.Empty);
                return new ParecDeviceChoice(true, null, null, "No microphone is available. Recording continues with silence until one is connected.");
            }
            PulseSink? chosen = current.FirstOrDefault(s => s.Name == originalDevice);
            if (chosen is null)
            {
                var serverInfo = await _pulse.GetInfoAsync(ct).ConfigureAwait(false);
                if (!serverInfo.Available)
                    return new ParecDeviceChoice(false, null, null, string.Empty);
                string? defaultSource = serverInfo.DefaultSource;
                if (!string.IsNullOrWhiteSpace(defaultSource) && !defaultSource.EndsWith(".monitor", StringComparison.Ordinal))
                    chosen = current.FirstOrDefault(s => s.Name == defaultSource);
                chosen ??= current[0];
            }
            string chosenName = string.IsNullOrWhiteSpace(chosen.Description) ? chosen.Name : chosen.Description;
            return new ParecDeviceChoice(true, chosen.Name, chosenName, "No microphone is available. Recording continues with silence until one is connected.");
        }, _deviceSignal, AcquireSubscriberLease);
    }

    private async Task<(string Name, string Description)> ResolveDefaultSinkAsync(CancellationToken cancellationToken)
    {
        string? defaultSink = await _pulse.GetDefaultSinkAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(cancellationToken).ConfigureAwait(false);
        if (sinks is null)
            throw new CaptureUnavailableException("Could not read the audio output devices from the sound server.");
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
            _deviceWorkerRunning = 0;
            _subscriberLeases = 0;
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
        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync().ConfigureAwait(false);
        if (sinks is null)
            throw new CaptureUnavailableException("Could not read the audio output devices from the sound server.");
        if (sinks.Count == 0)
            throw new CaptureUnavailableException("No audio output device (sink) is available.");
        string? defaultSink = await _pulse.GetDefaultSinkAsync().ConfigureAwait(false);
        string fallbackSink = sinks.FirstOrDefault(s => s.Name == defaultSink)?.Name ?? sinks[0].Name;
        IReadOnlyList<PulseSinkInput>? currentInputs = await _pulse.ListSinkInputsAsync().ConfigureAwait(false);
        if (currentInputs is null)
            throw new CaptureUnavailableException("Could not read the audio streams from the sound server.");
        IReadOnlyList<PulseSinkInput> matches = currentInputs.Where(i => i.AppKey == _appKey).ToList();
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
                $"source={nullSink}.monitor sink={originalSink} latency_msec=20").ConfigureAwait(false);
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
                IReadOnlyList<PulseSinkInput>? current = await _pulse.ListSinkInputsAsync(ct).ConfigureAwait(false);
                if (current is null)
                    return null;
                List<PulseSinkInput> matches = current.Where(i => i.AppKey == _appKey).ToList();
                bool pidAlive;
                string? nullSink;
                int loopModule;
                lock (_gate)
                {
                    foreach (PulseSinkInput match in matches)
                    {
                        if (match.ProcessId is int pid)
                            _knownPids.Add(pid);
                    }

                    pidAlive = ProcessLiveness.AnyAlive(_knownPids);
                    nullSink = _nullSinkName;
                    loopModule = _loopbackModule;
                }

                if (matches.Count > 0 || pidAlive)
                {
                    if (nullSink is not null)
                    {
                        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(ct).ConfigureAwait(false);
                        if (sinks is not null)
                        {
                            PulseSink? privateSink = sinks.FirstOrDefault(s => s.Name == nullSink);
                            if (matches.Count > 0 && privateSink is not null)
                            {
                                foreach (PulseSinkInput match in matches)
                                {
                                    if (match.Sink != privateSink.Index)
                                        await _pulse.MoveSinkInputAsync(match.Index, nullSink, ct).ConfigureAwait(false);
                                }
                            }

                            // Keep the loopback (what the user hears) on the current default sink: it was
                            // loaded on the sink that was default at the start, which may have changed or
                            // disappeared (e.g. a headset was connected or unplugged).
                            if (loopModule >= 0)
                            {
                                PulseSinkInput? loopback = current.FirstOrDefault(i => i.OwnerModule == loopModule);
                                if (loopback is not null)
                                {
                                    string? defaultName = await _pulse.GetDefaultSinkAsync(ct).ConfigureAwait(false);
                                    PulseSink? target = string.IsNullOrWhiteSpace(defaultName)
                                        ? null
                                        : sinks.FirstOrDefault(s => s.Name == defaultName);
                                    if (target is null && !sinks.Any(s => s.Index == loopback.Sink))
                                        target = sinks.FirstOrDefault(s => s.Name != nullSink);
                                    if (target is not null && target.Name != nullSink && target.Index != loopback.Sink)
                                        await _pulse.MoveSinkInputAsync(loopback.Index, target.Name, ct).ConfigureAwait(false);
                                }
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
                string? restoreSink = await ResolveRestoreSinkAsync(originalSink, CancellationToken.None).ConfigureAwait(false) ?? originalSink;
                await _pulse.MoveSinkInputsToDefaultAsync(nullSink, restoreSink).ConfigureAwait(false);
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
                string? restoreSink = originalSink is null
                    ? null
                    : await ResolveRestoreSinkAsync(originalSink, CancellationToken.None).ConfigureAwait(false) ?? originalSink;
                if (restoreSink is not null)
                    await _pulse.MoveSinkInputsToDefaultAsync(nullSink, restoreSink, CancellationToken.None).ConfigureAwait(false);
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

    /// <summary>The original sink while it still exists; otherwise the current default sink.</summary>
    private async Task<string?> ResolveRestoreSinkAsync(string? originalSink, CancellationToken ct)
    {
        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(ct).ConfigureAwait(false);
        if (sinks is null)
            return originalSink;
        if (originalSink is not null && sinks.Any(s => s.Name == originalSink))
            return originalSink;
        string? defaultName = await _pulse.GetDefaultSinkAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(defaultName) && sinks.Any(s => s.Name == defaultName))
            return defaultName;
        return sinks.FirstOrDefault()?.Name ?? originalSink;
    }

    public void Dispose()
    {
        Stop();
    }
}
