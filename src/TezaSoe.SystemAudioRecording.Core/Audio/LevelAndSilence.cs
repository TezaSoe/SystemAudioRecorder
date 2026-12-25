namespace TezaSoe.SystemAudioRecording.Core.Audio;

public readonly record struct LevelReading(float Peak, float Rms);

public static class LevelMeter
{
    /// <summary>Returns peak and RMS over stereo float frames. Silent input returns (0, 0).</summary>
    public static LevelReading Measure(ReadOnlySpan<float> stereoFrames)
    {
        if (stereoFrames.IsEmpty)
            return default;

        float peak = 0;
        double sumSquares = 0;
        foreach (float sample in stereoFrames)
        {
            float absolute = Math.Abs(sample);
            if (absolute > peak)
                peak = absolute;
            sumSquares += sample * (double)sample;
        }

        return new LevelReading(peak, (float)Math.Sqrt(sumSquares / stereoFrames.Length));
    }

    public static float ToMeterPosition(LevelReading level)
    {
        if (level.Rms <= 0.000001f)
            return 0;
        double decibels = 20 * Math.Log10(Math.Max(level.Rms, 1e-6));
        return (float)Math.Clamp((decibels + 60) / 60, 0, 1);
    }
}

public sealed class SilenceDetector
{
    private readonly double _silenceSeconds;
    private readonly float _rmsThreshold;
    private readonly long _stopwatchFrequency;
    private long _silenceStartedTicks;
    private bool _inSilence;

    public SilenceDetector(double silenceSeconds = AppConstants.SilentSourceWarningSeconds, float rmsThreshold = 0.0005f, long? stopwatchFrequency = null)
    {
        _silenceSeconds = silenceSeconds;
        _rmsThreshold = rmsThreshold;
        _stopwatchFrequency = stopwatchFrequency ?? System.Diagnostics.Stopwatch.Frequency;
    }

    public bool IsSilent => _inSilence;

    /// <summary>Feeds a measured block and returns true once when the source has been continuously silent long enough.</summary>
    public bool Update(LevelReading level, long timestampTicks)
    {
        if (level.Rms > _rmsThreshold)
        {
            _inSilence = false;
            _silenceStartedTicks = 0;
            return false;
        }

        if (!_inSilence)
        {
            _inSilence = true;
            _silenceStartedTicks = timestampTicks;
            return false;
        }

        if (timestampTicks - _silenceStartedTicks >= (long)(_silenceSeconds * _stopwatchFrequency))
        {
            // Reset the window so the warning repeats at most once per silence period, not on every block.
            _silenceStartedTicks = timestampTicks;
            return true;
        }

        return false;
    }

    public void Reset()
    {
        _inSilence = false;
        _silenceStartedTicks = 0;
    }
}
