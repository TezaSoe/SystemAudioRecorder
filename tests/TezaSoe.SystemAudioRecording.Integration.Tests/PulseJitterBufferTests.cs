using TezaSoe.SystemAudioRecording.Audio.Linux;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// PulseMonitorStreamSource must keep its playout delay bounded: a small prebuffer absorbs jitter,
/// a late chunk fills in without adding permanent delay, and chunks that would push the delay
/// beyond the 200 ms maximum are dropped and counted. R6 limits the offset between tracks, not this latency.
/// </summary>
public class PulseJitterBufferTests
{
    [Fact]
    public void LateChunk_DoesNotGrowDelayPermanently()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        for (int i = 0; i < 6; i++)
            policy.OnLateChunk();
        Assert.Equal(6, policy.LateCatchUps);
        Assert.True(policy.PrebufferChunks >= 1, "Prebuffer must hold at least one chunk.");
        Assert.True(policy.PrebufferMs <= 50, "Prebuffer must stay within the R6 50 ms bound.");
        Assert.True(policy.MaxQueuedChunks * 20 <= 50, $"Queue bound {policy.MaxQueuedChunks * 20} ms exceeds 50 ms.");
    }

    [Fact]
    public void BurstOverrun_IsDroppedAndCounted()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        (int Keep, int Drop) result = policy.PlanBurst(4);
        Assert.Equal(4, result.Keep + result.Drop);
        Assert.True(result.Drop >= 1, "A 4-chunk burst into a 50 ms bound must drop at least one chunk.");
        Assert.Equal(result.Drop, policy.DroppedChunks);
    }

    [Fact]
    public void NormalArrival_DropsNothing()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        for (int i = 0; i < 100; i++)
            policy.OnChunkArrived();
        Assert.Equal(0, policy.DroppedChunks);
        Assert.Equal(0, policy.LateCatchUps);
    }

    [Fact]
    public void JitterBuffer_EnqueueOverLimit_DropsOldestAndCounts()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 1, maxDelayMs: 50);
        var buffer = new MonitorJitterBuffer(policy);
        for (int i = 0; i < 10; i++)
        {
            buffer.Enqueue(new StampedChunk(i, new float[960 * 2]));
            buffer.TryDequeue(out _); // playout keeps pace, queue holds one chunk
        }
        // Stop playing out: queue fills to the bound, extra arrivals drop the oldest.
        for (int i = 10; i < 20; i++)
            buffer.Enqueue(new StampedChunk(i, new float[960 * 2]));
        Assert.True(buffer.Count <= policy.MaxQueuedChunks, $"Queue grew to {buffer.Count}, bound is {policy.MaxQueuedChunks}.");
        Assert.True(policy.DroppedChunks > 0, "Overflow must be counted as dropped chunks.");
    }

    // The bursty-delivery pipeline check moved to PulseBufferAlignmentTests.
    // BurstyDelivery_TimestampsFollowCaptureTime_AndOnlyOverMaxBurstsDrop, which tests the 100/200 ms rule.
}
