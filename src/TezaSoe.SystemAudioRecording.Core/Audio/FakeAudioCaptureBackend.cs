using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

public sealed record FakeBackendOptions(
    int SampleRate = 48_000,
    int Channels = 2,
    int BlockFrames = 480,
    int IntervalMilliseconds = 10,
    double SystemToneHz = 440,
    double ApplicationAToneHz = 440,
    double ApplicationBToneHz = 1000,
    double MicrophoneToneHz = 220,
    double Amplitude = 0.3,
    double? AmplitudeCeiling = null,
    Func<RecordingSourceKind, long, double>? AmplitudeAtFrame = null,
    bool Silent = false,
    bool Paced = true,
    double ClockSkew = 1.0,
    int SystemPrebufferMilliseconds = 0,
    int ApplicationPrebufferMilliseconds = 0,
    int MicrophonePrebufferMilliseconds = 0,
    int InitialDelayMilliseconds = 0,
    int? SystemInitialDelayMilliseconds = null,
    int? MicrophoneInitialDelayMilliseconds = null,
    int SystemStartBlocksMilliseconds = 0,
    int MicrophoneStartBlocksMilliseconds = 0,
    int SystemFirstDeliveryDelayMilliseconds = 0,
    int PulseIntervalMilliseconds = 0,
    int PulseMilliseconds = 5,
    bool? SystemSilent = null,
    bool? MicrophoneSilent = null,
    bool? MicrophoneIsBuiltIn = null,
    Action<RecordingSourceKind>? OnStartEntered = null,
    System.Collections.Concurrent.ConcurrentQueue<RecordingSourceKind>? StartOrder = null,
    bool RetryRefusedWrites = false);

/// <summary>Deterministic tone generator used by automated tests; it is never selected by the desktop app.</summary>
public sealed class FakeAudioCaptureBackend : IAudioCaptureBackend, IAppChangeNotifier, IDeviceChangeNotifier
{
    private readonly FakeBackendOptions _options;
    private readonly FakePulseClock _pulseClock = new();

    public FakeAudioCaptureBackend(FakeBackendOptions? options = null) => _options = options ?? new FakeBackendOptions();

    public event Action? AppsChanged;
    public event Action? DevicesChanged;

    public void RaiseAppsChanged() => AppsChanged?.Invoke();
    public void RaiseDevicesChanged() => DevicesChanged?.Invoke();

    public IReadOnlyList<AudioAppInfo>? AppsOverride { get; set; }
    public IReadOnlyList<AudioDeviceInfo>? MicrophonesOverride { get; set; }

    public string Name => "Fake audio backend";
    public BackendAvailability Availability => new(true, null);
    public bool SystemAvailable { get; set; } = true;
    public bool ApplicationAvailable { get; set; } = true;
    public string? ApplicationUnavailableReason { get; set; }
    public Exception? NextCreateFailure { get; set; }
    public RecordingSourceKind? NextCreateFailureForKind { get; set; }
    public List<FakeAudioSource> CreatedSources { get; } = [];

