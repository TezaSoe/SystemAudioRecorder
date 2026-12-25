using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Audio;

namespace SystemAudioRecorder.App.Services;

public static class BackendFactory
{
    public static IAudioCaptureBackend Create()
    {
        if (OperatingSystem.IsLinux())
            return new LinuxAudioCaptureBackend();
        if (OperatingSystem.IsMacOS())
            return new MacOsAudioCaptureBackend();
        return new UnsupportedCaptureBackend();
    }
}
