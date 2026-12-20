using SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace SystemAudioRecording.Audio.MacOS.Tests;

public class TapRecoveryPolicyTests
{
    private const long Frequency = 1000; // 1 tick = 1 ms, keeps the arithmetic readable

    private static TapRecoveryPolicy Create() => new(
        zeroAfterDeviceChangeSeconds: 0.75,
        noAudioAfterDeviceChangeSeconds: 2.0,
        stallSeconds: 5.0,
        minRecreateIntervalSeconds: 1.5,
        maxRecreatesPerMinute: 5,
        stopwatchFrequency: Frequency);

    [Fact]
    public void FirstOutputObservation_IsNotAChange()
    {
        TapRecoveryPolicy policy = Create();
        Assert.False(policy.ObserveDefaultOutput("BuiltInSpeaker", 0));
        Assert.False(policy.ObserveDefaultOutput("BuiltInSpeaker", 500));
        Assert.False(policy.HasPendingDeviceChange);
        Assert.True(policy.ObserveDefaultOutput("AirPods", 1000));
        Assert.True(policy.HasPendingDeviceChange);
    }

    [Fact]
    public void ZeroTapAfterDeviceChange_IsRecreatedOnceZerosLastLongEnough()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("Speakers", 0);
        policy.ObserveBlock(allZero: false, frames: 480, sampleRate: 48000, nowTicks: 100);
        policy.ObserveDefaultOutput("Headphones", 1000);

        policy.ObserveBlock(allZero: true, frames: 24000, sampleRate: 48000, nowTicks: 1500); // 0.5 s zeros
        Assert.Equal(RecoveryAction.None, policy.Evaluate(1500));

        policy.ObserveBlock(allZero: true, frames: 14400, sampleRate: 48000, nowTicks: 1800); // +0.3 s = 0.8 s
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(1800));
        Assert.False(policy.HasPendingDeviceChange);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(1900));
    }

    [Fact]
    public void AudibleAudioAfterDeviceChange_DoesNotRecreate()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("Speakers", 0);
        policy.ObserveDefaultOutput("Headphones", 1000);
        for (long t = 1100; t <= 5000; t += 100)
        {
            policy.ObserveBlock(allZero: false, frames: 4800, sampleRate: 48000, nowTicks: t);
            Assert.Equal(RecoveryAction.None, policy.Evaluate(t));
        }
    }

    [Fact]
    public void NoBlocksAfterDeviceChange_TriggersRecreateAfterNoAudioTimeout()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("Speakers", 0);
        for (long t = 0; t <= 9000; t += 1000)
        {
            policy.ObserveBlock(allZero: false, frames: 4800, sampleRate: 48000, nowTicks: t);
            Assert.Equal(RecoveryAction.None, policy.Evaluate(t));
        }
        // The output device changes and the tap goes completely quiet (not even zero buffers arrive).
        policy.ObserveDefaultOutput("Headphones", 10_000);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(11_500));
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(12_100));
    }

    [Fact]
    public void TapThatStopsDeliveringBlocks_IsRecreated()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("Speakers", 0);
        policy.ObserveBlock(allZero: true, frames: 4800, sampleRate: 48000, nowTicks: 1000);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(5000));
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(6001));
    }

    [Fact]
    public void RecreateIsThrottled_AndGivesUpAfterTooManyInAMinute()
    {
        TapRecoveryPolicy policy = Create();
        long t = 0;
        policy.ObserveDefaultOutput("A", t);
        policy.ObserveBlock(allZero: false, frames: 480, sampleRate: 48000, nowTicks: t);

        // First recreate at t = 10 s after zeros.
        policy.ObserveDefaultOutput("B", 1000);
        policy.ObserveBlock(allZero: true, frames: 48000, sampleRate: 48000, nowTicks: 2000);
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(2000));
        policy.NotifyRecreated(2000);

        // A second device change 0.5 s later with zeros is throttled...
        policy.ObserveDefaultOutput("C", 2500);
        policy.ObserveBlock(allZero: true, frames: 48000, sampleRate: 48000, nowTicks: 2600);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(2600));
        // ...until the minimum interval has passed; the pending zeros still count.
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(3600));
        policy.NotifyRecreated(3600);

        // Three more recreates within the minute are allowed, the sixth is refused.
        int successful = 0;
        RecoveryAction last = RecoveryAction.Recreate;
        for (int i = 0; i < 5; i++)
        {
            t = 5200 + i * 2000;
            policy.ObserveDefaultOutput($"D{i}", t - 1500);
            policy.ObserveBlock(allZero: true, frames: 96000, sampleRate: 48000, nowTicks: t);
            last = policy.Evaluate(t);
            if (last == RecoveryAction.Recreate)
            {
                successful++;
                policy.NotifyRecreated(t);
            }
        }
        Assert.Equal(3, successful);
        Assert.Equal(RecoveryAction.GiveUp, last);
    }
}
