using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class MicStartOrderTests
{
    [Fact]
    public void Mic_start_returns_only_after_the_first_start_call_has_returned()
    {
        var fake = new FakeMacNative
        {
            InputDevices = new[] { TestSources.Device(1, "builtin", true) },
            MicStartEntered = new ManualResetEventSlim(),
            MicStartGate = new ManualResetEventSlim(),
        };
        using var source = TestSources.CreateMic(fake);
        var sink = new RecordingSink();

        Task startTask = Task.Run(() => source.Start(sink));
        Assert.True(fake.MicStartEntered!.Wait(2000));
        Thread.Sleep(150);
        Assert.False(startTask.IsCompleted, "Start returned before the first microphone start completed.");

        fake.MicStartGate!.Set();
        Assert.True(startTask.Wait(2000));
        Assert.True(startTask.IsCompletedSuccessfully);
        source.Stop();
        source.Dispose();

        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Mic_failed_first_start_goes_to_the_retry_path_and_does_not_throw()
    {
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        fake.MicStartScript.Enqueue((false, "first mic start failed"));
        var faults = new List<SourceFault>();
        using var source = TestSources.CreateMic(fake);
        source.Faulted += faults.Add;
        var sink = new RecordingSink();

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1));
        source.Stop();
        source.Dispose();

        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }
}
