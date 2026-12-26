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
    private readonly CaptureTimestamp _timestamps = new();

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
            _timestamps.Reset();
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

                long timestamp = _timestamps.NextTimestamp(frames, SampleRate);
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
