namespace TezaSoe.SystemAudioRecording.Core.Audio;

/// <summary>Streaming stereo resampler with linear interpolation and an adjustable clock-drift ratio.</summary>
public sealed class StreamingResampler
{
    private float _previousLeft;
    private float _previousRight;
    private bool _hasPrevious;
    private double _phase;

    public void Reset()
    {
        _previousLeft = 0;
        _previousRight = 0;
        _hasPrevious = false;
        _phase = 0;
    }

    /// <summary>
    /// Converts stereo 48 kHz frames using <paramref name="outputFramesPerInputFrame"/>. The extra factor
    /// corrects a source clock that runs slow or fast relative to the recording clock.
    /// </summary>
    public int Process(
        ReadOnlySpan<float> stereoInput,
        int inputFrames,
        double outputFramesPerInputFrame,
        Span<float> stereoOutput)
    {
        if (inputFrames <= 0)
            return 0;
        if (outputFramesPerInputFrame is <= 0 or > 8)
            throw new ArgumentOutOfRangeException(nameof(outputFramesPerInputFrame));
        if (stereoInput.Length < inputFrames * 2)
            throw new ArgumentException("Input does not contain the declared number of stereo frames.", nameof(stereoInput));

        int outputCapacityFrames = stereoOutput.Length / 2;
        if (!_hasPrevious)
        {
            _previousLeft = stereoInput[0];
            _previousRight = stereoInput[1];
            _hasPrevious = true;
        }

        int written = 0;
        double extendedPosition = _phase + 1.0; // index 0 is the previous block's final frame
        double step = 1.0 / outputFramesPerInputFrame;
        int extendedLastIndex = inputFrames; // extended array has inputFrames + 1 samples

        while (extendedPosition < extendedLastIndex && written < outputCapacityFrames)
        {
            int index = (int)Math.Floor(extendedPosition);
            float fraction = (float)(extendedPosition - index);
            GetExtendedSample(stereoInput, inputFrames, index, out float aLeft, out float aRight);
            GetExtendedSample(stereoInput, inputFrames, index + 1, out float bLeft, out float bRight);
            stereoOutput[written * 2] = aLeft + (bLeft - aLeft) * fraction;
            stereoOutput[written * 2 + 1] = aRight + (bRight - aRight) * fraction;
            written++;
            extendedPosition += step;
        }

        _phase = extendedPosition - 1.0 - inputFrames;
        _previousLeft = stereoInput[(inputFrames - 1) * 2];
        _previousRight = stereoInput[(inputFrames - 1) * 2 + 1];
        return written;
    }

    private void GetExtendedSample(ReadOnlySpan<float> input, int inputFrames, int extendedIndex, out float left, out float right)
    {
        if (extendedIndex <= 0)
        {
            left = _previousLeft;
            right = _previousRight;
            return;
        }

        int index = Math.Min(extendedIndex - 1, inputFrames - 1);
        left = input[index * 2];
        right = input[index * 2 + 1];
    }
}

public static class ChannelConverter
{
    public static int ToStereo(ReadOnlySpan<float> interleaved, int channels, int frames, Span<float> stereoDestination)
    {
        if (channels == 2)
        {
            interleaved[..(frames * 2)].CopyTo(stereoDestination);
        }
        else if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                float sample = interleaved[i];
                stereoDestination[i * 2] = sample;
                stereoDestination[i * 2 + 1] = sample;
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported channel count: {channels}.");
        }

        return frames;
    }
}

/// <summary>Estimates clock drift between a capture stream and the monotonic recording clock.</summary>
public sealed class DriftCorrector
{
    // A chunk drop, burst or timestamp slip makes one interval's frame/time ratio jump far away
    // from real time; real clock drift is a fraction of a percent and shows up in every interval.
    private const double MaxIntervalDeviation = 0.05;
    private const double MaxWindowDeviation = 0.02;
    private const double MaxSkew = 0.005;
    private const double DefaultMinimumSeconds = 5.0;

    private readonly double _nominalSampleRate;
    private readonly double _minimumSeconds;
    private readonly double _alpha;
    private long _lastFrame;
    private long _lastTimestampTicks;
    private long _windowFirstFrame;
    private long _windowFirstTimestampTicks;
    private bool _hasBaseline;
    private double _smoothedSkew = 1.0;

    public DriftCorrector(double nominalSampleRate, double minimumSeconds = DefaultMinimumSeconds, double alpha = 0.1)
    {
        _nominalSampleRate = nominalSampleRate;
        _minimumSeconds = minimumSeconds;
        _alpha = alpha;
    }

    public double EstimatedSkew => _smoothedSkew;
    public bool HasEstimate { get; private set; }

    public void Reset()
    {
        _hasBaseline = false;
        _smoothedSkew = 1.0;
        HasEstimate = false;
    }

