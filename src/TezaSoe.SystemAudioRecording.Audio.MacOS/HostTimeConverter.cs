namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Converts Core Audio host timestamps (mach_absolute_time ticks) to the Stopwatch tick clock the
/// recording engine uses for alignment. macOS mach time advances by numer/denom nanoseconds per tick.
/// </summary>
public sealed class HostTimeConverter
{
    private const long NanosecondsPerSecond = 1_000_000_000;
    private readonly uint _numer;
    private readonly uint _denom;
    private readonly long _stopwatchFrequency;

    public HostTimeConverter(uint timebaseNumer, uint timebaseDenom, long? stopwatchFrequency = null)
    {
        if (timebaseNumer == 0)
            throw new ArgumentOutOfRangeException(nameof(timebaseNumer));
        if (timebaseDenom == 0)
            throw new ArgumentOutOfRangeException(nameof(timebaseDenom));
        long frequency = stopwatchFrequency ?? System.Diagnostics.Stopwatch.Frequency;
        if (frequency <= 0)
            throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));
        _numer = timebaseNumer;
        _denom = timebaseDenom;
        _stopwatchFrequency = frequency;
    }

    public uint Numer => _numer;
    public uint Denom => _denom;

    public long ToStopwatchTicks(ulong hostTime)
    {
        Int128 numerator = (Int128)hostTime * _numer * _stopwatchFrequency;
        Int128 denominator = (Int128)_denom * NanosecondsPerSecond;
        Int128 ticks = (numerator + denominator / 2) / denominator;
        if (ticks > long.MaxValue)
            return long.MaxValue;
        return (long)ticks;
    }

    /// <summary>Nanoseconds represented by a host-time delta; used for diagnostics and tests.</summary>
    public double ToNanoseconds(ulong hostTicks)
    {
        Int128 numerator = (Int128)hostTicks * _numer;
        if (numerator > (Int128)long.MaxValue * _denom)
            return (double)hostTicks * _numer / _denom;
        return (long)numerator / (double)_denom;
    }
}
