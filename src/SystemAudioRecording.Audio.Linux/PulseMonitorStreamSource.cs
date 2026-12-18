using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Audio.Linux;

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
    private readonly JitterBufferPolicy _jitterPolicy = new(SampleRate, ChunkFrames, prebufferMs: 40, maxDelayMs: 50);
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
            _startTicks = Stopwatch.GetTimestamp();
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
        long nextDue = _startTicks;
        // Jitter prebuffer: wait for the first chunks of every active stream (bounded) before the
        // first tick, so a slightly late first chunk never becomes permanent extra delay.
        long warmUpDeadline = _startTicks + (long)(_jitterPolicy.PrebufferMs * Stopwatch.Frequency / 1000);
        while (!token.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (now < warmUpDeadline)
            {
                bool allWarmed;
                lock (_gate)
                    allWarmed = _streams.Values.All(s => s.Jitter.WarmedUp || s.Completed);
                if (allWarmed)
                    warmUpDeadline = now;
                else
                {
                    Thread.Sleep(2);
                    continue;
                }
            }
            if (now < nextDue)
            {
                long remainingMs = (nextDue - now) * 1000 / Stopwatch.Frequency;
                Thread.Sleep((int)Math.Clamp(remainingMs, 1, 5));
                continue;
            }

            // If the thread was starved, re-anchor instead of emitting a burst.
            if ((now - nextDue) * 1000 > Stopwatch.Frequency * 150)
            {
                _startTicks = now - (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
            }

            Array.Clear(mix);
            MonitoredStream[] streams;
            lock (_gate)
                streams = [.. _streams.Values];
            foreach (MonitoredStream stream in streams)
            {
                // A chunk dequeued while a burst was still arriving would play several ticks late;
                // that is the delay R6 forbids. Drop chunks older than the bound relative to the
                // newest arrival instead of playing them late (counted). The bound is two chunks
                // of spread (newest vs oldest = MaxQueuedChunks + in-flight chunk), so anything
                // further behind is discarded rather than delayed.
                while (stream.Jitter.TryPeek(out StampedChunk? pending) &&
                       stream.ChunksRead - 1 - pending.Index > 1)
                {
                    stream.Jitter.TryDequeue(out _);
                    _jitterPolicy.AddDropped(1);
                }
                if (!stream.Jitter.TryDequeue(out StampedChunk? play) || play is null)
                    continue;
                for (int i = 0; i < mix.Length; i++)
                    mix[i] += play.Samples[i];
            }

            for (int i = 0; i < mix.Length; i++)
                mix[i] = mix[i] > 1f ? 1f : mix[i] < -1f ? -1f : mix[i];

            long timestamp = _startTicks + (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
            sink.Write(mix, framePosition, timestamp, SampleRate, Channels);
            framePosition += ChunkFrames;
            _framePosition = framePosition;
            nextDue = _startTicks + (long)(framePosition * (double)Stopwatch.Frequency / SampleRate);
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
        IReadOnlyList<PulseSinkInput> inputs = await _pulse.ListSinkInputsAsync(token).ConfigureAwait(false);
        List<PulseSinkInput> matches = inputs.Where(i => i.AppKey == _appKey).ToList();
        IReadOnlyList<PulseSink> sinks = await _pulse.ListSinksAsync(token).ConfigureAwait(false);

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
            completed = [];
            foreach ((int index, MonitoredStream stream) in _streams.ToList())
            {
                if (!present.Contains(index) || stream.Completed)
                {
                    _streams.Remove(index);
                    completed.Add(stream);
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

            TryStartStream(match.Index, monitorDevice, token);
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

    private void TryStartStream(int index, string monitorDevice, CancellationToken token)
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

        var stream = new MonitoredStream(index, process, new MonitorJitterBuffer(_jitterPolicy));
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

        public MonitoredStream(int index, Process process, MonitorJitterBuffer jitter)
        {
            Index = index;
            Process = process;
            Jitter = jitter;
        }

        public int Index { get; }
        public Process Process { get; }
        public MonitorJitterBuffer Jitter { get; }
        /// <summary>Chunks read from parec so far; the newest queued chunk has index ChunksRead - 1.</summary>
        public long ChunksRead;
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
