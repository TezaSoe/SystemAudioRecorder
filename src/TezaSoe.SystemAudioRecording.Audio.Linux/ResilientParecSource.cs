using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

internal sealed record ParecDeviceChoice(
    bool ServerAvailable,
    string? Device,
    string? DeviceName,
    string NoDeviceMessage,
    bool QueryFailed = false);

/// <summary>
/// Captures one PulseAudio source/monitor with parec and reopens it when the device changes, disappears or
/// parec exits. Timestamps come from the monotonic clock so gaps become silence on the recording clock and
/// frame numbers never move backwards.
/// </summary>
internal sealed class ResilientParecSource : IAudioSource
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int ChunkFrames = 960;
    private const int PollIntervalMs = 2_000;
    private const int ServerTimeoutSeconds = 10;
    private const int InitialRetryDelayMs = 250;
    private const int MaxRetryDelayMs = 5_000;
    private const int EventCheckIntervalMs = 1_000;

    private readonly string _parecPath;
    private readonly string _id;
    private readonly string _displayName;
    private readonly RecordingSourceKind _kind;
    private readonly bool _isMicrophone;
    private readonly Func<CancellationToken, Task<ParecDeviceChoice>> _resolver;
    private readonly ParecDeviceChoice _initialChoice;
    private readonly DeviceChangeSignal? _deviceSignal;
    private readonly Func<IDisposable>? _keepSubscriber;
    private readonly object _stateGate = new();
    private readonly object _writeGate = new();
    private readonly float[] _silence = new float[ChunkFrames * Channels];
    private readonly byte[] _readBuffer = new byte[ChunkFrames * Channels * 2];
    private readonly CaptureTimestamp _timestamps = new();

    private CancellationTokenSource? _cancellation;
    private Task? _supervisor;
    private Process? _process;
    private ProcessRun? _currentRun;
    private CancellationTokenSource? _processCancellation;
    private Task? _reader;
    private IAudioSink? _sink;
    private IDisposable? _subscriptionLease;
    private volatile bool _running;
    private string? _currentDevice;
    private string? _currentDeviceName;
    private bool _lostReported;
    private bool _recoveryNeeded;
    private long _serverDownSinceTicks;
    private long _nextPollTicks;
    private long _retryAfterTicks;
    private long _lastEventCheckTicks;
    private long _signalSeenVersion;
    private int _retryDelayMs = InitialRetryDelayMs;
    private bool _hadProcess;
    private long _lastAudioTicks;
    private long _nextFrame;

    public ResilientParecSource(
        string parecPath,
        string id,
        string displayName,
        RecordingSourceKind kind,
        ParecDeviceChoice initialChoice,
        Func<CancellationToken, Task<ParecDeviceChoice>> resolver,
        DeviceChangeSignal? deviceSignal = null,
        Func<IDisposable>? keepSubscriber = null)
    {
        _parecPath = parecPath;
        _id = id;
        _displayName = displayName;
        _kind = kind;
        _isMicrophone = kind == RecordingSourceKind.Microphone;
        _initialChoice = initialChoice;
        _resolver = resolver;
        _deviceSignal = deviceSignal;
        _keepSubscriber = keepSubscriber;
    }

    public string Id => _id;
    public string DisplayName => _displayName;
    public RecordingSourceKind Kind => _kind;
    public AudioStreamFormat Format => new(SampleRate, Channels);
    public bool IsRunning => _running;
    public string? CurrentDeviceName => _isMicrophone ? Volatile.Read(ref _currentDeviceName) : null;
    public event Action<SourceFault>? Faulted;

    public void Start(IAudioSink sink)
    {
        lock (_stateGate)
        {
            if (_running)
                return;
        }

        ParecDeviceChoice choice = ResolveForStart();
        CancellationTokenSource cancellation;
        lock (_stateGate)
        {
            if (_running)
                return;
            if (string.IsNullOrWhiteSpace(choice.Device))
                throw new CaptureUnavailableException(choice.NoDeviceMessage);
            cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _sink = sink;
            _running = true;
            _currentDevice = choice.Device;
            _currentDeviceName = choice.DeviceName;
            _lostReported = false;
            _recoveryNeeded = false;
            _nextFrame = 0;
            _serverDownSinceTicks = 0;
            _retryAfterTicks = 0;
            _lastEventCheckTicks = 0;
            _signalSeenVersion = _deviceSignal?.Version ?? 0;
            _retryDelayMs = InitialRetryDelayMs;
            _hadProcess = false;
            _lastAudioTicks = Stopwatch.GetTimestamp();
            _nextPollTicks = _lastAudioTicks + PollIntervalMs * Stopwatch.Frequency / 1000;
            _timestamps.Reset();
            _subscriptionLease = _keepSubscriber?.Invoke();
        }

        try
        {
            StartProcess(choice.Device!, cancellation.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            lock (_stateGate)
            {
                _running = false;
                _cancellation = null;
                _sink = null;
                ReleaseLeaseLocked();
            }
            cancellation.Dispose();
            throw new CaptureUnavailableException($"Could not start parec ({_parecPath}): {ex.Message}. Install pulseaudio-utils.", ex);
        }

        lock (_stateGate)
            _supervisor = Task.Run(() => SupervisorLoopAsync(cancellation.Token), CancellationToken.None);
    }

    /// <summary>
    /// Resolve the device that is current right now (not the one from the first Start), so that Resume
    /// after Pause opens the device the user is actually using.
    /// </summary>
    private ParecDeviceChoice ResolveForStart()
    {
        ParecDeviceChoice choice;
        try
        {
            choice = _resolver(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            return _initialChoice;
        }

        if (choice.QueryFailed || !choice.ServerAvailable)
            return _initialChoice;
        return choice;
    }

    public void Stop()
    {
        CancellationTokenSource? cancellation;
        Task? supervisor;
        lock (_stateGate)
        {
            if (!_running && _cancellation is null)
                return;
            _running = false;
            cancellation = _cancellation;
            _cancellation = null;
            supervisor = _supervisor;
            _supervisor = null;
        }

        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        StopProcessAndWait();
        if (supervisor is not null && Task.CurrentId != supervisor.Id)
        {
            try { supervisor.Wait(TimeSpan.FromMilliseconds(700)); } catch (AggregateException) { }
        }
        StopProcessAndWait();
        cancellation?.Dispose();
        lock (_stateGate)
        {
            _sink = null;
            _currentDevice = null;
            _currentDeviceName = null;
            _currentRun = null;
            _hadProcess = false;
            ReleaseLeaseLocked();
        }
    }

    private void ReleaseLeaseLocked()
    {
        IDisposable? lease = _subscriptionLease;
        _subscriptionLease = null;
        try { lease?.Dispose(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    private async Task SupervisorLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                long now = Stopwatch.GetTimestamp();
                Process? process = CurrentProcess();
                bool alive = IsAlive(process);

                if (!alive && _hadProcess && _retryAfterTicks == 0)
                {
                    // The last process ended without the supervisor stopping it: wait before restarting,
                    // with a growing delay while the device keeps failing.
                    int delayMs = Volatile.Read(ref _retryDelayMs);
                    _retryAfterTicks = now + delayMs * Stopwatch.Frequency / 1000;
                    Volatile.Write(ref _retryDelayMs, Math.Min(delayMs * 2, MaxRetryDelayMs));
                }

                long wakeAt = _nextPollTicks;
                if (!alive && _retryAfterTicks > 0)
                    wakeAt = _retryAfterTicks;

                long signalVersion = _deviceSignal?.Version ?? _signalSeenVersion;
                bool signalPending = _deviceSignal is not null && signalVersion != _signalSeenVersion;
                long cooldownEnd = _lastEventCheckTicks + EventCheckIntervalMs * Stopwatch.Frequency / 1000;
                bool eventCheckDueNow = signalPending && now >= cooldownEnd;
                if (eventCheckDueNow)
                    wakeAt = now;
                else if (signalPending && cooldownEnd < wakeAt)
                    wakeAt = cooldownEnd;

                long waitTicks = wakeAt - now;
                int waitMs = waitTicks <= 0 ? 0 : (int)Math.Min(int.MaxValue, (waitTicks * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
                bool waitForSignal = _deviceSignal is not null && (!signalPending || eventCheckDueNow);

                await WaitForWakeAsync(waitMs, alive ? process : null, waitForSignal, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;

                now = Stopwatch.GetTimestamp();
                if (!IsAlive(CurrentProcess()) && _hadProcess && _retryAfterTicks == 0)
                {
                    // Woken because the running process ended on its own: wait before restarting,
                    // with a growing delay while the device keeps failing.
                    int delayMs = Volatile.Read(ref _retryDelayMs);
                    _retryAfterTicks = now + delayMs * Stopwatch.Frequency / 1000;
                    Volatile.Write(ref _retryDelayMs, Math.Min(delayMs * 2, MaxRetryDelayMs));
                    continue;
                }

                signalVersion = _deviceSignal?.Version ?? _signalSeenVersion;
                signalPending = _deviceSignal is not null && signalVersion != _signalSeenVersion;
                cooldownEnd = _lastEventCheckTicks + EventCheckIntervalMs * Stopwatch.Frequency / 1000;
                bool eventCheckDue = signalPending && now >= cooldownEnd;

                if (_retryAfterTicks > 0)
                {
                    if (now < _retryAfterTicks && !eventCheckDue)
                        continue;
                    _retryAfterTicks = 0;
                }

                if (eventCheckDue)
                {
                    _signalSeenVersion = signalVersion;
                    _lastEventCheckTicks = now;
                }

                _nextPollTicks = now + PollIntervalMs * Stopwatch.Frequency / 1000;

                ParecDeviceChoice choice;
                try
                {
                    choice = await _resolver(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    choice = new ParecDeviceChoice(false, null, null, string.Empty, QueryFailed: true);
                }

                // A failed query is not "no device": change nothing and let a running capture go on.
                if (choice.QueryFailed)
                    continue;

                if (!choice.ServerAvailable)
                {
                    now = Stopwatch.GetTimestamp();
                    if (_serverDownSinceTicks == 0)
                        _serverDownSinceTicks = now;
                    bool serverSilentLong = now - _serverDownSinceTicks >= ServerTimeoutSeconds * Stopwatch.Frequency;
                    bool noAudioLong = now - Volatile.Read(ref _lastAudioTicks) >= ServerTimeoutSeconds * Stopwatch.Frequency;
                    if (serverSilentLong && noAudioLong)
                    {
                        if (_running)
                            RaiseFault(new SourceFault(
                                FaultKind.Other,
                                "The sound server stopped responding. Recording stopped cleanly and the file was kept.",
                                IsTerminal: true));
                        return;
                    }

                    if (IsProcessAlive())
                        continue;

                    StopProcessAndWait();
                    ReportLost(_isMicrophone
                        ? "Microphone capture is reconnecting. The recording continues."
                        : "System audio capture is reconnecting. The recording continues.");
                    continue;
                }

                _serverDownSinceTicks = 0;

                string? activeDevice;
                bool processRunning;
                lock (_stateGate)
                {
                    activeDevice = _currentDevice;
                    processRunning = _process is { HasExited: false };
                }

                if (processRunning && activeDevice == choice.Device)
                {
                    if (choice.DeviceName is not null && _isMicrophone && _currentDeviceName != choice.DeviceName)
                        Volatile.Write(ref _currentDeviceName, choice.DeviceName);
                    continue;
                }

                if (processRunning)
                    StopProcessAndWait();

                if (choice.Device is null)
                {
                    string message = string.IsNullOrWhiteSpace(choice.NoDeviceMessage)
                        ? (_isMicrophone
                            ? "No microphone is available. Recording continues with silence until one is connected."
                            : "No audio output device is available. Recording continues with silence until one is connected.")
                        : choice.NoDeviceMessage;
                    ReportLost(message);
                    WriteChunk(_silence, ChunkFrames);
                    lock (_stateGate)
                    {
                        _currentDevice = null;
                        _currentRun = null;
                        _hadProcess = false;
                        _retryAfterTicks = 0;
                        if (_isMicrophone)
                            Volatile.Write(ref _currentDeviceName, null);
                    }
                    continue;
                }

                bool deviceChanging = activeDevice is not null && activeDevice != choice.Device;
                if (deviceChanging)
                {
                    ReportLost(_isMicrophone
                        ? "The microphone in use was changed or removed. Reconnecting microphone capture; the recording continues."
                        : "The output device changed or was removed. Reconnecting system audio capture; the recording continues.");
                }
                else if (!processRunning)
                {
                    ReportLost(_isMicrophone
                        ? "Microphone capture is reconnecting. The recording continues."
                        : "System audio capture is reconnecting. The recording continues.");
                }

                string name = choice.DeviceName ?? choice.Device;
                string? recovery = Volatile.Read(ref _recoveryNeeded)
                    ? (_isMicrophone
                        ? $"Microphone capture resumed on \"{name}\". The recording continues."
                        : $"System audio capture resumed on \"{name}\". The recording continues.")
                    : null;
                try
                {
                    StartProcess(choice.Device, token, recovery);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
                {
                    if (_running)
                        RaiseFault(new SourceFault(
                            FaultKind.Other,
                            $"Could not restart parec ({_parecPath}): {ex.Message}. Recording stopped cleanly and the file was kept.",
                            IsTerminal: true, ex));
                    return;
                }

                lock (_stateGate)
                {
                    _currentDevice = choice.Device;
                    if (_isMicrophone)
                        Volatile.Write(ref _currentDeviceName, name);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (_running)
                RaiseFault(new SourceFault(FaultKind.Other, "Audio capture from the sound server failed: " + ex.Message, true, ex));
        }
    }

    private async Task WaitForWakeAsync(int delayMs, Process? process, bool waitForSignal, CancellationToken token)
    {
        Task delay = Task.Delay(delayMs, token);
        Task signal = waitForSignal && _deviceSignal is not null
            ? _deviceSignal.WaitAsync(_signalSeenVersion)
            : Task.Delay(Timeout.Infinite, token);
        Task exit = process is not null ? process.WaitForExitAsync(token) : Task.Delay(Timeout.Infinite, token);
        await Task.WhenAny(delay, signal, exit).ConfigureAwait(false);
    }

    private Process? CurrentProcess()
    {
        lock (_stateGate)
            return _process;
    }

    private static bool IsAlive(Process? process)
    {
        if (process is null)
            return false;
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private void ReportLost(string message)
    {
        if (_lostReported || !_running)
            return;
        _lostReported = true;
        Volatile.Write(ref _recoveryNeeded, true);
        RaiseFault(new SourceFault(FaultKind.DeviceChanged, message, IsTerminal: false));
    }

    private sealed class ProcessRun
    {
        public ProcessRun(string? recoveryMessage)
        {
            RecoveryMessage = recoveryMessage;
        }

        public string? RecoveryMessage { get; }
        public int FirstChunk;
    }

    private void StartProcess(string device, CancellationToken token, string? recoveryMessage = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _parecPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[]
                 {
                     $"--device={device}", "--format=s16le", $"--rate={SampleRate}", $"--channels={Channels}",
                     "--raw", "--latency-msec=20", "--client-name=SystemAudioRecording",
                 })
            startInfo.ArgumentList.Add(argument);

        lock (_writeGate)
            _timestamps.MarkDiscontinuity();
        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("parec could not be started.");
        var run = new ProcessRun(recoveryMessage);
        CancellationTokenSource processCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task reader = Task.Factory.StartNew(
            () => ReadLoop(process, run, processCancellation.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        lock (_stateGate)
        {
            if (!_running || token.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { process.WaitForExit(300); } catch (InvalidOperationException) { }
                process.Dispose();
                processCancellation.Dispose();
                return;
            }
            _process = process;
            _currentRun = run;
            _processCancellation = processCancellation;
            _reader = reader;
            _hadProcess = true;
        }
        _ = Task.Run(async () =>
        {
            try { await process.StandardError.ReadToEndAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
    }

    private void ReadLoop(Process process, ProcessRun run, CancellationToken token)
    {
        int bytesPerChunk = ChunkFrames * Channels * 2;
        var samples = new float[ChunkFrames * Channels];
        try
        {
            Stream output = process.StandardOutput.BaseStream;
            while (!token.IsCancellationRequested)
            {
                int filled = 0;
                while (filled < bytesPerChunk)
                {
                    int read = output.Read(_readBuffer, filled, bytesPerChunk - filled);
                    if (read <= 0)
                        break;
                    filled += read;
                }
                if (filled < bytesPerChunk)
                    break;
                if (token.IsCancellationRequested)
                    break;

                int frames = filled / (Channels * 2);
                for (int i = 0; i < frames * Channels; i++)
                {
                    short value = (short)(_readBuffer[i * 2] | (_readBuffer[i * 2 + 1] << 8));
                    samples[i] = value / 32768f;
                }
                WriteChunk(samples, frames);
                Volatile.Write(ref _lastAudioTicks, Stopwatch.GetTimestamp());
                if (Interlocked.Exchange(ref run.FirstChunk, 1) == 0)
                    OnFirstAudio(process, run);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void OnFirstAudio(Process process, ProcessRun run)
    {
        Process? current;
        lock (_stateGate)
            current = _process;
        if (!ReferenceEquals(current, process))
            return;

        Volatile.Write(ref _retryDelayMs, InitialRetryDelayMs);
        _lostReported = false;
        Volatile.Write(ref _recoveryNeeded, false);
        if (run.RecoveryMessage is not null)
        {
            RaiseFault(new SourceFault(
                FaultKind.DeviceChanged,
                run.RecoveryMessage,
                IsTerminal: false, Exception: null, IsRecovery: true));
        }
    }

    private void WriteChunk(float[] samples, int frames)
    {
        IAudioSink? sink;
        lock (_stateGate)
            sink = _sink;
        if (sink is null)
            return;

        lock (_writeGate)
        {
            long timestamp = _timestamps.NextTimestamp(frames, SampleRate);
            sink.Write(samples.AsSpan(0, frames * Channels), _nextFrame, timestamp, SampleRate, Channels);
            _nextFrame += frames;
        }
    }

    private void StopProcessAndWait()
    {
        Process? process;
        CancellationTokenSource? cancellation;
        Task? reader;
        lock (_stateGate)
        {
            process = _process;
            cancellation = _processCancellation;
            reader = _reader;
            _process = null;
            _currentRun = null;
            _processCancellation = null;
            _reader = null;
        }
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { process.WaitForExit(500); } catch (InvalidOperationException) { }
        }
        if (reader is not null && Task.CurrentId != reader.Id)
        {
            try { reader.Wait(500); } catch (AggregateException) { }
        }
        try { process?.Dispose(); } catch (InvalidOperationException) { }
        cancellation?.Dispose();
    }

    private bool IsProcessAlive()
    {
        lock (_stateGate)
        {
            try { return _process is { HasExited: false }; }
            catch (InvalidOperationException) { return false; }
        }
    }

    private void RaiseFault(SourceFault fault)
    {
        try { Faulted?.Invoke(fault); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }
}
