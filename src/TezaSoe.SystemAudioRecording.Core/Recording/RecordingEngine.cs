using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Utilities;

namespace TezaSoe.SystemAudioRecording.Core.Recording;

/// <summary>
/// Owns the recording state machine and worker. Capture callbacks only fill ring buffers; this worker
/// resamples, aligns, meters and writes to disk, then finalizes/mixes/converts once the recording ends.
/// </summary>
public sealed class RecordingEngine : IAsyncDisposable
{
    private readonly IAudioCaptureBackend _backend;
    private readonly IAudioConversionService _converter;
    private readonly Func<DateTimeOffset> _now;
    public const long DefaultLowDiskWarnBytes = 200L * 1024 * 1024;
    public const long DefaultLowDiskStopBytes = 20L * 1024 * 1024;
    public const int FirstFlushDelayMilliseconds = 1000;
    public const int FlushIntervalMilliseconds = 2000;
    public const int FlushCloseWaitMilliseconds = 500;
    private const int MicrophoneStartWaitTimeoutMilliseconds = 300;
    private const int IdlePaddingLagMilliseconds = 400;
    private const int StreamingPaddingLagMilliseconds = 400;
    private const int ArrivalLagMarginFrames = 2400;
    private const long MaxArrivalLagFrames = 2 * AppConstants.SampleRate;

    private readonly double _silenceSeconds;
    private readonly double _zeroSignalSeconds;
    private readonly IDiskSpaceProvider _diskSpace;
    private readonly long _lowDiskWarnBytes;
    private readonly long _lowDiskStopBytes;
    private readonly long _diskCheckIntervalTicks;
    private readonly long _firstFlushDelayTicks;
    private readonly long _flushIntervalTicks;
    private readonly TimeSpan _flushCloseWait;
    private readonly Action<DiskFlushTarget> _flushToDisk;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly RecordingStateMachine _machine = new();
    private Session? _session;
    private bool _disposed;

    public RecordingEngine(
        IAudioCaptureBackend backend,
        IAudioConversionService converter,
        Func<DateTimeOffset>? localNow = null,
        double silenceSeconds = AppConstants.SilentSourceWarningSeconds,
        double zeroSignalSeconds = AppConstants.ZeroSignalWarningSeconds,
        IDiskSpaceProvider? diskSpace = null,
        long lowDiskWarnBytes = DefaultLowDiskWarnBytes,
        long lowDiskStopBytes = DefaultLowDiskStopBytes,
        TimeSpan? diskCheckInterval = null,
        TimeSpan? firstFlushDelay = null,
        TimeSpan? flushInterval = null,
        TimeSpan? flushCloseWait = null,
        Action<DiskFlushTarget>? flushToDisk = null)
    {
        _backend = backend;
        _converter = converter;
        _now = localNow ?? (() => DateTimeOffset.Now);
        _silenceSeconds = silenceSeconds;
        _zeroSignalSeconds = zeroSignalSeconds;
        _diskSpace = diskSpace ?? new DriveInfoDiskSpaceProvider();
        _lowDiskWarnBytes = lowDiskWarnBytes;
        _lowDiskStopBytes = lowDiskStopBytes;
        _diskCheckIntervalTicks = (long)((diskCheckInterval ?? TimeSpan.FromMilliseconds(500)).TotalSeconds * Stopwatch.Frequency);
        TimeSpan effectiveFirstFlush = firstFlushDelay ?? TimeSpan.FromMilliseconds(FirstFlushDelayMilliseconds);
        TimeSpan effectiveFlushInterval = flushInterval ?? TimeSpan.FromMilliseconds(FlushIntervalMilliseconds);
        if (effectiveFirstFlush <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(firstFlushDelay));
        if (effectiveFlushInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(flushInterval));
        _firstFlushDelayTicks = (long)(effectiveFirstFlush.TotalSeconds * Stopwatch.Frequency);
        _flushIntervalTicks = (long)(effectiveFlushInterval.TotalSeconds * Stopwatch.Frequency);
        _flushCloseWait = flushCloseWait ?? TimeSpan.FromMilliseconds(FlushCloseWaitMilliseconds);
        _flushToDisk = flushToDisk ?? (target => RandomAccess.FlushToDisk(target.Handle));
        _machine.StateChanged += (_, next) => StateChanged?.Invoke(next);
    }

    public RecordingState State => _machine.State;
    public bool IsActive => State is RecordingState.Starting or RecordingState.Recording or RecordingState.Paused or RecordingState.Stopping or RecordingState.Converting;
    public RecordingResult? LastResult { get; private set; }
    public string? ActiveManifestId => _session?.Manifest.Id;
    public IProgress<double>? ConversionProgress { get; set; }
    public IProgress<ConversionProgressInfo>? ConversionFileProgress { get; set; }

    public event Action<RecordingState>? StateChanged;
    public event Action<RecordingStatus>? StatusUpdated;
    public event Action<RecordingMessage>? Message;
    public event Action<RecordingResult>? Completed;