    /// <summary>Updates from the capture position and its capture timestamp, returning the resampling correction.</summary>
    public double Update(long framePosition, long timestampTicks, long stopwatchFrequency)
    {
        if (!_hasBaseline)
        {
            _hasBaseline = true;
            Anchor(framePosition, timestampTicks);
            return 1.0;
        }

        long deltaFrames = framePosition - _lastFrame;
        long deltaTicks = timestampTicks - _lastTimestampTicks;
        double intervalFrames = deltaTicks / (double)stopwatchFrequency * _nominalSampleRate;
        _lastFrame = framePosition;
        _lastTimestampTicks = timestampTicks;

        // A gap, overlap, burst or timestamp slip is a discontinuity, not clock drift: restart the
        // measurement window at this block so the jump never accumulates into a skew estimate.
        if (deltaTicks <= 0 || deltaFrames < 0 || intervalFrames <= 0 ||
            Math.Abs(deltaFrames - intervalFrames) > intervalFrames * MaxIntervalDeviation + 1)
        {
            Anchor(framePosition, timestampTicks);
            return 1.0 / _smoothedSkew;
        }

        double seconds = (timestampTicks - _windowFirstTimestampTicks) / (double)stopwatchFrequency;
        if (seconds < _minimumSeconds)
            return 1.0 / _smoothedSkew;

        double actualFrames = framePosition - _windowFirstFrame;
        double expectedFrames = seconds * _nominalSampleRate;
        double rawSkew = expectedFrames > 0 && actualFrames >= 0 ? actualFrames / expectedFrames : double.NaN;
        if (double.IsNaN(rawSkew) || Math.Abs(rawSkew - 1.0) > MaxWindowDeviation)
        {
            Anchor(framePosition, timestampTicks);
            return 1.0 / _smoothedSkew;
        }

        rawSkew = Math.Clamp(rawSkew, 1.0 - MaxSkew, 1.0 + MaxSkew);
        _smoothedSkew += (rawSkew - _smoothedSkew) * _alpha;
        HasEstimate = true;

        // A slow source clock produces too few frames; stretch them to stay on the recording clock.
        return 1.0 / _smoothedSkew;
    }

    private void Anchor(long framePosition, long timestampTicks)
    {
        _lastFrame = framePosition;
        _lastTimestampTicks = timestampTicks;
        _windowFirstFrame = framePosition;
        _windowFirstTimestampTicks = timestampTicks;
    }
}

/// <summary>Places each resampled block on the shared 48 kHz timeline using capture timestamps and frame positions.</summary>
public sealed class TimelineAligner
{
    private readonly long _frequency;
    private readonly int _gapToleranceFrames;
    private readonly int _catchUpToleranceFrames;
    private readonly int _maximumGapFrames;
    private long _baseTimestampTicks;
    private long _baseWrittenFrames;
    private long _writtenFrames;
    private bool _hasBase;

    public TimelineAligner(long stopwatchFrequency, int toleranceMilliseconds = 2, int maximumGapSeconds = 30)
    {
        _frequency = stopwatchFrequency;
        _gapToleranceFrames = AppConstants.SampleRate * toleranceMilliseconds / 1000;
        _catchUpToleranceFrames = _gapToleranceFrames / 2;
        _maximumGapFrames = AppConstants.SampleRate * maximumGapSeconds;
    }

    public long WrittenFrames => _writtenFrames;

    /// <summary>True when the timestamp belongs to the time base established at the start of the track.</summary>
    public bool IsInTimeBase(long timestampTicks)
    {
        if (!_hasBase)
            return false;
        double seconds = (timestampTicks - _baseTimestampTicks) / (double)_frequency;
        return seconds >= 0 && seconds < 24 * 60 * 60;
    }

    public void Rebase(long writtenFrames, long timestampTicks)
    {
        _writtenFrames = writtenFrames;
        _baseWrittenFrames = writtenFrames;
        _baseTimestampTicks = timestampTicks;
        _hasBase = true;
    }

    public void Reset()
    {
        _writtenFrames = 0;
        _baseWrittenFrames = 0;
        _hasBase = false;
    }

    /// <summary>
    /// Returns silence to insert before a block and frames to trim from its start. <paramref name="framePosition"/>
    /// identifies the block's position in the source clock; <paramref name="inputRate"/> maps it to 48 kHz.
    /// </summary>
    public (long SilenceFrames, int TrimFrames) Plan(long framePosition, long timestampTicks, int inputRate, int inputFrames, bool allowRebase = false)
    {
        if (!_hasBase)
        {
            _baseTimestampTicks = timestampTicks;
            _baseWrittenFrames = _writtenFrames;
            _hasBase = true;
            return (0, 0);
        }

        double seconds = (timestampTicks - _baseTimestampTicks) / (double)_frequency;
        if (seconds < 0)
        {
            // Blocks captured just before the segment anchor (device prebuffer) stay at the current
            // position instead of moving the whole track earlier.
            return (0, 0);
        }

        if (seconds >= 24 * 60 * 60)
        {
            // A timestamp far outside the time base is a real clock restart: start a new time base here.
            Rebase(_writtenFrames, timestampTicks);
            return (0, 0);
        }

        long expected = _baseWrittenFrames + (long)Math.Round(seconds * AppConstants.SampleRate);
        long delta = expected - _writtenFrames;
        if (delta > _maximumGapFrames)
        {
            // Only the first block of a segment may move the time base; after that a gap in the
            // same time base is real silence and must be filled completely.
            if (allowRebase)
            {
                Rebase(_writtenFrames, timestampTicks);
                return (0, 0);
            }

            return (delta, 0);
        }

        if (delta > _gapToleranceFrames)
            return (delta, 0);

        if (delta < -_catchUpToleranceFrames)
            return (0, (int)Math.Min(-delta, inputFrames));

        return (0, 0);
    }

    public void Commit(long frames)
    {
        _writtenFrames += frames;
    }

    /// <summary>Moves the written position forward after silence was written directly to the writer.</summary>
    public void AdvanceTo(long writtenFrames)
    {
        if (writtenFrames > _writtenFrames)
            _writtenFrames = writtenFrames;
    }

    /// <summary>Frame-position helper retained for backends whose timestamps are synthesized from frames.</summary>
    public static long FrameTimestamp(long firstFrame, int sampleRate, long frequency) =>
        firstFrame <= 0 ? 0 : (long)(firstFrame * (double)frequency / sampleRate);
}
