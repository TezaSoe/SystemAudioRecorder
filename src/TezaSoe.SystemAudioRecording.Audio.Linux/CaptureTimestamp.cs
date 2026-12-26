using System.Diagnostics;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>
/// Real monotonic arrival time of a chunk, smoothed for scheduler jitter and corrected for the
/// pipeline latency, so that gaps (stalls, slow delivery, restarts) show up as timestamp gaps and
/// the aligner can insert matching silence. The frame count alone can never reveal a gap.
/// The smoother is an EMA of arrival time, and a real discontinuity (stall, process restart)
/// re-anchors the smoother instead of being slowly averaged away. The first chunk is stamped at
/// its arrival: process start-up and sound-server buffering happen before any audio exists, so
/// including them would make the timestamp span longer than the wall time over which the chunks
/// arrived. The engine rebases the track to the shared recording origin, adding leading silence
/// for that start-up.
/// </summary>
internal sealed class CaptureTimestamp
{
    private const double TimestampSmoothingAlpha = 0.25;
    private const double DiscontinuitySeconds = 0.1;
    private const double RateDeadband = 0.2;
    private const double SustainedDeviationSeconds = 0.1;

    private long _lastArrivalTicks;
    private long _lastTimestampTicks;
    private long _smoothedDeltaTicks;
    private int _outsideRateCount;
    private bool _hasArrival;
    private bool _restartGap;

    public void Reset()
    {
        _lastArrivalTicks = 0;
        _lastTimestampTicks = 0;
        _smoothedDeltaTicks = 0;
        _outsideRateCount = 0;
        _hasArrival = false;
        _restartGap = false;
    }

    /// <summary>The next chunk comes from a new process; take the elapsed time as a real gap.</summary>
    public void MarkDiscontinuity() => _restartGap = true;

    public long NextTimestamp(int frames, int sampleRate)
    {
        long arrival = Stopwatch.GetTimestamp();
        long nominalDelta = (long)Math.Round(frames * (double)Stopwatch.Frequency / sampleRate);
        if (!_hasArrival)
        {
            _lastArrivalTicks = arrival;
            _lastTimestampTicks = arrival;
            _smoothedDeltaTicks = 0;
            _hasArrival = true;
            _restartGap = false;
            return arrival;
        }

        long rawDelta = arrival - _lastArrivalTicks;
        long advance;
        // A jump far larger than a chunk is a real gap (stall, lost data, restarted process): take
        // it whole so the aligner inserts matching silence, and restart the interval estimate so the
        // gap does not leak into later chunks.
        long gapThreshold = Math.Max((long)(DiscontinuitySeconds * Stopwatch.Frequency), nominalDelta * 3);
        if (_restartGap || rawDelta > gapThreshold)
        {
            advance = rawDelta;
            _smoothedDeltaTicks = 0;
            _outsideRateCount = 0;
            _restartGap = false;
        }
        else
        {
            _smoothedDeltaTicks = _smoothedDeltaTicks <= 0
                ? rawDelta
                : _smoothedDeltaTicks + (long)((rawDelta - _smoothedDeltaTicks) * TimestampSmoothingAlpha);

            // Below the dead-band the difference is scheduler jitter and chunk generation overhead, not
            // clock drift: keep the capture sample clock authoritative so small transport wobble does
            // not break phase continuity (a timestamp a couple of ms ahead of every chunk makes the
            // aligner insert a 2-3 ms silence gap between chunks, chopping the audio). A rate outside
            // the dead-band held for SustainedDeviationSeconds (a source delivering well slower or
            // faster than real time) moves the timeline with the arrival clock; one slow burst is not
            // enough to switch.
            long low = (long)(nominalDelta * (1.0 - RateDeadband));
            long high = (long)(nominalDelta * (1.0 + RateDeadband));
            if (_smoothedDeltaTicks < low || _smoothedDeltaTicks > high)
                _outsideRateCount++;
            else
                _outsideRateCount = 0;
            int sustainedChunks = Math.Max(2,
                (int)Math.Ceiling(SustainedDeviationSeconds * Stopwatch.Frequency / Math.Max(1, nominalDelta)));
            advance = _outsideRateCount >= sustainedChunks ? _smoothedDeltaTicks : nominalDelta;
        }

        // Audio already in this chunk spans at least its own duration, so the timestamp must not fall
        // behind the previous timestamp plus those frames (otherwise the aligner would trim real audio
        // that arrived in a burst, e.g. a buffer prefill from the sound server).
        if (advance < nominalDelta)
            advance = nominalDelta;

        long timestamp = _lastTimestampTicks + advance;
        _lastArrivalTicks = arrival;
        _lastTimestampTicks = timestamp;
        return timestamp;
    }
}
