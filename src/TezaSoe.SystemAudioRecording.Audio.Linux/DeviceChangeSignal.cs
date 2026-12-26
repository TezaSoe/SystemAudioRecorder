namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>Monotonic wake-up signal shared between the pactl subscriber and capture supervisors.</summary>
internal sealed class DeviceChangeSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _version;

    public long Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    public void Pulse()
    {
        TaskCompletionSource toComplete;
        lock (_gate)
        {
            _version++;
            toComplete = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        toComplete.TrySetResult();
    }

    public Task WaitAsync(long seenVersion)
    {
        lock (_gate)
        {
            if (_version != seenVersion)
                return Task.CompletedTask;
            return _next.Task;
        }
    }
}
