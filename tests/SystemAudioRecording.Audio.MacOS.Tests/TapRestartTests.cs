using SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace SystemAudioRecording.Audio.MacOS.Tests;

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
}
