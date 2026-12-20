using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Microphone capture through a HAL input AudioUnit. The AudioUnit converts the device format to
/// interleaved stereo float at the device's sample rate; the core engine resamples to 48 kHz.
/// </summary>
public sealed class CoreAudioMicrophoneSource : IAudioSource, IDroppedFrameSource
{
    private const uint HostTimeInvalidFlag = 0x1;
    private const int OutputChannels = 2;
    private const double StallWarningSeconds = 5.0;

    private readonly object _gate = new();
    private readonly HostTimeConverter _hostTime;
    private readonly ZeroBufferTracker _zeroTracker = new();
    private IntPtr _session;
    private readonly AudioStreamFormat _format;
    private Thread? _worker;
    private volatile bool _stopRequested;
    private volatile bool _running;
    private bool _disposed;
    private IAudioSink? _sink;
    private long _framePosition;
    private long _droppedFrames;

    private CoreAudioMicrophoneSource(string id, string displayName, IntPtr session, AudioStreamFormat format, HostTimeConverter hostTime)
    {
        Id = id;
        DisplayName = displayName;
        _session = session;
        _format = format;
        _hostTime = hostTime;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public RecordingSourceKind Kind => RecordingSourceKind.Microphone;
    public AudioStreamFormat Format => _format;
    public bool IsRunning => _running && !_stopRequested;
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public event Action<SourceFault>? Faulted;

    public static CoreAudioMicrophoneSource Create(string id, string displayName, uint deviceId)
    {
        if (!MacAudioNative.TryLoad(out string? loadError))
            throw new CaptureUnavailableException(loadError ?? "The macOS audio helper could not be loaded.");

        MacCapturePermission permission = MacAudioNative.MicrophoneAuthorization();
        if (permission == MacCapturePermission.Denied)
            throw new CaptureUnavailableException(MacPermissionLinks.MicrophonePermissionDeniedMessage($"\"{displayName}\""));

        IntPtr session = MacAudioNative.MicCreate(deviceId, out string createError);
        if (session == IntPtr.Zero)
            throw new CaptureUnavailableException(string.IsNullOrWhiteSpace(createError) ? "The microphone could not be opened." : createError);

        try
        {
            (int sampleRate, _) = MacAudioNative.MicFormat(session);
            if (sampleRate <= 0)
                throw new CaptureUnavailableException("The microphone reported an invalid sample rate.");
            (uint numer, uint denom) = MacAudioNative.GetMachTimebase();
            return new CoreAudioMicrophoneSource(id, displayName, session, new AudioStreamFormat(sampleRate, OutputChannels),
                new HostTimeConverter(numer, denom, Stopwatch.Frequency));
        }
        catch
        {
            MacAudioNative.MicDestroy(session);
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
                throw new CaptureUnavailableException("The microphone is no longer available.");
            if (!MacAudioNative.MicStart(_session, out string error))
                throw new CaptureUnavailableException(string.IsNullOrWhiteSpace(error) ? "The microphone could not be started." : error);
            _sink = sink;
            _stopRequested = false;
            _running = true;
            _worker = new Thread(Run)
            {
                IsBackground = true,
                Name = $"macos-mic-{Id}",
            };
            _worker.Start();
        }
    }

    public void Stop()
    {
        Thread? worker;
        lock (_gate)
        {
            if (!_running && _worker is null)
                return;
            _stopRequested = true;
            _running = false;
            worker = _worker;
            _worker = null;
        }
        if (worker is not null && worker != Thread.CurrentThread)
            worker.Join(TimeSpan.FromSeconds(3));
        lock (_gate)
        {
            if (_session != IntPtr.Zero)
                MacAudioNative.MicStop(_session);
            _sink = null;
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
            if (_session != IntPtr.Zero)
            {
                MacAudioNative.MicDestroy(_session);
                _session = IntPtr.Zero;
            }
        }
    }

    private void Run()
    {
        float[] buffer = new float[MacAudioNative.MaxBlockFrames * OutputChannels];
        long stallTicks = (long)Math.Round(StallWarningSeconds * Stopwatch.Frequency);
        long lastBlockTicks = Stopwatch.GetTimestamp();
        bool stallReported = false;

        while (!_stopRequested)
        {
            IntPtr session = _session;
            if (session == IntPtr.Zero)
                break;

            int frames;
            ulong hostTime = 0;
            uint flags = 0;
            try
            {
                frames = MacAudioNative.MicRead(session, buffer, MacAudioNative.MaxBlockFrames, out hostTime, out flags);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"Microphone capture stopped: {ex.Message}", true, ex));
                break;
            }
            if (frames < 0)
            {
                if (!_stopRequested)
                    RaiseFault(new SourceFault(FaultKind.DeviceChanged, "The microphone stopped delivering audio. Check that the input device is still connected, then start the recording again.", true));
                break;
            }

            long now = Stopwatch.GetTimestamp();
            if (frames > 0)
            {
                lastBlockTicks = now;
                stallReported = false;

                ReadOnlySpan<float> samples = buffer.AsSpan(0, frames * OutputChannels);
                long timestamp = (flags & HostTimeInvalidFlag) != 0 ? now : _hostTime.ToStopwatchTicks(hostTime);
                if (timestamp <= 0)
                    timestamp = now;
                try
                {
                    _sink?.Write(samples, _framePosition, timestamp, _format.SampleRate, OutputChannels);
                }
                catch (Exception ex)
                {
                    RaiseFault(new SourceFault(FaultKind.Other, $"Writing captured audio failed: {ex.Message}", true, ex));
                    break;
                }
                _framePosition += frames;
                Interlocked.Exchange(ref _droppedFrames, (long)MacAudioNative.MicDroppedFrames(session));

                if (_zeroTracker.Observe(samples, _format.SampleRate))
                {
                    MacCapturePermission permission = MacAudioNative.MicrophoneAuthorization();
                    string message = permission == MacCapturePermission.Denied
                        ? MacPermissionLinks.MicrophonePermissionDeniedMessage($"\"{DisplayName}\"")
                        : $"No audio samples have arrived from \"{DisplayName}\". The microphone may be muted, covered, or not the one selected.";
                    RaiseFault(new SourceFault(
                        permission == MacCapturePermission.Denied ? FaultKind.PermissionDenied : FaultKind.Other,
                        message,
                        false));
                }
            }
            else
            {
                Thread.Sleep(2);
                if (!stallReported && now - lastBlockTicks >= stallTicks)
                {
                    stallReported = true;
                    RaiseFault(new SourceFault(
                        FaultKind.DeviceChanged,
                        $"\"{DisplayName}\" has not delivered audio for {StallWarningSeconds:0} seconds. The input device may have been disconnected or switched.",
                        false));
                }
            }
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
}
