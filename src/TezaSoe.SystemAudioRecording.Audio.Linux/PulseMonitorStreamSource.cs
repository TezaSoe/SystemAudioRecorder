using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>
/// Single-app capture on PulseAudio that monitors the app's sink-inputs directly with
/// "parec --monitor-stream=INDEX --device=&lt;sink&gt;.monitor". Nothing is rerouted, so a crash cannot leave the
/// user's audio on a private sink. Every sink-input of the app (including ones opened after Start) is monitored and
/// mixed. When the app stops playing or closes a stream the track continues with silence; it ends only after the
/// app process has exited (R19).
/// </summary>
public sealed class PulseMonitorStreamSource : IAudioSource, IDroppedFrameSource
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int ChunkFrames = 960; // 20 ms

    private const int DiscoveryIntervalMs = 250;
    private const int RestartThrottleMs = 1_000;
    private const int AppExitGraceMs = 1_500;
    private const int DiscoveryFailureLimit = 4;
    private readonly JitterBufferPolicy _jitterPolicy = new(SampleRate, ChunkFrames);
    /// <summary>Monitor chunks dropped to keep the playout delay bounded, for the user-facing counter.</summary>
    public long DroppedChunkCount => _jitterPolicy.DroppedChunks;
    public long DroppedFrames => _jitterPolicy.DroppedChunks * ChunkFrames;

    private readonly PulseClient _pulse;
    private readonly string _parecPath;
    private readonly string _appKey;
    private readonly object _gate = new();
    private readonly Dictionary<int, MonitoredStream> _streams = [];
    private readonly Dictionary<int, string> _sinkNames = [];
    private readonly Dictionary<int, long> _lastAttemptTicks = [];
    private readonly HashSet<int> _knownPids = [];
    private CancellationTokenSource? _cancellation;
    private Thread? _pacingThread;
    private Task? _discoveryTask;
    private IAudioSink? _sink;
    private long _startTicks;
    private long _framePosition;
    private volatile bool _running;
    private volatile string? _lastStreamError;
    private int _faultRaised;

    public PulseMonitorStreamSource(PulseClient pulse, string parecPath, string appKey, string displayName)
    {
        _pulse = pulse;
        _parecPath = parecPath;
        _appKey = appKey;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? appKey : displayName;
    }

    public string Id => "pulse-app:" + _appKey;
    public string DisplayName { get; }
    public RecordingSourceKind Kind => RecordingSourceKind.Application;
    public AudioStreamFormat Format => new(SampleRate, Channels);
    public bool IsRunning => _running;
    public event Action<SourceFault>? Faulted;

    public void Start(IAudioSink sink)
    {
        // The engine anchors the recording at Start, before any source start; stamping the first
        // chunk from the same moment keeps discovery time from shifting this track later.
        long startEntryTicks = Stopwatch.GetTimestamp();
        CancellationTokenSource cancellation;
        lock (_gate)
        {
            if (_running || _cancellation is not null)
                return;

            cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _sink = sink;
            _framePosition = 0;
        }

        // The initial discovery runs outside the lock: its continuations and the reader threads take the lock.
        try
        {
            var (matches, _) = SyncStreamsAsync(cancellation.Token).GetAwaiter().GetResult();
            if (matches == 0)
            {
                throw new CaptureUnavailableException(
                    $"'{_appKey}' is not playing audio right now. Start playback in the app, refresh the list, and try again.");
            }
        }
        catch (Exception ex) when (ex is not CaptureUnavailableException)
        {
            FailStart(cancellation);
            throw new CaptureUnavailableException($"Could not start single-app capture for '{_appKey}': {ex.Message}", ex);
        }
        catch (CaptureUnavailableException)
        {
            FailStart(cancellation);
            throw;
        }

        lock (_gate)
        {
            // The timeline origin is the start of Start, shared with the engine's segment anchor;
            // discovery spawns several pactl processes before pacing starts and is not part of it.
            _startTicks = startEntryTicks;
            foreach (MonitoredStream stream in _streams.Values)
                stream.TimelineStartTicks = _startTicks;
            _running = true;
            CancellationToken token = cancellation.Token;
            _pacingThread = new Thread(() => PaceLoop(sink, token)) { IsBackground = true, Name = "sar-monitor-pace" };
            _pacingThread.Start();
            _discoveryTask = Task.Run(() => DiscoveryLoopAsync(token), CancellationToken.None);
        }
    }

    private void FailStart(CancellationTokenSource cancellation)
    {
        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        DisposeStreams();
        lock (_gate)
        {
            _cancellation = null;
            _sink = null;
        }

        cancellation.Dispose();
    }

    public void Stop()
    {
        CancellationTokenSource? cancellation;
        Thread? pacing;
        Task? discovery;
        lock (_gate)
        {
            if (!_running && _cancellation is null)
                return;
            _running = false;
            cancellation = _cancellation;
            pacing = _pacingThread;
            discovery = _discoveryTask;
            _cancellation = null;
            _pacingThread = null;
            _discoveryTask = null;
        }

        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        StopStreams();
        try { pacing?.Join(TimeSpan.FromSeconds(2)); } catch (ThreadStateException) { }
        if (discovery is not null && Task.CurrentId != discovery.Id)
        {
            try { discovery.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        }
        DisposeStreams();
        cancellation?.Dispose();
        lock (_gate)
        {
            _sink = null;
            _sinkNames.Clear();
            _knownPids.Clear();
            _lastAttemptTicks.Clear();
        }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    private void PaceLoop(IAudioSink sink, CancellationToken token)
    {
        float[] mix = new float[ChunkFrames * Channels];
        long framePosition = 0;
        long pacingStartTicks = Stopwatch.GetTimestamp();
        long prebufferTicks = (long)Math.Round(_jitterPolicy.PrebufferMs * Stopwatch.Frequency / 1000);
        // Playout starts one prebuffer after pacing starts (the end of discovery), so the first
        // chunk plays only after the target 100 ms of audio has queued up. The capture timeline
        // itself starts at Start, before discovery, and is not affected by this warm-up window.
        long playoutAnchorTicks = pacingStartTicks + prebufferTicks;
        long nextDue = playoutAnchorTicks;
        long chunkTicks = (long)Math.Round(ChunkFrames * (double)Stopwatch.Frequency / SampleRate);
        long? lastCaptureTicks = null;

        // Jitter prebuffer: wait for every active stream to accumulate the target 100 ms of audio.
        // A stream that has started producing audio gets the 200 ms maximum delay to fill the
        // prebuffer; with no audio at all playout starts after a bounded wait rather than hanging.
        long warmUpDeadlineTicks = pacingStartTicks + (long)Math.Round(_jitterPolicy.MaxDelayMs * Stopwatch.Frequency / 1000);
        long warmUpDeadlineForStreams = warmUpDeadlineTicks;
        while (!token.IsCancellationRequested)
        {
            bool allWarmed;
            bool anyData = false;
            lock (_gate)
            {
                allWarmed = _streams.Values.All(s => s.Jitter.WarmedUp || s.Completed);
                // A stream that has begun producing audio gets the full maximum delay to fill the
                // prebuffer. Starting playout mid-prefill makes the arriving burst overflow the
                // queue and drops chunks that were never played.
                foreach (MonitoredStream s in _streams.Values)
                {
                    if (s.Completed || s.FirstChunkTicks == 0)
                        continue;
                    anyData = true;
                    if (!s.Jitter.WarmedUp)
                        warmUpDeadlineForStreams = Math.Max(warmUpDeadlineForStreams,
                            s.FirstChunkTicks + (long)Math.Round(_jitterPolicy.MaxDelayMs * Stopwatch.Frequency / 1000));
                }
            }
            if (allWarmed)
                break;
            // Before any stream has produced audio, allow up to a second for the capture processes
            // to start so a burst arriving just after the prebuffer window is not split by playout.
            if (!anyData)
                warmUpDeadlineForStreams = Math.Max(warmUpDeadlineForStreams, pacingStartTicks + Stopwatch.Frequency);
            long warmNow = Stopwatch.GetTimestamp();
            if (warmNow >= warmUpDeadlineForStreams)
                break;
            Thread.Sleep(2);
        }
        long warmedAtTicks = Stopwatch.GetTimestamp();
        if (warmedAtTicks > playoutAnchorTicks)
        {
            playoutAnchorTicks = warmedAtTicks;
            nextDue = playoutAnchorTicks;
        }

        while (!token.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (now < nextDue)
            {
                long remainingMs = (nextDue - now) * 1000 / Stopwatch.Frequency;
                Thread.Sleep((int)Math.Clamp(remainingMs, 1, 5));
                continue;
            }

            // If the thread was starved, re-anchor playout instead of emitting a burst. Capture
            // timestamps stay on the original timeline so chunk drops show up as timestamp gaps.
            if ((now - nextDue) * 1000 > Stopwatch.Frequency * 150)
            {
                playoutAnchorTicks = now - (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
                nextDue = now;
            }

            Array.Clear(mix);
            MonitoredStream[] streams;
            lock (_gate)
                streams = [.. _streams.Values];
            long scheduledPlayoutTicks = playoutAnchorTicks + (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
            long? captureTimestamp = null;
            List<(StampedChunk Play, bool Live)> plays = [];
            foreach (MonitoredStream stream in streams)
            {
                // The bounded queue drops the oldest chunks only when a burst would exceed the
                // 200 ms maximum delay; anything still queued is playable.
                if (!stream.Jitter.TryDequeue(out StampedChunk? play) || play is null)
                    continue;
                if (stream.TimelineStartTicks == long.MinValue)
                {
                    // A stream discovered mid-recording plays live on the timeline the other
                    // streams are already on. Its prefill backlog and any chunks its queue dropped
                    // are pre-join audio, so its chunk index must not shift the shared timestamp.
                    plays.Add((play, true));
                    continue;
                }
                long chunkCaptureTicks = stream.TimelineStartTicks + play.Index * chunkTicks;
                captureTimestamp = captureTimestamp is null
                    ? chunkCaptureTicks
                    : (captureTimestamp.Value + chunkCaptureTicks) / 2;
                plays.Add((play, false));
            }

            long timelineOriginTicks = long.MaxValue;
            foreach (MonitoredStream stream in streams)
            {
                if (stream.TimelineStartTicks != long.MinValue)
                    timelineOriginTicks = Math.Min(timelineOriginTicks, stream.TimelineStartTicks);
            }

            long liveCaptureTicks = captureTimestamp
                ?? (lastCaptureTicks is { } last
                    ? last + chunkTicks
                    : timelineOriginTicks != long.MaxValue ? timelineOriginTicks : scheduledPlayoutTicks - prebufferTicks);
            bool anyLive = false;
            foreach ((StampedChunk play, bool live) in plays)
            {
                if (live)
                    anyLive = true;
                for (int i = 0; i < mix.Length; i++)
                    mix[i] += play.Samples[i];
            }
            if (anyLive && captureTimestamp is null)
                captureTimestamp = liveCaptureTicks;

            for (int i = 0; i < mix.Length; i++)
                mix[i] = mix[i] > 1f ? 1f : mix[i] < -1f ? -1f : mix[i];

            long timestamp = captureTimestamp ?? liveCaptureTicks;
            lastCaptureTicks = timestamp;
            sink.Write(mix, framePosition, timestamp, SampleRate, Channels);
            framePosition += ChunkFrames;
            _framePosition = framePosition;
            nextDue = playoutAnchorTicks + (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
        }
    }

    private async Task DiscoveryLoopAsync(CancellationToken token)
    {
        int failures = 0;
        long deadSince = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(DiscoveryIntervalMs, token).ConfigureAwait(false);
                (int matches, IReadOnlyList<PulseSinkInput> inputs) = await SyncStreamsAsync(token).ConfigureAwait(false);
                failures = 0;

                if (matches > 0 || AnyKnownPidAlive())
                {
                    deadSince = 0;
                    continue;
                }

                if (deadSince == 0)
                {
                    deadSince = Stopwatch.GetTimestamp();
                }
                else if ((Stopwatch.GetTimestamp() - deadSince) * 1000 >= (long)AppExitGraceMs * Stopwatch.Frequency)
                {
                    RaiseFault(new SourceFault(
                        FaultKind.AppExited,
                        $"'{_appKey}' exited. The recording was stopped cleanly and the file was kept.",
                        IsTerminal: true));
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                if (failures >= DiscoveryFailureLimit)
                {
                    RaiseFault(new SourceFault(
                        FaultKind.Other,
                        $"Lost contact with the sound server while recording '{_appKey}': {ex.Message}. The recording was stopped cleanly and the file was kept.",
                        IsTerminal: true));
                    return;
                }
            }
        }
    }

    private async Task<(int Matches, IReadOnlyList<PulseSinkInput> Inputs)> SyncStreamsAsync(CancellationToken token)
    {
        IReadOnlyList<PulseSinkInput>? inputs = await _pulse.ListSinkInputsAsync(token).ConfigureAwait(false);
        if (inputs is null)
            throw new IOException("pactl list sink-inputs failed.");
        List<PulseSinkInput> matches = inputs.Where(i => i.AppKey == _appKey).ToList();
        IReadOnlyList<PulseSink>? sinks = await _pulse.ListSinksAsync(token).ConfigureAwait(false);
        if (sinks is null)
            throw new IOException("pactl list sinks failed.");

        List<MonitoredStream> completed;
        lock (_gate)
        {
            _sinkNames.Clear();
            foreach (PulseSink sink in sinks)
                _sinkNames[sink.Index] = sink.Name;
            foreach (PulseSinkInput match in matches)
            {
                if (match.ProcessId is int pid)
                    _knownPids.Add(pid);
            }

            var present = new HashSet<int>(matches.Select(m => m.Index));
            var byIndex = matches.ToDictionary(m => m.Index);
            completed = [];
            foreach ((int index, MonitoredStream stream) in _streams.ToList())
            {
                bool moved = byIndex.TryGetValue(index, out PulseSinkInput? match)
                    && (stream.SinkIndex != match.Sink
                        || !_sinkNames.TryGetValue(match.Sink, out string? currentSink)
                        || stream.MonitorDevice != currentSink + ".monitor");
                if (!present.Contains(index) || stream.Completed || moved)
                {
                    _streams.Remove(index);
                    completed.Add(stream);
                    if (moved)
                        _lastAttemptTicks.Remove(index);
                }
            }
        }

        foreach (MonitoredStream stream in completed)
            stream.Dispose();

        foreach (PulseSinkInput match in matches)
        {
            if (IsMonitored(match.Index))
                continue;
            string monitorDevice;
            lock (_gate)
            {
                if (!_sinkNames.TryGetValue(match.Sink, out string? sinkName))
                    continue;
                long now = Stopwatch.GetTimestamp();
                if (_lastAttemptTicks.TryGetValue(match.Index, out long last) && (now - last) * 1000 < (long)RestartThrottleMs * Stopwatch.Frequency)
                    continue;
                _lastAttemptTicks[match.Index] = now;
                monitorDevice = sinkName + ".monitor";
            }

            TryStartStream(match.Index, match.Sink, monitorDevice, token);
        }

        return (matches.Count, inputs);
    }

    private bool IsMonitored(int index)
    {
        lock (_gate)
            return _streams.ContainsKey(index);
    }

    private bool AnyKnownPidAlive()
    {
        int[] pids;
        lock (_gate)
            pids = [.. _knownPids];
        return ProcessLiveness.AnyAlive(pids);
    }

    private void TryStartStream(int index, int sinkIndex, string monitorDevice, CancellationToken token)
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
                     $"--device={monitorDevice}", $"--monitor-stream={index}", "--format=s16le", $"--rate={SampleRate}",
                     $"--channels={Channels}", "--raw", "--latency-msec=20", "--client-name=SystemAudioRecording",
                 })
            startInfo.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _lastStreamError = $"Could not start parec ({_parecPath}): {ex.Message}";
            return;
        }

        long timelineStartTicks;
        lock (_gate)
            timelineStartTicks = _running ? long.MinValue : _startTicks;
        var stream = new MonitoredStream(index, sinkIndex, monitorDevice, process, new MonitorJitterBuffer(_jitterPolicy), timelineStartTicks);
        stream.StderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        lock (_gate)
            _streams[index] = stream;
        stream.ReaderThread = new Thread(() => ReadLoop(stream, token)) { IsBackground = true, Name = $"sar-monitor-read-{index}" };
        stream.ReaderThread.Start();
    }

    private void ReadLoop(MonitoredStream stream, CancellationToken token)
    {
        int bytesPerChunk = ChunkFrames * Channels * 2;
        byte[] buffer = new byte[bytesPerChunk];
        try
        {
            Stream output = stream.Process.StandardOutput.BaseStream;
            while (!token.IsCancellationRequested)
            {
                int filled = 0;
                while (filled < bytesPerChunk)
                {
                    int read = output.Read(buffer, filled, bytesPerChunk - filled);
                    if (read <= 0)
                        break;
                    filled += read;
                }

                if (filled < bytesPerChunk)
                    break;

                bool wasEmpty = stream.Jitter.Count == 0;
                var chunk = new StampedChunk(stream.ChunksRead, new float[ChunkFrames * Channels]);
                for (int i = 0; i < chunk.Samples.Length; i++)
                {
                    short sample = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i * 2, 2));
                    chunk.Samples[i] = sample / 32768f;
                }
                if (stream.FirstChunkTicks == 0)
                    stream.FirstChunkTicks = Stopwatch.GetTimestamp();
                stream.ChunksRead++;

                if (wasEmpty && _running)
                    _jitterPolicy.OnLateChunk();
                // Overflow beyond the delay bound drops the oldest chunk, counted in the policy.
                stream.Jitter.Enqueue(chunk);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            stream.Completed = true;
            try
            {
                if (stream.StderrTask is not null && stream.StderrTask.Wait(TimeSpan.FromMilliseconds(150)))
                {
                    string error = stream.StderrTask.Result.Trim();
                    if (error.Length > 0)
                        _lastStreamError = error;
                }
            }
            catch (AggregateException)
            {
            }
        }
    }

    private void StopStreams()
    {
        MonitoredStream[] streams;
        lock (_gate)
        {
            streams = [.. _streams.Values];
            _streams.Clear();
        }

        foreach (MonitoredStream stream in streams)
            stream.Dispose();
    }

    private void DisposeStreams()
    {
        MonitoredStream[] streams;
        lock (_gate)
        {
            streams = [.. _streams.Values];
            _streams.Clear();
        }

        foreach (MonitoredStream stream in streams)
            stream.Dispose();
    }

    private void RaiseFault(SourceFault fault)
    {
        if (Interlocked.Exchange(ref _faultRaised, 1) != 0)
            return;
        Faulted?.Invoke(fault);
    }

    private sealed class MonitoredStream : IDisposable
    {
        private int _disposed;

        public MonitoredStream(int index, int sinkIndex, string monitorDevice, Process process, MonitorJitterBuffer jitter, long timelineStartTicks)
        {
            Index = index;
            SinkIndex = sinkIndex;
            MonitorDevice = monitorDevice;
            Process = process;
            Jitter = jitter;
            TimelineStartTicks = timelineStartTicks;
        }

        public int Index { get; }
        public int SinkIndex { get; }
        public string MonitorDevice { get; }
        public Process Process { get; }
        public MonitorJitterBuffer Jitter { get; }
        /// <summary>Capture-clock timestamp of this stream's first chunk (index 0); unset for late streams.</summary>
        public long TimelineStartTicks { get; set; }
        /// <summary>Chunks read from parec so far; the newest queued chunk has index ChunksRead - 1.</summary>
        public long ChunksRead;
        /// <summary>Stopwatch timestamp when this stream's first chunk arrived; 0 until then.</summary>
        public long FirstChunkTicks;
        public Thread? ReaderThread { get; set; }
        public Task<string>? StderrTask { get; set; }
        public volatile bool Completed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                if (!Process.HasExited)
                    Process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }

            try { ReaderThread?.Join(TimeSpan.FromMilliseconds(500)); } catch (ThreadStateException) { }
            Process.Dispose();
        }
    }
}
