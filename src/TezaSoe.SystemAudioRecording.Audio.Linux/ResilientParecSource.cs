using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

internal sealed record ParecDeviceChoice(
    bool ServerAvailable,
    string? Device,
    string? DeviceName,
    string NoDeviceMessage);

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
    private const int PollIntervalMs = 250;
    private const int ServerTimeoutSeconds = 10;
    private const double TimestampSmoothingAlpha = 0.25;
    private const double DiscontinuitySeconds = 0.1;
    private const double RateDeadband = 0.2;
    private const double SustainedDeviationSeconds = 0.1;

    private readonly string _parecPath;
    private readonly string _id;
    private readonly string _displayName;
    private readonly RecordingSourceKind _kind;
    private readonly bool _isMicrophone;
    private readonly Func<CancellationToken, Task<ParecDeviceChoice>> _resolver;
    private readonly ParecDeviceChoice _initialChoice;
    private readonly object _stateGate = new();
    private readonly object _writeGate = new();
    private readonly float[] _silence = new float[ChunkFrames * Channels];
    private readonly byte[] _readBuffer = new byte[ChunkFrames * Channels * 2];

    private CancellationTokenSource? _cancellation;
    private Task? _supervisor;
    private Process? _process;
    private CancellationTokenSource? _processCancellation;
    private Task? _reader;
    private IAudioSink? _sink;
    private volatile bool _running;
    private string? _currentDevice;
    private string? _currentDeviceName;
    private bool _lostReported;
    private long _serverDownSinceTicks;
    private long _nextFrame;
    private long _lastArrivalTicks;
    private long _lastTimestampTicks;
    private long _smoothedDeltaTicks;
    private int _outsideRateCount;
    private bool _hasArrival;
    private bool _restartGap;

    public ResilientParecSource(
        string parecPath,
        string id,
        string displayName,
        RecordingSourceKind kind,
        ParecDeviceChoice initialChoice,
        Func<CancellationToken, Task<ParecDeviceChoice>> resolver)
    {
        _parecPath = parecPath;
        _id = id;
        _displayName = displayName;
        _kind = kind;
        _isMicrophone = kind == RecordingSourceKind.Microphone;
        _initialChoice = initialChoice;
        _resolver = resolver;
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
        CancellationTokenSource cancellation;
        lock (_stateGate)
        {
            if (_running)
                return;
            if (string.IsNullOrWhiteSpace(_initialChoice.Device))
                throw new CaptureUnavailableException(_initialChoice.NoDeviceMessage);
            cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _sink = sink;
            _running = true;
            _currentDevice = _initialChoice.Device;
            _currentDeviceName = _initialChoice.DeviceName;
            _lostReported = false;
            _nextFrame = 0;
            _lastArrivalTicks = 0;
            _lastTimestampTicks = 0;
            _smoothedDeltaTicks = 0;
            _outsideRateCount = 0;
            _hasArrival = false;
            _serverDownSinceTicks = 0;
        }

        try
        {
            StartProcess(_initialChoice.Device!, cancellation.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            lock (_stateGate)
            {
                _running = false;
                _cancellation = null;
                _sink = null;
            }
            cancellation.Dispose();
            throw new CaptureUnavailableException($"Could not start parec ({_parecPath}): {ex.Message}. Install pulseaudio-utils.", ex);
        }

        lock (_stateGate)
            _supervisor = Task.Run(() => SupervisorLoopAsync(cancellation.Token), CancellationToken.None);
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
        }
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
                await Task.Delay(PollIntervalMs, token).ConfigureAwait(false);

                ParecDeviceChoice? choice = null;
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
                    choice = new ParecDeviceChoice(false, null, null, string.Empty);
                }

                if (choice is null)
                    continue;

                if (!choice.ServerAvailable)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (_serverDownSinceTicks == 0)
                        _serverDownSinceTicks = now;
                    else if ((now - _serverDownSinceTicks) >= ServerTimeoutSeconds * Stopwatch.Frequency)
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
                }
                else
                {
                    _serverDownSinceTicks = 0;
                }

                string? activeDevice;
                bool processAlive;
                lock (_stateGate)
                {
                    activeDevice = _currentDevice;
                    processAlive = _process is { HasExited: false };
                }

                if (processAlive && activeDevice == choice.Device)
                {
                    if (choice.DeviceName is not null && _isMicrophone && _currentDeviceName != choice.DeviceName)
                        Volatile.Write(ref _currentDeviceName, choice.DeviceName);
                    continue;
                }

                if (processAlive)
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
                        _currentDevice = null;
                    continue;
                }

                if (activeDevice is not null && activeDevice != choice.Device)
                {
                    ReportLost(_isMicrophone
                        ? "The microphone in use was changed or removed. Reconnecting microphone capture; the recording continues."
                        : "The output device changed or was removed. Reconnecting system audio capture; the recording continues.");
                }
                else if (!processAlive)
                {
                    ReportLost(_isMicrophone
                        ? "Microphone capture is reconnecting. The recording continues."
                        : "System audio capture is reconnecting. The recording continues.");
                }

                bool hadOutage = _lostReported;
                try
                {
                    StartProcess(choice.Device, token);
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
                        Volatile.Write(ref _currentDeviceName, choice.DeviceName ?? choice.Device);
                }
                if (hadOutage || activeDevice != choice.Device)
                {
                    _lostReported = false;
                    string name = choice.DeviceName ?? choice.Device;
                    RaiseFault(new SourceFault(
                        FaultKind.DeviceChanged,
                        _isMicrophone
                            ? $"Microphone capture resumed on \"{name}\". The recording continues."
                            : $"System audio capture resumed on \"{name}\". The recording continues.",
                        IsTerminal: false, Exception: null, IsRecovery: true));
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

    private void ReportLost(string message)
    {
        if (_lostReported || !_running)
            return;
        _lostReported = true;
        RaiseFault(new SourceFault(FaultKind.DeviceChanged, message, IsTerminal: false));
    }

    private void StartProcess(string device, CancellationToken token)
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
            _restartGap = true;
        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("parec could not be started.");
        CancellationTokenSource processCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task reader = Task.Factory.StartNew(
            () => ReadLoop(process, processCancellation.Token),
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
            _processCancellation = processCancellation;
            _reader = reader;
        }
        _ = Task.Run(async () =>
        {
            try { await process.StandardError.ReadToEndAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
    }

    private void ReadLoop(Process process, CancellationToken token)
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
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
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
            long timestamp = NextTimestamp(frames);
            sink.Write(samples.AsSpan(0, frames * Channels), _nextFrame, timestamp, SampleRate, Channels);
            _nextFrame += frames;
        }
    }

    private long NextTimestamp(int frames)
    {
        long arrival = Stopwatch.GetTimestamp();
        long nominalDelta = (long)Math.Round(frames * (double)Stopwatch.Frequency / SampleRate);
        if (!_hasArrival)
        {
            _lastArrivalTicks = arrival;
            _lastTimestampTicks = arrival;
            _smoothedDeltaTicks = 0;
            _hasArrival = true;
            _restartGap = false;
            return arrival;
        }

        long rawDelta = arrival - _lastArrivalTicks;
        long advance;
        long gapThreshold = Math.Max((long)(DiscontinuitySeconds * Stopwatch.Frequency), nominalDelta * 3);
        if (_restartGap || rawDelta > gapThreshold)
        {
            advance = rawDelta;
            _smoothedDeltaTicks = 0;
            _outsideRateCount = 0;
            _restartGap = false;
        }
        else
        {
            _smoothedDeltaTicks = _smoothedDeltaTicks <= 0
                ? rawDelta
                : _smoothedDeltaTicks + (long)((rawDelta - _smoothedDeltaTicks) * TimestampSmoothingAlpha);
            long low = (long)(nominalDelta * (1.0 - RateDeadband));
            long high = (long)(nominalDelta * (1.0 + RateDeadband));
            if (_smoothedDeltaTicks < low || _smoothedDeltaTicks > high)
                _outsideRateCount++;
            else
                _outsideRateCount = 0;
            int sustainedChunks = Math.Max(2,
                (int)Math.Ceiling(SustainedDeviationSeconds * Stopwatch.Frequency / Math.Max(1, nominalDelta)));
            advance = _outsideRateCount >= sustainedChunks ? _smoothedDeltaTicks : nominalDelta;
        }

        if (advance < nominalDelta)
            advance = nominalDelta;

        long timestamp = _lastTimestampTicks + advance;
        _lastArrivalTicks = arrival;
        _lastTimestampTicks = timestamp;
        return timestamp;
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
