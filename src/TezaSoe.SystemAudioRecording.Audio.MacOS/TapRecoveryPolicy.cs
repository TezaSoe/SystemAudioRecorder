using System.Diagnostics;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

public enum RecoveryAction
{
    None,
    Recreate,
    GiveUp,
}

/// <summary>
/// Decides when a system audio tap has to be recreated. A tap must only be recreated when macOS
/// reports a real output device change: silence or zero buffers are normal (nothing is playing)
/// and never trigger recovery.
/// </summary>
public sealed class TapRecoveryPolicy
{
    private readonly double _settleAfterDeviceChangeSeconds;
    private readonly double _minRecreateIntervalSeconds;
    private readonly int _maxRecreatesPerMinute;
    private readonly long _frequency;
    private string? _outputUid;
    private long? _changeDetectedTicks;
    private long? _lastRecreateTicks;
    private readonly Queue<long> _recreateTicks = new();

    public TapRecoveryPolicy(
        double settleAfterDeviceChangeSeconds = 0.75,
        double minRecreateIntervalSeconds = 1.5,
        int maxRecreatesPerMinute = 5,
        long? stopwatchFrequency = null)
    {
        if (!(settleAfterDeviceChangeSeconds >= 0))
            throw new ArgumentOutOfRangeException(nameof(settleAfterDeviceChangeSeconds));
        if (!(minRecreateIntervalSeconds >= 0))
            throw new ArgumentOutOfRangeException(nameof(minRecreateIntervalSeconds));
        if (maxRecreatesPerMinute <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecreatesPerMinute));
        if (stopwatchFrequency is <= 0)
            throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));

        _settleAfterDeviceChangeSeconds = settleAfterDeviceChangeSeconds;
        _minRecreateIntervalSeconds = minRecreateIntervalSeconds;
        _maxRecreatesPerMinute = maxRecreatesPerMinute;
        _frequency = stopwatchFrequency ?? Stopwatch.Frequency;
    }

    public bool HasPendingDeviceChange => _changeDetectedTicks.HasValue;

    /// <summary>Returns true when the default output device changed. The first observed UID only sets the baseline.</summary>
    public bool ObserveDefaultOutput(string? uid, long nowTicks)
    {
        if (string.IsNullOrEmpty(uid))
            return false;
        if (_outputUid is null)
        {
            _outputUid = uid;
            return false;
        }

        if (string.Equals(_outputUid, uid, StringComparison.Ordinal))
            return false;

        _outputUid = uid;
        _changeDetectedTicks = nowTicks;
        return true;
    }

    public RecoveryAction Evaluate(long nowTicks)
    {
        if (!_changeDetectedTicks.HasValue)
            return RecoveryAction.None;

        long settleTicks = (long)(_settleAfterDeviceChangeSeconds * _frequency);
        if (nowTicks - _changeDetectedTicks.Value < settleTicks)
            return RecoveryAction.None;

        if (_lastRecreateTicks.HasValue)
        {
            long minIntervalTicks = (long)(_minRecreateIntervalSeconds * _frequency);
            if (nowTicks - _lastRecreateTicks.Value < minIntervalTicks)
                return RecoveryAction.None;
        }

        long windowTicks = _frequency * 60;
        while (_recreateTicks.Count > 0 && nowTicks - _recreateTicks.Peek() > windowTicks)
            _recreateTicks.Dequeue();
        if (_recreateTicks.Count >= _maxRecreatesPerMinute)
            return RecoveryAction.GiveUp;

        return RecoveryAction.Recreate;
    }

    public void NotifyRecreated(long nowTicks)
    {
        _changeDetectedTicks = null;
        _lastRecreateTicks = nowTicks;
        _recreateTicks.Enqueue(nowTicks);
    }
}