    public async Task StartAsync(RecordingRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        Session? session = null;
        var createdSources = new List<IAudioSource>();
        var createdWriters = new List<WavWriter>();
        try
        {
            if (State != RecordingState.Idle)
            {
                if (State is RecordingState.Completed or RecordingState.Faulted)
                    _machine.Transition(RecordingState.Idle);
                else
                    throw new InvalidOperationException($"A recording is already active ({State}).");
            }

            ValidateRequest(request);
            EnsureWritableFolder(request.SaveFolder);
            _machine.Transition(RecordingState.Starting);
            cancellationToken.ThrowIfCancellationRequested();

            session = new Session(request, _now());
            string sessionId = session.Manifest.Id;
            var captureRequest = new AudioCaptureRequest(sessionId, request.RequestedByName ?? AppConstants.Name);
            foreach (RecordingSourceRequest sourceRequest in request.Sources)
            {
                IAudioSource source;
                try
                {
                    source = sourceRequest.Kind switch
                    {
                        RecordingSourceKind.System => await _backend.CreateSystemSourceAsync(captureRequest, cancellationToken).ConfigureAwait(false),
                        RecordingSourceKind.Application => await _backend.CreateApplicationSourceAsync(sourceRequest.ApplicationId!, captureRequest, cancellationToken).ConfigureAwait(false),
                        RecordingSourceKind.Microphone => await _backend.CreateMicrophoneSourceAsync(sourceRequest.MicrophoneDeviceId, captureRequest, cancellationToken).ConfigureAwait(false),
                        _ => throw new ArgumentOutOfRangeException(nameof(sourceRequest.Kind)),
                    };
                }
                catch (CaptureUnavailableException ex) when (ex.SourceKind is null)
                {
                    throw new CaptureUnavailableException(ex.Message, ex, sourceRequest.Kind);
                }
                createdSources.Add(source);
            }

            string label = DetermineBaseLabel(request.Sources);
            string desiredBase = request.Sources.Count > 1
                ? FileNames.BuildTimestamp(session.StartedLocal)
                : FileNames.BuildBaseName(session.StartedLocal, label);
            string baseName = MakeUniqueBase(request.SaveFolder, desiredBase, request.Format);
            session.Manifest.BaseName = baseName;
            session.Manifest.SaveFolder = Path.GetFullPath(request.SaveFolder);
            session.Manifest.OutputMode = request.OutputMode;
            session.Manifest.Format = request.Format;
            session.Manifest.BitrateKbps = request.Format == RecordingFormat.Mp3 ? request.Mp3BitrateKbps : request.OpusBitrateKbps;

            for (int i = 0; i < createdSources.Count; i++)
            {
                IAudioSource source = createdSources[i];
                RecordingSourceRequest requested = request.Sources[i];
                string key = SourceKeys.ForSource(source.Kind, requested.ApplicationId ?? requested.MicrophoneDeviceId);
                if (session.Manifest.Tracks.Any(t => t.SourceKey == key))
                    key += "-" + (i + 1);
                string displayName = source.DisplayName;
                string tempFile = $".{baseName}.{key}.track.wav.part";
                string tempPath = Path.Combine(session.Manifest.SaveFolder, tempFile);
                var writer = new WavWriter(tempPath, disposeWait: _flushCloseWait);
                createdWriters.Add(writer);
                session.Manifest.Tracks.Add(new TrackManifest
                {
                    SourceKey = key,
                    Kind = source.Kind,
                    DisplayName = displayName,
                    TempFileName = tempFile,
                });
                session.Tracks.Add(CreateTrackSession(key, displayName, source, writer, request, _silenceSeconds));
            }

            session.Store = new PendingRecordingStore(session.Manifest.SaveFolder);
            session.ManifestPath = await Task.Run(() => session.Store.Save(session.Manifest));
            session.Flusher = new DiskFlushCoordinator(_flushToDisk);

            foreach (IAudioSource source in createdSources)
            {
                IAudioSource captured = source;
                captured.Faulted += fault => session.Faults.Enqueue((fault, captured.Kind));
            }

            _session = session;
            session.WorkerThread = new Thread(() => RunWorkerThread(session))
            {
                IsBackground = true,
                Name = "SystemAudioRecording worker",
            };
            session.WorkerThread.Start();
            _machine.Transition(RecordingState.Recording);
        }
        catch (Exception)
        {
            session?.Flusher?.Stop();
            foreach (WavWriter writer in createdWriters)
            {
                try { await writer.DisposeAsync().ConfigureAwait(false); } catch { }
                TryDelete(writer.TempPath);
            }

            foreach (IAudioSource source in createdSources)
            {
                try { source.Dispose(); } catch { }
            }

            if (session is not null)
            {
                try { session.Cancellation.Cancel(); } catch { }
                session.Cancellation.Dispose();
                _session = null;
            }

            if (State == RecordingState.Starting)
            {
                _machine.Transition(RecordingState.Faulted);
                _machine.Transition(RecordingState.Idle);
            }

            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        Session? session;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State != RecordingState.Recording || _session is null)
                throw new InvalidOperationException("Only an active recording can be paused.");
            session = _session;
            session.ResumeAck = null;
            session.PauseAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.PauseRequested = true;
            session.WakeEvent.Set();
        }
        finally
        {
            _lifecycle.Release();
        }

