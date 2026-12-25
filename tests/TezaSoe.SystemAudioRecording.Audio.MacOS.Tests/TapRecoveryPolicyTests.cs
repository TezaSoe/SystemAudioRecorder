using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class TapRecoveryPolicyTests
{
    // Stopwatch frequency 1000 Hz: 1 tick = 1 ms, keeps the arithmetic readable.
    private const long Frequency = 1000;

    private static TapRecoveryPolicy Create() => new(
        settleAfterDeviceChangeSeconds: 0.75,
        minRecreateIntervalSeconds: 1.5,
        maxRecreatesPerMinute: 3,
        stopwatchFrequency: Frequency);

    [Fact]
    public void First_observed_output_uid_only_sets_the_baseline()
    {
        TapRecoveryPolicy policy = Create();
        Assert.False(policy.ObserveDefaultOutput("BuiltInSpeaker", 0));
        Assert.False(policy.ObserveDefaultOutput("BuiltInSpeaker", 500));
        Assert.False(policy.HasPendingDeviceChange);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(10_000));
    }

    [Fact]
    public void Real_output_device_change_recreates_the_tap_once()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("BuiltInSpeaker", 0);
        Assert.True(policy.ObserveDefaultOutput("Headphones", 100));
        Assert.True(policy.HasPendingDeviceChange);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(100));
        Assert.Equal(RecoveryAction.None, policy.Evaluate(500));
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(900));

        policy.NotifyRecreated(900);
        Assert.False(policy.HasPendingDeviceChange);
        Assert.Equal(RecoveryAction.None, policy.Evaluate(1200));
        Assert.Equal(RecoveryAction.None, policy.Evaluate(60_000));
    }

    [Fact]
    public void Silence_and_zero_buffers_never_trigger_recovery()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("BuiltInSpeaker", 0);
        for (long t = 100; t <= 120_000; t += 250)
            Assert.Equal(RecoveryAction.None, policy.Evaluate(t));
    }

    [Fact]
    public void Repeated_device_changes_are_rate_limited_and_then_give_up()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("A", 0);
        long t = 0;
        for (int i = 0; i < 3; i++)
        {
            t += 1000;
            Assert.True(policy.ObserveDefaultOutput($"Device{i}", t));
            long recreateAt = t + 800;
            Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(recreateAt));
            policy.NotifyRecreated(recreateAt);
            t = recreateAt;
        }

        t += 1000;
        Assert.True(policy.ObserveDefaultOutput("DeviceFinal", t));
        Assert.Equal(RecoveryAction.GiveUp, policy.Evaluate(t + 800));
    }

    [Fact]
    public void Device_change_within_min_interval_waits_instead_of_recreating_twice()
    {
        TapRecoveryPolicy policy = Create();
        policy.ObserveDefaultOutput("A", 0);
        Assert.True(policy.ObserveDefaultOutput("B", 100));
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(900));
        policy.NotifyRecreated(900);

        Assert.True(policy.ObserveDefaultOutput("C", 1000));
        Assert.Equal(RecoveryAction.None, policy.Evaluate(1800));
        Assert.Equal(RecoveryAction.Recreate, policy.Evaluate(2500));
    }
}
