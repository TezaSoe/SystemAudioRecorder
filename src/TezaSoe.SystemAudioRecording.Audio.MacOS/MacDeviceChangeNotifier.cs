using TezaSoe.SystemAudioRecording.Core.Audio;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Wraps the native Core Audio device property observer (device list, default input and default
/// output). The native listener callback only signals a shared event; a background thread wakes
/// up and notifies subscribers. Multiple instances share the process-wide native observer and
/// its reference count, so a backend and a microphone source can both subscribe.
/// </summary>
public sealed class MacDeviceChangeNotifier : IDeviceChangeNotifier, IDisposable
{
    private const int PollFallbackMilliseconds = 500;

    private static readonly object StaticGate = new();
    private static readonly ManualResetEventSlim Wake = new(false);
    private static readonly List<MacDeviceChangeNotifier> Active = new();
    private static MacAudioNative.NativeDeviceObserverCallback? NativeCallback;
    private static Thread? Worker;
    private static bool StopWorker;
    private static int NativeReferences;
    private static bool NativeActive;

    private readonly object _gate = new();
    private Action? _handlers;
    private bool _registered;
    private bool _disposed;

    public event Action? DevicesChanged
    {
        add
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _handlers += value;
                RegisterIfNeeded();
            }
        }
        remove
        {
            lock (_gate)
            {
                _handlers -= value;
                if (_handlers is null)
                    UnregisterIfNeeded();
            }
        }
    }

    private void RegisterIfNeeded()
    {
        if (_registered)
            return;
        _registered = true;
        Register(this);
    }

    private void UnregisterIfNeeded()
    {
        if (!_registered)
            return;
        _registered = false;
        Unregister(this);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _handlers = null;
            UnregisterIfNeeded();
        }
    }

    private static void Register(MacDeviceChangeNotifier notifier)
    {
        Thread? oldWorker = null;
        lock (StaticGate)
        {
            Active.Add(notifier);
            NativeReferences++;
            if (NativeReferences > 1)
                return;

            bool nativeStarted = false;
            if (OperatingSystem.IsMacOS() && MacAudioNative.TryLoad(out _))
            {
                NativeCallback ??= OnNativeDeviceChange;
                try
                {
                    nativeStarted = MacAudioNative.StartDeviceObserver(NativeCallback, IntPtr.Zero);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    nativeStarted = false;
                }
            }
            NativeActive = nativeStarted;
            StopWorker = false;
            if (Worker is null || !Worker.IsAlive)
            {
                Worker = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "MacDeviceChangeNotifier",
                };
                Worker.Start();
            }
            else
            {
                oldWorker = Worker;
            }
        }
        // A worker left over from an earlier cycle exits on its own; nothing to wait for here.
        _ = oldWorker;
    }

    private static void Unregister(MacDeviceChangeNotifier notifier)
    {
        Thread? workerToJoin = null;
        lock (StaticGate)
        {
            if (!Active.Remove(notifier))
                return;
            if (NativeReferences > 0)
                NativeReferences--;
            if (NativeReferences > 0)
                return;

            if (NativeActive)
            {
                NativeActive = false;
                try
                {
                    MacAudioNative.StopDeviceObserver();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    // The helper went away; nothing left to stop.
                }
            }
            StopWorker = true;
            Wake.Set();
            if (Worker is not null && Worker != Thread.CurrentThread)
                workerToJoin = Worker;
            Worker = null;
        }
        workerToJoin?.Join(1000);
    }

    private static void OnNativeDeviceChange(IntPtr context)
    {
        // Runs on the native listener queue: signal only, no work here.
        try
        {
            Wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            bool native;
            lock (StaticGate)
            {
                if (StopWorker)
                    return;
                native = NativeActive;
            }

            bool signaled = Wake.Wait(native ? Timeout.Infinite : PollFallbackMilliseconds);
            if (signaled)
                Wake.Reset();

            MacDeviceChangeNotifier[] targets;
            lock (StaticGate)
            {
                if (StopWorker)
                    return;
                targets = Active.ToArray();
            }

            if (signaled || !native)
            {
                foreach (MacDeviceChangeNotifier target in targets)
                    target.Raise();
            }
        }
    }

    private void Raise()
    {
        Action? handlers;
        lock (_gate)
        {
            if (_disposed)
                return;
            handlers = _handlers;
        }
        if (handlers is null)
            return;
        MacDiagnostics.Log("device", "device change notification");
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
                // A faulty subscriber must not stop device change delivery to the others.
            }
        }
    }
}
