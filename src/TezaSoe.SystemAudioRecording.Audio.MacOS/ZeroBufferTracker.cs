namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Detects a stream that keeps delivering only zeros. A denied TCC permission can still produce
/// "successful" zero-filled buffers, so the tap source uses this to raise a one-time hint that
/// points at System Settings; the engine's own 10-second silence warning (R13) stays in charge of
/// the regular "nothing is playing" warning.
/// </summary>
public sealed class ZeroBufferTracker
{
    private const float SilenceEpsilon = 1e-6f;
    private readonly double _sustainedSeconds;
    private double _zeroSeconds;
    private bool _raisedForCurrentStreak;

    public ZeroBufferTracker(double sustainedSeconds = 5.0)
    {
        if (sustainedSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(sustainedSeconds));
        _sustainedSeconds = sustainedSeconds;
    }

    public bool IsZeroStreak => _zeroSeconds > 0;
    public double ZeroSeconds => _zeroSeconds;

    public static bool IsAllZero(ReadOnlySpan<float> interleavedSamples)
    {
        foreach (float sample in interleavedSamples)
        {
            if (MathF.Abs(sample) > SilenceEpsilon)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Feeds one block. Returns true exactly once per continuous zero streak, when the streak has
    /// lasted at least the configured duration. Any non-zero sample resets the streak.
    /// </summary>
    public bool Observe(ReadOnlySpan<float> interleavedSamples, int sampleRate)
    {
        if (sampleRate <= 0)
            return false;
        if (!IsAllZero(interleavedSamples))
        {
            Reset();
            return false;
        }

        int channels = 2;
        double frames = interleavedSamples.Length / (double)channels;
        _zeroSeconds += frames / sampleRate;
        if (!_raisedForCurrentStreak && _zeroSeconds >= _sustainedSeconds)
        {
            _raisedForCurrentStreak = true;
            return true;
        }
        return false;
    }

    public void Reset()
    {
        _zeroSeconds = 0;
        _raisedForCurrentStreak = false;
    }
}
