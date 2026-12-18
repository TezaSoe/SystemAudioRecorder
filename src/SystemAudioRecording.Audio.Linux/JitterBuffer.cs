using System.Collections.Concurrent;

namespace SystemAudioRecording.Audio.Linux;

/// <summary>
/// Bounds the playout delay of monitor-stream capture. A small prebuffer absorbs jitter; anything
/// that would push the queue past the delay bound is dropped and counted, so a late chunk can never
/// add a permanent delay (R6: track offset under 50 ms).
/// </summary>
public sealed class JitterBufferPolicy
{
    public JitterBufferPolicy(int sampleRate, int chunkFrames, double prebufferMs = 40, double maxDelayMs = 50)
    {
        double chunkMs = chunkFrames * 1000.0 / sampleRate;
        PrebufferMs = prebufferMs;
        MaxDelayMs = maxDelayMs;
        PrebufferChunks = Math.Max(1, (int)Math.Ceiling(prebufferMs / chunkMs));
        // R6 bounds the track offset (queued chunks plus the chunk being played) under maxDelayMs,
        // so the queue holds one chunk less than the offset bound. With 20 ms chunks and a 50 ms
        // bound the queue holds a single chunk, which also keeps a burst from stacking extra delay.
        MaxQueuedChunks = Math.Max(1, (int)Math.Floor(maxDelayMs / chunkMs) - 1);
        // The prebuffer gate must be reachable inside the queue bound, or warm-up never happens
        // and every late chunk grows the delay instead of being absorbed.
        PrebufferChunks = Math.Min(PrebufferChunks, MaxQueuedChunks);
    }

    public double PrebufferMs { get; }
    public double MaxDelayMs { get; }
    public int PrebufferChunks { get; }
    public int MaxQueuedChunks { get; }
    public long DroppedChunks { get; private set; }
    public long LateCatchUps { get; private set; }

    public void OnChunkArrived() { }

    /// <summary>Counts a chunk that arrived after starvation; the prebuffer lets it play on time.</summary>
    public void OnLateChunk() => LateCatchUps++;

    /// <summary>Plans a burst of <paramref name="count"/> chunks against the delay bound.</summary>
    public (int Keep, int Drop) PlanBurst(int count)
    {
        int keep = Math.Min(count, MaxQueuedChunks);
        int drop = count - keep;
        DroppedChunks += drop;
        return (keep, drop);
    }

    public void AddDropped(int count) => DroppedChunks += count;
}

/// <summary>Per-stream jitter buffer: prebuffer gate, bounded queue and drop accounting.</summary>
public sealed class MonitorJitterBuffer
{
    private readonly ConcurrentQueue<StampedChunk> _queue = new();
    private readonly JitterBufferPolicy _policy;
    private volatile bool _warmedUp;

    public MonitorJitterBuffer(JitterBufferPolicy policy) => _policy = policy;

    public JitterBufferPolicy Policy => _policy;
    public int Count => _queue.Count;

    /// <summary>True once the prebuffer has been reached; stays true so a dip does not re-delay playout.</summary>
    public bool WarmedUp
    {
        get
        {
            if (!_warmedUp && _queue.Count >= _policy.PrebufferChunks)
                _warmedUp = true;
            return _warmedUp;
        }
    }

    /// <summary>Enqueues a chunk, dropping the oldest ones when the delay bound would be exceeded.</summary>
    public void Enqueue(StampedChunk chunk)
    {
        // The queue may hold at most MaxQueuedChunks chunks; the chunk being played is not queued
        // but is part of the R6 track offset, which is why the bound is one chunk below 50 ms.
        while (_queue.Count >= _policy.MaxQueuedChunks && _queue.TryDequeue(out _))
            _policy.AddDropped(1);
        _queue.Enqueue(chunk);
    }

    public bool TryPeek(out StampedChunk? chunk) => _queue.TryPeek(out chunk);

    public bool TryDequeue(out StampedChunk? chunk) => _queue.TryDequeue(out chunk);
}

/// <summary>A chunk with its capture index, so the playout loop can drop chunks that are too old to play on time.</summary>
public sealed record StampedChunk(long Index, float[] Samples);
