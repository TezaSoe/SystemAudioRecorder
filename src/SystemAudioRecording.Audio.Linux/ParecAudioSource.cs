using System.Diagnostics;
using System.Buffers.Binary;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Audio.Linux;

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
    private long _startTicks;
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
            _startTicks = Stopwatch.GetTimestamp();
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
    /// The smoother is an EMA of arrival time; its constant lag (latency correction) is subtracted
    /// so the first chunk aligns with recording start, and a real discontinuity (stall) re-anchors
    /// the smoother instead of being slowly averaged away.
    /// </summary>
    private long NextTimestamp(int frames)
    {
        long arrival = Stopwatch.GetTimestamp();
        long nominalDelta = (long)Math.Round(frames * (double)Stopwatch.Frequency / SampleRate);
        if (!_hasArrival)
        {
            // Latency correction: the first chunk's audio starts at recording start, not at its arrival
            // (which includes process start-up and the sound server's buffering).
            _lastArrivalTicks = arrival;
            _lastTimestampTicks = _startTicks;
            _smoothedDeltaTicks = 0;
            _hasArrival = true;
            return _startTicks;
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

            // Below the dead-band the difference is scheduler jitter and sound-server buffering, not
            // clock drift: keep the capture sample clock authoritative so tiny transport wobble does
            // not break phase continuity. A sustained rate outside the dead-band (a source delivering
            // well slower or faster than real time) moves the timeline with the arrival clock; one
            // isolated late chunk is not enough to switch.
            long low = (long)(nominalDelta * (1.0 - RateDeadband));
            long high = (long)(nominalDelta * (1.0 + RateDeadband));
            if (_smoothedDeltaTicks < low || _smoothedDeltaTicks > high)
                _outsideRateCount++;
            else
                _outsideRateCount = 0;
            advance = _outsideRateCount >= SustainedDeviationChunks ? _smoothedDeltaTicks : nominalDelta;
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
    private const double RateDeadband = 0.1;
    private const int SustainedDeviationChunks = 2;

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
