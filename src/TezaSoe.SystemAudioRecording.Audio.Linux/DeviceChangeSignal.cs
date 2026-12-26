namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>Coalescing wake-up signal shared between the pactl subscriber and capture supervisors.</summary>
internal sealed class DeviceChangeSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _pending;

    public void Pulse()
    {
        TaskCompletionSource toComplete;
        lock (_gate)
        {
            if (_pending)
                return;
            _pending = true;
            toComplete = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        toComplete.TrySetResult();
    }

    public Task WaitAsync()
    {
        lock (_gate)
        {
            if (_pending)
            {
                _pending = false;
                _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.CompletedTask;
            }
            return _next.Task;
        }
    }
}
