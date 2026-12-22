using System.Diagnostics;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Core.Audio;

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
    Action<RecordingSourceKind>? OnStartEntered = null,
    System.Collections.Concurrent.ConcurrentQueue<RecordingSourceKind>? StartOrder = null);

/// <summary>Deterministic tone generator used by automated tests; it is never selected by the desktop app.</summary>
public sealed class FakeAudioCaptureBackend : IAudioCaptureBackend, IAppChangeNotifier
{
    private readonly FakeBackendOptions _options;
    private readonly FakePulseClock _pulseClock = new();

    public FakeAudioCaptureBackend(FakeBackendOptions? options = null) => _options = options ?? new FakeBackendOptions();

    public event Action? AppsChanged;

    public void RaiseAppsChanged() => AppsChanged?.Invoke();

    public IReadOnlyList<AudioAppInfo>? AppsOverride { get; set; }

    public string Name => "Fake audio backend";
    public BackendAvailability Availability => new(true, null);
    public bool SystemAvailable { get; set; } = true;
    public bool ApplicationAvailable { get; set; } = true;
    public string? ApplicationUnavailableReason { get; set; }
    public Exception? NextCreateFailure { get; set; }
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
        IReadOnlyList<AudioDeviceInfo> devices = [new AudioDeviceInfo("fake-mic", "Fake Microphone", true)];
        return Task.FromResult(devices);
    }

    public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (!SystemAvailable)
            throw new CaptureUnavailableException("System audio capture is unavailable in this fake backend.");
        ThrowIfConfigured();
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.System, "system", _options.SystemToneHz));
    }

    public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (!ApplicationAvailable)
            throw new CaptureUnavailableException(ApplicationUnavailableReason ?? "Single-app capture is unavailable in this fake backend.");
        ThrowIfConfigured();
        double tone = appId.Equals("fake-b", StringComparison.OrdinalIgnoreCase) ? _options.ApplicationBToneHz : _options.ApplicationAToneHz;
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.Application, appId, tone));
    }

    public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        return Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.Microphone, "microphone", _options.MicrophoneToneHz));
    }

    private FakeAudioSource CreateSource(RecordingSourceKind kind, string id, double tone)
    {
        var source = new FakeAudioSource(kind, id, tone, _options, _pulseClock);
        CreatedSources.Add(source);
        return source;
    }

    private void ThrowIfConfigured()
    {
        if (NextCreateFailure is not null)
        {
            Exception failure = NextCreateFailure;
            NextCreateFailure = null;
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

    internal FakeAudioSource(RecordingSourceKind kind, string id, double toneHz, FakeBackendOptions options, FakePulseClock pulseClock)
    {
        Kind = kind;
        Id = id;
        _pulseClock = pulseClock;
        bool silent = kind switch
        {
            RecordingSourceKind.System => options.SystemSilent ?? options.Silent,
            RecordingSourceKind.Microphone => options.MicrophoneSilent ?? options.Silent,
            _ => options.Silent,
        };
        _toneHz = silent ? 0 : toneHz;
        _options = options;
        DisplayName = kind switch
        {
            RecordingSourceKind.System => "System output (fake)",
            RecordingSourceKind.Application => id + " (fake)",
            _ => "Microphone (fake)",
        };
    }

    public string Id { get; }
    public string DisplayName { get; }
    public RecordingSourceKind Kind { get; }
    public AudioStreamFormat Format => new(_options.SampleRate, _options.Channels);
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

    public void SimulateFault(FaultKind kind, string message, bool terminal) =>
        Faulted?.Invoke(new SourceFault(kind, message, terminal));

    private void Produce(IAudioSink sink, CancellationToken cancellationToken, int startBlockMs = 0)
    {
        int frames = _options.BlockFrames;
        var buffer = new float[frames * _options.Channels];
        long firstFrame = 0;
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
                captureStartTicks = startTicks - (long)(Stopwatch.Frequency * startBlockMs / 1000.0);
            }
            else if (initialDelayMs > 0)
            {
                firstFrame = (long)Math.Round(initialDelayMs / 1000.0 * _options.SampleRate * _options.ClockSkew);
                long delayTicks = startTicks + (long)(Stopwatch.Frequency * initialDelayMs / 1000.0) - Stopwatch.GetTimestamp();
                if (delayTicks > 0)
                    cancellationToken.WaitHandle.WaitOne((int)(delayTicks * 1000 / Stopwatch.Frequency));
                nextTick = Stopwatch.GetTimestamp();
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                double epochOffsetMs = (captureStartTicks - pulseEpochTicks) * 1000.0 / Stopwatch.Frequency;
                for (int i = 0; i < frames; i++)
                {
                    bool pulseActive = !usePulse ||
                        ((epochOffsetMs + (firstFrame + i) / (_options.SampleRate * _options.ClockSkew) * 1000.0 - 500.0) is var elapsed && elapsed >= 0 &&
                         elapsed % _options.PulseIntervalMilliseconds < _options.PulseMilliseconds);
                    float sample = frequency <= 0 || !pulseActive ? 0 : (float)(Math.Sin(_phase) * _options.Amplitude);
                    _phase += 2 * Math.PI * frequency / _options.SampleRate;
                    if (_phase > 2 * Math.PI)
                        _phase -= 2 * Math.PI;
                    for (int c = 0; c < _options.Channels; c++)
                        buffer[i * _options.Channels + c] = sample;
                }

                long timestamp = captureStartTicks + (long)(firstFrame / (_options.SampleRate * _options.ClockSkew) * Stopwatch.Frequency);
                sink.Write(buffer, firstFrame, timestamp, _options.SampleRate, _options.Channels);
                firstFrame += frames;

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