    public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AudioAppInfo> apps = AppsOverride
            ?? (ApplicationAvailable
                ? [new AudioAppInfo("fake-a", "Fake Player A", "fake-player-a", 101, true), new AudioAppInfo("fake-b", "Fake Player B", "fake-player-b", 102, true)]
                : []);
        return Task.FromResult(apps);
    }

    public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AudioDeviceInfo> devices = MicrophonesOverride
            ?? [new AudioDeviceInfo("fake-mic", "Fake Microphone", true, _options.MicrophoneIsBuiltIn)];
        return Task.FromResult(devices);
    }

    public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (!SystemAvailable)
            throw new CaptureUnavailableException("System audio capture is unavailable in this fake backend.");
        ThrowIfConfigured(RecordingSourceKind.System);
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.System, "system", _options.SystemToneHz));
    }

    public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (!ApplicationAvailable)
            throw new CaptureUnavailableException(ApplicationUnavailableReason ?? "Single-app capture is unavailable in this fake backend.");
        ThrowIfConfigured(RecordingSourceKind.Application);
        double tone = appId.Equals("fake-b", StringComparison.OrdinalIgnoreCase) ? _options.ApplicationBToneHz : _options.ApplicationAToneHz;
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.Application, appId, tone));
    }

    public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured(RecordingSourceKind.Microphone);
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.Microphone, "microphone", _options.MicrophoneToneHz));
    }

    private FakeAudioSource CreateSource(RecordingSourceKind kind, string id, double tone)
    {
        var source = new FakeAudioSource(kind, id, tone, _options, _pulseClock);
        CreatedSources.Add(source);
        return source;
    }

    private void ThrowIfConfigured(RecordingSourceKind kind)
    {
        if (NextCreateFailure is not null
            && (NextCreateFailureForKind is null || NextCreateFailureForKind == kind))
        {
            Exception failure = NextCreateFailure;
            NextCreateFailure = null;
            NextCreateFailureForKind = null;
            throw failure;
        }
    }
}

internal sealed class FakePulseClock
{
    private long _epochTicks;

    public long EpochTicks => Interlocked.Read(ref _epochTicks);

    public long StartIfNeeded()
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _epochTicks, now, 0);
        return EpochTicks;
    }
}

public sealed class FakeAudioSource : IAudioSource
{
    private readonly double _toneHz;
    private readonly FakeBackendOptions _options;
    private readonly FakePulseClock _pulseClock;
    private readonly object _gate = new();
    private long StartEnteredTicks;
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private double _phase;
    private volatile int _sampleRate;
    private volatile int _channels;
    private volatile string _displayName;
    private long _pauseUntilTicks;
    private int _pendingRecreateFailures;
    private int _recreateBackoffMs = 20;
    private string? _pendingFallbackName;
    private bool? _pendingFallbackBuiltIn;
    private bool _hasPendingFallbackBuiltIn;
    private int _fallbackGapMs;
    private bool? _isBuiltInDevice;

    internal FakeAudioSource(RecordingSourceKind kind, string id, double toneHz, FakeBackendOptions options, FakePulseClock pulseClock)
    {
        Kind = kind;
        Id = id;
        _pulseClock = pulseClock;
        _sampleRate = options.SampleRate;
        _channels = options.Channels;
        bool silent = kind switch
        {
            RecordingSourceKind.System => options.SystemSilent ?? options.Silent,
            RecordingSourceKind.Microphone => options.MicrophoneSilent ?? options.Silent,
            _ => options.Silent,
        };
        _toneHz = silent ? 0 : toneHz;
        _options = options;
        _isBuiltInDevice = kind == RecordingSourceKind.Microphone ? options.MicrophoneIsBuiltIn : null;
        _displayName = kind switch
        {
            RecordingSourceKind.System => "System output (fake)",
            RecordingSourceKind.Application => id + " (fake)",
            _ => "Microphone (fake)",
        };
    }

    public string Id { get; }
    public string DisplayName => _displayName;
    public RecordingSourceKind Kind { get; }
    // Lock-free so status publishing never waits on a blocked Start that holds _gate.
    public bool? IsBuiltInDevice
    {
        get => _isBuiltInDevice;
        set => _isBuiltInDevice = value;
    }
    public string? CurrentDeviceName => _displayName;
    public AudioStreamFormat Format => new(_sampleRate, _channels);
    public int ActiveSampleRate => _sampleRate;
    public int ActiveChannels => _channels;
    public bool IsRunning { get; private set; }
    public int StopCount { get; private set; }
    public int DisposeCount { get; private set; }
    public event Action<SourceFault>? Faulted;

