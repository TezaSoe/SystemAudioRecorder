using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class ZeroBufferTrackerTests
{
    private static float[] Block(int frames, float amplitude)
    {
        var samples = new float[frames * 2];
        Array.Fill(samples, amplitude);
        return samples;
    }

    [Fact]
    public void IsAllZero_IgnoresTinyNoiseFloor()
    {
        Assert.True(ZeroBufferTracker.IsAllZero(Block(16, 0f)));
        Assert.True(ZeroBufferTracker.IsAllZero(Block(16, 1e-7f)));
        Assert.False(ZeroBufferTracker.IsAllZero(Block(16, 1e-3f)));
        float[] mixed = Block(16, 0f);
        mixed[17] = 0.01f;
        Assert.False(ZeroBufferTracker.IsAllZero(mixed));
    }

    [Fact]
    public void SustainedZeros_RaiseOnlyOncePerStreak()
    {
        var tracker = new ZeroBufferTracker(sustainedSeconds: 1.0);
        float[] zeros = Block(24000, 0f); // 0.5 s at 48 kHz stereo

        Assert.False(tracker.Observe(zeros, 48000));
        Assert.True(tracker.IsZeroStreak);
        Assert.True(tracker.Observe(zeros, 48000));
        Assert.False(tracker.Observe(zeros, 48000));
    }

    [Fact]
    public void NonZeroBlock_ResetsStreak()
    {
        var tracker = new ZeroBufferTracker(sustainedSeconds: 1.0);
        float[] zeros = Block(24000, 0f);
        Assert.False(tracker.Observe(zeros, 48000));
        Assert.False(tracker.Observe(Block(4800, 0.2f), 48000));
        Assert.False(tracker.IsZeroStreak);
        Assert.Equal(0, tracker.ZeroSeconds);

        // Needs another full second of zeros before raising again.
        Assert.False(tracker.Observe(zeros, 48000));
        Assert.True(tracker.Observe(zeros, 48000));
    }

    [Fact]
    public void InvalidSampleRateOrDuration_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZeroBufferTracker(0));
        var tracker = new ZeroBufferTracker();
        Assert.False(tracker.Observe(Block(16, 0f), 0));
    }
}
