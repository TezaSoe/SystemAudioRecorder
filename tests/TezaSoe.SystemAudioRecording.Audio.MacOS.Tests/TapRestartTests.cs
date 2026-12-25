using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class TapRestartTests
{
    [Fact]
    public void Tap_Start_Stop_Start_creates_a_new_session_and_destroys_each_once()
    {
        var fake = new FakeMacNative();
        var sink = new RecordingSink();
        using var source = TestSources.CreateTap(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].StartCalls >= 1));
        source.Stop();
        Assert.Equal(1, fake.Snapshot()[0].DestroyCalls);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1));
        source.Stop();
        source.Dispose();

        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Tap_output_device_change_recreates_once_and_audio_continues()
    {
        var fake = new FakeMacNative { OnTapRead = (_, _) => FakeReadResult.Block() };
        var sink = new RecordingSink();
        var faults = new List<SourceFault>();
        using var source = TestSources.CreateTap(fake);
        source.Faulted += faults.Add;

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length == 1 && fake.Snapshot()[0].StartCalls >= 1 && sink.WriteCount > 0));

        fake.OutputUid = "airpods";
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1, 6000));
        long writesAfterRecreate = sink.WriteCount;
        Assert.True(WaitFor.Until(() => sink.WriteCount > writesAfterRecreate, 3000));
        Thread.Sleep(400);
        Assert.Equal(2, fake.Snapshot().Length);
        Assert.True(sink.WriteCount > writesAfterRecreate);

        fake.OutputUid = "builtin-output";
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 3 && fake.Snapshot()[2].StartCalls >= 1, 6000));
        long writesAfterSecondRecreate = sink.WriteCount;
        Assert.True(WaitFor.Until(() => sink.WriteCount > writesAfterSecondRecreate, 3000));
        Thread.Sleep(400);
        Assert.Equal(3, fake.Snapshot().Length);

        source.Stop();
        source.Dispose();

        TestSources.AssertEverySessionDestroyedOnce(fake);
        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
    }

    [Fact]
    public void Tap_output_change_during_recreate_is_not_missed()
    {
        var fake = new FakeMacNative { OnTapRead = (_, _) => FakeReadResult.Block() };
        var sink = new RecordingSink();
        using var source = TestSources.CreateTap(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length == 1 && fake.Snapshot()[0].StartCalls >= 1 && sink.WriteCount > 0));

        fake.TapStartEntered = new ManualResetEventSlim();
        fake.TapStartGate = new ManualResetEventSlim();
        fake.OutputUid = "airpods";
        Assert.True(fake.TapStartEntered.Wait(6000), "The tap was not recreated after the output changed.");
        Assert.Equal(2, fake.Snapshot().Length);

        fake.OutputUid = "builtin-output";
        fake.TapStartGate.Set();

        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 3 && fake.Snapshot()[2].StartCalls >= 1, 6000));
        long writesAfterRecovery = sink.WriteCount;
        Assert.True(WaitFor.Until(() => sink.WriteCount > writesAfterRecovery, 3000));
        Thread.Sleep(400);
        Assert.Equal(3, fake.Snapshot().Length);

        source.Stop();
        source.Dispose();

        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Tap_more_than_five_output_changes_in_a_minute_keep_capturing_without_a_loop()
    {
        var fake = new FakeMacNative { OnTapRead = (_, _) => FakeReadResult.Block() };
        var sink = new RecordingSink();
        var faults = new List<SourceFault>();
        using var source = TestSources.CreateTap(fake);
        source.Faulted += faults.Add;

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length == 1 && fake.Snapshot()[0].StartCalls >= 1 && sink.WriteCount > 0));

        for (int change = 1; change <= 6; change++)
        {
            fake.OutputUid = change % 2 == 1 ? "output-a" : "output-b";
            int expectedSessions = change + 1;
            Assert.True(
                WaitFor.Until(() => fake.Snapshot().Length >= expectedSessions && fake.Snapshot()[expectedSessions - 1].StartCalls >= 1, 6000),
                $"Recreate {change} did not happen.");
            long writes = sink.WriteCount;
            Assert.True(
                WaitFor.Until(() => sink.WriteCount > writes, 3000),
                $"Audio did not continue after recreate {change}.");
            Thread.Sleep(300);
            Assert.Equal(expectedSessions, fake.Snapshot().Length);
        }

        Thread.Sleep(400);
        Assert.Equal(7, fake.Snapshot().Length);
        Assert.DoesNotContain(faults, fault => fault.IsTerminal);

        source.Stop();
        source.Dispose();

        TestSources.AssertEverySessionDestroyedOnce(fake);
    }
}
