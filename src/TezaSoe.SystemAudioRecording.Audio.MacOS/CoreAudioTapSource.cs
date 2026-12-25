using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Whole-system or single-app capture through a Core Audio process tap (macOS 14.2+).
/// The native audio callback fills a lock-free ring; a managed worker thread drains it into the
/// core IAudioSink with host-time derived timestamps. When the output device changes and the tap
/// keeps returning zeros (or nothing), or the tap fails, the tap and its aggregate device are
/// recreated and restarted with a short backoff for as long as the recording runs. A failed or
/// disconnected tap never raises a terminal fault; the recording keeps its clock and the engine
/// fills the gap with silence.
/// </summary>
public sealed class CoreAudioTapSource : IAudioSource, IDroppedFrameSource
{
    public const int GlobalMode = 0;
    public const int MixdownMode = 1;
    private const uint HostTimeInvalidFlag = 0x1;
    private const int OutputChannels = 2;
    private const int InitialBackoffMilliseconds = 100;
    private const int MaxBackoffMilliseconds = 1_000;

    private readonly object _gate = new();
    private readonly IMacAudioNative _native;
    private readonly int _mode;
    private readonly uint[] _objectIds;
    private readonly HostTimeConverter _hostTime;
    private readonly ZeroBufferTracker _zeroTracker = new();
    // The worker thread owns the live native session while it runs. _session mirrors it for
    // Status/Dispose, and is set to IntPtr.Zero under _gate before any native destroy.
    private IntPtr _session;
    private AudioStreamFormat _format;
    private Thread? _worker;
    private volatile bool _stopRequested;
    private volatile bool _running;
    private bool _disposed;
    private IAudioSink? _sink;
    private long _framePosition;
    private long _droppedFrames;

