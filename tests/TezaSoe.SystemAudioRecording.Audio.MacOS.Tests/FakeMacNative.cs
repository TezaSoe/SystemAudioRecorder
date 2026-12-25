using TezaSoe.SystemAudioRecording.Audio.MacOS;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

internal readonly record struct FakeReadResult(int Frames, ulong HostTime, uint Flags)
{
    public const uint HostTimeInvalid = 0x1;

    public static FakeReadResult Silence() => new(0, 0, 0);

    public static FakeReadResult Block(int frames = 480, ulong hostTime = 0, uint flags = HostTimeInvalid) =>
        new(frames, hostTime, flags);

    public static FakeReadResult Failure() => new(-1, 0, 0);
}

internal sealed class FakeSession
{
    public IntPtr Handle { get; init; }
    public bool IsTap { get; init; }
    public uint DeviceId { get; init; }
    public int StartCalls { get; set; }
    public int StopCalls { get; set; }
    public int DestroyCalls { get; set; }
    public int ReadCalls { get; set; }
    public volatile bool Running;

    public override string ToString() => $"{(IsTap ? "tap" : "mic")}#{Handle} device={DeviceId}";
}

internal sealed class FakeMacNative : IMacAudioNative
{
    private readonly object _gate = new();
    private long _nextHandle = 1;
    private int _tapCreateCalls;
    private int _micCreateCalls;
    private int _listInputCalls;

    public List<FakeSession> Sessions { get; } = new();
    public int TapCreateFailuresRemaining { get; set; }
    public int MicCreateFailuresRemaining { get; set; }
    public Queue<(bool Ok, string Error)> TapStartScript { get; } = new();
    public Queue<(bool Ok, string Error)> MicStartScript { get; } = new();
    public bool TapStartSucceeds { get; set; } = true;
    public bool MicStartSucceeds { get; set; } = true;
    public ManualResetEventSlim? TapStartGate { get; set; }
    public ManualResetEventSlim? TapStartEntered { get; set; }
    public ManualResetEventSlim? MicStartGate { get; set; }
    public ManualResetEventSlim? MicStartEntered { get; set; }
    public Func<FakeSession, int, FakeReadResult>? OnTapRead { get; set; }
    public Func<FakeSession, int, FakeReadResult>? OnMicRead { get; set; }
    public int TapReadFailuresRemaining { get; set; }
    public int MicReadFailuresRemaining { get; set; }
    public IReadOnlyList<InputDeviceInfo> InputDevices { get; set; } = Array.Empty<InputDeviceInfo>();
    public string? OutputUid { get; set; } = "builtin-output";
    public MacCapturePermission MicrophonePermission { get; set; } = MacCapturePermission.Authorized;
    public MacCapturePermission AudioPermission { get; set; } = MacCapturePermission.Authorized;
    public int LiveDevicesPollCalls => Volatile.Read(ref _listInputCalls);

    public int TapCreateCalls => Volatile.Read(ref _tapCreateCalls);
    public int MicCreateCalls => Volatile.Read(ref _micCreateCalls);

    public FakeSession[] Snapshot()
    {
        lock (_gate)
            return Sessions.ToArray();
    }

    public MacCapturePermission AudioCapturePreflight() => AudioPermission;

    public MacCapturePermission MicrophoneAuthorization() => MicrophonePermission;

    public (uint Numer, uint Denom) GetMachTimebase() => (1, 1);

    public IReadOnlyList<InputDeviceInfo> ListInputDevices()
    {
        Interlocked.Increment(ref _listInputCalls);
        return InputDevices;
    }

    public string? DefaultOutputUid() => OutputUid;

