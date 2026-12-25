using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class MicPollingTests
{
    [Fact]
    public void Mic_does_not_poll_the_device_list_every_250_milliseconds()
    {
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        using var source = TestSources.CreateMic(fake);
        var sink = new RecordingSink();

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].StartCalls >= 1));
        Thread.Sleep(1100);
        int polls = fake.LiveDevicesPollCalls;
        source.Stop();
        source.Dispose();

        Assert.True(polls <= 2, $"The device list was read {polls} times in 1.1 s without a device change event.");
    }
}
