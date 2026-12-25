using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

internal static class TestSources
{
    public static InputDeviceInfo Device(uint id, string uid, bool isDefault, bool? isBuiltIn = null) =>
        new(id, uid, $"Mic {uid}", isDefault, 1, 48000, isBuiltIn);

    public static CoreAudioTapSource CreateTap(FakeMacNative fake) =>
        CoreAudioTapSource.CreateForTesting(
            "tap",
            "System audio",
            RecordingSourceKind.System,
            CoreAudioTapSource.GlobalMode,
            Array.Empty<uint>(),
            fake);

    public static CoreAudioMicrophoneSource CreateMic(FakeMacNative fake, FakeDeviceChangeNotifier? notifier = null, uint deviceId = 1) =>
        CoreAudioMicrophoneSource.CreateForTesting("mic", "Mic builtin", deviceId, null, notifier, fake);

    public static void AssertEverySessionDestroyedOnce(FakeMacNative fake)
    {
        FakeSession[] sessions = fake.Snapshot();
        Assert.NotEmpty(sessions);
        foreach (FakeSession session in sessions)
            Assert.Equal(1, session.DestroyCalls);
    }
}
