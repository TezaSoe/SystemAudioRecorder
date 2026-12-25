using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Microphone capture through a HAL input AudioUnit. The AudioUnit converts the device format to
/// interleaved stereo float at the device's sample rate; the core engine resamples to 48 kHz.
///
/// Once Start has returned, a disconnected, failed or silent microphone never ends capture (the
/// owner's rule: only Stop, Discard, quitting, a full disk or an unwritable file may end a
/// recording). The worker switches to the current default input device while the chosen
/// microphone is missing, returns to the chosen microphone when it comes back, and fills time
/// with silence while no input device exists. The engine places every block by its timestamp and
/// frame position, so the track clock keeps running across devices and sample-rate changes.
/// </summary>
public sealed class CoreAudioMicrophoneSource : IAudioSource, IDroppedFrameSource
{
    private const uint HostTimeInvalidFlag = 0x1;
    private const int OutputChannels = 2;
    private const int DefaultSampleRate = 48000;
    private const double StallWarningSeconds = 5.0;
    private const int SilenceBlockMilliseconds = 10;
    private const int DevicePollMilliseconds = 2000;
    private const int InitialBackoffMilliseconds = 100;
    private const int MaxBackoffMilliseconds = 1000;

    private readonly object _gate = new();
    private readonly IMacAudioNative _native;
    private readonly HostTimeConverter _hostTime;
    private readonly ZeroBufferTracker _zeroTracker = new();
    private readonly string? _stickyUid;
    private readonly IDeviceChangeNotifier? _deviceNotifier;
    private IntPtr _session;
    private AudioStreamFormat _format;
    private string _displayName;
    private bool? _currentDeviceBuiltIn;
    private uint _currentDeviceId;
    private string? _currentDeviceUid;
    private Thread? _worker;
    private readonly ManualResetEventSlim _firstStartCompleted = new(false);
    private volatile bool _stopRequested;
    private volatile bool _running;
    private volatile bool _devicesChanged;
    private bool _disposed;
    private IAudioSink? _sink;
    private long _framePosition;
    private long _droppedFrames;

    private CoreAudioMicrophoneSource(
        string id,
        string displayName,
        IntPtr session,
        AudioStreamFormat format,
        HostTimeConverter hostTime,
        string? stickyUid,
        uint deviceId,
        string? deviceUid,
        bool? deviceIsBuiltIn,
        IDeviceChangeNotifier? deviceNotifier,
        IMacAudioNative native)
    {
        Id = id;
        _displayName = displayName;
        _native = native;
        _session = session;
        _format = format;
        _hostTime = hostTime;
        _stickyUid = stickyUid;
        _currentDeviceId = deviceId;
        _currentDeviceUid = deviceUid;
        _currentDeviceBuiltIn = deviceIsBuiltIn;
        _deviceNotifier = deviceNotifier;
    }

    public string Id { get; }
    public string DisplayName
    {
        get
        {
            lock (_gate)
                return _displayName;
        }
    }
    public RecordingSourceKind Kind => RecordingSourceKind.Microphone;
    public AudioStreamFormat Format
    {
        get
        {
            lock (_gate)
                return _format;
        }
    }
    public bool IsRunning => _running && !_stopRequested;
    public bool? IsBuiltInDevice
    {
        get
        {
            lock (_gate)
                return _currentDeviceBuiltIn;
        }
    }
    public string? CurrentDeviceName
    {
        get
        {
            lock (_gate)
                return _displayName;
        }
    }
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public event Action<SourceFault>? Faulted;

    /// <param name="deviceId">The initial input device (0 lets Core Audio choose the default).</param>
    /// <param name="preferredUid">
    /// The device the recording should stay on while it is connected; when null the initial device
    /// (normally the default input) becomes the sticky one.
    /// </param>
    /// <param name="deviceNotifier">Optional Core Audio device listener used to react to device changes.</param>
    public static CoreAudioMicrophoneSource Create(
        string id,
        string displayName,
        uint deviceId,
        string? preferredUid = null,
        IDeviceChangeNotifier? deviceNotifier = null)
    {
        if (!MacAudioNative.TryLoad(out string? loadError))
            throw new CaptureUnavailableException(loadError ?? "The macOS audio helper could not be loaded.");

        return CreateCore(id, displayName, deviceId, preferredUid, deviceNotifier, DefaultMacAudioNative.Instance);
    }

