namespace SystemAudioRecording.Audio.MacOS;

public enum RecoveryAction
{
    None,
    Recreate,
    GiveUp,
}

/// <summary>
/// Decides when a process tap has to be destroyed and recreated. Core Audio taps can keep
/// delivering silence after the default output device changes, so a tap is recreated when it keeps
/// returning zeros (or nothing at all) after a device change, or when it stops delivering blocks.
/// </summary>
public sealed class TapRecoveryPolicy
{
    private const double WindowSeconds = 60.0;
    private readonly double _zeroAfterDeviceChangeSeconds;
    private readonly double _noAudioAfterDeviceChangeSeconds;
    private readonly double _stallSeconds;
    private readonly double _minRecreateIntervalSeconds;
    private readonly int _maxRecreatesPerWindow;
    private readonly long _frequency;
    private readonly List<long> _recreateTicks = [];

    private string? _outputUid;
    private long? _deviceChangeTicks;
    private double _zeroSecondsAfterChange;
    private bool _audibleAfterChange;
    private long? _lastBlockTicks;
    private long? _lastRecreateTicks;

    public TapRecoveryPolicy(
        double zeroAfterDeviceChangeSeconds = 0.75,
        double noAudioAfterDeviceChangeSeconds = 2.0,
        double stallSeconds = 5.0,
        double minRecreateIntervalSeconds = 1.5,
        int maxRecreatesPerMinute = 5,
        long? stopwatchFrequency = null)
    {
        if (zeroAfterDeviceChangeSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(zeroAfterDeviceChangeSeconds));
        if (noAudioAfterDeviceChangeSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(noAudioAfterDeviceChangeSeconds));
        if (stallSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(stallSeconds));
        if (minRecreateIntervalSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(minRecreateIntervalSeconds));
        if (maxRecreatesPerMinute <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecreatesPerMinute));
        _zeroAfterDeviceChangeSeconds = zeroAfterDeviceChangeSeconds;
        _noAudioAfterDeviceChangeSeconds = noAudioAfterDeviceChangeSeconds;
        _stallSeconds = stallSeconds;
        _minRecreateIntervalSeconds = minRecreateIntervalSeconds;
        _maxRecreatesPerWindow = maxRecreatesPerMinute;
        _frequency = stopwatchFrequency ?? System.Diagnostics.Stopwatch.Frequency;
    }

    public bool HasPendingDeviceChange => _deviceChangeTicks is not null;

    private long SecondsToTicks(double seconds) => (long)Math.Round(seconds * _frequency);

    /// <summary>Call whenever the default output device UID is polled. Returns true when it changed.</summary>
    public bool ObserveDefaultOutput(string? outputUid, long nowTicks)
    {
        if (string.IsNullOrEmpty(outputUid))
            return false;
        if (_outputUid is null)
        {
            _outputUid = outputUid;
            return false;
        }
        if (string.Equals(_outputUid, outputUid, StringComparison.Ordinal))
            return false;

        _outputUid = outputUid;
        _deviceChangeTicks = nowTicks;
        _zeroSecondsAfterChange = 0;
        _audibleAfterChange = false;
        return true;
    }

    /// <summary>Call for every block read from the tap (zero or not).</summary>
    public void ObserveBlock(bool allZero, int frames, int sampleRate, long nowTicks)
    {
        _lastBlockTicks = nowTicks;
        if (_deviceChangeTicks is null)
            return;
        if (!allZero)
        {
            _audibleAfterChange = true;
            return;
        }
        if (frames > 0 && sampleRate > 0)
            _zeroSecondsAfterChange += frames / (double)sampleRate;
    }

    /// <summary>Call periodically from the worker loop, with or without new blocks.</summary>
    public RecoveryAction Evaluate(long nowTicks)
    {
        if (_lastBlockTicks is null)
            _lastBlockTicks = nowTicks;

        if (_deviceChangeTicks is long changedAt)
        {
            bool zeroLongEnough = _zeroSecondsAfterChange >= _zeroAfterDeviceChangeSeconds;
            bool silentLongEnough = !_audibleAfterChange && nowTicks - changedAt >= SecondsToTicks(_noAudioAfterDeviceChangeSeconds);
            if (zeroLongEnough || silentLongEnough)
                return RequestRecreate(nowTicks);
        }

        if (nowTicks - _lastBlockTicks.Value >= SecondsToTicks(_stallSeconds))
            return RequestRecreate(nowTicks);

        return RecoveryAction.None;
    }

    private RecoveryAction RequestRecreate(long nowTicks)
    {
        long windowStart = nowTicks - SecondsToTicks(WindowSeconds);
        _recreateTicks.RemoveAll(t => t < windowStart);
        if (_recreateTicks.Count >= _maxRecreatesPerWindow)
            return RecoveryAction.GiveUp;
        if (_lastRecreateTicks is long last && nowTicks - last < SecondsToTicks(_minRecreateIntervalSeconds))
            return RecoveryAction.None;

        _lastRecreateTicks = nowTicks;
        _recreateTicks.Add(nowTicks);
        _deviceChangeTicks = null;
        _zeroSecondsAfterChange = 0;
        _audibleAfterChange = false;
        _lastBlockTicks = nowTicks;
        return RecoveryAction.Recreate;
    }

    /// <summary>Clears the device-change state once a fresh tap is running.</summary>
    public void NotifyRecreated(long nowTicks)
    {
        _deviceChangeTicks = null;
        _zeroSecondsAfterChange = 0;
        _audibleAfterChange = false;
        _lastBlockTicks = nowTicks;
    }
}