    public IntPtr TapCreate(int mode, IReadOnlyList<uint> objectIds, out string error)
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _tapCreateCalls);
            if (TapCreateFailuresRemaining > 0)
            {
                TapCreateFailuresRemaining--;
                error = "fake tap create failed";
                return IntPtr.Zero;
            }
            error = string.Empty;
            var session = new FakeSession { Handle = new IntPtr(_nextHandle++), IsTap = true };
            Sessions.Add(session);
            return session.Handle;
        }
    }

    public bool TapStart(IntPtr handle, out string error)
    {
        FakeSession session = Require(handle);
        TapStartEntered?.Set();
        TapStartGate?.Wait(TimeSpan.FromSeconds(10));
        lock (_gate)
        {
            session.StartCalls++;
            (bool ok, string scriptedError) = TapStartScript.Count > 0 ? TapStartScript.Dequeue() : (TapStartSucceeds, "fake tap start failed");
            error = ok ? string.Empty : scriptedError;
            session.Running = ok;
            return ok;
        }
    }

    public void TapStop(IntPtr handle)
    {
        FakeSession session = Require(handle);
        lock (_gate)
        {
            session.StopCalls++;
            session.Running = false;
        }
    }

    public void TapDestroy(IntPtr handle)
    {
        FakeSession session = Require(handle);
        lock (_gate)
            session.DestroyCalls++;
    }

    public (int SampleRate, int Channels) TapFormat(IntPtr handle) => (48000, 2);

    public int TapRead(IntPtr handle, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags)
    {
        FakeSession session = Require(handle);
        int call;
        lock (_gate)
            call = ++session.ReadCalls;
        if (TapReadFailuresRemaining > 0)
        {
            TapReadFailuresRemaining--;
            firstHostTime = 0;
            flags = 0;
            return -1;
        }
        FakeReadResult result = OnTapRead?.Invoke(session, call) ?? FakeReadResult.Silence();
        firstHostTime = result.HostTime;
        flags = result.Flags;
        if (result.Frames > 0)
            destination.Slice(0, result.Frames * 2).Clear();
        return result.Frames;
    }

    public ulong TapDroppedFrames(IntPtr handle) => 0;

    public IntPtr MicCreate(uint deviceId, out string error)
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _micCreateCalls);
            if (MicCreateFailuresRemaining > 0)
            {
                MicCreateFailuresRemaining--;
                error = "fake mic create failed";
                return IntPtr.Zero;
            }
            error = string.Empty;
            var session = new FakeSession { Handle = new IntPtr(_nextHandle++), DeviceId = deviceId };
            Sessions.Add(session);
            return session.Handle;
        }
    }

    public bool MicStart(IntPtr handle, out string error)
    {
        FakeSession session = Require(handle);
        MicStartEntered?.Set();
        MicStartGate?.Wait(TimeSpan.FromSeconds(10));
        lock (_gate)
        {
            session.StartCalls++;
            (bool ok, string scriptedError) = MicStartScript.Count > 0 ? MicStartScript.Dequeue() : (MicStartSucceeds, "fake mic start failed");
            error = ok ? string.Empty : scriptedError;
            session.Running = ok;
            return ok;
        }
    }

    public void MicStop(IntPtr handle)
    {
        FakeSession session = Require(handle);
        lock (_gate)
        {
            session.StopCalls++;
            session.Running = false;
        }
    }

    public void MicDestroy(IntPtr handle)
    {
        FakeSession session = Require(handle);
        lock (_gate)
            session.DestroyCalls++;
    }

    public (int SampleRate, int Channels) MicFormat(IntPtr handle) => (48000, 2);

    public int MicRead(IntPtr handle, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags)
    {
        FakeSession session = Require(handle);
        int call;
        lock (_gate)
            call = ++session.ReadCalls;
        if (MicReadFailuresRemaining > 0)
        {
            MicReadFailuresRemaining--;
            firstHostTime = 0;
            flags = 0;
            return -1;
        }
        FakeReadResult result = OnMicRead?.Invoke(session, call) ?? FakeReadResult.Block();
        firstHostTime = result.HostTime;
        flags = result.Flags;
        if (result.Frames > 0)
            destination.Slice(0, result.Frames * 2).Clear();
        return result.Frames;
    }

    public ulong MicDroppedFrames(IntPtr handle) => 0;

    private FakeSession Require(IntPtr handle)
    {
        lock (_gate)
        {
            foreach (FakeSession session in Sessions)
            {
                if (session.Handle == handle)
                    return session;
            }
        }
        throw new InvalidOperationException($"Unknown native session {handle}.");
    }
}

internal sealed class FakeDeviceChangeNotifier : TezaSoe.SystemAudioRecording.Core.Audio.IDeviceChangeNotifier
{
    public event Action? DevicesChanged;

    public void Trigger() => DevicesChanged?.Invoke();
}

internal sealed class RecordingSink : TezaSoe.SystemAudioRecording.Core.Audio.IAudioSink
{
    private readonly object _gate = new();
    private readonly List<(long FirstFrame, long Timestamp, int Frames, int SampleRate)> _writes = new();

    public long DroppedFrames => 0;

    public (long FirstFrame, long Timestamp, int Frames, int SampleRate)[] Writes
    {
        get
        {
            lock (_gate)
                return _writes.ToArray();
        }
    }

    public int WriteCount
    {
        get
        {
            lock (_gate)
                return _writes.Count;
        }
    }

    public bool Write(ReadOnlySpan<float> interleavedSamples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
    {
        lock (_gate)
            _writes.Add((firstFrame, startTimestampTicks, interleavedSamples.Length / Math.Max(1, channels), sampleRate));
        return true;
    }
}

internal static class WaitFor
{
    public static bool Until(Func<bool> condition, int timeoutMilliseconds = 3000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (condition())
                return true;
            Thread.Sleep(5);
        }
        return condition();
    }
}