    internal static CoreAudioMicrophoneSource CreateForTesting(
        string id,
        string displayName,
        uint deviceId,
        string? preferredUid,
        IDeviceChangeNotifier? deviceNotifier,
        IMacAudioNative native) =>
        CreateCore(id, displayName, deviceId, preferredUid, deviceNotifier, native);

    private static CoreAudioMicrophoneSource CreateCore(
        string id,
        string displayName,
        uint deviceId,
        string? preferredUid,
        IDeviceChangeNotifier? deviceNotifier,
        IMacAudioNative native)
    {
        MacCapturePermission permission = native.MicrophoneAuthorization();
        if (permission == MacCapturePermission.Denied)
            throw new CaptureUnavailableException(MacPermissionLinks.MicrophonePermissionDeniedMessage($"\"{displayName}\""));

        IntPtr session = native.MicCreate(deviceId, out string createError);
        if (session == IntPtr.Zero)
            throw new CaptureUnavailableException(string.IsNullOrWhiteSpace(createError) ? "The microphone could not be opened." : createError);

        try
        {
            (int sampleRate, _) = native.MicFormat(session);
            if (sampleRate <= 0)
                throw new CaptureUnavailableException("The microphone reported an invalid sample rate.");
            (uint numer, uint denom) = native.GetMachTimebase();

            uint currentDeviceId = deviceId;
            string? currentDeviceUid = null;
            bool? currentDeviceBuiltIn = null;
            string resolvedName = displayName;
            try
            {
                IReadOnlyList<InputDeviceInfo> devices = native.ListInputDevices();
                foreach (InputDeviceInfo candidate in devices)
                {
                    bool matches = deviceId != 0
                        ? candidate.DeviceId == deviceId
                        : candidate.IsDefault;
                    if (!matches)
                        continue;
                    currentDeviceId = candidate.DeviceId;
                    currentDeviceUid = string.IsNullOrEmpty(candidate.Uid) ? null : candidate.Uid;
                    currentDeviceBuiltIn = candidate.IsBuiltIn;
                    if (string.IsNullOrWhiteSpace(resolvedName) || resolvedName == "Microphone")
                        resolvedName = string.IsNullOrEmpty(candidate.Name) ? "Microphone" : candidate.Name;
                    break;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // Device lookup is only used to remember which microphone to return to.
            }

            string? stickyUid = string.IsNullOrEmpty(preferredUid) ? currentDeviceUid : preferredUid;
            return new CoreAudioMicrophoneSource(
                id,
                resolvedName,
                session,
                new AudioStreamFormat(sampleRate, OutputChannels),
                new HostTimeConverter(numer, denom, Stopwatch.Frequency),
                stickyUid,
                currentDeviceId,
                currentDeviceUid,
                currentDeviceBuiltIn,
                deviceNotifier,
                native);
        }
        catch
        {
            native.MicDestroy(session);
            throw;
        }
    }

    public void Start(IAudioSink sink)
    {
        MacDiagnostics.Log("mic", $"Start enter id={Id}");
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
                _devicesChanged = false;
                _firstStartCompleted.Reset();
                _deviceNotifier?.DevicesChanged += OnDevicesChanged;
                _worker = new Thread(Run)
                {
                    IsBackground = true,
                    Name = $"macos-mic-{Id}",
                };
                _worker.Start();
            }
            // Return only after the first microphone start attempt has come back, so the engine's
            // microphone-first start order holds; a failed attempt stays on the worker's retry path.
            _firstStartCompleted.Wait();
        }
        finally
        {
            MacDiagnostics.Log("mic", $"Start return id={Id}");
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
        if (_deviceNotifier is not null)
            _deviceNotifier.DevicesChanged -= OnDevicesChanged;

        IntPtr leftover = IntPtr.Zero;
        lock (_gate)
        {
            _sink = null;
            // Only touch the session here when the worker has actually exited. A destroyed worker
            // clears _session under this lock before stopping and destroying it.
            if (worker is null || !worker.IsAlive)
            {
                leftover = _session;
                _session = IntPtr.Zero;
            }
        }
        if (leftover != IntPtr.Zero)
        {
            _native.MicStop(leftover);
            _native.MicDestroy(leftover);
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

    private void OnDevicesChanged()
    {
        // Runs on the device listener thread: signal only.
        _devicesChanged = true;
    }

    private void Run()
    {
        float[] buffer = new float[MacAudioNative.MaxBlockFrames * OutputChannels];
        float[] silence = new float[MacAudioNative.MaxBlockFrames * OutputChannels];
        long stallTicks = MillisecondsToTicks(StallWarningSeconds * 1000.0);
        long lastBlockTicks = Stopwatch.GetTimestamp();
        bool stallReported = false;
        bool outageReported = false;
        bool noDeviceReported = false;
        bool initialDevice = true;
        bool firstCallbackLogged = false;

        IntPtr session;
        lock (_gate)
        {
            session = _session;
            _session = IntPtr.Zero;
        }
        bool sessionStarted = false;
        uint currentDeviceId = _currentDeviceId;
        string? currentDeviceUid = _currentDeviceUid;
        int sampleRate;
        string deviceName;
        lock (_gate)
        {
            sampleRate = _format.SampleRate > 0 ? _format.SampleRate : DefaultSampleRate;
            deviceName = _displayName;
        }
        int backoffMilliseconds = InitialBackoffMilliseconds;
        long nextAttemptTicks = 0;
        long nextDevicePoll = 0;

        try
        {
            while (!_stopRequested)
            {
                long now = Stopwatch.GetTimestamp();

                if (_devicesChanged || now >= nextDevicePoll)
                {
                    _devicesChanged = false;
                    nextDevicePoll = now + MillisecondsToTicks(DevicePollMilliseconds);

                    IReadOnlyList<InputDeviceInfo> devices;
                    try
                    {
                        devices = _native.ListInputDevices();
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                    {
                        RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"Microphone capture stopped: {ex.Message}", true, ex));
                        break;
                    }
                    catch
                    {
                        devices = Array.Empty<InputDeviceInfo>();
                    }

                    InputDeviceInfo? desired = MicrophoneDeviceSelector.Select(devices, _stickyUid);
                    if (desired is null)
                    {
                        if (session != IntPtr.Zero)
                        {
                            DetachAndDestroy(ref session);
                            sessionStarted = false;
                            _zeroTracker.Reset();
                            lock (_gate)
                                _currentDeviceBuiltIn = null;
                        }
                        if (!noDeviceReported)
                        {
                            noDeviceReported = true;
                            RaiseFault(new SourceFault(
                                FaultKind.DeviceChanged,
                                "No microphone is connected. Recording continues with silence; connect a microphone to resume.",
                                false));
                        }
                    }
                    else if (session == IntPtr.Zero)
                    {
                        if (now >= nextAttemptTicks)
                        {
                            if (TryOpenDevice(desired.Value, out IntPtr opened, out int openedRate, out string error))
                            {
                                if (!initialDevice)
                                    MacDiagnostics.Log("mic", $"switched to device id={desired.Value.DeviceId} name=\"{desired.Value.Name}\"");
                                session = opened;
                                sessionStarted = true;
                                firstCallbackLogged = false;
                                currentDeviceId = desired.Value.DeviceId;
                                currentDeviceUid = string.IsNullOrEmpty(desired.Value.Uid) ? null : desired.Value.Uid;
                                sampleRate = openedRate;
                                deviceName = string.IsNullOrEmpty(desired.Value.Name) ? "Microphone" : desired.Value.Name;
                                lock (_gate)
                                {
                                    _session = session;
                                    _format = new AudioStreamFormat(sampleRate, OutputChannels);
                                    _displayName = deviceName;
                                    _currentDeviceBuiltIn = desired.Value.IsBuiltIn;
                                    _currentDeviceId = currentDeviceId;
                                    _currentDeviceUid = currentDeviceUid;
                                }
                                noDeviceReported = false;
                                outageReported = false;
                                backoffMilliseconds = InitialBackoffMilliseconds;
                                _zeroTracker.Reset();
                                stallReported = false;
                                lastBlockTicks = Stopwatch.GetTimestamp();
                                if (!initialDevice)
                                {
                                    RaiseFault(new SourceFault(
                                        FaultKind.DeviceChanged,
                                        $"The microphone in use is now \"{deviceName}\". Recording continues.",
                                        false,
                                        IsRecovery: true));
                                }
                                initialDevice = false;
                                SignalFirstStart();
                                continue;
                            }
                            ReportOutageOnce(ref outageReported, $"Microphone capture is reconnecting: {error} The recording continues.");
                            nextAttemptTicks = Stopwatch.GetTimestamp() + MillisecondsToTicks(backoffMilliseconds);
                            backoffMilliseconds = Math.Min(backoffMilliseconds * 2, MaxBackoffMilliseconds);
                        }
                    }
                    else if (!MicrophoneDeviceSelector.IsSameDevice(desired.Value, currentDeviceId, currentDeviceUid))
                    {
                        // The chosen microphone is gone, or the original one has come back.
                        DetachAndDestroy(ref session);
                        sessionStarted = false;
                        _zeroTracker.Reset();
                        nextAttemptTicks = 0;
                        continue;
                    }
                }

                if (session == IntPtr.Zero || sessionStarted)
                    SignalFirstStart();

                if (session == IntPtr.Zero)
                {
                    int rate = sampleRate > 0 ? sampleRate : DefaultSampleRate;
                    int frames = Math.Clamp(rate * SilenceBlockMilliseconds / 1000, 1, MacAudioNative.MaxBlockFrames);
                    ReadOnlySpan<float> block = silence.AsSpan(0, frames * OutputChannels);
                    long timestamp = Stopwatch.GetTimestamp();
                    try
                    {
                        _sink?.Write(block, _framePosition, timestamp, rate, OutputChannels);
                    }
                    catch (Exception ex)
                    {
                        RaiseFault(new SourceFault(FaultKind.Other, $"Writing captured audio failed: {ex.Message}", true, ex));
                        break;
                    }
                    _framePosition += frames;
                    SleepInSlices(SilenceBlockMilliseconds);
                    continue;
                }

                if (!sessionStarted)
                {
                    (bool started, string startError) = TryStartInitialSession(session);
                    SignalFirstStart();
                    if (!started)
                    {
                        DetachAndDestroy(ref session);
                        ReportOutageOnce(ref outageReported, $"Microphone capture is reconnecting: {startError} The recording continues.");
                        nextAttemptTicks = Stopwatch.GetTimestamp() + MillisecondsToTicks(backoffMilliseconds);
                        backoffMilliseconds = Math.Min(backoffMilliseconds * 2, MaxBackoffMilliseconds);
                        continue;
                    }
                    (int rate, _) = _native.MicFormat(session);
                    if (rate > 0)
                        sampleRate = rate;
                    lock (_gate)
                    {
                        _session = session;
                        _format = new AudioStreamFormat(sampleRate, OutputChannels);
                    }
                    sessionStarted = true;
                    firstCallbackLogged = false;
                    initialDevice = false;
                    _zeroTracker.Reset();
                    stallReported = false;
                    lastBlockTicks = Stopwatch.GetTimestamp();
                }

                int framesRead;
                ulong hostTime = 0;
                uint flags = 0;
                try
                {
                    framesRead = _native.MicRead(session, buffer, MacAudioNative.MaxBlockFrames, out hostTime, out flags);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    RaiseFault(new SourceFault(FaultKind.BackendUnavailable, $"Microphone capture stopped: {ex.Message}", true, ex));
                    break;
                }

                if (framesRead < 0)
                {
                    // Not terminal: drop the failing session and pick a microphone again with backoff.
                    DetachAndDestroy(ref session);
                    sessionStarted = false;
                    _zeroTracker.Reset();
                    ReportOutageOnce(ref outageReported, "The microphone stopped delivering audio and is being reconnected. The recording continues.");
                    nextAttemptTicks = Stopwatch.GetTimestamp() + MillisecondsToTicks(backoffMilliseconds);
                    backoffMilliseconds = Math.Min(backoffMilliseconds * 2, MaxBackoffMilliseconds);
                    nextDevicePoll = 0;
                    continue;
                }

                now = Stopwatch.GetTimestamp();
                if (framesRead > 0)
                {
                    if (!firstCallbackLogged)
                    {
                        firstCallbackLogged = true;
                        MacDiagnostics.Log("mic", $"first callback id={Id} frames={framesRead}");
                    }
                    lastBlockTicks = now;
                    if (stallReported)
                    {
                        stallReported = false;
                        outageReported = false;
                        string resumedName = deviceName;
                        RaiseFault(new SourceFault(
                            FaultKind.DeviceChanged,
                            $"The microphone in use is now \"{resumedName}\". Recording continues.",
                            false,
                            IsRecovery: true));
                    }
                    ReadOnlySpan<float> samples = buffer.AsSpan(0, framesRead * OutputChannels);
                    long timestamp = (flags & HostTimeInvalidFlag) != 0 ? now : _hostTime.ToStopwatchTicks(hostTime);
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
                    _framePosition += framesRead;
                    Interlocked.Exchange(ref _droppedFrames, (long)_native.MicDroppedFrames(session));

                    if (_zeroTracker.Observe(samples, sampleRate))
                    {
                        MacCapturePermission permission = _native.MicrophoneAuthorization();
                        string message = permission == MacCapturePermission.Denied
                            ? MacPermissionLinks.MicrophonePermissionDeniedMessage($"\"{deviceName}\"")
                            : $"No audio samples have arrived from \"{deviceName}\". The microphone may be muted, covered, or not the one selected.";
                        RaiseFault(new SourceFault(
                            permission == MacCapturePermission.Denied ? FaultKind.PermissionDenied : FaultKind.NoSignal,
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
                            $"\"{deviceName}\" has not delivered audio for {StallWarningSeconds:0} seconds. The input device may have been disconnected or switched.",
                            false));
                    }
                }
            }
        }
        finally
        {
            SignalFirstStart();
            DetachAndDestroy(ref session);
            lock (_gate)
                _sink = null;
        }
    }

    private (bool Started, string Error) TryStartInitialSession(IntPtr session)
    {
        MacDiagnostics.Log("mic", $"MicStart enter id={Id} session=0x{session:X}");
        try
        {
            if (_native.MicStart(session, out string error))
            {
                MacDiagnostics.Log("mic", $"MicStart return id={Id} ok");
                return (true, string.Empty);
            }
            error = string.IsNullOrWhiteSpace(error) ? "The microphone could not be started." : error;
            MacDiagnostics.Log("mic", $"MicStart return id={Id} failed: {error}");
            return (false, error);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            MacDiagnostics.Log("mic", $"MicStart return id={Id} failed: {ex.Message}");
            return (false, ex.Message);
        }
    }

    private bool TryOpenDevice(InputDeviceInfo device, out IntPtr session, out int sampleRate, out string error)
    {
        session = IntPtr.Zero;
        sampleRate = 0;
        error = string.Empty;
        MacDiagnostics.Log("mic", $"MicCreate enter id={Id} device={device.DeviceId}");
        try
        {
            IntPtr created = _native.MicCreate(device.DeviceId, out string createError);
            if (created == IntPtr.Zero)
            {
                error = string.IsNullOrWhiteSpace(createError) ? "The microphone could not be opened." : createError;
                MacDiagnostics.Log("mic", $"MicCreate return id={Id} failed: {error}");
                return false;
            }
            if (!_native.MicStart(created, out string startError))
            {
                _native.MicDestroy(created);
                error = string.IsNullOrWhiteSpace(startError) ? "The microphone could not be started." : startError;
                MacDiagnostics.Log("mic", $"MicStart return id={Id} failed: {error}");
                return false;
            }
            (int rate, _) = _native.MicFormat(created);
            sampleRate = rate > 0 ? rate : DefaultSampleRate;
            session = created;
            MacDiagnostics.Log("mic", $"MicCreate return id={Id} ok session=0x{created:X}");
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = ex.Message;
            MacDiagnostics.Log("mic", $"MicCreate return id={Id} failed: {error}");
            return false;
        }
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
        _native.MicStop(session);
        _native.MicDestroy(session);
        session = IntPtr.Zero;
    }

    private void ReportOutageOnce(ref bool outageReported, string message)
    {
        if (outageReported)
            return;
        outageReported = true;
        RaiseFault(new SourceFault(FaultKind.DeviceChanged, message, false));
    }

    private void SleepInSlices(int milliseconds)
    {
        int remaining = milliseconds;
        while (remaining > 0 && !_stopRequested)
        {
            int slice = Math.Min(remaining, 5);
            Thread.Sleep(slice);
            remaining -= slice;
        }
    }

    private static long MillisecondsToTicks(double milliseconds) =>
        (long)Math.Round(milliseconds * Stopwatch.Frequency / 1000.0);

    private void SignalFirstStart()
    {
        try
        {
            _firstStartCompleted.Set();
        }
        catch (ObjectDisposedException)
        {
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
