using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class MicRestartTests
{
    [Fact]
    public void Mic_Start_Stop_Start_creates_a_new_session_and_destroys_each_once()
    {
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        var sink = new RecordingSink();
        using var source = TestSources.CreateMic(fake);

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
}
