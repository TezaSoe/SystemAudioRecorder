using System.Diagnostics;
using System.Buffers.Binary;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>
/// Reads raw 48 kHz stereo s16le audio from a parec child process into the non-blocking capture ring.
/// The blocking pipe read happens on a dedicated capture thread, never on the recording worker.
/// </summary>
public sealed class ParecAudioSource : IAudioSource
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int ChunkFrames = 960; // 20 ms

    private readonly string _parecPath;
    private readonly string _device;
    private readonly Func<CancellationToken, Task<string?>>? _livenessCheck;
    private readonly object _gate = new();
    private Process? _process;
    private CancellationTokenSource? _cancellation;
    private Task? _readerTask;
    private Task? _monitorTask;
    private volatile bool _running;
    private long _firstFrame;
    private long _lastArrivalTicks;
    private long _lastTimestampTicks;
    private long _smoothedDeltaTicks;
    private int _outsideRateCount;
    private bool _hasArrival;

    public ParecAudioSource(string parecPath, string device, RecordingSourceKind kind, string id, string displayName, Func<CancellationToken, Task<string?>>? livenessCheck = null)
    {
        _parecPath = parecPath;
        _device = device;
        Kind = kind;
        Id = id;
        DisplayName = displayName;
        _livenessCheck = livenessCheck;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public RecordingSourceKind Kind { get; }
    public AudioStreamFormat Format => new(SampleRate, Channels);
    public bool IsRunning => _running;
    public event Action<SourceFault>? Faulted;

    public void Start(IAudioSink sink)
    {
        lock (_gate)
        {
            if (_running)
                return;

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
                         $"--device={_device}", "--format=s16le", $"--rate={SampleRate}", $"--channels={Channels}", "--raw", "--latency-msec=20", "--client-name=SystemAudioRecording",
                     })
                startInfo.ArgumentList.Add(argument);

            Process process;
            try
            {
                process = new Process { StartInfo = startInfo };
                if (!process.Start())
                    throw new InvalidOperationException("parec could not be started.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new CaptureUnavailableException($"Could not start parec ({_parecPath}): {ex.Message}. Install pulseaudio-utils.", ex);
            }

            _process = process;
            _cancellation = new CancellationTokenSource();
            _firstFrame = 0;
            _lastArrivalTicks = 0;
            _lastTimestampTicks = 0;
            _smoothedDeltaTicks = 0;
            _outsideRateCount = 0;
            _hasArrival = false;
            _running = true;
            CancellationToken token = _cancellation.Token;
            _readerTask = Task.Factory.StartNew(() => ReadLoop(process, sink, token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _monitorTask = Task.Run(() => MonitorLoop(process, token));
        }
    }

    public void Stop()
    {
        Process? process;
        CancellationTokenSource? cancellation;
        Task? reader;
        Task? monitor;
        lock (_gate)
        {
            if (!_running && _process is null)
                return;
            _running = false;
            process = _process;
            cancellation = _cancellation;
            reader = _readerTask;
            monitor = _monitorTask;
            _process = null;
            _cancellation = null;
            _readerTask = null;
            _monitorTask = null;
        }

        cancellation?.Cancel();
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        try { reader?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        try { monitor?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        cancellation?.Dispose();
        process?.Dispose();
    }

    private void ReadLoop(Process process, IAudioSink sink, CancellationToken cancellationToken)
    {
        byte[] byteBuffer = new byte[ChunkFrames * Channels * 2];
        float[] floatBuffer = new float[ChunkFrames * Channels];
        Stream stdout = process.StandardOutput.BaseStream;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int filled = 0;
                while (filled < byteBuffer.Length)
                {
                    int read = stdout.Read(byteBuffer, filled, byteBuffer.Length - filled);
                    if (read == 0)
                        break;
                    filled += read;
                }

                if (filled == 0)
                    break;
                int frames = filled / (Channels * 2);
                if (frames == 0)
                    continue;
                int samples = frames * Channels;
                for (int i = 0; i < samples; i++)
                    floatBuffer[i] = BinaryPrimitives.ReadInt16LittleEndian(byteBuffer.AsSpan(i * 2, 2)) / 32768f;

                long timestamp = NextTimestamp(frames);
                sink.Write(floatBuffer.AsSpan(0, samples), _firstFrame, timestamp, SampleRate, Channels);
                _firstFrame += frames;
            }

            if (!cancellationToken.IsCancellationRequested && _running)
            {
                string detail = "";
                try
                {
                    if (process.WaitForExit(500))
                        detail = process.StandardError.ReadToEnd().Trim();
                }
                catch (InvalidOperationException)
                {
                }

                RaiseFault(new SourceFault(FaultKind.Other, "Audio capture from the sound server ended unexpectedly." + (detail.Length > 0 ? " " + detail : ""), true));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!cancellationToken.IsCancellationRequested && _running)
                RaiseFault(new SourceFault(FaultKind.Other, "Audio capture from the sound server failed: " + ex.Message, true, ex));
        }
    }

    /// <summary>
    /// Real monotonic arrival time of the chunk, smoothed for scheduler jitter and corrected for the
    /// pipeline latency, so that gaps (stalls, slow delivery) show up as timestamp gaps and the
    /// aligner can insert matching silence. The frame count alone can never reveal a gap.
    /// The smoother is an EMA of arrival time, and a real discontinuity (stall) re-anchors the
    /// smoother instead of being slowly averaged away. The first chunk is stamped at its arrival:
    /// process start-up and sound-server buffering happen before any audio exists, so including them
    /// would make timestamp span longer than the wall time over which the chunks arrived. The engine
    /// rebases the track to the shared recording origin, adding leading silence for that start-up.
    /// </summary>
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
            return arrival;
        }

        long rawDelta = arrival - _lastArrivalTicks;
        long advance;
        // A jump far larger than a chunk is a real gap (stall, lost data): take it whole so the
        // aligner inserts matching silence, and restart the interval estimate so the gap does not
        // leak into later chunks.
        long gapThreshold = Math.Max((long)(DiscontinuitySeconds * Stopwatch.Frequency), nominalDelta * 3);
        if (rawDelta > gapThreshold)
        {
            advance = rawDelta;
            _smoothedDeltaTicks = 0;
            _outsideRateCount = 0;
        }
        else
        {
            _smoothedDeltaTicks = _smoothedDeltaTicks <= 0
                ? rawDelta
                : _smoothedDeltaTicks + (long)((rawDelta - _smoothedDeltaTicks) * TimestampSmoothingAlpha);

            // Below the dead-band the difference is scheduler jitter and chunk generation overhead, not
            // clock drift: keep the capture sample clock authoritative so small transport wobble does
            // not break phase continuity (a timestamp a couple of ms ahead of every chunk makes the
            // aligner insert a 2-3 ms silence gap between chunks, chopping the audio). A rate outside
            // the dead-band held for SustainedDeviationSeconds (a source delivering well slower or
            // faster than real time) moves the timeline with the arrival clock; one slow burst is not
            // enough to switch.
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

        // Audio already in this chunk spans at least its own duration, so the timestamp must not fall
        // behind the previous timestamp plus those frames (otherwise the aligner would trim real audio
        // that arrived in a burst, e.g. a buffer prefill from the sound server).
        if (advance < nominalDelta)
            advance = nominalDelta;

        long timestamp = _lastTimestampTicks + advance;
        _lastArrivalTicks = arrival;
        _lastTimestampTicks = timestamp;
        return timestamp;
    }

    private const double TimestampSmoothingAlpha = 0.25;
    private const double DiscontinuitySeconds = 0.1;
    private const double RateDeadband = 0.2;
    private const double SustainedDeviationSeconds = 0.1;

    private async Task MonitorLoop(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                if (_livenessCheck is not null)
                {
                    string? problem = await _livenessCheck(cancellationToken).ConfigureAwait(false);
                    if (problem is not null)
                    {
                        RaiseFault(new SourceFault(FaultKind.DeviceChanged, problem, true));
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
                RaiseFault(new SourceFault(FaultKind.Other, "Could not verify the audio source: " + ex.Message, true, ex));
        }
    }

    private void RaiseFault(SourceFault fault) => Faulted?.Invoke(fault);

    public void Dispose() => Stop();
}