    public void Start(IAudioSink sink)
    {
        lock (_gate)
        {
            if (IsRunning)
                return;
            StartEnteredTicks = Stopwatch.GetTimestamp();
            _options.StartOrder?.Enqueue(Kind);
            _options.OnStartEntered?.Invoke(Kind);
            // Models the macOS process tap, whose AudioDeviceStart blocks until audio flows.
            int startBlockMs = Kind switch
            {
                RecordingSourceKind.System => _options.SystemStartBlocksMilliseconds,
                RecordingSourceKind.Microphone => _options.MicrophoneStartBlocksMilliseconds,
                _ => 0,
            };
            if (startBlockMs > 0)
                Thread.Sleep(startBlockMs);
            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            IsRunning = true;
            _loop = Task.Factory.StartNew(() => Produce(sink, cancellation.Token, startBlockMs), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    public void Stop()
    {
        Task? loop;
        lock (_gate)
        {
            StopCount++;
            if (!IsRunning)
                return;
            IsRunning = false;
            _cancellation?.Cancel();
            loop = _loop;
            _cancellation = null;
            _loop = null;
        }

        try
        {
            loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _cancellation?.Dispose();
    }

    /// <summary>Stopwatch timestamp when this source actually began delivering audio (after a blocked Start returned).</summary>
    public long DeliveryStartedTicks { get; private set; }

    /// <summary>Extra wall-clock milliseconds between the blocked Start's scheduled end and actual delivery.</summary>
    public double DeliveryDelayMilliseconds { get; private set; }
    public long GeneratedFrames { get; private set; }
    public long TotalGeneratedFrames { get; private set; }

    public void SimulateFault(FaultKind kind, string message, bool terminal, bool isRecovery = false) =>
        Faulted?.Invoke(new SourceFault(kind, message, terminal, null, isRecovery));

    /// <summary>Models a tap that disappears and returns: no blocks for the given time, then timestamps continue.</summary>
    public void SimulateDisappear(int milliseconds)
    {
        long until = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * milliseconds / 1000.0);
        Interlocked.Exchange(ref _pauseUntilTicks, until);
    }

    /// <summary>Models a tap recreate that fails a number of times with a short backoff before it succeeds.</summary>
    public void SimulateRecreateFailures(int failures, int backoffMilliseconds = 20)
    {
        _recreateBackoffMs = backoffMilliseconds;
        Interlocked.Exchange(ref _pendingRecreateFailures, failures);
    }

    /// <summary>Changes the source format mid-recording; timestamps stay on the same clock.</summary>
    public void SwitchSampleRate(int sampleRate) => _sampleRate = sampleRate;

    public void SwitchChannels(int channels) => _channels = channels;

    /// <summary>Models a microphone fallback to another input device.</summary>
    public void SimulateMicrophoneFallback(string newMicrophoneName, int gapMilliseconds = 0, bool? isBuiltIn = null)
    {
        _fallbackGapMs = gapMilliseconds;
        _pendingFallbackName = newMicrophoneName;
        _pendingFallbackBuiltIn = isBuiltIn;
        _hasPendingFallbackBuiltIn = isBuiltIn.HasValue;
    }

    private void Produce(IAudioSink sink, CancellationToken cancellationToken, int startBlockMs = 0)
    {
        int frames = _options.BlockFrames;
        const int MaxChannels = 8;
        int maxRateFrames = (int)Math.Ceiling(frames * 96_000.0 / _options.SampleRate);
        var buffer = new float[maxRateFrames * MaxChannels];
        long firstFrame = 0;
        double captureSeconds = 0;
        double frequency = _toneHz;
        int firstDeliveryDelayMs = Kind == RecordingSourceKind.System ? _options.SystemFirstDeliveryDelayMilliseconds : 0;
        if (firstDeliveryDelayMs > 0 && cancellationToken.WaitHandle.WaitOne(firstDeliveryDelayMs))
            return;
        long pulseEpochTicks = _pulseClock.StartIfNeeded();
        long startTicks = Stopwatch.GetTimestamp();
        DeliveryStartedTicks = startTicks;
        double elapsedSinceStartMs = (startTicks - StartEnteredTicks) * 1000.0 / Stopwatch.Frequency;
        DeliveryDelayMilliseconds = Math.Max(0, elapsedSinceStartMs - startBlockMs);
        long intervalTicks = (long)(Stopwatch.Frequency * _options.IntervalMilliseconds / 1000.0);
        long nextTick = startTicks;
        double prebufferMs = PrebufferMillisecondsFor(Kind);
        long prebufferTicks = (long)(Stopwatch.Frequency * prebufferMs / 1000.0);
        long captureStartTicks = startTicks - prebufferTicks;
        bool usePulse = _options.PulseIntervalMilliseconds > 0;
        int initialDelayMs = Kind switch
        {
            RecordingSourceKind.System => _options.SystemInitialDelayMilliseconds ?? _options.InitialDelayMilliseconds,
            RecordingSourceKind.Microphone => _options.MicrophoneInitialDelayMilliseconds ?? _options.InitialDelayMilliseconds,
            _ => _options.InitialDelayMilliseconds,
        };

        try
        {
            if (startBlockMs > 0)
            {
                // Audio began flowing while Start was blocked; the first block carries that capture time.
                firstFrame = (long)Math.Round(startBlockMs / 1000.0 * _options.SampleRate * _options.ClockSkew);
                captureSeconds = startBlockMs / 1000.0 / _options.ClockSkew;
                captureStartTicks = startTicks - (long)(Stopwatch.Frequency * startBlockMs / 1000.0);
            }
            else if (initialDelayMs > 0)
            {
                firstFrame = (long)Math.Round(initialDelayMs / 1000.0 * _options.SampleRate * _options.ClockSkew);
                captureSeconds = initialDelayMs / 1000.0 / _options.ClockSkew;
                long delayTicks = startTicks + (long)(Stopwatch.Frequency * initialDelayMs / 1000.0) - Stopwatch.GetTimestamp();
                if (delayTicks > 0)
                    cancellationToken.WaitHandle.WaitOne((int)(delayTicks * 1000 / Stopwatch.Frequency));
                nextTick = Stopwatch.GetTimestamp();
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                if (HandleOutage(cancellationToken, ref firstFrame, ref captureSeconds, ref nextTick))
                    break;

                int sampleRate = _sampleRate;
                int channels = _channels;
                int rateFrames = (int)Math.Round(frames * (sampleRate / (double)_options.SampleRate));
                double epochOffsetMs = (captureStartTicks - pulseEpochTicks) * 1000.0 / Stopwatch.Frequency;
                for (int i = 0; i < rateFrames; i++)
                {
                    double elapsed = epochOffsetMs + (captureSeconds + i / (sampleRate * _options.ClockSkew)) * 1000.0 - 500.0;
                    bool pulseActive = !usePulse ||
                        (elapsed >= 0 && elapsed % _options.PulseIntervalMilliseconds < _options.PulseMilliseconds);
                    double amplitude = _options.AmplitudeAtFrame is null
                        ? _options.Amplitude
                        : _options.AmplitudeAtFrame(Kind, firstFrame + i);
                    float sample = frequency <= 0 || !pulseActive ? 0 : (float)(Math.Sin(_phase) * Math.Clamp(amplitude, 0.0, _options.AmplitudeCeiling ?? 1.0));
                    _phase += 2 * Math.PI * frequency / sampleRate;
                    if (_phase > 2 * Math.PI)
                        _phase -= 2 * Math.PI;
                    for (int c = 0; c < channels; c++)
                        buffer[i * channels + c] = sample;
                }

                long timestamp = captureStartTicks + (long)(captureSeconds * Stopwatch.Frequency);
                bool accepted = sink.Write(buffer.AsSpan(0, rateFrames * channels), firstFrame, timestamp, sampleRate, channels);
                while (!accepted && _options.RetryRefusedWrites)
                {
                    if (cancellationToken.WaitHandle.WaitOne(1))
                        return;
                    accepted = sink.Write(buffer.AsSpan(0, rateFrames * channels), firstFrame, timestamp, sampleRate, channels);
                }
                firstFrame += rateFrames;
                GeneratedFrames = firstFrame;
                TotalGeneratedFrames += rateFrames;
                captureSeconds += rateFrames / (sampleRate * _options.ClockSkew);

                if (_options.Paced)
                {
                    nextTick += intervalTicks;
                    long delayTicks = nextTick - Stopwatch.GetTimestamp();
                    if (delayTicks > 0)
                    {
                        int milliseconds = (int)Math.Max(1, delayTicks * 1000 / Stopwatch.Frequency);
                        cancellationToken.WaitHandle.WaitOne(milliseconds);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Faulted?.Invoke(new SourceFault(FaultKind.Other, ex.Message, true, ex));
        }
    }

    private bool HandleOutage(CancellationToken cancellationToken, ref long firstFrame, ref double captureSeconds, ref long nextTick)
    {
        int failures = Interlocked.Exchange(ref _pendingRecreateFailures, 0);
        if (failures > 0)
        {
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < failures; i++)
            {
                Faulted?.Invoke(new SourceFault(
                    FaultKind.DeviceChanged,
                    $"System audio tap recreate attempt {i + 1} failed (fake); retrying while the recording continues.",
                    false));
                if (cancellationToken.WaitHandle.WaitOne(_recreateBackoffMs))
                    return true;
            }
            AdvanceSkipped(ref firstFrame, ref captureSeconds, (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
            nextTick = Stopwatch.GetTimestamp();
        }

        string? fallback = Interlocked.Exchange(ref _pendingFallbackName, null);
        if (fallback is not null)
        {
            _displayName = fallback;
            if (_hasPendingFallbackBuiltIn)
            {
                IsBuiltInDevice = _pendingFallbackBuiltIn;
                _hasPendingFallbackBuiltIn = false;
            }
            Faulted?.Invoke(new SourceFault(
                FaultKind.DeviceChanged,
                $"The selected microphone is no longer available. Recording continues with \"{fallback}\".",
                false,
                IsRecovery: true));
            if (_fallbackGapMs > 0)
            {
                long started = Stopwatch.GetTimestamp();
                if (cancellationToken.WaitHandle.WaitOne(_fallbackGapMs))
                    return true;
                AdvanceSkipped(ref firstFrame, ref captureSeconds, (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
                nextTick = Stopwatch.GetTimestamp();
            }
        }

        long pauseUntil = Interlocked.Read(ref _pauseUntilTicks);
        long now = Stopwatch.GetTimestamp();
        if (now < pauseUntil)
        {
            long remainingMs = (long)((pauseUntil - now) * 1000.0 / Stopwatch.Frequency);
            if (remainingMs > 0 && cancellationToken.WaitHandle.WaitOne((int)remainingMs))
                return true;
            AdvanceSkipped(ref firstFrame, ref captureSeconds, (Stopwatch.GetTimestamp() - now) * 1000.0 / Stopwatch.Frequency);
            nextTick = Stopwatch.GetTimestamp();
        }

        return false;
    }

    private void AdvanceSkipped(ref long firstFrame, ref double captureSeconds, double milliseconds)
    {
        firstFrame += (long)Math.Round(milliseconds / 1000.0 * _sampleRate * _options.ClockSkew);
        captureSeconds += milliseconds / 1000.0 / _options.ClockSkew;
    }

    private double PrebufferMillisecondsFor(RecordingSourceKind kind) => kind switch
    {
        RecordingSourceKind.System => _options.SystemPrebufferMilliseconds,
        RecordingSourceKind.Application => _options.ApplicationPrebufferMilliseconds,
        RecordingSourceKind.Microphone => _options.MicrophonePrebufferMilliseconds,
        _ => 0,
    };

    public void Dispose()
    {
        DisposeCount++;
        Stop();
    }
}
