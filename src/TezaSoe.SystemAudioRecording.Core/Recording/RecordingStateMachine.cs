using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Recording;

public sealed class RecordingStateMachine
{
    private static readonly Dictionary<RecordingState, RecordingState[]> AllowedTransitions = new()
    {
        [RecordingState.Idle] = [RecordingState.Starting],
        [RecordingState.Starting] = [RecordingState.Recording, RecordingState.Stopping, RecordingState.Faulted, RecordingState.Idle],
        [RecordingState.Recording] = [RecordingState.Paused, RecordingState.Stopping, RecordingState.Faulted, RecordingState.Converting],
        [RecordingState.Paused] = [RecordingState.Recording, RecordingState.Stopping, RecordingState.Faulted],
        [RecordingState.Stopping] = [RecordingState.Converting, RecordingState.Completed, RecordingState.Faulted],
        [RecordingState.Converting] = [RecordingState.Completed, RecordingState.Faulted],
        [RecordingState.Completed] = [RecordingState.Idle, RecordingState.Starting],
        [RecordingState.Faulted] = [RecordingState.Stopping, RecordingState.Completed, RecordingState.Idle, RecordingState.Starting],
    };

    public RecordingState State { get; private set; } = RecordingState.Idle;

    public event Action<RecordingState, RecordingState>? StateChanged;

    public bool CanTransitionTo(RecordingState next) => AllowedTransitions[State].Contains(next);

    public bool TryTransition(RecordingState next, out string? error)
    {
        if (next == State)
        {
            error = null;
            return true;
        }

        if (!CanTransitionTo(next))
        {
            error = $"Cannot change recording state from {State} to {next}.";
            return false;
        }

        RecordingState previous = State;
        State = next;
        StateChanged?.Invoke(previous, next);
        error = null;
        return true;
    }

    public void Transition(RecordingState next)
    {
        if (!TryTransition(next, out string? error))
            throw new InvalidOperationException(error);
    }

    public void Reset()
    {
        if (State == RecordingState.Idle)
            return;
        Transition(RecordingState.Idle);
    }
}