        await WaitForAckAsync(session, session.PauseAck.Task, cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == RecordingState.Recording)
                _machine.Transition(RecordingState.Paused);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        Session? session;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State != RecordingState.Paused || _session is null)
                throw new InvalidOperationException("Only a paused recording can be resumed.");
            session = _session;
            session.PauseAck = null;
            session.ResumeAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.ResumeRequested = true;
            session.WakeEvent.Set();
        }
        finally
        {
            _lifecycle.Release();
        }

        await WaitForAckAsync(session, session.ResumeAck.Task, cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == RecordingState.Paused)
                _machine.Transition(RecordingState.Recording);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<RecordingResult> StopAsync(CancellationToken cancellationToken = default)
    {
        Session? session;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            session = _session;
            if (session is null)
            {
                if (LastResult is not null && State is RecordingState.Completed or RecordingState.Faulted)
                    return LastResult;
                throw new InvalidOperationException("No recording is active.");
            }

            if (State is RecordingState.Recording or RecordingState.Paused)
                _machine.Transition(RecordingState.Stopping);
            session.StopRequested = true;
            session.WakeEvent.Set();
        }
        finally
        {
            _lifecycle.Release();
        }

        return await session.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForAckAsync(Session session, Task ack, CancellationToken cancellationToken)
    {
        try
        {
            await ack.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // If the worker ended because of a fault, the completion handler reports the real outcome.
        }
    }

    private void RunWorkerThread(Session session)
    {
        try
        {
            WorkerOutcome outcome = RunWorker(session);
            MonitorSession(session, outcome);
        }
        catch (Exception ex)
        {
            session.Completion.TrySetException(ex);
        }
    }

    private RecordingResult MonitorSession(Session session, WorkerOutcome outcome)
    {
        foreach (TrackSession track in session.Tracks)
            DisposeSource(track);

        FinalizationOutcome? finalization = null;
        Exception? failure = outcome.Error;
        RecordingResult result;

        try
        {
            _lifecycle.Wait();
            try
            {
                if (State is RecordingState.Recording or RecordingState.Paused)
                    _machine.Transition(RecordingState.Stopping);
                else if (State == RecordingState.Starting)
                    _machine.Transition(RecordingState.Stopping);
            }
            finally
            {
                _lifecycle.Release();
            }

            if (session.AbandonForRecovery)
            {
                result = new RecordingResult(
                    false,
                    session.Manifest.Id,
                    session.Manifest.BaseName,
                    [],
                    [],
                    [],
                    "The app closed before the recording was stopped; it is kept for repair on the next launch.",
                    failure);
            }
            else if (outcome.Error is null || outcome.HadWritableAudio)
            {
                if (session.Manifest.Format != RecordingFormat.Wav)
                {
                    _lifecycle.Wait();
                    try
                    {
                        if (State == RecordingState.Stopping)
                            _machine.Transition(RecordingState.Converting);
                    }
                    finally
                    {
                        _lifecycle.Release();
                    }
                }

                IProgress<ConversionProgressInfo> fileProgress = new Progress<ConversionProgressInfo>(info => ConversionFileProgress?.Report(info));
                IProgress<double> progress = new Progress<double>(fraction =>
                {
                    ConversionProgress?.Report(fraction);
                    fileProgress.Report(new ConversionProgressInfo(session.Manifest.BaseName, fraction));
                });
                finalization = RecordingFinalizer.FinalizeAsync(session.Manifest, _converter, convertToTargetFormat: true, progress, store: session.Store).GetAwaiter().GetResult();
                session.Store.Delete(session.ManifestPath);

                bool succeeded = outcome.Error is null;
                string? message = outcome.Error is not null
                    ? CombineMessages(outcome.Error.Message, finalization.Message)
                    : finalization.Message;
                result = new RecordingResult(
                    finalization is not null,
                    session.Manifest.Id,
                    session.Manifest.BaseName,
                    finalization?.FinalOutputPaths ?? [],
                    finalization?.WavOutputPaths ?? [],
                    finalization?.ConversionErrors ?? [],
                    message,
                    failure);
            }
            else
            {
                throw outcome.Error ?? new InvalidOperationException("Recording failed before any audio was captured.");
            }
        }
        catch (Exception ex)
        {
            failure ??= ex;
            result = new RecordingResult(
                false,
                session.Manifest.Id,
                session.Manifest.BaseName,
                [],
                [],
                [],
                outcome.Error is not null ? CombineMessages(outcome.Error.Message, ex.Message) : ex.Message,
                ex);
            // No usable audio: remove empty track stubs and the manifest so the next launch does not report a false recovery.
            if (!outcome.HadWritableAudio && finalization is null && !session.AbandonForRecovery)
            {
                foreach (TrackManifest track in session.Manifest.Tracks)
                    TryDelete(Path.Combine(session.Manifest.SaveFolder, Path.GetFileName(track.TempFileName)));
                TryDelete(session.ManifestPath);
            }
        }

        _lifecycle.Wait();
        try
        {
            if (State is RecordingState.Recording or RecordingState.Paused)
                _machine.Transition(RecordingState.Stopping);
            if (State == RecordingState.Starting)
                _machine.Transition(RecordingState.Faulted);
            if (State is RecordingState.Stopping or RecordingState.Converting)
            {
                if (result.Succeeded)
                {
                    if (State == RecordingState.Stopping)
                        _machine.Transition(RecordingState.Converting);
                    _machine.Transition(RecordingState.Completed);
                }
                else
                {
                    _machine.Transition(RecordingState.Faulted);
                }
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        LastResult = result;
        _session = null;
        try
        {
            Completed?.Invoke(result);
        }
        finally
        {
            session.Completion.TrySetResult(result);
            session.Cancellation.Dispose();
            session.WakeEvent.Dispose();
        }

        return result;
    }

    private WorkerOutcome RunWorker(Session session)
    {
        bool anyStarted = false;
        try
        {
            session.NextRegularFlushTicks = Stopwatch.GetTimestamp() + _firstFlushDelayTicks;
            StartSources(session);
            anyStarted = true;

            while (true)
            {
                session.WakeEvent.Reset();
                bool terminalFault = false;
                while (session.Faults.TryDequeue(out var queuedFault))
                {
                    SourceFault fault = queuedFault.Fault;
                    if (fault.IsTerminal)
                    {
                        session.FaultMessage = fault.Message;
                        terminalFault = true;
                    }
                    else
                    {
                        Message?.Invoke(new RecordingMessage(
                            fault.Message,
                            true,
                            queuedFault.SourceKind,
                            fault.Kind,
                            fault.IsRecovery));
                    }
                }

                if (session.PauseRequested && !session.IsPaused)
                {
                    StopSources(session);
                    foreach (TrackSession track in session.Tracks)
                        ProcessAvailable(track, session);
                    AlignSegmentEnds(session);
                    FlushTracksNow(session);
                    session.NextRegularFlushTicks = Stopwatch.GetTimestamp() + _flushIntervalTicks;
                    foreach (TrackSession track in session.Tracks)
                    {
                        track.Ring.Discard();
                        track.NeedRebase = true;
                        track.Silence.Reset();
                        track.SilenceWarningIssued = false;
                        track.ZeroSignalSeconds = 0;
                        track.IsZeroSignal = false;
                        track.Resampler.Reset();
                        track.Drift.Reset();
                    }

                    session.Clock.Stop();
                    session.IsPaused = true;
                    session.PauseRequested = false;
                    session.PauseAck?.TrySetResult();
                }

                if (session.ResumeRequested && session.IsPaused)
                {
                    session.IsPaused = false;
                    session.ResumeRequested = false;
                    StartSources(session);
                    session.ResumeAck?.TrySetResult();
                }

                if (CheckDiskSpace(session))
                    session.StopRequested = true;

                if (session.StopRequested || terminalFault)
                    break;

                if (!session.IsPaused)
                {
                    foreach (TrackSession track in session.Tracks)
                        ProcessAvailable(track, session);
                    PadTracksAlongClock(session);
                }

                MaybeFlushTracks(session, Stopwatch.GetTimestamp());
                PublishStatusIfDue(session, force: false);
                session.WakeEvent.Wait(5);
            }

            session.Flusher?.Stop();
            StopSources(session);
            session.Clock.Stop();
            foreach (TrackSession track in session.Tracks)
                ProcessAvailable(track, session);
            AlignSegmentEnds(session);
            foreach (TrackSession track in session.Tracks)
                FinishAndCloseWriter(track);

            PublishStatusIfDue(session, force: true);
            return new WorkerOutcome(session.FaultMessage is null ? null : new InvalidOperationException(session.FaultMessage), null, anyStarted && session.Tracks.Any(t => t.Writer.FrameCount > 0));
        }
        catch (Exception ex)
        {
            session.Flusher?.Stop();
            TryStopSources(session);
            session.Clock.Stop();
            foreach (TrackSession track in session.Tracks)
            {
                try { FinishAndCloseWriter(track); } catch { }
            }

            return new WorkerOutcome(ex, ex, session.Tracks.Any(t => t.Writer.FrameCount > 0));
        }
    }

    private void MaybeFlushTracks(Session session, long nowTicks)
    {
        if (nowTicks < session.NextRegularFlushTicks)
            return;
        session.NextRegularFlushTicks = nowTicks + _flushIntervalTicks;
        FlushTracksNow(session);
    }

    private void FlushTracksNow(Session session)
    {
        if (session.Flusher is null)
            return;
        foreach (TrackSession track in session.Tracks)
            track.Writer.FlushToOs();
        var writers = new WavWriter[session.Tracks.Count];
        for (int i = 0; i < session.Tracks.Count; i++)
            writers[i] = session.Tracks[i].Writer;
        session.Flusher.TryRequest(writers);
    }

    private static void FinishAndCloseWriter(TrackSession track)
    {
        try
        {
            track.Writer.Finish();
        }
        finally
        {
            // Dispose waits only briefly for a flush that is still in progress, so the file may stay open
            // during finalization and recovery; the writer shares write and delete access for that reason.
            track.Writer.Dispose();
        }
    }

    private void StartSources(Session session)
    {
        // Anchor the segment and start the clock before any source is asked to start. A source's
        // Start may block (the macOS tap's AudioDeviceStart did while tap autostart was enabled),
        // so neither the clock nor the other sources may wait for it.
        long anchorTicks = Stopwatch.GetTimestamp();
        session.Clock.Start();
        session.SegmentAnchorTicks = anchorTicks;
        session.SegmentStartElapsed = session.Clock.Elapsed;

        foreach (TrackSession track in session.Tracks)
        {
            lock (track.StartGate)
            {
                track.StopRequestedWhileStarting = false;
                track.DisposeRequested = false;
                track.StartFinished = false;
                track.StartFailed = false;
                track.StartReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            track.SegmentStartFrame = track.Writer.FrameCount;
            track.NeedRebase = false;
            track.LastTimestampTicks = long.MinValue;
            track.LastSampleRate = 0;
            track.LastArrivalLagFrames = -1;
            track.HasReceivedBlock = false;
            track.IdlePaddedFrames = 0;
            track.MeterPeak = 0;
            track.MeterPeakTicks = 0;
            track.LoudIgnoreFrames = -1;
            track.Resampler.Reset();
            track.Drift.Reset();
            track.Aligner.Rebase(track.Writer.FrameCount, anchorTicks);
        }

        // Start the microphone first and let its Start return before launching loopback sources. On
        // Intel Macs the system tap start reconfigures Core Audio's aggregate device and, when raced
        // concurrently, delays the microphone's unit start; the AirPods tap start used to hold the
        // microphone for up to a second. The wait runs on its own thread with a short bounded timeout
        // so a slow microphone Start (Bluetooth) never blocks this worker or the clock. Measured on
        // the owner's Mac: with AirPods the system track lost 0.24-0.99 s, the built-in microphone
        // returned in under 60 ms.
        TrackSession? microphone = session.Tracks.FirstOrDefault(t => t.Kind == RecordingSourceKind.Microphone);
        if (microphone is null)
        {
            foreach (TrackSession track in session.Tracks)
                LaunchStartTask(session, track);
            return;
        }

        LaunchStartTask(session, microphone);
        Task.Factory.StartNew(
            () => StartLoopbackSourcesAfterMicrophone(session, microphone),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static void StartLoopbackSourcesAfterMicrophone(Session session, TrackSession microphone)
    {
        microphone.StartReturned.Task.Wait(MicrophoneStartWaitTimeoutMilliseconds);
        foreach (TrackSession track in session.Tracks.Where(t => t.Kind != RecordingSourceKind.Microphone))
            LaunchStartTask(session, track);
    }

    private static void LaunchStartTask(Session session, TrackSession track)
    {
        // Every source starts on its own thread so a slow or blocking Start delays only that source.
        // Its blocks are placed by their own capture timestamps relative to the anchor above, so the
        // time its Start took becomes leading silence on that track alone.
        track.StartTask = Task.Factory.StartNew(
            () => StartSource(session, track),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static void StartSource(Session session, TrackSession track)
    {
        try
        {
            track.Source.Start(track.Ring);
        }
        catch (Exception ex)
        {
            bool disposeNow;
            lock (track.StartGate)
            {
                track.StartFailed = true;
                track.StartFinished = true;
                disposeNow = track.DisposeRequested;
            }

            session.Faults.Enqueue((new SourceFault(FaultKind.Other, ex.Message, true, ex), track.Kind));
            if (disposeNow)
            {
                try { track.Source.Dispose(); } catch { }
            }

            return;
        }
        finally
        {
            track.StartReturned.TrySetResult();
        }

        bool stopNow;
        lock (track.StartGate)
            stopNow = track.StopRequestedWhileStarting;
        if (stopNow)
        {
            try { track.Source.Stop(); } catch { }
        }

        bool dispose;
        lock (track.StartGate)
        {
            track.StartFinished = true;
            dispose = track.DisposeRequested;
        }

        if (dispose)
        {
            try { track.Source.Dispose(); } catch { }
        }
    }

    private static void StopSources(Session session)
    {
        // Signal every source together: stopping one source can wait for its capture thread, and
        // stopping them one after another lets later tracks keep recording after the stop request.
        // Dedicated threads keep this independent of the shared thread pool.
        var threads = new List<Thread>(session.Tracks.Count);
        foreach (TrackSession track in session.Tracks)
        {
            TrackSession captured = track;
            var thread = new Thread(() => StopSource(captured))
            {
                IsBackground = true,
                Name = $"Stop source {captured.Key}",
            };
            thread.Start();
            threads.Add(thread);
        }

        foreach (Thread thread in threads)
            thread.Join();
    }

    private static void StopSource(TrackSession track)
    {
        bool deferred;
        lock (track.StartGate)
        {
            deferred = !track.StartFinished;
            if (deferred)
                track.StopRequestedWhileStarting = true;
            else if (track.StartFailed)
                return;
        }

        // A source whose Start has not returned yet is stopped by the start thread as soon as it
        // does; stopping it here would block on the source's own lock.
        if (!deferred)
        {
            try { track.Source.Stop(); } catch { }
        }
    }

    private static void DisposeSource(TrackSession track)
    {
        bool deferred;
        lock (track.StartGate)
        {
            deferred = !track.StartFinished;
            if (deferred)
                track.DisposeRequested = true;
        }

        if (!deferred)
        {
            try { track.Source.Dispose(); } catch { }
        }
    }

    private static void AlignSegmentEnds(Session session)
    {
        long segmentFrames = (long)Math.Round((session.Clock.Elapsed - session.SegmentStartElapsed).TotalSeconds * AppConstants.SampleRate);
        long targetFrames = 0;
        foreach (TrackSession track in session.Tracks)
        {
            long added = Math.Max(0, track.Writer.FrameCount - track.SegmentStartFrame);
            long endFrames;
            if (track.LastArrivalLagFrames < 0)
                endFrames = Math.Max(added, Math.Max(0, segmentFrames));
            else
                endFrames = Math.Min(Math.Max(0, segmentFrames), added + track.LastArrivalLagFrames);
            targetFrames = Math.Max(targetFrames, endFrames);
        }

        foreach (TrackSession track in session.Tracks)
        {
            long added = Math.Max(0, track.Writer.FrameCount - track.SegmentStartFrame);
            long missing = targetFrames - added;
            while (missing > 0)
            {
                int chunk = (int)Math.Min(missing, 48_000);
                track.Writer.WriteSilence(chunk);
                track.Aligner.AdvanceTo(track.Writer.FrameCount);
                missing -= chunk;
            }
        }
    }

    private bool CheckDiskSpace(Session session)
    {
        long now = Stopwatch.GetTimestamp();
        if (session.LastDiskCheckTicks != 0 && now - session.LastDiskCheckTicks < _diskCheckIntervalTicks)
            return false;
        session.LastDiskCheckTicks = now;

        long freeBytes;
        try
        {
            freeBytes = _diskSpace.GetAvailableBytes(session.Manifest.SaveFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        if (freeBytes <= _lowDiskStopBytes)
        {
            Message?.Invoke(new RecordingMessage(
                $"Recording stopped safely because disk space is low ({FormatMegabytes(freeBytes)} MB free). The recording was finalized and kept.",
                true,
                Kind: FaultKind.DiskSpaceStop));
            session.DiskStopRequested = true;
            return true;
        }

        if (freeBytes <= _lowDiskWarnBytes && !session.DiskWarningIssued)
        {
            session.DiskWarningIssued = true;
            Message?.Invoke(new RecordingMessage(
                $"Disk space is low: {FormatMegabytes(freeBytes)} MB free. Recording will stop automatically before the disk is full.",
                true,
                Kind: FaultKind.DiskSpace));
        }

        return false;
    }

    private static long FormatMegabytes(long bytes) => Math.Max(0, bytes / (1024 * 1024));

    private static void TryStopSources(Session session)
    {
        try { StopSources(session); } catch { }
        foreach (TrackSession track in session.Tracks)
            DisposeSource(track);
    }

    private const string MicrophoneTooLoudMessageText =
        "The microphone is too loud and the recording is distorted. Lower the input volume in the sound settings of your computer.";

    private void AnalyzeSamples(TrackSession track, CaptureBlockInfo block)
    {
        bool allZero = true;
        bool isMicrophone = track.Kind == RecordingSourceKind.Microphone;
        int frames = block.FrameCount;
        int channels = block.Channels;
        if (isMicrophone)
            PrepareLoudDetection(track, block);

        for (int frame = 0; frame < frames; frame++)
        {
            bool frameClipped = false;
            int baseIndex = frame * channels;
            for (int c = 0; c < channels; c++)
            {
                float value = track.RawScratch[baseIndex + c];
                if (value != 0f)
                    allZero = false;
                if (isMicrophone && (value >= 0.999f || value <= -0.999f))
                    frameClipped = true;
            }

            if (!isMicrophone)
                continue;

            if (track.LoudIgnoreFrames > 0)
            {
                track.LoudIgnoreFrames--;
            }
            else if (frameClipped)
            {
                track.LoudWindowClippedFrames++;
            }
            track.LoudWindowFrames++;
            if (track.LoudWindowTargetFrames > 0 && track.LoudWindowFrames >= track.LoudWindowTargetFrames)
                CompleteLoudWindow(track);
        }

        if (!allZero)
        {
            track.ZeroSignalSeconds = 0;
            track.IsZeroSignal = false;
            return;
        }

        if (block.SampleRate > 0)
            track.ZeroSignalSeconds += block.FrameCount / (double)block.SampleRate;
        if (track.ZeroSignalSeconds >= _zeroSignalSeconds)
            track.IsZeroSignal = true;
    }

    private void PrepareLoudDetection(TrackSession track, CaptureBlockInfo block)
    {
        int sampleRate = block.SampleRate > 0 ? block.SampleRate : AppConstants.SampleRate;
        string? deviceName = track.Source.CurrentDeviceName;
        if (track.LoudDeviceName is null)
            track.LoudDeviceName = deviceName;
        else if (!string.IsNullOrWhiteSpace(deviceName) && deviceName != track.LoudDeviceName)
        {
            track.LoudDeviceName = deviceName;
            track.LoudIgnoreFrames = 2L * sampleRate;
        }

        if (track.LoudIgnoreFrames < 0)
            track.LoudIgnoreFrames = 2L * sampleRate;
        if (track.LoudWindowTargetFrames == 0)
            track.LoudWindowTargetFrames = sampleRate;
        else if (track.LoudWindowTargetFrames != sampleRate)
        {
            track.LoudWindowTargetFrames = sampleRate;
            track.LoudWindowFrames = 0;
            track.LoudWindowClippedFrames = 0;
            track.LoudIgnoreFrames = 2L * sampleRate;
        }
    }

    private void CompleteLoudWindow(TrackSession track)
    {
        bool windowClipped = track.LoudWindowClippedFrames * 200 >= track.LoudWindowFrames;
        track.LoudWindowMask = (ushort)(((track.LoudWindowMask << 1) | (windowClipped ? 1 : 0)) & 0x3FF);
        track.LoudWindowFrames = 0;
        track.LoudWindowClippedFrames = 0;
        int clippedWindows = BitOperations.PopCount((uint)track.LoudWindowMask);
        if (clippedWindows >= 3)
            track.IsMicrophoneTooLoud = true;
        else if (track.LoudWindowMask == 0)
            track.IsMicrophoneTooLoud = false;
        if (track.IsMicrophoneTooLoud && !track.LoudWarningIssued)
        {
            track.LoudWarningIssued = true;
            Message?.Invoke(new RecordingMessage(
                MicrophoneTooLoudMessageText,
                IsWarning: true,
                SourceKind: RecordingSourceKind.Microphone,
                Kind: FaultKind.MicrophoneTooLoud));
        }
    }

    private void ProcessAvailable(TrackSession track, Session session)
    {
        while (track.Ring.TryRead(track.RawScratch, out CaptureBlockInfo block))
        {
            if (block.FrameCount <= 0)
                continue;
            if (session.IsPaused)
                continue;

            track.IdlePaddedFrames = 0;
            bool isFirstBlock = !track.HasReceivedBlock;
            track.HasReceivedBlock = true;
            long arrivalTicks = Stopwatch.GetTimestamp() - block.TimestampTicks;
            if (arrivalTicks > 0)
            {
                long arrivalLagFrames = arrivalTicks * AppConstants.SampleRate / Stopwatch.Frequency;
                track.LastArrivalLagFrames = Math.Min(arrivalLagFrames, MaxArrivalLagFrames);
            }
            else
            {
                track.LastArrivalLagFrames = 0;
            }

            if (block.TimestampTicks < track.LastTimestampTicks)
            {
                // A device that returns after an outage reports its capture time, which trails the
                // wall-clock silence blocks by the device latency. While the block still belongs to
                // the original time base, keep it: the aligner trims the overlap instead of
                // rebasing and shifting the whole track by the latency.
                if (!track.Aligner.IsInTimeBase(block.TimestampTicks))
                {
                    track.Aligner.Rebase(track.Writer.FrameCount, block.TimestampTicks);
                    track.Drift.Reset();
                    track.Resampler.Reset();
                }
                track.NeedRebase = false;
            }
            if (track.LastSampleRate != 0 && block.SampleRate != track.LastSampleRate)
            {
                // A recreated tap or a fallback microphone can report a different sample rate.
                // Discard filter state and the drift estimate from the old rate; the aligner still
                // places the new blocks by their capture timestamps, which fills any outage gap
                // with silence and keeps alignment within the 50 ms budget.
                track.Resampler.Reset();
                track.Drift.Reset();
            }
            track.LastSampleRate = block.SampleRate;
            track.LastTimestampTicks = block.TimestampTicks;
            AnalyzeSamples(track, block);
            int stereoFrames = ChannelConverter.ToStereo(track.RawScratch, block.Channels, block.FrameCount, track.StereoScratch);
            double correction = track.Drift.Update(block.FirstFrame, block.TimestampTicks, Stopwatch.Frequency);
            double rateRatio = AppConstants.SampleRate / (double)block.SampleRate * correction;
            int resampledFrames = track.Resampler.Process(track.StereoScratch, stereoFrames, rateRatio, track.ResampleScratch);
            if (resampledFrames <= 0)
                continue;

            (long silenceFrames, int trimFrames) = track.Aligner.Plan(block.FirstFrame, block.TimestampTicks, block.SampleRate, resampledFrames, isFirstBlock);
            while (silenceFrames > 0)
            {
                int chunk = (int)Math.Min(silenceFrames, AppConstants.SampleRate);
                track.Writer.WriteSilence(chunk);
                track.Aligner.Commit(chunk);
                silenceFrames -= chunk;
            }

            if (trimFrames < resampledFrames)
            {
                int writeFrames = resampledFrames - trimFrames;
                track.Writer.WriteFrames(track.ResampleScratch.AsSpan(trimFrames * 2, writeFrames * 2), writeFrames);
                track.Aligner.Commit(writeFrames);
            }

            LevelReading level = LevelMeter.Measure(track.ResampleScratch.AsSpan(trimFrames * 2, Math.Max(0, resampledFrames - trimFrames) * 2));
            track.LastLevel = level;
            long meterNow = Stopwatch.GetTimestamp();
            track.MeterPeak = Math.Max(DecayPeak(track.MeterPeak, track.MeterPeakTicks, meterNow), level.Peak);
            track.MeterPeakTicks = meterNow;
            if (level.Rms > 0.0005f)
            {
                if (track.Kind == RecordingSourceKind.Microphone)
                    track.MicrophoneDeliveredSound = true;
                track.SilenceWarningIssued = false;
            }
            if (!track.SilenceWarningIssued && !(track.Kind == RecordingSourceKind.Microphone && track.MicrophoneDeliveredSound) && track.Silence.Update(level, Stopwatch.GetTimestamp()))
                IssueSilenceWarning(track);
        }
    }

    private void IssueSilenceWarning(TrackSession track)
    {
        if (track.SilenceWarningIssued)
            return;
        track.SilenceWarningIssued = true;
        string text = track.Kind == RecordingSourceKind.Microphone
            ? $"No audio has been detected from {track.DisplayName} for about {_silenceSeconds:0} seconds. " +
              "Check that the right microphone is selected and not muted, check microphone permission in System Settings, or choose another microphone in Settings."
            : $"No audio has been detected from {track.DisplayName} for about {_silenceSeconds:0} seconds. " +
              "Nothing may be playing, recording permission may have been denied, or the content may be protected (DRM).";
        Message?.Invoke(new RecordingMessage(text, true, track.Kind));
    }

    /// <summary>
    /// Keeps every active track moving along the shared recording clock even when its source delivers
    /// nothing (for example a macOS tap while nothing is playing). Padding stays behind the clock by
    /// the observed delivery lag so late, timestamped blocks are still placed at the right position.
    /// </summary>
    private void PadTracksAlongClock(Session session)
    {
        long now = Stopwatch.GetTimestamp();
        long elapsedTicks = now - session.SegmentAnchorTicks;
        long segmentFrames = (long)Math.Round(elapsedTicks / (double)Stopwatch.Frequency * AppConstants.SampleRate);
        long idleLagFrames = AppConstants.SampleRate * IdlePaddingLagMilliseconds / 1000;
        long streamingLagFrames = AppConstants.SampleRate * StreamingPaddingLagMilliseconds / 1000;
        long silenceFramesThreshold = (long)Math.Round(_silenceSeconds * AppConstants.SampleRate);
        foreach (TrackSession track in session.Tracks)
        {
            // A source that already delivered blocks of this segment places its own audio on the
            // shared anchor; padding ahead of it would swallow delayed audio blocks.
            if (track.HasReceivedBlock)
                continue;
            long lagFrames = track.LastArrivalLagFrames < 0
                ? idleLagFrames
                : Math.Max(streamingLagFrames, track.LastArrivalLagFrames + ArrivalLagMarginFrames);
            long target = track.SegmentStartFrame + Math.Max(0, segmentFrames - lagFrames);
            long padded = target - track.Writer.FrameCount;
            if (padded <= 0)
                continue;
            long missing = padded;
            while (missing > 0)
            {
                int chunk = (int)Math.Min(missing, AppConstants.SampleRate);
                track.Writer.WriteSilence(chunk);
                missing -= chunk;
            }

            track.Aligner.AdvanceTo(track.Writer.FrameCount);
            track.IdlePaddedFrames += padded;
            if (!track.SilenceWarningIssued && !(track.Kind == RecordingSourceKind.Microphone && track.MicrophoneDeliveredSound) && track.IdlePaddedFrames >= silenceFramesThreshold)
                IssueSilenceWarning(track);
        }
    }

    private void PublishStatusIfDue(Session session, bool force)
    {
        long now = Stopwatch.GetTimestamp();
        if (!force && now - session.LastStatusTicks < Stopwatch.Frequency / 10)
            return;
        session.LastStatusTicks = now;
        var tracks = new List<TrackStatus>(session.Tracks.Count);
        foreach (TrackSession track in session.Tracks)
        {
            long dropped = track.Ring.DroppedFrames;
            if (track.Source is IDroppedFrameSource sourceDrops)
                dropped += sourceDrops.DroppedFrames;
            float peak = DecayPeak(track.MeterPeak, track.MeterPeakTicks, now);
            bool isMicrophone = track.Kind == RecordingSourceKind.Microphone;
            tracks.Add(new TrackStatus(
                track.Key,
                track.DisplayName,
                new LevelReading(peak, track.LastLevel.Rms),
                peak <= 0.0005f,
                dropped,
                ZeroSignal: track.IsZeroSignal,
                IsBuiltInMicrophone: isMicrophone ? track.Source.IsBuiltInDevice : null,
                CurrentDeviceName: isMicrophone ? track.Source.CurrentDeviceName : null,
                IsMicrophoneTooLoud: isMicrophone && track.IsMicrophoneTooLoud));
        }

        StatusUpdated?.Invoke(new RecordingStatus(session.Clock.Elapsed, tracks, tracks.Sum(t => t.DroppedFrames), State));
    }

    private const double MeterPeakDecayDbPerSecond = 24;

    private static float DecayPeak(float peak, long peakTicks, long nowTicks)
    {
        if (peak <= 0f || peakTicks <= 0)
            return 0f;
        double seconds = Math.Max(0, (nowTicks - peakTicks) / (double)Stopwatch.Frequency);
        float decayed = (float)(peak * Math.Pow(10, -MeterPeakDecayDbPerSecond * seconds / 20));
        return decayed <= 0.0005f ? 0f : decayed;
    }

    private static void ValidateRequest(RecordingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SaveFolder))
            throw new RecordingFolderUnavailableException("No save folder is configured.");
        if (request.Sources is null || request.Sources.Count == 0)
            throw new ArgumentException("Select at least one audio source (system/app and/or microphone).");
        int scopeCount = request.Sources.Count(s => s.Kind is RecordingSourceKind.System or RecordingSourceKind.Application);
        if (scopeCount > 1)
            throw new ArgumentException("Choose either whole-system audio or one application, not both.");
        if (request.Sources.Count(s => s.Kind == RecordingSourceKind.Microphone) > 1)
            throw new ArgumentException("Only one microphone source can be recorded.");
        foreach (RecordingSourceRequest source in request.Sources)
        {
            if (!Enum.IsDefined(source.Kind))
                throw new ArgumentException("Unknown audio source kind.");
            if (source.Kind == RecordingSourceKind.Application && string.IsNullOrWhiteSpace(source.ApplicationId))
                throw new ArgumentException("Choose an application for single-app capture.");
        }

        if (!Enum.IsDefined(request.Format))
            throw new ArgumentOutOfRangeException(nameof(request), "Unknown recording format.");
        if (!Enum.IsDefined(request.OutputMode))
            throw new ArgumentOutOfRangeException(nameof(request), "Unknown output mode.");
    }

    private static void EnsureWritableFolder(string folder)
    {
        if (!Directory.Exists(folder))
            throw new RecordingFolderUnavailableException($"The save folder does not exist: {folder}. Choose another folder in Settings.");
        string probe = Path.Combine(folder, ".sar-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RecordingFolderUnavailableException($"The save folder is not writable: {folder}. Choose another folder in Settings.", ex);
        }
    }

    private static string DetermineBaseLabel(IReadOnlyList<RecordingSourceRequest> sources)
    {
        RecordingSourceRequest? scope = sources.FirstOrDefault(s => s.Kind is RecordingSourceKind.System or RecordingSourceKind.Application);
        if (scope is null)
            return "microphone";
        if (scope.Kind == RecordingSourceKind.System)
            return "system";
        return FileNames.Slugify(string.IsNullOrWhiteSpace(scope.ApplicationName) ? scope.ApplicationId ?? "app" : scope.ApplicationName!);
    }

    private static string MakeUniqueBase(string folder, string desiredBase, RecordingFormat format)
    {
        string current = desiredBase;
        int suffix = 2;
        while (ExistsAnyVariant(folder, current, format))
        {
            current = $"{desiredBase}_{suffix}";
            suffix++;
        }

        return current;
    }

    private static bool ExistsAnyVariant(string folder, string baseName, RecordingFormat format)
    {
        string[] extensions = [FormatInfo.Extension(format), ".wav", ".mp3", ".opus"];
        foreach (string extension in extensions)
        {
            if (File.Exists(Path.Combine(folder, baseName + extension)) ||
                File.Exists(Path.Combine(folder, baseName + extension + ".part")) ||
                File.Exists(Path.Combine(folder, baseName + extension + ".mixpart")))
                return true;
        }

        return false;
    }

    private static TrackSession CreateTrackSession(string key, string displayName, IAudioSource source, WavWriter writer, RecordingRequest request, double silenceSeconds)
    {
        AudioStreamFormat format = source.Format;
        if (format.SampleRate < 8_000 || format.SampleRate > 192_000 || format.Channels is < 1 or > 2)
            throw new CaptureUnavailableException($"The backend reported an unsupported capture format for {displayName}: {format.SampleRate} Hz, {format.Channels} channels.", source.Kind);
        int minimumFrames = Math.Max(format.SampleRate, (int)((long)format.SampleRate * Math.Max(500, request.MinimumBufferMillisecondsOrDefault()) / 1000));
        int capacity = NextPowerOfTwo(minimumFrames * format.Channels);
        var ring = new CaptureRingBuffer(capacity, 1024);
        int rawCapacity = capacity;
        int stereoScratchFloats = rawCapacity;
        double maxRatio = Math.Max(1.0, AppConstants.SampleRate / 8_000.0) * 1.01;
        int resampledFrames = (int)Math.Ceiling(rawCapacity / 2.0 * maxRatio) + 128;
        return new TrackSession(key, displayName, source, writer, ring, silenceSeconds)
        {
            RawScratch = new float[rawCapacity],
            StereoScratch = new float[stereoScratchFloats],
            ResampleScratch = new float[resampledFrames * 2],
        };
    }

    private static int NextPowerOfTwo(int value)
    {
        int result = 1;
        while (result < value)
            result <<= 1;
        return result;
    }

    private static string CombineMessages(string first, string? second)
    {
        string head = first.Trim().TrimEnd('.') + ".";
        if (string.IsNullOrWhiteSpace(second))
            return head;
        string tail = second.Trim();
        if (string.IsNullOrWhiteSpace(tail.TrimEnd('.'))
            || head.Contains(tail.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            || tail.Contains(head.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
            return head;
        return head + " " + tail;
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        Session? session = _session;
        if (session is not null)
        {
            // Disposing an active engine is an app exit without Stop (crash, kill, OS termination):
            // keep the pending manifest and track files for crash repair instead of racing a
            // finalization that a dying process would cut short or delete half-finished files.
            session.AbandonForRecovery = true;
            session.StopRequested = true;
            session.WakeEvent.Set();
            try
            {
                await session.Completion.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        _lifecycle.Dispose();
    }

    private sealed class WorkerOutcome(Exception? error, Exception? reported, bool hadWritableAudio)
    {
        public Exception? Error { get; } = error;
        public Exception? Reported { get; } = reported;
        public bool HadWritableAudio { get; } = hadWritableAudio;
    }

    private sealed class Session
    {
        public Session(RecordingRequest request, DateTimeOffset startedLocal)
        {
            Request = request;
            StartedLocal = startedLocal;
            Manifest = new RecordingManifest
            {
                StartedAt = startedLocal,
                SaveFolder = Path.GetFullPath(request.SaveFolder),
                Format = request.Format,
                OutputMode = request.OutputMode,
                BitrateKbps = request.Format == RecordingFormat.Mp3 ? request.Mp3BitrateKbps : request.OpusBitrateKbps,
            };
        }

        public RecordingRequest Request { get; }
        public DateTimeOffset StartedLocal { get; }
        public RecordingManifest Manifest { get; }
        public volatile bool AbandonForRecovery;
        public PendingRecordingStore Store { get; set; } = null!;
        public string ManifestPath { get; set; } = "";
        public DiskFlushCoordinator? Flusher { get; set; }
        public long NextRegularFlushTicks;
        public List<TrackSession> Tracks { get; } = [];
        public CancellationTokenSource Cancellation { get; } = new();
        public Stopwatch Clock { get; } = new();
        public Thread WorkerThread { get; set; } = null!;
        public ManualResetEventSlim WakeEvent { get; } = new(false);
        public TaskCompletionSource<RecordingResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(SourceFault Fault, RecordingSourceKind SourceKind)> Faults { get; } = new();
        public TaskCompletionSource? PauseAck { get; set; }
        public TaskCompletionSource? ResumeAck { get; set; }
        public volatile bool PauseRequested;
        public volatile bool ResumeRequested;
        public volatile bool StopRequested;
        public volatile bool IsPaused;
        public string? FaultMessage { get; set; }
        public long SegmentAnchorTicks;
        public TimeSpan SegmentStartElapsed;
        public long LastStatusTicks;
        public long LastDiskCheckTicks;
        public bool DiskWarningIssued;
        public bool DiskStopRequested;
    }

    private sealed class TrackSession
    {
        public TrackSession(string key, string displayName, IAudioSource source, WavWriter writer, CaptureRingBuffer ring, double silenceSeconds)
        {
            Key = key;
            DisplayName = displayName;
            Source = source;
            Writer = writer;
            Ring = ring;
            Silence = new SilenceDetector(silenceSeconds);
        }

        public string Key { get; }
        public string DisplayName { get; }
        public RecordingSourceKind Kind => Source.Kind;
        public IAudioSource Source { get; }
        public WavWriter Writer { get; }
        public CaptureRingBuffer Ring { get; }
        public StreamingResampler Resampler { get; } = new();
        public DriftCorrector Drift { get; } = new(48_000);
        public TimelineAligner Aligner { get; } = new(Stopwatch.Frequency);
        public SilenceDetector Silence { get; }
        public float[] RawScratch { get; init; } = [];
        public float[] StereoScratch { get; init; } = [];
        public float[] ResampleScratch { get; init; } = [];
        public bool NeedRebase { get; set; }
        public long SegmentStartFrame { get; set; }
        public bool SilenceWarningIssued { get; set; }
        public bool MicrophoneDeliveredSound { get; set; }
        public double ZeroSignalSeconds { get; set; }
        public bool IsZeroSignal { get; set; }
        public bool ZeroWarningIssued { get; set; }
        public long LoudIgnoreFrames { get; set; } = -1;
        public int LoudWindowFrames { get; set; }
        public int LoudWindowClippedFrames { get; set; }
        public int LoudWindowTargetFrames { get; set; }
        public ushort LoudWindowMask { get; set; }
        public bool IsMicrophoneTooLoud { get; set; }
        public bool LoudWarningIssued { get; set; }
        public string? LoudDeviceName { get; set; }
        public long LastTimestampTicks { get; set; } = long.MinValue;
        public int LastSampleRate { get; set; }
        public long LastArrivalLagFrames { get; set; } = -1;
        public bool HasReceivedBlock { get; set; }
        public long IdlePaddedFrames { get; set; }
        public LevelReading LastLevel { get; set; }
        public float MeterPeak { get; set; }
        public long MeterPeakTicks { get; set; }
        public object StartGate { get; } = new();
        public TaskCompletionSource StartReturned { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? StartTask { get; set; }
        public bool StopRequestedWhileStarting { get; set; }
        public bool DisposeRequested { get; set; }
        public bool StartFinished { get; set; }
        public bool StartFailed { get; set; }
    }
}

internal static class RecordingRequestExtensions
{
    public static int MinimumBufferMillisecondsOrDefault(this RecordingRequest request) => 2_000;
}
