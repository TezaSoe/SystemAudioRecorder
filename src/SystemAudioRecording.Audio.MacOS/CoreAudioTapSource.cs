using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Audio.MacOS;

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
        HostTimeConverter hostTime)
    {
        Id = id;
        DisplayName = displayName;
        Kind = kind;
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

        string sourceName = kind == RecordingSourceKind.Application ? $"\"{displayName}\"" : "system audio";
        MacCapturePermission permission = MacAudioNative.AudioCapturePreflight();
        if (permission == MacCapturePermission.Denied)
            throw new CaptureUnavailableException(MacPermissionLinks.AudioCapturePermissionDeniedMessage(sourceName));

        uint[] ids = objectIds.Distinct().ToArray();
        IntPtr session = MacAudioNative.TapCreate(mode, ids, out string createError);
        if (session == IntPtr.Zero)
            throw new CaptureUnavailableException(string.IsNullOrWhiteSpace(createError) ? "macOS could not start system audio capture." : createError);

        try
        {
            (int sampleRate, _) = MacAudioNative.TapFormat(session);
            if (sampleRate <= 0)
                throw new CaptureUnavailableException("The system audio tap reported an invalid sample rate.");
            (uint numer, uint denom) = MacAudioNative.GetMachTimebase();
            var format = new AudioStreamFormat(sampleRate, OutputChannels);
            return new CoreAudioTapSource(id, displayName, kind, mode, ids, session, format,
                new HostTimeConverter(numer, denom, Stopwatch.Frequency));
        }
        catch
        {
            MacAudioNative.TapDestroy(session);
            throw;
        }
    }

    public void Start(IAudioSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
                throw new InvalidOperationException("The capture source is already running.");
            if (_session == IntPtr.Zero)
                throw new CaptureUnavailableException("The system audio tap is no longer available.");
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
                MacAudioNative.TapStop(leftover);
                MacAudioNative.TapDestroy(leftover);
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
        int backoffMilliseconds = InitialBackoffMilliseconds;

        while (!_stopRequested)
        {
            if (session == IntPtr.Zero)
            {
                IntPtr fresh = MacAudioNative.TapCreate(_mode, _objectIds, out string createError);
                if (fresh == IntPtr.Zero)
                {
                    ReportOutageOnce(ref outageReported, $"System audio capture is reconnecting while the output device changes: {createError} The recording continues.");
                    if (!Backoff(ref backoffMilliseconds))
                        break;
                    continue;
                }
                session = fresh;
                sessionStarted = false;
            }

            if (!sessionStarted)
            {
                bool started;
                string startError;
                try
                {
                    started = MacAudioNative.TapStart(session, out startError);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"System audio capture stopped: {ex.Message}", true, ex));
                    break;
                }
                if (!started)
                {
                    MacAudioNative.TapDestroy(session);
                    session = IntPtr.Zero;
                    ReportOutageOnce(ref outageReported, $"System audio capture is reconnecting while the output device changes: {startError} The recording continues.");
                    if (!Backoff(ref backoffMilliseconds))
                        break;
                    continue;
                }

                sessionStarted = true;
                (int sampleRate, _) = MacAudioNative.TapFormat(session);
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
                        false));
                }
            }

            long now = Stopwatch.GetTimestamp();
            if (now >= nextDevicePoll)
            {
                nextDevicePoll = now + SecondsToTicks(0.5);
                policy.ObserveDefaultOutput(MacAudioNative.DefaultOutputUid(), now);
            }

            int frames;
            ulong hostTime = 0;
            uint flags = 0;
            try
            {
                frames = MacAudioNative.TapRead(session, buffer, MacAudioNative.MaxBlockFrames, out hostTime, out flags);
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
                Interlocked.Exchange(ref _droppedFrames, (long)MacAudioNative.TapDroppedFrames(session));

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
            ReportOutageOnce(ref outageReported, "The output device changed; reconnecting system audio capture. The recording continues.");
            DetachAndDestroy(ref session);
            sessionStarted = false;
            _zeroTracker.Reset();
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
        MacAudioNative.TapStop(session);
        MacAudioNative.TapDestroy(session);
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
        MacCapturePermission permission = MacAudioNative.AudioCapturePreflight();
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
                FaultKind.Other,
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