    private CoreAudioTapSource(
        string id,
        string displayName,
        RecordingSourceKind kind,
        int mode,
        uint[] objectIds,
        IntPtr session,
        AudioStreamFormat format,
        HostTimeConverter hostTime,
        IMacAudioNative native)
    {
        Id = id;
        DisplayName = displayName;
        Kind = kind;
        _native = native;
        _mode = mode;
        _objectIds = objectIds;
        _session = session;
        _format = format;
        _hostTime = hostTime;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public RecordingSourceKind Kind { get; }
    public AudioStreamFormat Format
    {
        get { lock (_gate) return _format; }
    }

    public bool IsRunning => _running && !_stopRequested;
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public event Action<SourceFault>? Faulted;

    public static CoreAudioTapSource Create(
        string id,
        string displayName,
        RecordingSourceKind kind,
        int mode,
        IReadOnlyList<uint> objectIds)
    {
        if (!MacAudioNative.TryLoad(out string? loadError))
            throw new CaptureUnavailableException(loadError ?? "The macOS audio helper could not be loaded.");
        if (!MacAudioNative.TapSupported())
            throw new CaptureUnavailableException("System audio capture needs macOS 14.2 or later.");

        return CreateCore(id, displayName, kind, mode, objectIds, DefaultMacAudioNative.Instance);
    }

    internal static CoreAudioTapSource CreateForTesting(
        string id,
        string displayName,
        RecordingSourceKind kind,
        int mode,
        IReadOnlyList<uint> objectIds,
        IMacAudioNative native) =>
        CreateCore(id, displayName, kind, mode, objectIds, native);

    private static CoreAudioTapSource CreateCore(
        string id,
        string displayName,
        RecordingSourceKind kind,
        int mode,
        IReadOnlyList<uint> objectIds,
        IMacAudioNative native)
    {
        string sourceName = kind == RecordingSourceKind.Application ? $"\"{displayName}\"" : "system audio";
        MacCapturePermission permission = native.AudioCapturePreflight();
        if (permission == MacCapturePermission.Denied)
            throw new CaptureUnavailableException(MacPermissionLinks.AudioCapturePermissionDeniedMessage(sourceName));

        uint[] ids = objectIds.Distinct().ToArray();
        IntPtr session = native.TapCreate(mode, ids, out string createError);
        if (session == IntPtr.Zero)
            throw new CaptureUnavailableException(string.IsNullOrWhiteSpace(createError) ? "macOS could not start system audio capture." : createError);

        try
        {
            (int sampleRate, _) = native.TapFormat(session);
            if (sampleRate <= 0)
                throw new CaptureUnavailableException("The system audio tap reported an invalid sample rate.");
            (uint numer, uint denom) = native.GetMachTimebase();
            var format = new AudioStreamFormat(sampleRate, OutputChannels);
            return new CoreAudioTapSource(id, displayName, kind, mode, ids, session, format,
                new HostTimeConverter(numer, denom, Stopwatch.Frequency), native);
        }
        catch
        {
            native.TapDestroy(session);
            throw;
        }
    }

    public void Start(IAudioSink sink)
    {
        MacDiagnostics.Log("tap", $"Start enter id={Id}");
        try
        {
            ArgumentNullException.ThrowIfNull(sink);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_running)
                    throw new InvalidOperationException("The capture source is already running.");
                _sink = sink;
                _stopRequested = false;
                _running = true;
                _worker = new Thread(Run)
                {
                    IsBackground = true,
                    Name = $"macos-tap-{Id}",
                };
                _worker.Start();
            }
        }
        finally
        {
            MacDiagnostics.Log("tap", $"Start return id={Id}");
        }
    }

    public void Stop()
    {
        Thread? worker;
        lock (_gate)
        {
            _stopRequested = true;
            _running = false;
            worker = _worker;
            _worker = null;
        }
        if (worker is not null && worker != Thread.CurrentThread)
            worker.Join(TimeSpan.FromSeconds(3));
        // The worker owns the native session and clears _session before destroying it. Only
        // destroy a pointer left behind after the worker has actually exited.
        if (worker is null || !worker.IsAlive)
        {
            IntPtr leftover;
            lock (_gate)
            {
                leftover = _session;
                _session = IntPtr.Zero;
                _sink = null;
            }
            if (leftover != IntPtr.Zero)
            {
                _native.TapStop(leftover);
                _native.TapDestroy(leftover);
            }
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
    }

    private void Run()
    {
        float[] buffer = new float[MacAudioNative.MaxBlockFrames * OutputChannels];
        // Give the policy its own time base so tests and the worker share the same rules.
        var policy = new TapRecoveryPolicy(stopwatchFrequency: Stopwatch.Frequency);
        long nextDevicePoll = 0;
        IntPtr session;
        lock (_gate)
        {
            session = _session;
            _session = IntPtr.Zero;
        }
        bool sessionStarted = false;
        bool outageReported = false;
        bool firstCallbackLogged = false;
        int backoffMilliseconds = InitialBackoffMilliseconds;

        while (!_stopRequested)
        {
            if (session == IntPtr.Zero)
            {
                IntPtr fresh = _native.TapCreate(_mode, _objectIds, out string createError);
                if (fresh == IntPtr.Zero)
                {
                    MacDiagnostics.Log("tap", $"TapCreate failed id={Id}: {createError}");
                    ReportOutageOnce(ref outageReported, "System audio capture is reconnecting while the output device changes. The recording continues.");
                    if (!Backoff(ref backoffMilliseconds))
                        break;
                    continue;
                }
                MacDiagnostics.Log("tap", $"TapCreate ok id={Id} session=0x{fresh:X}");
                session = fresh;
                sessionStarted = false;
                firstCallbackLogged = false;
            }

            if (!sessionStarted)
            {
                bool started;
                string startError;
                try
                {
                    started = _native.TapStart(session, out startError);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"System audio capture stopped: {ex.Message}", true, ex));
                    break;
                }
                MacDiagnostics.Log("tap", started ? $"TapStart ok id={Id}" : $"TapStart failed id={Id}: {startError}");
                if (!started)
                {
                    _native.TapDestroy(session);
                    session = IntPtr.Zero;
                    ReportOutageOnce(ref outageReported, "System audio capture is reconnecting while the output device changes. The recording continues.");
                    if (!Backoff(ref backoffMilliseconds))
                        break;
                    continue;
                }

                sessionStarted = true;
                (int sampleRate, _) = _native.TapFormat(session);
                if (sampleRate > 0)
                {
                    lock (_gate)
                        _format = new AudioStreamFormat(sampleRate, OutputChannels);
                }
                lock (_gate)
                {
                    if (_stopRequested)
                    {
                        sessionStarted = false;
                        break;
                    }
                    _session = session;
                }
                backoffMilliseconds = InitialBackoffMilliseconds;
                if (outageReported)
                {
                    outageReported = false;
                    RaiseFault(new SourceFault(
                        FaultKind.DeviceChanged,
                        "The output device changed, so the system audio tap was recreated. Recording continues.",
                        false,
                        IsRecovery: true));
                }
            }

            long now = Stopwatch.GetTimestamp();
            if (now >= nextDevicePoll)
            {
                nextDevicePoll = now + SecondsToTicks(0.5);
                policy.ObserveDefaultOutput(_native.DefaultOutputUid(), now);
            }

            int frames;
            ulong hostTime = 0;
            uint flags = 0;
            try
            {
                frames = _native.TapRead(session, buffer, MacAudioNative.MaxBlockFrames, out hostTime, out flags);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"System audio capture stopped: {ex.Message}", true, ex));
                break;
            }
            if (frames < 0)
            {
                // A stopped or invalid tap is not terminal: detach and destroy it, then recreate with backoff.
                DetachAndDestroy(ref session);
                sessionStarted = false;
                ReportOutageOnce(ref outageReported, "System audio capture stopped unexpectedly and is reconnecting. The recording continues.");
                if (!_stopRequested && !Backoff(ref backoffMilliseconds))
                    break;
                continue;
            }

            if (frames > 0)
            {
                if (!firstCallbackLogged)
                {
                    firstCallbackLogged = true;
                    MacDiagnostics.Log("tap", $"first callback id={Id} frames={frames}");
                }
                int sampleRate = Format.SampleRate;
                ReadOnlySpan<float> samples = buffer.AsSpan(0, frames * OutputChannels);

                long timestamp = (flags & HostTimeInvalidFlag) != 0
                    ? now
                    : _hostTime.ToStopwatchTicks(hostTime);
                if (timestamp <= 0)
                    timestamp = now;

                try
                {
                    _sink?.Write(samples, _framePosition, timestamp, sampleRate, OutputChannels);
                }
                catch (Exception ex)
                {
                    RaiseFault(new SourceFault(FaultKind.Other, $"Writing captured audio failed: {ex.Message}", true, ex));
                    break;
                }
                _framePosition += frames;
                Interlocked.Exchange(ref _droppedFrames, (long)_native.TapDroppedFrames(session));

                if (_zeroTracker.Observe(samples, sampleRate))
                    ReportSustainedSilence();
            }
            else
            {
                Thread.Sleep(2);
            }

            RecoveryAction action = policy.Evaluate(Stopwatch.GetTimestamp());
            if (action == RecoveryAction.None)
                continue;

            // Recreate on Recreate, and also on GiveUp: the owner's rule is that a failed tap or a
            // disconnected device never ends a recording that has started. Keep retrying with backoff
            // instead of raising a terminal fault.
            MacDiagnostics.Log("tap", $"tap recreate id={Id} reason={action}");
            ReportOutageOnce(ref outageReported, "The output device changed; reconnecting system audio capture. The recording continues.");
            DetachAndDestroy(ref session);
            sessionStarted = false;
            _zeroTracker.Reset();
            policy.NotifyRecreated(Stopwatch.GetTimestamp());
            nextDevicePoll = 0;
            if (!_stopRequested && !Backoff(ref backoffMilliseconds))
                break;
        }

        DetachAndDestroy(ref session);
        lock (_gate)
            _sink = null;
    }

    private void DetachAndDestroy(ref IntPtr session)
    {
        if (session == IntPtr.Zero)
            return;
        lock (_gate)
        {
            if (_session == session)
                _session = IntPtr.Zero;
        }
        _native.TapStop(session);
        _native.TapDestroy(session);
        session = IntPtr.Zero;
    }

    private void ReportOutageOnce(ref bool outageReported, string message)
    {
        if (outageReported)
            return;
        outageReported = true;
        RaiseFault(new SourceFault(FaultKind.DeviceChanged, message, false));
    }

    private bool Backoff(ref int backoffMilliseconds)
    {
        int remaining = backoffMilliseconds;
        while (remaining > 0)
        {
            if (_stopRequested)
                return false;
            int slice = Math.Min(remaining, 20);
            Thread.Sleep(slice);
            remaining -= slice;
        }
        backoffMilliseconds = Math.Min(backoffMilliseconds * 2, MaxBackoffMilliseconds);
        return !_stopRequested;
    }

    private void ReportSustainedSilence()
    {
        MacCapturePermission permission = _native.AudioCapturePreflight();
        if (permission == MacCapturePermission.Denied)
        {
            RaiseFault(new SourceFault(
                FaultKind.PermissionDenied,
                MacPermissionLinks.AudioCapturePermissionDeniedMessage(Kind == RecordingSourceKind.Application ? $"\"{DisplayName}\"" : "system audio"),
                false));
        }
        else
        {
            RaiseFault(new SourceFault(
                FaultKind.NoSignal,
                MacPermissionLinks.SilenceHintMessage(Kind == RecordingSourceKind.Application ? $"\"{DisplayName}\"" : "system audio"),
                false));
        }
    }

    private void RaiseFault(SourceFault fault)
    {
        try
        {
            Faulted?.Invoke(fault);
        }
        catch
        {
            // A faulty listener must not take down the capture worker.
        }
    }

    private static long SecondsToTicks(double seconds) => (long)Math.Round(seconds * Stopwatch.Frequency);
}
